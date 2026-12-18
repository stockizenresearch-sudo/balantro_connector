using System;
using System.Collections.Generic;
using System.Data;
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
/// 1.7.19 tests: a ledger name sent by Balantro that differs from Tally's ledger name only in upper / lower case or white space
/// (for example "Sales 18%" against Tally's "SALES  18%" with two spaces) is resolved to that ONE Tally ledger and sent with Tally's
/// own name; a missing ledger keeps its message; two different Tally ledgers that match are never guessed between.
///  U  the lookup itself (TallyLookups) and the XML reading of ledger names (no Tally)
///  E  end to end against the simulated Tally "mocktally17" (in-memory store): Sales, Purchase, Credit Note, Debit Note, With Item,
///     rate-wise GST, party ledger, missing, ambiguous, other company, ledger push (no duplicate ledger), log lines.
/// Not real TallyPrime / SQL Server. Run: Test1719.Run(port) against "mocktally17 -port N -keep-remoteid".
/// </summary>
public static class Test1719
{
    const string Guid1 = "a1b2c3d4-0000-4c1e-9f00-000000000001";
    const string Company = "Shah Traders Pvt Ltd";
    const string Company2 = "શ્રી ગણેશ એન્ટરપ્રાઇઝ";
    static readonly StringBuilder Out = new StringBuilder();
    static int pass, fail;
    static readonly CancellationToken None = CancellationToken.None;
    static readonly HttpClient http = new HttpClient();
    static int port;
    static MemoryStore st;
    static readonly List<string> logs = new List<string>();

    static void Check(string id, string name, bool ok, string detail = "")
    {
        if (ok) pass++; else fail++;
        Out.AppendLine((ok ? "PASS " : "FAIL ") + id + "  " + name + (detail != "" ? "   [" + detail + "]" : ""));
    }
    static void Note(string s) { Out.AppendLine("     " + s); }

    public static string Run(int mockPort)
    {
        port = mockPort;
        Out.AppendLine("Balantro Tally Connector 1.7.19 tests " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
        Out.AppendLine("U: lookup and XML unit tests (no Tally). E: simulated Tally (mocktally17) on port " + port + " + in-memory store. Not real TallyPrime / SQL Server.");
        Out.AppendLine();
        try { Units(); } catch (Exception ex) { fail++; Out.AppendLine("FAIL  unit tests stopped: " + ex); }
        try { EndToEnd(); } catch (Exception ex) { fail++; Out.AppendLine("FAIL  end-to-end tests stopped: " + ex); }
        Out.AppendLine();
        Out.AppendLine("RESULT: " + pass + " passed, " + fail + " failed");
        return Out.ToString();
    }

    // ------------------------------------------------------------------------------------------------------------ unit

    static LedgerInfo L(string name, string guid, long mid, string parent) { return new LedgerInfo { Name = name, GUID = guid, MasterID = mid, Parent = parent }; }

    static void Units()
    {
        var lk = new TallyLookups { Company = "Test Co" };
        var sales = L("SALES  18%", "g-1", 1, "Sales Accounts");          // two spaces, as in the reported company
        lk.AddLedgerName(sales.Name, sales);
        lk.AddLedgerName("S18", sales);                                    // an alias of the same ledger
        var exact = L("Sales GST 18%", "g-2", 2, "Sales Accounts");
        lk.AddLedgerName(exact.Name, exact);
        var d1 = L("Discount 5%", "g-3", 3, "Indirect Expenses");
        var d2 = L("Discount  5%", "g-4", 4, "Indirect Expenses");        // a DIFFERENT ledger whose name differs only in spaces
        lk.AddLedgerName(d1.Name, d1); lk.AddLedgerName(d2.Name, d2);
        var exp = L("Sales 18% Export", "g-5", 5, "Sales Accounts");
        lk.AddLedgerName(exp.Name, exp);

        string tn, pr;
        var r = lk.ResolveLedger("Sales GST 18%", out tn, out pr);
        Check("U1", "Exact name: found, sent unchanged", r == exact && tn == "Sales GST 18%" && pr == "");
        r = lk.ResolveLedger("sales gst 18%", out tn, out pr);
        Check("U2a", "Case only (exact apart from case): found as before 1.7.19, name sent as given", r == exact && tn == "sales gst 18%");
        r = lk.ResolveLedger("Sales 18%", out tn, out pr);
        Check("U2b", "'Sales 18%' -> Tally 'SALES  18%' (case AND two spaces): found, Tally's name is sent", r == sales && tn == "SALES  18%" && pr == "", tn);
        r = lk.ResolveLedger("  Sales GST 18%  ", out tn, out pr);
        Check("U3a", "Leading / trailing spaces: found (exact path)", r == exact && tn == "Sales GST 18%");
        r = lk.ResolveLedger("Sales 18%", out tn, out pr);
        Check("U3b", "Non-breaking space inside the name: found, Tally's name sent", r == sales && tn == "SALES  18%");
        r = lk.ResolveLedger("Sales\t18%​", out tn, out pr);
        Check("U3c", "Tab and zero-width space: found", r == sales && tn == "SALES  18%");
        r = lk.ResolveLedger("s18", out tn, out pr);
        Check("U4a", "Alias (exact apart from case): found", r == sales && tn == "s18");
        r = lk.ResolveLedger("S 18", out tn, out pr);
        Check("U4b", "Alias with a space: found; the ledger's PRIMARY name is sent", r == sales && tn == "SALES  18%", tn);
        r = lk.ResolveLedger("Sales 28%", out tn, out pr);
        Check("U5", "Missing ledger: not found, no problem text (caller keeps 'does not exist')", r == null && pr == "");
        r = lk.ResolveLedger("Discount 5%", out tn, out pr);
        Check("U6a", "Two similar ledgers 'Discount 5%' / 'Discount  5%': the exact one is used", r == d1 && tn == "Discount 5%");
        r = lk.ResolveLedger("Discount  5%", out tn, out pr);
        Check("U6b", "... and the other exact one", r == d2 && tn == "Discount  5%");
        r = lk.ResolveLedger("discount   5%", out tn, out pr);
        Check("U6c", "Neither exact, both match without spaces: NOT resolved, both named in the problem", r == null && pr.Contains("'Discount 5%'") && pr.Contains("'Discount  5%'") && pr.Contains("None is chosen"), pr);
        r = lk.ResolveLedger("Sales 18 % Export", out tn, out pr);
        Check("U6d", "Similar but different names stay apart: 'Sales 18 % Export' -> 'Sales 18% Export', not 'SALES  18%'", r == exp && tn == "Sales 18% Export");
        r = lk.ResolveLedger("Sales 18%-Export", out tn, out pr);
        Check("U6e", "A different character is never ignored: 'Sales 18%-Export' is not found", r == null && pr == "");
        var other = new TallyLookups { Company = "Other Co" };
        var o1 = L("Export  Sales", "o-1", 1, "Sales Accounts");
        other.AddLedgerName(o1.Name, o1);
        Check("U7", "Lookups are per company: 'Export Sales' found in the other company only", lk.Ledger("Export Sales") == null && other.Ledger("Export Sales") == o1);
        Check("U8", "Ledger() (used by the bank / contra checks, ledger push, confirm) also finds the spacing variant", lk.Ledger("sales 18%") == sales);
        Check("U9", "ShowSpaces makes two spaces visible", TallyLookups.ShowSpaces("SALES  18%") == "SALES··18%" && TallyLookups.ShowSpaces("A B") == "A[U+00A0]B",
              TallyLookups.ShowSpaces("SALES  18%"));

        // XML: Tally's ledger names are read with their inner spaces; nameless / odd answers add nothing
        string xml = "<ENVELOPE><BODY><DATA><COLLECTION>" +
                     "<LEDGER NAME=\"SALES  18%\"><LANGUAGENAME.LIST><NAME.LIST TYPE=\"String\"><NAME>SALES  18%</NAME><NAME>S 18</NAME></NAME.LIST></LANGUAGENAME.LIST><PARENT>Sales Accounts</PARENT><GUID>x-1</GUID></LEDGER>" +
                     "<LEDGER><PARENT>Sales Accounts</PARENT></LEDGER>" +
                     "<LEDGER NAME=\"  Round Off  \"><PARENT>Indirect Expenses</PARENT></LEDGER>" +
                     "</COLLECTION></DATA></BODY></ENVELOPE>";
        var root = TallyXml.ParseDocument(new MemoryStream(Encoding.UTF8.GetBytes(xml)));
        var ledgers = new List<Node>();
        Walk(root, "LEDGER", ledgers);
        var xl = new TallyLookups();
        foreach (var n in ledgers)
        {
            var li = TallySyncService_LedgerInfoFrom(n);
            if (li.Name == "") continue;
            foreach (var nm in TallyClient.AllNames(n)) xl.AddLedgerName(nm, li);
        }
        string t2, p2;
        var x1 = xl.ResolveLedger("Sales 18%", out t2, out p2);
        Check("U10", "XML: NAME=\"SALES  18%\" keeps its two spaces and resolves; a LEDGER without a name is skipped; spaces at the ends are trimmed",
              x1 != null && t2 == "SALES  18%" && xl.Ledgers.Count == 3 && xl.Ledger("Round Off") != null, string.Join(" | ", xl.Ledgers.Keys));
        bool threw = false;
        try { TallyXml.ParseDocument(new MemoryStream(Encoding.UTF8.GetBytes(""))); } catch (FormatException) { threw = true; }
        Check("U11", "XML: an empty answer is an error (never an empty ledger list that would make every ledger 'missing' silently)", threw);
        var cut = new TallyLookups();
        try
        {
            var part = TallyXml.ParseDocument(new MemoryStream(Encoding.UTF8.GetBytes("<ENVELOPE><LEDGER NAME=\"SALES  18%\"><PARENT>Sales")));
            var pl = new List<Node>(); Walk(part, "LEDGER", pl);
            foreach (var n in pl) { var li = TallySyncService_LedgerInfoFrom(n); if (li.Name != "") foreach (var nm in TallyClient.AllNames(n)) cut.AddLedgerName(nm, li); }
        }
        catch (Exception) { }
        Check("U12", "XML: a cut-off answer never yields a different ledger: only names actually present can match", cut.Ledger("Sales 28%") == null && (cut.Ledgers.Count == 0 || cut.Ledger("Sales 18%") != null));
    }

    static LedgerInfo TallySyncService_LedgerInfoFrom(Node n)
    {
        var m = typeof(TallySyncService).GetMethod("LedgerInfoFrom", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        return (LedgerInfo)m.Invoke(null, new object[] { n });
    }

    static void Walk(Node n, string name, List<Node> o)
    {
        if (n == null) return;
        if (string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase)) { o.Add(n); return; }
        foreach (var k in n.Kids) Walk(k, name, o);
    }

    // ------------------------------------------------------------------------------------------------------------ end to end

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
    const string GstCols = "id:l transaction_id:l gst_rate:d taxable:d ledger_name amount:d cgst_ledger_name cgst_amount:d sgst_ledger_name sgst_amount:d igst_ledger_name igst_amount:d";
    static DataRow Row(string kind, long id) { return st.Header(kind).Rows.Cast<DataRow>().First(x => Convert.ToInt64(x["id"]) == id); }
    static string V(string kind, long id, string col) { var r = Row(kind, id); return r[col] == DBNull.Value ? "" : Convert.ToString(r[col]); }

    sealed class MockLine { public string Ledger; public long Amt; }
    sealed class MockVch { public string Type, Narration; public List<MockLine> Lines = new List<MockLine>(); }
    static List<MockVch> Vouchers(string type)
    {
        string json = http.GetStringAsync("http://localhost:" + port + "/mock/vouchers?type=" + Uri.EscapeDataString(type)).Result;
        var list = MiniJson.Parse(json) as List<object> ?? new List<object>();
        var o = new List<MockVch>();
        foreach (var x in list)
        {
            var d = x as IDictionary<string, object>;
            if (d == null) continue;
            var v = new MockVch { Type = Convert.ToString(d["Type"]), Narration = Convert.ToString(d["Narration"]) };
            var lines = d.ContainsKey("Lines") ? d["Lines"] as List<object> : null;
            if (lines != null)
                foreach (var l in lines.Cast<IDictionary<string, object>>())
                    v.Lines.Add(new MockLine { Ledger = Convert.ToString(l["Ledger"]), Amt = Convert.ToInt64(l["Amt"], System.Globalization.CultureInfo.InvariantCulture) });
            o.Add(v);
        }
        return o;
    }
    static MockVch ByNarration(string type, string narration) { return Vouchers(type).FirstOrDefault(v => v.Narration == narration); }
    static long Sum(MockVch v, string ledger) { return v == null ? 0 : v.Lines.Where(l => l.Ledger == ledger).Sum(l => l.Amt); }
    static string Show(MockVch v) { return v == null ? "(not in Tally)" : string.Join(", ", v.Lines.Select(l => "'" + l.Ledger + "' " + (l.Amt / 100m).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture))); }
    /// <summary>upper / lower case ignored: a name that differs from Tally's only in case is sent as given, as before 1.7.19 (Tally accepts it)</summary>
    static long SumCI(MockVch v, string ledger) { return v == null ? 0 : v.Lines.Where(l => string.Equals(l.Ledger, ledger, StringComparison.OrdinalIgnoreCase)).Sum(l => l.Amt); }
    static long Net(MockVch v) { return v == null ? -1 : v.Lines.Sum(l => l.Amt); }

    /// <summary>Creates ledgers directly in the simulated Tally (as a user would in TallyPrime).</summary>
    static string CreateInTally(string company, params string[] nameParent)
    {
        var b = new StringBuilder("<ENVELOPE><HEADER><TALLYREQUEST>Import Data</TALLYREQUEST></HEADER><BODY><IMPORTDATA><REQUESTDESC><REPORTNAME>All Masters</REPORTNAME>" +
                                  "<STATICVARIABLES><SVCURRENTCOMPANY>" + Util.Esc(company) + "</SVCURRENTCOMPANY></STATICVARIABLES></REQUESTDESC><REQUESTDATA><TALLYMESSAGE>");
        for (int i = 0; i < nameParent.Length; i += 2)
            b.Append("<LEDGER NAME=\"" + Util.Esc(nameParent[i]) + "\" ACTION=\"Create\"><NAME>" + Util.Esc(nameParent[i]) + "</NAME><PARENT>" + Util.Esc(nameParent[i + 1]) + "</PARENT></LEDGER>");
        b.Append("</TALLYMESSAGE></REQUESTDATA></IMPORTDATA></BODY></ENVELOPE>");
        var resp = http.PostAsync("http://localhost:" + port + "/", new StringContent(b.ToString(), Encoding.UTF8, "text/xml")).Result;
        return resp.Content.ReadAsStringAsync().Result;
    }

    /// <summary>Every ledger name of a company in the simulated Tally (read like the connector reads them).</summary>
    static List<string> TallyLedgerNames(string company)
    {
        var o = new List<string>();
        new TallyClient("localhost", port).Stream(None, TallyClient.CollectionRequest(company, "Ledger", "Name, Parent", "", null, null), n => o.Add(TallyClient.ObjName(n)));
        return o;
    }

    static void EndToEnd()
    {
        var created = CreateInTally(Company, "SALES  18%", "Sales Accounts", "Discount 5%", "Indirect Expenses", "Discount  5%", "Indirect Expenses");
        CreateInTally(Company2, "Export  Sales", "Sales Accounts");
        var names = TallyLedgerNames(Company);
        Check("E0", "Setup: Tally has 'SALES  18%' (two spaces), 'Discount 5%' and 'Discount  5%'; the other company has 'Export  Sales'",
              names.Contains("SALES  18%") && names.Contains("Discount 5%") && names.Contains("Discount  5%") && TallyLedgerNames(Company2).Contains("Export  Sales"),
              created.Replace("\n", " ").Substring(0, Math.Min(160, created.Length)));
        int salesLike = names.Count(n => TallyLookups.SpacingKey(n) == "SALES18%");

        st = new MemoryStore();
        st.Users.Add(new PartyInfo { Id = 101, Name = "Shah Traders (demo client)", Guid = Guid1 });
        st.OperatorRows[501] = Tuple.Create("DataEntryOperator", true);
        st.Assigned.Add(Tuple.Create(101, 501L));
        var conn = new Connector(st, new TallyClient("localhost", port), AuthSession.ForTest(501, "deo@demo.test", "DataEntryOperator", TimeSpan.FromHours(2)), new AuthPolicy());
        conn.BlockNumberedPushIntoAutomatic = false;
        conn.Log += m => { lock (logs) logs.Add(m); };
        var s = conn.Open(Company, None);
        conn.SelectYear(s, "2025-2026");

        var d = new DateTime(2025, 9, 20);
        string inv = "id:l iPartyId:l upload_id invoice_no date:t party_name gst_no place_of_supply amount:d total_amount:d status vchType Remarks sales_ledger sales_ledger_name purchase_ledger purchase_ledger_name sgst:d cgst:d igst:d sgst_ledger_name cgst_ledger_name igst_ledger_name gst_mode roundoff_ledger_name roundoff:d" + PushCols;
        var sh = T(inv); var sg = T(GstCols); var si = T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d");
        // S1 standard GST, 'Sales 18%' as on the website; GST ledgers in other case / with spaces at the ends
        sh.Rows.Add(1L, 101L, "L1", "L19/S/1", d, "Patel & Sons", "", "", 10000m, 11800m, "saved", "", "L-S1", "", "Sales 18%", "", "", 900m, 900m, 0m, " SGST ", "cgst", "", "standard", "", 0m);
        // S2 rate-wise GST rows (ledger with a non-breaking space)
        sh.Rows.Add(2L, 101L, "L1", "L19/S/2", d, "Mehta Textiles", "", "", 15000m, 17700m, "saved", "", "L-S2", "", "Sales 18%", "", "", 1350m, 1350m, 0m, "", "", "", "custom", "", 0m);
        sg.Rows.Add(1L, 2L, 18m, 10000m, "Sales 18%", 10000m, "CGST", 900m, "SGST", 900m, "", 0m);
        sg.Rows.Add(2L, 2L, 18m, 5000m, "Sales\u00A018%", 5000m, "CGST", 450m, "SGST", 450m, "", 0m);
        // S3 With Item: the items' ledger
        sh.Rows.Add(3L, 101L, "L1", "L19/S/3", d, "Joshi Brothers", "", "", 3000m, 3540m, "saved", "", "L-S3", "", "SALES 18%", "", "", 270m, 270m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        si.Rows.Add(1L, 3L, "MS Pipe 1in", 2m, "Nos", 1000m, 2000m);
        si.Rows.Add(2L, 3L, "MS Pipe 2in", 1m, "Nos", 1000m, 1000m);
        // S4 a ledger that really does not exist
        sh.Rows.Add(4L, 101L, "L1", "L19/S/4", d, "Patel & Sons", "", "", 1000m, 1180m, "saved", "", "L-S4", "", "Sales 28%", "", "", 90m, 90m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        // S5 two different Tally ledgers match without spaces: never guessed
        sh.Rows.Add(5L, 101L, "L1", "L19/S/5", d, "Patel & Sons", "", "", 1000m, 1180m, "saved", "", "L-S5", "", "Discount   5%", "", "", 90m, 90m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        // S6 a ledger of the OTHER company only
        sh.Rows.Add(6L, 101L, "L1", "L19/S/6", d, "Patel & Sons", "", "", 1000m, 1180m, "saved", "", "L-S6", "", "Export Sales", "", "", 90m, 90m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        // S7 the party ledger with extra spaces
        sh.Rows.Add(7L, 101L, "L1", "L19/S/7", d, "Patel  &  Sons", "", "", 1000m, 1180m, "saved", "", "L-S7", "", "Sales GST 18%", "", "", 90m, 90m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        // S8 exact names: unchanged behaviour
        sh.Rows.Add(8L, 101L, "L1", "L19/S/8", d, "Ambika Steel", "", "", 2000m, 2360m, "saved", "", "L-S8", "", "Sales GST 18%", "", "", 180m, 180m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        st.PushData[PushKind.Sales] = Set(sh, si, sg);

        var ph = T(inv);
        ph.Rows.Add(1L, 101L, "L2", "L19-P-1", d, "Tata Steel Ltd", "", "", 10000m, 11800m, "saved", "", "L-P1", "", "", "", "purchase  gst  18%", 0m, 0m, 1800m, "", "", "igst", "standard", "", 0m);
        st.PushData[PushKind.Purchase] = Set(ph, T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d"), T(GstCols));
        string note = "id:l iPartyId:l upload_id note_no note_date:t party_name party_ledger gst_no place_of_supply against_invoice vch_type sales_ledger sales_ledger_name purchase_ledger purchase_ledger_name remarks taxable_amount:d total_amount:d status is_delete:b sgst:d cgst:d igst:d sgst_ledger_name cgst_ledger_name igst_ledger_name gst_mode roundoff_ledger_name roundoff:d" + PushCols;
        var cn = T(note);
        cn.Rows.Add(1L, 101L, "L3", "L19/C/1", d, "Patel & Sons", "", "", "", "", "", "", "Sales 18%", "", "", "L-C1", 1000m, 1180m, "saved", false, 90m, 90m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        st.PushData[PushKind.CreditNote] = Set(cn, T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d"), T(GstCols));
        var dn = T(note);
        dn.Rows.Add(1L, 101L, "L4", "L19/D/1", d, "Tata Steel Ltd", "", "", "", "", "", "", "", "", "PURCHASE GST 18%", "L-D1", 1000m, 1180m, "saved", false, 90m, 90m, 0m, "SGST", "CGST", "", "standard", "", 0m);
        st.PushData[PushKind.DebitNote] = Set(dn, T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d"), T(GstCols));
        // a ledger created on the website with the Balantro spelling: must not become a second ledger in Tally
        var led = T("id:l iPartyId:l Name Parent MailingName AddressLine1 AddressLine2 City State Country Pincode GstNo GstRegistrationType OpeningBalance:d OpeningType IsActive:b tally_guid tally_master_id:l sync_error pushed_on:t push_attempts:l");
        led.Rows.Add(1L, 101L, "Sales 18%", "Sales Accounts", "", "", "", "", "", "", "", "", "", 0m, "Cr", true);
        st.PushData[PushKind.Ledger] = Set(led);

        var r = conn.PushAll(s, false, None);
        Note(string.Join(", ", r.Counts.Select(c => c.Key + "=" + c.Value)) + (r.Errors.Count > 0 ? " | errors: " + string.Join(" / ", r.Errors.Take(8)) : ""));

        var s1 = ByNarration("Sales", "L-S1");
        Check("E1", "Sales (standard GST) with 'Sales 18%': Synced; Tally got the line on its own ledger 'SALES  18%' (10,000 Cr), CGST / SGST 900, party 11,800 Dr",
              V(PushKind.Sales, 1, "status") == "Synced" && Sum(s1, "SALES  18%") == 1000000 && SumCI(s1, "CGST") == 90000 && SumCI(s1, "SGST") == 90000 && Sum(s1, "Patel & Sons") == -1180000 && Net(s1) == 0,
              V(PushKind.Sales, 1, "sync_error") + " " + Show(s1));
        var s2 = ByNarration("Sales", "L-S2");
        Check("E2", "Sales rate-wise GST, two rows 'Sales\\u00A018%' (non-breaking space): ONE line 'SALES  18%' 15,000 (1.7.18 grouping kept), ONE CGST / SGST 1,350",
              V(PushKind.Sales, 2, "status") == "Synced" && s2 != null && s2.Lines.Count(l => l.Ledger == "SALES  18%") == 1 && Sum(s2, "SALES  18%") == 1500000
              && Sum(s2, "CGST") == 135000 && Net(s2) == 0, V(PushKind.Sales, 2, "sync_error") + " " + Show(s2));
        var s3 = ByNarration("Sales", "L-S3");
        Check("E3", "Sales With Item, items' ledger 'SALES 18%': Synced, party 3,540 Dr, GST 270 + 270",
              V(PushKind.Sales, 3, "status") == "Synced" && Sum(s3, "Joshi Brothers") == -354000 && Sum(s3, "CGST") == 27000, V(PushKind.Sales, 3, "sync_error") + " " + Show(s3));
        Check("E4", "A ledger that does not exist: Failed with the same message as before ('Ledger 'Sales 28%' does not exist in Tally.'), nothing sent",
              V(PushKind.Sales, 4, "status") == "Failed" && V(PushKind.Sales, 4, "sync_error").StartsWith("Ledger 'Sales 28%' does not exist in Tally.") && ByNarration("Sales", "L-S4") == null,
              V(PushKind.Sales, 4, "sync_error"));
        Check("E5", "Ambiguous ('Discount   5%' vs Tally 'Discount 5%' and 'Discount  5%'): Failed, both named, nothing sent, nothing chosen",
              V(PushKind.Sales, 5, "status") == "Failed" && V(PushKind.Sales, 5, "sync_error").Contains("'Discount 5%'") && V(PushKind.Sales, 5, "sync_error").Contains("'Discount  5%'")
              && ByNarration("Sales", "L-S5") == null, V(PushKind.Sales, 5, "sync_error"));
        Check("E6", "Ledger of another company ('Export  Sales' only in the other company): Failed 'does not exist', never taken from the other company",
              V(PushKind.Sales, 6, "status") == "Failed" && V(PushKind.Sales, 6, "sync_error").StartsWith("Ledger 'Export Sales' does not exist in Tally."), V(PushKind.Sales, 6, "sync_error"));
        var s7 = ByNarration("Sales", "L-S7");
        Check("E7", "Party 'Patel  &  Sons' -> Tally party 'Patel & Sons' (party line and PARTYLEDGERNAME use Tally's name)",
              V(PushKind.Sales, 7, "status") == "Synced" && Sum(s7, "Patel & Sons") == -118000 && !s7.Lines.Any(l => l.Ledger == "Patel  &  Sons"), V(PushKind.Sales, 7, "sync_error") + " " + Show(s7));
        var s8 = ByNarration("Sales", "L-S8");
        Check("E8", "Exact names (before-1.7.19 behaviour): Synced, sent exactly as before",
              V(PushKind.Sales, 8, "status") == "Synced" && Sum(s8, "Sales GST 18%") == 200000 && Sum(s8, "Ambika Steel") == -236000, Show(s8));
        var p1 = ByNarration("Purchase", "L-P1");
        Check("E9", "Purchase 'purchase  gst  18%' -> 'Purchase GST 18%' 10,000 Dr; 'igst' (case only, sent as given) 1,800 Dr; party 11,800 Cr",
              V(PushKind.Purchase, 1, "status") == "Synced" && Sum(p1, "Purchase GST 18%") == -1000000 && SumCI(p1, "IGST") == -180000 && Sum(p1, "Tata Steel Ltd") == 1180000,
              V(PushKind.Purchase, 1, "sync_error") + " " + Show(p1));
        var c1 = ByNarration("Credit Note", "L-C1");
        Check("E10", "Credit Note 'Sales 18%' -> 'SALES  18%' 1,000 Dr, party 1,180 Cr",
              V(PushKind.CreditNote, 1, "status") == "Synced" && Sum(c1, "SALES  18%") == -100000 && Sum(c1, "Patel & Sons") == 118000, V(PushKind.CreditNote, 1, "sync_error") + " " + Show(c1));
        var d1 = ByNarration("Debit Note", "L-D1");
        Check("E11", "Debit Note 'PURCHASE GST 18%' (case only): sent as given, as before 1.7.19 (Tally ignores case); 1,000 Cr, party 1,180 Dr",
              V(PushKind.DebitNote, 1, "status") == "Synced" && SumCI(d1, "Purchase GST 18%") == 100000 && Sum(d1, "Tata Steel Ltd") == -118000, V(PushKind.DebitNote, 1, "sync_error") + " " + Show(d1));

        // ledger push of the website ledger 'Sales 18%': already in Tally as 'SALES  18%' - not created a second time
        var lr = conn.Push(s, PushKind.Ledger, false, None);
        var after = TallyLedgerNames(Company);
        Check("E12", "Ledger push of the website ledger 'Sales 18%': reported as already in Tally ('SALES  18%'); NO second ledger created",
              after.Count(n => TallyLookups.SpacingKey(n) == "SALES18%") == salesLike && salesLike == 1 && !Convert.ToBoolean(Row(PushKind.Ledger, 1)["IsActive"]),
              "sync_error=" + V(PushKind.Ledger, 1, "sync_error") + " tally_guid=" + V(PushKind.Ledger, 1, "tally_guid") + " ledgers like it=" + after.Count(n => TallyLookups.SpacingKey(n) == "SALES18%"));
        Check("E13", "No ledger was created in Tally by the voucher pushes (ledger count unchanged)", after.Count == names.Count, names.Count + " -> " + after.Count);

        List<string> lg; lock (logs) lg = logs.ToList();
        var resolved = lg.Where(l => l.Contains("Ledger lookup: 'Sales 18%'") && l.Contains("'SALES  18%'")).ToList();
        Check("L1", "Log: the resolution is written ONCE per name, with company, GUID, group and the spaces shown",
              resolved.Count == 1 && resolved[0].Contains("Tally company \"" + Company + "\"") && resolved[0].Contains("GUID ") && resolved[0].Contains("SALES··18%") && resolved[0].Contains("Sales Accounts"),
              resolved.Count + ": " + (resolved.Count > 0 ? resolved[0] : ""));
        var missing = lg.Where(l => l.Contains("Ledger lookup: 'Sales 28%'")).ToList();
        Check("L2", "Log: a missing ledger is written once, with the company and how many names were read", missing.Count == 1 && missing[0].Contains("ledger names and aliases read from Tally"), missing.FirstOrDefault() ?? "");
        var amb = lg.Where(l => l.Contains("Ledger lookup: 'Discount   5%'")).ToList();
        Check("L3", "Log: the ambiguous name is written once", amb.Count == 1, amb.FirstOrDefault() ?? "");
        Check("L4", "Log: no password / connection string", !lg.Any(l => l.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0 && l.Contains("=")));
        foreach (var l in resolved.Concat(missing).Concat(amb)) Note(l);
    }
}
