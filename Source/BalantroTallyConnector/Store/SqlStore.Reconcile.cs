using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Linq;

namespace BalantroConnector.Store
{
    /// <summary>
    /// 1.6.0 (Phase 5.1): the reconciliation's SQL. Reads Balantro tables; writes only dbo.TallyReconciliationRun and
    /// dbo.TallyReconciliationItem. All statements use parameters; every multi-statement write runs in one transaction.
    /// All datetime2 values written here are UTC (decision E).
    /// </summary>
    public sealed partial class SqlStore : IReconcileStore
    {
        const string RunTable = "dbo.TallyReconciliationRun";
        const string ItemTable = "dbo.TallyReconciliationItem";

        static DateTime UtcNowSeconds()
        {
            var n = DateTime.UtcNow;
            return new DateTime(n.Year, n.Month, n.Day, n.Hour, n.Minute, n.Second, DateTimeKind.Utc);
        }

        int ExecCount(string sql, params object[] nameValues)
        {
            using (var c = Open())
            using (var cmd = Cmd(c, null, sql, nameValues))
                return cmd.ExecuteNonQuery();
        }

        public string ReconcileTablesProblem()
        {
            cols = null;   // re-read: the tables may have been created after the connector started
            if (!Has("TallyReconciliationRun", "id") || !Has("TallyReconciliationItem", "id"))
                return "The reconciliation tables are not in this database. Run sql\\20-phase5-reconciliation.sql (after a backup and approval).";
            if (!Has("TallyReconciliationRun", "is_truncated"))
                return "The reconciliation tables are of the first version (no is_truncated). Run sql\\20a-phase5-reconciliation-correction.sql (after a backup and approval).";
            var ux = Scalar("SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TallyReconciliationRun') AND name = N'UX_TallyReconciliationRun_OneOpen' AND is_unique = 1");
            if (Convert.ToInt32(ux) != 1)
                return "The unique index UX_TallyReconciliationRun_OneOpen is missing. Run sql\\20a-phase5-reconciliation-correction.sql (after a backup and approval).";
            var scale = Scalar("SELECT NUMERIC_SCALE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'TallyReconciliationItem' AND COLUMN_NAME = 'tally_value'");
            if (scale == null || scale == DBNull.Value || Convert.ToInt32(scale) != 3)
                return "TallyReconciliationItem values are not decimal(18,3). Run sql\\20a-phase5-reconciliation-correction.sql (after a backup and approval).";
            return null;
        }

        const string RunColumns = "id, iPartyId, company_guid, company_name, iYearId, strYear, date_from, date_to, scope, status, requested_from, " +
                                  "requested_by_user_id, requested_by_email, requested_on, run_by_email, machine, started_on, ended_on, match_percent, is_truncated, error_message";

        static ReconcileRunRow RunFrom(DataRow r)
        {
            return new ReconcileRunRow
            {
                Id = L(r, "id"), PartyId = I(r, "iPartyId"), CompanyGuid = S(r, "company_guid"), CompanyName = S(r, "company_name"),
                YearId = r["iYearId"] == DBNull.Value ? (int?)null : Convert.ToInt32(r["iYearId"]), StrYear = S(r, "strYear"),
                DateFrom = Convert.ToDateTime(r["date_from"]), DateTo = Convert.ToDateTime(r["date_to"]), Scope = S(r, "scope"), Status = S(r, "status"),
                RequestedFrom = S(r, "requested_from"), RequestedByEmail = S(r, "requested_by_email"),
                RequestedByUserId = r["requested_by_user_id"] == DBNull.Value ? (long?)null : Convert.ToInt64(r["requested_by_user_id"]),
                RequestedOnUtc = DateTime.SpecifyKind(Convert.ToDateTime(r["requested_on"]), DateTimeKind.Utc),
                RunByEmail = S(r, "run_by_email"), Machine = S(r, "machine"),
                StartedOnUtc = r["started_on"] == DBNull.Value ? (DateTime?)null : DateTime.SpecifyKind(Convert.ToDateTime(r["started_on"]), DateTimeKind.Utc),
                EndedOnUtc = r["ended_on"] == DBNull.Value ? (DateTime?)null : DateTime.SpecifyKind(Convert.ToDateTime(r["ended_on"]), DateTimeKind.Utc),
                MatchPercent = Dn(r, "match_percent"), IsTruncated = r["is_truncated"] != DBNull.Value && Convert.ToBoolean(r["is_truncated"]),
                ErrorMessage = S(r, "error_message"),
            };
        }

        public List<ReconcileRunRow> ReconcileRuns(int partyId, string companyGuid, int recent)
        {
            var o = new List<ReconcileRunRow>();
            foreach (DataRow r in Query("SELECT " + RunColumns + " FROM " + RunTable + " WHERE iPartyId = @p AND company_guid = @g AND status IN ('Requested', 'Running') ORDER BY id",
                                        "@p", partyId, "@g", companyGuid).Rows)
                o.Add(RunFrom(r));
            foreach (DataRow r in Query("SELECT TOP (@n) " + RunColumns + " FROM " + RunTable + " WHERE iPartyId = @p AND company_guid = @g AND status NOT IN ('Requested', 'Running') ORDER BY id DESC",
                                        "@n", Math.Max(0, recent), "@p", partyId, "@g", companyGuid).Rows)
                o.Add(RunFrom(r));
            return o;
        }

        public ReconcileRunRow ReconcileRunById(long runId)
        {
            var t = Query("SELECT " + RunColumns + " FROM " + RunTable + " WHERE id = @id", "@id", runId);
            return t.Rows.Count == 0 ? null : RunFrom(t.Rows[0]);
        }

        static object Nz(long v) { return v > 0 ? (object)v : null; }
        static object Cut(string v, int max, bool nullIfEmpty) { if (string.IsNullOrEmpty(v)) return nullIfEmpty ? null : ""; return v.Length <= max ? v : v.Substring(0, max); }

        public bool ReconcileClaim(long runId, int partyId, string companyGuid, ReconcileRunner who)
        {
            int n = ExecCount("UPDATE " + RunTable + " SET status = 'Running', started_on = @now, run_by_user_id = @u, run_by_email = @e, machine = @m, " +
                              "ip_address = @ip, connector_version = @v, connector_run_id = @cr, ended_on = NULL " +
                              "WHERE id = @id AND status = 'Requested' AND iPartyId = @p AND company_guid = @g",
                              "@now", UtcNowSeconds(), "@u", Nz(who.UserId), "@e", Cut(who.Email, 255, true), "@m", Cut(who.Machine, 100, true),
                              "@ip", Cut(who.IpAddress, 50, true), "@v", Cut(who.Version, 20, true), "@cr", Nz(who.ConnectorRunId),
                              "@id", runId, "@p", partyId, "@g", companyGuid);
            return n == 1;
        }

        public long ReconcileCreateRunning(ReconcileRunRow run, ReconcileRunner who)
        {
            try
            {
                var now = UtcNowSeconds();
                return Convert.ToInt64(Scalar(
                    "INSERT INTO " + RunTable + " (iPartyId, company_guid, company_name, iYearId, strYear, date_from, date_to, scope, status, " +
                    "requested_by_user_id, requested_by_email, requested_from, requested_on, run_by_user_id, run_by_email, machine, ip_address, " +
                    "connector_version, connector_run_id, started_on) OUTPUT inserted.id " +
                    "VALUES (@p, @g, @cn, @y, @sy, @df, @dt, @sc, 'Running', @u, @e, 'Connector', @now, @u, @e, @m, @ip, @v, @cr, @now)",
                    "@p", run.PartyId, "@g", run.CompanyGuid, "@cn", Cut(run.CompanyName, 200, true), "@y", run.YearId, "@sy", Cut(run.StrYear, 50, true),
                    "@df", run.DateFrom.Date, "@dt", run.DateTo.Date, "@sc", run.Scope, "@u", Nz(who.UserId), "@e", Cut(who.Email, 255, true),
                    "@now", now, "@m", Cut(who.Machine, 100, true), "@ip", Cut(who.IpAddress, 50, true), "@v", Cut(who.Version, 20, true),
                    "@cr", Nz(who.ConnectorRunId)));
            }
            catch (SqlException ex)
            {
                if (ex.Number == 2601 || ex.Number == 2627)
                    throw new ReconcileBusyException("A reconciliation of this client, company and year is already requested or running (one open run at a time). Run or wait for that one.");
                throw;
            }
        }

        static object D(decimal? v, int scale) { return v.HasValue ? (object)Math.Round(v.Value, scale) : null; }
        static object N(int? v) { return v.HasValue ? (object)v.Value : null; }
        static object T(DateTime? v)
        {
            if (!v.HasValue) return null;
            var d = v.Value;
            return new DateTime(d.Year, d.Month, d.Day, d.Hour, d.Minute, d.Second);
        }

        static object[] SummaryParams(ReconcileSummary s)
        {
            return new object[]
            {
                "@fb", Cut(s.FingerprintBefore, 200, true), "@fa", Cut(s.FingerprintAfter, 200, true),
                "@tb", Cut(s.TallyCountersBefore, 100, true), "@ta", Cut(s.TallyCountersAfter, 100, true),
                "@tra", T(s.TallyReadAtUtc), "@bra", T(s.BalantroReadAtUtc),
                "@vt", N(s.VouchersTally), "@vb", N(s.VouchersBalantro), "@vm", N(s.VouchersMatched), "@vmb", N(s.VouchersMissingInBalantro),
                "@vmt", N(s.VouchersMissingInTally), "@vmm", N(s.VouchersMismatch), "@vd", N(s.VouchersDuplicate), "@vmo", N(s.VouchersModified),
                "@vug", N(s.VouchersUnmatchedGuid), "@lc", N(s.LedgersCompared), "@lm", N(s.LedgersMatched), "@lmm", N(s.LedgersMismatch),
                "@sdc", N(s.StockDaysCompared), "@sdm", N(s.StockDaysMismatch), "@sic", N(s.StockItemsCompared), "@sim", N(s.StockItemsMismatch),
                "@mp", D(s.MatchPercent, 2), "@tr", s.IsTruncated, "@msg", string.IsNullOrEmpty(s.Message) ? null : s.Message,
            };
        }

        const string SummarySet =
            "fingerprint_before = ISNULL(@fb, fingerprint_before), fingerprint_after = ISNULL(@fa, fingerprint_after), " +
            "tally_counters_before = ISNULL(@tb, tally_counters_before), tally_counters_after = ISNULL(@ta, tally_counters_after), " +
            "tally_read_at = ISNULL(@tra, tally_read_at), balantro_read_at = ISNULL(@bra, balantro_read_at), " +
            "vouchers_tally = @vt, vouchers_balantro = @vb, vouchers_matched = @vm, vouchers_missing_in_balantro = @vmb, vouchers_missing_in_tally = @vmt, " +
            "vouchers_mismatch = @vmm, vouchers_duplicate = @vd, vouchers_modified = @vmo, vouchers_unmatched_guid = @vug, " +
            "ledgers_compared = @lc, ledgers_matched = @lm, ledgers_mismatch = @lmm, stock_days_compared = @sdc, stock_days_mismatch = @sdm, " +
            "stock_items_compared = @sic, stock_items_mismatch = @sim, match_percent = @mp, is_truncated = @tr, error_message = @msg";

        public void ReconcileFinish(long runId, ReconcileSummary summary, List<ReconcileItem> items)
        {
            var t = new DataTable();
            t.Columns.Add("run_id", typeof(long));
            t.Columns.Add("area", typeof(string));
            t.Columns.Add("issue", typeof(string));
            t.Columns.Add("tally_guid", typeof(string));
            t.Columns.Add("vch_type", typeof(string));
            t.Columns.Add("vch_no", typeof(string));
            t.Columns.Add("vch_date_tally", typeof(DateTime));
            t.Columns.Add("vch_date_balantro", typeof(DateTime));
            t.Columns.Add("ledger_id", typeof(int));
            t.Columns.Add("ledger_name", typeof(string));
            t.Columns.Add("stock_item", typeof(string));
            t.Columns.Add("tally_value", typeof(decimal));
            t.Columns.Add("balantro_value", typeof(decimal));
            t.Columns.Add("difference", typeof(decimal));
            t.Columns.Add("tally_alter_id", typeof(long));
            t.Columns.Add("balantro_alter_id", typeof(int));
            t.Columns.Add("details", typeof(string));
            foreach (var x in items)
            {
                t.Rows.Add(runId, x.Area, x.Issue, Cut(x.TallyGuid, 100, true) ?? (object)DBNull.Value, Cut(x.VchType, 100, true) ?? (object)DBNull.Value,
                           Cut(x.VchNo, 100, true) ?? (object)DBNull.Value,
                           x.VchDateTally.HasValue ? (object)x.VchDateTally.Value.Date : DBNull.Value, x.VchDateBalantro.HasValue ? (object)x.VchDateBalantro.Value.Date : DBNull.Value,
                           x.LedgerId.HasValue ? (object)x.LedgerId.Value : DBNull.Value, Cut(x.LedgerName, 300, true) ?? (object)DBNull.Value,
                           Cut(x.StockItem, 300, true) ?? (object)DBNull.Value,
                           D(x.TallyValue, 3) ?? DBNull.Value, D(x.BalantroValue, 3) ?? DBNull.Value, D(x.Difference, 3) ?? DBNull.Value,
                           x.TallyAlterId.HasValue ? (object)x.TallyAlterId.Value : DBNull.Value, x.BalantroAlterId.HasValue ? (object)x.BalantroAlterId.Value : DBNull.Value,
                           string.IsNullOrEmpty(x.Details) ? (object)DBNull.Value : x.Details);
            }
            Tx((c, tx) =>
            {
                // the run must still be Running (lock it for the rest of the transaction)
                using (var cmd = Cmd(c, tx, "SELECT status FROM " + RunTable + " WITH (UPDLOCK, HOLDLOCK) WHERE id = @id", "@id", runId))
                {
                    var st = cmd.ExecuteScalar();
                    if (st == null || Convert.ToString(st) != "Running")
                        throw new InvalidOperationException("Reconciliation run " + runId + " is no longer Running (" + (st == null ? "not found" : Convert.ToString(st)) + "); its results were not saved.");
                }
                BulkInsert(c, tx, ItemTable, t);
                var args = new List<object> { "@id", runId, "@st", summary.Status, "@now", UtcNowSeconds() };
                args.AddRange(SummaryParams(summary));
                using (var cmd = Cmd(c, tx, "UPDATE " + RunTable + " SET status = @st, ended_on = @now, " + SummarySet + " WHERE id = @id AND status = 'Running'", args.ToArray()))
                    if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Reconciliation run " + runId + " could not be closed; its results were not saved.");
            });
        }

        public bool ReconcileEnd(long runId, string status, string message, ReconcileSummary partial)
        {
            var s = partial ?? new ReconcileSummary();
            s.Message = message;
            var args = new List<object> { "@id", runId, "@st", status, "@now", UtcNowSeconds() };
            args.AddRange(SummaryParams(s));
            return ExecCount("UPDATE " + RunTable + " SET status = @st, ended_on = @now, " + SummarySet + " WHERE id = @id AND status = 'Running'", args.ToArray()) == 1;
        }

        public int ReconcileMarkInterrupted(int partyId, string machine, long exceptRunId)
        {
            // Only runs that are certainly dead: their own run-log entry (TallyConnectorRun) is no longer Running, or they
            // started more than 6 hours ago. A run still working in a second connector window of this computer is left alone.
            var now = UtcNowSeconds();
            string dead = LogOn
                ? "(started_on < @old OR connector_run_id IS NULL OR NOT EXISTS (SELECT 1 FROM TallyConnectorRun r WHERE r.id = " + RunTable + ".connector_run_id AND r.status = N'Running'))"
                : "(started_on < @old)";
            return ExecCount("UPDATE " + RunTable + " SET status = 'Failed', ended_on = @now, " +
                             "error_message = N'Interrupted: the connector on ' + ISNULL(machine, N'?') + N' stopped while this run was Running. Nothing was saved from it; request it again.' " +
                             "WHERE iPartyId = @p AND status = 'Running' AND machine = @m AND id <> @x AND " + dead,
                             "@now", now, "@old", now.AddHours(-6), "@p", partyId, "@m", Cut(machine, 100, false), "@x", exceptRunId);
        }

        public string OtherConnectorActionRunning(int partyId, long ownRunId)
        {
            if (!LogOn) return null;
            var t = Query("SELECT TOP 1 action, started_on FROM TallyConnectorRun WHERE iPartyId = @p AND status = N'Running' AND id <> @own " +
                          "AND started_on > DATEADD(hour, -6, SYSDATETIME()) ORDER BY id DESC", "@p", partyId, "@own", ownRunId);
            return t.Rows.Count == 0 ? null : S(t.Rows[0], "action") + " (started " + Convert.ToDateTime(t.Rows[0]["started_on"]).ToString("dd-MM-yyyy HH:mm") + ")";
        }

        public string ReconcileFingerprint(int partyId, int yearId)
        {
            var t = Query(
                "SELECT (SELECT iVchAlterID FROM YearMaster WHERE iYearId = @y AND iPartyId = @p) AS chk, " +
                "(SELECT COUNT_BIG(*) FROM VchHistory WHERE iPartyId = @p AND iYearId = @y) AS vn, " +
                "(SELECT CHECKSUM_AGG(BINARY_CHECKSUM(iVchId, iLedgerId, DRAmount, CRAmount, strGUID, iAlterId, strVchDate, vchType, vchNo)) FROM VchHistory WHERE iPartyId = @p AND iYearId = @y) AS vc, " +
                "(SELECT COUNT_BIG(*) FROM LedgerOpClBalance WHERE iPartyId = @p AND iYearId = @y) AS on_, " +
                "(SELECT CHECKSUM_AGG(BINARY_CHECKSUM(iLedgerId, decOpBl, decClBl)) FROM LedgerOpClBalance WHERE iPartyId = @p AND iYearId = @y) AS oc, " +
                "(SELECT COUNT_BIG(*) FROM DailyStock WHERE iPartyId = @p AND iYearId = @y) AS dn, " +
                "(SELECT CHECKSUM_AGG(BINARY_CHECKSUM(stockDate, decStockVelue)) FROM DailyStock WHERE iPartyId = @p AND iYearId = @y) AS dc",
                "@p", partyId, "@y", yearId);
            var r = t.Rows[0];
            Func<string, string> v = c => r[c] == DBNull.Value ? "-" : Convert.ToString(r[c]);
            return "y:" + v("chk") + "|v:" + v("vn") + ":" + v("vc") + "|o:" + v("on_") + ":" + v("oc") + "|d:" + v("dn") + ":" + v("dc");
        }

        public List<ReconcileLine> ReconcileLines(int partyId, int yearId)
        {
            var o = new List<ReconcileLine>();
            foreach (DataRow r in Query("SELECT iVchId, strGUID, vchType, vchNo, strVchDate, iLedgerId, trnAccount, DRAmount, CRAmount, iAlterId " +
                                        "FROM VchHistory WHERE iPartyId = @p AND iYearId = @y", "@p", partyId, "@y", yearId).Rows)
                o.Add(new ReconcileLine
                {
                    Id = L(r, "iVchId"), Guid = S(r, "strGUID"), VchType = S(r, "vchType"), VchNo = S(r, "vchNo"), DateText = S(r, "strVchDate"),
                    LedgerId = I(r, "iLedgerId"), Account = S(r, "trnAccount"), Dr = Dn(r, "DRAmount") ?? 0, Cr = Dn(r, "CRAmount") ?? 0, AlterId = L(r, "iAlterId"),
                });
            return o;
        }

        public Dictionary<string, string> ReconcileGuidsInOtherYears(int partyId, int yearId)
        {
            var o = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DataRow r in Query("SELECT DISTINCT v.strGUID, y.strYear FROM VchHistory v " +
                                        "JOIN VchHistory x ON x.iPartyId = v.iPartyId AND x.strGUID = v.strGUID AND x.iYearId <> v.iYearId " +
                                        "LEFT JOIN YearMaster y ON y.iYearId = x.iYearId " +
                                        "WHERE v.iPartyId = @p AND v.iYearId = @y AND v.strGUID IS NOT NULL AND v.strGUID <> ''", "@p", partyId, "@y", yearId).Rows)
            {
                string g = S(r, "strGUID"), yr = S(r, "strYear");
                string cur;
                o[g] = o.TryGetValue(g, out cur) ? cur + ", " + yr : yr;
            }
            return o;
        }
    }
}
