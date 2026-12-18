/* =====================================================================================================
   Balantro Tally Connector 1.5.2
   10-clear-data-log.sql - creates or repairs dbo.ClearDataLog, the audit table of both deletions
   ("Delete Financial Year Data" and "Full Data Delete"). The original connector's stored procedures
   usp_ClearPartyYearData / usp_ClearPartyAllData write the same table.

   Run it on the database the connector uses: the name is on tab 1 of the connector, the Initial Catalog of
   its connection string. Select that database in SSMS first; this script has no USE statement on purpose.
   Take a backup first.

   What it does (it only adds; it never drops, empties or changes existing rows):
     1. lists every table named ClearDataLog in this database, in any schema and in any letter case;
     2. stops with an error, changing nothing, if one exists under another schema or with a different case
        (the connector writes dbo.ClearDataLog - check with your DBA which one is right; this script does
        not create a second one);
     3. if dbo.ClearDataLog is missing, creates it exactly as in the Balantro schema script
        (script_schema_balantro.sql, 02-11-2026), with the same defaults;
     4. if it exists, adds any of those columns that are missing (as NULL columns, so no existing row changes);
     5. adds an index on (iPartyId, iLogId) if missing;
     6. shows the result and whether the current login may INSERT into it.
   Everything in steps 3-5 is one transaction: an error rolls all of it back.
   There is no rollback script: dropping the table would delete the audit history.
   ===================================================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;

PRINT 'Database: ' + DB_NAME();

-- 1. every table called ClearDataLog (any schema, any case)
SELECT s.name AS schema_name, t.name AS table_name, t.create_date
FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
WHERE LOWER(t.name) = N'cleardatalog';

-- 2. one under another schema or in another case: stop
IF OBJECT_ID(N'dbo.ClearDataLog', N'U') IS NULL
   AND EXISTS (SELECT 1 FROM sys.tables t WHERE LOWER(t.name) = N'cleardatalog')
BEGIN
    RAISERROR('A table named like ClearDataLog exists, but not as dbo.ClearDataLog (see the list above). Nothing was changed. Check which one is in use before creating another.', 16, 1);
    RETURN;
END

BEGIN TRANSACTION;

-- 3. create (same definition as the Balantro schema)
IF OBJECT_ID(N'dbo.ClearDataLog', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ClearDataLog (
        iLogId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_ClearDataLog PRIMARY KEY CLUSTERED,
        iPartyId int NOT NULL,
        iYearId int NOT NULL,
        iDailyStockDeleted int NULL CONSTRAINT DF_ClearDataLog_iDailyStockDeleted DEFAULT ((0)),
        iVchHistoryDeleted int NULL CONSTRAINT DF_ClearDataLog_iVchHistoryDeleted DEFAULT ((0)),
        iLedgerOpClBalanceDeleted int NULL CONSTRAINT DF_ClearDataLog_iLedgerOpClBalanceDeleted DEFAULT ((0)),
        iYearMasterDeleted int NULL CONSTRAINT DF_ClearDataLog_iYearMasterDeleted DEFAULT ((0)),
        iDeletedBy int NULL,
        dtDeletedOn datetime NOT NULL CONSTRAINT DF_ClearDataLog_dtDeletedOn DEFAULT (getdate()),
        strIPAddress varchar(50) NULL,
        strRemarks varchar(1000) NULL
    );
    PRINT 'Created dbo.ClearDataLog.';
END
ELSE
BEGIN
    -- 4. repair: add missing columns only (NULL, so existing rows stay as they are)
    IF COL_LENGTH('dbo.ClearDataLog', 'iPartyId') IS NULL ALTER TABLE dbo.ClearDataLog ADD iPartyId int NULL;
    IF COL_LENGTH('dbo.ClearDataLog', 'iYearId') IS NULL ALTER TABLE dbo.ClearDataLog ADD iYearId int NULL;
    IF COL_LENGTH('dbo.ClearDataLog', 'iDailyStockDeleted') IS NULL ALTER TABLE dbo.ClearDataLog ADD iDailyStockDeleted int NULL CONSTRAINT DF_ClearDataLog_iDailyStockDeleted DEFAULT ((0));
    IF COL_LENGTH('dbo.ClearDataLog', 'iVchHistoryDeleted') IS NULL ALTER TABLE dbo.ClearDataLog ADD iVchHistoryDeleted int NULL CONSTRAINT DF_ClearDataLog_iVchHistoryDeleted DEFAULT ((0));
    IF COL_LENGTH('dbo.ClearDataLog', 'iLedgerOpClBalanceDeleted') IS NULL ALTER TABLE dbo.ClearDataLog ADD iLedgerOpClBalanceDeleted int NULL CONSTRAINT DF_ClearDataLog_iLedgerOpClBalanceDeleted DEFAULT ((0));
    IF COL_LENGTH('dbo.ClearDataLog', 'iYearMasterDeleted') IS NULL ALTER TABLE dbo.ClearDataLog ADD iYearMasterDeleted int NULL CONSTRAINT DF_ClearDataLog_iYearMasterDeleted DEFAULT ((0));
    IF COL_LENGTH('dbo.ClearDataLog', 'iDeletedBy') IS NULL ALTER TABLE dbo.ClearDataLog ADD iDeletedBy int NULL;
    IF COL_LENGTH('dbo.ClearDataLog', 'dtDeletedOn') IS NULL ALTER TABLE dbo.ClearDataLog ADD dtDeletedOn datetime NULL CONSTRAINT DF_ClearDataLog_dtDeletedOn DEFAULT (getdate());
    IF COL_LENGTH('dbo.ClearDataLog', 'strIPAddress') IS NULL ALTER TABLE dbo.ClearDataLog ADD strIPAddress varchar(50) NULL;
    IF COL_LENGTH('dbo.ClearDataLog', 'strRemarks') IS NULL ALTER TABLE dbo.ClearDataLog ADD strRemarks varchar(1000) NULL;
    IF COL_LENGTH('dbo.ClearDataLog', 'iLogId') IS NULL
        THROW 53001, 'dbo.ClearDataLog has no iLogId column, so it is not the Balantro audit table. Everything this script did was rolled back. Ask your DBA.', 1;
    PRINT 'dbo.ClearDataLog exists; missing columns (if any) were added.';
END

COMMIT TRANSACTION;
GO

-- 5. index for the connector's and the check scripts' look-ups by client
IF OBJECT_ID(N'dbo.ClearDataLog', N'U') IS NOT NULL
   AND COL_LENGTH('dbo.ClearDataLog', 'iLogId') IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ClearDataLog_Party' AND object_id = OBJECT_ID(N'dbo.ClearDataLog'))
    CREATE INDEX IX_ClearDataLog_Party ON dbo.ClearDataLog (iPartyId, iLogId DESC);
GO

-- 6. result: the columns, and whether the CURRENT login may write it. Run this part again while logged in
--    with the connector's SQL login (or check its permissions): the connector needs SELECT and INSERT.
SELECT c.name AS column_name, ty.name AS type_name, c.max_length, c.is_nullable
FROM sys.columns c JOIN sys.types ty ON ty.user_type_id = c.user_type_id
WHERE c.object_id = OBJECT_ID(N'dbo.ClearDataLog') ORDER BY c.column_id;
SELECT HAS_PERMS_BY_NAME(N'dbo.ClearDataLog', 'OBJECT', 'SELECT') AS can_select,
       HAS_PERMS_BY_NAME(N'dbo.ClearDataLog', 'OBJECT', 'INSERT') AS can_insert,
       SUSER_SNAME() AS login_name, USER_NAME() AS database_user;
-- If the connector's login cannot insert (replace <connector_user> with its database user):
--   GRANT SELECT, INSERT ON dbo.ClearDataLog TO [<connector_user>];
