/* Undo balantro-sales-invoice.sql. WARNING: deletes the discount %, other charges and stored GST customer details. */
SET NOCOUNT ON;
IF OBJECT_ID(N'dbo.gst_customer_details') IS NOT NULL DROP TABLE dbo.gst_customer_details;
GO
IF OBJECT_ID(N'dbo.sales_transaction_charges') IS NOT NULL DROP TABLE dbo.sales_transaction_charges;
GO
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_LedgerMaster_Party_GSTNo' AND object_id = OBJECT_ID(N'dbo.LedgerMaster'))
    DROP INDEX IX_LedgerMaster_Party_GSTNo ON dbo.LedgerMaster;
GO
DECLARE @c sysname;
SELECT @c = d.name FROM sys.default_constraints d JOIN sys.columns c ON c.default_object_id = d.object_id
 WHERE d.parent_object_id = OBJECT_ID(N'dbo.sales_transactions') AND c.name = N'other_charges';
IF @c IS NOT NULL EXEC (N'ALTER TABLE dbo.sales_transactions DROP CONSTRAINT [' + @c + N']');
IF COL_LENGTH(N'dbo.sales_transactions', N'other_charges') IS NOT NULL ALTER TABLE dbo.sales_transactions DROP COLUMN other_charges;
IF COL_LENGTH(N'dbo.sales_transactions', N'created_by') IS NOT NULL ALTER TABLE dbo.sales_transactions DROP COLUMN created_by;
IF COL_LENGTH(N'dbo.sales_transaction_items', N'discount_percent') IS NOT NULL ALTER TABLE dbo.sales_transaction_items DROP COLUMN discount_percent;
GO
