/* =====================================================================================================
   Balantro Tally Connector 1.4.1
   06-failed-back-to-saved.sql   (run once, optional)

   Connector 1.4.0 set status = 'Failed' when Tally refused an entry. From 1.4.1 a refused entry keeps
   status = 'saved' (it stays in the portal's Transaction Management list, can be viewed and edited there,
   and the next Push sends it again); the reason stays in sync_error.

   This script puts entries that 1.4.0 marked 'Failed' back to 'saved'. It changes only the status column of
   those rows; sync_error (the reason), Synced entries and all other data are not touched. Safe to run again.
   Take a backup first. If your database is not called Balantro, change the USE line.
   ===================================================================================================== */
USE [Balantro];
GO
SET XACT_ABORT ON;
BEGIN TRANSACTION;

DECLARE @t sysname, @sql nvarchar(max);
DECLARE c CURSOR LOCAL FAST_FORWARD FOR
    SELECT name FROM (VALUES (N'sales_transactions'), (N'purchase_transactions'), (N'credit_note_transactions'),
                             (N'debit_note_transactions'), (N'journal_transactions'), (N'bank_transactions')) v(name)
    WHERE OBJECT_ID(N'dbo.' + name) IS NOT NULL;
OPEN c;
FETCH NEXT FROM c INTO @t;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @sql = N'UPDATE dbo.' + QUOTENAME(@t) + N' SET status = ''saved'' WHERE status = ''Failed''; ' +
               N'PRINT ''' + @t + N': '' + CAST(@@ROWCOUNT AS nvarchar(20)) + '' entr(y/ies) back to saved'';';
    EXEC sys.sp_executesql @sql;
    FETCH NEXT FROM c INTO @t;
END
CLOSE c; DEALLOCATE c;

COMMIT TRANSACTION;
GO
PRINT N'Done. Refused entries are back in the TM list; their reason is still in sync_error (connector tab 4).';
GO
