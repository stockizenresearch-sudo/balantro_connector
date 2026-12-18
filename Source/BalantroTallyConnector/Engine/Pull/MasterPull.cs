using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;

namespace TallySync
{
    public sealed partial class TallySyncService
    {
        /// <summary>Fields asked from Tally per master type: the full list, and a basic list used if the full one fails (older releases).</summary>
        static readonly Dictionary<string, string[]> MasterFetch = new Dictionary<string, string[]>
        {
            { TallySchema.Group, new[] {
                "Name, Parent, GUID, MasterID, AlterID, ReservedName, IsRevenue, IsDeemedPositive, AffectsGrossProfit, IsSubLedger",
                "Name, Parent, GUID, MasterID, AlterID" } },
            { TallySchema.Ledger, new[] {
                "Name, LanguageName, Parent, GUID, MasterID, AlterID, MailingName, Address, LedStateName, CountryName, PinCode, Email, LedgerPhone, LedgerMobile, " +
                "IncomeTaxNumber, GSTRegistrationType, PartyGSTIN, IsBillWiseOn, IsCostCentresOn, BillCreditPeriod, OpeningBalance, ClosingBalance, " +
                "BankingConfigBank, BankDetails, IFSCode, LedGSTRegDetails, LedMailingDetails",
                "Name, Parent, GUID, MasterID, AlterID, OpeningBalance, ClosingBalance, IsBillWiseOn, PartyGSTIN, LedStateName" } },
            { TallySchema.VoucherType, new[] {
                "Name, Parent, GUID, MasterID, AlterID, ReservedName, NumberingMethod, IsActive, Abbr",
                "Name, Parent, GUID, MasterID, AlterID" } },
            { TallySchema.CostCategory, new[] {
                "Name, GUID, MasterID, AlterID, AllocateRevenue, AllocateNonRevenue",
                "Name, GUID, MasterID, AlterID" } },
            { TallySchema.CostCentre, new[] {
                "Name, Parent, Category, GUID, MasterID, AlterID",
                "Name, Parent, GUID, MasterID, AlterID" } },
            { TallySchema.Currency, new[] {
                "Name, GUID, MasterID, AlterID, MailingName, ExpandedSymbol, OriginalName, DecimalPlaces",
                "Name, GUID, MasterID, AlterID" } },
            { TallySchema.Unit, new[] {
                "Name, GUID, MasterID, AlterID, OriginalName, IsSimpleUnit, BaseUnits, AdditionalUnits, Conversion, DecimalPlaces",
                "Name, GUID, MasterID, AlterID, IsSimpleUnit, BaseUnits, AdditionalUnits, Conversion" } },
            { TallySchema.StockGroup, new[] {
                "Name, Parent, GUID, MasterID, AlterID, BaseUnits",
                "Name, Parent, GUID, MasterID, AlterID" } },
            { TallySchema.StockCategory, new[] {
                "Name, Parent, GUID, MasterID, AlterID",
                "Name, GUID, MasterID, AlterID" } },
            { TallySchema.Godown, new[] {
                "Name, Parent, GUID, MasterID, AlterID, Address",
                "Name, GUID, MasterID, AlterID" } },
            { TallySchema.StockItem, new[] {
                "Name, LanguageName, Parent, Category, BaseUnits, GUID, MasterID, AlterID, OpeningBalance, OpeningValue, OpeningRate, ClosingBalance, ClosingValue, GSTDetails, HSNDetails",
                "Name, Parent, Category, BaseUnits, GUID, MasterID, AlterID, OpeningBalance, OpeningValue, OpeningRate, ClosingBalance, ClosingValue" } },
        };

        /// <summary>
        /// Fetches the 11 master types. Only masters created or changed since sp.MasterAlterID are returned
        /// (all of them when it is 0), each with RowState New or Changed.
        /// </summary>
        public FetchResult FetchMasters(string company, SyncPoint sp, CancellationToken ct)
        {
            return FetchMasters(company, sp, TallySchema.MasterTables, ct);
        }

        public FetchResult FetchMasters(string company, SyncPoint sp, string[] types, CancellationToken ct)
        {
            if (sp == null) sp = new SyncPoint();
            Step("Checking what changed in Tally", 0, 0);
            var co = Tally.Company(ct, company);
            var res = new FetchResult { Company = co, Data = TallySchema.NewPullDataSet(types), NewSyncPoint = sp.Copy() };
            CheckCompany(co, sp);
            res.NewSyncPoint.CompanyGUID = co.GUID;
            res.NewSyncPoint.CompanyName = co.Name;

            long after = sp.MasterAlterID;
            if (co.AltMstId > 0 && after > co.AltMstId)
            {
                res.Warnings.Add("Tally's master counter is lower than the last fetch (data restored from a backup?). All masters are fetched again; rows fetched before are marked Changed.");
                after = 0;
            }
            if (co.AltMstId > 0 && after > 0 && after == co.AltMstId)
            {
                Info("Masters: no changes since the last fetch");
                res.NewSyncPoint.MastersFetchedOn = DateTime.Now;
                AddSyncInfo(res, "Masters", sp.MasterAlterID, co.AltMstId, sp.MasterMaxID, 0);
                return res;
            }

            DateTime from = AllFrom(co), to = AllTo();
            long maxAlter = 0, maxID = sp.MasterMaxID;

            // groups and voucher types are always read in full: they give each ledger its primary group and each voucher type its base type
            var groups = ReadAll(ct, company, TallySchema.Group, from, to, res);
            var groupParent = ParentMap(groups);

            int i = 0;
            foreach (var type in types)
            {
                i++;
                Step("Fetching " + type + " masters", i - 1, types.Length);
                List<Node> nodes;
                if (type == TallySchema.Group) nodes = groups;
                else nodes = ReadAll(ct, company, type, from, to, res, after > 0 ? "$AlterID > " + after : "");
                var t = res.Data.Tables[type];
                Dictionary<string, string> vtParent = type == TallySchema.VoucherType ? ParentMap(nodes) : null;
                t.BeginLoadData();
                foreach (var n in nodes)
                {
                    long alter = Util.Atoi64(n.Val("ALTERID"));
                    if (alter > maxAlter) maxAlter = alter;
                    if (after > 0 && alter <= after) continue;
                    var r = t.NewRow();
                    if (!MasterRow(type, n, r, groupParent, vtParent)) continue;
                    r["CompanyGUID"] = co.GUID;
                    long mid = Util.Atoi64(n.Val("MASTERID"));
                    bool isNew = mid > sp.MasterMaxID;
                    r["RowState"] = isNew ? "New" : "Changed";
                    if (isNew) res.NewRows++; else res.ChangedRows++;
                    if (mid > maxID) maxID = mid;
                    var old = t.Rows.Find(r["GUID"]);
                    if (old != null) t.Rows.Remove(old);
                    t.Rows.Add(r);
                }
                t.EndLoadData();
                Info(type + ": " + t.Rows.Count + " new or changed");
            }
            Step("Masters fetched", types.Length, types.Length);

            res.NewSyncPoint.MasterAlterID = co.AltMstId > 0 ? co.AltMstId : Math.Max(maxAlter, sp.MasterAlterID);
            res.NewSyncPoint.MasterMaxID = maxID;
            res.NewSyncPoint.MastersFetchedOn = DateTime.Now;
            AddSyncInfo(res, "Masters", sp.MasterAlterID, res.NewSyncPoint.MasterAlterID, maxID, res.TotalRows);
            return res;
        }

        /// <summary>The sync point must belong to this company (a GUID mix-up would skip or duplicate data).</summary>
        static void CheckCompany(TallyCompany co, SyncPoint sp)
        {
            if (!string.IsNullOrEmpty(sp.CompanyGUID) && !Util.EqualFold(sp.CompanyGUID, co.GUID))
                throw new TallySyncException("The sync point is for company GUID " + sp.CompanyGUID + " but \"" + co.Name + "\" in Tally has GUID " + co.GUID +
                                             ". Pass the sync point of this company (or a new one to fetch everything).");
        }

        static void AddSyncInfo(FetchResult res, string kind, long fromAlter, long toAlter, long maxID, int rows)
        {
            DataTable t;
            if (res.Data.Tables.Contains(TallySchema.SyncInfo)) t = res.Data.Tables[TallySchema.SyncInfo];
            else { t = TallySchema.NewTable(TallySchema.SyncInfo); res.Data.Tables.Add(t); }
            t.Rows.Add(res.Company.GUID, res.Company.Name, kind, fromAlter, toAlter, maxID, rows, DateTime.Now);
        }

        /// <summary>Reads a master collection; on an error with the full field list retries with the basic one.</summary>
        List<Node> ReadAll(CancellationToken ct, string company, string type, DateTime from, DateTime to, FetchResult res, string filter = "")
        {
            var fetch = MasterFetch[type];
            var list = new List<Node>();
            try
            {
                Tally.Stream(ct, TallyClient.CollectionRequest(company, type, fetch[0], filter, from, to), list.Add);
                return list;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested || ex is TallyOfflineException || ex is OperationCanceledException) throw;
                res.Warnings.Add(type + ": Tally refused the full field list (" + ex.Message + "); basic fields fetched instead.");
                Info(type + ": retrying with basic fields");
            }
            list.Clear();
            Tally.Stream(ct, TallyClient.CollectionRequest(company, type, fetch[1], filter, from, to), list.Add);
            return list;
        }

        static Dictionary<string, string> ParentMap(List<Node> nodes)
        {
            var m = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in nodes)
            {
                string name = TallyClient.ObjName(n);
                if (name != "") m[name] = n.Val("PARENT");
            }
            return m;
        }

        /// <summary>The top of a parent chain: for a group its primary group, for a voucher type its base type.</summary>
        internal static string Top(Dictionary<string, string> parents, string name)
        {
            string cur = name ?? "";
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (cur != "" && seen.Add(cur))
            {
                string p;
                if (!parents.TryGetValue(cur, out p)) return cur;
                if (p == "" || Util.EqualFold(p, "Primary") || Util.EqualFold(p, cur)) return cur;
                cur = p;
            }
            return cur;
        }

        /// <summary>Joins the entries of a XXX.LIST (address lines, mailing names) with new lines.</summary>
        internal static string ListText(Node n, string name)
        {
            var parts = new List<string>();
            foreach (var l in n.List(name))
            {
                if (l.Kids.Count == 0)
                {
                    var t = Util.Clean(l.Text);
                    if (t != "") parts.Add(t);
                }
                foreach (var k in l.Kids)
                {
                    var t = Util.Clean(k.Text);
                    if (t != "") parts.Add(t);
                }
            }
            return string.Join("\n", parts);
        }

        /// <summary>The entry of a dated list (LEDGSTREGDETAILS, HSNDETAILS...) with the latest APPLICABLEFROM.</summary>
        internal static Node Latest(List<Node> nodes)
        {
            Node best = null;
            foreach (var n in nodes)
                if (best == null || string.CompareOrdinal(n.Val("APPLICABLEFROM"), best.Val("APPLICABLEFROM")) >= 0) best = n;
            return best;
        }

        static object B(Node n, string tag)
        {
            var c = n.Child(tag);
            if (c == null) return DBNull.Value;
            var v = Util.Clean(c.Text);
            if (v == "") return DBNull.Value;
            return Util.Yes(v);
        }

        /// <summary>Fills a master row; false if the object has no name or GUID.</summary>
        static bool MasterRow(string type, Node n, DataRow r, Dictionary<string, string> groupParent, Dictionary<string, string> vtParent)
        {
            string name = TallyClient.ObjName(n), guid = n.Val("GUID");
            if (name == "" || guid == "") return false;
            r["GUID"] = guid;
            r["MasterID"] = Util.Atoi64(n.Val("MASTERID"));
            r["AlterID"] = Util.Atoi64(n.Val("ALTERID"));
            r["Name"] = name;
            if (r.Table.Columns.Contains("Parent")) r["Parent"] = n.Val("PARENT");
            switch (type)
            {
                case TallySchema.Group:
                    r["PrimaryGroup"] = Top(groupParent, name);
                    r["ReservedName"] = n.Val("RESERVEDNAME");
                    r["IsRevenue"] = B(n, "ISREVENUE");
                    r["IsDeemedPositive"] = B(n, "ISDEEMEDPOSITIVE");
                    r["AffectsGrossProfit"] = B(n, "AFFECTSGROSSPROFIT");
                    r["IsSubLedger"] = B(n, "ISSUBLEDGER");
                    break;
                case TallySchema.Ledger:
                    LedgerRow(n, r, name, groupParent);
                    break;
                case TallySchema.VoucherType:
                    r["BaseType"] = Top(vtParent, name);
                    r["Abbr"] = n.Val("ABBR");
                    r["NumberingMethod"] = n.Val("NUMBERINGMETHOD");
                    r["IsActive"] = B(n, "ISACTIVE");
                    break;
                case TallySchema.CostCategory:
                    r["AllocateRevenue"] = B(n, "ALLOCATEREVENUE");
                    r["AllocateNonRevenue"] = B(n, "ALLOCATENONREVENUE");
                    break;
                case TallySchema.CostCentre:
                    r["Category"] = n.Val("CATEGORY");
                    break;
                case TallySchema.Currency:
                    r["FormalName"] = Util.FirstNonEmpty(ListText(n, "MAILINGNAME"), n.Val("EXPANDEDSYMBOL"), n.Val("ORIGINALNAME"));
                    if (n.Val("DECIMALPLACES") != "") r["DecimalPlaces"] = (int)Util.Atoi64(n.Val("DECIMALPLACES"));
                    break;
                case TallySchema.Unit:
                    r["FormalName"] = n.Val("ORIGINALNAME");
                    r["IsSimpleUnit"] = B(n, "ISSIMPLEUNIT");
                    r["BaseUnits"] = n.Val("BASEUNITS");
                    r["AdditionalUnits"] = n.Val("ADDITIONALUNITS");
                    if (n.Val("CONVERSION") != "") r["Conversion"] = Util.ParseAmount(n.Val("CONVERSION"));
                    if (n.Val("DECIMALPLACES") != "") r["DecimalPlaces"] = (int)Util.Atoi64(n.Val("DECIMALPLACES"));
                    break;
                case TallySchema.StockGroup:
                    r["BaseUnits"] = n.Val("BASEUNITS");
                    break;
                case TallySchema.Godown:
                    r["Address"] = ListText(n, "ADDRESS");
                    break;
                case TallySchema.StockItem:
                    StockItemRow(n, r, name);
                    break;
            }
            return true;
        }

        static void LedgerRow(Node n, DataRow r, string name, Dictionary<string, string> groupParent)
        {
            var names = TallyClient.AllNames(n);
            r["Alias"] = string.Join("\n", names.Skip(1));
            r["PrimaryGroup"] = Top(groupParent, n.Val("PARENT"));
            string mailing = ListText(n, "MAILINGNAME"), address = ListText(n, "ADDRESS"), state = n.Val("LEDSTATENAME"),
                   pin = n.Val("PINCODE"), country = n.Val("COUNTRYNAME");
            // TallyPrime 3 and later keep the address in a dated list: the latest entry wins
            var md = Latest(n.List("LEDMAILINGDETAILS"));
            if (md != null)
            {
                mailing = Util.FirstNonEmpty(md.Val("MAILINGNAME"), mailing);
                address = Util.FirstNonEmpty(ListText(md, "ADDRESS"), address);
                state = Util.FirstNonEmpty(md.Val("STATE"), state);
                pin = Util.FirstNonEmpty(md.Val("PINCODE"), pin);
                country = Util.FirstNonEmpty(md.Val("COUNTRY"), country);
            }
            string gstin = n.Val("PARTYGSTIN"), regType = n.Val("GSTREGISTRATIONTYPE");
            var gd = Latest(n.List("LEDGSTREGDETAILS"));
            if (gd != null)
            {
                gstin = Util.FirstNonEmpty(gd.Val("GSTIN"), gstin);
                regType = Util.FirstNonEmpty(gd.Val("GSTREGISTRATIONTYPE"), regType);
                if (state == "") state = gd.Val("STATE");
            }
            if (state == "" && gstin.Length >= 2) state = GstStates.FromGSTIN(gstin);
            r["MailingName"] = mailing;
            r["Address"] = address;
            r["State"] = state;
            r["Country"] = country;
            r["Pincode"] = pin;
            r["Email"] = n.Val("EMAIL");
            r["Phone"] = n.Val("LEDGERPHONE");
            r["Mobile"] = n.Val("LEDGERMOBILE");
            r["PAN"] = n.Val("INCOMETAXNUMBER");
            r["GSTRegistrationType"] = regType;
            r["GSTIN"] = gstin.ToUpperInvariant();
            r["IsBillWiseOn"] = B(n, "ISBILLWISEON");
            r["IsCostCentresOn"] = B(n, "ISCOSTCENTRESON");
            r["CreditPeriod"] = n.Val("BILLCREDITPERIOD");
            r["OpeningBalance"] = Util.ParseAmount(n.Val("OPENINGBALANCE"));
            r["ClosingBalance"] = Util.ParseAmount(n.Val("CLOSINGBALANCE"));
            r["BankName"] = n.Val("BANKINGCONFIGBANK");
            r["BankAccountNo"] = n.Val("BANKDETAILS");
            r["IFSC"] = n.Val("IFSCODE");
        }

        static void StockItemRow(Node n, DataRow r, string name)
        {
            var names = TallyClient.AllNames(n);
            r["Alias"] = string.Join("\n", names.Skip(1));
            r["Category"] = n.Val("CATEGORY");
            r["BaseUnits"] = n.Val("BASEUNITS");
            string u;
            r["OpeningQty"] = Util.ParseQty(n.Val("OPENINGBALANCE"), out u);
            r["OpeningRate"] = Util.ParseRate(n.Val("OPENINGRATE"), out u);
            r["OpeningValue"] = Util.ParseAmount(n.Val("OPENINGVALUE"));
            r["ClosingQty"] = Util.ParseQty(n.Val("CLOSINGBALANCE"), out u);
            r["ClosingValue"] = Util.ParseAmount(n.Val("CLOSINGVALUE"));

            // HSN: TallyPrime 4+ HSNDETAILS list, older GSTDETAILS list (latest APPLICABLEFROM wins)
            string hsn = "", taxability = "";
            decimal? rate = null;
            var hd = Latest(n.List("HSNDETAILS"));
            if (hd != null) hsn = Util.FirstNonEmpty(hd.Val("HSNCODE"), hd.Val("HSN"));
            var gd = Latest(n.List("GSTDETAILS"));
            if (gd != null)
            {
                if (hsn == "") hsn = Util.FirstNonEmpty(gd.Val("HSNCODE"), gd.Val("HSN"));
                taxability = gd.Val("TAXABILITY");
                rate = IgstRate(gd);
            }
            r["HSN"] = hsn;
            r["Taxability"] = taxability;
            if (rate.HasValue) r["GSTRate"] = rate.Value;
        }

        /// <summary>The integrated tax rate inside GSTDETAILS (STATEWISEDETAILS / RATEDETAILS).</summary>
        static decimal? IgstRate(Node gd)
        {
            decimal? found = null;
            Action<Node> walk = null;
            walk = n =>
            {
                if (found.HasValue) return;
                if (Util.EqualFold(n.Name, "RATEDETAILS.LIST") || Util.EqualFold(n.Name, "RATEDETAILS"))
                {
                    string head = Util.Lower(n.Val("GSTRATEDUTYHEAD"));
                    if (head == "igst" || head.Contains("integrated"))
                    {
                        found = Util.ParseAmount(n.Val("GSTRATE"));
                        return;
                    }
                }
                foreach (var k in n.Kids) walk(k);
            };
            walk(gd);
            return found;
        }
    }
}
