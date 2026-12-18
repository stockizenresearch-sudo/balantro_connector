using System;
using System.Collections.Generic;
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
/// 1.7.14 MOCK benchmark: Pull Vouchers of one large year with NonAccountingVouchers Off / Report / Exclude (with proof), and the
/// time of the proof step itself, on a simulated Tally with many order vouchers (run mocktally with a large -per-year and a cost
/// model, e.g. -per-year 20000 -delay-ms 20 -kb-us 60). In-memory store: the SQL Server part is not measured.
/// </summary>
public static class Bench1714
{
    const string Company = "Shah Traders Pvt Ltd";
    static readonly HttpClient http = new HttpClient();
    static readonly CancellationToken None = CancellationToken.None;

    static string Mock(int port, string what) { return http.PostAsync("http://localhost:" + port + "/mock/" + what, new StringContent("")).Result.Content.ReadAsStringAsync().Result.Trim(); }
    static string Stats(int port) { return http.GetStringAsync("http://localhost:" + port + "/mock/stats?reset=1").Result.Trim(); }

    public static string Run(int port, int orders)
    {
        var o = new StringBuilder();
        var rnd = new Random(7);
        for (int i = 0; i < orders; i++)
        {
            string d = new DateTime(2025, 4, 1).AddDays(rnd.Next(300)).ToString("yyyyMMdd");
            Mock(port, "addspecial?kind=" + (i % 5 == 4 ? "po" : "so") + "&date=" + d + "&amt=" + (1000 + rnd.Next(500000)));
            if (i % 10 == 0) Mock(port, "addspecial?kind=pdcounted&date=" + d + "&amt=" + (1000 + rnd.Next(90000)));
        }
        o.AppendLine("Simulated Tally: " + orders + " order vouchers (4/5 Sales Orders, 1/5 Purchase Orders) and " + ((orders + 9) / 10) + " post-dated payments Tally counts, added to 2025-26.");
        foreach (var mode in new[] { NonAccountingVouchers.ModeOff, NonAccountingVouchers.ModeReport, NonAccountingVouchers.ModeExclude })
        {
            var st = new MemoryStore();
            st.Users.Add(new PartyInfo { Id = 101, Name = "Shah Traders (demo client)", Guid = "a1b2c3d4-0000-4c1e-9f00-000000000001" });
            st.OperatorRows[501] = Tuple.Create("DataEntryOperator", true);
            st.Assigned.Add(Tuple.Create(101, 501L));
            var c = new Connector(st, new TallyClient("localhost", port), AuthSession.ForTest(501, "deo@demo.test", "DataEntryOperator", TimeSpan.FromHours(2)), new AuthPolicy());
            string dir = Path.Combine(Path.GetTempPath(), "btc1714-bench-" + mode, "State");
            if (Directory.Exists(Path.GetDirectoryName(dir))) Directory.Delete(Path.GetDirectoryName(dir), true);
            c.StateFolder = dir;
            c.NonAccountingMode = mode;
            var proofMs = new List<string>();
            c.Log += m => { if (m.Contains("  Non-accounting 2025-2026: ") && m.EndsWith(" ms)", StringComparison.Ordinal)) proofMs.Add(m.Substring(m.LastIndexOf('(') + 1).TrimEnd(')')); };
            var s = c.Open(Company, None);
            c.PullMasters(s, false, None);
            c.SelectYear(s, "2025-2026");
            foreach (var step in new[] { "first load", "again, nothing changed", "again, full check" })
            {
                proofMs.Clear();
                c.ForceFullCheck = step.Contains("full check");
                Stats(port);
                var sw = Stopwatch.StartNew();
                var r = c.PullVouchers(s, None);
                sw.Stop();
                c.ForceFullCheck = false;
                o.AppendLine(string.Format("{0,-8} Pull Vouchers 2025-26 ({1,-22}) {2,7:0.00} s  ok={3}  proof step: {4,-8}  lines stored {5,6}  not matching {6}  removed/would {7}  kept {8}  tally={9}",
                    mode, step, sw.Elapsed.TotalSeconds, r.Ok, proofMs.Count == 0 ? "-" : proofMs.Last(), st.Vch.Count(v => v.YearId == s.Year.Id),
                    r.Get("Ledgers not matching Tally"), r.Get("Non-accounting vouchers removed (proven)") + r.Get("Non-accounting vouchers that would be removed (proven, report only)"),
                    r.Get("Non-accounting candidates kept (not proven)") + r.Get("Non-accounting candidates kept (report only)"), Stats(port)));
            }
        }
        return o.ToString();
    }
}
