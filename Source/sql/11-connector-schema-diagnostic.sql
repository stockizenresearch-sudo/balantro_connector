/* =====================================================================================================
   Balantro Tally Connector 1.7.12 - schema warning diagnostic       READ ONLY (nothing is created or changed)

   The Connector reported tables / columns as missing (for example clients_data_entry_operators.*, YearMaster.*,
   GroupMaster.iGroupId). This script tells WHICH of these is true:
     A. the Connector is connected to another database / server than the Balantro database,
     B. the tables are in another schema than dbo,
     C. the tables exist but the Connector's SQL login (balantro_connector) may not read them
        (SQL Server hides tables a login cannot use from INFORMATION_SCHEMA - what 1.7.11 checked),
     D. the tables / columns really do not exist.
   Do NOT create tables or columns because of the warning before this script says D.

   PART 1: run it in SSMS logged in AS THE CONNECTOR'S LOGIN (balantro_connector), on the database the Connector uses
           (the Connector 1.7.12 shows "checked: database ... on server ... as login ..." in its message).
   PART 2: run it as an administrator (sa / sysadmin), with the Balantro database selected.
   ===================================================================================================== */
SET NOCOUNT ON;

-- ---------------- PART 1 (as balantro_connector) ----------------
SELECT DB_NAME() AS [database], @@SERVERNAME AS [server], SUSER_SNAME() AS [login], USER_NAME() AS [database user];

SELECT t.name AS [table],
       CASE WHEN OBJECT_ID(N'dbo.' + t.name, N'U') IS NOT NULL THEN 'visible' ELSE 'NOT VISIBLE (missing, other schema, or no permission)' END AS [as this login],
       HAS_PERMS_BY_NAME(N'dbo.' + t.name, 'OBJECT', 'SELECT') AS [may SELECT (1 = yes, NULL = not visible)]
FROM (VALUES (N'users'), (N'clients_data_entry_operators'), (N'YearMaster'), (N'GroupMaster'), (N'LedgerMaster'), (N'LedgerOpClBalance'),
             (N'VchHistory'), (N'StockItemMaster'), (N'DailyStock'), (N'ledgers'), (N'sales_transactions'), (N'purchase_transactions'),
             (N'credit_note_transactions'), (N'debit_note_transactions'), (N'journal_transactions'), (N'bank_transactions')) t(name)
ORDER BY t.name;
GO

-- ---------------- PART 2 (as administrator, Balantro database selected) ----------------
SELECT DB_NAME() AS [database], @@SERVERNAME AS [server];

-- B / D: where the tables really are (any schema) and whether the required columns exist
SELECT t.name AS [table], ISNULL(s.name, '(not in this database)') AS [schema],
       (SELECT COUNT(*) FROM sys.columns c WHERE c.object_id = o.object_id) AS [columns]
FROM (VALUES (N'users'), (N'clients_data_entry_operators'), (N'YearMaster'), (N'GroupMaster'), (N'LedgerMaster'), (N'LedgerOpClBalance'),
             (N'VchHistory'), (N'StockItemMaster'), (N'DailyStock')) t(name)
LEFT JOIN sys.objects o ON o.name = t.name AND o.type = 'U'
LEFT JOIN sys.schemas s ON s.schema_id = o.schema_id
ORDER BY t.name;

SELECT req.tbl AS [table], req.col AS [required column],
       CASE WHEN COL_LENGTH(N'dbo.' + req.tbl, req.col) IS NULL THEN 'MISSING in dbo' ELSE 'present' END AS [state]
FROM (VALUES (N'clients_data_entry_operators', N'client_id'), (N'clients_data_entry_operators', N'data_entry_operator_id'),
             (N'YearMaster', N'iYearId'), (N'YearMaster', N'strYear'), (N'YearMaster', N'isCurrentYear'), (N'YearMaster', N'iPartyId'),
             (N'YearMaster', N'decOpeninStockAmount'), (N'YearMaster', N'decClosingStockAmount'), (N'YearMaster', N'iVchAlterID'),
             (N'GroupMaster', N'iGroupId'), (N'GroupMaster', N'strGroupName'), (N'GroupMaster', N'iParentGroupId'), (N'GroupMaster', N'PartyGUID'),
             (N'GroupMaster', N'iPartyId'), (N'GroupMaster', N'IsRevenue'), (N'GroupMaster', N'IsReserved')) req(tbl, col)
ORDER BY req.tbl, req.col;

-- C: what the connector's login may do (database user balantro_connector; role balantro_connector_role from script 26)
IF DATABASE_PRINCIPAL_ID(N'balantro_connector') IS NULL
    SELECT 'The database user balantro_connector does not exist in this database: the Connector cannot be using this database with that login.' AS [note];
ELSE
BEGIN
    SELECT r.name AS [role of balantro_connector]
    FROM sys.database_role_members m JOIN sys.database_principals r ON r.principal_id = m.role_principal_id
    WHERE m.member_principal_id = DATABASE_PRINCIPAL_ID(N'balantro_connector');
    SELECT p.state_desc, p.permission_name, p.class_desc, CASE p.class_desc WHEN 'SCHEMA' THEN 'schema ' + SCHEMA_NAME(p.major_id) WHEN 'OBJECT_OR_COLUMN' THEN OBJECT_NAME(p.major_id) WHEN 'DATABASE' THEN 'database' ELSE p.class_desc END AS [on], pr.name AS [granted to]
    FROM sys.database_permissions p JOIN sys.database_principals pr ON pr.principal_id = p.grantee_principal_id
    WHERE pr.name IN (N'balantro_connector', N'balantro_connector_role') AND p.permission_name = 'SELECT'
    ORDER BY pr.name, [on];
END
GO

/* ---------------- WHAT TO DO ----------------
   A (PART 1 shows another database / server): fix the connection of that PC (Connector 1.7.11+: the CONNECTOR_DB_* values on the
     web server, or Database settings as administrator). No SQL change.
   B (PART 2 shows another schema): tell support - the Connector uses dbo. Do not move tables without a plan.
   C (PART 2: tables present in dbo, PART 1: NOT VISIBLE / may SELECT = NULL or 0): the login lacks SELECT. Re-run
     26-dedicated-sql-logins-TEMPLATE.sql (reviewed), or as administrator:
         GRANT SELECT ON SCHEMA::dbo TO balantro_connector_role;   -- the grant script 26 makes
     then click Test database in the Connector.
   D (PART 2: MISSING in dbo): this is not the database the Connector was made for, or a migration was not run. Do not create the
     columns by hand; send the PART 2 output to support.
*/
