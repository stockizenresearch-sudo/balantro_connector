using System;
using System.Data;
using System.Data.SqlClient;

namespace BalantroConnector.Store
{
    /// <summary>1.7.16: Refresh of failed entries (see IFailedRefreshStore). Parameters only; each change is one transaction with its audit row.</summary>
    public sealed partial class SqlStore : IFailedRefreshStore
    {
        string returnEvent;

        /// <summary>
        /// The audit event of a return to Pending. A database whose TallyPushAudit has the strict event list of script 21
        /// (CK_TallyPushAudit_Event without 'ReturnedToPending') gets 'ClaimReleased' with the note "returned to Pending".
        /// </summary>
        string ReturnEvent()
        {
            if (returnEvent != null) return returnEvent;
            object def = Scalar("SELECT TOP 1 definition FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'dbo.TallyPushAudit') AND name = N'CK_TallyPushAudit_Event'");
            string d = def == null || def == DBNull.Value ? "" : Convert.ToString(def);
            returnEvent = d == "" || d.IndexOf("ReturnedToPending", StringComparison.OrdinalIgnoreCase) >= 0 ? "ReturnedToPending" : "ClaimReleased";
            return returnEvent;
        }

        public FailedEntryHistory PushEntryHistory(int partyId, string kind, long entityId)
        {
            var o = new FailedEntryHistory();
            var last = Query("SELECT TOP 1 id, attempt_no, status, ISNULL(outcome_code, '') AS outcome_code, CAST(entry_snapshot AS nvarchar(max)) AS snap FROM " + AttemptTable +
                             " WHERE iPartyId = @p AND entity_type = @k AND entity_id = @e AND origin <> 'ConfirmFromTally' AND started_on IS NOT NULL " +
                             "AND status IN ('Success', 'Failed', 'Conflict', 'Cancelled') ORDER BY id DESC", "@p", partyId, "@k", kind, "@e", entityId);
            if (last.Rows.Count == 1)
            {
                var r = last.Rows[0];
                o.LastAttemptId = Convert.ToInt64(r["id"]);
                o.LastAttemptNo = Convert.ToInt32(r["attempt_no"]);
                o.LastStatus = Convert.ToString(r["status"]);
                o.LastOutcome = Convert.ToString(r["outcome_code"]);
                o.LastSnapshot = r["snap"] == DBNull.Value ? "" : Convert.ToString(r["snap"]);
            }
            var open = Query("SELECT TOP 1 origin FROM " + AttemptTable + " WHERE iPartyId = @p AND entity_type = @k AND entity_id = @e AND status IN ('Pending', 'Running') ORDER BY id DESC",
                             "@p", partyId, "@k", kind, "@e", entityId);
            if (open.Rows.Count == 1) { o.OpenAttempt = true; o.OpenOrigin = Convert.ToString(open.Rows[0][0]); }
            var conf = Query("SELECT TOP 1 ISNULL(outcome_code, '') AS outcome_code, CASE WHEN ended_on > DATEADD(hour, -" + ConfirmWindowHours + ", SYSUTCDATETIME()) THEN 1 ELSE 0 END AS fresh FROM " +
                             AttemptTable + " WHERE iPartyId = @p AND entity_type = @k AND entity_id = @e AND origin = 'ConfirmFromTally' AND status NOT IN ('Pending', 'Running') ORDER BY id DESC",
                             "@p", partyId, "@k", kind, "@e", entityId);
            o.FreshNotFound = conf.Rows.Count == 1 && Convert.ToString(conf.Rows[0]["outcome_code"]) == "NotFoundInTally" && Convert.ToInt32(conf.Rows[0]["fresh"]) == 1;
            return o;
        }

        public bool PushReturnToPending(int partyId, string kind, long entityId, string expectedSyncError, PushRunner who, string note, string detailsJson)
        {
            var pt = Tables(kind);
            if (!Has(pt.Header, "sync_error")) return false;
            string ev = ReturnEvent();
            bool ledger = kind == PushKind.Ledger;
            string set = ledger ? "sync_error = NULL" : "sync_error = NULL, status = 'saved'";
            string guard = (ledger ? "IsActive = 1" : "status IN ('saved', 'Failed')") +
                           (Has(pt.Header, "tally_guid") ? " AND ISNULL(tally_guid, '') = ''" : "") +
                           (pt.HasIsDelete ? " AND ISNULL(is_delete, 0) = 0" : "");
            bool done = false;
            Tx((c, tx) =>
            {
                int n = Cmd(c, tx, "UPDATE " + pt.Header + " SET " + set + " WHERE id = @id AND iPartyId = @p AND " + guard +
                                   " AND sync_error IS NOT NULL AND CAST(sync_error AS nvarchar(max)) = @e",
                            "@id", entityId, "@p", partyId, "@e", expectedSyncError ?? "").ExecuteNonQuery();
                if (n != 1) return;
                Audit(c, tx, partyId, kind, entityId, null, null, ev, "Failed", "Pending", who,
                      ev == "ReturnedToPending" ? note : "Returned to Pending. " + note, detailsJson);
                done = true;
            });
            return done;
        }

        public bool PushKeepFailed(int partyId, string kind, long entityId, string expectedSyncError, string newSyncError)
        {
            var pt = Tables(kind);
            if (!Has(pt.Header, "sync_error")) return false;
            int n = 0;
            Tx((c, tx) =>
            {
                n = Cmd(c, tx, "UPDATE " + pt.Header + " SET sync_error = @n WHERE id = @id AND iPartyId = @p AND sync_error IS NOT NULL AND CAST(sync_error AS nvarchar(max)) = @e",
                        "@id", entityId, "@p", partyId, "@e", expectedSyncError ?? "", "@n", newSyncError ?? "").ExecuteNonQuery();
            });
            return n == 1;
        }
    }
}
