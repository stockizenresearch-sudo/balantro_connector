-- Balantro Tally Connector 1.5.2: read-only checks for "Full Data Delete" (ALL years of one client).
-- Run BEFORE (save as "before") and AFTER ("after"). It only reads. Set @client = users.id of the client.
SET NOCOUNT ON;
DECLARE @client int = 20182;

-- 1. Every year of the client. After a Full Data Delete: the same rows (iYearId, strYear, isCurrentYear, stock
--    values), iVchAlterID 0 on every row, and 0 / 0 / 0 rows.
SELECT y.iYearId, y.strYear, y.isCurrentYear, y.iVchAlterID, y.decOpeninStockAmount, y.decClosingStockAmount,
       (SELECT COUNT(*) FROM VchHistory v WHERE v.iPartyId = @client AND v.iYearId = y.iYearId) AS vch_lines,
       (SELECT COUNT(*) FROM LedgerOpClBalance o WHERE o.iPartyId = @client AND o.iYearId = y.iYearId) AS opcl_rows,
       (SELECT COUNT(*) FROM DailyStock d WHERE d.iPartyId = @client AND d.iYearId = y.iYearId) AS dailystock_rows
FROM YearMaster y WHERE y.iPartyId = @client ORDER BY y.strYear;

-- 2. All pulled rows of the client, including rows whose iYearId is not one of its years. After: 0 / 0 / 0.
SELECT (SELECT COUNT(*) FROM VchHistory WHERE iPartyId = @client) AS vch_lines_all,
       (SELECT COUNT(*) FROM LedgerOpClBalance WHERE iPartyId = @client) AS opcl_all,
       (SELECT COUNT(*) FROM DailyStock WHERE iPartyId = @client) AS dailystock_all;

-- 3. Kept rows of the client (never deleted): must equal "before".
SELECT (SELECT COUNT(*) FROM LedgerMaster WHERE iPartyId = @client) AS ledgers,
       (SELECT COUNT(*) FROM GroupMaster WHERE iPartyId = @client) AS groups_,
       (SELECT COUNT(*) FROM StockItemMaster WHERE iPartyId = @client) AS stock_items,
       (SELECT COUNT(*) FROM BalanceSheetData WHERE iPartyId = @client) AS balancesheetdata,
       (SELECT COUNT(*) FROM PandLAccount WHERE iPartyId = @client) AS pandlaccount,
       (SELECT COUNT(*) FROM ClosingStock WHERE iPartyId = @client) AS closingstock,
       (SELECT COUNT(*) FROM sales_transactions WHERE iPartyId = @client) AS sales,
       (SELECT COUNT(*) FROM purchase_transactions WHERE iPartyId = @client) AS purchases,
       (SELECT COUNT(*) FROM credit_note_transactions WHERE iPartyId = @client) AS credit_notes,
       (SELECT COUNT(*) FROM debit_note_transactions WHERE iPartyId = @client) AS debit_notes,
       (SELECT COUNT(*) FROM bank_transactions WHERE iPartyId = @client) AS bank,
       (SELECT COUNT(*) FROM journal_transactions WHERE iPartyId = @client) AS journal;

-- 4. The client's master checkpoints (users row): must equal "before" (masters are kept, so these are not reset).
SELECT id, name, guid, iGroupAlterID, iLedgerAlterID, iStockAlterID FROM users WHERE id = @client;

-- 5. Other clients: totals and checksums must equal "before".
SELECT (SELECT COUNT(*) FROM VchHistory WHERE iPartyId <> @client OR iPartyId IS NULL) AS vch_other,
       (SELECT COUNT(*) FROM LedgerOpClBalance WHERE iPartyId <> @client) AS opcl_other,
       (SELECT COUNT(*) FROM DailyStock WHERE iPartyId <> @client) AS daily_other,
       (SELECT CHECKSUM_AGG(CHECKSUM(iYearId, iVchAlterID)) FROM YearMaster WHERE iPartyId <> @client OR iPartyId IS NULL) AS yearmaster_other_checksum;

-- 6. Audit trail: Full Data Delete attempts are the rows with iYearId = 0.
SELECT TOP 50 iLogId, iYearId, iVchHistoryDeleted, iLedgerOpClBalanceDeleted, iDailyStockDeleted, iYearMasterDeleted,
       iDeletedBy, dtDeletedOn, strIPAddress, strRemarks
FROM ClearDataLog WHERE iPartyId = @client ORDER BY iLogId DESC;

IF OBJECT_ID(N'dbo.TallyConnectorRun') IS NOT NULL
    SELECT TOP 20 id, action, status, started_on, ended_on, api_user_email, summary
    FROM dbo.TallyConnectorRun WHERE iPartyId = @client AND (action LIKE N'Full Data Delete%' OR action LIKE N'Delete year data%') ORDER BY id DESC;
