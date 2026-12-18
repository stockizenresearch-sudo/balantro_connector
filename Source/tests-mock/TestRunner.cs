using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using BalantroConnector.Auth;
using BalantroConnector.Store;
using BalantroConnector.Sync;
using TallySync;

/// <summary>
/// MOCK TESTS: the connector logic against the simulated Tally (mocktally) and the in-memory store.
/// They are NOT tests against real TallyPrime or SQL Server.
/// </summary>
public static class TestRunner
{
    const string Guid1 = "a1b2c3d4-0000-4c1e-9f00-000000000001";
    const string Company = "Shah Traders Pvt Ltd";
    static readonly StringBuilder Out = new StringBuilder();
    static int pass, fail;
    static readonly CancellationToken None = CancellationToken.None;
    static HttpClient http = new HttpClient();

    static void Check(string id, string name, bool ok, string detail = "")
    {
        if (ok) pass++; else fail++;
        Out.AppendLine((ok ? "PASS " : "FAIL ") + id + "  " + name + (detail != "" ? "   [" + detail + "]" : ""));
    }

    static void Note(string s) { Out.AppendLine("     " + s); }

    static string Mock(int port, string what) { return http.PostAsync("http://localhost:" + port + "/mock/" + what, new StringContent("")).Result.Content.ReadAsStringAsync().Result.Trim(); }
    static int MockCount(int port) { return int.Parse(http.GetStringAsync("http://localhost:" + port + "/mock/count").Result.Trim()); }

    static string Counts(SyncReport r) { return string.Join(", ", r.Counts.Select(c => c.Key + "=" + c.Value)) + (r.Errors.Count > 0 ? " | errors: " + string.Join(" / ", r.Errors) : ""); }

    public static string Run(int port, int plainPort)
    {
        try { RunAll(port, plainPort); }
        catch (Exception ex) { fail++; Out.AppendLine("FAIL  test run stopped: " + ex); }
        Out.AppendLine();
        Out.AppendLine("RESULT: " + pass + " passed, " + fail + " failed");
        return Out.ToString();
    }

    static MemoryStore NewStore()
    {
        var st = new MemoryStore();
        st.Users.Add(new PartyInfo { Id = 101, Name = "Shah Traders (demo client)", Guid = Guid1 });
        st.Users.Add(new PartyInfo { Id = 102, Name = "Other client", Guid = "ffffffff-0000-0000-0000-000000000000" });
        st.OperatorRows[501] = Tuple.Create("DataEntryOperator", true);
        st.OperatorRows[505] = Tuple.Create("DataEntryOperator", true);   // active, but not assigned to client 101
        st.Assigned.Add(Tuple.Create(101, 501L));
        return st;
    }

    static readonly AuthPolicy Policy = new AuthPolicy();
    static AuthSession Deo() { return AuthSession.ForTest(501, "deo@demo.test", "DataEntryOperator", TimeSpan.FromHours(1)); }

    static void AuthTests(int port)
    {
        Out.AppendLine("== T0 Login (simulated Balantro login API /api/v1/emp_sign_in)");
        var api = new AuthService("http://localhost:" + port + "/api/v1/emp_sign_in", Policy);
        AuthSession me = null;
        string err = "";
        try { me = api.Login("deo@demo.test", "Demo@123"); } catch (Exception ex) { err = ex.Message; }
        Check("T0.1", "Data Entry Operator logs in through the API", me != null && me.IsValid && me.UserId == 501 && me.Type == "DataEntryOperator" && me.ExpiresUtc > DateTime.UtcNow.AddMinutes(50), me != null ? me.ToString() + ", until " + me.ExpiresUtc.ToString("HH:mm") + " UTC" : err);
        Func<string, string, string> fail = (u, p) => { try { api.Login(u, p); return ""; } catch (AuthException ex) { return ex.Message; } };
        err = fail("deo@demo.test", "wrong");
        Check("T0.2", "Wrong password is refused with the API's message", err == "Invalid email or password", err);
        err = fail("manager@demo.test", "Demo@123");
        Check("T0.3", "A Manager (accepted by the API) is refused by the connector: Data Entry Operators only", err.StartsWith("Only DataEntryOperator users"), err);
        err = fail("remote@demo.test", "Demo@123");
        Check("T0.4", "IP not whitelisted: the API's message is shown", err.Contains("not whitelisted"), err);
        string pw = "Pa\"ss\\word";
        AuthSession q = null;
        try { q = api.Login("quote@demo.test", pw); } catch (Exception ex) { err = ex.Message; }
        Check("T0.5", "A password with quotes and backslashes is sent correctly (JSON escaped; the old code broke here)", q != null && q.UserId == 503, q != null ? "" : err);
        err = fail("", "");
        Check("T0.6", "Empty email or password is not sent", err.StartsWith("Enter your email"), err);
        err = "";
        try { new AuthService("http://localhost:9555/api/v1/emp_sign_in", Policy).Login("deo@demo.test", "Demo@123"); } catch (AuthException ex) { err = ex.Message; }
        Check("T0.7", "Login server unreachable: clear message", err.StartsWith("Cannot reach the login server"), err);

        var st = NewStore();
        err = "";
        try { new Connector(st, new TallyClient("localhost", port), null, Policy); } catch (AuthException ex) { err = ex.Message; }
        Check("T0.8", "No login, no connector", err == "Log in first.", err);

        var expired = AuthSession.ForTest(501, "deo@demo.test", "DataEntryOperator", TimeSpan.FromSeconds(-1));
        var c = new Connector(st, new TallyClient("localhost", port), expired, Policy);
        err = "";
        try { c.Companies(None); } catch (AuthException ex) { err = ex.Message; }
        Check("T0.9", "Expired login: Tally is not even asked for its companies", err.Contains("expired"), err);
        var good = new Connector(st, new TallyClient("localhost", port), Deo(), Policy);
        var s = good.Open(Company, None);
        good.SelectYear(s, "2024-2025");
        int writes = st.Writes, runs = st.RunLog.Count;
        c = new Connector(st, new TallyClient("localhost", port), expired, Policy);
        var r1 = c.PullMasters(s, false, None);
        var r2 = c.PullVouchers(s, None);
        var r3 = c.PushAll(s, false, None);
        Check("T0.10", "Expired login: Pull Masters, Pull Vouchers and Push All are refused and nothing is written (not even the run log)",
              !r1.Ok && !r2.Ok && !r3.Ok && r1.Errors[0].Contains("expired") && st.Writes == writes && st.RunLog.Count == runs && st.Ledgers(101).Count == 0, string.Join(" / ", r1.Errors));

        var other = new Connector(st, new TallyClient("localhost", port), AuthSession.ForTest(505, "other@demo.test", "DataEntryOperator", TimeSpan.FromHours(1)), Policy);
        err = "";
        try { other.Open(Company, None); } catch (AuthException ex) { err = ex.Message; }
        Check("T0.11", "An operator not assigned to this client cannot open it", err.Contains("not assigned to this client"), err);
        var sOther = new Session { Company = s.Company, Party = s.Party, Year = s.Year };
        var r4 = other.PullVouchers(sOther, None);
        Check("T0.12", "...nor pull or push for it (checked again in every run)", !r4.Ok && r4.Errors[0].Contains("not assigned") && st.Writes == writes, string.Join(" / ", r4.Errors));

        st.OperatorRows[501] = Tuple.Create("DataEntryOperator", false);
        var r5 = good.PullMasters(s, false, None);
        Check("T0.13", "Operator deactivated in Balantro after logging in: the next run is refused", !r5.Ok && r5.Errors[0].Contains("not active") && st.Writes == writes, string.Join(" / ", r5.Errors));
        st.OperatorRows[501] = Tuple.Create("Manager", true);
        var r6 = good.PullMasters(s, false, None);
        Check("T0.14", "Operator's type changed in Balantro: refused", !r6.Ok && r6.Errors[0].StartsWith("Only DataEntryOperator") && st.Writes == writes, string.Join(" / ", r6.Errors));
        st.OperatorRows[501] = Tuple.Create("DataEntryOperator", true);
        var r7 = good.PullMasters(s, false, None);
        Check("T0.15", "Valid login, active and assigned: the run goes ahead and its log names the user", r7.Ok && st.RunLog.Any(x => x[0] == "run" && x.Length > 3 && x[3] == "deo@demo.test"), r7.Summary());
    }

    static void RunAll(int port, int plainPort)
    {
        AuthTests(port);
        Out.AppendLine("Balantro Tally Connector - MOCK test run " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
        Out.AppendLine("Simulated Tally (mocktally) on port " + port + " with -keep-remoteid, and on port " + plainPort + " without; in-memory store.");
        Out.AppendLine("These results say nothing about real TallyPrime or SQL Server; see the real-environment checklist.");
        Out.AppendLine();

        var st = NewStore();
        // a GroupMaster row from the old connector without the GUID (must be adopted, not duplicated)
        st.GroupRows.Add(new GroupRec { Id = 1, Name = "Sundry Debtors", Guid = "", ParentId = 0 });
        st.GroupParty[1] = 101;
        var log = new List<string>();
        var conn = new Connector(st, new TallyClient("localhost", port), Deo(), Policy);
        conn.Log += log.Add;

        // ---------------------------------------------------------------- T1 connect
        Out.AppendLine("== T1 Connection");
        var s = conn.Open(Company, None);
        Check("T1.1", "Tally company is matched to the Balantro client by GUID", s.Party.Id == 101, s.Party.Name);
        string err = "";
        try { conn.Open("શ્રી ગણેશ એન્ટરપ્રાઇઝ", None); } catch (Exception ex) { err = ex.Message; }
        Check("T1.2", "A company with no client is refused and nothing is written", err.Contains("No Balantro client") && st.YearRows.Count == 0, err);
        err = "";
        try { new Connector(st, new TallyClient("localhost", 9555), Deo(), Policy).Open(Company, None); } catch (Exception ex) { err = ex.Message; }
        Check("T1.3", "Tally not running: clear error", err != "", err);

        // ---------------------------------------------------------------- T2 years
        Out.AppendLine("== T2 Financial years");
        var years = conn.FinancialYears(s);
        Check("T2.1", "Years from books beginning to today", years.Contains("2022-2023") && years.Contains(YearInfo.Name(YearInfo.StartOf(DateTime.Today))) && years[0] == YearInfo.Name(YearInfo.StartOf(DateTime.Today)), string.Join(" ", years));
        var y2425 = conn.SelectYear(s, "2024-2025");
        Check("T2.2", "Choosing a year creates its YearMaster row with iVchAlterID 0", y2425.Id > 0 && y2425.VchAlterId == 0 && st.YearRows.Count == 1);
        conn.SelectYear(s, "2024-2025");
        Check("T2.3", "Choosing it again does not add a second row", st.YearRows.Count == 1);

        // ---------------------------------------------------------------- T3 masters
        Out.AppendLine("== T3 Pull masters");
        var co = conn.Tally.Tally.Company(None, Company);
        var tallyGroups = conn.Tally.FetchMasters(Company, new SyncPoint(), new[] { TallySchema.Group }, None).Data.Tables[0].Rows.Count;
        var tallyLedgers = conn.Tally.FetchMasters(Company, new SyncPoint(), new[] { TallySchema.Ledger }, None).Data.Tables[0].Rows.Count;
        var r = conn.PullMasters(s, false, None);
        Note(Counts(r));
        Check("T3.1", "Pull masters completes", r.Ok, string.Join(" / ", r.Errors));
        Check("T3.2", "One GroupMaster row per Tally group", st.Groups(101).Count == tallyGroups, st.Groups(101).Count + " vs " + tallyGroups);
        var sd = st.Groups(101).Where(g => g.Name == "Sundry Debtors").ToList();
        Check("T3.3", "Old GroupMaster row without GUID is adopted (same id, now with the GUID)", sd.Count == 1 && sd[0].Id == 1 && sd[0].Guid != "");
        var gById = st.Groups(101).ToDictionary(g => g.Id);
        var surat = st.Groups(101).First(g => g.Name == "Surat Debtors");
        Check("T3.4", "Sub-group parent ids (Surat Debtors -> Sundry Debtors -> Current Assets -> primary 0)",
            gById[surat.ParentId].Name == "Sundry Debtors" && gById[gById[surat.ParentId].ParentId].Name == "Current Assets" && gById[gById[surat.ParentId].ParentId].ParentId == 0);
        Check("T3.5", "IsRevenue set for revenue groups only", st.Groups(101).First(g => g.Name == "Sales Accounts").IsRevenue && !st.Groups(101).First(g => g.Name == "Current Assets").IsRevenue);
        Check("T3.6", "One LedgerMaster row per Tally ledger", st.Ledgers(101).Count == tallyLedgers, st.Ledgers(101).Count + " vs " + tallyLedgers);
        var patel = st.Ledgers(101).First(l => l.Name == "Patel & Sons");
        Check("T3.7", "Ledger group levels: primary / sub / sub-to-sub", gById[patel.PrimaryId].Name == "Current Assets" && gById[patel.SubId].Name == "Sundry Debtors" && gById[patel.SubToSubId].Name == "Surat Debtors",
              gById[patel.PrimaryId].Name + " / " + gById[patel.SubId].Name + " / " + gById[patel.SubToSubId].Name);
        var mehta = st.Ledgers(101).First(l => l.Name == "Mehta Textiles");
        Check("T3.8", "Two-level ledger: sub-to-sub is 0", gById[mehta.PrimaryId].Name == "Current Assets" && gById[mehta.SubId].Name == "Sundry Debtors" && mehta.SubToSubId == 0);
        Check("T3.9", "users.iLedgerAlterID saved", st.Users[0].LedgerAlterId == co.AltMstId, st.Users[0].LedgerAlterId + " vs " + co.AltMstId);
        Check("T3.10", "Every ledger has the company GUID / its own GUID", st.Ledgers(101).All(l => l.Guid != ""));
        r = conn.PullMasters(s, false, None);
        Check("T3.11", "Second pull with no change in Tally changes nothing", r.Ok && r.Get("Ledgers added") == 0 && r.Get("Ledgers changed") == 0 && r.Get("Groups added") == 0 && r.Get("Groups changed") == 0, Counts(r));
        Note("mock: " + Mock(port, "editledger"));
        r = conn.PullMasters(s, false, None);
        Check("T3.12", "Ledger edited in Tally: only that ledger is read again (incremental)", r.Ok && r.Get("Ledgers added") == 0 && st.Ledgers(101).Count == tallyLedgers, Counts(r));
        Check("T3.13", "Stock items saved", st.StockRows.Count == 12, st.StockRows.Count.ToString());

        // ---------------------------------------------------------------- T4 vouchers of one year
        Out.AppendLine("== T4 Pull vouchers 2024-2025");
        r = conn.PullVouchers(s, None);
        Note(Counts(r));
        Check("T4.1", "Pull vouchers completes", r.Ok, string.Join(" / ", r.Errors));
        co = conn.Tally.Tally.Company(None, Company);
        var yRow = st.YearRows.First(y => y.StrYear == "2024-2025");
        Check("T4.2", "YearMaster.iVchAlterID moved to Tally's counter", yRow.VchAlterId == co.AltVchId, yRow.VchAlterId + " vs " + co.AltVchId);
        var expected = ExpectedLines(conn, y2425);
        var mine = st.Vch.Where(v => v.YearId == yRow.Id).ToList();
        Check("T4.3", "Every voucher of the year stored once", mine.Select(v => v.Guid).Distinct().Count() == expected.Item1, mine.Select(v => v.Guid).Distinct().Count() + " vs " + expected.Item1);
        Check("T4.4", "Every ledger line stored once", mine.Count == expected.Item2, mine.Count + " vs " + expected.Item2);
        Check("T4.5", "Each voucher balances (DR + CR = 0)", mine.GroupBy(v => v.Guid).All(g => g.Sum(v => v.Dr + v.Cr) == 0));
        Check("T4.6", "Signs: DRAmount <= 0, CRAmount >= 0", mine.All(v => v.Dr <= 0 && v.Cr >= 0));
        Check("T4.7", "Date text like 1-Apr-24", mine.All(v => Regex.IsMatch(v.DateText, @"^\d{1,2}-[A-Z][a-z]{2}-\d{2}$")), mine[0].DateText);
        Check("T4.8", "All years outside 2024-2025 untouched", st.Vch.All(v => v.YearId == yRow.Id));
        Check("T4.9", "No running balance left empty", mine.All(v => v.Running.HasValue));
        Check("T4.10", "Connector's own check: every ledger adds up to Tally's closing", r.Get("Ledgers not matching Tally") == 0 && r.Get("Ledgers matching Tally") > 20, "match " + r.Get("Ledgers matching Tally") + ", differ " + r.Get("Ledgers not matching Tally"));
        string why;
        Check("T4.11", "Independent check: last running balance of each ledger = Tally closing on 31-Mar-2025", LastRunningMatchesTally(conn, st, yRow, y2425, out why), why);
        var opcl = st.OpCl(101, yRow.Id);
        var hdfc = st.Ledgers(101).First(l => l.Name == "HDFC Bank");
        var sales = st.Ledgers(101).First(l => l.Name == "Sales GST 18%");
        Check("T4.12", "LedgerOpClBalance: revenue ledgers open at 0, balance-sheet ledgers carry forward", opcl[sales.Id].Opening == 0 && opcl[hdfc.Id].Opening != -250000m,
              "Sales open " + opcl[sales.Id].Opening + ", HDFC open " + opcl[hdfc.Id].Opening);

        r = conn.PullVouchers(s, None);
        Check("T4.13", "Second pull with no change: nothing saved, nothing removed", r.Ok && r.Get("Vouchers saved") == 0 && r.Get("Vouchers removed (deleted in Tally)") == 0 && st.Vch.Count == mine.Count, Counts(r));

        // ---------------------------------------------------------------- T5 all years, then edit / delete / add in Tally
        Out.AppendLine("== T5 Incremental: all years, then edit, delete and add in Tally");
        foreach (var yn in years.Where(x => x != "2024-2025"))
        {
            conn.SelectYear(s, yn);
            r = conn.PullVouchers(s, None);
            Check("T5.1", "Pull vouchers " + yn, r.Ok && r.Get("Ledgers not matching Tally") == 0, Counts(r));
        }
        int before = st.Vch.Count;
        var edited = Mock(port, "edit");
        Note("mock: " + edited);
        string editedGuid = edited.Split(' ')[1];
        var editedYear = st.Vch.First(v => v.Guid == editedGuid).YearId;
        int linesOfEdited = st.Vch.Count(v => v.Guid == editedGuid);
        int saved = 0;
        foreach (var yn in years)
        {
            conn.SelectYear(s, yn);
            r = conn.PullVouchers(s, None);
            saved += r.Get("Vouchers saved");
        }
        Check("T5.2", "Voucher edited in Tally: exactly that voucher is read again", saved == 1, "saved " + saved);
        Check("T5.3", "...and replaced, not duplicated", st.Vch.Count == before && st.Vch.Count(v => v.Guid == editedGuid) == linesOfEdited && st.Vch.First(v => v.Guid == editedGuid).YearId == editedYear);

        var deleted = Mock(port, "delete");
        Note("mock: " + deleted);
        var dp = deleted.Split(' ');
        string delGuid = dp[1];
        var delDate = DateTime.Parse(dp[2]);
        int delLines = st.Vch.Count(v => v.Guid == delGuid);
        conn.SelectYear(s, YearInfo.Name(YearInfo.StartOf(delDate)));
        r = conn.PullVouchers(s, None);
        Check("T5.4", "Voucher deleted in Tally is removed from VchHistory", r.Get("Vouchers removed (deleted in Tally)") == 1 && !st.Vch.Any(v => v.Guid == delGuid) && st.Vch.Count == before - delLines, Counts(r));
        Check("T5.5", "Balances still add up after the delete", r.Get("Ledgers not matching Tally") == 0);
        var added = Mock(port, "add");
        Note("mock: " + added);
        conn.SelectYear(s, YearInfo.Name(YearInfo.StartOf(DateTime.Today.AddDays(-1))));
        r = conn.PullVouchers(s, None);
        Check("T5.6", "Voucher added in Tally is read (only that one)", r.Ok && r.Get("Vouchers saved") == 1 && r.Get("Ledgers not matching Tally") == 0, Counts(r));

        // ---------------------------------------------------------------- T6 a voucher that cannot be saved
        Out.AppendLine("== T6 Failure: a ledger missing in LedgerMaster");
        var y2324 = conn.SelectYear(s, "2023-2024");
        var y2324row = st.YearRows.First(y => y.Id == y2324.Id);
        st.Vch.RemoveAll(v => v.YearId == y2324.Id);
        y2324row.VchAlterId = 0;
        // the Rent row loses its GUID (as rows from the old connector could): vouchers cannot be matched to it
        var rent = st.LedgerRows.First(l => l.Name == "Rent");
        int rentId = rent.Id;
        rent.Guid = "";
        var rentAlters = AltersUsingLedger(conn, y2324, "Rent");
        long minRent = rentAlters.Min();
        conn.SelectYear(s, "2023-2024");
        r = conn.PullVouchers(s, None);
        Note(Counts(r));
        Check("T6.1", "The run reports the failure", !r.Ok && r.Get("Vouchers failed") > 0 && r.Issues.Any(i => i.Status == "Failed" && i.Message.Contains("'Rent'")));
        Check("T6.2", "YearMaster.iVchAlterID stops just before the first failed voucher (never past it)", y2324row.VchAlterId == minRent - 1, y2324row.VchAlterId + " vs " + (minRent - 1));
        Check("T6.3", "Failed vouchers are not stored", !st.Vch.Any(v => v.YearId == y2324.Id && v.AlterId >= minRent && rentAlters.Contains(v.AlterId)));
        r = conn.PullMasters(s, true, None);
        Check("T6.4", "Full master pull matches the old row by name and gives it its GUID (same id, no second row)", r.Ok && st.LedgerRows.Count(l => l.Name == "Rent") == 1 && st.LedgerRows.First(l => l.Name == "Rent").Id == rentId && st.LedgerRows.First(l => l.Name == "Rent").Guid != "", Counts(r));
        r = conn.PullVouchers(s, None);
        var exp2324 = ExpectedLines(conn, y2324);
        var mine2324 = st.Vch.Where(v => v.YearId == y2324.Id).ToList();
        Check("T6.5", "Next run completes the year without duplicates", r.Ok && mine2324.Select(v => v.Guid).Distinct().Count() == exp2324.Item1 && mine2324.Count == exp2324.Item2 && r.Get("Ledgers not matching Tally") == 0, Counts(r));

        // ---------------------------------------------------------------- T7 database error in the middle
        Out.AppendLine("== T7 Failure: database error while saving");
        var y2223 = conn.SelectYear(s, "2022-2023");
        var y2223row = st.YearRows.First(y => y.Id == y2223.Id);
        st.Vch.RemoveAll(v => v.YearId == y2223.Id);
        y2223row.VchAlterId = 0;
        st.FailNextReplace = true;
        conn.SelectYear(s, "2022-2023");
        r = conn.PullVouchers(s, None);
        Check("T7.1", "Database error: run fails, AlterID not advanced, nothing stored", !r.Ok && y2223row.VchAlterId == 0 && !st.Vch.Any(v => v.YearId == y2223.Id), string.Join(" / ", r.Errors));
        r = conn.PullVouchers(s, None);
        var exp2223 = ExpectedLines(conn, y2223);
        Check("T7.2", "Next run loads the year completely", r.Ok && st.Vch.Count(v => v.YearId == y2223.Id) == exp2223.Item2 && r.Get("Ledgers not matching Tally") == 0, Counts(r));
        // running balances left empty by a stopped run are filled by the next one
        foreach (var v in st.Vch.Where(v => v.YearId == y2223.Id).Take(5)) v.Running = null;
        r = conn.PullVouchers(s, None);
        Check("T7.3", "Running balances left empty by a stopped run are filled next time", st.Vch.Where(v => v.YearId == y2223.Id).All(v => v.Running.HasValue));

        // ---------------------------------------------------------------- T8 daily stock
        Out.AppendLine("== T8 Daily stock");
        var yd = conn.SelectYear(s, "2024-2025");
        r = conn.PullDailyStock(s, null, None);
        var days = st.Daily.Where(t => t.Item2 == yd.Id).ToList();
        Check("T8.1", "One row per day from 31-Mar-2024 to 31-Mar-2025", r.Ok && days.Count == 366 && days.Min(t => t.Item3) == new DateTime(2024, 3, 31) && days.Max(t => t.Item3) == new DateTime(2025, 3, 31), days.Count + " rows");
        Check("T8.2", "Values come from the Stock Summary (not all equal, not zero)", days.Select(t => t.Item4).Distinct().Count() > 10 && days.All(t => t.Item4 != 0));
        decimal direct = conn.StockValueOn(Company, new DateTime(2024, 10, 15), None);
        Check("T8.3", "Value of a day = total of that day's Stock Summary", days.First(t => t.Item3 == new DateTime(2024, 10, 15)).Item4 == Math.Round(direct, 3), direct.ToString());
        r = conn.PullDailyStock(s, new DateTime(2025, 3, 1), None);
        Check("T8.4", "Restart from a date saves only those days, no duplicates", r.Get("Days saved") == 31 && st.Daily.Count(t => t.Item2 == yd.Id) == 366, Counts(r));
        st.Users[0].StockManagement = true;
        var before8 = st.YearRows.First(x => x.Id == yd.Id).OpeningStock;
        s = conn.Open(Company, None);
        conn.SelectYear(s, "2024-2025");
        r = conn.PullDailyStock(s, null, None);
        Check("T8.5", "Client with hand-entered stock: daily stock not generated, YearMaster stock untouched", r.Get("Days saved") == 0 && r.Warnings.Count > 0 && st.YearRows.First(x => x.Id == yd.Id).OpeningStock == before8);
        r = conn.SaveManualStock(s, 150000m, 175000.50m, None);
        var yr = st.YearRows.First(x => x.Id == yd.Id);
        Check("T8.6", "Hand-entered stock saved with the old sign convention (x -1)", r.Ok && yr.OpeningStock == -150000m && yr.ClosingStock == -175000.50m);
        st.Users[0].StockManagement = false;
        s = conn.Open(Company, None);

        // ---------------------------------------------------------------- T9 push
        Out.AppendLine("== T9 Push (demo portal entries -> simulated Tally)");
        conn.SelectYear(s, "2025-2026");
        SeedPush(st);
        int countBefore = MockCount(port);
        var ledgersBefore = conn.Tally.FetchMasters(Company, new SyncPoint(), new[] { TallySchema.Ledger }, None).Data.Tables[0].Rows.Count;
        r = conn.PushAll(s, false, None);
        Note(Counts(r));
        foreach (var i in r.Issues) Note(i.Kind + " " + i.Key + " " + i.Status + ": " + i.Message);
        Func<string, long, string> status = (k, id) => Convert.ToString(st.Header(k).Rows.Cast<DataRow>().First(x => Convert.ToInt64(x["id"]) == id)[k == PushKind.Ledger ? "IsActive" : "status"]);
        Check("T9.1", "New ledger created; existing one recognised; bad group fails",
              status(PushKind.Ledger, 1) == "False" && status(PushKind.Ledger, 2) == "False" && status(PushKind.Ledger, 3) == "True" && St(st, PushKind.Ledger, 3, "sync_error").Contains("does not exist"));
        var ledgersAfter = conn.Tally.FetchMasters(Company, new SyncPoint(), new[] { TallySchema.Ledger }, None).Data.Tables[0].Rows.Count;
        Check("T9.2", "Exactly one ledger added in Tally", ledgersAfter == ledgersBefore + 1, ledgersBefore + " -> " + ledgersAfter);
        Check("T9.3", "Sales with items + taxes + round-off synced", status(PushKind.Sales, 1) == "Synced" && St(st, PushKind.Sales, 1, "tally_guid") != "" && St(st, PushKind.Sales, 1, "tally_vch_no") == "DEMO/S/001");
        Check("T9.4", "Sales without items (standard GST) synced", status(PushKind.Sales, 2) == "Synced");
        Check("T9.5", "Sales with custom GST rows synced", status(PushKind.Sales, 3) == "Synced", St(st, PushKind.Sales, 3, "sync_error"));
        Check("T9.6", "Unbalanced sales fails with the reason, nothing sent", status(PushKind.Sales, 4) == "Failed" && St(st, PushKind.Sales, 4, "sync_error").Contains("do not match"), St(st, PushKind.Sales, 4, "sync_error"));
        Check("T9.7", "Entry dated outside the chosen year is not sent (stays saved)", status(PushKind.Sales, 5) == "saved");
        Check("T9.8", "Unknown party ledger fails with the reason", status(PushKind.Sales, 6) == "Failed" && St(st, PushKind.Sales, 6, "sync_error").Contains("does not exist"), St(st, PushKind.Sales, 6, "sync_error"));
        Check("T9.9", "Two purchase bills with the same number and date from different suppliers are both created", status(PushKind.Purchase, 1) == "Synced" && status(PushKind.Purchase, 2) == "Synced" && St(st, PushKind.Purchase, 1, "tally_guid") != St(st, PushKind.Purchase, 2, "tally_guid"));
        Check("T9.10", "Credit note (against invoice) and debit note synced", status(PushKind.CreditNote, 1) == "Synced" && status(PushKind.DebitNote, 1) == "Synced", St(st, PushKind.CreditNote, 1, "sync_error") + St(st, PushKind.DebitNote, 1, "sync_error"));
        Check("T9.11", "Journal synced", status(PushKind.Journal, 1) == "Synced", St(st, PushKind.Journal, 1, "sync_error"));
        Check("T9.12", "Bank receipt, payment and contra synced; unknown vch_type fails", status(PushKind.Bank, 1) == "Synced" && status(PushKind.Bank, 2) == "Synced" && status(PushKind.Bank, 3) == "Synced" && status(PushKind.Bank, 4) == "Failed");
        int synced = PushKind.All.Where(k => k != PushKind.Ledger).Sum(k => st.Header(k).Rows.Cast<DataRow>().Count(x => Convert.ToString(x["status"]) == "Synced"));
        Check("T9.13", "Tally has exactly one new voucher per synced entry", MockCount(port) == countBefore + synced, countBefore + " + " + synced + " -> " + MockCount(port));

        r = conn.PushAll(s, false, None);
        Check("T9.14", "Pushing again sends nothing (Synced rows are never sent again)", MockCount(port) == countBefore + synced && r.Get("Sales synced") == 0, Counts(r));

        // fix the failed one and retry - 1.7.0: only through an approved website request
        st.Header(PushKind.Sales).Rows.Cast<DataRow>().First(x => Convert.ToInt64(x["id"]) == 6)["party_name"] = "Mehta Textiles";
        r = conn.Push(s, PushKind.Sales, true, None);
        Check("T9.15a", "1.7.0: Retry from the Connector is refused with the reason; nothing sent",
              !r.Ok && r.Errors.Any(e => e.Contains("removed in 1.7.0")) && status(PushKind.Sales, 6) == "Failed" && MockCount(port) == countBefore + synced, Counts(r));
        r = conn.PushAll(s, false, None);
        Check("T9.15b", "1.7.0: a normal Push does not send an entry that failed before (it needs an approved request)",
              status(PushKind.Sales, 6) == "Failed" && MockCount(port) == countBefore + synced, Counts(r));
        long req6 = st.WebsiteRequest(s.Party.Id, s.Company.GUID, PushKind.Sales, 6, "Retry", 501);
        r = conn.RunApprovedRetries(s, None);
        Check("T9.15c", "1.7.0: a requested but NOT approved retry is not run", status(PushKind.Sales, 6) == "Failed" && st.LastAttempt(PushKind.Sales, 6).Status == "Pending"
              && MockCount(port) == countBefore + synced, Counts(r));
        bool selfRefused = false;
        try { st.WebsiteApprove(req6, 501); } catch (InvalidOperationException) { selfRefused = true; }
        st.WebsiteApprove(req6, 902);
        r = conn.RunApprovedRetries(s, None);
        var a6 = st.LastAttempt(PushKind.Sales, 6);
        Check("T9.15d", "1.7.0: approved retry (never self-approved): the corrected entry is synced once; attempt Success with snapshot + SHA-256; audit claimed / succeeded",
              selfRefused && status(PushKind.Sales, 6) == "Synced" && MockCount(port) == countBefore + synced + 1 && a6.Id == req6 && a6.Status == "Success"
              && a6.Hash.Length == 64 && st.Audits.Count(x => x.AttemptId == req6 && (x.Event == "AttemptClaimed" || x.Event == "AttemptSucceeded")) == 2, Counts(r));
        synced++;

        // a result that was lost (e.g. the connection dropped after Tally created it): status still 'saved'
        foreach (var k in new[] { PushKind.Sales, PushKind.Purchase, PushKind.Bank })
        {
            var row = st.Header(k).Rows.Cast<DataRow>().First(x => Convert.ToInt64(x["id"]) == 1);
            row["status"] = "saved";
        }
        r = conn.PushAll(s, false, None);
        Check("T9.16", "Lost result: sent again, found in Tally by REMOTEID, marked Synced, NOT created twice",
              MockCount(port) == countBefore + synced && status(PushKind.Sales, 1) == "Synced" && status(PushKind.Purchase, 1) == "Synced" && status(PushKind.Bank, 1) == "Synced", Counts(r));

        r = conn.MarkAsInTally(s, PushKind.Sales, new long[] { 4 }, None);
        Check("T9.17a", "1.7.0: 'Mark as already in Tally' is refused (P6a); the entry stays Failed", !r.Ok && status(PushKind.Sales, 4) == "Failed" && MockCount(port) == countBefore + synced);
        st.WebsiteRequest(s.Party.Id, s.Company.GUID, PushKind.Sales, 4, "ConfirmFromTally", 501);
        r = conn.RunConfirmations(s, None);
        Check("T9.17b", "1.7.0: Confirm from Tally of an entry Tally does not have: NotFoundInTally, entry unchanged, nothing sent",
              st.LastAttempt(PushKind.Sales, 4).Outcome == "NotFoundInTally" && status(PushKind.Sales, 4) == "Failed" && MockCount(port) == countBefore + synced, Counts(r));

        // P7 / P9: an entry Tally HAS but the database shows "created but not confirmed" (the 1.6.0 text): never sent again blindly
        var row2 = st.Header(PushKind.Sales).Rows.Cast<DataRow>().First(x => Convert.ToInt64(x["id"]) == 2);
        row2["status"] = "Failed";
        row2["sync_error"] = "Tally reported the entry as created but it could not be read back to confirm it. Check Tally; pushing again is safe.";
        row2["tally_guid"] = DBNull.Value;
        r = conn.PushAll(s, false, None);
        Check("T9.19a", "Unconfirmed entry: Push does not send it", status(PushKind.Sales, 2) == "Failed" && MockCount(port) == countBefore + synced, Counts(r));
        long req2 = st.WebsiteRequest(s.Party.Id, s.Company.GUID, PushKind.Sales, 2, "Retry", 501);
        st.WebsiteApprove(req2, 902);
        r = conn.RunApprovedRetries(s, None);
        Check("T9.19b", "Unconfirmed entry: even an APPROVED retry is not sent before Confirm from Tally reports 'not found' (attempt Cancelled / Stopped)",
              status(PushKind.Sales, 2) == "Failed" && st.LastAttempt(PushKind.Sales, 2).Outcome == "Stopped" && MockCount(port) == countBefore + synced, Counts(r));
        st.WebsiteRequest(s.Party.Id, s.Company.GUID, PushKind.Sales, 2, "ConfirmFromTally", 501);
        r = conn.RunConfirmations(s, None);
        Check("T9.19c", "Confirm from Tally finds it by its REMOTEID: Synced with Tally's GUID, nothing created",
              status(PushKind.Sales, 2) == "Synced" && St(st, PushKind.Sales, 2, "tally_guid") != "" && st.LastAttempt(PushKind.Sales, 2).Outcome == "ConfirmedFromTally"
              && MockCount(port) == countBefore + synced, Counts(r));
        Check("T9.19d", "Every attempt has ended (none left Pending or Running) and each change has an audit row",
              st.Attempts.All(a => a.Status != "Running" && a.Status != "Pending") && st.Audits.Count >= st.Attempts.Count * 2);

        // pushed entries come back through the pull
        r = conn.PullVouchers(s, None);
        foreach (var i in r.Issues.Where(i => i.Kind == "Check")) Note(i.Key + ": " + i.Message);
        Check("T9.18", "Pushed vouchers come back in the next pull and balances still add up", r.Ok && r.Get("Vouchers saved") == synced && r.Get("Ledgers not matching Tally") == 0, Counts(r));

        // ---------------------------------------------------------------- T10 a Tally that does not keep REMOTEID as GUID
        Out.AppendLine("== T10 Duplicate safety when Tally does not keep the REMOTEID (second simulated Tally)");
        var st2 = NewStore();
        var conn2 = new Connector(st2, new TallyClient("localhost", plainPort), Deo(), Policy);
        var s2 = conn2.Open(Company, None);
        conn2.SelectYear(s2, "2025-2026");
        conn2.PullMasters(s2, false, None);
        SeedPush(st2);
        int c2 = MockCount(plainPort);
        r = conn2.PushAll(s2, false, None);
        int synced2 = PushKind.All.Where(k => k != PushKind.Ledger).Sum(k => st2.Header(k).Rows.Cast<DataRow>().Count(x => Convert.ToString(x["status"]) == "Synced"));
        Check("T10.1", "Push works the same", MockCount(plainPort) == c2 + synced2 && synced2 == synced - 1, synced2 + " synced");
        foreach (var k in new[] { PushKind.Sales, PushKind.Purchase, PushKind.Bank })
            st2.Header(k).Rows.Cast<DataRow>().First(x => Convert.ToInt64(x["id"]) == 1)["status"] = "saved";
        r = conn2.PushAll(s2, false, None);
        foreach (var i in r.Issues) Note(i.Kind + " " + i.Key + " " + i.Status + ": " + i.Message);
        Check("T10.2", "Lost result: NOT created twice (numbered sales found by number; purchase and bank by date + amounts); left Failed for a person to check",
              MockCount(plainPort) == c2 + synced2 && St(st2, PushKind.Sales, 1, "status") == "Failed" && St(st2, PushKind.Purchase, 1, "status") == "Failed" && St(st2, PushKind.Bank, 1, "status") == "Failed",
              "count " + MockCount(plainPort) + " vs " + (c2 + synced2));
    }

    static string St(MemoryStore st, string kind, long id, string col)
    {
        var r = st.Header(kind).Rows.Cast<DataRow>().First(x => Convert.ToInt64(x["id"]) == id);
        return r[col] == DBNull.Value ? "" : Convert.ToString(r[col]);
    }

    /// <summary>Vouchers and ledger lines Tally has for the year, counted independently of the connector.</summary>
    static Tuple<int, int> ExpectedLines(Connector conn, YearInfo y)
    {
        conn.Tally.PeriodFrom = y.From; conn.Tally.PeriodTo = y.To;
        var ds = conn.Tally.FetchVouchers(Company, new SyncPoint(), None).Data;
        conn.Tally.PeriodFrom = null; conn.Tally.PeriodTo = null;
        var live = ds.Tables[TallySchema.Voucher].Rows.Cast<DataRow>().Where(h => Util.Bool(h, "IsCancelled") != true && Util.Bool(h, "IsOptional") != true).Select(h => Util.Str(h, "GUID")).ToList();
        int lines = 0;
        foreach (var g in live)
        {
            var vl = ds.Tables[TallySchema.VoucherLedger].Rows.Cast<DataRow>().Where(x => Util.Str(x, "VoucherGUID") == g).ToList();
            var va = ds.Tables[TallySchema.VoucherInvAccounting].Rows.Cast<DataRow>().Where(x => Util.Str(x, "VoucherGUID") == g).ToList();
            bool complete = vl.Count > 0 && vl.Sum(x => Util.Dec(x, "Amount")) == 0;
            lines += vl.Count + (complete ? 0 : va.Count);
        }
        return Tuple.Create(live.Count, lines);
    }

    static List<long> AltersUsingLedger(Connector conn, YearInfo y, string ledger)
    {
        conn.Tally.PeriodFrom = y.From; conn.Tally.PeriodTo = y.To;
        var ds = conn.Tally.FetchVouchers(Company, new SyncPoint(), None).Data;
        conn.Tally.PeriodFrom = null; conn.Tally.PeriodTo = null;
        var guids = new HashSet<string>(ds.Tables[TallySchema.VoucherLedger].Rows.Cast<DataRow>().Where(x => Util.Str(x, "LedgerName") == ledger).Select(x => Util.Str(x, "VoucherGUID")));
        return ds.Tables[TallySchema.Voucher].Rows.Cast<DataRow>().Where(h => guids.Contains(Util.Str(h, "GUID"))).Select(h => Util.Long(h, "AlterID")).ToList();
    }

    static bool LastRunningMatchesTally(Connector conn, MemoryStore st, YearInfo yRow, YearInfo y, out string why)
    {
        var closing = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        conn.Tally.Tally.Stream(None, TallyClient.CollectionRequest(Company, "Ledger", "Name, GUID, ClosingBalance", "", y.From, y.To), n => closing[n.Val("GUID")] = Util.ParseAmount(n.Val("CLOSINGBALANCE")));
        int ok = 0, bad = 0;
        why = "";
        foreach (var g in st.Vch.Where(v => v.YearId == yRow.Id).GroupBy(v => v.LedgerId))
        {
            var led = st.LedgerRows.First(l => l.Id == g.Key);
            if (led.Name == "Profit & Loss A/c") continue;
            var last = g.OrderBy(v => Dates.ParseVchText(v.DateText)).ThenBy(v => v.Id).Last();
            if (last.Running == closing[led.Guid]) ok++;
            else { bad++; if (why == "") why = led.Name + ": " + last.Running + " vs Tally " + closing[led.Guid]; }
        }
        why = ok + " ledgers match" + (bad > 0 ? ", " + bad + " differ, e.g. " + why : "");
        return bad == 0 && ok > 20;
    }

    // ---------------------------------------------------------------- demo portal entries (fictional)

    static DataTable T(string cols)
    {
        var t = new DataTable();
        foreach (var c in cols.Split(' '))
        {
            var p = c.Split(':');
            t.Columns.Add(p[0], p.Length > 1 && p[1] == "d" ? typeof(decimal) : p.Length > 1 && p[1] == "t" ? typeof(DateTime) : p.Length > 1 && p[1] == "l" ? typeof(long) : p.Length > 1 && p[1] == "b" ? typeof(bool) : typeof(string));
        }
        return t;
    }

    static DataSet Set(DataTable h, DataTable items = null, DataTable gst = null)
    {
        var ds = new DataSet();
        h.TableName = "Header"; ds.Tables.Add(h);
        if (items != null) { items.TableName = "Items"; ds.Tables.Add(items); }
        if (gst != null) { gst.TableName = "Gst"; ds.Tables.Add(gst); }
        return ds;
    }

    const string PushCols = " tally_guid tally_master_id:l tally_vch_no sync_error pushed_on:t push_attempts:l";

    static void SeedPush(MemoryStore st)
    {
        var d = new DateTime(2025, 9, 10);
        var led = T("id:l iPartyId:l Name Parent MailingName AddressLine1 AddressLine2 City State Country Pincode GstNo GstRegistrationType OpeningBalance:d OpeningType IsActive:b tally_guid tally_master_id:l sync_error pushed_on:t push_attempts:l");
        led.Rows.Add(1L, 101L, "Demo Party Alpha", "Sundry Debtors", "", "12 Demo Road", "", "Surat", "Gujarat", "India", "395001", "24AAAAA0000A1Z5", "Regular", 1000m, "Dr", true);
        led.Rows.Add(2L, 101L, "Cash", "Cash-in-Hand", "", "", "", "", "", "", "", "", "", 0m, "Dr", true);
        led.Rows.Add(3L, 101L, "Demo Bad Group Ledger", "No Such Group", "", "", "", "", "", "", "", "", "", 0m, "Dr", true);
        st.PushData[PushKind.Ledger] = Set(led);

        string inv = "id:l iPartyId:l upload_id invoice_no date:t party_name gst_no place_of_supply amount:d total_amount:d status vchType Remarks sales_ledger sales_ledger_name purchase_ledger purchase_ledger_name sgst:d cgst:d igst:d sgst_ledger_name cgst_ledger_name igst_ledger_name gst_mode roundoff_ledger_name roundoff:d" + PushCols;
        var sh = T(inv);
        // 1: two items, CGST+SGST, round-off   2 x 1000 + 3 x 333.33 = 2999.99 ; tax 9% each = 270.00 x2 ; total 3540.00 (round-off +0.01)
        sh.Rows.Add(1L, 101L, "U1", "DEMO/S/001", d, "Patel & Sons", "", "24-Gujarat", 2999.99m, 3540.00m, "saved", "Sales", "Demo sale with items", "", "Sales GST 18%", "", "", 270.00m, 270.00m, 0m, "SGST", "CGST", "", "standard", "Round Off", 0.01m);
        sh.Rows.Add(2L, 101L, "U1", "DEMO/S/002", d, "Mehta Textiles", "", "", 10000m, 11800m, "saved", "", "Demo sale, no items", "", "Sales GST 18%", "", "", 900m, 900m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        sh.Rows.Add(3L, 101L, "U1", "DEMO/S/003", d, "Joshi Brothers", "", "24", 0m, 6736m, "saved", "", "Demo sale, custom GST", "", "", "", "", 0m, 0m, 0m, "", "", "", "custom", "", 0m);
        sh.Rows.Add(4L, 101L, "U1", "DEMO/S/004", d, "Patel & Sons", "", "", 1000m, 1200m, "saved", "", "Demo: total does not add up", "", "Sales GST 18%", "", "", 90m, 90m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        sh.Rows.Add(5L, 101L, "U1", "DEMO/S/005", new DateTime(2024, 5, 1), "Patel & Sons", "", "", 1000m, 1180m, "saved", "", "Demo: other year", "", "Sales GST 18%", "", "", 90m, 90m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        sh.Rows.Add(6L, 101L, "U1", "DEMO/S/006", d, "Unknown Party Ltd", "", "", 1000m, 1180m, "saved", "", "Demo: party not in Tally", "", "Sales GST 18%", "", "", 90m, 90m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        var si = T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d");
        si.Rows.Add(1L, 1L, "MS Pipe 1in", 2m, "Nos", 1000m, 2000m);
        si.Rows.Add(2L, 1L, "Elbow 1in", 3m, "Nos", 333.33m, 999.99m);
        var sg = T("id:l transaction_id:l gst_rate:d taxable:d ledger_name amount:d sgst_ledger_name sgst_amount:d cgst_ledger_name cgst_amount:d igst_ledger_name igst_amount:d");
        sg.Rows.Add(1L, 3L, 18m, 4000m, "Sales GST 18%", 4000m, "SGST", 360m, "CGST", 360m, "", 0m);
        sg.Rows.Add(2L, 3L, 12m, 1800m, "Sales GST 12%", 1800m, "SGST", 108m, "CGST", 108m, "", 0m);
        st.PushData[PushKind.Sales] = Set(sh, si, sg);

        var ph = T(inv);
        ph.Rows.Add(1L, 101L, "P1", "INV-77", d, "Tata Steel Ltd", "", "", 50000m, 59000m, "saved", "", "Demo purchase", "", "", "", "Purchase GST 18%", 4500m, 4500m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        ph.Rows.Add(2L, 101L, "P1", "INV-77", d, "Jindal Supply", "", "", 20000m, 23600m, "saved", "", "Demo purchase, same bill no. and date, other supplier", "", "", "", "Purchase GST 18%", 1800m, 1800m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        st.PushData[PushKind.Purchase] = Set(ph, T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d"), T("id:l transaction_id:l ledger_name amount:d"));

        string note = "id:l iPartyId:l upload_id note_no note_date:t party_name party_ledger gst_no place_of_supply against_invoice vch_type sales_ledger sales_ledger_name purchase_ledger purchase_ledger_name remarks taxable_amount:d total_amount:d status is_delete:b sgst:d cgst:d igst:d sgst_ledger_name cgst_ledger_name igst_ledger_name gst_mode roundoff_ledger_name roundoff:d" + PushCols;
        var cn = T(note);
        cn.Rows.Add(1L, 101L, "C1", "DEMO/CN/001", d, "Mehta Textiles", "", "", "", "DEMO/S/002", "", "", "Sales GST 18%", "", "", "Demo return", 1000m, 1180m, "saved", false, 90m, 90m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        st.PushData[PushKind.CreditNote] = Set(cn, T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d"), T("id:l transaction_id:l ledger_name amount:d"));
        var dn = T(note);
        dn.Rows.Add(1L, 101L, "D1", "DEMO/DN/001", d, "Tata Steel Ltd", "", "", "", "", "", "", "", "", "Purchase GST 18%", "Demo purchase return", 2000m, 2360m, "saved", false, 180m, 180m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        st.PushData[PushKind.DebitNote] = Set(dn, T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d"), T("id:l transaction_id:l ledger_name amount:d"));

        var jh = T("id:l iPartyId:l upload_id journal_no date:t narration total_debit:d total_credit:d status is_delete:b" + PushCols);
        jh.Rows.Add(1L, 101L, "J1", "DEMO/JV/1", d, "Demo provision for rent", 15000m, 15000m, "saved", false);
        var ji = T("id:l transaction_id:l ledger_name dr_cr debit:d credit:d");
        ji.Rows.Add(1L, 1L, "Rent", "Dr", 15000m, 0m);
        ji.Rows.Add(2L, 1L, "Suspense", "Cr", 0m, 15000m);
        st.PushData[PushKind.Journal] = Set(jh, ji);

        var bh = T("id:l iPartyId:l upload_id txn_date:t narration ref_no debit:d credit:d amount:d bank_name ledger_name txn_type vch_type cheque_no status" + PushCols);
        bh.Rows.Add(1L, 101L, "B1", d, "Demo NEFT from Patel", "UTR1", 0m, 25000m, 25000m, "HDFC Bank", "Patel & Sons", "Credit", "Receipt", "", "saved");
        bh.Rows.Add(2L, 101L, "B1", d, "Demo electricity bill", "UTR2", 4200m, 0m, 4200m, "HDFC Bank", "Electricity", "Debit", "Payment", "000123", "saved");
        bh.Rows.Add(3L, 101L, "B1", d, "Demo cash deposit", "UTR3", 0m, 10000m, 10000m, "HDFC Bank", "Cash", "Credit", "Contra", "", "saved");
        bh.Rows.Add(4L, 101L, "B1", d, "Demo odd type", "UTR4", 0m, 10m, 10m, "HDFC Bank", "Cash", "Credit", "Transfer", "", "saved");
        st.PushData[PushKind.Bank] = Set(bh);
    }
}

public static class BigRun
{
    /// <summary>MOCK: a year with several thousand vouchers, saved in several parts (multi-part path, timing).</summary>
    public static string Run(int port)
    {
        var o = new System.Text.StringBuilder();
        var st = new MemoryStore();
        st.Users.Add(new PartyInfo { Id = 101, Name = "Shah Traders (demo client)", Guid = "a1b2c3d4-0000-4c1e-9f00-000000000001" });
        st.OperatorRows[501] = Tuple.Create("DataEntryOperator", true);
        st.Assigned.Add(Tuple.Create(101, 501L));
        var conn = new Connector(st, new TallyClient("localhost", port), AuthSession.ForTest(501, "deo@demo.test", "DataEntryOperator", TimeSpan.FromHours(1)), new AuthPolicy());
        int parts = 0;
        conn.Log += m => { if (m.Contains("Saved ")) parts++; };
        var s = conn.Open("Shah Traders Pvt Ltd", CancellationToken.None);
        conn.SelectYear(s, "2024-2025");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = conn.PullVouchers(s, CancellationToken.None);
        sw.Stop();
        bool ok = r.Ok && r.Get("Ledgers not matching Tally") == 0 && parts >= 2 && st.Vch.Select(v => v.Guid).Distinct().Count() == r.Get("Vouchers saved");
        o.AppendLine((ok ? "PASS" : "FAIL") + " B1  Large year saved in " + parts + " parts, every ledger matches Tally (" + sw.Elapsed.TotalSeconds.ToString("0.0") + " s)   [" +
                     string.Join(", ", r.Counts.Select(c => c.Key + "=" + c.Value)) + "]");
        return o.ToString();
    }
}
