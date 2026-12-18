using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading;

namespace TallySync
{
    public sealed partial class TallySyncService
    {
        public const string Sales = "Sales", Purchase = "Purchase", DebitNote = "Debit Note", CreditNote = "Credit Note", Journal = "Journal";

        /// <summary>The five types with their own button; every other base type (Payment, Receipt, Contra...) is "other".</summary>
        public static readonly string[] MainTypes = { Sales, Purchase, DebitNote, CreditNote, Journal };

        public PushResult PushSales(string company, DataSet push, CancellationToken ct) { return PushVouchers(company, push, new[] { Sales }, false, ct); }
        public PushResult PushPurchase(string company, DataSet push, CancellationToken ct) { return PushVouchers(company, push, new[] { Purchase }, false, ct); }
        public PushResult PushDebitNotes(string company, DataSet push, CancellationToken ct) { return PushVouchers(company, push, new[] { DebitNote }, false, ct); }
        public PushResult PushCreditNotes(string company, DataSet push, CancellationToken ct) { return PushVouchers(company, push, new[] { CreditNote }, false, ct); }
        public PushResult PushJournals(string company, DataSet push, CancellationToken ct) { return PushVouchers(company, push, new[] { Journal }, false, ct); }

        /// <summary>Payment, Receipt, Contra and every other type not covered by the five buttons above.</summary>
        public PushResult PushOtherVouchers(string company, DataSet push, CancellationToken ct) { return PushVouchers(company, push, MainTypes, true, ct); }

        /// <summary>Ledgers first, then all vouchers.</summary>
        public PushResult PushAll(string company, DataSet push, CancellationToken ct)
        {
            var res = PushLedgers(company, push, ct);
            res.Add(PushVouchers(company, push, null, false, ct));
            return res;
        }

        // ------------------------------------------------------------ one voucher assembled from the push tables

        sealed class PLine
        {
            public DataRow Row;
            public string Ledger = "";
            public decimal Amount;
            public bool Deemed;
            public bool? IsParty;
            public List<DataRow> Bills = new List<DataRow>(), Costs = new List<DataRow>(), Banks = new List<DataRow>();
        }

        sealed class PItem
        {
            public DataRow Row;
            public string Item = "";
            public decimal Amount;
            public bool Deemed;
            public List<DataRow> Batches = new List<DataRow>(), Accs = new List<DataRow>();
            /// <summary>1.7.19: the ledger of each row of <see cref="Accs"/> (same order) as Tally names it - what is sent to Tally.</summary>
            public List<string> AccLedgers = new List<string>();
        }

        sealed class PVoucher
        {
            public DataRow H;
            public string PushID = "", RemoteID = "", Type = "", Base = "", Number = "", Party = "";
            public DateTime Date;
            public List<PLine> Lines = new List<PLine>();
            public List<PItem> Items = new List<PItem>();
            /// <summary>ledger -> expected net amount, for matching the voucher Tally created</summary>
            public Dictionary<string, decimal> Expected = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        }

        static Dictionary<string, List<DataRow>> ByPushID(DataSet ds, string table)
        {
            var m = new Dictionary<string, List<DataRow>>(StringComparer.OrdinalIgnoreCase);
            if (!ds.Tables.Contains(table)) return m;
            foreach (DataRow r in ds.Tables[table].Rows)
            {
                string id = Util.Str(r, "PushID");
                if (id == "") continue;
                List<DataRow> l;
                if (!m.TryGetValue(id, out l)) m[id] = l = new List<DataRow>();
                l.Add(r);
            }
            return m;
        }

        static List<DataRow> Get(Dictionary<string, List<DataRow>> m, string id)
        {
            List<DataRow> l;
            return m.TryGetValue(id, out l) ? l : new List<DataRow>();
        }

        static List<DataRow> Ordered(IEnumerable<DataRow> rows, string col)
        {
            return rows.OrderBy(r => Util.Long(r, col)).ToList();
        }

        static List<DataRow> OfLine(List<DataRow> rows, string col, long line)
        {
            return Ordered(rows.Where(r => Util.Long(r, col) == line), col);
        }

        /// <summary>
        /// Pushes the vouchers of the push DataSet whose base type is in types (all when null; with except=true all others).
        /// The base type comes from BaseVoucherType or, when empty, from the voucher type in Tally.
        /// </summary>
        public PushResult PushVouchers(string company, DataSet push, string[] types, bool except, CancellationToken ct)
        {
            var res = new PushResult();
            if (push == null || !push.Tables.Contains(TallySchema.Voucher)) return res;
            TallySchema.EnsurePushColumns(push);
            var ht = push.Tables[TallySchema.Voucher];
            var pending = new List<DataRow>();
            foreach (DataRow r in ht.Rows) if (ToSend(r)) pending.Add(r);
            if (pending.Count == 0) { Info("Vouchers: nothing to push"); return res; }

            var co = Tally.Company(ct, company);
            bool anyItems = push.Tables.Contains(TallySchema.VoucherInventory) && push.Tables[TallySchema.VoucherInventory].Rows.Count > 0;
            var lk = SharedLookups ?? LoadLookups(ct, co, anyItems);
            lastAltVch = co.AltVchId;

            // pick the rows of the requested types
            var todo = new List<DataRow>();
            foreach (var r in pending)
            {
                string bt = Util.Str(r, "BaseVoucherType");
                string vt = Util.Str(r, "VoucherTypeName");
                if (bt == "" && !lk.VoucherTypes.TryGetValue(vt, out bt)) bt = "";
                bt = CanonicalBase(bt);
                bool inList = types == null || types.Any(x => Util.EqualFold(x, bt));
                bool wanted = types == null || (except ? !inList : inList);
                if (bt == "" && types != null && !except) wanted = false;
                if (wanted) todo.Add(r);
            }
            string label = types == null ? "all vouchers" : (except ? "other vouchers" : string.Join(", ", types));
            if (todo.Count == 0) { Info("Vouchers (" + label + "): nothing to push"); return res; }

            var idx = new Dictionary<string, Dictionary<string, List<DataRow>>>();
            foreach (var tn in TallySchema.VoucherTables) if (tn != TallySchema.Voucher) idx[tn] = ByPushID(push, tn);

            // assemble and check each voucher
            var ready = new List<PVoucher>();
            var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in todo)
            {
                PVoucher v;
                string err = Assemble(h, co, lk, idx, out v);
                if (err == "" && v.Number != "")
                {
                    string key = v.Type + "|" + v.Number + "|" + v.Date.ToString("yyyyMMdd");
                    if (keys.ContainsKey(key)) err = "Same voucher type, number and date as PushID " + keys[key] + " in this push.";
                    else keys[key] = v.PushID;
                }
                string code = err != "" ? "ValidationFailed" : "";
                if (err == "" && v.Number != "" && BlockNumberedIntoAutomatic)
                {
                    string nm;
                    if (lk.Numbering.TryGetValue(v.Type, out nm) && IsAutomaticNumbering(nm))
                    {
                        err = "Voucher type '" + v.Type + "' uses " + nm + " numbering in Tally: Tally would give this voucher its own number instead of " +
                              v.Number + ". Not sent (BlockNumberedPushIntoAutomatic = true). Use a voucher type with Manual or Automatic (Manual Override) numbering.";
                        code = "NumberingWouldChange";
                    }
                }
                if (err != "") { Result(h, TallySchema.StatusFailed, err, 0, ""); Code(h, code, "None"); Util.Set(h, "TallyVoucherNumber", DBNull.Value); res.Failed++; continue; }
                ready.Add(v);
            }

            // never create a voucher twice: look for each one in Tally first
            if (ready.Count > 0)
            {
                Step("Checking Tally for vouchers already entered", 0, 0);
                var existing = ExistingVouchers(ct, co, ready);
                var keep = new List<PVoucher>();
                foreach (var v in ready)
                {
                    TallyVoucher tv = existing.FirstOrDefault(e => Util.EqualFold(e.GUID, v.RemoteID));
                    string how = "RemoteId";
                    if (tv == null)
                    {
                        tv = existing.FirstOrDefault(e => v.Number != "" && e.Date == v.Date && Util.EqualFold(e.Type, v.Type) && Util.EqualFold(e.Number, v.Number));
                        how = "Number";
                    }
                    if (tv == null) { keep.Add(v); continue; }
                    Result(v.H, TallySchema.StatusDuplicate, "Already in Tally: " + tv.Type + " " + tv.Number + " dated " + tv.Date.ToString("dd-MM-yyyy") + ".", tv.MasterID, tv.GUID);
                    Code(v.H, how == "RemoteId" ? "AlreadyInTallyByRemoteId" : "MatchingVoucherNotOurs", how);
                    Util.Set(v.H, "TallyVoucherNumber", tv.Number);
                    res.Duplicate++;
                }
                ready = keep;

                // Balantro connector: a voucher without a number that was sent before (CheckAmounts = true) may already be in
                // Tally from a run whose result was lost. It is recognised by its REMOTEID above; as a second guard, a voucher of
                // the same type and date with the same ledgers and amounts also counts as already there.
                var recheck = ready.Where(v => v.Number == "" && v.H.Table.Columns.Contains("CheckAmounts") && Util.Bool(v.H, "CheckAmounts") == true).ToList();
                if (recheck.Count > 0)
                {
                    var full = ExistingVouchersFull(ct, co, recheck);
                    keep = new List<PVoucher>();
                    foreach (var v in ready)
                    {
                        TallyVoucher tv = null;
                        if (recheck.Contains(v))
                            tv = full.FirstOrDefault(e => e.Date == v.Date && Util.EqualFold(e.Type, v.Type) && SameAmounts(v.Expected, e.Amounts));
                        if (tv == null) { keep.Add(v); continue; }
                        Result(v.H, TallySchema.StatusDuplicate, "Tally already has a " + tv.Type + " dated " + tv.Date.ToString("dd-MM-yyyy") + " with the same ledgers and amounts (number " + tv.Number + ").", tv.MasterID, tv.GUID);
                        Code(v.H, Util.EqualFold(tv.GUID, v.RemoteID) ? "AlreadyInTallyByRemoteId" : "MatchingVoucherNotOurs", "Amounts");
                        Util.Set(v.H, "TallyVoucherNumber", tv.Number);
                        res.Duplicate++;
                    }
                    ready = keep;
                }
            }

            for (int i = 0; i < ready.Count; i += PushBatchSize)
            {
                var part = ready.GetRange(i, Math.Min(PushBatchSize, ready.Count - i));
                Step("Sending " + label + " to Tally", i, ready.Count);
                SendVouchers(ct, co, part, lk, res);
            }
            Step("Vouchers pushed", ready.Count, ready.Count);
            Info("Vouchers (" + label + "): " + res);
            return res;
        }

        /// <summary>The XML that would be sent to Tally for one push voucher (nothing is sent). Useful when Tally rejects an entry.</summary>
        public string PreviewVoucherXml(string company, DataSet push, string pushId, CancellationToken ct)
        {
            var co = Tally.Company(ct, company);
            var lk = LoadLookups(ct, co, true);
            var h = push.Tables[TallySchema.Voucher].Rows.Cast<DataRow>().FirstOrDefault(r => Util.EqualFold(Util.Str(r, "PushID"), pushId));
            if (h == null) throw new TallySyncException("PushID " + pushId + " is not in the Voucher table.");
            var idx = new Dictionary<string, Dictionary<string, List<DataRow>>>();
            foreach (var tn in TallySchema.VoucherTables) if (tn != TallySchema.Voucher) idx[tn] = ByPushID(push, tn);
            PVoucher v;
            string err = Assemble(h, co, lk, idx, out v);
            if (err != "") throw new TallySyncException(err);
            return VoucherXml(v, lk);
        }

        internal static string CanonicalBase(string b)
        {
            b = (b ?? "").Trim();
            foreach (var t in new[] { Sales, Purchase, DebitNote, CreditNote, Journal, "Payment", "Receipt", "Contra" })
                if (Util.EqualFold(t, b)) return t;
            if (Util.EqualFold(b, "JV") || Util.EqualFold(b, "Journal Voucher")) return Journal;
            return b;
        }

        static bool IsInvoiceBase(string b) { return b == Sales || b == Purchase || b == DebitNote || b == CreditNote; }

        /// <summary>Reads the rows of one voucher and checks them. Returns "" or what is wrong.</summary>
        string Assemble(DataRow h, TallyCompany co, TallyLookups lk, Dictionary<string, Dictionary<string, List<DataRow>>> idx, out PVoucher v)
        {
            v = new PVoucher { H = h, PushID = Util.Str(h, "PushID"), Type = Util.Str(h, "VoucherTypeName"), Number = Util.Str(h, "VoucherNumber"),
                               Party = Util.Str(h, "PartyLedgerName") };
            if (v.PushID == "") return "PushID is empty.";
            v.RemoteID = co.GUID + "-TS-" + v.PushID;
            var d = Util.Date(h, "Date");
            if (!d.HasValue) return "Date is empty or not a date.";
            v.Date = d.Value;
            if (co.BooksFrom.HasValue && v.Date < co.BooksFrom.Value) return "Date " + v.Date.ToString("dd-MM-yyyy") + " is before the books beginning date of the company.";
            if (v.Type == "") return "VoucherTypeName is empty.";
            string bt;
            if (!lk.VoucherTypes.TryGetValue(v.Type, out bt)) return "Voucher type '" + v.Type + "' does not exist in Tally.";
            v.Base = CanonicalBase(Util.FirstNonEmpty(Util.Str(h, "BaseVoucherType"), bt));
            if (v.Party != "")
            {
                string tn, perr = ResolveLedgerName(lk, v.Party, "Party ledger", out tn);   // 1.7.19
                if (perr != "") return perr;
                v.Party = tn;
            }

            var lines = Ordered(Get(idx[TallySchema.VoucherLedger], v.PushID), "LedgerLine");
            var bills = Get(idx[TallySchema.VoucherBill], v.PushID);
            var costs = Get(idx[TallySchema.VoucherCostCentre], v.PushID);
            var banks = Get(idx[TallySchema.VoucherBank], v.PushID);
            int n = 0;
            foreach (var r in lines)
            {
                n++;
                var l = new PLine { Row = r, Ledger = Util.Str(r, "LedgerName"), Amount = Util.Dec(r, "Amount"), IsParty = Util.Bool(r, "IsPartyLedger") };
                if (l.Ledger == "") return "Ledger line " + n + ": LedgerName is empty.";
                {
                    string tn, lerr = ResolveLedgerName(lk, l.Ledger, "Ledger", out tn);   // 1.7.19
                    if (lerr != "") return lerr;
                    l.Ledger = tn;
                }
                var dp = Util.Bool(r, "IsDeemedPositive");
                l.Deemed = dp.HasValue ? dp.Value : l.Amount < 0;
                long ln = Util.Long(r, "LedgerLine");
                l.Bills = OfLine(bills, "LedgerLine", ln);
                l.Costs = OfLine(costs, "LedgerLine", ln);
                l.Banks = OfLine(banks, "LedgerLine", ln);
                v.Lines.Add(l);
            }

            var items = Ordered(Get(idx[TallySchema.VoucherInventory], v.PushID), "ItemLine");
            var batches = Get(idx[TallySchema.VoucherBatch], v.PushID);
            var accs = Get(idx[TallySchema.VoucherInvAccounting], v.PushID);
            n = 0;
            foreach (var r in items)
            {
                n++;
                var it = new PItem { Row = r, Item = Util.Str(r, "StockItemName"), Amount = Util.Dec(r, "Amount") };
                if (it.Item == "") return "Item line " + n + ": StockItemName is empty.";
                if (!lk.StockItems.Contains(it.Item)) return "Stock item '" + it.Item + "' does not exist in Tally.";
                var dp = Util.Bool(r, "IsDeemedPositive");
                it.Deemed = dp.HasValue ? dp.Value : it.Amount < 0;
                long ln = Util.Long(r, "ItemLine");
                it.Batches = OfLine(batches, "ItemLine", ln);
                it.Accs = OfLine(accs, "ItemLine", ln);
                if (it.Accs.Count == 0) return "Item '" + it.Item + "' has no sales/purchase ledger (add a VoucherInvAccounting row for ItemLine " + ln + ").";
                foreach (var a in it.Accs)
                {
                    string tn, aerr = ResolveLedgerName(lk, Util.Str(a, "LedgerName"), "Ledger", out tn);   // 1.7.19
                    if (aerr != "") return aerr;
                    it.AccLedgers.Add(tn);
                }
                v.Items.Add(it);
            }
            if (v.Lines.Count == 0 && v.Items.Count == 0) return "The voucher has no ledger lines (VoucherLedger rows with this PushID).";

            // Pulled item invoices of some releases repeat the item's ledger in the ledger lines; the item allocations then carry it.
            decimal ledgerSum = v.Lines.Sum(l => l.Amount);
            decimal accSum = v.Items.Sum(i => i.Accs.Sum(a => Util.Dec(a, "Amount")));
            if (v.Items.Count > 0 && ledgerSum == 0 && accSum != 0)
            {
                var accLedgers = new HashSet<string>(v.Items.SelectMany(i => i.AccLedgers), StringComparer.OrdinalIgnoreCase);
                v.Lines = v.Lines.Where(l => !accLedgers.Contains(l.Ledger)).ToList();
                ledgerSum = v.Lines.Sum(l => l.Amount);
            }
            decimal total = ledgerSum + accSum;
            if (Math.Abs(total) >= 0.01m)
                return "Debit and credit do not match: the amounts add up to " + Util.AmountText(total) + " instead of 0 (debit is negative, credit positive).";

            foreach (var l in v.Lines) AddExpected(v.Expected, l.Ledger, l.Amount);
            foreach (var it in v.Items)
                for (int i = 0; i < it.Accs.Count; i++) AddExpected(v.Expected, it.AccLedgers[i], Util.Dec(it.Accs[i], "Amount"));
            return "";
        }

        /// <summary>
        /// 1.7.19: the ledger name to send to Tally for <paramref name="name"/> (see <see cref="TallyLookups.ResolveLedger"/>), or the
        /// reason it cannot be sent. The messages for a missing ledger are the same as before 1.7.19. Each name is written to the log
        /// once per run when it is found only by ignoring upper / lower case and spaces, when it is missing, or when it is ambiguous.
        /// </summary>
        string ResolveLedgerName(TallyLookups lk, string name, string what, out string tallyName)
        {
            string problem, n = (name ?? "").Trim();
            var li = lk.ResolveLedger(n, out tallyName, out problem);
            string where = "Tally company \"" + lk.Company + "\"";
            if (li == null)
            {
                if (problem != "")
                {
                    if (lk.Logged.Add("ambiguous|" + n)) Info("Ledger lookup: '" + n + "' in " + where + ": " + problem);
                    return problem;
                }
                if (lk.Logged.Add("missing|" + n))
                    Info("Ledger lookup: '" + n + "' (spaces shown as \u00B7: " + TallyLookups.ShowSpaces(n) + ") is not a ledger name or alias in " + where +
                         " (" + lk.Ledgers.Count + " ledger names and aliases read from Tally), also not when upper / lower case and spaces are ignored.");
                return what + " '" + n + "' does not exist in Tally.";
            }
            if (!string.Equals(tallyName, n, StringComparison.Ordinal) && lk.Logged.Add("spacing|" + n))
                Info("Ledger lookup: '" + n + "' from Balantro (" + TallyLookups.ShowSpaces(n) + ") is the ledger '" + tallyName + "' (" + TallyLookups.ShowSpaces(tallyName) +
                     ") in " + where + ", GUID " + (li.GUID == "" ? "-" : li.GUID) + ", master id " + li.MasterID + ", group '" + li.Parent +
                     "'. The names differ only in upper / lower case or spaces; the entry is sent to Tally with Tally's name.");
            return "";
        }

        static void AddExpected(Dictionary<string, decimal> m, string k, decimal v)
        {
            decimal o;
            m.TryGetValue(k, out o);
            m[k] = o + v;
        }

        // ------------------------------------------------------------ voucher XML

        static string QtyText(decimal q, string unit)
        {
            string s = Util.NumText(Math.Abs(q));
            return unit != "" ? " " + s + " " + unit : s;
        }

        /// <summary>The &lt;VOUCHER&gt; element for one assembled voucher.</summary>
        string VoucherXml(PVoucher v, TallyLookups lk)
        {
            var h = v.H;
            bool invoice = v.Items.Count > 0;
            string view = invoice ? "Invoice Voucher View" : "Accounting Voucher View";
            string date = Util.TallyDate(v.Date);
            var ed = Util.Date(h, "EffectiveDate");
            var b = new StringBuilder();
            b.Append("<VOUCHER REMOTEID=\"" + Util.Esc(v.RemoteID) + "\" VCHTYPE=\"" + Util.Esc(v.Type) + "\" ACTION=\"Create\" OBJVIEW=\"" + view + "\">");
            b.Append("<DATE>" + date + "</DATE><EFFECTIVEDATE>" + Util.TallyDate(ed.HasValue ? ed.Value : v.Date) + "</EFFECTIVEDATE>");
            b.Append("<VOUCHERTYPENAME>" + Util.Esc(v.Type) + "</VOUCHERTYPENAME><PERSISTEDVIEW>" + view + "</PERSISTEDVIEW>");
            if (v.Number != "") b.Append("<VOUCHERNUMBER>" + Util.Esc(v.Number) + "</VOUCHERNUMBER>");
            string s;
            if ((s = Util.Str(h, "Reference")) != "") b.Append("<REFERENCE>" + Util.Esc(s) + "</REFERENCE>");
            var rd = Util.Date(h, "ReferenceDate");
            if (rd.HasValue) b.Append("<REFERENCEDATE>" + Util.TallyDate(rd.Value) + "</REFERENCEDATE>");
            if ((s = Util.Str(h, "Narration")) != "") b.Append("<NARRATION>" + Util.Esc(s) + "</NARRATION>");
            if (v.Party != "") b.Append("<PARTYLEDGERNAME>" + Util.Esc(v.Party) + "</PARTYLEDGERNAME>");
            b.Append("<ISINVOICE>" + Util.YesNo(invoice) + "</ISINVOICE>");
            var opt = Util.Bool(h, "IsOptional");
            if (opt == true) b.Append("<ISOPTIONAL>Yes</ISOPTIONAL>");
            if (IsInvoiceBase(v.Base) && v.Party != "") b.Append(PartyGST(v, lk));

            string tag = invoice ? "LEDGERENTRIES.LIST" : "ALLLEDGERENTRIES.LIST";
            foreach (var l in v.Lines)
            {
                bool isParty = l.IsParty.HasValue ? l.IsParty.Value : (v.Party != "" && Util.EqualFold(l.Ledger, v.Party));
                string amt = Util.AmountText(l.Amount);
                b.Append("<" + tag + "><LEDGERNAME>" + Util.Esc(l.Ledger) + "</LEDGERNAME><ISDEEMEDPOSITIVE>" + Util.YesNo(l.Deemed) +
                         "</ISDEEMEDPOSITIVE><ISPARTYLEDGER>" + Util.YesNo(isParty) + "</ISPARTYLEDGER><AMOUNT>" + amt + "</AMOUNT>");
                if (l.Bills.Count > 0)
                {
                    foreach (var br in l.Bills)
                    {
                        string bt = Util.FirstNonEmpty(Util.Str(br, "BillType"), "New Ref");
                        string bn = Util.Str(br, "Name");
                        decimal ba = br.Table.Columns.Contains("Amount") && br["Amount"] != DBNull.Value ? Util.Dec(br, "Amount") : l.Amount;
                        b.Append("<BILLALLOCATIONS.LIST><NAME>" + Util.Esc(bn) + "</NAME><BILLTYPE>" + Util.Esc(bt) + "</BILLTYPE><AMOUNT>" + Util.AmountText(ba) + "</AMOUNT></BILLALLOCATIONS.LIST>");
                    }
                }
                else if (isParty && IsInvoiceBase(v.Base))
                {
                    // invoices of bill-wise parties open a new bill named after the invoice
                    var li = lk.Ledger(l.Ledger);
                    string rf = Util.FirstNonEmpty(Util.Str(h, "Reference"), v.Number);
                    if (li != null && li.BillWise && rf != "")
                        b.Append("<BILLALLOCATIONS.LIST><NAME>" + Util.Esc(rf) + "</NAME><BILLTYPE>New Ref</BILLTYPE><AMOUNT>" + amt + "</AMOUNT></BILLALLOCATIONS.LIST>");
                }
                foreach (var grp in l.Costs.GroupBy(c => Util.FirstNonEmpty(Util.Str(c, "Category"), "Primary Cost Category")))
                {
                    b.Append("<CATEGORYALLOCATIONS.LIST><CATEGORY>" + Util.Esc(grp.Key) + "</CATEGORY><ISDEEMEDPOSITIVE>" + Util.YesNo(l.Deemed) + "</ISDEEMEDPOSITIVE>");
                    foreach (var c in grp)
                    {
                        decimal ca = c.Table.Columns.Contains("Amount") && c["Amount"] != DBNull.Value ? Util.Dec(c, "Amount") : l.Amount;
                        b.Append("<COSTCENTREALLOCATIONS.LIST><NAME>" + Util.Esc(Util.Str(c, "Name")) + "</NAME><AMOUNT>" + Util.AmountText(ca) + "</AMOUNT></COSTCENTREALLOCATIONS.LIST>");
                    }
                    b.Append("</CATEGORYALLOCATIONS.LIST>");
                }
                foreach (var bk in l.Banks)
                {
                    b.Append("<BANKALLOCATIONS.LIST><DATE>" + date + "</DATE>");
                    var idt = Util.Date(bk, "InstrumentDate");
                    b.Append("<INSTRUMENTDATE>" + Util.TallyDate(idt.HasValue ? idt.Value : v.Date) + "</INSTRUMENTDATE>");
                    if ((s = Util.Str(bk, "TransactionType")) != "") b.Append("<TRANSACTIONTYPE>" + Util.Esc(s) + "</TRANSACTIONTYPE>");
                    if ((s = Util.Str(bk, "InstrumentNumber")) != "") b.Append("<INSTRUMENTNUMBER>" + Util.Esc(s) + "</INSTRUMENTNUMBER>");
                    if (v.Party != "") b.Append("<PAYMENTFAVOURING>" + Util.Esc(v.Party) + "</PAYMENTFAVOURING>");
                    b.Append("<AMOUNT>" + amt + "</AMOUNT></BANKALLOCATIONS.LIST>");
                }
                b.Append("</" + tag + ">");
            }

            foreach (var it in v.Items)
            {
                var r = it.Row;
                string unit = Util.Str(r, "Unit"), rateUnit = Util.FirstNonEmpty(Util.Str(r, "RateUnit"), unit);
                decimal q = Util.Dec(r, "ActualQty"), bq = Util.Dec(r, "BilledQty");
                if (bq == 0) bq = q;
                decimal rate = Util.Dec(r, "Rate");
                b.Append("<ALLINVENTORYENTRIES.LIST><STOCKITEMNAME>" + Util.Esc(it.Item) + "</STOCKITEMNAME><ISDEEMEDPOSITIVE>" + Util.YesNo(it.Deemed) + "</ISDEEMEDPOSITIVE>");
                if (rate != 0) b.Append("<RATE>" + Util.Esc(Util.NumText(rate) + (rateUnit != "" ? "/" + rateUnit : "")) + "</RATE>");
                decimal disc = Util.Dec(r, "Discount");
                if (disc != 0) b.Append("<DISCOUNT>" + Util.NumText(disc) + "</DISCOUNT>");
                b.Append("<AMOUNT>" + Util.AmountText(it.Amount) + "</AMOUNT>");
                if (q != 0) b.Append("<ACTUALQTY>" + Util.Esc(QtyText(q, unit)) + "</ACTUALQTY><BILLEDQTY>" + Util.Esc(QtyText(bq, unit)) + "</BILLEDQTY>");
                foreach (var bt in it.Batches)
                {
                    decimal bqty = Util.Dec(bt, "ActualQty");
                    if (bqty == 0) bqty = q;
                    decimal bamt = bt.Table.Columns.Contains("Amount") && bt["Amount"] != DBNull.Value ? Util.Dec(bt, "Amount") : it.Amount;
                    b.Append("<BATCHALLOCATIONS.LIST>");
                    if ((s = Util.Str(bt, "GodownName")) != "") b.Append("<GODOWNNAME>" + Util.Esc(s) + "</GODOWNNAME>");
                    b.Append("<BATCHNAME>" + Util.Esc(Util.FirstNonEmpty(Util.Str(bt, "BatchName"), "Primary Batch")) + "</BATCHNAME>");
                    b.Append("<AMOUNT>" + Util.AmountText(bamt) + "</AMOUNT>");
                    if (bqty != 0) b.Append("<ACTUALQTY>" + Util.Esc(QtyText(bqty, unit)) + "</ACTUALQTY><BILLEDQTY>" + Util.Esc(QtyText(bqty, unit)) + "</BILLEDQTY>");
                    b.Append("</BATCHALLOCATIONS.LIST>");
                }
                for (int ai = 0; ai < it.Accs.Count; ai++)
                {
                    var a = it.Accs[ai];
                    decimal aa = Util.Dec(a, "Amount");
                    b.Append("<ACCOUNTINGALLOCATIONS.LIST><LEDGERNAME>" + Util.Esc(it.AccLedgers[ai]) + "</LEDGERNAME><ISDEEMEDPOSITIVE>" +
                             Util.YesNo(aa < 0) + "</ISDEEMEDPOSITIVE><AMOUNT>" + Util.AmountText(aa) + "</AMOUNT></ACCOUNTINGALLOCATIONS.LIST>");
                }
                b.Append("</ALLINVENTORYENTRIES.LIST>");
            }
            b.Append("</VOUCHER>");
            return b.ToString();
        }

        /// <summary>
        /// The party's GST details on the voucher itself. GSTR-1 / GSTR-3B read them from the voucher: without them invoices
        /// land in "Uncertain Transactions" (GST Registration Details of the Party are invalid or not specified).
        /// </summary>
        static string PartyGST(PVoucher v, TallyLookups lk)
        {
            var p = lk.Ledger(v.Party) ?? new LedgerInfo();
            string gstin = Util.FirstNonEmpty(Util.Str(v.H, "PartyGSTIN"), p.GSTIN).Trim().ToUpperInvariant();
            string state = Util.FirstNonEmpty(p.State, GstStates.FromGSTIN(gstin));
            string regType = p.RegType;
            if (regType == "" && gstin != "") regType = "Regular";
            string pos = Util.Str(v.H, "PlaceOfSupply");
            if (pos == "")
            {
                bool inter = v.Lines.Any(l => Util.Lower(l.Ledger).Contains("igst") || Util.Lower(l.Ledger).Contains("integrated"));
                if (v.Base == Sales || v.Base == CreditNote || !inter) pos = state;
            }
            string name = Util.Esc(v.Party);
            var b = new StringBuilder();
            if (regType != "") b.Append("<GSTREGISTRATIONTYPE>" + Util.Esc(regType) + "</GSTREGISTRATIONTYPE>");
            if (state != "") b.Append("<STATENAME>" + Util.Esc(state) + "</STATENAME>");
            b.Append("<COUNTRYOFRESIDENCE>India</COUNTRYOFRESIDENCE>");
            if (gstin != "") b.Append("<PARTYGSTIN>" + Util.Esc(gstin) + "</PARTYGSTIN>");
            if (pos != "") b.Append("<PLACEOFSUPPLY>" + Util.Esc(pos) + "</PLACEOFSUPPLY>");
            b.Append("<PARTYNAME>" + name + "</PARTYNAME><PARTYMAILINGNAME>" + name + "</PARTYMAILINGNAME><BASICBASEPARTYNAME>" + name + "</BASICBASEPARTYNAME>");
            if (v.Base == Sales || v.Base == DebitNote)
            {
                b.Append("<BASICBUYERNAME>" + name + "</BASICBUYERNAME><CONSIGNEEMAILINGNAME>" + name + "</CONSIGNEEMAILINGNAME>");
                if (gstin != "") b.Append("<CONSIGNEEGSTIN>" + Util.Esc(gstin) + "</CONSIGNEEGSTIN>");
                if (state != "") b.Append("<CONSIGNEESTATENAME>" + Util.Esc(state) + "</CONSIGNEESTATENAME><CONSIGNEECOUNTRYNAME>India</CONSIGNEECOUNTRYNAME>");
            }
            return b.ToString();
        }

        // ------------------------------------------------------------ sending and confirming

        /// <summary>A voucher as read back from Tally.</summary>
        internal sealed class TallyVoucher
        {
            public string GUID = "", Type = "", Number = "", Reference = "";
            public long MasterID;
            public DateTime Date;
            public Dictionary<string, decimal> Amounts = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        }

        static TallyVoucher ReadTallyVoucher(Node n, bool withAmounts)
        {
            var d = Util.ParseDate(n.Val("DATE"));
            var tv = new TallyVoucher
            {
                GUID = n.Val("GUID"), Type = Util.FirstNonEmpty(n.Val("VOUCHERTYPENAME"), n.Attr("VCHTYPE")), Number = n.Val("VOUCHERNUMBER"), Reference = n.Val("REFERENCE"),
                MasterID = Util.Atoi64(n.Val("MASTERID")), Date = d.HasValue ? d.Value : DateTime.MinValue,
            };
            if (!withAmounts) return tv;
            var ledgers = n.List("ALLLEDGERENTRIES");
            if (ledgers.Count == 0) ledgers = n.List("LEDGERENTRIES");
            var led = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            var acc = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            decimal ls = 0;
            foreach (var le in ledgers)
            {
                if (le.Val("LEDGERNAME") == "") continue;
                decimal a = Util.ParseAmount(le.Val("AMOUNT"));
                ls += a;
                AddExpected(led, le.Val("LEDGERNAME"), a);
            }
            var items = n.List("ALLINVENTORYENTRIES");
            if (items.Count == 0) items = n.List("INVENTORYENTRIES");
            foreach (var ie in items)
                foreach (var a in ie.List("ACCOUNTINGALLOCATIONS"))
                    if (a.Val("LEDGERNAME") != "") AddExpected(acc, a.Val("LEDGERNAME"), Util.ParseAmount(a.Val("AMOUNT")));
            foreach (var kv in led) AddExpected(tv.Amounts, kv.Key, kv.Value);
            // when the ledger entries already balance they include the item ledgers: do not count them twice
            if (!(ls == 0 && ledgers.Count > 0 && acc.Count > 0))
                foreach (var kv in acc) AddExpected(tv.Amounts, kv.Key, kv.Value);
            return tv;
        }

        static bool SameAmounts(Dictionary<string, decimal> a, Dictionary<string, decimal> b)
        {
            var keys = new HashSet<string>(a.Keys, StringComparer.OrdinalIgnoreCase);
            keys.UnionWith(b.Keys);
            foreach (var k in keys)
            {
                decimal x, y;
                a.TryGetValue(k, out x);
                b.TryGetValue(k, out y);
                if (Math.Abs(x - y) >= 0.01m) return false;
            }
            return true;
        }

        /// <summary>Vouchers in Tally in the date range of the list (identity only).</summary>
        List<TallyVoucher> ExistingVouchers(CancellationToken ct, TallyCompany co, List<PVoucher> list)
        {
            var o = new List<TallyVoucher>();
            if (list.Count == 0) return o;
            // one request per month that has vouchers keeps each answer small
            foreach (var month in list.Select(v => new DateTime(v.Date.Year, v.Date.Month, 1)).Distinct().OrderBy(x => x))
            {
                List<TallyVoucher> got;
                if (ExistingCache != null && ExistingCache.TryGetValue(month, out got)) { o.AddRange(got); continue; }
                got = new List<TallyVoucher>();
                Tally.Stream(ct, TallyClient.CollectionRequest(co.Name, "Voucher", VoucherIDFetch, "", month, month.AddMonths(1).AddDays(-1)), n =>
                {
                    var tv = ReadTallyVoucher(n, false);
                    if (tv.GUID != "") got.Add(tv);
                });
                if (ExistingCache != null) ExistingCache[month] = got;
                o.AddRange(got);
            }
            return o;
        }

        /// <summary>
        /// Sends a batch, then reads back what Tally created and pairs each voucher with its push row
        /// (by REMOTEID/GUID, then type + number + date, then type + date + ledger amounts).
        /// Vouchers Tally rejected are sent again one by one to get each one's own error; they provably were not created.
        /// </summary>
        void SendVouchers(CancellationToken ct, TallyCompany co, List<PVoucher> part, TallyLookups lk, PushResult res)
        {
            // the counter where the previous read-back ended; a counter that is older only widens the read-back range (still matched by REMOTEID)
            long before = lastAltVch >= 0 ? lastAltVch : Tally.Company(ct, co.Name).AltVchId;
            var xml = new StringBuilder();
            foreach (var v in part) xml.Append(VoucherXml(v, lk));
            ImportResult ir;
            try { ir = Tally.Import(ct, TallyClient.ImportRequest(co.Name, "Vouchers", xml.ToString())); }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested || ex is OperationCanceledException) throw;
                ir = new ImportResult();
                ir.LineErrors.Add(ex.Message);
            }

            Dictionary<string, string> how;
            var matched = ReadBack(ct, co, before, part, out how);
            var unmatched = new List<PVoucher>();
            foreach (var v in part)
            {
                TallyVoucher tv;
                if (matched.TryGetValue(v.PushID, out tv))
                {
                    RememberCreated(tv);
                    Result(v.H, TallySchema.StatusDone, "", tv.MasterID, tv.GUID);
                    Code(v.H, "Created", how[v.PushID]);
                    Util.Set(v.H, "TallyVoucherNumber", tv.Number);
                    res.Done++;
                }
                else unmatched.Add(v);
            }
            if (unmatched.Count == 0) return;

            if (ir.Clean() && ir.Created >= part.Count)
            {
                ForgetMonths(unmatched);
                foreach (var v in unmatched)
                {
                    Result(v.H, TallySchema.StatusDone, "Tally reported it created; it could not be read back to confirm the voucher number.", 0, "");
                    Code(v.H, "CreatedNotConfirmed", "None");
                    res.Done++;
                }
                return;
            }
            if (part.Count == 1)
            {
                string msg = ir.ErrorText();
                Result(part[0].H, TallySchema.StatusFailed, Friendly(msg == "" ? "Tally did not create the voucher." : msg), 0, "");
                Code(part[0].H, "TallyRejected", "None");
                Util.Set(part[0].H, "TallyVoucherNumber", DBNull.Value);
                res.Failed++;
                return;
            }
            if (matched.Count < ir.Created)
            {
                ForgetMonths(unmatched);
                // Tally created more than we could confirm: retrying could duplicate, so stop here for these rows
                foreach (var v in unmatched)
                {
                    Result(v.H, TallySchema.StatusFailed, "Tally created " + ir.Created + " of this batch but only " + matched.Count +
                           " could be confirmed. Check Tally for this voucher. It is NOT sent again automatically: use Confirm from Tally on the website (Push History).", 0, "");
                    Code(v.H, "BatchUnconfirmed", "None");
                    res.Failed++;
                }
                return;
            }
            foreach (var v in unmatched) SendVouchers(ct, co, new List<PVoucher> { v }, lk, res);
        }

        /// <summary>A voucher this push created (confirmed by read-back): the cached month list must contain it for the next kinds.</summary>
        void RememberCreated(TallyVoucher tv)
        {
            if (ExistingCache == null) return;
            List<TallyVoucher> l;
            if (ExistingCache.TryGetValue(new DateTime(tv.Date.Year, tv.Date.Month, 1), out l)) l.Add(tv);
        }

        /// <summary>Tally may hold vouchers we could not confirm: read those months again next time.</summary>
        void ForgetMonths(List<PVoucher> list)
        {
            if (ExistingCache == null) return;
            foreach (var v in list) ExistingCache.Remove(new DateTime(v.Date.Year, v.Date.Month, 1));
        }

        /// <summary>Vouchers in Tally on the dates of the list, with their ledger amounts.</summary>
        List<TallyVoucher> ExistingVouchersFull(CancellationToken ct, TallyCompany co, List<PVoucher> list)
        {
            var o = new List<TallyVoucher>();
            foreach (var day in list.Select(v => v.Date.Date).Distinct().OrderBy(x => x))
            {
                Tally.Stream(ct, TallyClient.CollectionRequest(co.Name, "Voucher", VoucherFetch, "", day, day), n =>
                {
                    var tv = ReadTallyVoucher(n, true);
                    if (tv.GUID != "") o.Add(tv);
                });
            }
            return o;
        }

        Dictionary<string, TallyVoucher> ReadBack(CancellationToken ct, TallyCompany co, long after, List<PVoucher> part, out Dictionary<string, string> how)
        {
            var o = new Dictionary<string, TallyVoucher>(StringComparer.OrdinalIgnoreCase);
            var method = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            how = method;
            long now = Tally.Company(ct, co.Name).AltVchId;
            lastAltVch = now;
            if (now <= after) return o;
            DateTime from = part.Min(v => v.Date), to = part.Max(v => v.Date);
            var found = new List<TallyVoucher>();
            Tally.Stream(ct, TallyClient.CollectionRequest(co.Name, "Voucher", VoucherFetch, "$AlterID > " + after + " AND $AlterID <= " + now, from, to), n =>
            {
                var tv = ReadTallyVoucher(n, true);
                if (tv.GUID != "") found.Add(tv);
            });
            var used = new HashSet<TallyVoucher>();
            Func<string, Func<PVoucher, TallyVoucher, bool>, bool> pass = (name, match) =>
            {
                foreach (var v in part)
                {
                    if (o.ContainsKey(v.PushID)) continue;
                    foreach (var tv in found)
                    {
                        if (used.Contains(tv) || !match(v, tv)) continue;
                        used.Add(tv);
                        o[v.PushID] = tv;
                        method[v.PushID] = name;
                        break;
                    }
                }
                return true;
            };
            pass("RemoteId", (v, tv) => Util.EqualFold(tv.GUID, v.RemoteID));
            pass("Number", (v, tv) => v.Number != "" && tv.Date == v.Date && Util.EqualFold(tv.Type, v.Type) && Util.EqualFold(tv.Number, v.Number) && SameAmounts(v.Expected, tv.Amounts));
            // 1.7.0: unnumbered kinds (Purchase, Debit Note, Journal, Bank) carry the Balantro number in Reference
            pass("Reference", (v, tv) => v.Number == "" && Util.Str(v.H, "Reference") != "" && Util.EqualFold(tv.Reference, Util.Str(v.H, "Reference"))
                                         && tv.Date == v.Date && Util.EqualFold(tv.Type, v.Type) && SameAmounts(v.Expected, tv.Amounts));
            pass("Amounts", (v, tv) => tv.Date == v.Date && Util.EqualFold(tv.Type, v.Type) && (v.Number == "" || Util.EqualFold(tv.Number, v.Number)) && SameAmounts(v.Expected, tv.Amounts));
            return o;
        }
    }
}
