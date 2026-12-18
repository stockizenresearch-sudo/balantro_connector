/* =====================================================================================================
   Balantro - Sales Invoice (Client Login) + FM manual invoice: Discount, Other Charges, GST customer details
   balantro-sales-invoice.sql
   - Adds 3 columns and 2 tables. Nothing is deleted or changed in existing rows.
   - Safe to run again (each change is made only when it is not there yet).
   - Run it in SSMS on the Balantro database, after a backup. Undo: balantro-sales-invoice-rollback.sql
   - Same as the Laravel migration 2026_11_05_000001_add_sales_invoice_extras.php (use one of the two).
   ===================================================================================================== */
SET NOCOUNT ON;
IF DB_NAME() IN (N'master', N'model', N'msdb', N'tempdb')
BEGIN
    RAISERROR(N'Select the Balantro database first (USE [Balantro]) - stopped, nothing was changed.', 16, 1);
    SET NOEXEC ON;
END
GO

-- discount % of an item line (the line amount is already after the discount)
IF COL_LENGTH(N'dbo.sales_transaction_items', N'discount_percent') IS NULL
    ALTER TABLE dbo.sales_transaction_items ADD discount_percent DECIMAL(9, 4) NULL;
GO
-- total of the other charges of the invoice (for lists; the lines are in sales_transaction_charges)
IF COL_LENGTH(N'dbo.sales_transactions', N'other_charges') IS NULL
    ALTER TABLE dbo.sales_transactions ADD other_charges DECIMAL(18, 2) NULL;
GO
-- user who created the invoice (client or staff)
IF COL_LENGTH(N'dbo.sales_transactions', N'created_by') IS NULL
    ALTER TABLE dbo.sales_transactions ADD created_by BIGINT NULL;
GO

-- other charges (Freight, Packing ...): one row per charge, sent to Tally as a ledger line with its GST
IF OBJECT_ID(N'dbo.sales_transaction_charges') IS NULL
BEGIN
    CREATE TABLE dbo.sales_transaction_charges (
        id             BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        transaction_id BIGINT         NOT NULL,
        iPartyId       BIGINT         NULL,
        ledger_id      BIGINT         NULL,
        ledger_name    NVARCHAR(255)  NOT NULL,
        gst_rate       DECIMAL(9, 4)  NOT NULL DEFAULT 0,
        amount         DECIMAL(18, 2) NOT NULL DEFAULT 0,
        cgst           DECIMAL(18, 2) NOT NULL DEFAULT 0,
        sgst           DECIMAL(18, 2) NOT NULL DEFAULT 0,
        igst           DECIMAL(18, 2) NOT NULL DEFAULT 0,
        created_at     DATETIME2(0)   NULL,
        updated_at     DATETIME2(0)   NULL
    );
    CREATE NONCLUSTERED INDEX IX_sales_transaction_charges_transaction ON dbo.sales_transaction_charges (transaction_id);
END
GO

-- customer details found by GST number: kept so the (paid) GST API is called only once per GSTIN
IF OBJECT_ID(N'dbo.gst_customer_details') IS NULL
BEGIN
    CREATE TABLE dbo.gst_customer_details (
        id            BIGINT IDENTITY(1,1) NOT NULL PRIMARY KEY,
        gstin         VARCHAR(15)    NOT NULL,
        legal_name    NVARCHAR(255)  NULL,
        trade_name    NVARCHAR(255)  NULL,
        address       NVARCHAR(500)  NULL,
        city          NVARCHAR(100)  NULL,
        pincode       VARCHAR(10)    NULL,
        state         NVARCHAR(100)  NULL,
        state_code    VARCHAR(2)     NULL,
        gst_status    NVARCHAR(50)   NULL,
        source        VARCHAR(30)    NOT NULL DEFAULT 'api',
        lookup_status VARCHAR(20)    NOT NULL DEFAULT 'found',
        api_calls     INT            NOT NULL DEFAULT 0,
        use_count     INT            NOT NULL DEFAULT 0,
        raw           NVARCHAR(MAX)  NULL,
        fetched_at    DATETIME2(0)   NULL,
        last_used_at  DATETIME2(0)   NULL,
        created_at    DATETIME2(0)   NULL,
        updated_at    DATETIME2(0)   NULL,
        CONSTRAINT UQ_gst_customer_details_gstin UNIQUE (gstin)
    );
END
GO

-- faster customer search by GST number in the client's own ledgers
IF OBJECT_ID(N'dbo.LedgerMaster') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_LedgerMaster_Party_GSTNo' AND object_id = OBJECT_ID(N'dbo.LedgerMaster'))
   AND COLUMNPROPERTY(OBJECT_ID(N'dbo.LedgerMaster'), N'GSTNo', 'Precision') BETWEEN 1 AND 450
    CREATE NONCLUSTERED INDEX IX_LedgerMaster_Party_GSTNo ON dbo.LedgerMaster (iPartyId, GSTNo);
GO

PRINT N'Done: sales invoice columns and tables are in place.';
GO
SET NOEXEC OFF;
GO
