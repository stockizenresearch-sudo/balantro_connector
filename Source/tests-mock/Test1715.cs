using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using BalantroConnector.App;
using BalantroConnector.Auth;
using BalantroConnector.Store;
using BalantroConnector.Sync;
using TallySync;

/// <summary>
/// 1.7.15 tests (MOCK: simulated Tally and simulated login API; no real TallyPrime, SQL Server or website).
///   Test1715.Run(port)   against   mocktally -port N -per-year 300
/// Nothing is deleted anywhere: the delete confirmation rules are tested as rules only.
/// </summary>
public static class Test1715
{
    static readonly StringBuilder Out = new StringBuilder();
    static int pass, fail;
    static readonly CancellationToken None = CancellationToken.None;
    const string Company = "Shah Traders Pvt Ltd";

    static void Check(string id, string name, bool ok, string detail = "")
    {
        if (ok) pass++; else fail++;
        Out.AppendLine((ok ? "PASS " : "FAIL ") + id + "  " + name + (detail != "" ? "   [" + detail + "]" : ""));
    }

    public static string Run(int port)
    {
        Out.Clear(); pass = fail = 0;
        try { Login(port); } catch (Exception ex) { Check("L*", "login tests ran", false, ex.ToString()); }
        Idle();
        Delete();
        Logs();
        try { PushRefs(port); } catch (Exception ex) { Check("P*", "push reference tests ran", false, ex.ToString()); }
        try { StockStop(port); } catch (Exception ex) { Check("S*", "daily stock stop test ran", false, ex.ToString()); }
        Out.AppendLine("RESULT " + pass + " passed, " + fail + " failed");
        return Out.ToString();
    }

    // ------------------------------------------------------------------ session: no longer cut to the API token's expiry
    static void Login(int port)
    {
        var policy = new AuthPolicy();                       // MaxSession 8 h (default of MaxSessionHours)
        var auth = new AuthService("http://localhost:" + port + "/api/v1/emp_sign_in", policy);
        var u = auth.Login("deo@demo.test", "Demo@123");     // the simulated API: expires_in 3600 and a JWT exp of +1 hour
        var len = u.ExpiresUtc - u.LoggedInUtc;
        var tok = u.TokenExpiresUtc - u.LoggedInUtc;
        Check("L1", "session lasts MaxSession (8 h), not the token's 60 minutes", Math.Abs(len.TotalMinutes - 480) < 1, len.ToString());
        Check("L2", "the token's own expiry is kept apart (about 60 minutes)", Math.Abs(tok.TotalMinutes - 60) < 2, tok.ToString());
        // a session whose token has expired but whose MaxSession has not: still valid (the operator keeps working)
        var s = AuthSession.ForTest(501, "deo@demo.test", "DataEntryOperator", TimeSpan.FromHours(8));
        s.TokenExpiresUtc = DateTime.UtcNow.AddMinutes(-5);
        Check("L3", "token expired 5 minutes ago, session still valid", s.IsValid);
        var st = new MemoryStore();
        st.Users.Add(new PartyInfo { Id = 101, Name = "Shah Traders (demo client)", Guid = "a1b2c3d4-0000-4c1e-9f00-000000000001" });
        st.OperatorRows[501] = Tuple.Create("DataEntryOperator", true);
        st.Assigned.Add(Tuple.Create(101, 501L));
        var c = new Connector(st, new TallyClient("localhost", port), s, policy);
        bool ok = true; string why = "";
        try { c.RequireLogin(101); } catch (Exception ex) { ok = false; why = ex.Message; }
        Check("L4", "RequireLogin passes after the token expired (within MaxSession)", ok, why);
        var old = AuthSession.ForTest(501, "deo@demo.test", "DataEntryOperator", TimeSpan.FromMinutes(-1));
        var c2 = new Connector(st, new TallyClient("localhost", port), old, policy);
        bool refused = false;
        try { c2.RequireLogin(101); } catch (AuthException) { refused = true; }
        Check("L5", "a session past MaxSession is still refused", refused);
        // the users-table checks still apply on every action
        st.OperatorRows[501] = Tuple.Create("DataEntryOperator", false);
        refused = false;
        try { c.RequireLogin(101); } catch (AuthException) { refused = true; }
        Check("L6", "an operator made inactive in Balantro is refused at once", refused);
    }

    // ------------------------------------------------------------------ idle logout rules
    static void Idle()
    {
        var t0 = new DateTime(2026, 12, 9, 8, 0, 0, DateTimeKind.Utc);
        var it = new IdleTracker(TimeSpan.FromMinutes(120), TimeSpan.FromMinutes(5), t0);
        Check("I1", "just logged in: active", it.Check(t0, false) == IdleTracker.State.Active);
        Check("I2", "114 min idle: active", it.Check(t0.AddMinutes(114), false) == IdleTracker.State.Active);
        Check("I3", "115 min idle: warning", it.Check(t0.AddMinutes(115), false) == IdleTracker.State.Warning);
        Check("I4", "120 min idle: log out", it.Check(t0.AddMinutes(120), false) == IdleTracker.State.LogoutNow);
        Check("I5", "120 min idle while a Pull/Push runs: wait for it (not interrupted)", it.Check(t0.AddMinutes(120), true) == IdleTracker.State.LogoutWhenActionEnds);
        Check("I6", "... and log out when it has ended", it.Check(t0.AddMinutes(185), false) == IdleTracker.State.LogoutNow);
        Check("I7", "no warning window while an action runs", it.Check(t0.AddMinutes(117), true) == IdleTracker.State.Active);
        // an operator who works (input every 10 minutes) for 5 hours, with automatic refreshes in between (no input): never logged out
        var a = new IdleTracker(TimeSpan.FromMinutes(120), TimeSpan.FromMinutes(5), t0);
        bool everOut = false;
        for (int m = 0; m <= 300; m++)
        {
            var now = t0.AddMinutes(m);
            if (m % 10 == 0) a.Input(now);
            if (a.Check(now, m % 7 == 0) != IdleTracker.State.Active) everOut = true;
        }
        Check("I8", "active for 5 hours (input every 10 min): never warned or logged out", !everOut);
        // connector left open with background work only (a pull every 15 minutes, no input): logged out at 120 minutes
        var b = new IdleTracker(TimeSpan.FromMinutes(120), TimeSpan.FromMinutes(5), t0);
        int outAt = -1;
        for (int m = 0; m <= 200 && outAt < 0; m++)
        {
            bool running = m % 15 < 2;                      // a 2-minute automatic pull every 15 minutes
            var st = b.Check(t0.AddMinutes(m), running);
            if (st == IdleTracker.State.LogoutNow) outAt = m;
        }
        Check("I9", "left open with automatic pulls only: logged out at 120-122 minutes (after the pull running at 120)", outAt >= 120 && outAt <= 122, "minute " + outAt);
        var it2 = new IdleTracker(TimeSpan.FromMinutes(120), TimeSpan.FromMinutes(5), t0);
        it2.Input(t0.AddMinutes(119));
        Check("I10", "input at 119 min: the clock starts again", it2.Check(t0.AddMinutes(200), false) == IdleTracker.State.Active && it2.Check(t0.AddMinutes(239), false) == IdleTracker.State.LogoutNow);
        var off = new IdleTracker(TimeSpan.Zero, TimeSpan.FromMinutes(5), t0);
        Check("I11", "IdleLogoutMinutes = 0: never logged out", off.Check(t0.AddDays(2), false) == IdleTracker.State.Active);
        Check("I12", "time text", IdleTracker.Text(TimeSpan.FromMinutes(120)) == "2 hours" && IdleTracker.Text(TimeSpan.FromMinutes(90)) == "90 minutes");
    }

    // ------------------------------------------------------------------ delete confirmation rules (nothing is deleted)
    static void Delete()
    {
        var none = new List<string>();
        var blocked = new List<string> { "The database login cannot see the definition of DailyStock (VIEW DEFINITION)" };
        Check("D1", "year: exact year enables", DeleteConfirm.YearOk(none, "2024-2025", "2024-2025"));
        Check("D2", "year: spaces around are ignored", DeleteConfirm.YearOk(none, "  2024-2025 ", "2024-2025"));
        Check("D3", "year: 2024-25 does not enable", !DeleteConfirm.YearOk(none, "2024-25", "2024-2025"));
        Check("D4", "year: empty does not enable", !DeleteConfirm.YearOk(none, "", "2024-2025"));
        Check("D5", "year: another year does not enable", !DeleteConfirm.YearOk(none, "2025-2026", "2024-2025"));
        Check("D6", "year: blocked never enables, even with the right year", !DeleteConfirm.YearOk(blocked, "2024-2025", "2024-2025"));
        Check("D7", "year: the reason of the block is shown next to the input", DeleteConfirm.YearHint(blocked, "", "2024-2025").Contains("VIEW DEFINITION"));
        Check("D8", "full: both texts exact enable", DeleteConfirm.FullOk(none, "FULL DELETE", "Shah Traders Pvt Ltd", "Shah Traders Pvt Ltd"));
        Check("D9", "full: lower case words do not", !DeleteConfirm.FullOk(none, "full delete", "Shah Traders Pvt Ltd", "Shah Traders Pvt Ltd"));
        Check("D10", "full: company name not exact does not", !DeleteConfirm.FullOk(none, "FULL DELETE", "Shah Traders", "Shah Traders Pvt Ltd"));
        Check("D11", "full: only one of the two does not", !DeleteConfirm.FullOk(none, "FULL DELETE", "", "Shah Traders Pvt Ltd") && !DeleteConfirm.FullOk(none, "", "Shah Traders Pvt Ltd", "Shah Traders Pvt Ltd"));
        Check("D12", "full: blocked never enables", !DeleteConfirm.FullOk(blocked, "FULL DELETE", "Shah Traders Pvt Ltd", "Shah Traders Pvt Ltd"));
        Check("D13", "full: the hint says what is still missing", DeleteConfirm.FullHint(none, "FULL DELETE", "x", "Shah Traders Pvt Ltd").Contains("company name"));
        Check("D14", "year and full rules are separate (the year text does not enable full delete)", !DeleteConfirm.FullOk(none, "2024-2025", "2024-2025", "Shah Traders Pvt Ltd"));
    }

    // ------------------------------------------------------------------ error lines: references, N/A, no secrets
    static void Logs()
    {
        var r = new VoucherRef { Operation = "PUSH", VoucherType = "Sales", Date = new DateTime(2026, 12, 9), BalantroNo = "INV-1025", BalantroRef = "sales #12345", Company = "Shah Traders" };
        string line = r.Line("Failed", "Ledger 'X' does not exist");
        Check("G1", "all labels, N/A for the Tally number not known", line.StartsWith("Operation: PUSH | Voucher Type: Sales | Voucher Date: 09-12-2026 | Balantro Voucher No: INV-1025 | Balantro Reference: sales #12345 | Tally Voucher No: N/A"), line);
        Check("G2", "status and error at the end", line.EndsWith("| Status: Failed | Error: Ledger 'X' does not exist"), line);
        string sec = LogSafe.Clean("Login failed for user. Server=10.0.0.5;Database=balantro;User Id=sa;Password=Secret123;");
        Check("G3", "connection string parts and passwords are masked", !sec.Contains("Secret123") && !sec.Contains("10.0.0.5") && !sec.Contains("User Id=sa"), sec);
        Check("G4", "a bearer token is masked", !LogSafe.Clean("Authorization: Bearer abc.def.ghi").Contains("abc.def"));
        Check("G5", "normal error text is kept", LogSafe.Clean("The SQL Server is too slow to answer") == "The SQL Server is too slow to answer");
        Check("G6", "an empty error is N/A", LogSafe.Clean("") == "N/A");
    }

    // ------------------------------------------------------------------ a real push (simulated Tally): failed entries carry their references
    static void PushRefs(int port)
    {
        var st = new MemoryStore();
        st.Users.Add(new PartyInfo { Id = 101, Name = "Shah Traders (demo client)", Guid = "a1b2c3d4-0000-4c1e-9f00-000000000001" });
        st.OperatorRows[501] = Tuple.Create("DataEntryOperator", true);
        st.Assigned.Add(Tuple.Create(101, 501L));
        var conn = new Connector(st, new TallyClient("localhost", port), AuthSession.ForTest(501, "deo@demo.test", "DataEntryOperator", TimeSpan.FromHours(2)), new AuthPolicy());
        BenchUtil.UseState(conn, "t1715");
        var s = conn.Open(Company, None);
        conn.SelectYear(s, "2025-2026");
        conn.PullMasters(s, false, None);
        TestRunnerSeed.Seed(st, 20);
        var rep = conn.PushAll(s, false, None);
        var failed = rep.Issues.Where(i => i.Status != "Synced").ToList();
        var withRef = failed.Where(i => i.Ref != null).ToList();
        Out.AppendLine("     push: " + rep.Summary());
        Check("P1", "the push produced failed entries to look at", failed.Count > 0, failed.Count + " failed");
        Check("P2", "every failed voucher entry carries its references", failed.Where(i => i.Kind != PushKind.Ledger).All(i => i.Ref != null), withRef.Count + " of " + failed.Count);
        var one = withRef.FirstOrDefault(i => i.Kind == PushKind.Sales);
        if (one != null)
        {
            string idText = one.Key.Substring(one.Key.LastIndexOf('-') + 1);
            Out.AppendLine("     key: " + one.Key);
            var row = st.Header(PushKind.Sales).Rows.Cast<System.Data.DataRow>().FirstOrDefault(x => Convert.ToString(x["id"]) == idText);
            string no = row != null && row.Table.Columns.Contains("invoice_no") ? Convert.ToString(row["invoice_no"]) : null;
            Check("P3", "Balantro number = the entry's invoice_no, reference = its id", one.Ref.BalantroNo == no && one.Ref.BalantroRef == PushKind.Title(PushKind.Sales) + " entry id " + idText && one.Ref.Operation == "PUSH",
                  one.Ref.Line(one.Status, one.Message));
            Check("P4", "voucher date and company are filled", one.Ref.Date.HasValue && one.Ref.Company.Contains(Company), one.Ref.Line(one.Status, one.Message));
            Out.AppendLine("     example: " + one.Ref.Line(one.Status, one.Message));
        }
        else Check("P3", "a failed sales entry was found", false);
    }

    // ------------------------------------------------------------------ daily stock, 1.2 method: a stopped run keeps the days already read
    static void StockStop(int port)
    {
        var st = new MemoryStore();
        st.Users.Add(new PartyInfo { Id = 101, Name = "Shah Traders (demo client)", Guid = "a1b2c3d4-0000-4c1e-9f00-000000000001" });
        st.OperatorRows[501] = Tuple.Create("DataEntryOperator", true);
        st.Assigned.Add(Tuple.Create(101, 501L));
        var conn = new Connector(st, new TallyClient("localhost", port), AuthSession.ForTest(501, "deo@demo.test", "DataEntryOperator", TimeSpan.FromHours(2)), new AuthPolicy());
        BenchUtil.UseState(conn, "t1715s");
        var s = conn.Open(Company, None);
        conn.SelectYear(s, "2024-2025");
        conn.PullMasters(s, false, None);
        conn.PullVouchers(s, None);
        conn.DailyStockEveryDay = true;
        int asked = 0;
        conn.Progress += (stage, done, total) => { if (stage.StartsWith("Stock value of")) asked = (int)done + 1; };
        var cts = new CancellationTokenSource();
        conn.Progress += (stage, done, total) => { if (done >= 45) cts.Cancel(); };
        try { conn.PullDailyStock(s, null, cts.Token); } catch (Exception) { }
        int rows = st.Daily.Count(t => t.Item1 == 101);
        Check("S1", "stopped after about 45 days: the days read are saved (not lost with the batch)", rows >= 44 && rows <= 47, rows + " rows, " + asked + " asked");
        var first = st.Daily.Where(t => t.Item1 == 101).Select(t => t.Item3).DefaultIfEmpty().Min();
        Check("S2", "they start on the day before the year", first == new DateTime(2024, 3, 31), first.ToString("yyyy-MM-dd"));
        var again = conn.PullDailyStock(s, null, None);
        Check("S3", "a new run completes the year (366 rows, no duplicates)", again.Ok && st.Daily.Count(t => t.Item1 == 101) == 366 &&
              st.Daily.Where(t => t.Item1 == 101).Select(t => t.Item3).Distinct().Count() == 366, st.Daily.Count(t => t.Item1 == 101) + " rows");
    }
}
