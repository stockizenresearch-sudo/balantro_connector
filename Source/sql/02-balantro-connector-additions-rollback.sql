/* Balantro Tally Connector - 02-balantro-connector-additions-rollback.sql
   Removes what 01-balantro-connector-additions.sql added. The push result columns are dropped only if they are empty (no push has been recorded);
   otherwise this script stops so no push history is lost. Review before running. */
USE [Balantro];
GO
IF OBJECT_ID(N'dbo.VchHistory') IS NOT NULL AND EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_VchHistory_Party_Guid' AND object_id = OBJECT_ID(N'dbo.VchHistory')) DROP INDEX IX_VchHistory_Party_Guid ON dbo.VchHistory;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_VchHistory_Party_Year_Ledger' AND object_id = OBJECT_ID(N'dbo.VchHistory')) DROP INDEX IX_VchHistory_Party_Year_Ledger ON dbo.VchHistory;
IF OBJECT_ID(N'dbo.TallyConnectorRunItem') IS NOT NULL DROP TABLE dbo.TallyConnectorRunItem;
IF OBJECT_ID(N'dbo.TallyConnectorRun') IS NOT NULL DROP TABLE dbo.TallyConnectorRun;
GO
IF COL_LENGTH('dbo.sales_transactions', 'push_attempts') IS NOT NULL
BEGIN
    IF EXISTS (SELECT 1 FROM dbo.sales_transactions WHERE push_attempts IS NOT NULL)
        RAISERROR(N'dbo.sales_transactions has push results; its columns are kept.', 10, 1);
    ELSE
        ALTER TABLE dbo.sales_transactions DROP COLUMN push_attempts;
END
GO
IF COL_LENGTH('dbo.purchase_transactions', 'push_attempts') IS NOT NULL
BEGIN
    IF EXISTS (SELECT 1 FROM dbo.purchase_transactions WHERE push_attempts IS NOT NULL)
        RAISERROR(N'dbo.purchase_transactions has push results; its columns are kept.', 10, 1);
    ELSE
        ALTER TABLE dbo.purchase_transactions DROP COLUMN push_attempts;
END
GO
IF COL_LENGTH('dbo.credit_note_transactions', 'push_attempts') IS NOT NULL
BEGIN
    IF EXISTS (SELECT 1 FROM dbo.credit_note_transactions WHERE push_attempts IS NOT NULL)
        RAISERROR(N'dbo.credit_note_transactions has push results; its columns are kept.', 10, 1);
    ELSE
        ALTER TABLE dbo.credit_note_transactions DROP COLUMN push_attempts;
END
GO
IF COL_LENGTH('dbo.debit_note_transactions', 'push_attempts') IS NOT NULL
BEGIN
    IF EXISTS (SELECT 1 FROM dbo.debit_note_transactions WHERE push_attempts IS NOT NULL)
        RAISERROR(N'dbo.debit_note_transactions has push results; its columns are kept.', 10, 1);
    ELSE
        ALTER TABLE dbo.debit_note_transactions DROP COLUMN push_attempts;
END
GO
IF COL_LENGTH('dbo.journal_transactions', 'push_attempts') IS NOT NULL
BEGIN
    IF EXISTS (SELECT 1 FROM dbo.journal_transactions WHERE push_attempts IS NOT NULL)
        RAISERROR(N'dbo.journal_transactions has push results; its columns are kept.', 10, 1);
    ELSE
        ALTER TABLE dbo.journal_transactions DROP COLUMN push_attempts;
END
GO
IF COL_LENGTH('dbo.bank_transactions', 'push_attempts') IS NOT NULL
BEGIN
    IF EXISTS (SELECT 1 FROM dbo.bank_transactions WHERE push_attempts IS NOT NULL)
        RAISERROR(N'dbo.bank_transactions has push results; its columns are kept.', 10, 1);
    ELSE
        ALTER TABLE dbo.bank_transactions DROP COLUMN push_attempts;
END
GO
IF COL_LENGTH('dbo.ledgers', 'push_attempts') IS NOT NULL
BEGIN
    IF EXISTS (SELECT 1 FROM dbo.ledgers WHERE push_attempts IS NOT NULL)
        RAISERROR(N'dbo.ledgers has push results; its columns are kept.', 10, 1);
    ELSE
        ALTER TABLE dbo.ledgers DROP COLUMN push_attempts;
END
GO
PRINT N'Rollback finished. The other push columns (tally_guid ... pushed_on) are kept when they hold results; drop them by hand only if no longer needed.';
GO
