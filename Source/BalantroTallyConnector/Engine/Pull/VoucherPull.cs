using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;

namespace TallySync
{
    public sealed partial class TallySyncService
    {
        public const string VoucherFetch = "Date, EffectiveDate, VoucherTypeName, VoucherNumber, Reference, ReferenceDate, Narration, PartyLedgerName, PartyGSTIN, " +
            "PlaceOfSupply, GUID, MasterID, AlterID, IsCancelled, IsOptional, IsPostDated, IsInvoice, PersistedView, " +
            "AllLedgerEntries.LedgerName, AllLedgerEntries.Amount, AllLedgerEntries.IsDeemedPositive, AllLedgerEntries.IsPartyLedger, " +
            "AllLedgerEntries.BillAllocations.Name, AllLedgerEntries.BillAllocations.BillType, AllLedgerEntries.BillAllocations.Amount, " +
            "AllLedgerEntries.CategoryAllocations.Category, AllLedgerEntries.CategoryAllocations.CostCentreAllocations.Name, " +
            "AllLedgerEntries.CategoryAllocations.CostCentreAllocations.Amount, AllLedgerEntries.BankAllocations.InstrumentNumber, " +
            "AllLedgerEntries.BankAllocations.InstrumentDate, AllLedgerEntries.BankAllocations.TransactionType, " +
            "AllInventoryEntries.StockItemName, AllInventoryEntries.ActualQty, AllInventoryEntries.BilledQty, AllInventoryEntries.Rate, " +
            "AllInventoryEntries.Discount, AllInventoryEntries.Amount, AllInventoryEntries.IsDeemedPositive, " +
            "AllInventoryEntries.BatchAllocations.GodownName, AllInventoryEntries.BatchAllocations.BatchName, " +
            "AllInventoryEntries.BatchAllocations.ActualQty, AllInventoryEntries.BatchAllocations.Amount, " +
            "AllInventoryEntries.AccountingAllocations.LedgerName, AllInventoryEntries.AccountingAllocations.Amount";

        /// <summary>Only the identity of each voucher (used by the deleted check and the push duplicate check).</summary>
        public const string VoucherIDFetch = "GUID, MasterID, AlterID, Date, VoucherTypeName, VoucherNumber";

        /// <summary>
        /// Fetches vouchers created or changed since sp.VoucherAlterID (all when 0) into the 8 voucher tables,
        /// each header with RowState New or Changed.
        ///
        /// onBatch (optional) is for very large first loads: it receives each part (a few thousand vouchers) with the
        /// sync point valid after that part; return false to stop. The returned DataSet is then empty.
        /// </summary>
        public FetchResult FetchVouchers(string company, SyncPoint sp, CancellationToken ct, Func<DataSet, SyncPoint, bool> onBatch = null)
        {
            if (sp == null) sp = new SyncPoint();
            Step("Checking what changed in Tally", 0, 0);
            var co = Tally.Company(ct, company);
            CheckCompany(co, sp);
            var res = new FetchResult { Company = co, Data = TallySchema.NewPullDataSet(TallySchema.VoucherTables), NewSyncPoint = sp.Copy() };
            res.NewSyncPoint.CompanyGUID = co.GUID;
            res.NewSyncPoint.CompanyName = co.Name;

            long after = sp.VoucherAlterID;
            if (co.AltVchId > 0 && after > co.AltVchId)
            {
                res.Warnings.Add("Tally's voucher counter is lower than the last fetch (data restored from a backup?). All vouchers are fetched again; rows fetched before are marked Changed.");
                after = 0;
            }
            if (co.AltVchId > 0 && after == co.AltVchId)
            {
                Info("Vouchers: no changes since the last fetch");
                res.NewSyncPoint.VouchersFetchedOn = DateTime.Now;
                AddSyncInfo(res, "Vouchers", sp.VoucherAlterID, co.AltVchId, sp.VoucherMaxID, 0);
                return res;
            }

            var baseTypes = VoucherBaseTypes(ct, company, co);
            DateTime from = PeriodFrom ?? AllFrom(co), to = PeriodTo ?? AllTo();
            long maxID = sp.VoucherMaxID;
            var part = res.Data;
            int partNew = 0, partChanged = 0;
            long partStart = after;

            Action<Node> add = n =>
            {
                long mid;
                bool isNew;
                if (!AddVoucher(part, n, co.GUID, sp.VoucherMaxID, baseTypes, after, out mid, out isNew)) return;
                if (isNew) { res.NewRows++; partNew++; } else { res.ChangedRows++; partChanged++; }
                if (mid > maxID) maxID = mid;
            };

            if (co.AltVchId > 0)
            {
                long total = co.AltVchId - after;
                for (long a = after; a < co.AltVchId; a += VoucherWindow)
                {
                    long b = Math.Min(a + VoucherWindow, co.AltVchId);
                    Step("Fetching vouchers", a - after, total);
                    Tally.Stream(ct, TallyClient.CollectionRequest(company, "Voucher", VoucherFetch, "$AlterID > " + a + " AND $AlterID <= " + b, from, to), add);
                    if (onBatch != null && (part.Tables[TallySchema.Voucher].Rows.Count >= 2000 || b == co.AltVchId))
                    {
                        var spPart = res.NewSyncPoint.Copy();
                        spPart.VoucherAlterID = b;
                        spPart.VoucherMaxID = maxID;
                        spPart.VouchersFetchedOn = DateTime.Now;
                        var info = new FetchResult { Company = co, Data = part, NewSyncPoint = spPart, NewRows = partNew, ChangedRows = partChanged };
                        AddSyncInfo(info, "Vouchers", partStart, b, maxID, partNew + partChanged);
                        Info("Vouchers to AlterID " + b + ": " + (partNew + partChanged) + " in this part");
                        if (!onBatch(part, spPart)) { res.NewSyncPoint = spPart; res.Data = TallySchema.NewPullDataSet(TallySchema.VoucherTables); return res; }
                        part = TallySchema.NewPullDataSet(TallySchema.VoucherTables);
                        partNew = partChanged = 0;
                        partStart = b;
                    }
                }
                res.NewSyncPoint.VoucherAlterID = co.AltVchId;
            }
            else
            {
                // Release without change counters: read year by year and keep what changed after the last AlterID.
                res.Warnings.Add("This Tally release does not report change counters; vouchers are read year by year (slower, still complete).");
                long maxAlter = after;
                Action<Node> addTrack = n =>
                {
                    long alt = Util.Atoi64(n.Val("ALTERID"));
                    if (alt > maxAlter) maxAlter = alt;
                    add(n);
                };
                for (var y = from; y <= to; y = y.AddYears(1))
                {
                    Step("Fetching vouchers " + y.Year, 0, 0);
                    var end = y.AddYears(1).AddDays(-1);
                    if (end > to) end = to;
                    Tally.Stream(ct, TallyClient.CollectionRequest(company, "Voucher", VoucherFetch, "", y, end), addTrack);
                }
                res.NewSyncPoint.VoucherAlterID = maxAlter;
                if (onBatch != null) onBatch(part, res.NewSyncPoint);
            }
            if (onBatch != null) res.Data = part.Tables[TallySchema.Voucher].Rows.Count == 0 ? part : TallySchema.NewPullDataSet(TallySchema.VoucherTables);

            res.NewSyncPoint.VoucherMaxID = maxID;
            res.NewSyncPoint.VouchersFetchedOn = DateTime.Now;
            AddSyncInfo(res, "Vouchers", sp.VoucherAlterID, res.NewSyncPoint.VoucherAlterID, maxID, res.TotalRows);
            Step("Vouchers fetched", 1, 1);
            Info("Vouchers: " + res.NewRows + " new, " + res.ChangedRows + " changed");
            return res;
        }

        /// <summary>Voucher type name -> base type (Sales, Purchase, Journal...), read in full each time (a small list).</summary>
        internal Dictionary<string, string> VoucherBaseTypes(CancellationToken ct, string company, TallyCompany co, Dictionary<string, string> numbering = null)
        {
            var tmp = new FetchResult();
            var nodes = ReadAll(ct, company, TallySchema.VoucherType, AllFrom(co), AllTo(), tmp);
            if (numbering != null)
                foreach (var n in nodes)
                {
                    string nm = TallyClient.ObjName(n);
                    if (nm != "") numbering[nm] = n.Val("NUMBERINGMETHOD");
                }
            var parents = ParentMap(nodes);
            var o = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in parents.Keys) o[name] = Top(parents, name);
            return o;
        }

        static object Yn(Node n, string tag)
        {
            var c = n.Child(tag);
            if (c == null) return DBNull.Value;
            var v = Util.Clean(c.Text);
            return v == "" ? (object)DBNull.Value : Util.Yes(v);
        }

        /// <summary>Converts one Tally voucher into rows of the 8 voucher tables. Replaces an earlier copy with the same GUID.</summary>
        static bool AddVoucher(DataSet ds, Node n, string companyGuid, long lastMaxID, Dictionary<string, string> baseTypes, long after,
                               out long masterID, out bool isNew)
        {
            masterID = 0;
            isNew = false;
            string guid = n.Val("GUID");
            if (guid == "") return false;
            long alter = Util.Atoi64(n.Val("ALTERID"));
            if (after > 0 && alter <= after) return false;
            masterID = Util.Atoi64(n.Val("MASTERID"));
            isNew = masterID > lastMaxID;

            var vt = ds.Tables[TallySchema.Voucher];
            var old = vt.Rows.Find(guid);
            if (old != null) RemoveVoucher(ds, guid);

            string type = Util.FirstNonEmpty(n.Val("VOUCHERTYPENAME"), n.Attr("VCHTYPE"));
            string bt;
            if (!baseTypes.TryGetValue(type, out bt)) bt = type;

            var h = vt.NewRow();
            h["CompanyGUID"] = companyGuid;
            h["GUID"] = guid;
            h["MasterID"] = masterID;
            h["AlterID"] = alter;
            h["RowState"] = isNew ? "New" : "Changed";
            h["Date"] = Util.DbDate(Util.ParseDate(n.Val("DATE")));
            h["EffectiveDate"] = Util.DbDate(Util.ParseDate(n.Val("EFFECTIVEDATE")));
            h["VoucherTypeName"] = type;
            h["BaseVoucherType"] = bt;
            h["VoucherNumber"] = n.Val("VOUCHERNUMBER");
            h["Reference"] = n.Val("REFERENCE");
            h["ReferenceDate"] = Util.DbDate(Util.ParseDate(n.Val("REFERENCEDATE")));
            h["Narration"] = n.Val("NARRATION");
            h["PartyLedgerName"] = n.Val("PARTYLEDGERNAME");
            h["PartyGSTIN"] = n.Val("PARTYGSTIN");
            h["PlaceOfSupply"] = n.Val("PLACEOFSUPPLY");
            h["IsCancelled"] = Yn(n, "ISCANCELLED");
            h["IsOptional"] = Yn(n, "ISOPTIONAL");
            h["IsPostDated"] = Yn(n, "ISPOSTDATED");   // 1.7.13: post-dated vouchers do not count in Tally's balances
            h["IsInvoice"] = Yn(n, "ISINVOICE");
            h["PersistedView"] = n.Val("PERSISTEDVIEW");

            decimal ledgerSum = 0, ledgerDr = 0, accSum = 0, accDr = 0;
            var lt = ds.Tables[TallySchema.VoucherLedger];
            var ledgers = n.List("ALLLEDGERENTRIES");
            if (ledgers.Count == 0) ledgers = n.List("LEDGERENTRIES");
            int line = 0;
            foreach (var le in ledgers)
            {
                string name = le.Val("LEDGERNAME");
                if (name == "") continue;
                line++;
                decimal amt = Util.ParseAmount(le.Val("AMOUNT"));
                ledgerSum += amt;
                if (amt < 0) ledgerDr -= amt;
                object dp = Yn(le, "ISDEEMEDPOSITIVE");
                if (dp == DBNull.Value) dp = amt < 0;
                lt.Rows.Add(companyGuid, guid, line, name, amt, dp, Yn(le, "ISPARTYLEDGER"));

                int bl = 0;
                foreach (var b in le.List("BILLALLOCATIONS"))
                {
                    if (b.Val("NAME") == "" && b.Val("AMOUNT") == "") continue;
                    ds.Tables[TallySchema.VoucherBill].Rows.Add(companyGuid, guid, line, ++bl, b.Val("NAME"), b.Val("BILLTYPE"), Util.ParseAmount(b.Val("AMOUNT")));
                }
                int cl = 0;
                foreach (var cat in le.List("CATEGORYALLOCATIONS"))
                    foreach (var cc in cat.List("COSTCENTREALLOCATIONS"))
                    {
                        if (cc.Val("NAME") == "") continue;
                        ds.Tables[TallySchema.VoucherCostCentre].Rows.Add(companyGuid, guid, line, ++cl, cat.Val("CATEGORY"), cc.Val("NAME"), Util.ParseAmount(cc.Val("AMOUNT")));
                    }
                int bk = 0;
                foreach (var b in le.List("BANKALLOCATIONS"))
                {
                    string num = b.Val("INSTRUMENTNUMBER"), tt = b.Val("TRANSACTIONTYPE");
                    var d = Util.ParseDate(b.Val("INSTRUMENTDATE"));
                    if (num == "" && tt == "" && !d.HasValue) continue;
                    ds.Tables[TallySchema.VoucherBank].Rows.Add(companyGuid, guid, line, ++bk, num, Util.DbDate(d), tt);
                }
            }

            var items = n.List("ALLINVENTORYENTRIES");
            if (items.Count == 0) items = n.List("INVENTORYENTRIES");
            int il = 0;
            foreach (var ie in items)
            {
                string name = ie.Val("STOCKITEMNAME");
                if (name == "") continue;
                il++;
                string unit, bu, ru;
                decimal q = Util.ParseQty(ie.Val("ACTUALQTY"), out unit);
                decimal bq = Util.ParseQty(ie.Val("BILLEDQTY"), out bu);
                decimal rate = Util.ParseRate(ie.Val("RATE"), out ru);
                decimal amt = Util.ParseAmount(ie.Val("AMOUNT"));
                object dp = Yn(ie, "ISDEEMEDPOSITIVE");
                if (dp == DBNull.Value) dp = amt < 0;
                string disc = ie.Val("DISCOUNT");
                ds.Tables[TallySchema.VoucherInventory].Rows.Add(companyGuid, guid, il, name, q, bq, Util.FirstNonEmpty(unit, bu, ru), rate, ru,
                    disc == "" ? (object)DBNull.Value : Util.ParseAmount(disc), amt, dp);
                int btl = 0;
                foreach (var b in ie.List("BATCHALLOCATIONS"))
                {
                    string gd = b.Val("GODOWNNAME"), bn = b.Val("BATCHNAME");
                    if (gd == "" && bn == "") continue;
                    string u2;
                    ds.Tables[TallySchema.VoucherBatch].Rows.Add(companyGuid, guid, il, ++btl, gd, bn, Util.ParseQty(b.Val("ACTUALQTY"), out u2),
                        b.Val("AMOUNT") == "" ? (object)DBNull.Value : Util.ParseAmount(b.Val("AMOUNT")));
                }
                int al = 0;
                foreach (var a in ie.List("ACCOUNTINGALLOCATIONS"))
                {
                    string led = a.Val("LEDGERNAME");
                    if (led == "") continue;
                    decimal aa = Util.ParseAmount(a.Val("AMOUNT"));
                    accSum += aa;
                    if (aa < 0) accDr -= aa;
                    ds.Tables[TallySchema.VoucherInvAccounting].Rows.Add(companyGuid, guid, il, ++al, led, aa);
                }
            }

            // Voucher value = its debit total. Some releases repeat an item's sales/purchase ledger in the ledger entries:
            // then the ledger entries already balance and the item allocations must not be counted twice.
            bool ledgersComplete = ledgerSum == 0 && ledgers.Count > 0;
            h["Amount"] = ledgersComplete ? ledgerDr : ledgerDr + accDr;
            vt.Rows.Add(h);
            return true;
        }

        static void RemoveVoucher(DataSet ds, string guid)
        {
            foreach (var tn in TallySchema.VoucherTables)
            {
                var t = ds.Tables[tn];
                string col = tn == TallySchema.Voucher ? "GUID" : "VoucherGUID";
                for (int i = t.Rows.Count - 1; i >= 0; i--)
                    if (Util.EqualFold(t.Rows[i][col] as string, guid)) t.Rows.RemoveAt(i);
            }
        }
    }
}
