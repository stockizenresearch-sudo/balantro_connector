-- Balantro Tally Connector 1.5.1: read-only checks for multi-year pulls.
-- Run it BEFORE the first 1.5.1 pull (save the output as "before") and after each year's pull ("after").
-- It only reads. Set @client to the Balantro client id (users.id), e.g. 20182.
SET NOCOUNT ON;
DECLARE @client int = 20182;

-- 1. YearMaster rows of the client: one per year chosen with "Use this year". The existing row and its iVchAlterID
--    must be the same as "before" (iVchAlterID may only grow after a pull of that year, never go back).
SELECT iYearId, strYear, isCurrentYear, iVchAlterID
FROM YearMaster WHERE iPartyId = @client ORDER BY strYear;

-- 2. Vouchers per year (distinct Tally GUIDs). Compare with the connector log line
--    "Vouchers per financial year in Tally" and with Tally's Day Book for the year.
SELECT y.strYear, COUNT(DISTINCT v.strGUID) AS vouchers, COUNT(*) AS ledger_lines
FROM YearMaster y LEFT JOIN VchHistory v ON v.iPartyId = y.iPartyId AND v.iYearId = y.iYearId
WHERE y.iPartyId = @client
GROUP BY y.strYear ORDER BY y.strYear;

-- 3. Duplicates: a Tally voucher GUID stored under more than one year. Must return no rows.
SELECT strGUID, COUNT(DISTINCT iYearId) AS years
FROM VchHistory WHERE iPartyId = @client AND strGUID IS NOT NULL AND strGUID <> ''
GROUP BY strGUID HAVING COUNT(DISTINCT iYearId) > 1;

-- 4. Opening balances per year: number of ledgers, total of openings and a checksum of (ledger, opening).
--    For a year that existed before 1.5.1 (e.g. 2026-2027), these must equal "before" unless the operator
--    typed SAVE OPENINGS in the connector for that year (the run log then lists each change).
SELECT y.strYear, COUNT(o.iLedgerId) AS ledgers, SUM(o.decOpBl) AS total_opening,
       CHECKSUM_AGG(BINARY_CHECKSUM(o.iLedgerId, o.decOpBl)) AS opening_checksum
FROM YearMaster y LEFT JOIN LedgerOpClBalance o ON o.iPartyId = y.iPartyId AND o.iYearId = y.iYearId
WHERE y.iPartyId = @client
GROUP BY y.strYear ORDER BY y.strYear;

-- 5. Held or confirmed opening changes recorded by the connector (needs 01-balantro-connector-additions.sql).
IF OBJECT_ID(N'dbo.TallyConnectorRunItem') IS NOT NULL
    SELECT TOP 200 r.id AS run_id, r.action, r.started_on, r.api_user_email, i.kind, i.item_key, i.status, i.message
    FROM dbo.TallyConnectorRunItem i JOIN dbo.TallyConnectorRun r ON r.id = i.run_id
    WHERE r.iPartyId = @client AND i.kind = N'Opening'
    ORDER BY r.id DESC, i.id;
