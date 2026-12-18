/* =====================================================================================================
   Balantro Tally Connector
   05-remove-demo-client.sql   (OPTIONAL)

   Removes the demo client added by 04-optional-demo-client.sql and everything that belongs to it only:
   its portal entries, uploads, the rows the connector pulled for it (VchHistory, LedgerMaster, GroupMaster,
   LedgerOpClBalance, StockItemMaster, DailyStock, YearMaster), its run log and its operator assignment.
   It finds the client ONLY by short_name 'DEMOCONN' and the demo email, and stops if that is not exactly
   one row. No other client is touched. Take a backup first.
   ===================================================================================================== */
USE [Balantro];
GO
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @n int = (SELECT COUNT(*) FROM users WHERE short_name = 'DEMOCONN' AND email = 'demo.pumps.connector@example.invalid');
IF @n <> 1
BEGIN
    RAISERROR(N'Expected exactly one demo client (short_name DEMOCONN) - found %d. Nothing was changed.', 16, 1, @n);
    RETURN;
END
DECLARE @P int = (SELECT id FROM users WHERE short_name = 'DEMOCONN' AND email = 'demo.pumps.connector@example.invalid');
PRINT N'Removing demo client users.id = ' + CAST(@P AS nvarchar(20));

BEGIN TRANSACTION;
DELETE FROM sales_transaction_items WHERE transaction_id IN (SELECT id FROM sales_transactions WHERE iPartyId = @P);
DELETE FROM SalesCustomGst WHERE transaction_id IN (SELECT id FROM sales_transactions WHERE iPartyId = @P);
DELETE FROM sales_transactions WHERE iPartyId = @P;
DELETE FROM purchase_transaction_items WHERE transaction_id IN (SELECT id FROM purchase_transactions WHERE iPartyId = @P);
DELETE FROM PurchaseCustomGst WHERE transaction_id IN (SELECT id FROM purchase_transactions WHERE iPartyId = @P);
DELETE FROM purchase_transactions WHERE iPartyId = @P;
DELETE FROM credit_note_transaction_items WHERE transaction_id IN (SELECT id FROM credit_note_transactions WHERE iPartyId = @P);
DELETE FROM CreditNoteCustomGst WHERE transaction_id IN (SELECT id FROM credit_note_transactions WHERE iPartyId = @P);
DELETE FROM credit_note_transactions WHERE iPartyId = @P;
DELETE FROM debit_note_transaction_items WHERE transaction_id IN (SELECT id FROM debit_note_transactions WHERE iPartyId = @P);
DELETE FROM DebitNoteCustomGst WHERE transaction_id IN (SELECT id FROM debit_note_transactions WHERE iPartyId = @P);
DELETE FROM debit_note_transactions WHERE iPartyId = @P;
DELETE FROM journal_transaction_items WHERE transaction_id IN (SELECT id FROM journal_transactions WHERE iPartyId = @P);
DELETE FROM journal_transactions WHERE iPartyId = @P;
DELETE FROM bank_transactions WHERE iPartyId = @P;
DELETE FROM ledgers WHERE iPartyId = @P;
DELETE FROM bulk_sales_uploads WHERE iPartyId = @P;
DELETE FROM bulk_purchase_uploads WHERE iPartyId = @P;
DELETE FROM bulk_credit_note_uploads WHERE iPartyId = @P;
DELETE FROM bulk_debit_note_uploads WHERE iPartyId = @P;
DELETE FROM bulk_journal_uploads WHERE iPartyId = @P;
DELETE FROM bulk_bank_uploads WHERE iPartyId = @P;
DELETE FROM VchHistory WHERE iPartyId = @P;
DELETE FROM LedgerOpClBalance WHERE iPartyId = @P;
DELETE FROM DailyStock WHERE iPartyId = @P;
DELETE FROM StockItemMaster WHERE iPartyId = @P;
DELETE FROM LedgerMaster WHERE iPartyId = @P;
DELETE FROM GroupMaster WHERE iPartyId = @P;
DELETE FROM YearMaster WHERE iPartyId = @P;
IF OBJECT_ID(N'dbo.TallyConnectorRunItem') IS NOT NULL
    DELETE FROM TallyConnectorRunItem WHERE run_id IN (SELECT id FROM TallyConnectorRun WHERE iPartyId = @P);
IF OBJECT_ID(N'dbo.TallyConnectorRun') IS NOT NULL
    DELETE FROM TallyConnectorRun WHERE iPartyId = @P;
DELETE FROM clients_data_entry_operators WHERE client_id = @P;
DELETE FROM users WHERE id = @P;
COMMIT TRANSACTION;
PRINT N'Demo client removed.';
GO
