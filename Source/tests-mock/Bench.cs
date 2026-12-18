using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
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
/// MOCK benchmark: the same scenarios for every connector version, against a fresh simulated Tally with a cost model
/// (per request + per KB). Writes timings, Tally request counts, and a dump of everything stored, so two versions
/// can be compared row by row.
/// </summary>
public static class Bench
{
    const string Company = "Shah Traders Pvt Ltd";
    static readonly HttpClient http = new HttpClient();
    static readonly CancellationToken None = CancellationToken.None;

    static string Stats(int port, bool reset)
    {
        return http.GetStringAsync("http://localhost:" + port + "/mock/stats" + (reset ? "?reset=1" : "")).Result.Trim();
    }

    public static string Run(int port, string dumpFile)
    {
        var o = new StringBuilder();
        var st = new MemoryStore();
        st.Users.Add(new PartyInfo { Id = 101, Name = "Shah Traders (demo client)", Guid = "a1b2c3d4-0000-4c1e-9f00-000000000001" });
        st.OperatorRows[501] = Tuple.Create("DataEntryOperator", true);
        st.Assigned.Add(Tuple.Create(101, 501L));
        var conn = new Connector(st, new TallyClient("localhost", port), AuthSession.ForTest(501, "deo@demo.test", "DataEntryOperator", TimeSpan.FromHours(2)), new AuthPolicy());
        BenchUtil.UseState(conn, "big");
        var s = conn.Open(Company, None);
        conn.SelectYear(s, "2024-2025");
        Action<string, Func<SyncReport>> step = (name, f) =>
        {
            Stats(port, true);
            var sw = Stopwatch.StartNew();
            var r = f();
            sw.Stop();
            o.AppendLine(string.Format("{0,-58} {1,8:0.00} s  ok={2}  tally={3}", name, sw.Elapsed.TotalSeconds, r.Ok, Stats(port, true)));
            o.AppendLine("      " + string.Join(", ", r.Counts.Select(c => c.Key + "=" + c.Value)) + (r.Errors.Count > 0 ? " | " + string.Join(" / ", r.Errors) : ""));
        };
        step("P1 Pull Masters (first)", () => conn.PullMasters(s, false, None));
        step("P2 Pull Masters (again, nothing changed)", () => conn.PullMasters(s, false, None));
        step("P3 Pull Vouchers 2024-25 (first load)", () => conn.PullVouchers(s, None));
        step("P4 Pull Vouchers 2024-25 (again, nothing changed)", () => conn.PullVouchers(s, None));
        step("P5 Pull Daily Stock 2024-25 (first)", () => conn.PullDailyStock(s, null, None));
        // one voucher edited and one deleted in Tally (dated in 2024-25: try until the mock picks one)
        for (int i = 0; i < 400; i++)
        {
            var e = http.PostAsync("http://localhost:" + port + "/mock/edit2425", new StringContent("")).Result.Content.ReadAsStringAsync().Result;
            if (e.StartsWith("edited")) { o.AppendLine("      mock: " + e.Trim()); break; }
        }
        o.AppendLine("      mock: " + http.PostAsync("http://localhost:" + port + "/mock/delete2425", new StringContent("")).Result.Content.ReadAsStringAsync().Result.Trim());
        step("P6 Pull Vouchers 2024-25 (1 edited + 1 deleted in Tally)", () => conn.PullVouchers(s, None));
        step("P7 Pull Daily Stock 2024-25 (after that change)", () => conn.PullDailyStock(s, null, None));
        step("P8 Pull All 2024-25 (nothing changed)", () => conn.PullAll(s, None));
        conn.SelectYear(s, "2025-2026");
        TestRunnerSeed.Seed(st, 150);
        step("U1 Push All 2025-26 (19 demo entries + 150 sales)", () => conn.PushAll(s, false, None));
        step("U2 Push All again (nothing to send)", () => conn.PushAll(s, false, None));
        step("P9 Pull Vouchers 2025-26 (pushed vouchers come back)", () => conn.PullVouchers(s, None));
        File.WriteAllText(dumpFile, Dump(st));
        o.AppendLine("dump: " + dumpFile);
        return o.ToString();
    }

    /// <summary>Everything stored, in a stable order (ids left out: they depend on insert order).</summary>
    public static string Dump(MemoryStore st)
    {
        var b = new StringBuilder();
        var led = st.LedgerRows.ToDictionary(l => l.Id, l => l.Name);
        var yr = st.YearRows.ToDictionary(y => y.Id, y => y.StrYear);
        foreach (var y in st.YearRows.OrderBy(y => y.StrYear)) b.AppendLine("YEAR " + y.StrYear + " alter=" + y.VchAlterId + " op=" + y.OpeningStock + " cl=" + y.ClosingStock);
        foreach (var l in st.LedgerRows.OrderBy(l => l.Guid)) b.AppendLine("LED " + l.Guid + "|" + l.Name + "|" + l.Parents + "|" + l.OpBl + "|" + l.ClBl + "|" + l.PrimaryId + "/" + l.SubId + "/" + l.SubToSubId);
        foreach (var g in st.GroupRows.OrderBy(g => g.Guid)) b.AppendLine("GRP " + g.Guid + "|" + g.Name + "|" + g.ParentId + "|" + g.IsRevenue + "|" + g.IsReserved);
        foreach (var x in st.StockRows.OrderBy(x => x.Guid)) b.AppendLine("STK " + x.Guid + "|" + x.Name + "|" + x.ClosingQty + "|" + x.ClosingValue);
        foreach (var t in st.OpClRows.OrderBy(t => yr[t.Item2]).ThenBy(t => led[t.Item3.LedgerId])) b.AppendLine("OPCL " + yr[t.Item2] + "|" + led[t.Item3.LedgerId] + "|" + t.Item3.Opening + "|" + t.Item3.Closing);
        foreach (var v in st.Vch.OrderBy(v => yr[v.YearId]).ThenBy(v => v.Guid).ThenBy(v => led[v.LedgerId]).ThenBy(v => v.Dr).ThenBy(v => v.Cr))
            b.AppendLine("VCH " + yr[v.YearId] + "|" + v.Guid + "|" + led[v.LedgerId] + "|" + v.VchType + "|" + v.VchNo + "|" + v.DateText + "|" + v.Dr + "|" + v.Cr + "|" + v.Running + "|" + v.AlterId);
        foreach (var d in st.Daily.OrderBy(d => d.Item3)) b.AppendLine("DAY " + yr[d.Item2] + "|" + d.Item3.ToString("yyyy-MM-dd") + "|" + d.Item4);
        foreach (var k in st.PushData.Keys.OrderBy(k => k))
            foreach (DataRow r in st.Header(k).Rows.Cast<DataRow>().OrderBy(r => Convert.ToInt64(r["id"])))
                b.AppendLine("PUSH " + k + "-" + r["id"] + "|" + (k == PushKind.Ledger ? r["IsActive"] : r["status"]) + "|" + (r["sync_error"] == DBNull.Value ? "" : r["sync_error"]) + "|" + (r.Table.Columns.Contains("tally_vch_no") ? Convert.ToString(r["tally_vch_no"]) : ""));
        return b.ToString();
    }
}

/// <summary>The 19 demo entries of the test runner plus n simple sales, all dated 10-09-2025.</summary>
public static class TestRunnerSeed
{
    public static void Seed(MemoryStore st, int extraSales)
    {
        var m = typeof(TestRunner).GetMethod("SeedPush", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        m.Invoke(null, new object[] { st });
        var h = st.Header(PushKind.Sales);
        var parties = new[] { "Patel & Sons", "Mehta Textiles", "Desai Enterprises", "Joshi Brothers", "Ambika Steel" };
        for (int i = 0; i < extraSales; i++)
        {
            var r = h.NewRow();
            r["id"] = 1000L + i; r["iPartyId"] = 101L; r["upload_id"] = "U9"; r["invoice_no"] = "BULK/" + (i + 1).ToString("0000");
            r["date"] = new DateTime(2025, 9, 1).AddDays(i % 28); r["party_name"] = parties[i % parties.Length];
            decimal amt = 1000m + 50m * i;
            r["amount"] = amt; r["total_amount"] = amt * 1.18m; r["status"] = "saved"; r["sales_ledger_name"] = "Sales GST 18%";
            r["sgst"] = amt * 0.09m; r["cgst"] = amt * 0.09m; r["igst"] = 0m; r["sgst_ledger_name"] = "SGST"; r["cgst_ledger_name"] = "CGST"; r["gst_mode"] = "standard"; r["roundoff"] = 0m;
            h.Rows.Add(r);
        }
    }
}

public static class BenchUtil
{
    /// <summary>1.3 only: a fresh state folder for this run (1.2 has no such setting; nothing happens there).</summary>
    public static void UseState(object conn, string name)
    {
        var f = conn.GetType().GetField("StateFolder");
        if (f == null) return;
        string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "btc-bench-state-" + name);
        if (System.IO.Directory.Exists(dir)) System.IO.Directory.Delete(dir, true);
        f.SetValue(conn, dir);
    }
}
