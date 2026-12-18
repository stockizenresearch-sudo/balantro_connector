using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using BalantroConnector.Auth;
using BalantroConnector.Store;
using BalantroConnector.Sync;
using TallySync;

/// <summary>
/// 1.7.15 MOCK benchmark of Daily Stock: the same scenarios for 1.7.14 and 1.7.15 against a fresh simulated Tally with a cost
/// model (per request + per KB) and a simulated database round trip (MemoryStore.DbRoundTripMs, a remote SQL Server).
/// Prints the time, the Tally requests, the database round trips and a SHA-256 of every DailyStock row (date, value), so the
/// two versions can be compared value by value.
///   Run: Bench1715.Run(port, dbMs)   against   mocktally -port N -per-year 3000 -delay-ms 20 -kb-us 60
/// </summary>
public static class Bench1715
{
    const string Company = "Shah Traders Pvt Ltd";
    static readonly HttpClient http = new HttpClient();
    static readonly CancellationToken None = CancellationToken.None;

    static string Stats(int port, bool reset)
    {
        return http.GetStringAsync("http://localhost:" + port + "/mock/stats" + (reset ? "?reset=1" : "")).Result.Trim();
    }

    static string Hash(MemoryStore st)
    {
        var rows = st.Daily.OrderBy(t => t.Item1).ThenBy(t => t.Item2).ThenBy(t => t.Item3)
                     .Select(t => t.Item1 + "|" + t.Item2 + "|" + t.Item3.ToString("yyyy-MM-dd") + "|" + t.Item4.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture));
        using (var sha = SHA256.Create())
            return st.Daily.Count + " rows sha256 " + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n", rows)))).Replace("-", "").Substring(0, 16);
    }

    public static string Run(int port, int dbMs)
    {
        var o = new StringBuilder();
        MemoryStore.DbRoundTripMs = 0;
        var st = new MemoryStore();
        st.Users.Add(new PartyInfo { Id = 101, Name = "Shah Traders (demo client)", Guid = "a1b2c3d4-0000-4c1e-9f00-000000000001" });
        st.OperatorRows[501] = Tuple.Create("DataEntryOperator", true);
        st.Assigned.Add(Tuple.Create(101, 501L));
        var conn = new Connector(st, new TallyClient("localhost", port), AuthSession.ForTest(501, "deo@demo.test", "DataEntryOperator", TimeSpan.FromHours(4)), new AuthPolicy());
        BenchUtil.UseState(conn, "b1715");
        var s = conn.Open(Company, None);
        conn.SelectYear(s, "2024-2025");
        conn.PullMasters(s, false, None);
        conn.PullVouchers(s, None);
        MemoryStore.DbRoundTripMs = dbMs;
        o.AppendLine("simulated database round trip: " + dbMs + " ms");
        Action<string, Func<SyncReport>> step = (name, f) =>
        {
            Stats(port, true);
            int rt0 = st.DailyRoundTrips;
            var sw = Stopwatch.StartNew();
            var r = f();
            sw.Stop();
            string tally = Stats(port, true);
            int req = 0;
            var m = System.Text.RegularExpressions.Regex.Match(tally, "\"Report:Stock Summary\":(\\d+)");
            if (m.Success) req = int.Parse(m.Groups[1].Value);
            o.AppendLine(string.Format("{0,-52} {1,8:0.00} s  ok={2}  Stock Summary requests={3}  DB round trips={4}  {5}",
                name, sw.Elapsed.TotalSeconds, r.Ok, req, st.DailyRoundTrips - rt0, Hash(st)));
            if (r.Errors.Count > 0) o.AppendLine("      errors: " + string.Join(" / ", r.Errors));
        };
        conn.DailyStockEveryDay = true;
        step("D1 Daily stock, every day of 2024-25 (366 days)", () => conn.PullDailyStock(s, null, None));
        step("D2 Daily stock, every day from 01-10-2024", () => conn.PullDailyStock(s, new DateTime(2024, 10, 1), None));
        conn.DailyStockEveryDay = false;
        BenchUtil.UseState(conn, "b1715-fast");
        step("D3 Daily stock, fast method (first run)", () => conn.PullDailyStock(s, null, None));
        step("D4 Daily stock, fast method (nothing changed)", () => conn.PullDailyStock(s, null, None));
        MemoryStore.DbRoundTripMs = 0;
        return o.ToString();
    }
}
