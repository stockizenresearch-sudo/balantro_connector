/* =====================================================================================================
   Balantro Tally Connector
   01-balantro-connector-additions.sql

   For the Balantro database (the connector uses it directly; no other database is created).
   OPTIONAL but recommended: pull and push work without it; it adds the Failed status with its reason,
   the duplicate guard for re-sent entries, the database run log and two indexes.
   Take a full backup first and run it outside working hours.

   What it does (only adds; it never changes or deletes data):
     - push result columns on the 6 portal transaction tables and on ledgers (each only if missing;
       the same columns as 02-tally-sync-changes.sql, plus push_attempts)
     - the run log tables TallyConnectorRun and TallyConnectorRunItem
     - two indexes on VchHistory (the connector replaces vouchers by GUID and recalculates running
       balances per ledger and year; without them each step reads the whole table)
   Note for the website: a push that Tally does not confirm now sets status = 'Failed' (with the reason in
   sync_error). Screens that list 'saved' / 'Synced' entries should also show 'Failed'.
   Undo: 02-balantro-connector-additions-rollback.sql.
   ===================================================================================================== */
USE [Balantro];
GO
SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF COL_LENGTH('dbo.sales_transactions', 'tally_guid') IS NULL ALTER TABLE dbo.sales_transactions ADD tally_guid varchar(100) NULL;
IF COL_LENGTH('dbo.sales_transactions', 'tally_master_id') IS NULL ALTER TABLE dbo.sales_transactions ADD tally_master_id bigint NULL;
IF COL_LENGTH('dbo.sales_transactions', 'tally_vch_no') IS NULL ALTER TABLE dbo.sales_transactions ADD tally_vch_no nvarchar(100) NULL;
IF COL_LENGTH('dbo.sales_transactions', 'sync_error') IS NULL ALTER TABLE dbo.sales_transactions ADD sync_error nvarchar(max) NULL;
IF COL_LENGTH('dbo.sales_transactions', 'pushed_on') IS NULL ALTER TABLE dbo.sales_transactions ADD pushed_on datetime2(0) NULL;
IF COL_LENGTH('dbo.sales_transactions', 'push_attempts') IS NULL ALTER TABLE dbo.sales_transactions ADD push_attempts int NULL;
IF COL_LENGTH('dbo.purchase_transactions', 'tally_guid') IS NULL ALTER TABLE dbo.purchase_transactions ADD tally_guid varchar(100) NULL;
IF COL_LENGTH('dbo.purchase_transactions', 'tally_master_id') IS NULL ALTER TABLE dbo.purchase_transactions ADD tally_master_id bigint NULL;
IF COL_LENGTH('dbo.purchase_transactions', 'tally_vch_no') IS NULL ALTER TABLE dbo.purchase_transactions ADD tally_vch_no nvarchar(100) NULL;
IF COL_LENGTH('dbo.purchase_transactions', 'sync_error') IS NULL ALTER TABLE dbo.purchase_transactions ADD sync_error nvarchar(max) NULL;
IF COL_LENGTH('dbo.purchase_transactions', 'pushed_on') IS NULL ALTER TABLE dbo.purchase_transactions ADD pushed_on datetime2(0) NULL;
IF COL_LENGTH('dbo.purchase_transactions', 'push_attempts') IS NULL ALTER TABLE dbo.purchase_transactions ADD push_attempts int NULL;
IF COL_LENGTH('dbo.credit_note_transactions', 'tally_guid') IS NULL ALTER TABLE dbo.credit_note_transactions ADD tally_guid varchar(100) NULL;
IF COL_LENGTH('dbo.credit_note_transactions', 'tally_master_id') IS NULL ALTER TABLE dbo.credit_note_transactions ADD tally_master_id bigint NULL;
IF COL_LENGTH('dbo.credit_note_transactions', 'tally_vch_no') IS NULL ALTER TABLE dbo.credit_note_transactions ADD tally_vch_no nvarchar(100) NULL;
IF COL_LENGTH('dbo.credit_note_transactions', 'sync_error') IS NULL ALTER TABLE dbo.credit_note_transactions ADD sync_error nvarchar(max) NULL;
IF COL_LENGTH('dbo.credit_note_transactions', 'pushed_on') IS NULL ALTER TABLE dbo.credit_note_transactions ADD pushed_on datetime2(0) NULL;
IF COL_LENGTH('dbo.credit_note_transactions', 'push_attempts') IS NULL ALTER TABLE dbo.credit_note_transactions ADD push_attempts int NULL;
IF COL_LENGTH('dbo.debit_note_transactions', 'tally_guid') IS NULL ALTER TABLE dbo.debit_note_transactions ADD tally_guid varchar(100) NULL;
IF COL_LENGTH('dbo.debit_note_transactions', 'tally_master_id') IS NULL ALTER TABLE dbo.debit_note_transactions ADD tally_master_id bigint NULL;
IF COL_LENGTH('dbo.debit_note_transactions', 'tally_vch_no') IS NULL ALTER TABLE dbo.debit_note_transactions ADD tally_vch_no nvarchar(100) NULL;
IF COL_LENGTH('dbo.debit_note_transactions', 'sync_error') IS NULL ALTER TABLE dbo.debit_note_transactions ADD sync_error nvarchar(max) NULL;
IF COL_LENGTH('dbo.debit_note_transactions', 'pushed_on') IS NULL ALTER TABLE dbo.debit_note_transactions ADD pushed_on datetime2(0) NULL;
IF COL_LENGTH('dbo.debit_note_transactions', 'push_attempts') IS NULL ALTER TABLE dbo.debit_note_transactions ADD push_attempts int NULL;
IF COL_LENGTH('dbo.journal_transactions', 'tally_guid') IS NULL ALTER TABLE dbo.journal_transactions ADD tally_guid varchar(100) NULL;
IF COL_LENGTH('dbo.journal_transactions', 'tally_master_id') IS NULL ALTER TABLE dbo.journal_transactions ADD tally_master_id bigint NULL;
IF COL_LENGTH('dbo.journal_transactions', 'tally_vch_no') IS NULL ALTER TABLE dbo.journal_transactions ADD tally_vch_no nvarchar(100) NULL;
IF COL_LENGTH('dbo.journal_transactions', 'sync_error') IS NULL ALTER TABLE dbo.journal_transactions ADD sync_error nvarchar(max) NULL;
IF COL_LENGTH('dbo.journal_transactions', 'pushed_on') IS NULL ALTER TABLE dbo.journal_transactions ADD pushed_on datetime2(0) NULL;
IF COL_LENGTH('dbo.journal_transactions', 'push_attempts') IS NULL ALTER TABLE dbo.journal_transactions ADD push_attempts int NULL;
IF COL_LENGTH('dbo.bank_transactions', 'tally_guid') IS NULL ALTER TABLE dbo.bank_transactions ADD tally_guid varchar(100) NULL;
IF COL_LENGTH('dbo.bank_transactions', 'tally_master_id') IS NULL ALTER TABLE dbo.bank_transactions ADD tally_master_id bigint NULL;
IF COL_LENGTH('dbo.bank_transactions', 'tally_vch_no') IS NULL ALTER TABLE dbo.bank_transactions ADD tally_vch_no nvarchar(100) NULL;
IF COL_LENGTH('dbo.bank_transactions', 'sync_error') IS NULL ALTER TABLE dbo.bank_transactions ADD sync_error nvarchar(max) NULL;
IF COL_LENGTH('dbo.bank_transactions', 'pushed_on') IS NULL ALTER TABLE dbo.bank_transactions ADD pushed_on datetime2(0) NULL;
IF COL_LENGTH('dbo.bank_transactions', 'push_attempts') IS NULL ALTER TABLE dbo.bank_transactions ADD push_attempts int NULL;
IF COL_LENGTH('dbo.ledgers', 'tally_guid') IS NULL ALTER TABLE dbo.ledgers ADD tally_guid varchar(100) NULL;
IF COL_LENGTH('dbo.ledgers', 'tally_master_id') IS NULL ALTER TABLE dbo.ledgers ADD tally_master_id bigint NULL;
IF COL_LENGTH('dbo.ledgers', 'sync_error') IS NULL ALTER TABLE dbo.ledgers ADD sync_error nvarchar(max) NULL;
IF COL_LENGTH('dbo.ledgers', 'pushed_on') IS NULL ALTER TABLE dbo.ledgers ADD pushed_on datetime2(0) NULL;
IF COL_LENGTH('dbo.ledgers', 'push_attempts') IS NULL ALTER TABLE dbo.ledgers ADD push_attempts int NULL;

IF OBJECT_ID(N'dbo.TallyConnectorRun') IS NULL
    CREATE TABLE dbo.TallyConnectorRun (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_TallyConnectorRun PRIMARY KEY,
        iPartyId int NOT NULL, action nvarchar(200) NOT NULL, detail nvarchar(500) NULL,
        started_on datetime2(0) NOT NULL, ended_on datetime2(0) NULL, status nvarchar(20) NOT NULL,
        summary nvarchar(max) NULL, machine nvarchar(100) NULL, windows_user nvarchar(100) NULL,
        api_user_id bigint NULL, api_user_email nvarchar(255) NULL);
IF OBJECT_ID(N'dbo.TallyConnectorRunItem') IS NULL
    CREATE TABLE dbo.TallyConnectorRunItem (
        id bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_TallyConnectorRunItem PRIMARY KEY,
        run_id bigint NOT NULL, kind nvarchar(50) NULL, item_key nvarchar(300) NULL, status nvarchar(30) NULL,
        message nvarchar(max) NULL, created_on datetime2(0) NOT NULL);
IF OBJECT_ID(N'dbo.TallyConnectorRun') IS NOT NULL AND COL_LENGTH('dbo.TallyConnectorRun', 'api_user_id') IS NULL
    ALTER TABLE dbo.TallyConnectorRun ADD api_user_id bigint NULL, api_user_email nvarchar(255) NULL;
COMMIT TRANSACTION;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_TallyConnectorRun_Party' AND object_id = OBJECT_ID(N'dbo.TallyConnectorRun'))
    CREATE INDEX IX_TallyConnectorRun_Party ON dbo.TallyConnectorRun (iPartyId, id DESC);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_TallyConnectorRunItem_Run' AND object_id = OBJECT_ID(N'dbo.TallyConnectorRunItem'))
    CREATE INDEX IX_TallyConnectorRunItem_Run ON dbo.TallyConnectorRunItem (run_id);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_VchHistory_Party_Guid' AND object_id = OBJECT_ID(N'dbo.VchHistory'))
    CREATE INDEX IX_VchHistory_Party_Guid ON dbo.VchHistory (iPartyId, strGUID);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_VchHistory_Party_Year_Ledger' AND object_id = OBJECT_ID(N'dbo.VchHistory'))
    CREATE INDEX IX_VchHistory_Party_Year_Ledger ON dbo.VchHistory (iPartyId, iYearId, iLedgerId) INCLUDE (strVchDate, DRAmount, CRAmount);
GO
PRINT N'Done. The connector''s "Test database" button should now report no missing columns.';
GO
