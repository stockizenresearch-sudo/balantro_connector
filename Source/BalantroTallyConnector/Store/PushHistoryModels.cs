using System;
using System.Collections.Generic;

namespace BalantroConnector.Store
{
    /// <summary>
    /// 1.7.0 (Phase 5.2): database access of the push history (script 21: dbo.TallyPushAttempt / TallyPushConflict / TallyPushAudit).
    /// Every write of an attempt, its conflict and its audit row happens in ONE transaction. The FM entry itself is still
    /// written only through IStore.SavePushResult (unchanged), and only after Tally answered.
    /// SqlStore implements it; a store without it (an old database without script 21) cannot push with 1.7.0.
    /// </summary>
    public interface IPushHistoryStore
    {
        /// <summary>null when the three 21 tables and the claim index exist; otherwise the reason (Push is refused).</summary>
        string PushHistoryProblem();

        /// <summary>
        /// A push from the Connector: inserts a Running attempt (origin Push) and its AttemptClaimed audit row.
        /// Returns 0 (nothing written) when the entry already has an open attempt (the unique claim index).
        /// </summary>
        long PushClaimNew(PushClaim c);

        /// <summary>Website requests of this client and company waiting for the Connector: approved Retry, or ConfirmFromTally.</summary>
        List<PushAttemptRow> PushOpenRequests(int partyId, string companyGuid, string origin);

        /// <summary>Pending -> Running for one website request (Retry only when approved). false = someone else took it / changed / another company.</summary>
        bool PushClaimRequest(long attemptId, int partyId, string companyGuid, PushRunner who);

        /// <summary>Ends a Running attempt with its outcome; opens (or reuses) a conflict when f.ConflictType is set; writes the audit rows.</summary>
        void PushFinish(long attemptId, PushFinishInfo f, PushRunner who);

        /// <summary>
        /// The same rule as the website (P7 / P9 / blocking conflicts) checked again just before an approved retry is SENT:
        /// null = may be sent; otherwise why not (the attempt is then ended without sending anything).
        /// </summary>
        string PushRetryGate(int partyId, string kind, long entityId, string syncError);

        /// <summary>Attempts left Running by this computer (connector closed or crashed) end as Failed / Stopped. Returns how many.</summary>
        int PushMarkInterrupted(int partyId, string machine);
    }

    public sealed class PushRunner
    {
        public long UserId;
        public string Email = "", Machine = "", Version = "";
        public long RunId;
    }

    public sealed class PushClaim
    {
        public int PartyId;
        public string CompanyGuid = "";
        public int? YearId;
        public string StrYear = "";
        public string Kind = "";
        public long EntityId;
        public string RemoteId = "";
        public string Snapshot = "";        // JSON of the FM entry as sent (P4a: no XML is stored)
        public string PayloadHash = "";     // SHA-256 (hex) of Snapshot
        public DateTime? EntryUpdatedAt;
        public string BalantroNumber = "";
        public string NumberingMethod = "";
        public Guid? BatchRef;
        public int? BatchPosition, BatchSize;
        public PushRunner Runner = new PushRunner();
    }

    public sealed class PushAttemptRow
    {
        public long Id;
        public string Kind = "", Origin = "", Status = "", CompanyGuid = "", RequestedByEmail = "";
        public long EntityId;
        public DateTime? ApprovedOnUtc;
    }

    public sealed class PushFinishInfo
    {
        public string Status = "";          // Success / Failed / Conflict / Cancelled
        public string Outcome = "";         // CK_TallyPushAttempt_Outcome
        public string MatchMethod = "None";
        public string TallyGuid = "", TallyVchNo = "", Error = "";
        public long TallyMasterId;
        public long? AltVchBefore, AltVchAfter;
        public string NumberingMethod = "";
        public string Snapshot = "", PayloadHash = "";   // set when the snapshot is taken only at run time (approved retries)
        public string ConflictType;         // null = no conflict
        public string ConflictDetails;      // JSON
        public string AuditEvent = "";      // AttemptSucceeded / AttemptFailed / AttemptConflict / ConfirmedFromTally / ConfirmNotFound / AttemptCancelled
    }
}
