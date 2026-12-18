using System;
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

/// <summary>A small company like the one in the user's log (a few vouchers a year): same steps for 1.2 and 1.3.</summary>
public static class SmallBench
{
    static readonly HttpClient http = new HttpClient();
    static readonly CancellationToken None = CancellationToken.None;
    static string Stats(int port) { return http.GetStringAsync("http://localhost:" + port + "/mock/stats?reset=1").Result.Trim(); }

    public static string Run(int port, string dumpFile)
    {
        var o = new StringBuilder();
        var st = new MemoryStore();
        st.Users.Add(new PartyInfo { Id = 101, Name = "Shah Traders (demo client)", Guid = "a1b2c3d4-0000-4c1e-9f00-000000000001" });
        st.OperatorRows[501] = Tuple.Create("DataEntryOperator", true);
        st.Assigned.Add(Tuple.Create(101, 501L));
        var conn = new Connector(st, new TallyClient("localhost", port), AuthSession.ForTest(501, "deo@demo.test", "DataEntryOperator", TimeSpan.FromHours(2)), new AuthPolicy());
        BenchUtil.UseState(conn, "small");
        var s = conn.Open("Shah Traders Pvt Ltd", None);
        conn.SelectYear(s, "2024-2025");
        Action<string, Func<SyncReport>> step = (name, f) =>
        {
            Stats(port);
            var sw = Stopwatch.StartNew();
            var r = f();
            sw.Stop();
            o.AppendLine(string.Format("{0,-58} {1,8:0.00} s  ok={2}  tally={3}", name, sw.Elapsed.TotalSeconds, r.Ok, Stats(port)));
            o.AppendLine("      " + string.Join(", ", r.Counts.Select(c => c.Key + "=" + c.Value)) + (r.Errors.Count > 0 ? " | " + string.Join(" / ", r.Errors) : ""));
        };
        step("S1 Pull Masters (first)", () => conn.PullMasters(s, false, None));
        step("S2 Pull Vouchers 2024-25 (first)", () => conn.PullVouchers(s, None));
        step("S3 Pull Daily Stock 2024-25 (first)", () => conn.PullDailyStock(s, null, None));
        step("S4 Pull All 2024-25 (nothing changed)", () => conn.PullAll(s, None));
        for (int i = 0; i < 400; i++)
        {
            var e = http.PostAsync("http://localhost:" + port + "/mock/edit2425", new StringContent("")).Result.Content.ReadAsStringAsync().Result;
            if (e.StartsWith("edited") || e.StartsWith("none")) { o.AppendLine("      mock: " + e.Trim()); break; }
        }
        step("S5 Pull All 2024-25 (1 voucher edited in Tally)", () => conn.PullAll(s, None));
        o.AppendLine("      mock: " + http.PostAsync("http://localhost:" + port + "/mock/delete2425", new StringContent("")).Result.Content.ReadAsStringAsync().Result.Trim());
        step("S6 Pull All 2024-25 (1 voucher deleted in Tally)", () => conn.PullAll(s, None));
        conn.SelectYear(s, "2025-2026");
        TestRunnerSeed.Seed(st, 20);
        step("S7 Push All 2025-26 (19 demo entries + 20 sales)", () => conn.PushAll(s, false, None));
        step("S8 Pull All 2025-26 (pushed vouchers come back)", () => conn.PullAll(s, None));
        File.WriteAllText(dumpFile, Bench.Dump(st));
        o.AppendLine("dump: " + dumpFile);
        return o.ToString();
    }
}
