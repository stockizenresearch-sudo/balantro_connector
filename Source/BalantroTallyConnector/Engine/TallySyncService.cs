using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;

namespace TallySync
{
    /// <summary>What a fetch returns.</summary>
    public sealed class FetchResult
    {
        /// <summary>the fetched rows (TallyPull DataSet; see TallySchema for tables and columns)</summary>
        public DataSet Data;
        /// <summary>save this (in SQL and/or the local file) only after the rows are safely stored</summary>
        public SyncPoint NewSyncPoint;
        public TallyCompany Company;
        public int NewRows, ChangedRows;
        public List<string> Warnings = new List<string>();

        public int TotalRows { get { return NewRows + ChangedRows; } }
    }

    /// <summary>What a push returns. The details are written into the push DataSet's result columns.</summary>
    public sealed class PushResult
    {
        public int Done, Failed, Duplicate, Skipped;
        public List<string> Warnings = new List<string>();

        public void Add(PushResult o)
        {
            Done += o.Done; Failed += o.Failed; Duplicate += o.Duplicate; Skipped += o.Skipped;
            Warnings.AddRange(o.Warnings);
        }

        public override string ToString()
        {
            return Done + " created, " + Duplicate + " already in Tally, " + Failed + " failed";
        }
    }

    /// <summary>
    /// Everything the form does, usable from any other code too:
    ///   FetchMasters, FetchVouchers, FetchOtherInfo, CheckDeleted  (Tally -> DataSet)
    ///   PushLedgers, PushSales, PushPurchase, PushDebitNotes, PushCreditNotes, PushJournals, PushOtherVouchers, PushAll  (DataSet -> Tally)
    /// All methods block until done; call them from a background thread or Task.Run.
    /// </summary>
    public sealed partial class TallySyncService
    {
        public readonly TallyClient Tally;

        /// <summary>progress messages (called on the worker thread)</summary>
        public event Action<string> Log;
        /// <summary>stage, done, total (called on the worker thread)</summary>
        public event Action<string, long, long> Progress;

        /// <summary>vouchers are fetched in windows of this many AlterIDs (smaller = less memory in Tally per request)</summary>
        public long VoucherWindow = 5000;
        /// <summary>vouchers sent to Tally in one request</summary>
        public int PushBatchSize = 25;

        /// <summary>
        /// Balantro connector: when set, FetchVouchers reads only vouchers dated in this period
        /// (one financial year, so each year keeps its own AlterID). Null = all dates.
        /// </summary>
        public DateTime? PeriodFrom, PeriodTo;

        /// <summary>
        /// Balantro connector 1.3 (Push All): what exists in Tally (ledgers, groups, voucher types, items), read once and
        /// used for every kind of the same Push All. Null = read for each push (as before).
        /// </summary>
        public TallyLookups SharedLookups;

        /// <summary>
        /// Balantro connector 1.3 (Push All): the voucher identities of each month already read for the duplicate check,
        /// kept for the next kinds of the same Push All; vouchers created by this Push All are added to it after Tally
        /// confirms them. Null = read for each push (as before).
        /// </summary>
        internal Dictionary<DateTime, List<TallyVoucher>> ExistingCache;

        public void StartPushSession() { ExistingCache = new Dictionary<DateTime, List<TallyVoucher>>(); }
        public void EndPushSession() { ExistingCache = null; SharedLookups = null; }

        /// <summary>Tally's voucher counter after the last read-back; the next batch starts its read-back from there (one request less per batch).</summary>
        long lastAltVch = -1;

        public TallySyncService(TallyClient tally) { Tally = tally; }

        internal void Info(string msg)
        {
            var h = Log;
            if (h != null) h(DateTime.Now.ToString("HH:mm:ss") + "  " + msg);
        }

        internal void Step(string stage, long done, long total)
        {
            var h = Progress;
            if (h != null) h(stage, done, total);
        }

        /// <summary>The period used for "all data": books beginning to two years ahead.</summary>
        internal static DateTime AllFrom(TallyCompany c)
        {
            if (c.BooksFrom.HasValue) return c.BooksFrom.Value;
            if (c.StartingFrom.HasValue) return c.StartingFrom.Value;
            return new DateTime(1990, 4, 1);
        }

        internal static DateTime AllTo() { return new DateTime(DateTime.Today.Year + 2, 3, 31); }

        /// <summary>Companies open in Tally.</summary>
        public List<TallyCompany> Companies(CancellationToken ct) { return Tally.Companies(ct); }
    }
}
