using System;

namespace BalantroConnector.Store
{
    /// <summary>
    /// 1.7.16: what the Refresh of failed entries needs from the database. A failed entry (status 'saved' or the old
    /// 'Failed', with a reason in sync_error) whose data was corrected on the website goes back to Pending - its reason is
    /// cleared, so the next Push sends it as a new entry with the latest website data. Nothing else is changed: no attempt
    /// is created, Synced entries and entries Tally may already have are never touched, and every change has an audit row.
    /// </summary>
    public interface IFailedRefreshStore
    {
        /// <summary>The push history of one entry that decides whether it may go back to Pending.</summary>
        FailedEntryHistory PushEntryHistory(int partyId, string kind, long entityId);

        /// <summary>
        /// sync_error -> NULL (and an old status 'Failed' -> 'saved') in ONE transaction with its TallyPushAudit row, only while
        /// the entry still has exactly <paramref name="expectedSyncError"/>, is not Synced and has no tally_guid. true = changed.
        /// </summary>
        bool PushReturnToPending(int partyId, string kind, long entityId, string expectedSyncError, PushRunner who, string note, string detailsJson);

        /// <summary>
        /// The website marked the entry as corrected but it may not be sent again (Tally may have it, an open conflict ...):
        /// its sync_error becomes <paramref name="newSyncError"/> (the reason), only while it is still <paramref name="expectedSyncError"/>.
        /// </summary>
        bool PushKeepFailed(int partyId, string kind, long entityId, string expectedSyncError, string newSyncError);
    }

    public sealed class FailedEntryHistory
    {
        /// <summary>The last Push / Retry attempt that actually ran (started), or 0.</summary>
        public long LastAttemptId;
        public int LastAttemptNo;
        public string LastStatus = "", LastOutcome = "", LastSnapshot = "";
        /// <summary>A Pending or Running attempt (a website retry or confirm request, or a push running now).</summary>
        public bool OpenAttempt;
        public string OpenOrigin = "";
        /// <summary>Confirm from Tally reported "not found" in the last 24 hours (decision P9).</summary>
        public bool FreshNotFound;
    }
}
