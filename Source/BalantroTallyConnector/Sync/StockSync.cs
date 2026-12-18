using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BalantroConnector.Store;
using TallySync;

namespace BalantroConnector.Sync
{
    public sealed partial class Connector
    {
        /// <summary>
        /// DailyStock: the closing stock value of every day of the chosen year (and the day before it), from Tally's
        /// Stock Summary, like the old connector. Each day is saved on its own, so a stopped run can continue from a date.
        /// Not used when the client enters stock by hand (users.isStockManagement = 1): YearMaster stock is never touched here.
        /// </summary>
        public SyncReport PullDailyStock(Session s, DateTime? fromDate, CancellationToken ct)
        {
            RequireYear(s);
            return Run(s, "Pull daily stock " + s.Year.StrYear, ct, rep => DailyStockCore(s, fromDate, rep, ct));
        }

        void DailyStockCore(Session s, DateTime? fromDate, SyncReport rep, CancellationToken ct)
        {
            var y = s.Year;
            if (s.Party.StockManagement)
            {
                rep.Warnings.Add("This client enters stock by hand (users.isStockManagement = 1): DailyStock is not generated and YearMaster stock is not changed.");
                return;
            }
            DateTime first = y.From.AddDays(-1), last = y.To;
            if (fromDate.HasValue || DailyStockEveryDay || !UseSavedState || ForceFullCheck)
            {
                // as in 1.2: ask Tally for every day (from the chosen date; also for "Full check" and DailyStockMode = EveryDay)
                SyncState.Delete(StateFolder, "stock", s.Company.GUID, y.StrYear);
                if (fromDate.HasValue && fromDate.Value.Date > first) first = fromDate.Value.Date;
                if (first > last) { rep.Warnings.Add("The start date is after the end of " + y.StrYear + "."); return; }
                int done = EveryDay(s, first, last, rep, ct, null);
                rep.Count("Days saved", done);
                Info("DailyStock " + y.StrYear + ": " + done + " days saved (" + first.ToString("dd-MM-yyyy") + " to " + last.ToString("dd-MM-yyyy") + ")");
                return;
            }
            FastDailyStock(s, rep, ct);
        }

        /// <summary>1.7.15: how many days the 1.2 method keeps before writing them to the database in one transaction</summary>
        public int DailyStockWriteBatchDays = 31;

        /// <summary>
        /// 1.2 method: one Stock Summary per day. Returns the number of days.
        /// 1.7.15: the days are written in batches (DailyStockWriteBatchDays, one SQL transaction each - the bulk write the fast
        /// method already uses) instead of one transaction per day: 366 days = 12 round trips to the database instead of 366.
        /// Each day is still the same DELETE + INSERT of that day with the same value (rounded to 3 decimals). What was read
        /// before a stop, a cancel or an error is written before the run ends, so a stopped run still continues from a date.
        /// </summary>
        int EveryDay(Session s, DateTime first, DateTime last, SyncReport rep, CancellationToken ct, IDictionary<DateTime, decimal> into)
        {
            int total = (int)(last - first).TotalDays + 1, done = 0;
            int batch = Math.Max(1, DailyStockWriteBatchDays);
            var pending = new SortedDictionary<DateTime, decimal>();
            try
            {
                for (var d = first; d <= last; d = d.AddDays(1))
                {
                    ct.ThrowIfCancellationRequested();
                    Step("Stock value of " + d.ToString("dd-MM-yyyy"), done, total);
                    decimal v = StockValueOn(s.Company.Name, d, ct);
                    pending[d.Date] = v;
                    if (into != null) into[d] = v;
                    done++;
                    if (pending.Count >= batch) { Db.SaveDailyStockDays(s.Party.Id, s.Year.Id, pending); pending.Clear(); }
                }
            }
            finally
            {
                // the days already read are kept even when the run stops half way (as when each day was saved on its own)
                if (pending.Count > 0) Db.SaveDailyStockDays(s.Party.Id, s.Year.Id, pending);
            }
            return done;
        }

        /// <summary>
        /// 1.3 daily stock. The closing stock of a day depends only on the vouchers dated up to that day (and the stock item
        /// masters). So:
        ///  - a day without any voucher has the same value as the day before - Tally is asked only for days that have vouchers;
        ///  - after the first complete run, only days from the earliest voucher added, changed, deleted or moved since then
        ///    are worked out again. Changes are found by AlterID; deletions by comparing voucher counts, and when they differ
        ///    by comparing the whole list of the year. Any change in earlier years or in the stock items = the whole year again.
        ///  - every run then asks Tally for a few days it did not ask (StockVerifyDays) and compares; any difference = the
        ///    whole year again, one Stock Summary per day, exactly as 1.2.
        /// </summary>
        void FastDailyStock(Session s, SyncReport rep, CancellationToken ct)
        {
            var y = s.Year;
            var co = s.Company;
            DateTime d0 = y.From.AddDays(-1), last = y.To;
            DateTime books = BooksOf(s, y);   // 1.5.1: the start found by DiscoverYears
            bool firstYear = y.From <= books;
            int dayCount = (int)(last - d0).TotalDays + 1;

            // stock masters (items, units, godowns): a change there can change every day
            long itemMax = 0; int itemCount = 0;
            foreach (var type in new[] { "StockItem", "Unit", "Godown" })
                Tally.Tally.Stream(ct, TallyClient.CollectionRequest(co.Name, type, "Name, AlterID", "", books, last), n =>
                {
                    itemCount++;
                    long a = Util.Atoi64(n.Val("ALTERID"));
                    if (a > itemMax) itemMax = a;
                });

            var state = ForceFullCheck ? null : SyncState.Load(StateFolder, "stock", co.GUID, y.StrYear);
            var inDb = Db.DailyStockOfYear(s.Party.Id, y.Id);
            string why = null;
            if (state == null) why = ForceFullCheck ? "full check chosen" : "no saved state of a complete run on this computer";
            else if (state.Days.Count != dayCount || inDb.Count != dayCount || state.Days.Any(kv => { decimal? v; return !inDb.TryGetValue(kv.Key, out v) || v != kv.Value; }))
                why = "the DailyStock rows differ from what this computer saved last time";
            else if (itemMax != state.Long("itemMax") || itemCount != state.Long("itemCount")) why = "stock items, units or godowns were changed in Tally";
            else if (!state.Time("lastFull").HasValue || (DateTime.UtcNow - state.Time("lastFull").Value).TotalHours >= FullCheckHours)
                why = "the regular full check (every " + FullCheckHours + " hours)";

            Dictionary<string, VoucherId> map = null;
            var changed = new List<DateTime>();
            long? earlier = null;
            if (why == null)
            {
                map = new Dictionary<string, VoucherId>(state.Vouchers, StringComparer.OrdinalIgnoreCase);
                long since = state.Long("altVchId");
                if (co.AltVchId != since)
                {
                    // vouchers added or changed since then (all years up to this one)
                    Tally.Tally.Stream(ct, TallyClient.CollectionRequest(co.Name, "Voucher", "GUID, AlterID, Date", "$AlterID > " + since, books, last), n =>
                    {
                        var d = Util.ParseDate(n.Val("DATE"));
                        string g = n.Val("GUID");
                        if (g == "" || !d.HasValue) return;
                        if (d.Value < y.From) { why = "a voucher of an earlier year was added or changed"; return; }
                        VoucherId old;
                        if (map.TryGetValue(g, out old)) changed.Add(old.Date);
                        changed.Add(d.Value);
                        map[g] = new VoucherId { Guid = g, AlterId = Util.Atoi64(n.Val("ALTERID")), Date = d.Value };
                    });
                }
                if (why == null && !firstYear)
                {
                    earlier = EarlierVoucherCount(co.Name, books, d0, ct);
                    if (earlier.Value != state.Long("earlierCount")) why = "vouchers of earlier years were deleted or added";
                }
                if (why == null)
                {
                    long? yc = Tally.Tally.VoucherCount(ct, co.Name, y.From, last);
                    if (!yc.HasValue || yc.Value != map.Count)
                    {
                        // deleted or moved: compare the whole list of the year
                        var now = YearVoucherList(s, ct);
                        foreach (var v in map.Values) { VoucherId n; if (!now.TryGetValue(v.Guid, out n)) changed.Add(v.Date); else if (n.AlterId != v.AlterId || n.Date != v.Date) { changed.Add(v.Date); changed.Add(n.Date); } }
                        foreach (var n in now.Values) if (!map.ContainsKey(n.Guid)) changed.Add(n.Date);
                        map = now;
                        Info("Daily stock: voucher count differs (Tally " + (yc.HasValue ? yc.Value.ToString() : "?") + ") - whole voucher list of the year compared");
                    }
                }
            }

            DateTime? from;
            var values = new SortedDictionary<DateTime, decimal>();
            if (why != null)
            {
                Info("Daily stock " + y.StrYear + ": every day is worked out again (" + why + ")");
                map = YearVoucherList(s, ct);
                from = d0;
            }
            else
            {
                foreach (var kv in state.Days) values[kv.Key] = kv.Value;
                from = changed.Count == 0 ? (DateTime?)null : changed.Min() < y.From ? d0 : changed.Min();
                Info("Daily stock " + y.StrYear + ": " + (from.HasValue ? "changes from " + from.Value.ToString("dd-MM-yyyy") + " (" + changed.Count + " voucher date(s))" : "no voucher changed since the last run"));
            }

            // work out the days
            var voucherDays = new HashSet<DateTime>(map.Values.Select(v => v.Date));
            var asked = new HashSet<DateTime>();
            if (from.HasValue)
            {
                decimal prev = 0;
                if (from.Value > d0) prev = values[from.Value.AddDays(-1)];
                int total = (int)(last - from.Value).TotalDays + 1, i = 0;
                for (var d = from.Value; d <= last; d = d.AddDays(1), i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (d == d0 || voucherDays.Contains(d))
                    {
                        Step("Stock value of " + d.ToString("dd-MM-yyyy"), i, total);
                        prev = StockValueOn(co.Name, d, ct);
                        asked.Add(d);
                    }
                    values[d] = prev;
                }
            }

            // check days that were not asked against Tally; any difference = every day again, as in 1.2
            var candidates = new List<DateTime>();
            for (var d = from ?? d0; d <= last; d = d.AddDays(1)) if (!asked.Contains(d)) candidates.Add(d);
            int checks = Math.Min(StockVerifyDays, candidates.Count), mismatch = 0;
            for (int k = 0; k < checks; k++)
            {
                var d = candidates[(int)((long)(k + 1) * candidates.Count / (checks + 1))];
                if (k == checks - 1) d = candidates[candidates.Count - 1];
                decimal actual = StockValueOn(co.Name, d, ct);
                if (Math.Round(actual, 3) != Math.Round(values[d], 3))
                {
                    mismatch++;
                    rep.Warnings.Add("Daily stock check: " + d.ToString("dd-MM-yyyy") + " is " + actual + " in Tally, not " + values[d] + ". Every day of " + y.StrYear + " is asked from Tally again.");
                    break;
                }
            }
            rep.Count("Days asked from Tally", asked.Count);
            rep.Count("Days checked against Tally", checks);
            if (mismatch > 0)
            {
                var all = new SortedDictionary<DateTime, decimal>();
                int done = EveryDay(s, d0, last, rep, ct, all);
                rep.Count("Days saved", done);
                values = all;
            }
            else
            {
                // write only the days whose value is new or different
                var write = new SortedDictionary<DateTime, decimal>();
                foreach (var kv in values)
                {
                    decimal? old;
                    if (!inDb.TryGetValue(kv.Key, out old) || old != Math.Round(kv.Value, 3)) write[kv.Key] = kv.Value;
                }
                if (write.Count > 0) Db.SaveDailyStockDays(s.Party.Id, y.Id, write);
                rep.Count("Days saved", write.Count);
                Info("DailyStock " + y.StrYear + ": " + asked.Count + " days asked from Tally, " + checks + " checked, " + write.Count + " rows written (" + dayCount + " days in all)");
            }

            // remember this complete run
            try
            {
                if (!firstYear && !earlier.HasValue) earlier = EarlierVoucherCount(co.Name, books, d0, ct);
                var st = new SyncState { Kind = "stock", Company = co.GUID, Year = y.StrYear };
                foreach (var v in map.Values) st.Vouchers[v.Guid] = v;
                foreach (var kv in values) st.Days[kv.Key] = Math.Round(kv.Value, 3);
                st.Set("altVchId", co.AltVchId);
                st.Set("itemMax", itemMax);
                st.Set("itemCount", itemCount);
                st.Set("earlierCount", earlier ?? -1);
                st.SetTime("lastFull", why != null || mismatch > 0 ? DateTime.UtcNow : state.Time("lastFull").Value);
                st.Save(StateFolder);
            }
            catch (Exception ex)
            {
                SyncState.Delete(StateFolder, "stock", co.GUID, y.StrYear);
                rep.Warnings.Add("The state for faster daily stock could not be saved (" + ex.Message + "); the next run works out every day.");
            }
        }

        /// <summary>
        /// Number of vouchers dated in earlier years (a delete there changes every day of this year). From Tally's count;
        /// when this Tally does not answer the count request, by listing their GUIDs. The two are told apart in the
        /// saved value (negative = listed), so switching between them never looks like "no change".
        /// </summary>
        long? EarlierVoucherCount(string company, DateTime from, DateTime to, CancellationToken ct)
        {
            long? n = Tally.Tally.VoucherCount(ct, company, from, to);
            if (n.HasValue) return n.Value;
            long listed = 0;
            Tally.Tally.Stream(ct, TallyClient.CollectionRequest(company, "Voucher", "GUID", "", from, to), x => { if (x.Val("GUID") != "") listed++; });
            return -1000000000L - listed;
        }

        /// <summary>Every voucher dated in the year (all types, cancelled and optional too): GUID, AlterID, date.</summary>
        Dictionary<string, VoucherId> YearVoucherList(Session s, CancellationToken ct)
        {
            var m = new Dictionary<string, VoucherId>(StringComparer.OrdinalIgnoreCase);
            Tally.Tally.Stream(ct, TallyClient.CollectionRequest(s.Company.Name, "Voucher", "GUID, AlterID, Date", "", s.Year.From, s.Year.To), n =>
            {
                var d = Util.ParseDate(n.Val("DATE"));
                string g = n.Val("GUID");
                if (g != "" && d.HasValue) m[g] = new VoucherId { Guid = g, AlterId = Util.Atoi64(n.Val("ALTERID")), Date = d.Value };
            });
            return m;
        }

        /// <summary>Sum of the closing values (DSPCLAMTA) of the top lines of Tally's Stock Summary for one day.</summary>
        internal decimal StockValueOn(string company, DateTime d, CancellationToken ct)
        {
            var doc = Tally.Tally.Document(ct, TallyClient.ReportRequest(company, "Stock Summary", d, d));
            return StockSummaryTotal(doc);
        }

        public static decimal StockSummaryTotal(Node doc)
        {
            decimal sum = 0;
            // the top lines are direct children of the envelope; some releases wrap them once more
            var level = doc;
            for (int depth = 0; depth < 3 && level != null; depth++)
            {
                bool found = false;
                foreach (var k in level.Kids)
                {
                    if (!Util.EqualFold(k.Name, "DSPSTKINFO")) continue;
                    found = true;
                    var cl = k.Child("DSPSTKCL");
                    if (cl != null) sum += Util.ParseAmount(cl.Val("DSPCLAMTA"));
                }
                if (found) return sum;
                level = level.Kids.Count == 1 ? level.Kids[0] : null;
            }
            return sum;
        }

        /// <summary>Masters, then the vouchers of the chosen year, then (when stock is not entered by hand) daily stock.</summary>
        public SyncReport PullAll(Session s, CancellationToken ct)
        {
            RequireYear(s);
            return Run(s, "Pull all " + s.Year.StrYear, ct, rep =>
            {
                SyncStockItems(s, false, rep, ct);
                VouchersCore(s, rep, ct);
                if (!rep.Ok) { rep.Warnings.Add("Daily stock was not generated because the voucher pull did not complete."); return; }
                if (!s.Party.StockManagement) DailyStockCore(s, null, rep, ct);
            });
        }
    }
}
