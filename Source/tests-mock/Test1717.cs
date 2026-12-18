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
/// 1.7.17 MOCK tests (simulated Tally "mocktally17": the 1.7.16 mock plus ledgers under Bank OD A/c, a "Bank OCC A/c" group and a
/// sub-group of Bank OD A/c, and /mock/vouchers to read the voucher lines) + in-memory store. Not real TallyPrime / SQL Server.
///  F  failed entries corrected on the website -> Refresh counts: Failed down, Pending up -> Push once -> never again
///     (Sales, Purchase, Credit Note, Debit Note, Journal, Bank; header change with the website's mark, item-only change without it)
///  N  "What to do" of entries that stay failed (not corrected / request open)
///  K  Bank Account, Bank OD, Bank OCC (and a sub-group) for Payment, Receipt and Contra, debit / credit sides; Cash or an arbitrary
///     ledger never treated as a bank; a Contra with a non bank / cash ledger refused
///  D  identical bank rows (same date, party, amount, no reference) are separate vouchers
///  O  automatic OCR remarks are never sent as the narration; typed remarks are
/// Run: Test1717.Run(port) against "mocktally17 -port N -keep-remoteid". Optional TFR_CONTRACT = the row written by the Laravel test.
/// </summary>
public static class Test1717
{
    const string Guid1 = "a1b2c3d4-0000-4c1e-9f00-000000000001";
    const string Company = "Shah Traders Pvt Ltd";
    static readonly StringBuilder Out = new StringBuilder();
    static int pass, fail;
    static readonly CancellationToken None = CancellationToken.None;
    static readonly HttpClient http = new HttpClient();
    static int port;
    static MemoryStore st;

    static void Check(string id, string name, bool ok, string detail = "")
    {
        if (ok) pass++; else fail++;
        Out.AppendLine((ok ? "PASS " : "FAIL ") + id + "  " + name + (detail != "" ? "   [" + detail + "]" : ""));
    }
    static void Note(string s) { Out.AppendLine("     " + s); }
    static int MockCount() { return int.Parse(http.GetStringAsync("http://localhost:" + port + "/mock/count").Result.Trim()); }
    static string Counts(SyncReport r) { return string.Join(", ", r.Counts.Select(c => c.Key + "=" + c.Value)) + (r.Errors.Count > 0 ? " | errors: " + string.Join(" / ", r.Errors) : ""); }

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
    static DataRow Row(string kind, long id) { return st.Header(kind).Rows.Cast<DataRow>().First(x => Convert.ToInt64(x["id"]) == id); }
    static string V(string kind, long id, string col) { var r = Row(kind, id); return r[col] == DBNull.Value ? "" : Convert.ToString(r[col]); }
    static bool Failed(string kind, long id) { return V(kind, id, "sync_error") != "" && V(kind, id, "status") != "Synced"; }
    static bool Synced(string kind, long id) { return V(kind, id, "status") == "Synced"; }
    /// <summary>The website's mark, in the exact format of FailedEntryCorrection::mark() (Laravel 12-12-2026).</summary>
    static string Mark(string previous) { return "Corrected on 12-12-2026 17:30 by deo@demo.test. Previous reason: " + previous; }
    static void WebsiteCorrects(string kind, long id, string col, object value)
    {
        string old = V(kind, id, "sync_error");
        Row(kind, id)[col] = value;
        Row(kind, id)["sync_error"] = Mark(old);
    }

    sealed class MockLine { public string Ledger; public long Amt; }
    sealed class MockVch { public string Type, Number, Narration, Date; public List<MockLine> Lines = new List<MockLine>(); }
    static List<MockVch> Vouchers(string type)
    {
        string json = http.GetStringAsync("http://localhost:" + port + "/mock/vouchers?type=" + Uri.EscapeDataString(type)).Result;
        var list = MiniJson.Parse(json) as List<object> ?? new List<object>();
        var o = new List<MockVch>();
        foreach (var x in list)
        {
            var d = x as IDictionary<string, object>;
            if (d == null) continue;
            var v = new MockVch { Type = Convert.ToString(d["Type"]), Number = Convert.ToString(d["Number"]), Narration = Convert.ToString(d["Narration"]), Date = Convert.ToString(d["Date"]) };
            var lines = d.ContainsKey("Lines") ? d["Lines"] as List<object> : null;
            if (lines != null)
                foreach (var l in lines.Cast<IDictionary<string, object>>())
                    v.Lines.Add(new MockLine { Ledger = Convert.ToString(l["Ledger"]), Amt = Convert.ToInt64(l["Amt"], System.Globalization.CultureInfo.InvariantCulture) });
            o.Add(v);
        }
        return o;
    }
    /// <summary>The voucher of that type on that date with both ledgers; Dr = negative amount in Tally.</summary>
    static MockVch Find(string type, string date, string a, string b)
    {
        return Vouchers(type).FirstOrDefault(v => v.Date == date && v.Lines.Any(l => l.Ledger == a) && v.Lines.Any(l => l.Ledger == b));
    }
    static bool Dr(MockVch v, string ledger, long paise) { return v != null && v.Lines.Any(l => l.Ledger == ledger && l.Amt == -paise); }
    static bool Cr(MockVch v, string ledger, long paise) { return v != null && v.Lines.Any(l => l.Ledger == ledger && l.Amt == paise); }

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
        var d = new DateTime(2025, 9, 12);
        string inv = "id:l iPartyId:l upload_id invoice_no date:t party_name gst_no place_of_supply amount:d total_amount:d status vchType Remarks sales_ledger sales_ledger_name purchase_ledger purchase_ledger_name sgst:d cgst:d igst:d sgst_ledger_name cgst_ledger_name igst_ledger_name gst_mode roundoff_ledger_name roundoff:d" + PushCols;
        var sh = T(inv);
        sh.Rows.Add(1L, 101L, "U1", "R17/S/001", d, "Unknown Party Ltd", "", "", 1000m, 1180m, "saved", "", "", "", "Sales GST 18%", "", "", 90m, 90m, 0m, "SGST", "CGST", "", "standard", "", 0m);   // fails, header corrected (mark)
        sh.Rows.Add(2L, 101L, "U1", "R17/S/002", d, "Patel & Sons", "", "", 2000m, 2360m, "saved", "", "", "", "Sales GST 18%", "", "", 180m, 180m, 0m, "SGST", "CGST", "", "standard", "", 0m);       // item not in Tally; item-only correction
        sh.Rows.Add(3L, 101L, "U1", "R17/S/003", d, "Unknown Party Ltd", "", "", 1000m, 1180m, "saved", "", "", "", "Sales GST 18%", "", "", 90m, 90m, 0m, "SGST", "CGST", "", "standard", "", 0m);   // fails, never corrected
        sh.Rows.Add(4L, 101L, "U1", "R17/S/004", d, "Mehta Textiles", "", "", 1000m, 1180m, "saved", "",
                    "AMOUNTS PENDING - enter the amounts. OCR: document #264 \"Sales bill.pdf\"; check against the document. Needs checking: x", "", "Sales GST 18%", "", "", 90m, 90m, 0m, "SGST", "CGST", "", "standard", "", 0m);   // old OCR remarks
        sh.Rows.Add(5L, 101L, "U1", "R17/S/005", d, "Joshi Brothers", "", "", 1000m, 1180m, "saved", "", "Typed by the operator", "", "Sales GST 18%", "", "", 90m, 90m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        var si = T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d");
        si.Rows.Add(1L, 2L, "No Such Item", 2m, "Nos", 1000m, 2000m);
        st.PushData[PushKind.Sales] = Set(sh, si, T("id:l transaction_id:l ledger_name amount:d"));

        var ph = T(inv);
        ph.Rows.Add(1L, 101L, "P1", "R17-INV-1", d, "Unknown Supplier", "", "", 50000m, 59000m, "saved", "", "", "", "", "", "Purchase GST 18%", 4500m, 4500m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        st.PushData[PushKind.Purchase] = Set(ph, T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d"), T("id:l transaction_id:l ledger_name amount:d"));

        string note = "id:l iPartyId:l upload_id note_no note_date:t party_name party_ledger gst_no place_of_supply against_invoice vch_type sales_ledger sales_ledger_name purchase_ledger purchase_ledger_name remarks taxable_amount:d total_amount:d status is_delete:b sgst:d cgst:d igst:d sgst_ledger_name cgst_ledger_name igst_ledger_name gst_mode roundoff_ledger_name roundoff:d" + PushCols;
        var cn = T(note);
        cn.Rows.Add(1L, 101L, "C1", "R17/CN/001", d, "Unknown Party Ltd", "", "", "", "", "", "", "Sales GST 18%", "", "", "", 1000m, 1180m, "saved", false, 90m, 90m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        st.PushData[PushKind.CreditNote] = Set(cn, T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d"), T("id:l transaction_id:l ledger_name amount:d"));
        var dn = T(note);
        dn.Rows.Add(1L, 101L, "D1", "R17/DN/001", d, "Unknown Supplier", "", "", "", "", "", "", "", "", "Purchase GST 18%", "", 2000m, 2360m, "saved", false, 180m, 180m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        st.PushData[PushKind.DebitNote] = Set(dn, T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d"), T("id:l transaction_id:l ledger_name amount:d"));

        var jh = T("id:l iPartyId:l upload_id journal_no date:t narration total_debit:d total_credit:d status is_delete:b" + PushCols);
        jh.Rows.Add(1L, 101L, "J1", "R17/JV/1", d, "R17 provision", 15000m, 15000m, "saved", false);
        var ji = T("id:l transaction_id:l ledger_name dr_cr debit:d credit:d");
        ji.Rows.Add(1L, 1L, "No Such Ledger", "Dr", 15000m, 0m);
        ji.Rows.Add(2L, 1L, "Suspense", "Cr", 0m, 15000m);
        st.PushData[PushKind.Journal] = Set(jh, ji);

        var lh = T("id:l iPartyId:l Name Parent IsActive:b tally_guid tally_master_id:l sync_error pushed_on:t push_attempts:l");
        st.PushData[PushKind.Ledger] = Set(lh, T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d"), T("id:l transaction_id:l ledger_name amount:d"));

        var bh = T("id:l iPartyId:l upload_id txn_date:t narration ref_no debit:d credit:d amount:d bank_name ledger_name txn_type vch_type cheque_no status" + PushCols);
        var b = new DateTime(2025, 9, 13);
        bh.Rows.Add(1L, 101L, "B1", b, "R17 OD electricity", "", 4200m, 0m, 4200m, "ICICI OD", "Electricity", "Debit", "Payment", "", "saved");
        bh.Rows.Add(2L, 101L, "B1", b, "R17 OD receipt", "", 0m, 5100m, 5100m, "ICICI OD", "Patel & Sons", "Credit", "Receipt", "", "saved");
        bh.Rows.Add(3L, 101L, "B1", b, "R17 OCC rent", "", 15300m, 0m, 15300m, "Axis OCC", "Rent", "Debit", "Payment", "", "saved");
        bh.Rows.Add(4L, 101L, "B1", b, "R17 OCC receipt", "", 0m, 7700m, 7700m, "Axis OCC", "Mehta Textiles", "Credit", "Receipt", "", "saved");
        bh.Rows.Add(5L, 101L, "B1", b, "R17 CC salary", "", 30500m, 0m, 30500m, "SBI Cash Credit", "Salary", "Debit", "Payment", "", "saved");
        bh.Rows.Add(6L, 101L, "B1", b, "R17 OD to HDFC", "", 0m, 40000m, 40000m, "HDFC Bank", "ICICI OD", "Credit", "Contra", "", "saved");          // money into HDFC from the OD
        bh.Rows.Add(7L, 101L, "B1", b, "R17 cash into OCC", "", 0m, 9900m, 9900m, "Axis OCC", "Cash", "Credit", "Contra", "", "saved");            // cash deposited into the OCC
        bh.Rows.Add(8L, 101L, "B1", b, "R17 OCC to cash", "", 1200m, 0m, 1200m, "SBI Cash Credit", "Cash", "Debit", "Contra", "", "saved");       // cash withdrawn from the CC
        bh.Rows.Add(9L, 101L, "B1", b, "R17 contra rent", "", 800m, 0m, 800m, "HDFC Bank", "Rent", "Debit", "Contra", "", "saved");               // not a bank / cash ledger
        bh.Rows.Add(10L, 101L, "B1", b, "R17 cash as bank", "", 500m, 0m, 500m, "Cash", "Rent", "Debit", "Payment", "", "saved");                // Cash is not a bank
        bh.Rows.Add(11L, 101L, "B1", b, "R17 rent as bank", "", 500m, 0m, 500m, "Rent", "Salary", "Debit", "Payment", "", "saved");              // an arbitrary ledger
        bh.Rows.Add(12L, 101L, "B2", new DateTime(2025, 9, 14), "ABC Traders", "", 0m, 5000m, 5000m, "HDFC Bank", "Patel & Sons", "Credit", "Receipt", "", "saved");
        bh.Rows.Add(13L, 101L, "B2", new DateTime(2025, 9, 14), "ABC Traders", "", 0m, 5000m, 5000m, "HDFC Bank", "Patel & Sons", "Credit", "Receipt", "", "saved");
        bh.Rows.Add(14L, 101L, "B2", new DateTime(2025, 9, 14), "ABC Traders", "", 0m, 5000m, 5000m, "HDFC Bank", "Patel & Sons", "Credit", "Receipt", "", "saved");
        st.PushData[PushKind.Bank] = Set(bh);
    }

    static void RunAll()
    {
        Out.AppendLine("Balantro Tally Connector 1.7.17 MOCK tests " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
        Out.AppendLine("Simulated Tally (mocktally17) on port " + port + "; in-memory store. Not real TallyPrime / SQL Server.");
        Out.AppendLine();

        // unit: Contra ledgers and narration
        var lk = new TallyLookups();
        lk.Ledgers["HDFC Bank"] = new LedgerInfo { Name = "HDFC Bank", Parent = "Bank Accounts" };
        lk.Ledgers["ICICI OD"] = new LedgerInfo { Name = "ICICI OD", Parent = "Bank OD A/c" };
        lk.Ledgers["Axis OCC"] = new LedgerInfo { Name = "Axis OCC", Parent = "Bank OCC A/c" };
        lk.Ledgers["SBI CC"] = new LedgerInfo { Name = "SBI CC", Parent = "Cash Credit Accounts" };
        lk.Ledgers["Petty Cash"] = new LedgerInfo { Name = "Petty Cash", Parent = "Branch Cash" };
        lk.Ledgers["Rent"] = new LedgerInfo { Name = "Rent", Parent = "Indirect Expenses" };
        lk.GroupParents["Cash Credit Accounts"] = "Bank OD A/c"; lk.GroupParents["Branch Cash"] = "Cash-in-Hand";
        Check("U1", "Bank Name: Bank Accounts, Bank OD A/c, Bank OCC A/c and a sub-group of Bank OD A/c are bank ledgers; Petty Cash / Rent are not",
              lk.BankLedgerProblem("HDFC Bank") == null && lk.BankLedgerProblem("ICICI OD") == null && lk.BankLedgerProblem("Axis OCC") == null && lk.BankLedgerProblem("SBI CC") == null
              && lk.BankLedgerProblem("Petty Cash") != null && lk.BankLedgerProblem("Rent") != null);
        Check("U2", "Contra: bank (also OD / OCC / sub-group) and cash (also a sub-group of Cash-in-Hand) ledgers are accepted; Rent / unknown are refused",
              lk.ContraLedgerProblem("ICICI OD") == null && lk.ContraLedgerProblem("Axis OCC") == null && lk.ContraLedgerProblem("SBI CC") == null && lk.ContraLedgerProblem("Petty Cash") == null
              && lk.ContraLedgerProblem("Rent") != null && lk.ContraLedgerProblem("No Such") != null);
        Check("U3", "Narration: the old automatic OCR remarks become the invoice number (else the party); typed remarks unchanged",
              PushMap.Narration("OCR: document #264 \"Sales bill.pdf\"; check against the document", "INV-9", "ABC") == "INV-9"
              && PushMap.Narration("AMOUNTS PENDING - enter the amounts. OCR: document \"x.pdf\"; check against the document. Needs checking: y", "", "ABC") == "ABC"
              && PushMap.Narration("Typed by the operator", "INV-9", "ABC") == "Typed by the operator" && PushMap.Narration("", "INV-9", "ABC") == "");

        st = new MemoryStore();
        st.Users.Add(new PartyInfo { Id = 101, Name = "Shah Traders (demo client)", Guid = Guid1 });
        st.OperatorRows[501] = Tuple.Create("DataEntryOperator", true);
        st.Assigned.Add(Tuple.Create(101, 501L));
        var conn = new Connector(st, new TallyClient("localhost", port), AuthSession.ForTest(501, "deo@demo.test", "DataEntryOperator", TimeSpan.FromHours(2)), new AuthPolicy());
        conn.BlockNumberedPushIntoAutomatic = false;
        var s = conn.Open(Company, None);
        conn.SelectYear(s, "2025-2026");
        Seed();

        // ---------------------------------------------------------------- first Push
        int c0 = MockCount();
        var r = conn.PushAll(s, false, None);
        Note(Counts(r));
        Check("P1", "First Push: entries with a party / item / ledger not in Tally failed (S1, S2, S3, P1, C1, D1, J1); S4, S5 synced",
              Failed(PushKind.Sales, 1) && Failed(PushKind.Sales, 2) && Failed(PushKind.Sales, 3) && Failed(PushKind.Purchase, 1) && Failed(PushKind.CreditNote, 1)
              && Failed(PushKind.DebitNote, 1) && Failed(PushKind.Journal, 1) && Synced(PushKind.Sales, 4) && Synced(PushKind.Sales, 5),
              V(PushKind.Sales, 1, "sync_error") + " | " + V(PushKind.Journal, 1, "sync_error"));

        // ---------------------------------------------------------------- K: bank ledger types
        Out.AppendLine("== K Bank Account / Bank OD / Bank OCC");
        Check("K1", "Payment and Receipt with a Bank OD ledger synced (B1, B2)", Synced(PushKind.Bank, 1) && Synced(PushKind.Bank, 2), V(PushKind.Bank, 1, "sync_error"));
        Check("K2", "Payment and Receipt with a Bank OCC ledger synced (B3, B4)", Synced(PushKind.Bank, 3) && Synced(PushKind.Bank, 4), V(PushKind.Bank, 3, "sync_error"));
        Check("K3", "Payment with a ledger in a sub-group of Bank OD A/c synced (B5)", Synced(PushKind.Bank, 5), V(PushKind.Bank, 5, "sync_error"));
        Check("K4", "Contra HDFC Bank <- ICICI OD, Axis OCC <- Cash, SBI Cash Credit -> Cash synced (B6, B7, B8)", Synced(PushKind.Bank, 6) && Synced(PushKind.Bank, 7) && Synced(PushKind.Bank, 8),
              V(PushKind.Bank, 6, "sync_error") + " | " + V(PushKind.Bank, 7, "sync_error"));
        string bd = "2025-09-13";
        var v1 = Find("Payment", bd, "ICICI OD", "Electricity"); var v2 = Find("Receipt", bd, "ICICI OD", "Patel & Sons");
        var v3 = Find("Payment", bd, "Axis OCC", "Rent"); var v4 = Find("Receipt", bd, "Axis OCC", "Mehta Textiles");
        Check("K5", "Debit / credit sides: Payment = expense Dr, OD / OCC Cr; Receipt = OD / OCC Dr, party Cr",
              Dr(v1, "Electricity", 420000) && Cr(v1, "ICICI OD", 420000) && Dr(v2, "ICICI OD", 510000) && Cr(v2, "Patel & Sons", 510000)
              && Dr(v3, "Rent", 1530000) && Cr(v3, "Axis OCC", 1530000) && Dr(v4, "Axis OCC", 770000) && Cr(v4, "Mehta Textiles", 770000));
        var v6 = Find("Contra", bd, "HDFC Bank", "ICICI OD"); var v7 = Find("Contra", bd, "Axis OCC", "Cash"); var v8 = Find("Contra", bd, "SBI Cash Credit", "Cash");
        Check("K6", "Contra sides: money into the bank account Dr (HDFC 40,000 Dr / ICICI OD Cr; Axis OCC Dr / Cash Cr); withdrawal: Cash Dr / SBI Cash Credit Cr",
              Dr(v6, "HDFC Bank", 4000000) && Cr(v6, "ICICI OD", 4000000) && Dr(v7, "Axis OCC", 990000) && Cr(v7, "Cash", 990000) && Dr(v8, "Cash", 120000) && Cr(v8, "SBI Cash Credit", 120000));
        Check("K7", "Contra with a ledger that is not bank / cash (Rent) refused before sending", Failed(PushKind.Bank, 9) && V(PushKind.Bank, 9, "sync_error").Contains("A Contra moves money between bank / cash ledgers only"),
              V(PushKind.Bank, 9, "sync_error"));
        Check("K8", "Cash and an arbitrary ledger (Rent) are never treated as the bank (B10, B11 refused)",
              Failed(PushKind.Bank, 10) && V(PushKind.Bank, 10, "sync_error").Contains("not a bank ledger") && Failed(PushKind.Bank, 11) && V(PushKind.Bank, 11, "sync_error").Contains("not a bank ledger"));
        Check("K9", "Refused bank entries created nothing (Contra Rent, Cash / Rent as bank)",
              Find("Contra", bd, "HDFC Bank", "Rent") == null && Find("Payment", bd, "Cash", "Rent") == null && Find("Payment", bd, "Rent", "Salary") == null);

        // ---------------------------------------------------------------- D: identical bank rows
        var abc = Vouchers("Receipt").Where(v => v.Date == "2025-09-14" && v.Lines.Any(l => l.Ledger == "Patel & Sons" && l.Amt == 500000)).ToList();
        Check("D1", "Three identical bank receipts (same date, party, amount, no reference) are three vouchers in Tally", Synced(PushKind.Bank, 12) && Synced(PushKind.Bank, 13) && Synced(PushKind.Bank, 14) && abc.Count == 3,
              abc.Count + " voucher(s)");

        // ---------------------------------------------------------------- O: OCR remarks
        var s4 = Vouchers("Sales").FirstOrDefault(v => v.Number == "R17/S/004"); var s5 = Vouchers("Sales").FirstOrDefault(v => v.Number == "R17/S/005");
        Check("O1", "Old automatic OCR remarks not sent: narration = the invoice number; typed remarks sent unchanged",
              s4 != null && s4.Narration == "R17/S/004" && s5 != null && s5.Narration == "Typed by the operator", (s4 != null ? s4.Narration : "-") + " | " + (s5 != null ? s5.Narration : "-"));

        // ---------------------------------------------------------------- F: corrected on the website -> Pending -> Push once
        Out.AppendLine("== F Failed entries corrected on the website");
        var before = conn.PushCounts(s);
        Func<Dictionary<string, int[]>, string> show = cnt => string.Join(" ", cnt.Select(k => k.Key + " " + k.Value[0] + "/" + k.Value[1]));
        Note("counts (pending/failed) before: " + show(before));
        // the website: TM / FM save of the corrected entries (header -> the mark; S2 only its item row -> no mark, data differs)
        WebsiteCorrects(PushKind.Sales, 1, "party_name", "Mehta Textiles");
        st.PushData[PushKind.Sales].Tables["Items"].Rows.Cast<DataRow>().First(x => Convert.ToInt64(x["transaction_id"]) == 2)["item_name"] = "MS Pipe 1in";
        WebsiteCorrects(PushKind.Purchase, 1, "party_name", "Tata Steel Ltd");
        WebsiteCorrects(PushKind.CreditNote, 1, "party_name", "Mehta Textiles");
        WebsiteCorrects(PushKind.DebitNote, 1, "party_name", "Tata Steel Ltd");
        string oldJ = V(PushKind.Journal, 1, "sync_error");
        st.PushData[PushKind.Journal].Tables["Items"].Rows.Cast<DataRow>().First(x => Convert.ToInt64(x["id"]) == 1)["ledger_name"] = "Rent";
        Row(PushKind.Journal, 1)["sync_error"] = Mark(oldJ);
        WebsiteCorrects(PushKind.Bank, 9, "ledger_name", "Cash");          // Contra corrected to a cash ledger
        WebsiteCorrects(PushKind.Bank, 10, "bank_name", "ICICI OD");       // bank corrected to an OD ledger
        string web = Environment.GetEnvironmentVariable("TFR_CONTRACT") ?? "";
        if (web != "" && System.IO.File.Exists(web))
        {
            // the exact sync_error text the Laravel test wrote
            var w = MiniJson.Parse(System.IO.File.ReadAllText(web)) as IDictionary<string, object>;
            if (w != null && w.ContainsKey("sync_error")) { Row(PushKind.Bank, 11)["bank_name"] = "HDFC Bank"; Row(PushKind.Bank, 11)["sync_error"] = Convert.ToString(w["sync_error"]); Note("B11 uses the Laravel row: " + Convert.ToString(w["sync_error"])); }
        }
        else WebsiteCorrects(PushKind.Bank, 11, "bank_name", "HDFC Bank");

        // Refresh counts = Refresh of failed entries + counts (the UI calls both)
        var fr = conn.RefreshFailedEntries(s);
        var after = conn.PushCounts(s);
        Note(fr.Summary()); Note("counts (pending/failed) after: " + show(after));
        Check("F1", "Refresh counts: Sales Failed 3 -> 1 and Pending 0 -> 2 (S1 header with the mark, S2 item-only change found by the data comparison)",
              before[PushKind.Sales][1] == 3 && after[PushKind.Sales][1] == 1 && after[PushKind.Sales][0] == 2, show(after));
        Check("F2", "Refresh counts: Purchase, Credit Note, Debit Note, Journal each Failed 1 -> 0 and Pending 0 -> 1",
              new[] { PushKind.Purchase, PushKind.CreditNote, PushKind.DebitNote, PushKind.Journal }.All(k => before[k][1] == 1 && after[k][1] == 0 && after[k][0] == 1), show(after));
        Check("F3", "Refresh counts: Bank Failed 3 -> 0, Pending 0 -> 3 (Contra ledger, OD bank, the Laravel-written row)", before[PushKind.Bank][1] == 3 && after[PushKind.Bank][1] == 0 && after[PushKind.Bank][0] == 3, show(after));
        Check("F4", "Ids and push history kept: same ids, attempts not touched, one audit row per return", fr.Returned == 9 && st.Audits.Count(a => a.Event == "ReturnedToPending") == 9, fr.Summary());
        int mc = MockCount();
        r = conn.PushAll(s, false, None);
        Note(Counts(r));
        var corrected = new[] { Tuple.Create(PushKind.Sales, 1L), Tuple.Create(PushKind.Sales, 2L), Tuple.Create(PushKind.Purchase, 1L), Tuple.Create(PushKind.CreditNote, 1L),
                                Tuple.Create(PushKind.DebitNote, 1L), Tuple.Create(PushKind.Journal, 1L), Tuple.Create(PushKind.Bank, 9L), Tuple.Create(PushKind.Bank, 10L), Tuple.Create(PushKind.Bank, 11L) };
        Check("F5", "Push sends every corrected entry once with the latest data: all Synced, Tally +9 vouchers", corrected.All(x => Synced(x.Item1, x.Item2)) && MockCount() == mc + 9,
              string.Join(" ", corrected.Where(x => !Synced(x.Item1, x.Item2)).Select(x => x.Item1 + "-" + x.Item2 + ":" + V(x.Item1, x.Item2, "sync_error"))) + " | +" + (MockCount() - mc));
        Check("F6", "Tally got the corrected data: S1 party Mehta Textiles, J1 ledger Rent, B10 bank ICICI OD",
              Vouchers("Sales").Any(v => v.Number == "R17/S/001" && v.Lines.Any(l => l.Ledger == "Mehta Textiles")) && Vouchers("Journal").Any(v => v.Lines.Any(l => l.Ledger == "Rent" && l.Amt == -1500000))
              && Find("Payment", bd, "ICICI OD", "Rent") != null);
        mc = MockCount();
        fr = conn.RefreshFailedEntries(s);
        r = conn.PushAll(s, false, None);
        fr = conn.RefreshFailedEntries(s);
        Check("F7", "Refresh + Push + Refresh again: nothing sent twice", MockCount() == mc && corrected.All(x => Synced(x.Item1, x.Item2)), "+" + (MockCount() - mc));

        // ---------------------------------------------------------------- N: what to do for entries that stay failed
        var list = conn.FailedPushExplained(s);
        var s3 = list.Rows.Cast<DataRow>().FirstOrDefault(x => Convert.ToString(x["kind"]) == PushKind.Sales && Convert.ToInt64(x["id"]) == 3);
        Check("N1", "Failed Entries shows why S3 is still failed and what to do (not corrected: correct + Refresh counts, or request a retry)",
              s3 != null && Convert.ToString(s3["state"]) == "Needs correction" && Convert.ToString(s3["next_step"]).Contains("Refresh counts") && Convert.ToString(s3["next_step"]).Contains("request a retry"),
              s3 != null ? Convert.ToString(s3["state"]) + ": " + Convert.ToString(s3["next_step"]) : "not listed");
        long req = st.WebsiteRequest(101, Guid1, PushKind.Sales, 3, "Retry", 501);
        WebsiteCorrects(PushKind.Sales, 3, "party_name", "Joshi Brothers");
        list = conn.FailedPushExplained(s);
        s3 = list.Rows.Cast<DataRow>().FirstOrDefault(x => Convert.ToString(x["kind"]) == PushKind.Sales && Convert.ToInt64(x["id"]) == 3);
        Check("N2", "A corrected entry with an open retry request: listed as blocked with the reason; the list changed nothing",
              s3 != null && Convert.ToString(s3["state"]) == "Corrected - blocked" && Convert.ToString(s3["next_step"]).Contains("retry request is open") && V(PushKind.Sales, 3, "sync_error").StartsWith("Corrected on"),
              s3 != null ? Convert.ToString(s3["state"]) + ": " + Convert.ToString(s3["next_step"]) : "not listed");
        mc = MockCount();
        fr = conn.RefreshFailedEntries(s);
        r = conn.PushAll(s, false, None);
        Check("N3", "Push does not bypass the open retry request (not sent, stays failed with the reason)", Failed(PushKind.Sales, 3) && MockCount() == mc && V(PushKind.Sales, 3, "sync_error").StartsWith("Not sent again automatically"));
        st.WebsiteApprove(req, 902);
        r = conn.RunApprovedRetries(s, None);
        Check("N4", "After approval, Run approved retries sends it once (Synced, +1)", Synced(PushKind.Sales, 3) && MockCount() == mc + 1, Counts(r));
    }
}
