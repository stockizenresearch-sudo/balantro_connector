/* =====================================================================================================================
   Balantro Tally Connector 1.7.14 - non-accounting vouchers: verification (READ ONLY: SELECT statements only; nothing is changed)
   Run on the RESTORED COPY: once before the 1.7.14 Pull Vouchers (Report), after the Report run, and after the Exclude run.
   Set @PartyId and the two years. Keep every output.
   ===================================================================================================================== */
SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;

DECLARE @PartyId INT = 10273;
DECLARE @Y1 INT = (SELECT TOP 1 iYearId FROM YearMaster WHERE iPartyId = @PartyId AND strYear = '2025-2026');
DECLARE @Y2 INT = (SELECT TOP 1 iYearId FROM YearMaster WHERE iPartyId = @PartyId AND strYear = '2026-2027');

/* V1. Which connector and which settings each recent run used (1.7.14 writes one "Settings" item per Pull Vouchers:
       mode, base types, post-dated, the .config file it read, connector version). Proves the right .exe.config was active. */
SELECT TOP 20 'V1 runs' AS r, x.id, x.action, x.started_on, x.status, LEFT(x.summary, 300) AS summary, x.machine,
       (SELECT TOP 1 i.message FROM TallyConnectorRunItem i WHERE i.run_id = x.id AND i.kind = N'Settings' ORDER BY i.id) AS settings_used
FROM TallyConnectorRun x WHERE x.iPartyId = @PartyId ORDER BY x.id DESC;

/* V2. Every non-accounting decision of the latest runs, voucher by voucher (GUID, type, number, date, Dr, Cr, reason, proof):
       status "Report: would be removed" / "Report: kept" (Report), "Removed (proven)" / "Kept (not proven)" (Exclude). */
SELECT TOP 2000 'V2 non-accounting decisions' AS r, i.run_id, i.status, i.item_key AS voucher_guid, i.message
FROM TallyConnectorRunItem i
WHERE i.kind = N'Non-accounting'
  AND i.run_id IN (SELECT TOP 10 id FROM TallyConnectorRun WHERE iPartyId = @PartyId ORDER BY id DESC)
ORDER BY i.run_id DESC, i.status, i.id;

/* V3. Ledgers not matching Tally per the latest runs (the connector's own check: "Check" / "Not matching Tally"). */
SELECT TOP 500 'V3 ledger check' AS r, i.run_id, i.item_key AS ledger, i.message
FROM TallyConnectorRunItem i
WHERE i.kind = N'Check' AND i.status = N'Not matching Tally'
  AND i.run_id IN (SELECT TOP 4 id FROM TallyConnectorRun WHERE iPartyId = @PartyId ORDER BY id DESC)
ORDER BY i.run_id DESC, i.id;

/* V4. Per ledger and year: Balantro (opening + stored lines) against Tally's closing (LedgerOpClBalance). 0 rows = all agree. */
;WITH mv AS (SELECT iYearId, iLedgerId, SUM(ISNULL(DRAmount,0) + ISNULL(CRAmount,0)) AS m
             FROM VchHistory WHERE iPartyId = @PartyId AND iYearId IN (@Y1, @Y2) GROUP BY iYearId, iLedgerId),
ob AS (SELECT x.iYearId, x.iLedgerId, x.decOpBl, x.decClBl,
              ROW_NUMBER() OVER (PARTITION BY x.iYearId, x.iLedgerId ORDER BY x.iOpClId DESC) AS rn
       FROM LedgerOpClBalance x WHERE x.iPartyId = @PartyId AND x.iYearId IN (@Y1, @Y2))
SELECT 'V4 not agreeing with Tally' AS r, ob.iYearId, ob.iLedgerId, lm.strCustomerName AS ledger, ob.decOpBl AS opening,
       ISNULL(mv.m, 0) AS movement, ob.decOpBl + ISNULL(mv.m, 0) AS balantro_closing, ob.decClBl AS tally_closing,
       ob.decOpBl + ISNULL(mv.m, 0) - ob.decClBl AS difference
FROM ob LEFT JOIN mv ON mv.iYearId = ob.iYearId AND mv.iLedgerId = ob.iLedgerId
LEFT JOIN LedgerMaster lm ON lm.iLedgerId = ob.iLedgerId
WHERE ob.rn = 1 AND ABS(ob.decOpBl + ISNULL(mv.m, 0) - ob.decClBl) >= 0.01 AND ISNULL(lm.strCustomerName, '') <> N'Profit & Loss A/c'
ORDER BY ob.iYearId, ABS(ob.decOpBl + ISNULL(mv.m, 0) - ob.decClBl) DESC;

/* V5. Stored vouchers whose TYPE NAME suggests an order / note / memorandum / stock journal (names only: the connector decides by
       base type; a custom name such as "Customer Order Book" derived from Sales Order shows here only if the name says so). */
SELECT 'V5 stored order-like vouchers' AS r, iYearId, vchType, strGUID, MIN(vchNo) AS vchNo, MIN(strVchDate) AS vchDate,
       COUNT(*) AS lines_, SUM(ISNULL(DRAmount,0)) AS dr, SUM(ISNULL(CRAmount,0)) AS cr
FROM VchHistory
WHERE iPartyId = @PartyId AND iYearId IN (@Y1, @Y2)
  AND (vchType LIKE N'%Order%' OR vchType LIKE N'%Delivery Note%' OR vchType LIKE N'%Receipt Note%' OR vchType LIKE N'%Rejection%'
       OR vchType LIKE N'%Memorandum%' OR vchType LIKE N'%Stock Journal%' OR vchType LIKE N'%Physical Stock%')
GROUP BY iYearId, vchType, strGUID ORDER BY iYearId, vchType, MIN(strVchDate);

/* V6. The two order vouchers of 2026-27 found on 08-12-2026 (D4): present (before) or absent (after Exclude). */
SELECT 'V6 the two order vouchers' AS r, iYearId, vchType, vchNo, strVchDate, strGUID, iLedgerId, trnAccount, DRAmount, CRAmount, decRunningBalance
FROM VchHistory
WHERE iPartyId = @PartyId AND (strGUID LIKE N'%-0000ac74' OR strGUID LIKE N'%-0000e65c')
ORDER BY strGUID, iVchId;

/* V7. Lines and amounts per year (compare before / after: only the removed vouchers' lines may differ; 2025-26 must not change). */
SELECT 'V7 totals per year' AS r, iYearId, COUNT(*) AS lines_, COUNT(DISTINCT strGUID) AS vouchers,
       SUM(ISNULL(DRAmount,0)) AS dr, SUM(ISNULL(CRAmount,0)) AS cr,
       CHECKSUM_AGG(BINARY_CHECKSUM(strGUID, iLedgerId, DRAmount, CRAmount, strVchDate)) AS content_checksum
FROM VchHistory WHERE iPartyId = @PartyId AND iYearId IN (@Y1, @Y2) GROUP BY iYearId ORDER BY iYearId;

/* V8. The 3 genuine duplicate lines found earlier (R7): same voucher, ledger and amount twice. They must be unchanged. */
SELECT 'V8 duplicate lines (R7)' AS r, iYearId, strGUID, vchType, vchNo, iLedgerId, trnAccount, DRAmount, CRAmount, COUNT(*) AS copies
FROM VchHistory WHERE iPartyId = @PartyId AND iYearId IN (@Y1, @Y2)
GROUP BY iYearId, strGUID, vchType, vchNo, iLedgerId, trnAccount, DRAmount, CRAmount HAVING COUNT(*) > 1
ORDER BY iYearId, strGUID;

/* V9. Running balance: the last line of every ledger must end at Tally's closing (what the ledger report shows). 0 rows = all agree. */
;WITH l AS (SELECT v.iYearId, v.iLedgerId, v.decRunningBalance,
                   ROW_NUMBER() OVER (PARTITION BY v.iYearId, v.iLedgerId ORDER BY TRY_CONVERT(date, v.strVchDate, 106) DESC, v.iVchId DESC) AS rn
            FROM VchHistory v WHERE v.iPartyId = @PartyId AND v.iYearId IN (@Y1, @Y2)),
ob AS (SELECT x.iYearId, x.iLedgerId, x.decClBl, ROW_NUMBER() OVER (PARTITION BY x.iYearId, x.iLedgerId ORDER BY x.iOpClId DESC) AS rn
       FROM LedgerOpClBalance x WHERE x.iPartyId = @PartyId AND x.iYearId IN (@Y1, @Y2))
SELECT 'V9 running balance end <> Tally closing' AS r, l.iYearId, l.iLedgerId, lm.strCustomerName AS ledger, l.decRunningBalance, ob.decClBl
FROM l JOIN ob ON ob.iYearId = l.iYearId AND ob.iLedgerId = l.iLedgerId AND ob.rn = 1
LEFT JOIN LedgerMaster lm ON lm.iLedgerId = l.iLedgerId
WHERE l.rn = 1 AND ABS(ISNULL(l.decRunningBalance, 0) - ob.decClBl) >= 0.01 AND ISNULL(lm.strCustomerName, '') <> N'Profit & Loss A/c'
ORDER BY l.iYearId, l.iLedgerId;
