using System;
using System.Collections.Generic;
using System.Data;

namespace BalantroConnector.Store
{
    /// <summary>
    /// Everything the connector reads from or writes to the Balantro database.
    /// SqlStore is the SQL Server implementation; the tests use an in-memory one.
    /// Every method that writes runs in one transaction: it is saved completely or not at all.
    /// </summary>
    public interface IStore
    {
        /// <summary>Tables and columns the connector needs that are missing.</summary>
        List<SchemaProblem> CheckSchema();

        // ------------------------------------------------ login check
        /// <summary>The users row of the logged-in user, and whether it is assigned to the client (clients_data_entry_operators).</summary>
        OperatorInfo Operator(long userId, int partyId);

        // ------------------------------------------------ party and years
        /// <summary>The users row whose guid is the Tally company GUID; null if none. Throws if more than one matches.</summary>
        PartyInfo FindParty(string companyGuid);
        List<YearInfo> Years(int partyId);
        /// <summary>Returns the YearMaster row of the year, creating it (iVchAlterID 0) if it does not exist.</summary>
        YearInfo EnsureYear(int partyId, string strYear);
        void SaveYearVchAlterId(int yearId, long alterId);
        /// <summary>Hand-entered stock (isStockManagement = 1). Values are stored exactly as given.</summary>
        void SaveManualStock(int yearId, decimal? opening, decimal? closing);
        void SaveMasterAlterIds(int partyId, long? groupAlter, long? ledgerAlter, long? stockAlter);

        // ------------------------------------------------ masters
        List<GroupRec> Groups(int partyId);
        /// <summary>Inserts rows with Id 0 (and sets their Id) and updates the others.</summary>
        void SaveGroups(int partyId, List<GroupRec> rows);
        List<LedgerRec> Ledgers(int partyId);
        /// <summary>Inserts rows with Id 0 (and sets their Id) and updates the others. Never writes CGSTLedgerId, SGSTLedgerId or IGSTLedgerId.</summary>
        void SaveLedgers(int partyId, string companyGuid, List<LedgerRec> rows);
        List<StockRec> StockItems(int partyId);
        void SaveStockItems(int partyId, List<StockRec> rows);
        Dictionary<int, OpClRec> OpCl(int partyId, int yearId);
        /// <summary>Replaces all LedgerOpClBalance rows of the party and year.</summary>
        void ReplaceOpCl(int partyId, int yearId, List<OpClRec> rows);

        // ------------------------------------------------ vouchers (VchHistory)
        /// <summary>
        /// In one transaction: deletes the VchHistory rows of the given voucher GUIDs (in any year of the party)
        /// and inserts the new lines. Returns the ledger ids of the deleted and inserted rows.
        /// </summary>
        HashSet<int> ReplaceVouchers(int partyId, int yearId, string companyGuid, ICollection<string> guids, List<VchLineRec> lines);
        /// <summary>Voucher GUIDs stored for the year (rows without a GUID are not listed and never touched).</summary>
        HashSet<string> VoucherGuidsOfYear(int partyId, int yearId);
        /// <summary>The lines of these ledgers in the year, for the running balance.</summary>
        List<RunLine> LinesOfLedgers(int partyId, int yearId, ICollection<int> ledgerIds);
        void SaveRunning(List<RunLine> lines);
        /// <summary>Ledgers of the year with lines whose running balance is not filled yet (NULL = still to calculate).</summary>
        HashSet<int> LedgersNeedingRunning(int partyId, int yearId);
        /// <summary>Sum of DRAmount + CRAmount per ledger for the year.</summary>
        Dictionary<int, decimal> YearMovement(int partyId, int yearId);
        int VoucherLineCount(int partyId, int yearId);
        /// <summary>Number of different voucher GUIDs stored for the year.</summary>
        int VoucherGuidCount(int partyId, int yearId);
        // ------------------------------------------------ 1.7.14: non-accounting vouchers (proven exclusion)
        /// <summary>1.7.14: voucher GUID -> stored voucher type name, for the vouchers of the year with a line on these ledgers (read only).</summary>
        Dictionary<string, string> VoucherTypesOfLedgers(int partyId, int yearId, ICollection<int> ledgerIds);
        /// <summary>1.7.14: every VchHistory line of the year of these voucher GUIDs (read only).</summary>
        List<ReconcileLine> VoucherLinesOfGuids(int partyId, int yearId, ICollection<string> guids);
        /// <summary>
        /// 1.7.14: deletes the VchHistory lines of these voucher GUIDs in THIS year of THIS party only, in one transaction.
        /// When the number of lines deleted is not expectedLines the transaction is rolled back and an exception is thrown
        /// (nothing is deleted). Returns the ledger ids of the deleted lines.
        /// </summary>
        HashSet<int> RemoveVouchersOfYear(int partyId, int yearId, ICollection<string> guids, int expectedLines);

        // ------------------------------------------------ stock
        /// <summary>Replaces the DailyStock row of that day.</summary>
        void SaveDailyStock(int partyId, int yearId, DateTime day, decimal value);
        DateTime? LastDailyStock(int partyId, int yearId);
        /// <summary>All DailyStock rows of the year (date -> value); a date stored twice comes back as null value to force a rewrite.</summary>
        Dictionary<DateTime, decimal?> DailyStockOfYear(int partyId, int yearId);
        /// <summary>Replaces the DailyStock rows of these days in one transaction.</summary>
        void SaveDailyStockDays(int partyId, int yearId, IDictionary<DateTime, decimal> days);

        // ------------------------------------------------ push (portal entries -> Tally)
        /// <summary>
        /// Entries of one kind to send. Tables: "Header" (one row per entry, with an "id" column),
        /// "Items" and "Gst" (child rows with "transaction_id"; may be empty).
        /// failedOnly = the entries whose last push failed; otherwise the ones waiting (status 'saved').
        /// </summary>
        DataSet LoadPush(string kind, int partyId, bool failedOnly);
        /// <summary>Counts of waiting and failed entries per kind.</summary>
        Dictionary<string, int[]> PushCounts(int partyId);
        void SavePushResult(string kind, long id, PushOutcome o);
        /// <summary>Recounts the synced/saved numbers of the bulk upload rows of this kind.</summary>
        void RecountUploads(string kind, int partyId);

        // ------------------------------------------------ 1.5.2: delete one financial year's pulled data
        /// <summary>Read only: the counts of the year (party + iYearId) and of the other years, and what blocks a deletion.</summary>
        YearDataCounts YearDataPreview(int partyId, int yearId, long ownRunId);
        /// <summary>
        /// In ONE transaction: re-reads and locks the YearMaster row, counts again (must equal <paramref name="expected"/>),
        /// deletes the DailyStock, LedgerOpClBalance and VchHistory rows of the party and year (each row count must equal
        /// the preview), sets YearMaster.iVchAlterID = 0 (row, id and stock values kept) and writes ClearDataLog.
        /// Anything different = rollback and an exception; nothing is deleted.
        /// </summary>
        YearDeleteResult DeleteYearData(YearDataCounts expected, YearDeleteAudit who, string remarks);
        /// <summary>Read only: every year of the client with its counts, orphan rows, kept tables and blockers (Full Data Delete).</summary>
        ClientDataCounts ClientDataPreview(int partyId, long ownRunId);
        /// <summary>
        /// Full Data Delete, in ONE transaction: locks the client's YearMaster rows (count and checkpoints must equal the
        /// preview), counts again, deletes ALL DailyStock, LedgerOpClBalance and VchHistory rows WHERE iPartyId = client
        /// (each row count must equal the preview), sets iVchAlterID = 0 on every YearMaster row of the client (rows kept)
        /// and writes ClearDataLog (iYearId 0). Masters, FM entries and other clients are not touched. Error = rollback.
        /// </summary>
        YearDeleteResult DeleteClientData(ClientDataCounts expected, YearDeleteAudit who, string remarks);
        /// <summary>1.5.2.2: null when dbo.ClearDataLog can be written as the deletions write it; otherwise the reason.</summary>
        string ClearLogProblem();
        /// <summary>Writes a ClearDataLog row for an attempt that deleted nothing (refused, cancelled or failed).</summary>
        void LogYearDeleteAttempt(int partyId, int yearId, YearDeleteAudit who, string remarks);

        // ------------------------------------------------ run log
        long StartRun(int partyId, string action, string detail, long userId, string userEmail);
        void EndRun(long runId, string status, string summary);
        void AddRunItem(long runId, string kind, string key, string status, string message);
        DataTable RunHistory(int partyId, int top);
        DataTable RunItems(long runId);
        /// <summary>Entries whose last push failed, with the reason (all kinds).</summary>
        DataTable FailedPush(int partyId);
    }
}
