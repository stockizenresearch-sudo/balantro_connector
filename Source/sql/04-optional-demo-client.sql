/* =====================================================================================================
   Balantro Tally Connector
   04-optional-demo-client.sql   (OPTIONAL - only to rehearse with the demo Tally company)

   Adds to the Balantro database, in one transaction:
     1. one demo client (users row, is_active = 0 so it cannot log in to the website) for the demo Tally
        company "Demo Pumps & Spares Pvt Ltd", assigned to your Data Entry Operator login
     2. demo portal entries, status 'saved', dated 20-03-2026 (year 2025-2026), to rehearse Push:
        3 ledgers, 6 sales, 3 purchases, 1 credit note, 1 debit note, 1 journal, 4 bank lines (19 entries).
        Four of them are wrong on purpose (they must end as Failed / not synced with a clear reason).
   All names and GSTINs are invented. Push them ONLY into the demo company, never into a live company.
   To remove everything this script added (and what the connector pulled for this client):
   05-remove-demo-client.sql.

   BEFORE RUNNING set the two values below:
     @CompanyGuid   the GUID of the demo company in YOUR Tally (connector tab 1, Test Tally, shows it)
     @OperatorEmail the email of the Data Entry Operator who will log in to the connector
   ===================================================================================================== */
USE [Balantro];
GO
SET NOCOUNT ON;
DECLARE @CompanyGuid varchar(255) = '';     -- <<< GUID of "Demo Pumps & Spares Pvt Ltd" in your Tally
DECLARE @OperatorEmail nvarchar(255) = '';  -- <<< email of the Data Entry Operator using the connector
DECLARE @Op bigint = (SELECT TOP 1 id FROM users WHERE email = @OperatorEmail AND type = 'DataEntryOperator' AND deleted_at IS NULL);
IF LEN(@CompanyGuid) < 30
BEGIN
    RAISERROR(N'Set @CompanyGuid first (see the note at the top). Nothing was changed.', 16, 1);
    RETURN;
END
IF @Op IS NULL
BEGIN
    RAISERROR(N'@OperatorEmail is not a Data Entry Operator in users. Nothing was changed.', 16, 1);
    RETURN;
END
IF EXISTS (SELECT 1 FROM users WHERE guid = @CompanyGuid)
BEGIN
    RAISERROR(N'A client with this GUID already exists (a live company?). Check the GUID; run 05-remove-demo-client.sql first if it is the old demo client. Nothing was changed.', 16, 1);
    RETURN;
END

BEGIN TRANSACTION;

DECLARE @P int, @U bigint, @T bigint;
DECLARE @D date = '2026-03-20';

-- 1. the demo client ---------------------------------------------------------------------------------
INSERT INTO users (email, password, role, created_at, updated_at, type, name, guid, is_active, iGroupAlterID, iLedgerAlterID, iStockAlterID, iVchAlterID, isStockManagement, short_name, is_demo)
VALUES ('demo.pumps.connector@example.invalid', '', 0, SYSDATETIME(), SYSDATETIME(), 'Client', N'Demo Pumps & Spares Pvt Ltd (CONNECTOR TEST)', @CompanyGuid, 0, 0, 0, 0, 0, 0, 'DEMOCONN', 0);
SET @P = CAST(SCOPE_IDENTITY() AS int);
INSERT INTO clients_data_entry_operators (client_id, data_entry_operator_id) VALUES (@P, @Op);

-- 2a. portal ledgers ---------------------------------------------------------------------------------
INSERT INTO ledgers (Name, Parent, MailingName, AddressLine1, City, State, Country, Pincode, GstNo, GstRegistrationType, OpeningBalance, OpeningType, IsActive, created_at, updated_at, iPartyId) VALUES
 (N'Balantro Demo Customer One', N'Sundry Debtors', N'Balantro Demo Customer One', N'12 Demo Market', N'Ahmedabad', N'Gujarat', N'India', N'380001', N'24AAFCB7319Q1Z9', N'Regular', 0, 'DR', 1, GETDATE(), GETDATE(), @P),
 (N'Cash', N'Cash-in-Hand', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, 0, 'DR', 1, GETDATE(), GETDATE(), @P),                                    -- already in Tally: becomes Synced, not created again
 (N'Balantro Demo Wrong Group', N'No Such Group', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, 0, 'DR', 1, GETDATE(), GETDATE(), @P);               -- must fail: group does not exist

-- 2b. sales ------------------------------------------------------------------------------------------
INSERT INTO bulk_sales_uploads (iPartyId, file_name, file_path, total, pending, saved, synced, status, created_at, updated_at)
VALUES (@P, 'demo-sales.xlsx', 'demo/demo-sales.xlsx', 6, 0, 6, 0, 'completed', SYSDATETIME(), SYSDATETIME());
SET @U = SCOPE_IDENTITY();

-- S1: two items, local, CGST + SGST 9%:  2 x 8,500 + 5 x 450 = 19,250 ; tax 1,732.50 + 1,732.50 ; total 22,715.00
INSERT INTO sales_transactions (upload_id, invoice_no, date, gst_no, party_name, place_of_supply, amount, total_amount, status, created_at, updated_at, sales_ledger, iPartyId, vchType, Remarks,
    sgst, cgst, igst, sgst_ledger_name, cgst_ledger_name, igst_ledger_name, gst_mode, sales_ledger_name, strYear, isWithItem, roundoff_ledger_name, roundoff)
VALUES (CAST(@U AS varchar(255)), 'BAL/DEMO/S/0001', @D, '', N'Shivam Engineering Works', N'24-Gujarat', 19250.00, 22715.00, 'saved', SYSDATETIME(), SYSDATETIME(), N'Sales GST 18% Local', @P, 'Sales', 'Demo sale with items',
    1732.50, 1732.50, 0, 'SGST', 'CGST', NULL, 'standard', 'Sales GST 18% Local', '2025-2026', 1, NULL, 0);
SET @T = SCOPE_IDENTITY();
INSERT INTO sales_transaction_items (transaction_id, upload_id, iPartyId, item_name, quantity, rate, amount, sgst, cgst, igst, total_amount, created_at, updated_at, unit, gst_rate) VALUES
 (@T, @U, CAST(@P AS nvarchar(255)), N'Openwell Submersible Pump 1 HP', 2, 8500.00, 17000.00, 1530.00, 1530.00, 0, 20060.00, GETDATE(), GETDATE(), 'Nos', 18),
 (@T, @U, CAST(@P AS nvarchar(255)), N'Ball Valve 2 Inch', 5, 450.00, 2250.00, 202.50, 202.50, 0, 2655.00, GETDATE(), GETDATE(), 'Nos', 18);

-- S2: no items, interstate, IGST 18%: 50,000 + 9,000 = 59,000
INSERT INTO sales_transactions (upload_id, invoice_no, date, gst_no, party_name, place_of_supply, amount, total_amount, status, created_at, updated_at, sales_ledger, iPartyId, vchType, Remarks,
    sgst, cgst, igst, sgst_ledger_name, cgst_ledger_name, igst_ledger_name, gst_mode, sales_ledger_name, strYear, isWithItem, roundoff_ledger_name, roundoff)
VALUES (CAST(@U AS varchar(255)), 'BAL/DEMO/S/0002', @D, '', N'Sahyadri Pumps & Motors', N'27-Maharashtra', 50000.00, 59000.00, 'saved', SYSDATETIME(), SYSDATETIME(), N'Sales GST 18% Interstate', @P, 'Sales', 'Demo sale without items',
    0, 0, 9000.00, NULL, NULL, 'IGST', 'standard', 'Sales GST 18% Interstate', '2025-2026', 0, NULL, 0);

-- S3: custom GST, two rates: 10,000 @18% + 5,000 @12% ; tax 900 + 900 + 300 + 300 ; total 17,400
INSERT INTO sales_transactions (upload_id, invoice_no, date, gst_no, party_name, place_of_supply, amount, total_amount, status, created_at, updated_at, sales_ledger, iPartyId, vchType, Remarks,
    sgst, cgst, igst, gst_mode, strYear, isWithItem, roundoff)
VALUES (CAST(@U AS varchar(255)), 'BAL/DEMO/S/0003', @D, '', N'Om Sai Hardware Stores', N'24', 15000.00, 17400.00, 'saved', SYSDATETIME(), SYSDATETIME(), NULL, @P, 'Sales', 'Demo sale, custom GST',
    1200.00, 1200.00, 0, 'custom', '2025-2026', 0, 0);
SET @T = SCOPE_IDENTITY();
INSERT INTO SalesCustomGst (transaction_id, gst_rate, taxable, ledger_name, amount, cgst_ledger_name, cgst_amount, sgst_ledger_name, sgst_amount, igst_ledger_name, igst_amount, created_at, updated_at) VALUES
 (@T, 18, 10000.00, 'Sales GST 18% Local', 10000.00, 'CGST', 900.00, 'SGST', 900.00, NULL, 0, GETDATE(), GETDATE()),
 (@T, 12, 5000.00, 'Sales GST 12% Local', 5000.00, 'CGST', 300.00, 'SGST', 300.00, NULL, 0, GETDATE(), GETDATE());

-- S4: MUST FAIL - the party does not exist in Tally
INSERT INTO sales_transactions (upload_id, invoice_no, date, party_name, amount, total_amount, status, created_at, updated_at, iPartyId, vchType, sgst, cgst, igst, sgst_ledger_name, cgst_ledger_name, gst_mode, sales_ledger_name, strYear, roundoff)
VALUES (CAST(@U AS varchar(255)), 'BAL/DEMO/S/0004', @D, N'Unknown Customer Demo', 1000.00, 1180.00, 'saved', SYSDATETIME(), SYSDATETIME(), @P, 'Sales', 90.00, 90.00, 0, 'SGST', 'CGST', 'standard', 'Sales GST 18% Local', '2025-2026', 0);

-- S5: MUST FAIL - the total does not add up (1,000 + 90 + 90 = 1,180, not 1,200)
INSERT INTO sales_transactions (upload_id, invoice_no, date, party_name, amount, total_amount, status, created_at, updated_at, iPartyId, vchType, sgst, cgst, igst, sgst_ledger_name, cgst_ledger_name, gst_mode, sales_ledger_name, strYear, roundoff)
VALUES (CAST(@U AS varchar(255)), 'BAL/DEMO/S/0005', @D, N'Patel Borewell Contractors', 1000.00, 1200.00, 'saved', SYSDATETIME(), SYSDATETIME(), @P, 'Sales', 90.00, 90.00, 0, 'SGST', 'CGST', 'standard', 'Sales GST 18% Local', '2025-2026', 0);

-- S6: round-off: 999.50 + 89.96 + 89.96 = 1,179.42 ; round-off +0.58 ; total 1,180.00
INSERT INTO sales_transactions (upload_id, invoice_no, date, party_name, amount, total_amount, status, created_at, updated_at, iPartyId, vchType, sgst, cgst, igst, sgst_ledger_name, cgst_ledger_name, gst_mode, sales_ledger_name, strYear, roundoff_ledger_name, roundoff)
VALUES (CAST(@U AS varchar(255)), 'BAL/DEMO/S/0006', @D, N'Aarav Agro Equipments', 999.50, 1180.00, 'saved', SYSDATETIME(), SYSDATETIME(), @P, 'Sales', 89.96, 89.96, 0, 'SGST', 'CGST', 'standard', 'Sales GST 18% Local', '2025-2026', 'Round Off', 0.58);

-- 2c. purchases (P2 and P3: same bill number and date from two suppliers - both must be created) ----
INSERT INTO bulk_purchase_uploads (iPartyId, file_name, file_path, total, pending, saved, synced, status, created_at, updated_at)
VALUES (@P, 'demo-purchase.xlsx', 'demo/demo-purchase.xlsx', 3, 0, 3, 0, 'completed', SYSDATETIME(), SYSDATETIME());
SET @U = SCOPE_IDENTITY();
INSERT INTO purchase_transactions (upload_id, invoice_no, date, party_name, amount, total_amount, status, created_at, updated_at, iPartyId, vchType, Remarks,
    sgst, cgst, igst, sgst_ledger_name, cgst_ledger_name, igst_ledger_name, gst_mode, purchase_ledger_name, strYear, isWithItem, roundoff) VALUES
 (@U, 'KPI/2526/0912', @D, N'Kaveri Pump Industries', 40000.00, 47200.00, 'saved', SYSDATETIME(), SYSDATETIME(), @P, 'Purchase', 'Demo purchase, interstate', 0, 0, 7200.00, NULL, NULL, 'IGST', 'standard', 'Purchase GST 18% Interstate', '2025-2026', 0, 0),
 (@U, 'INV-100', @D, N'Sabarmati Motors Pvt Ltd', 20000.00, 23600.00, 'saved', SYSDATETIME(), SYSDATETIME(), @P, 'Purchase', 'Demo purchase, same bill no. as next', 1800.00, 1800.00, 0, 'SGST', 'CGST', NULL, 'standard', 'Purchase GST 18% Local', '2025-2026', 0, 0),
 (@U, 'INV-100', @D, N'Deccan Valves & Fittings', 8000.00, 9440.00, 'saved', SYSDATETIME(), SYSDATETIME(), @P, 'Purchase', 'Demo purchase, same bill no. other supplier', 0, 0, 1440.00, NULL, NULL, 'IGST', 'standard', 'Purchase GST 18% Interstate', '2025-2026', 0, 0);

-- 2d. credit note (against S1) and debit note ---------------------------------------------------------
INSERT INTO bulk_credit_note_uploads (iPartyId, total, pending, saved, synced, status) VALUES (@P, 1, 0, 1, 0, 'completed');
SET @U = SCOPE_IDENTITY();
INSERT INTO credit_note_transactions (iPartyId, note_type, note_no, note_date, party_name, against_invoice, vch_type, remarks, taxable_amount, cgst, sgst, igst, total_amount, is_igst, upload_id, status, is_delete,
    created_at, updated_at, sgst_ledger_name, cgst_ledger_name, gst_mode, sales_ledger_name, strYear, isWithItem, roundoff)
VALUES (@P, 'Sales Return', 'BAL/DEMO/CN/0001', @D, N'Shivam Engineering Works', 'BAL/DEMO/S/0001', 'Credit Note', 'Demo return of goods', 2000.00, 180.00, 180.00, 0, 2360.00, 0, CAST(@U AS varchar(100)), 'saved', 0,
    GETDATE(), GETDATE(), 'SGST', 'CGST', 'standard', 'Sales GST 18% Local', '2025-2026', 0, 0);

INSERT INTO bulk_debit_note_uploads (iPartyId, total, pending, saved, synced, status) VALUES (@P, 1, 0, 1, 0, 'completed');
SET @U = SCOPE_IDENTITY();
INSERT INTO debit_note_transactions (iPartyId, note_type, note_no, note_date, party_name, vch_type, remarks, taxable_amount, cgst, sgst, igst, total_amount, is_igst, upload_id, status, is_delete,
    created_at, updated_at, sgst_ledger_name, cgst_ledger_name, gst_mode, purchase_ledger_name, strYear, isWithItem, roundoff)
VALUES (@P, 'Purchase Return', 'BAL/DEMO/DN/0001', @D, N'Sabarmati Motors Pvt Ltd', 'Debit Note', 'Demo purchase return', 3000.00, 270.00, 270.00, 0, 3540.00, 0, CAST(@U AS varchar(100)), 'saved', 0,
    GETDATE(), GETDATE(), 'SGST', 'CGST', 'standard', 'Purchase GST 18% Local', '2025-2026', 0, 0);

-- 2e. journal ----------------------------------------------------------------------------------------
INSERT INTO bulk_journal_uploads (iPartyId, total, saved, pending, synced, status) VALUES (@P, 1, 1, 0, 0, 'completed');
SET @U = SCOPE_IDENTITY();
INSERT INTO journal_transactions (iPartyId, upload_id, journal_no, date, narration, total_debit, total_credit, status, is_delete, created_at, updated_at)
VALUES (@P, @U, 'BAL/DEMO/JV/0001', @D, 'Demo depreciation entry', 5000.00, 5000.00, 'saved', 0, GETDATE(), GETDATE());
SET @T = SCOPE_IDENTITY();
INSERT INTO journal_transaction_items (transaction_id, ledger_name, dr_cr, debit, credit, narration, created_at, updated_at) VALUES
 (@T, 'Depreciation', 'Dr', 5000.00, 0, NULL, GETDATE(), GETDATE()),
 (@T, 'Furniture & Fixtures', 'Cr', 0, 5000.00, NULL, GETDATE(), GETDATE());

-- 2f. bank statement lines (B4 must fail: vch_type is not Payment, Receipt or Contra) ------------------
INSERT INTO bulk_bank_uploads (iPartyId, file_name, file_path, statement_date, total, pending, saved, synced, status, created_at, updated_at, bank_name)
VALUES (@P, 'demo-bank.xlsx', 'demo/demo-bank.xlsx', @D, 4, 0, 4, 0, 'completed', SYSDATETIME(), SYSDATETIME(), 'HDFC Bank');
SET @U = SCOPE_IDENTITY();
INSERT INTO bank_transactions (upload_id, iPartyId, txn_date, narration, ref_no, debit, credit, amount, ledger_name, status, created_at, updated_at, bank_name, txn_type, cheque_no, vch_type, strYear) VALUES
 (@U, @P, @D, N'Demo NEFT received', 'UTR-DEMO-1', 0, 25000.00, 25000.00, N'Krishna Irrigation Services', 'saved', SYSDATETIME(), SYSDATETIME(), 'HDFC Bank', 'Credit', NULL, 'Receipt', '2025-2026'),
 (@U, @P, @D, N'Demo electricity bill', 'UTR-DEMO-2', 4200.00, 0, 4200.00, N'Electricity Charges', 'saved', SYSDATETIME(), SYSDATETIME(), 'HDFC Bank', 'Debit', '000451', 'Payment', '2025-2026'),
 (@U, @P, @D, N'Demo cash deposit', 'UTR-DEMO-3', 0, 10000.00, 10000.00, N'Cash', 'saved', SYSDATETIME(), SYSDATETIME(), 'HDFC Bank', 'Credit', NULL, 'Contra', '2025-2026'),
 (@U, @P, @D, N'Demo odd type', 'UTR-DEMO-4', 0, 10.00, 10.00, N'Cash', 'saved', SYSDATETIME(), SYSDATETIME(), 'HDFC Bank', 'Credit', NULL, 'Transfer', '2025-2026');

COMMIT TRANSACTION;

SELECT id, name, guid, isStockManagement FROM users WHERE id = @P;
PRINT N'Demo client and demo portal entries added. Next: open the connector and follow TESTING.md.';
GO
