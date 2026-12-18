/* =====================================================================================================
   Balantro Tally Connector - 03-check-results.sql   (READ-ONLY: SELECT statements only)

   Run after each step of TESTING.md and save the result grids (right-click > Save Results As... CSV).
   ===================================================================================================== */
USE [Balantro];
GO
DECLARE @P int = (SELECT TOP 1 id FROM users WHERE short_name = 'DEMOCONN' ORDER BY id DESC);   -- the demo client; or set the client's users.id: DECLARE @P int = 10176;

/* C1. client counters */
SELECT id, name, guid, iGroupAlterID, iLedgerAlterID, iStockAlterID, isStockManagement FROM users WHERE id = @P;

/* C2. years and the per-year voucher AlterID */
SELECT iYearId, strYear, isCurrentYear, iVchAlterID, decOpeninStockAmount, decClosingStockAmount FROM YearMaster WHERE iPartyId = @P ORDER BY strYear;

/* C3. masters */
SELECT (SELECT COUNT(*) FROM GroupMaster WHERE iPartyId = @P) AS groups_, (SELECT COUNT(*) FROM LedgerMaster WHERE iPartyId = @P) AS ledgers_,
       (SELECT COUNT(*) FROM StockItemMaster WHERE iPartyId = @P) AS stock_items;

/* C4. vouchers per year and type (compare with Expected-Figures.xlsx, sheet "Voucher count") */
SELECT y.strYear, v.vchType, COUNT(DISTINCT v.strGUID) AS vouchers, COUNT(*) AS lines
FROM VchHistory v JOIN YearMaster y ON y.iYearId = v.iYearId
WHERE v.iPartyId = @P GROUP BY y.strYear, v.vchType ORDER BY y.strYear, v.vchType;

/* C5. must be EMPTY: a voucher stored twice, a voucher that does not balance, a line without a running balance */
SELECT 'duplicate line' AS problem, strGUID, iLedgerId, COUNT(*) AS n FROM VchHistory WHERE iPartyId = @P GROUP BY strGUID, iLedgerId, DRAmount, CRAmount, vchNo HAVING COUNT(*) > 1
UNION ALL
SELECT 'not balanced', strGUID, NULL, CAST(SUM(DRAmount + CRAmount) AS int) FROM VchHistory WHERE iPartyId = @P GROUP BY strGUID HAVING SUM(DRAmount + CRAmount) <> 0
UNION ALL
SELECT 'no running balance', strGUID, iLedgerId, 1 FROM VchHistory WHERE iPartyId = @P AND decRunningBalance IS NULL;

/* C6. Trial balance per year from the connector's tables: opening, Dr, Cr, closing per ledger
       (compare the closing column with Expected-Figures.xlsx / Tally's Trial Balance) */
SELECT y.strYear, lm.strCustomerName, lm.strParents, oc.decOpBl AS opening,
       ISNULL(SUM(v.DRAmount), 0) AS debit, ISNULL(SUM(v.CRAmount), 0) AS credit,
       oc.decOpBl + ISNULL(SUM(v.DRAmount + v.CRAmount), 0) AS closing_from_lines, oc.decClBl AS tally_closing
FROM LedgerOpClBalance oc
JOIN YearMaster y ON y.iYearId = oc.iYearId
JOIN LedgerMaster lm ON lm.iLedgerId = oc.iLedgerId
LEFT JOIN VchHistory v ON v.iLedgerId = oc.iLedgerId AND v.iYearId = oc.iYearId
WHERE oc.iPartyId = @P
GROUP BY y.strYear, lm.strCustomerName, lm.strParents, oc.decOpBl, oc.decClBl
ORDER BY y.strYear, lm.strParents, lm.strCustomerName;

/* C7. running balance of one ledger (the last row of each year = closing) */
SELECT TOP 60 v.iVchId, y.strYear, v.strVchDate, v.vchType, v.vchNo, v.DRAmount, v.CRAmount, v.decRunningBalance
FROM VchHistory v JOIN YearMaster y ON y.iYearId = v.iYearId JOIN LedgerMaster lm ON lm.iLedgerId = v.iLedgerId
WHERE v.iPartyId = @P AND lm.strCustomerName = 'Shivam Engineering Works'
ORDER BY y.strYear, TRY_CONVERT(date, v.strVchDate, 106), v.iVchId;

/* C8. daily stock */
SELECT y.strYear, COUNT(*) AS days, MIN(d.stockDate) AS first_day, MAX(d.stockDate) AS last_day
FROM DailyStock d JOIN YearMaster y ON y.iYearId = d.iYearId WHERE d.iPartyId = @P GROUP BY y.strYear ORDER BY y.strYear;

/* C9. push results */
SELECT 'ledgers' AS t, id, Name AS number, CASE WHEN IsActive = 1 THEN 'not synced' ELSE 'Synced' END AS status, tally_guid, tally_master_id, NULL AS tally_vch_no, push_attempts, sync_error FROM ledgers WHERE iPartyId = @P
UNION ALL SELECT 'sales', id, invoice_no, status, tally_guid, tally_master_id, tally_vch_no, push_attempts, sync_error FROM sales_transactions WHERE iPartyId = @P
UNION ALL SELECT 'purchase', id, invoice_no, status, tally_guid, tally_master_id, tally_vch_no, push_attempts, sync_error FROM purchase_transactions WHERE iPartyId = @P
UNION ALL SELECT 'credit note', id, note_no, status, tally_guid, tally_master_id, tally_vch_no, push_attempts, sync_error FROM credit_note_transactions WHERE iPartyId = @P
UNION ALL SELECT 'debit note', id, note_no, status, tally_guid, tally_master_id, tally_vch_no, push_attempts, sync_error FROM debit_note_transactions WHERE iPartyId = @P
UNION ALL SELECT 'journal', id, journal_no, status, tally_guid, tally_master_id, tally_vch_no, push_attempts, sync_error FROM journal_transactions WHERE iPartyId = @P
UNION ALL SELECT 'bank', id, ref_no, status, tally_guid, tally_master_id, tally_vch_no, push_attempts, sync_error FROM bank_transactions WHERE iPartyId = @P
ORDER BY 1, 2;

/* C10. upload counters */
SELECT 'sales' AS t, id, total, saved, synced FROM bulk_sales_uploads WHERE iPartyId = @P
UNION ALL SELECT 'purchase', id, total, saved, synced FROM bulk_purchase_uploads WHERE iPartyId = @P
UNION ALL SELECT 'credit note', id, total, saved, synced FROM bulk_credit_note_uploads WHERE iPartyId = @P
UNION ALL SELECT 'debit note', id, total, saved, synced FROM bulk_debit_note_uploads WHERE iPartyId = @P
UNION ALL SELECT 'journal', id, total, saved, synced FROM bulk_journal_uploads WHERE iPartyId = @P
UNION ALL SELECT 'bank', id, total, saved, synced FROM bulk_bank_uploads WHERE iPartyId = @P;

/* C11. run log */
SELECT TOP 50 id, started_on, ended_on, action, status, summary FROM TallyConnectorRun WHERE iPartyId = @P ORDER BY id DESC;
GO
