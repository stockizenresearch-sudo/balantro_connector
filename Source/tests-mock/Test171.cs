using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using BalantroConnector.Auth;
using BalantroConnector.Store;
using BalantroConnector.Sync;
using TallySync;

/// <summary>
/// 1.7.1 TESTS: Tally Company Information and the company check before Pull / Push.
///  Part A: CompanyIdentity.Evaluate on its own (no Tally, no database).
///  Part B: the Connector against the SIMULATED Tally (mocktally, with /mock/companyguid, /mock/duplicateopen, /mock/twinopen)
///          and the in-memory store. Every "blocked" test also proves that nothing was read from Tally beyond the company list
///          and nothing was written to the store (run log, years, masters, vouchers, push history, registry).
/// These are MOCK tests: they say nothing about real TallyPrime or SQL Server, and they never touch either.
/// Run: Test171.Run(port of a simulated Tally started as: mocktally -port N -per-year 60).
/// </summary>
public static class Test171
{
    const string Guid1 = "a1b2c3d4-0000-4c1e-9f00-000000000001";
    const string Company = "Shah Traders Pvt Ltd";
    const string OtherGuid = "c4955563-dc11-4d1e-83a2-8ac75da9ca74";
    static readonly StringBuilder Out = new StringBuilder();
    static int pass, fail;
    static readonly CancellationToken None = CancellationToken.None;
    static readonly HttpClient http = new HttpClient();
    static readonly AuthPolicy Policy = new AuthPolicy();

    static void Check(string id, string name, bool ok, string detail = "")
    {
        if (ok) pass++; else fail++;
        Out.AppendLine((ok ? "PASS " : "FAIL ") + id + "  " + name + (detail != "" ? "   [" + detail + "]" : ""));
    }

    static string Mock(int port, string what) { return http.PostAsync("http://localhost:" + port + "/mock/" + what, new StringContent("")).Result.Content.ReadAsStringAsync().Result.Trim(); }
    static string Stats(int port) { return http.GetStringAsync("http://localhost:" + port + "/mock/stats?reset=1").Result.Trim(); }
    static int MockCount(int port) { return int.Parse(http.GetStringAsync("http://localhost:" + port + "/mock/count").Result.Trim()); }

    /// <summary>true when the simulated Tally saw no request other than the company list since the last Stats call</summary>
    static bool OnlyCompanyRequests(string stats)
    {
        int i = stats.IndexOf("\"requests\":{", StringComparison.Ordinal);
        if (i < 0) return false;
        int j = stats.IndexOf('}', i);
        string body = stats.Substring(i + 12, j - i - 12).Trim();
        if (body == "") return true;
        return body.Split(',').All(p => p.Trim().StartsWith("\"Company\":", StringComparison.Ordinal));
    }

    public static string Run(int port)
    {
        try
        {
            Out.AppendLine("Balantro Tally Connector 1.7.1 - company check MOCK tests " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
            Out.AppendLine("Simulated Tally on port " + port + "; in-memory store. Not real TallyPrime / SQL Server.");
            Out.AppendLine();
            PartA();
            PartB(port);
        }
        catch (Exception ex) { fail++; Out.AppendLine("FAIL  test run stopped: " + ex); }
        finally { try { Mock(port, "companyguid?reset=1"); } catch (Exception) { } }
        Out.AppendLine();
        Out.AppendLine("RESULT: " + pass + " passed, " + fail + " failed");
        return Out.ToString();
    }

    // ================================================================ Part A: the comparison on its own

    static TallyCompany Co(string name, string guid) { return new TallyCompany { Name = name, GUID = guid }; }
    static PartyInfo Client(string guid) { return new PartyInfo { Id = 101, Name = "Shah Traders (demo client)", Guid = guid }; }
    static RegistryRow Reg(string guid, int party = 101, string name = Company, string host = "TALLYPC") { return new RegistryRow { Id = 7, PartyId = party, CompanyGuid = guid, CompanyName = name, TallyHost = host }; }
    static List<TallyCompany> Open(params TallyCompany[] c) { return c.ToList(); }

    static void PartA()
    {
        Out.AppendLine("== A. CompanyIdentity.Evaluate");
        var open = Open(Co(Company, Guid1));

        var r = CompanyIdentity.Evaluate(Company, open, Client(Guid1), true, Reg(Guid1), Reg(Guid1), true, "TALLYPC");
        Check("A1", "MATCHING GUID: open GUID = registry GUID = users.guid -> MATCH, allowed",
              r.Status == CompanyMatchStatus.Match && r.Allowed && r.StatusText == "MATCH" && r.OpenGuid == Guid1 && r.RegisteredGuid == Guid1 && r.RegisteredName == Company && !r.NamesDiffer, r.ToString());

        r = CompanyIdentity.Evaluate(Company, Open(Co(Company, OtherGuid)), Client(Guid1), true, Reg(Guid1), null, true, "TALLYPC");
        Check("A2", "MISMATCHING GUID: open GUID differs from the registered GUID -> MISMATCH, blocked",
              r.Status == CompanyMatchStatus.Mismatch && !r.Allowed && r.StatusText == "MISMATCH" && r.OpenGuid == OtherGuid && r.RegisteredGuid == Guid1, r.ToString());

        r = CompanyIdentity.Evaluate(Company, Open(Co(Company, "")), Client(Guid1), true, Reg(Guid1), null, true, "TALLYPC");
        Check("A3", "MISSING GUID (Tally reports none) -> MISSING GUID, blocked", r.Status == CompanyMatchStatus.MissingGuid && !r.Allowed && r.OpenGuid == "", r.ToString());

        r = CompanyIdentity.Evaluate(Company, Open(Co(Company, "   ")), Client(Guid1), true, Reg(Guid1), null, true, "TALLYPC");
        Check("A4", "MISSING GUID (blank / spaces only) -> MISSING GUID, blocked", r.Status == CompanyMatchStatus.MissingGuid && !r.Allowed, r.ToString());

        r = CompanyIdentity.Evaluate(Company, open, Client(""), false, null, null, true, "TALLYPC");
        Check("A5", "MISSING GUID on the Balantro side (users.guid empty) -> MISSING GUID, blocked", r.Status == CompanyMatchStatus.MissingGuid && !r.Allowed, r.ToString());

        r = CompanyIdentity.Evaluate(Company, open, Client(Guid1), true, Reg(""), null, true, "TALLYPC");
        Check("A6", "MISSING GUID in the registration row -> MISSING GUID, blocked", r.Status == CompanyMatchStatus.MissingGuid && !r.Allowed, r.ToString());

        r = CompanyIdentity.Evaluate(Company, open, Client(Guid1), true, Reg(OtherGuid), null, true, "TALLYPC");
        Check("A7", "Registry GUID differs from the open GUID (users.guid matches) -> MISMATCH", r.Status == CompanyMatchStatus.Mismatch && !r.Allowed, r.ToString());

        r = CompanyIdentity.Evaluate(Company, Open(Co(Company, OtherGuid)), Client(Guid1), true, Reg(OtherGuid), null, true, "TALLYPC");
        Check("A8", "Registry and users.guid disagree -> MISMATCH (neither is corrected automatically)", r.Status == CompanyMatchStatus.Mismatch && r.Message.Contains("disagree"), r.ToString());

        r = CompanyIdentity.Evaluate(Company, open, Client(Guid1), true, Reg(Guid1), Reg(Guid1, 202), true, "TALLYPC");
        Check("A9", "Open GUID registered to another client -> MISMATCH", r.Status == CompanyMatchStatus.Mismatch && r.Message.Contains("another Balantro client"), r.ToString());

        r = CompanyIdentity.Evaluate(Company, open, Client(Guid1), true, null, null, true, "TALLYPC");
        Check("A10", "No Active registration, RequireCompanyRegistry = true -> NOT REGISTERED, blocked", r.Status == CompanyMatchStatus.NotRegistered && !r.Allowed, r.ToString());
        r = CompanyIdentity.Evaluate(Company, open, Client(Guid1), true, null, null, false, "TALLYPC");
        Check("A11", "No registration, RequireCompanyRegistry = false -> compared with users.guid (behaviour of 1.7.0 kept), MATCH with a note",
              r.Status == CompanyMatchStatus.Match && r.RegisteredSource.Contains("users.guid") && r.Notes.Any(n => n.Contains("RequireCompanyRegistry = false")), r.ToString());

        r = CompanyIdentity.Evaluate(Company, open, Client(Guid1), false, null, null, true, "TALLYPC");
        Check("A12", "Registry not installed: compared with users.guid -> MATCH with a note", r.Status == CompanyMatchStatus.Match && r.Notes.Any(n => n.Contains("not installed")), r.ToString());
        r = CompanyIdentity.Evaluate(Company, Open(Co(Company, OtherGuid)), Client(Guid1), false, null, null, true, "TALLYPC");
        Check("A13", "Registry not installed, GUID differs from users.guid -> MISMATCH", r.Status == CompanyMatchStatus.Mismatch, r.ToString());

        r = CompanyIdentity.Evaluate(Company, open, null, true, null, null, true, "TALLYPC");
        Check("A14", "No Balantro client has the GUID -> NOT REGISTERED (nothing registered automatically)", r.Status == CompanyMatchStatus.NotRegistered && !r.ClientId.HasValue, r.ToString());

        r = CompanyIdentity.Evaluate(Company, Open(Co(Company, Guid1), Co(Company, OtherGuid)), Client(Guid1), true, Reg(Guid1), Reg(Guid1), true, "TALLYPC");
        Check("A15", "MULTIPLE open companies with the selected name -> AMBIGUOUS, blocked", r.Status == CompanyMatchStatus.Ambiguous && !r.Allowed, r.ToString());
        r = CompanyIdentity.Evaluate(Company, Open(Co(Company, Guid1), Co(Company + " (copy)", Guid1)), Client(Guid1), true, Reg(Guid1), Reg(Guid1), true, "TALLYPC");
        Check("A16", "Another open company with the SAME GUID (a copy) -> AMBIGUOUS, blocked", r.Status == CompanyMatchStatus.Ambiguous && r.Message.Contains("same GUID"), r.ToString());
        r = CompanyIdentity.Evaluate(Company, Open(Co("Another Co", OtherGuid), Co(Company, Guid1)), Client(Guid1), true, Reg(Guid1), Reg(Guid1), true, "TALLYPC");
        Check("A17", "Several DIFFERENT companies open: only the selected one is checked -> MATCH with a note", r.Status == CompanyMatchStatus.Match && r.OpenCount == 2 && r.Notes.Any(n => n.Contains("2 companies are open")), r.ToString());

        r = CompanyIdentity.Evaluate(Company, Open(Co("Another Co", OtherGuid)), Client(Guid1), true, Reg(Guid1), null, true, "TALLYPC");
        Check("A18", "Selected company not open -> COMPANY NOT OPEN, blocked", r.Status == CompanyMatchStatus.NotOpen && !r.Allowed, r.ToString());
        r = CompanyIdentity.Evaluate(Company, null, Client(Guid1), true, Reg(Guid1), null, true, "TALLYPC");
        Check("A19", "Tally unavailable (no company list) -> TALLY UNAVAILABLE, blocked", r.Status == CompanyMatchStatus.TallyUnavailable && !r.Allowed, r.ToString());

        r = CompanyIdentity.Evaluate(Company, Open(Co(Company, "  " + Guid1.ToUpperInvariant() + " ")), Client(Guid1), true, Reg(Guid1), null, true, "TALLYPC");
        Check("A20", "GUID compared without case and outer spaces (as CheckRegistry of 1.7.0) -> MATCH", r.Status == CompanyMatchStatus.Match, r.ToString());
        Check("A20b", "1.7.2: the GUID to copy is kept exactly as Tally sent it (OpenGuidRaw not trimmed or reformatted)", r.OpenGuidRaw == "  " + Guid1.ToUpperInvariant() + " ", "[" + r.OpenGuidRaw + "]");

        // the BDM incident: client registered with the GUID of the RC2 company, RC2 open -> GUIDs equal, names differ
        r = CompanyIdentity.Evaluate("Balantro RC2 Integration Testing Pvt. Ltd.", Open(Co("Balantro RC2 Integration Testing Pvt. Ltd.", OtherGuid)),
                                     new PartyInfo { Id = 30190, Name = "BDM client", Guid = OtherGuid }, true, Reg(OtherGuid, 30190, "BDM Dummy Company"), Reg(OtherGuid, 30190, "BDM Dummy Company"), true, "TALLYPC");
        Check("A21", "Same GUID, different name (BDM case): MATCH by GUID, but NamesDiffer is set and shown as a warning",
              r.Status == CompanyMatchStatus.Match && r.NamesDiffer && r.Notes.Any(n => n.Contains("names differ")), r.ToString());

        r = CompanyIdentity.Evaluate(Company, open, Client(Guid1), true, Reg(Guid1, 101, Company, "OTHERPC"), Reg(Guid1), true, "TALLYPC");
        Check("A22", "Registered to another Tally host: MATCH by GUID with a host note (the host itself is still enforced by CheckRegistry)", r.Status == CompanyMatchStatus.Match && r.Notes.Any(n => n.Contains("OTHERPC")), r.ToString());

        var client = Client(Guid1);
        var reg = Reg(OtherGuid);
        CompanyIdentity.Evaluate(Company, open, client, true, reg, null, true, "TALLYPC");
        Check("A23", "Evaluate never changes the client or the registration it is given", client.Guid == Guid1 && reg.CompanyGuid == OtherGuid && reg.CompanyName == Company, client.Guid + " / " + reg.CompanyGuid);
    }

    // ================================================================ Part B: the Connector against the simulated Tally

    static MemoryStore NewStore()
    {
        var st = new MemoryStore();
        st.Users.Add(new PartyInfo { Id = 101, Name = "Shah Traders (demo client)", Guid = Guid1 });
        st.OperatorRows[501] = Tuple.Create("DataEntryOperator", true);
        st.Assigned.Add(Tuple.Create(101, 501L));
        return st;
    }

    static Connector NewConn(MemoryStore st, int port)
    {
        return new Connector(st, new TallyClient("localhost", port), AuthSession.ForTest(501, "deo@demo.test", "DataEntryOperator", TimeSpan.FromHours(1)), Policy);
    }

    /// <summary>Everything the store holds, as counts / text (to prove a refused action wrote nothing).</summary>
    static string Snapshot(MemoryStore st)
    {
        return "writes=" + st.Writes + " runlog=" + st.RunLog.Count + " years=" + st.YearRows.Count + " groups=" + st.GroupRows.Count + " ledgers=" + st.LedgerRows.Count +
               " stock=" + st.StockRows.Count + " opcl=" + st.OpClRows.Count + " vch=" + st.Vch.Count + " daily=" + st.Daily.Count + " attempts=" + st.Attempts.Count +
               " audits=" + st.Audits.Count + " seen=" + st.RegistrySeenCalls + " locks=" + st.LockCalls + " users=" + string.Join(",", st.Users.Select(u => u.Id + ":" + u.Guid)) +
               " registry=" + st.RegistryText();
    }

    /// <summary>Every Pull and Push of the Connector. Retry of failed entries was removed in 1.7.0 (approved retries only).</summary>
    static List<KeyValuePair<string, Func<SyncReport>>> Actions(Connector c, Session s)
    {
        return new List<KeyValuePair<string, Func<SyncReport>>>
        {
            new KeyValuePair<string, Func<SyncReport>>("Pull Masters", () => c.PullMasters(s, false, None)),
            new KeyValuePair<string, Func<SyncReport>>("Pull Vouchers", () => c.PullVouchers(s, None)),
            new KeyValuePair<string, Func<SyncReport>>("Pull Daily Stock", () => c.PullDailyStock(s, null, None)),
            new KeyValuePair<string, Func<SyncReport>>("Pull All", () => c.PullAll(s, None)),
            new KeyValuePair<string, Func<SyncReport>>("Push Sales", () => c.Push(s, PushKind.Sales, false, None)),
            new KeyValuePair<string, Func<SyncReport>>("Push All", () => c.PushAll(s, false, None)),
            new KeyValuePair<string, Func<SyncReport>>("Run approved retries", () => c.RunApprovedRetries(s, None)),
            new KeyValuePair<string, Func<SyncReport>>("Run confirmations", () => c.RunConfirmations(s, None)),
        };
    }

    /// <summary>Runs every Pull / Push and checks that each was refused with the expected status, reading / writing nothing.</summary>
    static void AllBlocked(string id, string what, int port, MemoryStore st, Connector c, Session s, string statusText)
    {
        string before = Snapshot(st);
        int tallyVouchers = MockCount(port);
        Stats(port);
        var refused = new List<string>();
        var wrong = new List<string>();
        foreach (var a in Actions(c, s))
        {
            var rep = a.Value();
            if (!rep.Ok && rep.Errors.Any(e => e.Contains("blocked - company check " + statusText))) refused.Add(a.Key);
            else wrong.Add(a.Key + ": " + (rep.Ok ? "RAN" : string.Join(" / ", rep.Errors)));
        }
        string stats = Stats(port);
        string after = Snapshot(st);
        Check(id + "a", what + ": every Pull and Push is refused with " + statusText, wrong.Count == 0 && refused.Count == 8, wrong.Count == 0 ? string.Join(", ", refused) : string.Join(" | ", wrong));
        Check(id + "b", what + ": nothing was written to Balantro (not even the run log)", before == after, before == after ? after : before + "  ->  " + after);
        Check(id + "c", what + ": nothing was read from Tally beyond the company list, nothing was sent", OnlyCompanyRequests(stats) && MockCount(port) == tallyVouchers, stats);
        Check(id + "d", what + ": the screen gets the refused check (LastCompanyCheck)", c.LastCompanyCheck != null && c.LastCompanyCheck.StatusText == statusText,
              c.LastCompanyCheck != null ? c.LastCompanyCheck.ToString() : "null");
    }

    static void PartB(int port)
    {
        Out.AppendLine("== B. Connector + simulated Tally");
        Mock(port, "companyguid?reset=1");

        // ---- B1 MATCH: registry installed, registered with the same GUID on this host
        var st = NewStore();
        st.RegistryOn = true;
        st.Registry.Add(new RegistryRow { Id = 7, PartyId = 101, CompanyGuid = Guid1, CompanyName = Company, TallyHost = Environment.MachineName });
        var c = NewConn(st, port);
        string reg0 = st.RegistryText();

        string snap = Snapshot(st);
        var pre = c.CompanyInfo(Company, null, None);
        Check("B1.1", "Before Connect: Refresh Company finds the client by GUID and shows MATCH", pre.Status == CompanyMatchStatus.Match && pre.ClientId == 101 && pre.OpenGuid == Guid1 && pre.RegisteredGuid == Guid1, pre.ToString());
        Check("B1.2", "Refresh Company is read-only (no write, no registry 'last seen')", Snapshot(st) == snap, Snapshot(st));
        Session s = null;
        string err = "";
        try { s = c.Open(Company, None); } catch (Exception ex) { err = ex.Message; }
        Check("B1.3", "MATCHING GUID: Connect succeeds", s != null && s.Party.Id == 101 && c.LastCompanyCheck != null && c.LastCompanyCheck.Allowed, err);
        if (s == null) return;
        c.SelectYear(s, YearInfo.Name(YearInfo.StartOf(DateTime.Today)));
        var r = c.PullMasters(s, false, None);
        Check("B1.4", "MATCHING GUID: Pull Masters (simulated Tally) is allowed and runs", r.Ok && st.RunLog.Count > 0 && st.LedgerRows.Count > 0 && c.LastCompanyCheck.Allowed,
              string.Join(", ", r.Counts.Select(x => x.Key + "=" + x.Value)) + (r.Errors.Count > 0 ? " | " + string.Join(" / ", r.Errors) : ""));

        // ---- B2 MISMATCH: another company with another GUID is now open under the selected name
        Mock(port, "companyguid?guid=" + OtherGuid);
        var info = c.CompanyInfo(Company, s, None);
        Check("B2.1", "MISMATCHING GUID: Refresh Company shows MISMATCH with both GUIDs", info.Status == CompanyMatchStatus.Mismatch && info.OpenGuid == OtherGuid && info.RegisteredGuid == Guid1, info.ToString());
        AllBlocked("B2.2", "MISMATCHING GUID", port, st, c, s, "MISMATCH");
        Check("B2.3", "MISMATCHING GUID: the registered GUID is never changed or overwritten", st.RegistryText() == reg0 && st.Users.Single(u => u.Id == 101).Guid == Guid1, st.RegistryText());
        err = "";
        try { NewConn(st, port).Open(Company, None); } catch (Exception ex) { err = ex.Message; }
        Check("B2.4", "MISMATCHING GUID: Connect is refused and no other client is registered automatically",
              err.Contains("No Balantro client") && st.Users.Count == 1 && st.Registry.Count == 1, err);

        // ---- B3 MISSING GUID: Tally reports the company without a GUID
        Mock(port, "companyguid?guid=");
        info = c.CompanyInfo(Company, s, None);
        Check("B3.1", "MISSING GUID: Refresh Company shows MISSING GUID", info.Status == CompanyMatchStatus.MissingGuid && info.OpenGuid == "", info.ToString());
        AllBlocked("B3.2", "MISSING GUID", port, st, c, s, "MISSING GUID");
        err = "";
        try { NewConn(st, port).Open(Company, None); } catch (Exception ex) { err = ex.Message; }
        Check("B3.3", "MISSING GUID: Connect is refused (as in 1.7.0)", err.Contains("did not report a GUID"), err);
        Mock(port, "companyguid?reset=1");

        // ---- B4 MISSING GUID on the Balantro side: users.guid emptied after Connect (the session still holds the client)
        st.Users.Single(u => u.Id == 101).Guid = "";
        s.Party.Guid = "";
        AllBlocked("B4", "MISSING users.guid", port, st, c, s, "MISSING GUID");
        st.Users.Single(u => u.Id == 101).Guid = Guid1;
        s.Party.Guid = Guid1;

        // ---- B5 the registration changed on the website after Connect (registry GUID no longer the open company)
        st.Registry[0].CompanyGuid = OtherGuid;
        string reg1 = st.RegistryText();
        AllBlocked("B5", "Registry GUID changed after Connect", port, st, c, s, "MISMATCH");
        Check("B5e", "The registry is left as the website set it (not corrected back automatically)", st.RegistryText() == reg1, st.RegistryText());
        st.Registry[0].CompanyGuid = Guid1;

        // ---- B6 multiple open companies
        Mock(port, "duplicateopen?on=1");
        AllBlocked("B6", "Two open companies with the selected name", port, st, c, s, "AMBIGUOUS (several companies)");
        err = "";
        snap = Snapshot(st);
        try { NewConn(st, port).Open(Company, None); } catch (Exception ex) { err = ex.Message; }
        Check("B6e", "Two open companies with the same name: Connect is refused before the years are read, nothing written", err.Contains("AMBIGUOUS") && Snapshot(st) == snap, err);
        Mock(port, "duplicateopen?on=0");
        Mock(port, "twinopen?on=1");
        AllBlocked("B7", "An open copy with the same GUID", port, st, c, s, "AMBIGUOUS (several companies)");
        Mock(port, "twinopen?on=0");
        info = c.CompanyInfo(Company, s, None);
        Check("B8", "Two DIFFERENT companies open (mock default): the selected one is checked -> MATCH, with a note", info.Status == CompanyMatchStatus.Match && info.OpenCount == 2, info.ToString());

        // ---- B9 Tally unavailable
        var dead = NewConn(st, 9555);
        info = dead.CompanyInfo(Company, s, None);
        Check("B9.1", "Tally unavailable: Refresh Company shows TALLY UNAVAILABLE (no exception)", info.Status == CompanyMatchStatus.TallyUnavailable && !info.Allowed, info.ToString());
        snap = Snapshot(st);
        r = dead.PullMasters(s, false, None);
        Check("B9.2", "Tally unavailable: Pull is refused before the run log is written", !r.Ok && r.Errors.Any(e => e.Contains("TALLY UNAVAILABLE")) && Snapshot(st) == snap, string.Join(" / ", r.Errors));

        // ---- B10 back to MATCH: actions work again; Push safeguards unchanged
        info = c.CompanyInfo(Company, s, None);
        Check("B10.1", "After the right company is open again: MATCH", info.Allowed, info.ToString());
        Check("B10.2", "BlockNumberedPushIntoAutomatic is still on by default (unchanged)", c.BlockNumberedPushIntoAutomatic);
        Check("B10.3", "The registry was never changed by any test", st.RegistryText() == reg0, st.RegistryText());
    }
}
