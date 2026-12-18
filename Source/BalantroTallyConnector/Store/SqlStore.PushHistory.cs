using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Text.RegularExpressions;

namespace BalantroConnector.Store
{
    /// <summary>
    /// 1.7.0 (Phase 5.2): dbo.TallyPushAttempt / TallyPushConflict / TallyPushAudit (script 21). All times are UTC (SYSUTCDATETIME),
    /// as the website writes them. Parameters only; every change of an attempt is written together with its audit row.
    /// </summary>
    public sealed partial class SqlStore : IPushHistoryStore
    {
        const string AttemptTable = "dbo.TallyPushAttempt", ConflictTable = "dbo.TallyPushConflict", AuditTable = "dbo.TallyPushAudit";

        /// <summary>The 1.6.0 texts of an entry Tally may already have (the website classifies the same texts, decision P7).</summary>
        static readonly Regex[] LegacyUnconfirmed =
        {
            new Regex(@"Tally reported the entry as created but it could not be read back", RegexOptions.IgnoreCase),
            new Regex(@"Tally created \d+ of this batch but only \d+ could be confirmed", RegexOptions.IgnoreCase),
            new Regex(@"Tally reported it created; it could not be read back", RegexOptions.IgnoreCase),
        };
        static readonly string[] UnconfirmedOutcomes = { "CreatedNotConfirmed", "BatchUnconfirmed", "AmbiguousInTally", "LegacyUnconfirmed", "TallyAltered" };
        static readonly string[] BlockingConflicts = { "CreationNotConfirmed", "AmbiguousTallyMatch", "VoucherNumberDiffers", "LegacyUnconfirmed", "MatchingVoucherNotOurs", "CompanyChanged" };
        public const int ConfirmWindowHours = 24;

        public static bool IsLegacyUnconfirmed(string syncError)
        {
            if (string.IsNullOrEmpty(syncError)) return false;
            foreach (var r in LegacyUnconfirmed) if (r.IsMatch(syncError)) return true;
            return false;
        }

        static object N(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return DBNull.Value;
            return s.Length > max ? s.Substring(0, max) : s;
        }

        static object NL(long? v) { return v.HasValue ? (object)v.Value : DBNull.Value; }

        public string PushHistoryProblem()
        {
            cols = null;   // re-read: the tables may have been created after the connector started
            if (!Has("TallyPushAttempt", "id") || !Has("TallyPushConflict", "id") || !Has("TallyPushAudit", "id"))
                return "The push history tables are not in this database. Run sql\\21-phase5-push-history.sql (after a backup and approval). " +
                       "Connector 1.7.0 does not push without them; Pull and Reconcile work as before.";
            var ux = Scalar("SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TallyPushAttempt') AND name = N'UX_TallyPushAttempt_OneOpen' AND is_unique = 1 AND has_filter = 1");
            if (Convert.ToInt32(ux) != 1) return "The unique index UX_TallyPushAttempt_OneOpen is missing. Run sql\\21-phase5-push-history-verify.sql and correct the database first.";
            return null;
        }

        void Audit(SqlConnection c, SqlTransaction tx, int partyId, string kind, long entityId, long? attemptId, long? conflictId, string ev,
                   string from, string to, PushRunner who, string note, string details)
        {
            Cmd(c, tx, "INSERT INTO " + AuditTable + " (iPartyId, entity_type, entity_id, attempt_id, conflict_id, event, from_status, to_status, actor_user_id, actor_email, " +
                       "actor_role, source, machine, at, note, details) VALUES (@p, @k, @e, @a, @c, @ev, @f, @t, @u, @em, 'DataEntryOperator', 'Connector', @m, SYSUTCDATETIME(), @n, @d)",
                "@p", partyId, "@k", kind, "@e", entityId, "@a", NL(attemptId), "@c", NL(conflictId), "@ev", ev, "@f", N(from, 20), "@t", N(to, 20),
                "@u", who.UserId > 0 ? (object)who.UserId : DBNull.Value, "@em", N(who.Email, 255), "@m", N(who.Machine, 100), "@n", N(note, 1000), "@d", N(details, int.MaxValue))
                .ExecuteNonQuery();
        }

        public long PushClaimNew(PushClaim x)
        {
            using (var c = Open())
            using (var tx = c.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                try
                {
                    int no = Convert.ToInt32(Cmd(c, tx, "SELECT ISNULL(MAX(attempt_no), 0) + 1 FROM " + AttemptTable + " WITH (UPDLOCK, HOLDLOCK) WHERE iPartyId = @p AND entity_type = @k AND entity_id = @e",
                                                 "@p", x.PartyId, "@k", x.Kind, "@e", x.EntityId).ExecuteScalar());
                    var w = x.Runner;
                    long id = Convert.ToInt64(Cmd(c, tx,
                        "INSERT INTO " + AttemptTable + " (iPartyId, company_guid, iYearId, strYear, entity_type, entity_id, push_id, remote_id, attempt_no, origin, status, " +
                        "requested_from, requested_by_user_id, requested_by_email, requested_on, run_by_user_id, run_by_email, machine, connector_version, connector_run_id, started_on, " +
                        "entry_snapshot, payload_hash, entry_updated_at, balantro_number, numbering_method, batch_ref, batch_position, batch_size) VALUES " +
                        "(@p, @g, @y, @sy, @k, @e, @pid, @rid, @no, 'Push', 'Running', 'Connector', @u, @em, SYSUTCDATETIME(), @u, @em, @m, @v, @run, SYSUTCDATETIME(), " +
                        "@snap, @hash, @upd, @bn, @nm, @br, @bp, @bs); SELECT CAST(SCOPE_IDENTITY() AS bigint);",
                        "@p", x.PartyId, "@g", N(x.CompanyGuid, 255), "@y", x.YearId.HasValue ? (object)x.YearId.Value : DBNull.Value, "@sy", N(x.StrYear, 50),
                        "@k", x.Kind, "@e", x.EntityId, "@pid", x.Kind + "-" + x.EntityId, "@rid", N(x.RemoteId, 300), "@no", no,
                        "@u", w.UserId > 0 ? (object)w.UserId : DBNull.Value, "@em", N(w.Email, 255), "@m", N(w.Machine, 100), "@v", N(w.Version, 20),
                        "@run", w.RunId > 0 ? (object)w.RunId : DBNull.Value, "@snap", N(x.Snapshot, int.MaxValue), "@hash", N(x.PayloadHash, 64),
                        "@upd", x.EntryUpdatedAt.HasValue ? (object)x.EntryUpdatedAt.Value : DBNull.Value, "@bn", N(x.BalantroNumber, 100), "@nm", N(x.NumberingMethod, 40),
                        "@br", x.BatchRef.HasValue ? (object)x.BatchRef.Value : DBNull.Value, "@bp", x.BatchPosition.HasValue ? (object)x.BatchPosition.Value : DBNull.Value,
                        "@bs", x.BatchSize.HasValue ? (object)x.BatchSize.Value : DBNull.Value).ExecuteScalar());
                    Audit(c, tx, x.PartyId, x.Kind, x.EntityId, id, null, "AttemptClaimed", null, "Running", w, null, null);
                    tx.Commit();
                    return id;
                }
                catch (SqlException ex)
                {
                    try { tx.Rollback(); } catch (Exception) { }
                    if (ex.Number == 2601 || ex.Number == 2627) return 0;   // the claim index: another open attempt exists
                    throw;
                }
                catch
                {
                    try { tx.Rollback(); } catch (Exception) { }
                    throw;
                }
            }
        }

        public List<PushAttemptRow> PushOpenRequests(int partyId, string companyGuid, string origin)
        {
            var o = new List<PushAttemptRow>();
            var t = Query("SELECT id, entity_type, entity_id, origin, status, company_guid, requested_by_email, approved_on FROM " + AttemptTable +
                          " WHERE iPartyId = @p AND company_guid = @g AND status = 'Pending' AND origin = @o AND requested_from = 'Website'" +
                          " AND (origin <> 'Retry' OR approved_on IS NOT NULL) ORDER BY id", "@p", partyId, "@g", companyGuid ?? "", "@o", origin);
            foreach (DataRow r in t.Rows)
                o.Add(new PushAttemptRow
                {
                    Id = Convert.ToInt64(r["id"]), Kind = Convert.ToString(r["entity_type"]), EntityId = Convert.ToInt64(r["entity_id"]),
                    Origin = Convert.ToString(r["origin"]), Status = Convert.ToString(r["status"]), CompanyGuid = Convert.ToString(r["company_guid"]),
                    RequestedByEmail = r["requested_by_email"] == DBNull.Value ? "" : Convert.ToString(r["requested_by_email"]),
                    ApprovedOnUtc = r["approved_on"] == DBNull.Value ? (DateTime?)null : DateTime.SpecifyKind(Convert.ToDateTime(r["approved_on"]), DateTimeKind.Utc),
                });
            return o;
        }

        public bool PushClaimRequest(long attemptId, int partyId, string companyGuid, PushRunner w)
        {
            bool ok = false;
            Tx((c, tx) =>
            {
                var r = Cmd(c, tx, "SELECT entity_type, entity_id FROM " + AttemptTable + " WITH (UPDLOCK, ROWLOCK) WHERE id = @id AND iPartyId = @p AND company_guid = @g " +
                                   "AND status = 'Pending' AND requested_from = 'Website' AND (origin <> 'Retry' OR approved_on IS NOT NULL)",
                            "@id", attemptId, "@p", partyId, "@g", companyGuid ?? "");
                string kind; long eid;
                using (var rd = r.ExecuteReader())
                {
                    if (!rd.Read()) return;
                    kind = rd.GetString(0); eid = rd.GetInt64(1);
                }
                int n = Cmd(c, tx, "UPDATE " + AttemptTable + " SET status = 'Running', started_on = SYSUTCDATETIME(), run_by_user_id = @u, run_by_email = @em, machine = @m, " +
                                   "connector_version = @v, connector_run_id = @run WHERE id = @id AND status = 'Pending'",
                            "@id", attemptId, "@u", w.UserId > 0 ? (object)w.UserId : DBNull.Value, "@em", N(w.Email, 255), "@m", N(w.Machine, 100), "@v", N(w.Version, 20),
                            "@run", w.RunId > 0 ? (object)w.RunId : DBNull.Value).ExecuteNonQuery();
                if (n != 1) return;
                Audit(c, tx, partyId, kind, eid, attemptId, null, "AttemptClaimed", "Pending", "Running", w, null, null);
                ok = true;
            });
            return ok;
        }

        public void PushFinish(long attemptId, PushFinishInfo f, PushRunner w)
        {
            Tx((c, tx) =>
            {
                int party; string guid, kind, pushId; long eid; int? year;
                using (var rd = Cmd(c, tx, "SELECT iPartyId, company_guid, entity_type, entity_id, push_id, iYearId, status FROM " + AttemptTable + " WITH (UPDLOCK, ROWLOCK) WHERE id = @id",
                                    "@id", attemptId).ExecuteReader())
                {
                    if (!rd.Read()) throw new InvalidOperationException("Push attempt " + attemptId + " does not exist.");
                    if (rd.GetString(6) != "Running") throw new InvalidOperationException("Push attempt " + attemptId + " is " + rd.GetString(6) + ", not Running: its result was not written.");
                    party = rd.GetInt32(0); guid = rd.GetString(1); kind = rd.GetString(2); eid = rd.GetInt64(3); pushId = rd.GetString(4);
                    year = rd.IsDBNull(5) ? (int?)null : rd.GetInt32(5);
                }
                long? conflict = null;
                if (!string.IsNullOrEmpty(f.ConflictType))
                {
                    var existing = Cmd(c, tx, "SELECT id FROM " + ConflictTable + " WITH (UPDLOCK, HOLDLOCK) WHERE iPartyId = @p AND company_guid = @g AND entity_type = @k " +
                                              "AND entity_id = @e AND conflict_type = @t AND status = 'Open'",
                                       "@p", party, "@g", guid, "@k", kind, "@e", eid, "@t", f.ConflictType).ExecuteScalar();
                    if (existing != null && existing != DBNull.Value) conflict = Convert.ToInt64(existing);
                    else
                    {
                        conflict = Convert.ToInt64(Cmd(c, tx,
                            "INSERT INTO " + ConflictTable + " (iPartyId, company_guid, iYearId, entity_type, entity_id, push_id, conflict_type, status, detected_on, detected_by, " +
                            "attempt_id, tally_guid, balantro_snapshot, details) VALUES (@p, @g, @y, @k, @e, @pid, @t, 'Open', SYSUTCDATETIME(), 'Connector', @a, @tg, @snap, @d); " +
                            "SELECT CAST(SCOPE_IDENTITY() AS bigint);",
                            "@p", party, "@g", guid, "@y", year.HasValue ? (object)year.Value : DBNull.Value, "@k", kind, "@e", eid, "@pid", pushId, "@t", f.ConflictType,
                            "@a", attemptId, "@tg", N(f.TallyGuid, 100), "@snap", N(f.Snapshot, int.MaxValue), "@d", N(f.ConflictDetails, int.MaxValue)).ExecuteScalar());
                        Audit(c, tx, party, kind, eid, attemptId, conflict, "ConflictOpened", null, "Open", w, f.ConflictType, f.ConflictDetails);
                    }
                }
                Cmd(c, tx, "UPDATE " + AttemptTable + " SET status = @s, outcome_code = @o, match_method = @mm, ended_on = SYSUTCDATETIME(), tally_guid = @tg, " +
                           "tally_master_id = @tm, tally_vch_no = @tv, error_message = @err, conflict_id = @cf, tally_alt_vch_before = @ab, tally_alt_vch_after = @aa, " +
                           "numbering_method = COALESCE(@nm, numbering_method), entry_snapshot = COALESCE(@snap, entry_snapshot), payload_hash = COALESCE(@hash, payload_hash) " +
                           "WHERE id = @id AND status = 'Running'",
                    "@id", attemptId, "@s", f.Status, "@o", N(f.Outcome, 40), "@mm", N(f.MatchMethod, 20), "@tg", N(f.TallyGuid, 100),
                    "@tm", f.TallyMasterId > 0 ? (object)f.TallyMasterId : DBNull.Value, "@tv", N(f.TallyVchNo, 100), "@err", N(f.Error, int.MaxValue),
                    "@cf", NL(conflict), "@ab", NL(f.AltVchBefore), "@aa", NL(f.AltVchAfter), "@nm", N(f.NumberingMethod, 40),
                    "@snap", N(f.Snapshot, int.MaxValue), "@hash", N(f.PayloadHash, 64)).ExecuteNonQuery();
                Audit(c, tx, party, kind, eid, attemptId, conflict, f.AuditEvent, "Running", f.Status, w, f.Outcome, null);
            });
        }

        public string PushRetryGate(int partyId, string kind, long entityId, string syncError)
        {
            bool unconfirmed = IsLegacyUnconfirmed(syncError);
            var last = Query("SELECT TOP 1 outcome_code FROM " + AttemptTable + " WHERE iPartyId = @p AND entity_type = @k AND entity_id = @e AND origin <> 'ConfirmFromTally' " +
                             "AND status IN ('Success', 'Failed', 'Conflict', 'Cancelled') AND started_on IS NOT NULL ORDER BY id DESC", "@p", partyId, "@k", kind, "@e", entityId);
            if (last.Rows.Count == 1 && Array.IndexOf(UnconfirmedOutcomes, Convert.ToString(last.Rows[0]["outcome_code"])) >= 0) unconfirmed = true;
            if (unconfirmed)
            {
                var conf = Query("SELECT TOP 1 outcome_code, CASE WHEN ended_on > DATEADD(hour, -" + ConfirmWindowHours + ", SYSUTCDATETIME()) THEN 1 ELSE 0 END AS fresh FROM " + AttemptTable +
                                 " WHERE iPartyId = @p AND entity_type = @k AND entity_id = @e AND origin = 'ConfirmFromTally' AND status NOT IN ('Pending', 'Running') ORDER BY id DESC",
                                 "@p", partyId, "@k", kind, "@e", entityId);
                bool fresh = conf.Rows.Count == 1 && Convert.ToString(conf.Rows[0]["outcome_code"]) == "NotFoundInTally" && Convert.ToInt32(conf.Rows[0]["fresh"]) == 1;
                if (!fresh) return "Tally may already have this voucher (created but not confirmed) and Confirm from Tally has not reported it as not found in the last " +
                                   ConfirmWindowHours + " hours. Not sent.";
            }
            var blocking = Query("SELECT TOP 1 conflict_type FROM " + ConflictTable + " WHERE iPartyId = @p AND entity_type = @k AND entity_id = @e AND status = 'Open' " +
                                 "AND conflict_type IN ('" + string.Join("','", BlockingConflicts) + "')", "@p", partyId, "@k", kind, "@e", entityId);
            if (blocking.Rows.Count == 1) return "An open conflict (" + Convert.ToString(blocking.Rows[0][0]) + ") must be resolved on the website first. Not sent.";
            return null;
        }

        public int PushMarkInterrupted(int partyId, string machine)
        {
            int n = 0;
            Tx((c, tx) =>
            {
                var t = new DataTable();
                using (var da = new SqlDataAdapter(Cmd(c, tx, "SELECT id, entity_type, entity_id FROM " + AttemptTable + " WITH (UPDLOCK) WHERE iPartyId = @p AND status = 'Running' AND machine = @m",
                                                       "@p", partyId, "@m", machine ?? "")))
                    da.Fill(t);
                foreach (DataRow r in t.Rows)
                {
                    long id = Convert.ToInt64(r["id"]);
                    Cmd(c, tx, "UPDATE " + AttemptTable + " SET status = 'Failed', outcome_code = 'Stopped', ended_on = SYSUTCDATETIME(), " +
                               "error_message = N'Interrupted: the connector was closed or stopped while this attempt was running. Use Confirm from Tally before any retry.' " +
                               "WHERE id = @id AND status = 'Running'", "@id", id).ExecuteNonQuery();
                    Audit(c, tx, partyId, Convert.ToString(r["entity_type"]), Convert.ToInt64(r["entity_id"]), id, null, "ClaimReleased", "Running", "Failed",
                          new PushRunner { Machine = machine ?? "" }, "interrupted", null);
                    n++;
                }
            });
            return n;
        }
    }
}
