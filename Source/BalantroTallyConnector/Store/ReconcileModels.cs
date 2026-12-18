using System;
using System.Collections.Generic;

namespace BalantroConnector.Store
{
    /// <summary>
    /// 1.6.0 (Phase 5.1): database access of the reconciliation. It reads Balantro data and writes ONLY the two
    /// reconciliation tables (dbo.TallyReconciliationRun / dbo.TallyReconciliationItem, script 20 / 20a).
    /// There is deliberately no method here that writes VchHistory, LedgerOpClBalance, DailyStock, YearMaster, masters
    /// or FM entries. SqlStore implements it; a store without it (the test MemoryStore) simply has no reconciliation.
    /// </summary>
    public interface IReconcileStore
    {
        /// <summary>null when both tables exist with the corrected design (is_truncated, UX index); otherwise the reason.</summary>
        string ReconcileTablesProblem();

        /// <summary>Open (Requested / Running) runs and the last <paramref name="recent"/> finished runs of the client and company.</summary>
        List<ReconcileRunRow> ReconcileRuns(int partyId, string companyGuid, int recent);
        ReconcileRunRow ReconcileRunById(long runId);

        /// <summary>
        /// Takes a website request: Requested -> Running, only if it is still Requested and belongs to this client and company.
        /// false = someone else took it, it was changed, or it is not this company's.
        /// </summary>
        bool ReconcileClaim(long runId, int partyId, string companyGuid, ReconcileRunner who);

        /// <summary>A run started from the connector itself: inserted directly as Running. Throws ReconcileBusyException when one is already open.</summary>
        long ReconcileCreateRunning(ReconcileRunRow run, ReconcileRunner who);

        /// <summary>
        /// In ONE transaction: inserts the difference rows and writes the summary with the final status (Done / Inconsistent).
        /// Only for a run that is still Running; otherwise nothing is written and an exception is thrown.
        /// </summary>
        void ReconcileFinish(long runId, ReconcileSummary summary, List<ReconcileItem> items);

        /// <summary>Ends a run that is still Running as Failed / Cancelled / Inconsistent with the reason; no difference rows. false = it was not Running.</summary>
        bool ReconcileEnd(long runId, string status, string message, ReconcileSummary partial);

        /// <summary>Runs left Running by this computer (connector closed or crashed) become Failed "interrupted". Returns how many.</summary>
        int ReconcileMarkInterrupted(int partyId, string machine, long exceptRunId);

        /// <summary>Another connector action (run log status Running, started in the last 6 hours) of the client, other than ownRunId.</summary>
        string OtherConnectorActionRunning(int partyId, long ownRunId);

        // ---- Balantro side, read only
        /// <summary>A consistency fingerprint of the client-year (checkpoint, counts and checksums of VchHistory, LedgerOpClBalance, DailyStock).</summary>
        string ReconcileFingerprint(int partyId, int yearId);
        List<ReconcileLine> ReconcileLines(int partyId, int yearId);
        /// <summary>Voucher GUIDs of this client-year that are also stored under another year of the client: GUID -> the other years.</summary>
        Dictionary<string, string> ReconcileGuidsInOtherYears(int partyId, int yearId);
    }

    public sealed class ReconcileBusyException : Exception
    {
        public ReconcileBusyException(string m) : base(m) { }
    }

    /// <summary>Who runs a reconciliation (written to the run row).</summary>
    public sealed class ReconcileRunner
    {
        public long UserId;
        public string Email = "", Machine = "", IpAddress = "", Version = "";
        public long ConnectorRunId;
    }

    /// <summary>A row of dbo.TallyReconciliationRun (the columns the connector uses). Times are UTC.</summary>
    public sealed class ReconcileRunRow
    {
        public long Id;
        public int PartyId;
        public string CompanyGuid = "", CompanyName = "";
        public int? YearId;
        public string StrYear = "";
        public DateTime DateFrom, DateTo;
        public string Scope = "Vouchers,Ledgers,Stock", Status = "", RequestedFrom = "", RequestedByEmail = "", RunByEmail = "", Machine = "";
        public DateTime RequestedOnUtc;
        public DateTime? StartedOnUtc, EndedOnUtc;
        public decimal? MatchPercent;
        public bool IsTruncated;
        public string ErrorMessage = "";
        public long? RequestedByUserId;

        public bool Has(string area) { return ("," + Scope + ",").IndexOf("," + area + ",", StringComparison.OrdinalIgnoreCase) >= 0; }
    }

    /// <summary>The summary columns written at the end of a run (null = not compared).</summary>
    public sealed class ReconcileSummary
    {
        public string Status = "Done";
        public string FingerprintBefore, FingerprintAfter, TallyCountersBefore, TallyCountersAfter;
        public DateTime? TallyReadAtUtc, BalantroReadAtUtc;
        public int? VouchersTally, VouchersBalantro, VouchersMatched, VouchersMissingInBalantro, VouchersMissingInTally, VouchersMismatch,
                    VouchersDuplicate, VouchersModified, VouchersUnmatchedGuid;
        public int? LedgersCompared, LedgersMatched, LedgersMismatch;
        public int? StockDaysCompared, StockDaysMismatch, StockItemsCompared, StockItemsMismatch;
        public decimal? MatchPercent;
        public bool IsTruncated;
        /// <summary>notes of a Done run (e.g. Tally changed meanwhile) or the reason of another status</summary>
        public string Message;
    }

    /// <summary>One difference (a row of dbo.TallyReconciliationItem).</summary>
    public sealed class ReconcileItem
    {
        public string Area = "", Issue = "";
        public string TallyGuid, VchType, VchNo, LedgerName, StockItem;
        public DateTime? VchDateTally, VchDateBalantro;
        public int? LedgerId;
        public decimal? TallyValue, BalantroValue, Difference;
        public long? TallyAlterId;
        public int? BalantroAlterId;
        /// <summary>valid JSON or null (CHECK ISJSON)</summary>
        public string Details;
    }

    /// <summary>One VchHistory line as the reconciliation reads it.</summary>
    public sealed class ReconcileLine
    {
        public long Id;
        public string Guid = "", VchType = "", VchNo = "", DateText = "", Account = "";
        public int LedgerId;
        public decimal Dr, Cr;
        public long AlterId;
    }
}
