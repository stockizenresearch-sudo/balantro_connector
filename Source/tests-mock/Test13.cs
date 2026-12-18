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
/// 1.3 tests: the faster pull (saved state, voucher counts, daily stock only for days that can change) must give
/// exactly the same Balantro rows as the 1.2 way (every day asked, full deleted check) after every kind of change in Tally.
/// The reference is always a NEW empty store pulled the 1.2 way at that moment.
/// </summary>
public static class Test13
{
    const string Guid1 = "a1b2c3d4-0000-4c1e-9f00-000000000001";
    const string Company = "Shah Traders Pvt Ltd";
    static readonly StringBuilder Out = new StringBuilder();
    static int pass, fail;
    static readonly CancellationToken None = CancellationToken.None;
    static readonly HttpClient http = new HttpClient();
    static string stateDir;

    static void Check(string id, string name, bool ok, string detail = "")
    {
        if (ok) pass++; else fail++;
        Out.AppendLine((ok ? "PASS " : "FAIL ") + id + "  " + name + (detail != "" ? "   [" + detail + "]" : ""));
    }
    static void Note(string s) { Out.AppendLine("     " + s); }
    static string Mock(int port, string what) { return http.PostAsync("http://localhost:" + port + "/mock/" + what, new StringContent("")).Result.Content.ReadAsStringAsync().Result.Trim(); }
    static string Stats(int port) { return http.GetStringAsync("http://localhost:" + port + "/mock/stats?reset=1").Result.Trim(); }
    static int StockRequests(string stats)
    {
        int i = stats.IndexOf("\"Report:Stock Summary\":");
        if (i < 0) return 0;
        i += "\"Report:Stock Summary\":".Length;
        int j = i; while (j < stats.Length && char.IsDigit(stats[j])) j++;
        return int.Parse(stats.Substring(i, j - i));
    }
    static string Counts(SyncReport r) { return string.Join(", ", r.Counts.Select(c => c.Key + "=" + c.Value)) + (r.Errors.Count > 0 ? " | errors: " + string.Join(" / ", r.Errors) : "") + (r.Warnings.Count > 0 ? " | warnings: " + string.Join(" / ", r.Warnings) : ""); }

    static MemoryStore NewStore()
    {
        var st = new MemoryStore();
        st.Users.Add(new PartyInfo { Id = 101, Name = "Shah Traders (demo client)", Guid = Guid1 });
        st.OperatorRows[501] = Tuple.Create("DataEntryOperator", true);
        st.Assigned.Add(Tuple.Create(101, 501L));
        return st;
    }
    static AuthSession Deo() { return AuthSession.ForTest(501, "deo@demo.test", "DataEntryOperator", TimeSpan.FromHours(1)); }

    /// <summary>fast = 1.3 defaults with saved state; otherwise exactly the 1.2 behaviour.</summary>
    static Connector Conn(MemoryStore st, int port, bool fast)
    {
        var c = new Connector(st, new TallyClient("localhost", port), Deo(), new AuthPolicy());
        if (fast) { c.UseSavedState = true; c.StateFolder = stateDir; c.StockVerifyDays = 3; c.Log += m => { if (m.IndexOf("aily stock", StringComparison.OrdinalIgnoreCase) >= 0 || m.IndexOf("state", StringComparison.OrdinalIgnoreCase) >= 0 || m.IndexOf("Deleted check", StringComparison.OrdinalIgnoreCase) >= 0) Note("log: " + m); }; }
        else { c.UseSavedState = false; c.DailyStockEveryDay = true; c.StateFolder = null; }
        return c;
    }

    // ---------------------------------------------------------------- comparison
    static List<string> Snap(MemoryStore st, int yearId)
    {
        var lg = st.LedgerRows.ToDictionary(l => l.Id, l => l.Guid);
        var o = new List<string>();
        foreach (var v in st.Vch.Where(v => v.YearId == yearId))
            o.Add("VCH " + v.Guid + "|" + (lg.ContainsKey(v.LedgerId) ? lg[v.LedgerId] : "?" + v.LedgerId) + "|" + v.VchType + "|" + v.VchNo + "|" + v.DateText + "|" + v.Dr + "|" + v.Cr + "|" + v.Running);
        foreach (var t in st.Daily.Where(t => t.Item2 == yearId)) o.Add("DAY " + t.Item3.ToString("yyyy-MM-dd") + "|" + t.Item4);
        foreach (var t in st.OpClRows.Where(t => t.Item2 == yearId)) o.Add("OPCL " + (lg.ContainsKey(t.Item3.LedgerId) ? lg[t.Item3.LedgerId] : "?") + "|" + t.Item3.Opening + "|" + t.Item3.Closing);
        o.Sort(StringComparer.Ordinal);
        return o;
    }

    static string Diff(List<string> a, List<string> b)
    {
        var sa = new HashSet<string>(a); var sb = new HashSet<string>(b);
        var onlyA = a.Where(x => !sb.Contains(x)).ToList(); var onlyB = b.Where(x => !sa.Contains(x)).ToList();
        int dupA = a.Count - sa.Count, dupB = b.Count - sb.Count;
        if (onlyA.Count == 0 && onlyB.Count == 0 && dupA == dupB) return "";
        return "1.3 only: " + onlyA.Count + " (" + string.Join("; ", onlyA.Take(2)) + "), 1.2 only: " + onlyB.Count + " (" + string.Join("; ", onlyB.Take(2)) + "), duplicates " + dupA + "/" + dupB;
    }

    /// <summary>A new empty store pulled the 1.2 way, now.</summary>
    static List<string> Reference(int port, string year, out int rows)
    {
        var st = NewStore();
        var c = Conn(st, port, false);
        var s = c.Open(Company, None);
        c.PullMasters(s, false, None);
        if (year != "2023-2024") { c.SelectYear(s, "2023-2024"); c.PullVouchers(s, None); }
        var y = c.SelectYear(s, year);
        var r1 = c.PullVouchers(s, None);
        var r2 = c.PullDailyStock(s, null, None);
        if (!r1.Ok || !r2.Ok) throw new Exception("reference pull failed: " + Counts(r1) + " / " + Counts(r2));
        var snap = Snap(st, y.Id);
        rows = snap.Count;
        return snap;
    }

    public static string Run(int port, int noCountPort)
    {
        try { RunAll(port, noCountPort); }
        catch (Exception ex) { fail++; Out.AppendLine("FAIL  test run stopped: " + ex); }
        Out.AppendLine();
        Out.AppendLine("RESULT: " + pass + " passed, " + fail + " failed");
        return Out.ToString();
    }

    static void Step(string id, string what, int port, MemoryStore st, Connector c, Session s, YearInfo y, Func<SyncReport, int, string> extra = null, string only = null)
    {
        Stats(port);
        var rv = c.PullVouchers(s, None);
        var rd = c.PullDailyStock(s, null, None);
        int stock = StockRequests(Stats(port));
        int n;
        var refSnap = Reference(port, y.StrYear, out n);
        Stats(port);
        var mine = Snap(st, y.Id);
        if (only != null) { mine = mine.Where(x => x.StartsWith(only)).ToList(); refSnap = refSnap.Where(x => x.StartsWith(only)).ToList(); n = refSnap.Count; }
        string d = Diff(mine, refSnap);
        string more = extra != null ? extra(rd, stock) : "";
        Check(id, what + (only == null ? ": VchHistory, LedgerOpClBalance and DailyStock identical to a fresh 1.2-way pull" : ": DailyStock identical to a fresh 1.2-way pull"),
              rv.Ok && rd.Ok && d == "" && more == "",
              (d != "" ? d + " | " : "") + (more != "" ? more + " | " : "") + n + " rows compared; " + stock + " Stock Summary requests (1.2: 366); " + Counts(rv) + " || " + Counts(rd));
    }

    static void RunAll(int port, int noCountPort)
    {
        stateDir = Path.Combine(Path.GetTempPath(), "btc-state-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stateDir);
        Out.AppendLine("== T11 Version 1.3 fast pull compared with the 1.2 way (simulated Tally on port " + port + ", state folder " + stateDir + ")");

        var st = NewStore();
        var c = Conn(st, port, true);
        var s = c.Open(Company, None);
        c.PullMasters(s, false, None);
        // earlier years first, as a user does (opening balances)
        foreach (var yn in new[] { "2023-2024" }) { c.SelectYear(s, yn); c.PullVouchers(s, None); }
        var y = c.SelectYear(s, "2024-2025");

        Step("T11.1", "First 1.3 pull of 2024-2025 (no saved state yet)", port, st, c, s, y);
        Step("T11.2", "Nothing changed in Tally", port, st, c, s, y, (r, req) => req > 10 ? "too many Stock Summary requests: " + req : r.Get("Days saved") != 0 ? "rows written although nothing changed" : "");

        Note("mock: " + Mock(port, "edit2425"));
        Step("T11.3", "Older sales invoice edited (+1 unit)", port, st, c, s, y, (r, req) => req >= 366 ? "every day was asked" : "");
        Note("mock: " + Mock(port, "delete2425"));
        Step("T11.4", "Older voucher deleted (Tally's AltVchId does not change)", port, st, c, s, y);
        Note("mock: " + Mock(port, "swap2425"));
        Step("T11.5", "One voucher deleted and one added: the voucher count stays the same", port, st, c, s, y);
        Note("mock: " + Mock(port, "move2425"));
        Step("T11.6", "Voucher moved to an earlier date", port, st, c, s, y);
        Note("mock: " + Mock(port, "edititem"));
        Step("T11.7", "Stock item master changed (opening value)", port, st, c, s, y);

        // DailyStock rows changed in the database by someone else: the saved state no longer matches -> full
        var tamper = st.Daily.First(t => t.Item2 == y.Id && t.Item3 == new DateTime(2024, 9, 10));
        st.Daily.Remove(tamper);
        st.Daily.Add(Tuple.Create(tamper.Item1, tamper.Item2, tamper.Item3, tamper.Item4 + 1234m));
        Step("T11.8", "A DailyStock row changed in the database outside the connector", port, st, c, s, y);
        st.Daily.RemoveAll(t => t.Item2 == y.Id && t.Item3 == new DateTime(2024, 9, 11));
        Step("T11.9", "A DailyStock row deleted in the database", port, st, c, s, y);

        foreach (var f in Directory.GetFiles(stateDir)) File.WriteAllText(f, "garbage");
        Step("T11.10", "Saved state files damaged", port, st, c, s, y);

        Note("mock: " + Mock(port, "edititemsilent"));
        Step("T11.11", "Tally changed in a way no AlterID shows (simulated): the daily stock sample check finds it and every day is asked again", port, st, c, s, y,
             (r, req) => req < 366 ? "expected the full 1.2 recompute, got " + req + " requests" : r.Warnings.Count == 0 ? "no warning" : "", "DAY ");
        // (ledger balances: such a change is impossible in real Tally - every master change raises AltMstId - and balances are read from Tally at least every 24 h)

        c.FullCheckHours = 0;
        Step("T11.11b", "...and when the regular full check is due (DeletedCheckFullEveryHours) everything is read again", port, st, c, s, y);
        c.FullCheckHours = 24;
        Step("T11.12", "Settings ForceFullCheck (screen: Full check)", port, st, Force(c), s, y);
        c.ForceFullCheck = false;

        // vouchers of another year changed: 2023-2024 edit changes the opening of 2024-2025
        Note("mock: " + Mock(port, "edit"));
        foreach (var yn in new[] { "2023-2024", "2025-2026" }) { c.SelectYear(s, yn); c.PullVouchers(s, None); }
        y = c.SelectYear(s, "2024-2025");
        Step("T11.13", "A voucher of any year edited (random), all years pulled again", port, st, c, s, y);

        // Pull All in 1.3
        Note("mock: " + Mock(port, "delete2425"));
        Stats(port);
        var ra = c.PullAll(s, None);
        int nn; var rs = Reference(port, "2024-2025", out nn);
        string dd = Diff(Snap(st, y.Id), rs);
        Check("T11.14", "Pull All after a delete: identical to a fresh 1.2-way pull", ra.Ok && dd == "", dd + " " + Counts(ra));

        // Tally without the count method (older release / TDL refused): always the full check, still correct
        Out.AppendLine("== T12 Tally that does not answer the voucher count (port " + noCountPort + ", -no-count)");
        var st2 = NewStore();
        var c2 = Conn(st2, noCountPort, true);
        var s2 = c2.Open(Company, None);
        c2.PullMasters(s2, false, None);
        c2.SelectYear(s2, "2023-2024"); c2.PullVouchers(s2, None);
        var y2 = c2.SelectYear(s2, "2024-2025");
        Step("T12.1", "First pull", noCountPort, st2, c2, s2, y2);
        Note("mock: " + Mock(noCountPort, "delete2425"));
        Step("T12.2", "Older voucher deleted, no count available", noCountPort, st2, c2, s2, y2);
        Note("mock: " + Mock(noCountPort, "swap2425"));
        Step("T12.3", "Delete + add, no count available", noCountPort, st2, c2, s2, y2);

        // the 1.2 options still work the 1.2 way
        Out.AppendLine("== T13 Options kept from 1.2");
        var c3 = Conn(st, port, true);
        c3.DailyStockEveryDay = true;
        Stats(port);
        var r3 = c3.PullDailyStock(s, null, None);
        int q3 = StockRequests(Stats(port));
        Check("T13.1", "DailyStockMode = EveryDay asks Tally for every day (as 1.2)", r3.Ok && q3 == 366 && r3.Get("Days saved") == 366, q3 + " requests");
        Stats(port);
        var r4 = c.PullDailyStock(s, new DateTime(2025, 3, 1), None);
        int q4 = StockRequests(Stats(port));
        Check("T13.2", "'Daily stock only from' a date asks every day from that date (as 1.2)", r4.Ok && q4 == 31 && r4.Get("Days saved") == 31 && st.Daily.Count(t => t.Item2 == y.Id) == 366, q4 + " requests");
        int m; var rr = Reference(port, "2024-2025", out m);
        Check("T13.3", "...and the rows are still identical to a fresh 1.2-way pull", Diff(Snap(st, y.Id), rr) == "", Diff(Snap(st, y.Id), rr));
        // after a from-date run the state is gone -> next fast run works out all voucher days
        Step("T13.4", "Fast run after a 'from date' run", port, st, c, s, y);

        try { Directory.Delete(stateDir, true); } catch { }
    }

    /// <summary>1.3.1: Tally in Educational mode refuses most dates with the misleading "Voucher date is missing".</summary>
    public static string RunEdu(int port)
    {
        Out.Clear(); pass = 0; fail = 0;
        try
        {
            Out.AppendLine("== T14 Tally in Educational mode (simulated, port " + port + ", -edu): only the 1st, 2nd and 31st are accepted");
            var st = NewStore();
            var c = Conn(st, port, true);
            var s = c.Open(Company, None);
            c.PullMasters(s, false, None);
            c.SelectYear(s, "2025-2026");
            TestRunnerSeed.Seed(st, 0);
            var r = c.PushAll(s, false, None);
            var dateIssues = r.Issues.Where(i => i.Message.Contains("Voucher date is missing")).ToList();
            Check("T14.1", "Entries dated 10-09-2025 fail with Tally's message plus the connector's explanation (date sent, Educational mode)",
                  dateIssues.Count > 0 && dateIssues.All(i => i.Status == "Failed" && i.Message.Contains("the date 10-09-2025 was sent") && i.Message.Contains("Educational")),
                  dateIssues.Count + " entries; e.g. " + (dateIssues.Count > 0 ? dateIssues[0].Message : Counts(r)));
            Check("T14.2", "None of them is marked Synced", dateIssues.All(i => Convert.ToString(st.Header(i.Kind).Rows.Cast<System.Data.DataRow>().First(x => i.Kind + "-" + x["id"] == i.Key)["status"]) == "Failed"));
            var row = st.Header(PushKind.Sales).Rows.Cast<System.Data.DataRow>().First(x => Convert.ToInt64(x["id"]) == 1);
            row["date"] = new DateTime(2025, 9, 1);
            // 1.7.0: the retry is requested and approved on the website, then run by the Connector
            long req = st.WebsiteRequest(s.Party.Id, s.Company.GUID, PushKind.Sales, 1, "Retry", 501);
            st.WebsiteApprove(req, 902);
            var r2 = c.RunApprovedRetries(s, None);
            Check("T14.3", "The same entry dated 01-09-2025 is accepted (approved retry)", Convert.ToString(row["status"]) == "Synced", Counts(r2));
        }
        catch (Exception ex) { fail++; Out.AppendLine("FAIL  test run stopped: " + ex); }
        Out.AppendLine();
        Out.AppendLine("RESULT: " + pass + " passed, " + fail + " failed");
        return Out.ToString();
    }

    static Connector Force(Connector c) { c.ForceFullCheck = true; return c; }
}
