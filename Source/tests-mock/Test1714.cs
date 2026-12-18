using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using BalantroConnector.Auth;
using BalantroConnector.Store;
using BalantroConnector.Sync;
using TallySync;

/// <summary>
/// 1.7.14 MOCK tests: non-accounting vouchers decided by Tally's ledger balances (NonAccountingProof).
/// The simulated Tally (mocktally -per-year N) leaves vouchers marked NonAcc out of its ledger balances and stock, like Tally does
/// for orders. Added in 2025-26: Sales Order, Purchase Order, a custom type derived from Sales Order, a Receipt type with "Order" in
/// its name, a Delivery Note that this company posts to ledgers (Tally counts it), a post-dated payment Tally counts and one it does not.
/// They are NOT tests against real TallyPrime or SQL Server.
/// </summary>
public static class Test1714
{
    const string Guid1 = "a1b2c3d4-0000-4c1e-9f00-000000000001";
    const string Company = "Shah Traders Pvt Ltd";
    static readonly StringBuilder Out = new StringBuilder();
    static int pass, fail;
    static readonly CancellationToken None = CancellationToken.None;
    static readonly HttpClient http = new HttpClient();
    static int port;

    static void Check(string id, string name, bool ok, string detail = "")
    {
        if (ok) pass++; else fail++;
        Out.AppendLine((ok ? "PASS " : "FAIL ") + id + "  " + name + (detail != "" ? "   [" + detail + "]" : ""));
    }
    static void Note(string s) { Out.AppendLine("     " + s); }
    static string Mock(string what) { return http.PostAsync("http://localhost:" + port + "/mock/" + what, new StringContent("")).Result.Content.ReadAsStringAsync().Result.Trim(); }
    static string Counts(SyncReport r) { return string.Join(", ", r.Counts.Select(c => c.Key + "=" + c.Value)) + (r.Errors.Count > 0 ? " | errors: " + string.Join(" / ", r.Errors) : ""); }

    static MemoryStore NewStore()
    {
        var st = new MemoryStore();
        st.Users.Add(new PartyInfo { Id = 101, Name = "Shah Traders (demo client)", Guid = Guid1 });
        st.OperatorRows[501] = Tuple.Create("DataEntryOperator", true);
        st.Assigned.Add(Tuple.Create(101, 501L));
        return st;
    }
    static AuthSession Deo() { return AuthSession.ForTest(501, "deo@demo.test", "DataEntryOperator", TimeSpan.FromHours(2)); }

    static Connector Conn(MemoryStore st, string stateDir, string mode, bool proof = true)
    {
        var c = new Connector(st, new TallyClient("localhost", port), Deo(), new AuthPolicy());
        c.UseSavedState = true;
        c.StateFolder = stateDir;
        c.NonAccountingMode = mode;
        c.NonAccountingRequireProof = proof;
        c.SettingsFile = "(test)";
        return c;
    }

    static string FreshDir(string name)
    {
        string d = Path.Combine(Path.GetTempPath(), "btc1714-" + name, "State");
        string root = Path.GetDirectoryName(d);
        if (Directory.Exists(root)) Directory.Delete(root, true);
        return d;
    }

    static bool Stored(MemoryStore st, int yearId, string g) { return st.Vch.Any(v => v.YearId == yearId && v.Guid == g); }
    static int Lines(MemoryStore st, int yearId, string g) { return st.Vch.Count(v => v.YearId == yearId && v.Guid == g); }
    static List<ItemIssue> NA(SyncReport r, string status) { return r.Issues.Where(i => i.Kind == "Non-accounting" && i.Status == status).ToList(); }
    static string Keys(IEnumerable<ItemIssue> l) { return string.Join(" ", l.Select(i => i.Key.Substring(Math.Max(0, i.Key.Length - 4))).OrderBy(x => x)); }
    static string Short(string g) { return g.Substring(g.Length - 4); }
    static string Snap(MemoryStore st, int yearId)
    {
        return string.Join("\n", st.Vch.Where(v => v.YearId == yearId).Select(v => v.Guid + "|" + v.LedgerId + "|" + v.Dr + "|" + v.Cr + "|" + v.Running + "|" + v.AlterId).OrderBy(x => x, StringComparer.Ordinal));
    }

    /// <summary>every ledger: the running balance of its last line = Tally's closing (what the website shows as the ledger closing)</summary>
    static string RunningVsClosing(MemoryStore st, int yearId)
    {
        var bad = new List<string>();
        foreach (var kv in st.OpCl(101, yearId))
        {
            var last = st.Vch.Where(v => v.YearId == yearId && v.LedgerId == kv.Key)
                             .Select(v => new { v, d = Dates.ParseVchText(v.DateText) }).OrderBy(x => x.d).ThenBy(x => x.v.Id).Select(x => x.v).LastOrDefault();
            decimal end = last == null ? kv.Value.Opening : (last.Running ?? decimal.MinValue);
            var lr = st.LedgerRows.FirstOrDefault(l => l.Id == kv.Key);
            string nm = lr == null ? kv.Key.ToString() : lr.Name;
            if (nm == "Profit & Loss A/c") continue;          // Tally's P&L ledger is not opening + lines (the check against Tally skips it too)
            if (Math.Abs(end - kv.Value.Closing) >= 0.01m) bad.Add(nm + ":" + end + "/" + kv.Value.Closing);
        }
        return bad.Count == 0 ? "" : bad.Count + " ledger(s): " + string.Join(", ", bad.Take(5));
    }

    public static string Run(int mockPort)
    {
        port = mockPort;
        try { RunAll(); }
        catch (Exception ex) { fail++; Out.AppendLine("FAIL  test run stopped: " + ex); }
        Out.AppendLine();
        Out.AppendLine("RESULT: " + pass + " passed, " + fail + " failed");
        return Out.ToString();
    }

    static void RunAll()
    {
        Out.AppendLine("Balantro Tally Connector 1.7.14 - non-accounting vouchers MOCK tests " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
        Out.AppendLine("Simulated Tally on port " + port + "; in-memory store. Not real TallyPrime / SQL Server.");
        Out.AppendLine();

        // the vouchers of the scenario (2025-26), before the first pull
        string so = Mock("addspecial?kind=so&date=20250910&amt=301694");
        string po = Mock("addspecial?kind=po&date=20250815&amt=1006779");
        string soc = Mock("addspecial?kind=socustom&date=20251001&amt=55000");
        string rcpt = Mock("addspecial?kind=receiptorder&date=20250920&amt=40000");
        string dnp = Mock("addspecial?kind=dnposting&date=20250925&amt=72000");
        string pdc = Mock("addspecial?kind=pdcounted&date=20251010&amt=81000");
        string pdn = Mock("addspecial?kind=pdnot&date=20251015&amt=93000");
        Note("added in Tally: SO " + Short(so) + ", PO " + Short(po) + ", custom SO type " + Short(soc) + ", 'Order Advance Receipt' (Receipt) " + Short(rcpt) +
             ", Delivery Note posting to ledgers " + Short(dnp) + ", post-dated counted " + Short(pdc) + ", post-dated not counted " + Short(pdn));
        var candidatesTallyLeavesOut = new[] { so, po, soc, pdn };
        var mustStay = new[] { rcpt, dnp, pdc };

        // ============================================================ A. Report (the 1.7.13 default): nothing changes, the proof is shown
        Out.AppendLine("== A. Report mode");
        var st = NewStore();
        string dir = FreshDir("main");
        var c = Conn(st, dir, NonAccountingVouchers.ModeReport);
        var s = c.Open(Company, None);
        var rm = c.PullMasters(s, false, None);
        c.SelectYear(s, "2024-2025");
        var r24 = c.PullVouchers(s, None);
        int y24 = s.Year.Id;
        string snap24 = Snap(st, y24);
        Check("A.0", "2024-25 pulled; every ledger agrees with Tally", r24.Ok && r24.Get("Ledgers not matching Tally") == 0, Counts(r24));
        c.SelectYear(s, "2025-2026");
        int y25 = s.Year.Id;
        var a1 = c.PullVouchers(s, None);
        Check("A.1", "Report: every voucher stored as read (the 7 added included)", a1.Ok && candidatesTallyLeavesOut.Concat(mustStay).All(g => Stored(st, y25, g)), Counts(a1));
        Check("A.2", "Report: ledgers touched by the vouchers Tally leaves out do not agree with Tally (as on the live site)", a1.Get("Ledgers not matching Tally") > 0, "not matching " + a1.Get("Ledgers not matching Tally"));
        var would = NA(a1, "Report: would be removed");
        Check("A.3", "Report: exactly SO, PO, custom SO type and the uncounted post-dated voucher would be removed",
              would.Count == 4 && candidatesTallyLeavesOut.All(g => would.Any(i => i.Key == g)), "would: " + Keys(would));
        var kept = NA(a1, "Report: kept");
        Check("A.4", "Report: the Delivery Note posting to ledgers and the counted post-dated voucher are kept (Tally counts them)",
              kept.Any(i => i.Key == dnp) && kept.Any(i => i.Key == pdc) && kept.All(i => i.Message.Contains("kept")), "kept: " + Keys(kept));
        Check("A.5", "'Order Advance Receipt' (base Receipt, 'Order' in its name) is not a candidate at all",
              !a1.Issues.Any(i => i.Kind == "Non-accounting" && i.Key == rcpt), "");
        Check("A.6", "The settings in force are logged in the run (mode, types, post-dated, settings file, version)",
              a1.Issues.Any(i => i.Kind == "Settings" && i.Message.Contains("NonAccountingVouchers = Report") && i.Message.Contains("settings file")), "");
        var anyWould = would.FirstOrDefault();
        if (anyWould != null) Note("example: " + anyWould.Message);
        string runA = RunningVsClosing(st, y25);
        Note("Report mode, before the fix: ledgers whose last running balance differs from Tally's closing: " + (runA == "" ? "none" : runA));
        Check("A.7", "2024-25 rows not changed by the 2025-26 runs", Snap(st, y24) == snap24, "");

        // ============================================================ B. Exclude with proof
        Out.AppendLine("== B. Exclude (with proof, 1.7.14 default)");
        c.NonAccountingMode = NonAccountingVouchers.ModeExclude;
        int expectLines = candidatesTallyLeavesOut.Sum(g => Lines(st, y25, g));
        var b1 = c.PullVouchers(s, None);
        var removed = NA(b1, "Removed (proven)");
        Check("B.1", "Exactly the 4 vouchers Tally leaves out are removed", removed.Count == 4 && candidatesTallyLeavesOut.All(g => !Stored(st, y25, g)), "removed: " + Keys(removed) + " | " + Counts(b1));
        Check("B.2", "Genuine vouchers untouched (Receipt named 'Order', Delivery Note posting, post-dated counted)", mustStay.All(g => Stored(st, y25, g)), "");
        Check("B.3", "Every ledger of 2025-26 agrees with Tally after the removal", b1.Ok && b1.Get("Ledgers not matching Tally") == 0, Counts(b1));
        Check("B.4", "Running balances recalculated: last running balance of every ledger = Tally closing", RunningVsClosing(st, y25) == "", RunningVsClosing(st, y25));
        var csv = Directory.GetFiles(Path.Combine(Path.GetDirectoryName(dir), "Reports"), "non-accounting-removed-*.csv");
        int csvLines = csv.Sum(f => File.ReadAllLines(f).Length - 1);
        Check("B.5", "Backup CSV written before the delete, one row per removed line", csv.Length == 1 && csvLines == expectLines && expectLines > 0,
              csv.Length + " file(s), " + csvLines + " line(s)");
        Check("B.6", "Each removal is logged with GUID, type, number, date, amount and the proof",
              removed.All(i => i.Message.Contains("GUID " + i.Key) && i.Message.Contains("dated") && i.Message.Contains("Dr ") && i.Message.Contains("Cr ") && i.Message.Contains("proven")), removed.Count > 0 ? removed[0].Message : "");
        Check("B.7", "2024-25 rows unchanged", Snap(st, y24) == snap24, "");

        // ============================================================ C. repeated / incremental runs
        Out.AppendLine("== C. Repeated runs");
        var c1 = c.PullVouchers(s, None);
        Check("C.1", "Repeated pull: nothing removed, nothing comes back, every ledger agrees", c1.Ok && NA(c1, "Removed (proven)").Count == 0 &&
              candidatesTallyLeavesOut.All(g => !Stored(st, y25, g)) && c1.Get("Ledgers not matching Tally") == 0, Counts(c1));
        Note("mock: " + Mock("setvch?guid=" + so + "&alter=1"));
        var c2 = c.PullVouchers(s, None);
        Check("C.2", "Sales Order edited in Tally: read again, stored, proven again and removed again", c2.Ok && NA(c2, "Removed (proven)").Count == 1 && !Stored(st, y25, so) &&
              c2.Get("Ledgers not matching Tally") == 0, Counts(c2));
        Note("mock: " + Mock("setvch?guid=" + pdn + "&nonacc=0&postdated=0&alter=1") + " (the post-dated payment becomes a regular payment in Tally)");
        var c3 = c.PullVouchers(s, None);
        Check("C.3", "Post-dated voucher now counted by Tally (changed): stored again, kept, every ledger agrees", c3.Ok && Stored(st, y25, pdn) &&
              c3.Get("Ledgers not matching Tally") == 0 && NA(c3, "Removed (proven)").Count == 0, Counts(c3));
        // the same change without a new AlterID: only the full check can see it
        string pdn2 = Mock("addspecial?kind=pdnot&date=20251020&amt=64000");
        var c4 = c.PullVouchers(s, None);
        Check("C.4", "Another uncounted post-dated voucher: removed (proven)", !Stored(st, y25, pdn2) && c4.Get("Ledgers not matching Tally") == 0, Counts(c4));
        Note("mock: " + Mock("setvch?guid=" + pdn2 + "&nonacc=0&postdated=0") + " (counted by Tally now, AlterID unchanged)");
        c.ForceFullCheck = true;
        var c5 = c.PullVouchers(s, None);
        c.ForceFullCheck = false;
        Check("C.5", "Full check sees it is no longer a candidate: reported as not matching and marked to be read again", c5.Get("Ledgers not matching Tally") > 0, Counts(c5));
        var c6 = c.PullVouchers(s, None);
        Check("C.6", "Next pull reads the year again: the voucher is back, every ledger agrees", c6.Ok && Stored(st, y25, pdn2) && c6.Get("Ledgers not matching Tally") == 0 &&
              c6.Warnings.Any(w => w.Contains("read again")), Counts(c6));
        Check("C.7", "Vouchers Tally leaves out stay out after the re-read", new[] { so, po, soc }.All(g => !Stored(st, y25, g)), "");

        // ============================================================ D. rollback: back to Report = everything as read from Tally
        Out.AppendLine("== D. Rollback (Report again) and back to Exclude");
        c.NonAccountingMode = NonAccountingVouchers.ModeReport;
        var d1 = c.PullVouchers(s, None);
        Check("D.1", "Setting changed back to Report: the year is read again, the removed vouchers are stored again", d1.Ok && new[] { so, po, soc }.All(g => Stored(st, y25, g)) &&
              d1.Warnings.Any(w => w.Contains("read again")), Counts(d1));
        Check("D.2", "...and the ledger check shows the order differences again (as before the fix)", d1.Get("Ledgers not matching Tally") > 0, "");
        c.NonAccountingMode = NonAccountingVouchers.ModeExclude;
        var d2 = c.PullVouchers(s, None);
        Check("D.3", "Exclude again: the same vouchers are removed again (repeatable), every ledger agrees", d2.Ok && new[] { so, po, soc }.All(g => !Stored(st, y25, g)) &&
              d2.Get("Ledgers not matching Tally") == 0, Counts(d2));
        Check("D.4", "2024-25 rows still unchanged", Snap(st, y24) == snap24, "");

        // ============================================================ E. ambiguity: two candidates with the same lines, only one left out by Tally
        Out.AppendLine("== E. Ambiguous case");
        string soA = Mock("addspecial?kind=so&date=20251101&amt=12345");
        string twin = Mock("addspecial?kind=pdcounted&date=20251102&like=" + soA);   // post-dated, counted by Tally, same ledgers and amounts
        var e1 = c.PullVouchers(s, None);
        Check("E.1", "Two candidates that would each explain the difference: neither is removed (not proven)", Stored(st, y25, soA) && Stored(st, y25, twin) &&
              NA(e1, "Kept (not proven)").Any(i => i.Key == soA && i.Message.Contains("cannot tell")), Counts(e1));
        Note("mock: " + Mock("setvch?guid=" + twin + "&delete=1") + " (the twin deleted in Tally)");
        c.ForceFullCheck = true;
        var e2 = c.PullVouchers(s, None);
        c.ForceFullCheck = false;
        Check("E.2", "After the twin is deleted in Tally: the Sales Order is proven and removed, every ledger agrees", !Stored(st, y25, soA) && !Stored(st, y25, twin) &&
              e2.Get("Ledgers not matching Tally") == 0, Counts(e2));

        // ============================================================ F. the 1.7.13 Exclude (no proof) on the same data: why the proof is needed
        Out.AppendLine("== F. 1.7.13 Exclude without proof, same Tally (for comparison only)");
        var stF = NewStore();
        var cF = Conn(stF, FreshDir("blind"), NonAccountingVouchers.ModeExclude, false);
        var sF = cF.Open(Company, None);
        cF.PullMasters(sF, false, None);
        cF.SelectYear(sF, "2025-2026");
        var f1 = cF.PullVouchers(sF, None);
        int yF = sF.Year.Id;
        Check("F.1", "Without proof the Delivery Note posting to ledgers and the counted post-dated payment are left out too", !Stored(stF, yF, dnp) && !Stored(stF, yF, pdc), Counts(f1));
        Check("F.2", "...so ledgers that Tally balances stop agreeing (the risk of switching 1.7.13 to Exclude blindly)", f1.Get("Ledgers not matching Tally") > 0, "not matching " + f1.Get("Ledgers not matching Tally"));

        // ============================================================ G. a store that fails the delete: nothing removed, nothing lost
        Out.AppendLine("== G. Safety");
        var stG = NewStore();
        string dirG = FreshDir("nobackup");
        var cG = Conn(stG, dirG, NonAccountingVouchers.ModeExclude);
        var sG = cG.Open(Company, None);
        cG.PullMasters(sG, false, None);
        cG.SelectYear(sG, "2025-2026");
        Directory.CreateDirectory(Path.GetDirectoryName(dirG));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(dirG), "Reports"), "a file where the Reports folder should be");   // the backup cannot be written
        var g1 = cG.PullVouchers(sG, None);
        int yG = sG.Year.Id;
        Check("G.1", "Backup cannot be written: nothing removed (proven vouchers stay, reported)", new[] { so, po, soc }.All(g => Stored(stG, yG, g)) &&
              NA(g1, "Not removed (no backup)").Count > 0 && stG.RemoveCalls == 0, Counts(g1));
        Check("G.2", "Off mode: nothing looked at, nothing removed", OffRun(so), "");

        // ============================================================ H. the proof alone, on the figures of company 10273, 2026-27
        Out.AppendLine("== H. Proof on the live figures (pure function, no Tally, no database)");
        ProofOnLiveFigures();
    }

    static NonAccCandidate Cand(string guid, string reason, params object[] ledgerAmounts)
    {
        var c = new NonAccCandidate { Guid = guid, Reason = reason, VchType = reason, VchNo = guid, DateText = "" };
        for (int i = 0; i + 1 < ledgerAmounts.Length; i += 2)
        {
            decimal a = Convert.ToDecimal(ledgerAmounts[i + 1]);
            c.Add(new ReconcileLine { Guid = guid, LedgerId = (int)ledgerAmounts[i], Dr = a < 0 ? a : 0, Cr = a > 0 ? a : 0 });
        }
        return c;
    }

    static void ProofOnLiveFigures()
    {
        // ledger ids: 1 Flash Solution, 2 Purchase A/c, 3 Cloud Wellness, 4 Sale A/c, 5 Input Igst, 6 Output Cgst, 7 Output Sgst, 8 Rounding Off,
        //             9 a customer, 10 Bank, 11 Profit & Loss A/c
        // differences (Balantro - Tally) found on 08-12-2026 (D3 / C1): exactly the lines of the Purchase Order and the Sales Order
        var diff = new Dictionary<int, decimal> { { 1, 1188000m }, { 2, -1006779.60m }, { 3, -356000m }, { 4, 301694.86m }, { 5, -181220.33m },
                                                  { 6, 27152.54m }, { 7, 27152.54m }, { 8, -0.01m }, { 9, 0m }, { 10, 0m } };
        var po = Cand("PO-0000ac74", "Purchase Order", 1, 1188000m, 2, -1006779.60m, 5, -181220.33m, 8, -0.07m);
        var so = Cand("SO-0000e65c", "Sales Order", 3, -356000m, 4, 301694.86m, 6, 27152.54m, 7, 27152.54m, 8, 0.06m);
        var all = new List<NonAccCandidate> { po, so };
        // 44 post-dated sales Tally counts (their ledgers agree with Tally): must be kept
        for (int i = 0; i < 44; i++) all.Add(Cand("PD-" + i, "Post-dated", 9, -1180m - i, 4, 1000m + i, 6, 90m, 7, 90m));
        all.Add(Cand("DN-zero", "Delivery Note", 4, 0m, 9, 0m));                          // a note with zero amounts
        var d = NonAccountingProof.Decide(diff, all, new[] { 11 }, null);
        var rem = d.Where(x => x.Remove).Select(x => x.Voucher.Guid).OrderBy(x => x).ToList();
        Check("H.1", "Live figures: exactly the Purchase Order and the Sales Order are proven (44 counted post-dated vouchers and a zero note kept)",
              rem.Count == 2 && rem[0] == "PO-0000ac74" && rem[1] == "SO-0000e65c" && d.Count == all.Count, string.Join(", ", rem));
        var after = new Dictionary<int, decimal>(diff);
        foreach (var x in d.Where(x => x.Remove)) foreach (var kv in x.Voucher.NetByLedger) after[kv.Key] -= kv.Value;
        Check("H.2", "...and with them left out all 8 ledgers agree with Tally to the paisa (Sales +3,01,694.86 and Purchase -10,06,779.60 gone)",
              after.Values.All(v => v == 0m), string.Join(", ", after.Select(kv => kv.Key + ":" + kv.Value)));
        Note("proof text: " + d.First(x => x.Voucher.Guid == "SO-0000e65c").Why);
        // the same figures, but the Sales Order is NOT the cause (its ledgers already agree): nothing of it may be removed
        var diff2 = new Dictionary<int, decimal>(diff);
        foreach (var k in new[] { 3, 4, 6, 7 }) diff2[k] = 0m;
        diff2[8] = -0.07m;
        var d2 = NonAccountingProof.Decide(diff2, new List<NonAccCandidate> { po, so }, new[] { 11 }, null);
        Check("H.3", "If Tally counted the Sales Order (its ledgers agree), it is kept; the Purchase Order alone is proven",
              d2.Single(x => x.Voucher.Guid == "SO-0000e65c").Remove == false && d2.Single(x => x.Voucher.Guid == "PO-0000ac74").Remove, d2.First().Why);
        // one paisa off: nothing proven
        var diff3 = new Dictionary<int, decimal>(diff);
        diff3[2] = -1006779.61m;
        var d3 = NonAccountingProof.Decide(diff3, new List<NonAccCandidate> { po, so }, new[] { 11 }, null);
        Check("H.4", "A difference one paisa away from the voucher: that voucher is not proven (exact to the paisa)",
              !d3.Single(x => x.Voucher.Guid == "PO-0000ac74").Remove, d3.Single(x => x.Voucher.Guid == "PO-0000ac74").Why);
        // a ledger with no Tally balance: cannot prove
        var diff4 = new Dictionary<int, decimal>(diff);
        diff4.Remove(5);
        var d4 = NonAccountingProof.Decide(diff4, new List<NonAccCandidate> { po }, new[] { 11 }, null);
        Check("H.5", "A voucher touching a ledger without a Tally balance is not removed", !d4[0].Remove, d4[0].Why);
    }

    static bool OffRun(string so)
    {
        var st = NewStore();
        var cc = Conn(st, FreshDir("off"), NonAccountingVouchers.ModeOff);
        var ss = cc.Open(Company, None);
        cc.PullMasters(ss, false, None);
        cc.SelectYear(ss, "2025-2026");
        var r = cc.PullVouchers(ss, None);
        return Stored(st, ss.Year.Id, so) && !r.Issues.Any(i => i.Kind == "Non-accounting") && st.RemoveCalls == 0;
    }
}
