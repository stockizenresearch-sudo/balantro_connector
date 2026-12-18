using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using BalantroConnector.Auth;
using BalantroConnector.Store;
using BalantroConnector.Sync;
using TallySync;

/// <summary>
/// 1.7.16 MOCK tests: Refresh of failed entries (corrected on the website -> back to Pending with the latest data; retry approval,
/// "Tally may have it" and Synced entries untouched) and the Bank Name check of bank Payment / Receipt / Contra.
/// Simulated Tally (mocktally) + in-memory store; the website's actions are done the way the website does them (its "Corrected on"
/// mark, retry requests / approvals). Not real TallyPrime / SQL Server.
/// Run: Test1716.Run(port) against "mocktally -port N".
/// </summary>
public static class Test1716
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
    static int MockCount() { return int.Parse(http.GetStringAsync("http://localhost:" + port + "/mock/count").Result.Trim()); }
    static string Counts(SyncReport r) { return string.Join(", ", r.Counts.Select(c => c.Key + "=" + c.Value)) + (r.Errors.Count > 0 ? " | errors: " + string.Join(" / ", r.Errors) : "") + (r.Warnings.Count > 0 ? " | warnings: " + string.Join(" / ", r.Warnings) : ""); }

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
    const string PushCols = " tally_guid tally_master_id:l tally_vch_no sync_error pushed_on:t push_attempts:l updated_at:t";

    static MemoryStore st;
    static DataRow Row(string kind, long id) { return st.Header(kind).Rows.Cast<DataRow>().First(x => Convert.ToInt64(x["id"]) == id); }
    static string V(string kind, long id, string col) { var r = Row(kind, id); return r[col] == DBNull.Value ? "" : Convert.ToString(r[col]); }
    static bool Failed(string kind, long id) { return V(kind, id, "sync_error") != "" && V(kind, id, "status") != "Synced"; }
    static string Mark(string previous) { return "Corrected on 12-12-2026 14:40 by deo@demo.test. Previous reason: " + previous; }

    public static string Run(int mockPort)
    {
        port = mockPort;
        try { RunAll(); }
        catch (Exception ex) { fail++; Out.AppendLine("FAIL  test run stopped: " + ex); }
        Out.AppendLine();
        Out.AppendLine("RESULT: " + pass + " passed, " + fail + " failed");
        return Out.ToString();
    }

    static void Seed()
    {
        var d = new DateTime(2025, 9, 10);
        string inv = "id:l iPartyId:l upload_id invoice_no date:t party_name gst_no place_of_supply amount:d total_amount:d status vchType Remarks sales_ledger sales_ledger_name purchase_ledger purchase_ledger_name sgst:d cgst:d igst:d sgst_ledger_name cgst_ledger_name igst_ledger_name gst_mode roundoff_ledger_name roundoff:d" + PushCols;
        var sh = T(inv);
        Func<long, string, string, object[]> sale = (id, no, party) => new object[] { id, 101L, "U1", no, d, party, "", "", 1000m, 1180m, "saved", "", "Demo 1.7.16", "", "Sales GST 18%", "", "", 90m, 90m, 0m, "SGST", "CGST", "", "standard", "", 0m };
        sh.Rows.Add(sale(1, "R16/S/001", "Patel & Sons"));
        sh.Rows.Add(sale(2, "R16/S/002", "Unknown Party Ltd"));        // fails; corrected with the website's mark
        sh.Rows.Add(sale(3, "R16/S/003", "Unknown Party Ltd"));        // fails; retry requested, then corrected
        sh.Rows.Add(sale(4, "R16/S/004", "Unknown Party Ltd"));        // fails; never corrected
        sh.Rows.Add(sale(5, "R16/S/005", "Patel & Sons"));             // synced, later edited in the database
        sh.Rows.Add(sale(6, "R16/S/006", "Patel & Sons"));             // synced, then its result "lost" (a failure recorded) + edited
        st.PushData[PushKind.Sales] = Set(sh, T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d"), T("id:l transaction_id:l ledger_name amount:d"));
        foreach (var k in new[] { PushKind.Ledger, PushKind.Purchase, PushKind.CreditNote, PushKind.DebitNote, PushKind.Journal })
        {
            var h = k == PushKind.Ledger ? T("id:l iPartyId:l Name Parent IsActive:b tally_guid tally_master_id:l sync_error pushed_on:t push_attempts:l") : T(inv);
            st.PushData[k] = Set(h, T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d"), T("id:l transaction_id:l ledger_name amount:d"));
        }
        var bh = T("id:l iPartyId:l upload_id txn_date:t narration ref_no debit:d credit:d amount:d bank_name ledger_name txn_type vch_type cheque_no status" + PushCols);
        bh.Rows.Add(1L, 101L, "B1", d, "R16 NEFT from Patel", "R16-1", 0m, 25000m, 25000m, "HDFC Bank", "Patel & Sons", "Credit", "Receipt", "", "saved");
        bh.Rows.Add(2L, 101L, "B1", d, "R16 electricity bill", "R16-2", 4200m, 0m, 4200m, "Cash", "Electricity", "Debit", "Payment", "000123", "saved");   // Cash-in-Hand: not a bank
        bh.Rows.Add(3L, 101L, "B1", d, "R16 rent", "R16-3", 15000m, 0m, 15000m, "", "Rent", "Debit", "Payment", "", "saved");                              // empty Bank Name
        bh.Rows.Add(4L, 101L, "B1", d, "R16 salary", "R16-4", 30000m, 0m, 30000m, "No Such Bank", "Salary", "Debit", "Payment", "", "saved");             // not a ledger
        bh.Rows.Add(5L, 101L, "B1", d, "R16 self", "R16-5", 0m, 500m, 500m, "HDFC Bank", "HDFC Bank", "Credit", "Receipt", "", "saved");                 // same ledger
        bh.Rows.Add(6L, 101L, "B1", d, "R16 cash deposit", "R16-6", 0m, 10000m, 10000m, "HDFC Bank", "Cash", "Credit", "Contra", "", "saved");
        bh.Rows.Add(7L, 101L, "B1", d, "R16 receipt", "R16-7", 0m, 7000m, 7000m, " hdfc bank ", "Patel & Sons", "Credit", "Receipt", "", "saved");        // spacing / case
        st.PushData[PushKind.Bank] = Set(bh);
    }

    static void RunAll()
    {
        Out.AppendLine("Balantro Tally Connector 1.7.16 - Refresh of failed entries + Bank Name MOCK tests " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
        Out.AppendLine("Simulated Tally on port " + port + "; in-memory store. Not real TallyPrime / SQL Server.");
        Out.AppendLine();

        // ---------------------------------------------------------------- unit checks (no Tally)
        var lk = new TallyLookups();
        lk.Ledgers["HDFC Bank"] = new LedgerInfo { Name = "HDFC Bank", Parent = "Bank Accounts" };
        lk.Ledgers["ICICI OD"] = new LedgerInfo { Name = "ICICI OD", Parent = "Bank OD A/c" };
        lk.Ledgers["SBI Current"] = new LedgerInfo { Name = "SBI Current", Parent = "Branch Banks" };
        lk.Ledgers["Cash"] = new LedgerInfo { Name = "Cash", Parent = "Cash-in-Hand" };
        lk.Ledgers["Loop"] = new LedgerInfo { Name = "Loop", Parent = "G1" };
        lk.GroupParents["Branch Banks"] = "Bank Accounts"; lk.GroupParents["Bank Accounts"] = "Current Assets"; lk.GroupParents["Cash-in-Hand"] = "Current Assets";
        lk.GroupParents["G1"] = "G2"; lk.GroupParents["G2"] = "G1";
        Check("U1", "Bank Name: a ledger under Bank Accounts / Bank OD A/c / a sub-group of Bank Accounts is valid",
              lk.BankLedgerProblem("HDFC Bank") == null && lk.BankLedgerProblem("ICICI OD") == null && lk.BankLedgerProblem("SBI Current") == null && lk.BankLedgerProblem(" hdfc bank ") == null);
        Check("U2", "Bank Name: empty, unknown, Cash-in-Hand and a group loop are refused with the reason",
              lk.BankLedgerProblem("").Contains("empty") && lk.BankLedgerProblem("No Such").Contains("not a ledger") && lk.BankLedgerProblem("Cash").Contains("not a bank ledger")
              && lk.BankLedgerProblem("Loop").Contains("not a bank ledger"));

        // ---------------------------------------------------------------- setup
        st = new MemoryStore();
        st.Users.Add(new PartyInfo { Id = 101, Name = "Shah Traders (demo client)", Guid = Guid1 });
        st.OperatorRows[501] = Tuple.Create("DataEntryOperator", true);
        st.Assigned.Add(Tuple.Create(101, 501L));
        var conn = new Connector(st, new TallyClient("localhost", port), AuthSession.ForTest(501, "deo@demo.test", "DataEntryOperator", TimeSpan.FromHours(2)), new AuthPolicy());
        // the simulated Tally's 'Sales' voucher type has Automatic numbering: allow numbered sales into it here (the default rule is tested in Test171)
        conn.BlockNumberedPushIntoAutomatic = false;
        var log = new List<string>();
        conn.Log += m => log.Add(m);
        var s = conn.Open(Company, None);
        conn.SelectYear(s, "2025-2026");
        Seed();
        int c0 = MockCount();

        // ---------------------------------------------------------------- B: Bank Name before anything is sent
        Out.AppendLine("== B Bank Name");
        var r = conn.PushAll(s, false, None);
        Note(Counts(r));
        foreach (var i in r.Issues) Note(i.Kind + " " + i.Key + " " + i.Status + ": " + i.Message);
        Check("B1", "Receipt with a bank ledger (HDFC Bank, Bank Accounts) synced", V(PushKind.Bank, 1, "status") == "Synced");
        Check("B2", "Bank Name = Cash (Cash-in-Hand) refused before sending: 'not a bank ledger'", Failed(PushKind.Bank, 2) && V(PushKind.Bank, 2, "sync_error").Contains("is not a bank ledger"), V(PushKind.Bank, 2, "sync_error"));
        Check("B3", "Empty Bank Name refused", Failed(PushKind.Bank, 3) && V(PushKind.Bank, 3, "sync_error").Contains("Bank Name (bank_name) is empty"), V(PushKind.Bank, 3, "sync_error"));
        Check("B4", "Bank Name that is not a ledger in Tally refused", Failed(PushKind.Bank, 4) && V(PushKind.Bank, 4, "sync_error").Contains("is not a ledger in Tally"), V(PushKind.Bank, 4, "sync_error"));
        Check("B5", "Bank Name equal to the other ledger refused", Failed(PushKind.Bank, 5) && V(PushKind.Bank, 5, "sync_error").Contains("same ledger"), V(PushKind.Bank, 5, "sync_error"));
        Check("B6", "Contra HDFC Bank / Cash synced; Bank Name with other spacing / case accepted (Tally names are case-insensitive)",
              V(PushKind.Bank, 6, "status") == "Synced" && V(PushKind.Bank, 7, "status") == "Synced", V(PushKind.Bank, 7, "sync_error"));
        int syncedNow = new[] { 1, 6, 7 }.Count(i => V(PushKind.Bank, i, "status") == "Synced") + new[] { 1, 5, 6 }.Count(i => V(PushKind.Sales, i, "status") == "Synced");
        Check("B7", "Only valid entries reached Tally (refused bank entries created nothing)", MockCount() == c0 + syncedNow, c0 + " -> " + MockCount() + ", synced " + syncedNow);
        Check("B8", "Each refused bank entry has a failed attempt (ValidationFailed) with the reason", new long[] { 2, 3, 4, 5 }.All(i => st.LastAttempt(PushKind.Bank, i).Outcome == "ValidationFailed"));
        Check("B9", "Sales with a party not in Tally failed (S2, S3, S4)", Failed(PushKind.Sales, 2) && Failed(PushKind.Sales, 3) && Failed(PushKind.Sales, 4));

        // ---------------------------------------------------------------- R: Refresh of failed entries
        Out.AppendLine("== R Refresh of failed entries");
        var counts = conn.PushCounts(s);
        var fr = conn.RefreshFailedEntries(s);
        Check("R1", "Refresh with nothing corrected changes nothing (failed entries stay failed, wait for an approved retry)",
              fr.Returned == 0 && fr.Unchanged >= 7 && Failed(PushKind.Bank, 2) && Failed(PushKind.Sales, 4), fr.Summary());
        Check("R2", "Counts: failed entries are not counted as Pending", counts[PushKind.Bank][0] == 0 && counts[PushKind.Bank][1] == 4 && counts[PushKind.Sales][1] == 3,
              "bank " + counts[PushKind.Bank][0] + "/" + counts[PushKind.Bank][1] + " sales " + counts[PushKind.Sales][0] + "/" + counts[PushKind.Sales][1]);

        // corrected on the website through a screen that does not write the mark: data differs from the attempt's snapshot
        Row(PushKind.Bank, 2)["bank_name"] = "HDFC Bank";
        // corrected with the website's mark (FM / Transaction Management save)
        string old2 = V(PushKind.Sales, 2, "sync_error");
        Row(PushKind.Sales, 2)["party_name"] = "Mehta Textiles";
        Row(PushKind.Sales, 2)["sync_error"] = Mark(old2);
        fr = conn.RefreshFailedEntries(s);
        Note(fr.Summary()); foreach (var l in fr.Lines) Note(l);
        Check("R3", "Bank entry corrected (Bank Name) without the website's mark: data differs from the failed attempt -> back to Pending",
              V(PushKind.Bank, 2, "sync_error") == "" && V(PushKind.Bank, 2, "status") == "saved" && fr.Lines.Any(l => l.StartsWith("BNK-2") && l.Contains("differs")));
        Check("R4", "Sales entry with the website's 'Corrected on' mark -> back to Pending", V(PushKind.Sales, 2, "sync_error") == "" && V(PushKind.Sales, 2, "status") == "saved");
        Check("R5", "Each return to Pending has an audit row (Failed -> Pending) with the previous reason; no attempt is created",
              st.Audits.Count(a => a.Event == "ReturnedToPending") == 2 && st.ReturnNotes.Any(n => n.Contains("previous_reason")) &&
              st.Attempts.All(a => a.Status != "Pending" && a.Status != "Running"));
        counts = conn.PushCounts(s);
        Check("R6", "Counts after Refresh: the corrected entries are Pending", counts[PushKind.Bank][0] == 1 && counts[PushKind.Sales][0] == 1, counts[PushKind.Bank][0] + " / " + counts[PushKind.Sales][0]);
        int before = MockCount();
        r = conn.PushAll(s, false, None);
        Check("R7", "Push sends the corrected entries with the latest website data (Bank Name HDFC Bank, party Mehta Textiles): Synced, created once",
              V(PushKind.Bank, 2, "status") == "Synced" && V(PushKind.Sales, 2, "status") == "Synced" && MockCount() == before + 2, Counts(r));
        Check("R8", "Entries not corrected are still not sent by Push (retry approval kept)", Failed(PushKind.Sales, 4) && Failed(PushKind.Bank, 3) && Failed(PushKind.Bank, 4));

        // retry requested on the website (waiting for approval), THEN corrected with the mark: the request decides
        long req3 = st.WebsiteRequest(101, Guid1, PushKind.Sales, 3, "Retry", 501);
        string old3 = V(PushKind.Sales, 3, "sync_error");
        Row(PushKind.Sales, 3)["party_name"] = "Joshi Brothers";
        Row(PushKind.Sales, 3)["sync_error"] = Mark(old3);
        before = MockCount();
        fr = conn.RefreshFailedEntries(s);
        Check("R9", "Corrected entry with an open retry request is NOT returned to Pending; the mark is replaced by the reason (website shows it failed)",
              fr.KeptFailed == 1 && Failed(PushKind.Sales, 3) && V(PushKind.Sales, 3, "sync_error").StartsWith("Not sent again automatically: a retry request is open"), V(PushKind.Sales, 3, "sync_error"));
        r = conn.PushAll(s, false, None);
        Check("R10", "Push does not send it while the request waits for approval", Failed(PushKind.Sales, 3) && MockCount() == before && st.LastAttempt(PushKind.Sales, 3).Status == "Pending", Counts(r));
        st.WebsiteApprove(req3, 902);
        r = conn.RunApprovedRetries(s, None);
        Check("R11", "After approval, Run approved retries sends it once with the corrected data (Joshi Brothers): Synced",
              V(PushKind.Sales, 3, "status") == "Synced" && MockCount() == before + 1 && st.LastAttempt(PushKind.Sales, 3).Id == req3, Counts(r));

        // "Tally may already have it": a 1.6.0 unconfirmed text, then corrected with the mark -> never back to Pending
        var r4 = Row(PushKind.Sales, 4);
        string unconf = "Tally reported the entry as created but it could not be read back to confirm it. Check Tally; pushing again is safe.";
        r4["party_name"] = "Patel & Sons";
        r4["sync_error"] = Mark(unconf);
        before = MockCount();
        fr = conn.RefreshFailedEntries(s);
        r = conn.PushAll(s, false, None);
        Check("R12", "Corrected entry that Tally may already have (unconfirmed) stays failed and is not sent (duplicate protection)",
              Failed(PushKind.Sales, 4) && V(PushKind.Sales, 4, "sync_error").Contains("Tally may already have this voucher") && MockCount() == before, V(PushKind.Sales, 4, "sync_error"));

        // a last attempt stopped before Tally answered ("Stopped"): Tally may have it
        var r3b = Row(PushKind.Bank, 3);
        r3b["bank_name"] = "HDFC Bank";
        st.Attempts.Add(new MemoryStore.AttemptRow { Id = st.Attempts.Count + 1, Party = 101, Guid = Guid1, Kind = PushKind.Bank, EntityId = 3, Origin = "Push", Status = "Failed", Outcome = "Stopped",
                                                     From = "Connector", No = 9, RequestedOnUtc = DateTime.UtcNow, StartedOnUtc = DateTime.UtcNow, EndedOnUtc = DateTime.UtcNow,
                                                     Snapshot = st.LastAttempt(PushKind.Bank, 3).Snapshot });
        before = MockCount();
        fr = conn.RefreshFailedEntries(s);
        Check("R13", "Corrected entry whose last attempt was stopped before Tally answered stays failed (Confirm from Tally first)",
              Failed(PushKind.Bank, 3) && fr.Lines.Any(l => l.StartsWith("BNK-3") && l.Contains("stopped before Tally answered")) && MockCount() == before);
        st.WebsiteRequest(101, Guid1, PushKind.Bank, 3, "ConfirmFromTally", 501);
        conn.RunConfirmations(s, None);
        r = conn.PushAll(s, false, None);
        Check("R14", "... after Confirm from Tally reports 'not found', the next Push returns it to Pending and sends it once",
              V(PushKind.Bank, 3, "status") == "Synced" && MockCount() == before + 1, Counts(r));

        // a Synced entry edited in the database is never touched
        Row(PushKind.Sales, 5)["party_name"] = "Mehta Textiles";
        before = MockCount();
        fr = conn.RefreshFailedEntries(s);
        r = conn.PushAll(s, false, None);
        Check("R15", "A Synced entry (edited afterwards) is neither returned nor sent again", V(PushKind.Sales, 5, "status") == "Synced" && MockCount() == before);

        // a failure recorded although Tally has the voucher (its GUID kept): never returned
        var r6 = Row(PushKind.Sales, 6);
        string guid6 = V(PushKind.Sales, 6, "tally_guid");
        r6["status"] = "saved"; r6["sync_error"] = "Tally did not answer in time."; r6["Remarks"] = "edited";
        fr = conn.RefreshFailedEntries(s);
        Check("R16", "A failed entry that has a Tally GUID is never returned to Pending", guid6 != "" && Failed(PushKind.Sales, 6) && V(PushKind.Sales, 6, "tally_guid") == guid6);

        // the same, without the GUID (a lost result): returned (data changed) and found in Tally by REMOTEID, not created twice
        r6["tally_guid"] = DBNull.Value;
        st.Attempts.Add(new MemoryStore.AttemptRow { Id = st.Attempts.Count + 1, Party = 101, Guid = Guid1, Kind = PushKind.Sales, EntityId = 6, Origin = "Push", Status = "Failed", Outcome = "TallyRejected",
                                                     From = "Connector", No = 9, RequestedOnUtc = DateTime.UtcNow, StartedOnUtc = DateTime.UtcNow, EndedOnUtc = DateTime.UtcNow,
                                                     Snapshot = st.LastAttempt(PushKind.Sales, 6).Snapshot });
        before = MockCount();
        r = conn.PushAll(s, false, None);
        Check("R17", "Lost result: corrected entry returned at the start of Push, found in Tally by its REMOTEID: Synced, NOT created twice",
              V(PushKind.Sales, 6, "status") == "Synced" && MockCount() == before, Counts(r));

        // the website's mark is honoured only while it is the entry's text (optimistic guard)
        Row(PushKind.Bank, 4)["sync_error"] = Mark("Bank Name 'No Such Bank' is not a ledger in Tally.");
        bool stale = st.PushReturnToPending(101, PushKind.Bank, 4, "something else", new PushRunner(), "x", "{}");
        Check("R18", "Return to Pending refuses when the entry changed meanwhile (other sync_error)", !stale && Failed(PushKind.Bank, 4));
        // corrected with the mark but the Bank Name is still wrong: back to Pending, Push refuses it again with the reason
        before = MockCount();
        r = conn.PushAll(s, false, None);
        Check("R19", "Corrected entry still with a wrong Bank Name: sent to the check again, refused again, nothing created",
              Failed(PushKind.Bank, 4) && V(PushKind.Bank, 4, "sync_error").Contains("is not a ledger in Tally") && MockCount() == before, Counts(r));

        // canonical comparison: 1000.00 vs 1000, key order, child row ids
        var h1 = T("id:l amount:d party_name status sync_error updated_at:t"); h1.Rows.Add(1L, 1000.00m, " Patel ", "saved", "x", DateTime.Now);
        var ds1 = new DataSet(); ds1.Tables.Add(h1);
        string snapA = "{\"header\":{\"party_name\":\"Patel\",\"amount\":1000,\"id\":1,\"status\":\"Failed\",\"sync_error\":null,\"updated_at\":\"2025-01-01T00:00:00\"},\"items\":[],\"gst\":[],\"charges\":[]}";
        string snapB = snapA.Replace("\"Patel\"", "\"Mehta\"");
        Check("R20", "Data comparison ignores push columns, number format, spaces and key order; a real change is found",
              !Connector.DataChanged(h1.Rows[0], ds1, 1, snapA) && Connector.DataChanged(h1.Rows[0], ds1, 1, snapB));
        Check("R21", "Every attempt ended; every change has an audit row", st.Attempts.All(a => a.Status != "Running" && a.Status != "Pending") && st.Audits.Count >= st.Attempts.Count * 2);

        // ---------------------------------------------------------------- X: cross-application check with the row the WEBSITE wrote
        // The Laravel test TallyFailedRefreshBankNameTest (Transaction Management bank submit) writes the corrected row it saved to the
        // file named by TFR_CONTRACT (status, bank_name, sync_error "Corrected on ..." etc.). Here the same entry first fails in the
        // Connector (Bank Name 'Cash'), then gets exactly the website's values, then Refresh + Push.
        Out.AppendLine("== X Website -> Connector -> Tally (row written by the Laravel test)");
        string cpath = Environment.GetEnvironmentVariable("TFR_CONTRACT") ?? "";
        var web = cpath != "" && System.IO.File.Exists(cpath) ? MiniJson.Parse(System.IO.File.ReadAllText(cpath)) as IDictionary<string, object> : null;
        Check("X0", "Website row loaded (" + (cpath == "" ? "TFR_CONTRACT not set" : cpath) + ")", web != null);
        if (web != null)
        {
            Func<string, string> W = k => web.ContainsKey(k) && web[k] != null ? Convert.ToString(web[k], System.Globalization.CultureInfo.InvariantCulture) : "";
            var bt = st.Header(PushKind.Bank);
            bt.Rows.Add(8L, 101L, "B1", new DateTime(2025, 9, 11), "R16 NEFT Patel (web)", "R16-8", 0m, 25000m, 25000m, "Cash", W("ledger_name"), W("txn_type"), W("vch_type"), "", "saved");
            before = MockCount();
            r = conn.PushAll(s, false, None);
            string failText = V(PushKind.Bank, 8, "sync_error");
            Check("X1", "Entry with Bank Name 'Cash' refused by the Connector, nothing created", Failed(PushKind.Bank, 8) && failText.Contains("is not a bank ledger") && MockCount() == before, failText);
            // the website: TM bank submit with a valid Bank Name -> the exact values of the Laravel test
            var row8 = Row(PushKind.Bank, 8);
            row8["bank_name"] = W("bank_name"); row8["status"] = W("status"); row8["sync_error"] = W("sync_error");
            row8["amount"] = decimal.Parse(W("amount"), System.Globalization.CultureInfo.InvariantCulture);
            Check("X2", "Website wrote the 'Corrected on' mark with the previous reason, status saved, a valid Bank Name",
                  W("sync_error").StartsWith(SqlStore.CorrectedMark) && W("sync_error").Contains("Previous reason: ") && W("status") == "saved" && W("bank_name") != "", W("sync_error"));
            var cnt = conn.PushCounts(s);
            fr = conn.RefreshFailedEntries(s);
            Check("X3", "Connector Refresh returns it to Pending (sync_error cleared, status saved, same id, push history kept)",
                  V(PushKind.Bank, 8, "sync_error") == "" && V(PushKind.Bank, 8, "status") == "saved" && st.Attempts.Count(a => a.EntityId == 8 && a.Kind == PushKind.Bank) >= 1, fr.Summary());
            before = MockCount();
            r = conn.PushAll(s, false, None);
            Check("X4", "Push sends it once with the website's Bank Name: Synced, one voucher created", V(PushKind.Bank, 8, "status") == "Synced" && MockCount() == before + 1,
                  Counts(r) + " | " + V(PushKind.Bank, 8, "sync_error"));
            before = MockCount();
            r = conn.PushAll(s, false, None);
            fr = conn.RefreshFailedEntries(s);
            Check("X5", "Push / Refresh again: nothing sent twice (duplicate protection)", MockCount() == before && V(PushKind.Bank, 8, "status") == "Synced");
        }
    }
}
