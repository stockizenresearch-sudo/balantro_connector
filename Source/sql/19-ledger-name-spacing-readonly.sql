/* =====================================================================================================================
   Balantro Tally Connector 1.7.19 - ledger name check                                     READ ONLY (SELECT), SQL Server
   Why "Ledger 'Sales 18%' does not exist in Tally" while Tally shows "SALES  18%": shows, character by character, the ledger
   names the website stored for the failed entries and the names of that ledger pulled from Tally.
   Nothing is changed. Run in SSMS on the Balantro database. Set @client to the Balantro client id (3A Industries = 20275).
   In each "visible" column a space is shown as a middle dot, so "SALES··18%" means two spaces.
   ===================================================================================================================== */
DECLARE @client INT = 20275;
DECLARE @dot NCHAR(1) = NCHAR(183);

-- 1) the failed Sales entries (ids from the log: 26239 - 26471): the ledger names the Connector sends
SELECT TOP 20 t.id, t.invoice_no, t.[date], t.gst_mode, t.status,
       t.sales_ledger_id,
       t.sales_ledger_name,  REPLACE(t.sales_ledger_name, ' ', @dot) AS sales_ledger_name_visible, DATALENGTH(t.sales_ledger_name) AS name_bytes,
       CONVERT(VARBINARY(200), t.sales_ledger_name) AS name_hex,
       t.sales_ledger,       REPLACE(t.sales_ledger, ' ', @dot)      AS sales_ledger_visible,
       t.cgst_ledger_name, t.sgst_ledger_name, t.igst_ledger_name, LEFT(t.sync_error, 200) AS sync_error
FROM dbo.sales_transactions t
WHERE t.iPartyId = @client AND t.id BETWEEN 26239 AND 26471
ORDER BY t.id;

-- 2) every distinct ledger name those entries use (header and rate-wise GST rows), with how many entries use it
SELECT src, ledger_name, REPLACE(ledger_name, ' ', @dot) AS visible, DATALENGTH(ledger_name) AS bytes, COUNT(*) AS uses
FROM (
    SELECT 'sales_transactions.sales_ledger_name' AS src, t.sales_ledger_name AS ledger_name FROM dbo.sales_transactions t WHERE t.iPartyId = @client AND t.id BETWEEN 26239 AND 26471
    UNION ALL SELECT 'sales_transactions.sales_ledger', t.sales_ledger FROM dbo.sales_transactions t WHERE t.iPartyId = @client AND t.id BETWEEN 26239 AND 26471
    UNION ALL SELECT 'SalesCustomGst.ledger_name', g.ledger_name FROM dbo.SalesCustomGst g JOIN dbo.sales_transactions t ON t.id = g.transaction_id WHERE t.iPartyId = @client AND t.id BETWEEN 26239 AND 26471
    UNION ALL SELECT 'SalesCustomGst.cgst_ledger_name', g.cgst_ledger_name FROM dbo.SalesCustomGst g JOIN dbo.sales_transactions t ON t.id = g.transaction_id WHERE t.iPartyId = @client AND t.id BETWEEN 26239 AND 26471
    UNION ALL SELECT 'SalesCustomGst.sgst_ledger_name', g.sgst_ledger_name FROM dbo.SalesCustomGst g JOIN dbo.sales_transactions t ON t.id = g.transaction_id WHERE t.iPartyId = @client AND t.id BETWEEN 26239 AND 26471
    UNION ALL SELECT 'SalesCustomGst.igst_ledger_name', g.igst_ledger_name FROM dbo.SalesCustomGst g JOIN dbo.sales_transactions t ON t.id = g.transaction_id WHERE t.iPartyId = @client AND t.id BETWEEN 26239 AND 26471
) x
WHERE ledger_name IS NOT NULL AND ledger_name <> ''
GROUP BY src, ledger_name
ORDER BY src, uses DESC;

-- 3) the ledger as pulled from Tally (LedgerMaster) and as created on the website (ledgers): every name that is "SALES 18%"
--    when upper / lower case and spaces (also non-breaking spaces and tabs) are ignored
SELECT 'LedgerMaster (pulled from Tally)' AS src, m.iLedgerId AS id, m.strCustomerName AS name, REPLACE(m.strCustomerName, ' ', @dot) AS visible,
       DATALENGTH(m.strCustomerName) AS bytes, CONVERT(VARBINARY(200), m.strCustomerName) AS name_hex, m.strGUID AS tally_guid, m.strParents AS [group], NULL AS IsActive
FROM dbo.LedgerMaster m
WHERE m.iPartyId = @client
  AND UPPER(REPLACE(REPLACE(REPLACE(m.strCustomerName, ' ', ''), CHAR(160), ''), CHAR(9), '')) = 'SALES18%'
UNION ALL
SELECT 'ledgers (created on the website)', l.id, l.Name, REPLACE(l.Name, ' ', @dot), DATALENGTH(l.Name), CONVERT(VARBINARY(400), l.Name), NULL, l.Parent, l.IsActive
FROM dbo.ledgers l
WHERE l.iPartyId = @client
  AND UPPER(REPLACE(REPLACE(REPLACE(l.Name, ' ', ''), NCHAR(160), ''), NCHAR(9), '')) = 'SALES18%';
