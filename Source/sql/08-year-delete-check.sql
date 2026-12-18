-- Balantro Tally Connector 1.5.2: read-only checks for "Delete Financial Year Data".
-- Run BEFORE a deletion (save as "before") and AFTER it ("after"). It only reads.
-- Set @client (users.id of the Balantro client) and @year (the year being deleted, e.g. '2024-2025').
SET NOCOUNT ON;
DECLARE @client int = 20182, @year varchar(50) = '2024-2025';

-- 1. Every year of the client with its row counts. After a deletion: the deleted year shows 0 / 0 / 0 and
--    iVchAlterID 0 with the SAME iYearId and stock values; every other year must equal "before".
SELECT y.iYearId, y.strYear, y.isCurrentYear, y.iVchAlterID, y.decOpeninStockAmount, y.decClosingStockAmount,
       (SELECT COUNT(*) FROM VchHistory v WHERE v.iPartyId = @client AND v.iYearId = y.iYearId) AS vch_lines,
       (SELECT COUNT(DISTINCT v.strGUID) FROM VchHistory v WHERE v.iPartyId = @client AND v.iYearId = y.iYearId) AS vouchers,
       (SELECT COUNT(*) FROM LedgerOpClBalance o WHERE o.iPartyId = @client AND o.iYearId = y.iYearId) AS opcl_rows,
       (SELECT CHECKSUM_AGG(BINARY_CHECKSUM(o.iLedgerId, o.decOpBl, o.decClBl)) FROM LedgerOpClBalance o WHERE o.iPartyId = @client AND o.iYearId = y.iYearId) AS opcl_checksum,
       (SELECT COUNT(*) FROM DailyStock d WHERE d.iPartyId = @client AND d.iYearId = y.iYearId) AS dailystock_rows
FROM YearMaster y WHERE y.iPartyId = @client ORDER BY y.strYear;

-- 2. Kept tables of the year (never deleted): must equal "before".
SELECT 'BalanceSheetData' AS t, COUNT(*) AS n FROM BalanceSheetData b JOIN YearMaster y ON y.iYearId = b.iYearId WHERE b.iPartyId = @client AND y.strYear = @year
UNION ALL SELECT 'PandLAccount', COUNT(*) FROM PandLAccount p JOIN YearMaster y ON y.iYearId = p.iYearId WHERE p.iPartyId = @client AND y.strYear = @year
UNION ALL SELECT 'ClosingStock', COUNT(*) FROM ClosingStock c JOIN YearMaster y ON y.iYearId = c.iYearId WHERE c.iPartyId = @client AND y.strYear = @year;

-- 3. Masters and FM entries of the client (never deleted): must equal "before".
SELECT (SELECT COUNT(*) FROM LedgerMaster WHERE iPartyId = @client) AS ledgers,
       (SELECT COUNT(*) FROM GroupMaster WHERE iPartyId = @client) AS groups_,
       (SELECT COUNT(*) FROM StockItemMaster WHERE iPartyId = @client) AS stock_items,
       (SELECT COUNT(*) FROM sales_transactions WHERE iPartyId = @client) AS sales,
       (SELECT COUNT(*) FROM purchase_transactions WHERE iPartyId = @client) AS purchases;

-- 4. Other clients: total rows must equal "before" (a deletion touches one client only).
SELECT (SELECT COUNT(*) FROM VchHistory WHERE iPartyId <> @client) AS vch_other_clients,
       (SELECT COUNT(*) FROM LedgerOpClBalance WHERE iPartyId <> @client) AS opcl_other_clients,
       (SELECT COUNT(*) FROM DailyStock WHERE iPartyId <> @client) AS daily_other_clients;

-- 5. The audit trail: every attempt (SUCCESS, FAILED, REFUSED, CANCELLED), newest first.
SELECT TOP 50 iLogId, iPartyId, iYearId, iVchHistoryDeleted, iLedgerOpClBalanceDeleted, iDailyStockDeleted, iYearMasterDeleted,
       iDeletedBy, dtDeletedOn, strIPAddress, strRemarks
FROM ClearDataLog WHERE iPartyId = @client ORDER BY iLogId DESC;

-- 6. The run log (needs 01-balantro-connector-additions.sql).
IF OBJECT_ID(N'dbo.TallyConnectorRun') IS NOT NULL
    SELECT TOP 20 id, action, status, started_on, ended_on, api_user_email, summary
    FROM dbo.TallyConnectorRun WHERE iPartyId = @client AND action LIKE N'Delete year data%' ORDER BY id DESC;
