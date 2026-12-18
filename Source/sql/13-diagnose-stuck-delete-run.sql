/*
  READ-ONLY diagnostic for the stuck Delete blocker.
  Run in the Balantro database. This does not change any data.
*/
SET NOCOUNT ON;
DECLARE @PartyId int = 20273;

SELECT TOP (30)
    id,
    iPartyId,
    action,
    detail,
    started_on,
    ended_on,
    status,
    summary,
    machine,
    windows_user,
    api_user_id,
    api_user_email,
    DATEDIFF(MINUTE, started_on, SYSDATETIME()) AS age_minutes
FROM dbo.TallyConnectorRun
WHERE iPartyId = @PartyId
ORDER BY id DESC;

/* Show the exact run-item rows for any currently Running candidate. */
SELECT
    r.id AS run_id,
    r.action,
    r.started_on,
    r.status AS run_status,
    i.id AS item_id,
    i.kind,
    i.item_key,
    i.status AS item_status,
    i.message,
    i.created_on
FROM dbo.TallyConnectorRun AS r
LEFT JOIN dbo.TallyConnectorRunItem AS i ON i.run_id = r.id
WHERE r.iPartyId = @PartyId
  AND r.status = N'Running'
ORDER BY r.started_on DESC, i.id;
