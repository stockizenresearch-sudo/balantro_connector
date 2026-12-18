/*
  CONTROLLED ONE-ROW RECOVERY. DBA ONLY.
  First run 13-diagnose-stuck-delete-run.sql and verify the candidate is the
  cancelled Full Data Delete preview from 09-Dec-2026, not an active operation.
  Set @RunId to that exact id. Leave @Apply = 0 for a dry run.
  This script never deletes financial data; it only closes the selected run-log row.
*/
SET NOCOUNT ON;
DECLARE @PartyId int = 20273;
DECLARE @RunId bigint = NULL; -- REQUIRED: enter the exact confirmed run id
DECLARE @Apply bit = 0;       -- change to 1 only after verifying the selected row
DECLARE @Note nvarchar(1000) = N'DBA recovery: confirmed cancelled Full Data Delete preview; AddRunItem failed on kind nvarchar(50), no financial data was deleted.';

SELECT id, iPartyId, action, started_on, ended_on, status, summary, machine, windows_user, api_user_email
FROM dbo.TallyConnectorRun
WHERE id = @RunId AND iPartyId = @PartyId;

IF @RunId IS NULL
BEGIN
    PRINT N'DRY RUN ONLY: set @RunId to the exact verified row id. No change made.';
    RETURN;
END;

IF @Apply = 0
BEGIN
    PRINT N'DRY RUN ONLY: @Apply = 0. No change made.';
    RETURN;
END;

BEGIN TRANSACTION;
UPDATE dbo.TallyConnectorRun
SET status = N'Cancelled',
    ended_on = SYSDATETIME(),
    summary = CASE WHEN NULLIF(summary, N'') IS NULL THEN @Note ELSE summary + N' | ' + @Note END
WHERE id = @RunId
  AND iPartyId = @PartyId
  AND status = N'Running'
  AND action LIKE N'Full Data Delete (all years)%';

IF @@ROWCOUNT <> 1
BEGIN
    ROLLBACK TRANSACTION;
    THROW 51090, 'Recovery refused: exact row was not a Running Full Data Delete for client 20273. No change made.', 1;
END;

COMMIT TRANSACTION;
SELECT id, iPartyId, action, started_on, ended_on, status, summary
FROM dbo.TallyConnectorRun
WHERE id = @RunId;
