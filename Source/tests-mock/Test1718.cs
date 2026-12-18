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
/// 1.7.18 MOCK tests (simulated Tally "mocktally17") + in-memory store. Not real TallyPrime / SQL Server.
///  G  rate-wise (custom) GST is added up per GST ledger and rate before the voucher is built: two rows at the same rate send one
///     CGST + one SGST (or one IGST) line; different rates stay apart; totals unchanged. Sales, Purchase, Credit Note, Debit Note.
/// Run: Test1718.Run(port) against "mocktally17 -port N -keep-remoteid".
/// </summary>
public static class Test1718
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
    static DataSet Set(DataTable h, DataTable items, DataTable gst)
    {
        var ds = new DataSet();
        h.TableName = "Header"; ds.Tables.Add(h);
        items.TableName = "Items"; ds.Tables.Add(items);
        gst.TableName = "Gst"; ds.Tables.Add(gst);
        return ds;
    }
    const string PushCols = " tally_guid tally_master_id:l tally_vch_no sync_error pushed_on:t push_attempts:l updated_at:t";
    const string GstCols = "id:l transaction_id:l gst_rate:d taxable:d ledger_name amount:d cgst_ledger_name cgst_amount:d sgst_ledger_name sgst_amount:d igst_ledger_name igst_amount:d";
    static DataRow Row(string kind, long id) { return st.Header(kind).Rows.Cast<DataRow>().First(x => Convert.ToInt64(x["id"]) == id); }
    static string V(string kind, long id, string col) { var r = Row(kind, id); return r[col] == DBNull.Value ? "" : Convert.ToString(r[col]); }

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
    static MockVch ByNarration(string type, string narration) { return Vouchers(type).FirstOrDefault(v => v.Narration == narration); }
    static int Count(MockVch v, string ledger) { return v == null ? -1 : v.Lines.Count(l => l.Ledger == ledger); }
    static long Sum(MockVch v, string ledger) { return v == null ? 0 : v.Lines.Where(l => l.Ledger == ledger).Sum(l => l.Amt); }
    static string Show(MockVch v) { return v == null ? "(not in Tally)" : string.Join(", ", v.Lines.Select(l => l.Ledger + " " + (l.Amt / 100m).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture))); }
    static long Net(MockVch v) { return v == null ? -1 : v.Lines.Sum(l => l.Amt); }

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
        var d = new DateTime(2025, 9, 15);
        string inv = "id:l iPartyId:l upload_id invoice_no date:t party_name gst_no place_of_supply amount:d total_amount:d status vchType Remarks sales_ledger sales_ledger_name purchase_ledger purchase_ledger_name sgst:d cgst:d igst:d sgst_ledger_name cgst_ledger_name igst_ledger_name gst_mode roundoff_ledger_name roundoff:d" + PushCols;
        // Sales, Without Item, rate-wise: S1 two rows at 18% (same ledger) intra-state; S2 18% + 12% intra-state; S3 two rows at 18% inter-state
        var sh = T(inv); var sg = T(GstCols);
        sh.Rows.Add(1L, 101L, "G1", "G18/S/1", d, "Patel & Sons", "", "", 15000m, 17700m, "saved", "", "G-S1", "", "Sales GST 18%", "", "", 1350m, 1350m, 0m, "", "", "", "custom", "", 0m);
        sg.Rows.Add(1L, 1L, 18m, 10000m, "Sales GST 18%", 10000m, "CGST", 900m, "SGST", 900m, "", 0m);
        sg.Rows.Add(2L, 1L, 18m, 5000m, "Sales GST 18%", 5000m, "CGST", 450m, "SGST", 450m, "", 0m);
        sh.Rows.Add(2L, 101L, "G1", "G18/S/2", d, "Mehta Textiles", "", "", 15000m, 17400m, "saved", "", "G-S2", "", "Sales GST 18%", "", "", 1200m, 1200m, 0m, "", "", "", "custom", "", 0m);
        sg.Rows.Add(3L, 2L, 18m, 10000m, "Sales GST 18%", 10000m, "CGST", 900m, "SGST", 900m, "", 0m);
        sg.Rows.Add(4L, 2L, 12m, 5000m, "Sales GST 12%", 5000m, "CGST", 300m, "SGST", 300m, "", 0m);
        sh.Rows.Add(3L, 101L, "G1", "G18/S/3", d, "Joshi Brothers", "", "", 15000m, 17700m, "saved", "", "G-S3", "", "Sales GST 18%", "", "", 0m, 0m, 2700m, "", "", "", "custom", "", 0m);
        sg.Rows.Add(5L, 3L, 18m, 10000m, "Sales GST 18%", 10000m, "", 0m, "", 0m, "IGST", 1800m);
        sg.Rows.Add(6L, 3L, 18m, 5000m, "Sales GST 18%", 5000m, "", 0m, "", 0m, "IGST", 900m);
        // S4 With Item: two items at 18% with one rate-wise row each (as the With Item screen stores them)
        sh.Rows.Add(4L, 101L, "G1", "G18/S/4", d, "Desai Enterprises", "", "", 3000m, 3540m, "saved", "", "G-S4", "", "Sales GST 18%", "", "", 270m, 270m, 0m, "", "", "", "custom", "", 0m);
        sg.Rows.Add(7L, 4L, 18m, 2000m, "", 0m, "CGST", 180m, "SGST", 180m, "", 0m);
        sg.Rows.Add(8L, 4L, 18m, 1000m, "", 0m, "CGST", 90m, "SGST", 90m, "", 0m);
        // S5 paise: 3 rows at 18% (333.33 x 3) - the summed GST must be exact
        sh.Rows.Add(5L, 101L, "G1", "G18/S/5", d, "Ambika Steel", "", "", 999.99m, 1180.00m, "saved", "", "G-S5", "", "Sales GST 18%", "", "", 90m, 90m, 0m, "", "", "", "custom", "Round Off", 0.01m);
        sg.Rows.Add(9L, 5L, 18m, 333.33m, "Sales GST 18%", 333.33m, "CGST", 30m, "SGST", 30m, "", 0m);
        sg.Rows.Add(10L, 5L, 18m, 333.33m, "Sales GST 18%", 333.33m, "CGST", 30m, "SGST", 30m, "", 0m);
        sg.Rows.Add(11L, 5L, 18m, 333.33m, "Sales GST 18%", 333.33m, "CGST", 30m, "SGST", 30m, "", 0m);
        var si = T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d");
        si.Rows.Add(1L, 4L, "MS Pipe 1in", 2m, "Nos", 1000m, 2000m);
        si.Rows.Add(2L, 4L, "MS Pipe 2in", 1m, "Nos", 1000m, 1000m);
        st.PushData[PushKind.Sales] = Set(sh, si, sg);

        // Purchase two rows at 18% inter-state
        var ph = T(inv); var pg = T(GstCols);
        ph.Rows.Add(1L, 101L, "G2", "G18/P/1", d, "Tata Steel Ltd", "", "", 15000m, 17700m, "saved", "", "G-P1", "", "", "", "Purchase GST 18%", 0m, 0m, 2700m, "", "", "", "custom", "", 0m);
        pg.Rows.Add(1L, 1L, 18m, 10000m, "Purchase GST 18%", 10000m, "", 0m, "", 0m, "IGST", 1800m);
        pg.Rows.Add(2L, 1L, 18m, 5000m, "Purchase GST 18%", 5000m, "", 0m, "", 0m, "IGST", 900m);
        st.PushData[PushKind.Purchase] = Set(ph, T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d"), pg);

        // Credit Note / Debit Note: two rows at 18% intra-state
        string note = "id:l iPartyId:l upload_id note_no note_date:t party_name party_ledger gst_no place_of_supply against_invoice vch_type sales_ledger sales_ledger_name purchase_ledger purchase_ledger_name remarks taxable_amount:d total_amount:d status is_delete:b sgst:d cgst:d igst:d sgst_ledger_name cgst_ledger_name igst_ledger_name gst_mode roundoff_ledger_name roundoff:d" + PushCols;
        var cn = T(note); var cg = T(GstCols);
        cn.Rows.Add(1L, 101L, "G3", "G18/C/1", d, "Patel & Sons", "", "", "", "", "", "", "Sales GST 18%", "", "", "G-C1", 15000m, 17700m, "saved", false, 1350m, 1350m, 0m, "", "", "", "custom", "", 0m);
        cg.Rows.Add(1L, 1L, 18m, 10000m, "Sales GST 18%", 10000m, "CGST", 900m, "SGST", 900m, "", 0m);
        cg.Rows.Add(2L, 1L, 18m, 5000m, "Sales GST 18%", 5000m, "CGST", 450m, "SGST", 450m, "", 0m);
        st.PushData[PushKind.CreditNote] = Set(cn, T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d"), cg);
        var dn = T(note); var dg = T(GstCols);
        dn.Rows.Add(1L, 101L, "G4", "G18/D/1", d, "Tata Steel Ltd", "", "", "", "", "", "", "", "", "Purchase GST 18%", "G-D1", 15000m, 17700m, "saved", false, 1350m, 1350m, 0m, "", "", "", "custom", "", 0m);
        dg.Rows.Add(1L, 1L, 18m, 10000m, "Purchase GST 18%", 10000m, "CGST", 900m, "SGST", 900m, "", 0m);
        dg.Rows.Add(2L, 1L, 18m, 5000m, "Purchase GST 18%", 5000m, "CGST", 450m, "SGST", 450m, "", 0m);
        st.PushData[PushKind.DebitNote] = Set(dn, T("id:l transaction_id:l item_name quantity:d unit rate:d amount:d"), dg);
    }

    static void RunAll()
    {
        Out.AppendLine("Balantro Tally Connector 1.7.18 MOCK tests " + DateTime.Now.ToString("yyyy-MM-dd HH:mm"));
        Out.AppendLine("Simulated Tally (mocktally17) on port " + port + "; in-memory store. Not real TallyPrime / SQL Server.");
        Out.AppendLine();

        // unit: the grouping itself
        var g = new PushMap.GroupedLines();
        g.Add("CGST", 18m, 900m); g.Add("cgst", 18m, 450m); g.Add("CGST", 12m, 300m); g.Add("SGST", 18m, 900m);
        Check("U1", "Grouping: same ledger (any case) and rate added up; another rate stays apart; first-seen order kept",
              g.Lines.Count == 3 && g.Lines[0].Ledger == "CGST" && g.Lines[0].Amount == 1350m && g.Lines[1].Rate == 12m && g.Lines[1].Amount == 300m && g.Lines[2].Ledger == "SGST");

        st = new MemoryStore();
        st.Users.Add(new PartyInfo { Id = 101, Name = "Shah Traders (demo client)", Guid = Guid1 });
        st.OperatorRows[501] = Tuple.Create("DataEntryOperator", true);
        st.Assigned.Add(Tuple.Create(101, 501L));
        var conn = new Connector(st, new TallyClient("localhost", port), AuthSession.ForTest(501, "deo@demo.test", "DataEntryOperator", TimeSpan.FromHours(2)), new AuthPolicy());
        conn.BlockNumberedPushIntoAutomatic = false;
        var s = conn.Open(Company, None);
        conn.SelectYear(s, "2025-2026");
        Seed();
        var r = conn.PushAll(s, false, None);
        Note(string.Join(", ", r.Counts.Select(c => c.Key + "=" + c.Value)) + (r.Errors.Count > 0 ? " | errors: " + string.Join(" / ", r.Errors) : ""));

        var s1 = ByNarration("Sales", "G-S1");
        Check("G1", "Sales, 2 rows at 18%, intra-state: ONE CGST 1,350 and ONE SGST 1,350 line; one Sales GST 18% line of 15,000; balanced",
              Count(s1, "CGST") == 1 && Count(s1, "SGST") == 1 && Sum(s1, "CGST") == 135000 && Sum(s1, "SGST") == 135000
              && Count(s1, "Sales GST 18%") == 1 && Sum(s1, "Sales GST 18%") == 1500000 && Sum(s1, "Patel & Sons") == -1770000 && Net(s1) == 0, Show(s1));
        var s2 = ByNarration("Sales", "G-S2");
        Check("G2", "Sales, 18% + 12%: the rates stay apart (CGST 900 and CGST 300, SGST 900 and SGST 300); total 17,400",
              Count(s2, "CGST") == 2 && Count(s2, "SGST") == 2 && s2.Lines.Any(l => l.Ledger == "CGST" && l.Amt == 90000) && s2.Lines.Any(l => l.Ledger == "CGST" && l.Amt == 30000)
              && Sum(s2, "Mehta Textiles") == -1740000 && Net(s2) == 0, Show(s2));
        var s3 = ByNarration("Sales", "G-S3");
        Check("G3", "Sales, 2 rows at 18%, inter-state: ONE IGST line of 2,700", Count(s3, "IGST") == 1 && Sum(s3, "IGST") == 270000 && Net(s3) == 0, Show(s3));
        var s4 = ByNarration("Sales", "G-S4");
        Check("G4", "Sales With Item, two items at 18%: ONE CGST 270 and ONE SGST 270", Count(s4, "CGST") == 1 && Count(s4, "SGST") == 1 && Sum(s4, "CGST") == 27000 && Sum(s4, "SGST") == 27000 && Sum(s4, "Desai Enterprises") == -354000, Show(s4) + " (+ 2 item lines)");
        var s5 = ByNarration("Sales", "G-S5");
        Check("G5", "Paise: 3 rows of 333.33 at 18% -> one Sales line 999.99, CGST 90.00, SGST 90.00, round off 0.01, party 1,180.00, balanced",
              Count(s5, "Sales GST 18%") == 1 && Sum(s5, "Sales GST 18%") == 99999 && Sum(s5, "CGST") == 9000 && Sum(s5, "Round Off") == 1 && Sum(s5, "Ambika Steel") == -118000 && Net(s5) == 0, Show(s5));
        var p1 = ByNarration("Purchase", "G-P1");
        Check("G6", "Purchase, 2 rows at 18% inter-state: ONE IGST 2,700 (debit); Purchase GST 18% once 15,000 (debit); party credit 17,700",
              Count(p1, "IGST") == 1 && Sum(p1, "IGST") == -270000 && Count(p1, "Purchase GST 18%") == 1 && Sum(p1, "Purchase GST 18%") == -1500000 && Sum(p1, "Tata Steel Ltd") == 1770000, Show(p1));
        var c1 = ByNarration("Credit Note", "G-C1");
        Check("G7", "Credit Note, 2 rows at 18%: ONE CGST and ONE SGST (debit 1,350 each); party credit 17,700",
              Count(c1, "CGST") == 1 && Count(c1, "SGST") == 1 && Sum(c1, "CGST") == -135000 && Sum(c1, "Patel & Sons") == 1770000 && Net(c1) == 0, Show(c1));
        var d1 = ByNarration("Debit Note", "G-D1");
        Check("G8", "Debit Note, 2 rows at 18%: ONE CGST and ONE SGST (credit 1,350 each); party debit 17,700",
              Count(d1, "CGST") == 1 && Count(d1, "SGST") == 1 && Sum(d1, "CGST") == 135000 && Sum(d1, "Tata Steel Ltd") == -1770000 && Net(d1) == 0, Show(d1));
        Check("G9", "All 8 entries synced", new[] { 1L, 2, 3, 4, 5 }.All(i => V(PushKind.Sales, i, "status") == "Synced") && V(PushKind.Purchase, 1, "status") == "Synced"
              && V(PushKind.CreditNote, 1, "status") == "Synced" && V(PushKind.DebitNote, 1, "status") == "Synced",
              string.Join(" | ", new[] { 1L, 2, 3, 4, 5 }.Select(i => V(PushKind.Sales, i, "sync_error"))) + " | " + V(PushKind.Purchase, 1, "sync_error") + " | " + V(PushKind.CreditNote, 1, "sync_error") + " | " + V(PushKind.DebitNote, 1, "sync_error"));
    }
}
