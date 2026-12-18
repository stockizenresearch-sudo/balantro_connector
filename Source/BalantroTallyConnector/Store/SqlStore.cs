using System;
using System.Text;
using System.Globalization;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Linq;

namespace BalantroConnector.Store
{
    /// <summary>
    /// The Balantro SQL Server database. Every statement uses parameters (no SQL is built from data),
    /// and every write runs in one transaction. Only the tables and columns listed in the README are touched.
    /// </summary>
    public sealed partial class SqlStore : IStore
    {
        readonly string cs;
        public int CommandTimeoutSeconds = 600;

        public SqlStore(string connectionString) { cs = connectionString; }

        // ------------------------------------------------------------ helpers

        SqlConnection Open()
        {
            var c = new SqlConnection(cs);
            c.Open();
            return c;
        }

        SqlCommand Cmd(SqlConnection c, SqlTransaction tx, string sql, params object[] nameValues)
        {
            var cmd = new SqlCommand(sql, c, tx) { CommandTimeout = CommandTimeoutSeconds };
            for (int i = 0; i + 1 < nameValues.Length; i += 2)
                cmd.Parameters.Add(Param((string)nameValues[i], nameValues[i + 1]));
            return cmd;
        }

        static SqlParameter Param(string name, object v)
        {
            if (v == null) return new SqlParameter(name, DBNull.Value);
            var s = v as string;
            if (s != null) return new SqlParameter(name, SqlDbType.NVarChar, Math.Max(1, s.Length)) { Value = s };
            if (v is decimal) return new SqlParameter(name, SqlDbType.Decimal) { Value = v, Precision = 38, Scale = 4 };
            return new SqlParameter(name, v);
        }

        DataTable Query(string sql, params object[] nameValues)
        {
            using (var c = Open())
            using (var cmd = Cmd(c, null, sql, nameValues))
            using (var da = new SqlDataAdapter(cmd))
            {
                var t = new DataTable();
                da.Fill(t);
                return t;
            }
        }

        object Scalar(string sql, params object[] nameValues)
        {
            using (var c = Open())
            using (var cmd = Cmd(c, null, sql, nameValues))
                return cmd.ExecuteScalar();
        }

        void Exec(string sql, params object[] nameValues)
        {
            using (var c = Open())
            using (var cmd = Cmd(c, null, sql, nameValues))
                cmd.ExecuteNonQuery();
        }

        void Tx(Action<SqlConnection, SqlTransaction> body)
        {
            using (var c = Open())
            using (var tx = c.BeginTransaction(IsolationLevel.ReadCommitted))
            {
                try
                {
                    body(c, tx);
                    tx.Commit();
                }
                catch
                {
                    try { tx.Rollback(); } catch { }
                    throw;
                }
            }
        }

        static string S(DataRow r, string c) { return r[c] == DBNull.Value ? "" : Convert.ToString(r[c]).Trim(); }
        static int I(DataRow r, string c) { return r[c] == DBNull.Value ? 0 : Convert.ToInt32(r[c]); }
        static long L(DataRow r, string c) { return r[c] == DBNull.Value ? 0 : Convert.ToInt64(r[c]); }
        static decimal? Dn(DataRow r, string c) { return r[c] == DBNull.Value ? (decimal?)null : Convert.ToDecimal(r[c]); }
        static object Db(string s) { return string.IsNullOrEmpty(s) ? (object)DBNull.Value : s; }
        static int ToInt(long v)
        {
            if (v > int.MaxValue || v < int.MinValue) throw new OverflowException("Value " + v + " does not fit the int column.");
            return (int)v;
        }

        static void BulkInsert(SqlConnection c, SqlTransaction tx, string table, DataTable data)
        {
            if (data.Rows.Count == 0) return;
            using (var bc = new SqlBulkCopy(c, SqlBulkCopyOptions.CheckConstraints, tx) { DestinationTableName = table, BulkCopyTimeout = 0, BatchSize = 5000 })
            {
                foreach (DataColumn col in data.Columns) bc.ColumnMappings.Add(col.ColumnName, col.ColumnName);
                bc.WriteToServer(data);
            }
        }

        // ------------------------------------------------------------ schema

        static readonly string[][] Needed =
        {
            new[] { "pull", "users", "id guid name iGroupAlterID iLedgerAlterID iStockAlterID isStockManagement type role is_active deleted_at" },
            new[] { "pull", "clients_data_entry_operators", "client_id data_entry_operator_id" },
            new[] { "pull", "YearMaster", "iYearId strYear isCurrentYear iPartyId decOpeninStockAmount decClosingStockAmount iVchAlterID" },
            new[] { "pull", "GroupMaster", "iGroupId strGroupName iParentGroupId PartyGUID iPartyId IsRevenue IsReserved" },
            new[] { "pull", "LedgerMaster", "iLedgerId strCustomerName decOpBl decClBl strGUID strParents PartyGUID iPrimaryGroupId iSubGroupId iSubToSubGroupId iPartyId GSTNo LedgerAddress Pincode StateName strGstRegistrationType" },
            new[] { "pull", "LedgerOpClBalance", "iOpClId iPartyId iYearId iLedgerId decOpBl decClBl" },
            new[] { "pull", "VchHistory", "iVchId iLedgerId trnAccount vchType DRAmount CRAmount vchNo strVchDate decRunningBalance PartyGUID iYearId iPartyId strGUID iAlterId" },
            new[] { "pull", "StockItemMaster", "iStockIdtemId strItemName strParent strBaseUnits decClosingBalance decClosingValue iPartyId strGUID" },
            new[] { "pull", "DailyStock", "iDailyStockId stockDate decStockVelue iPartyId iYearId" },
            new[] { PushKind.Ledger, "ledgers", "id Name Parent IsActive iPartyId" },
            new[] { PushKind.Sales, "sales_transactions", "id status iPartyId" },
            new[] { PushKind.Purchase, "purchase_transactions", "id status iPartyId" },
            new[] { PushKind.CreditNote, "credit_note_transactions", "id status iPartyId" },
            new[] { PushKind.DebitNote, "debit_note_transactions", "id status iPartyId" },
            new[] { PushKind.Journal, "journal_transactions", "id status iPartyId" },
            new[] { PushKind.Bank, "bank_transactions", "id status iPartyId" },
            new[] { "pushopt", "ledgers", "tally_guid tally_master_id sync_error pushed_on push_attempts" },
            new[] { "pushopt", "sales_transactions", "tally_guid tally_master_id tally_vch_no sync_error pushed_on push_attempts" },
            new[] { "pushopt", "purchase_transactions", "tally_guid tally_master_id tally_vch_no sync_error pushed_on push_attempts" },
            new[] { "pushopt", "credit_note_transactions", "tally_guid tally_master_id tally_vch_no sync_error pushed_on push_attempts" },
            new[] { "pushopt", "debit_note_transactions", "tally_guid tally_master_id tally_vch_no sync_error pushed_on push_attempts" },
            new[] { "pushopt", "journal_transactions", "tally_guid tally_master_id tally_vch_no sync_error pushed_on push_attempts" },
            new[] { "pushopt", "bank_transactions", "tally_guid tally_master_id tally_vch_no sync_error pushed_on push_attempts" },
            new[] { "log", "TallyConnectorRun", "id iPartyId action detail started_on ended_on status summary machine windows_user api_user_id api_user_email" },
            new[] { "log", "TallyConnectorRunItem", "id run_id kind item_key status message created_on" },
        };

        /// <summary>
        /// What is missing. Blocking = pull (or that push kind) cannot run. The push result columns and the run log tables
        /// are optional: without them push works as the old connector did (status saved / Synced only).
        /// 1.7.12: every table is checked AS THE CONNECTING LOGIN with "SELECT TOP 0 * FROM dbo.[table]" (reads no row), so a table
        /// that is missing, in another schema, or not readable by the login is reported once as such (not as each of its columns
        /// missing), and every message names the database, server and login that were checked. Nothing is created or changed.
        /// </summary>
        public List<SchemaProblem> CheckSchema()
        {
            cols = null;
            var o = new List<SchemaProblem>();
            var optMissing = new List<string>();
            string where = SchemaContext();
            var probed = new Dictionary<string, TableProbe>(StringComparer.OrdinalIgnoreCase);
            var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in Needed)
            {
                TableProbe t;
                if (!probed.TryGetValue(n[1], out t)) { t = ProbeTable(n[1]); probed[n[1]] = t; }
                bool optional = n[0] == "pushopt" || n[0] == "log";
                string what = n[0] == "pull" ? "pull and login check cannot run" : optional ? "" : "push of " + PushKind.Title(n[0]) + " cannot run";
                if (t.Problem != null)
                {
                    if (optional) { optMissing.Add(n[1] + " (" + t.Short + ")"); continue; }
                    if (!reported.Add(n[1])) continue;   // one message per table, not one per column
                    o.Add(new SchemaProblem { Table = n[1], Column = "", Blocking = true, Message = t.Problem + ": " + what + ". [" + where + "]" });
                    continue;
                }
                foreach (var col in n[2].Split(' '))
                {
                    if (t.Columns.Contains(col)) continue;
                    if (optional) { optMissing.Add(n[1] + "." + col); continue; }
                    o.Add(new SchemaProblem { Table = n[1], Column = col, Blocking = true, Message = "Missing column dbo." + n[1] + "." + col + ": " + what + ". [" + where + "]" });
                }
            }
            if (optMissing.Count > 0)
                o.Add(new SchemaProblem
                {
                    Table = "", Column = "", Blocking = false,
                    Message = optMissing.Count + " optional column(s) are not in the database yet (" + string.Join(", ", optMissing.Take(4)) + (optMissing.Count > 4 ? " ..." : "") +
                              "). Pull and push work; without them the Failed screen (failed pushes keep status 'saved' in both cases) and the database run log are empty, " +
                              "and the reasons are in the run results and log files. Run 01-balantro-connector-additions.sql (after a backup) to turn them on.",
                });
            // 1.5.2.2: the audit table of the two deletions (pull and push do not need it)
            string audit = ClearLogProblem();
            if (audit != null)
                o.Add(new SchemaProblem { Table = "ClearDataLog", Column = "", Blocking = false,
                                          Message = "Delete Financial Year Data and Full Data Delete are disabled: their audit log cannot be written (" + audit + "). Run sql\\10-clear-data-log.sql (after a backup)." });
            return o;
        }

        /// <summary>1.7.12: what one table looks like to the connecting login</summary>
        sealed class TableProbe
        {
            public HashSet<string> Columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            /// <summary>null = the table can be read; else why not (full sentence) and a short form</summary>
            public string Problem, Short;
        }

        /// <summary>1.7.12: "database D on server S as login L (user U)" - which database the schema check really looked at</summary>
        public string SchemaContext()
        {
            try
            {
                var t = Query("SELECT DB_NAME() AS db, @@SERVERNAME AS srv, SUSER_SNAME() AS lg, USER_NAME() AS usr");
                var r = t.Rows[0];
                return "checked: database " + S(r, "db") + " on server " + S(r, "srv") + " as login " + S(r, "lg") + " (database user " + S(r, "usr") + ")";
            }
            catch (Exception ex) { return "database / login not known: " + ex.Message; }
        }

        /// <summary>
        /// 1.7.12: SELECT TOP 0 * FROM dbo.[table] as the connecting login (no row is read). Error 208 = no such table in dbo (it may be
        /// in another schema, or this is not the Balantro database); 229 / 230 = the table exists but this login may not read it.
        /// </summary>
        TableProbe ProbeTable(string table)
        {
            var p = new TableProbe();
            using (var c = Open())   // a connection / login failure is not a table problem: it is thrown as it is
            try
            {
                using (var cmd = new SqlCommand("SELECT TOP 0 * FROM dbo." + QuoteName(table), c) { CommandTimeout = 60 })
                using (var rd = cmd.ExecuteReader())
                    for (int i = 0; i < rd.FieldCount; i++) p.Columns.Add(rd.GetName(i));
            }
            catch (SqlException ex)
            {
                if (ex.Number == 208)
                {
                    string other = null;
                    try
                    {
                        var t = Query("SELECT TABLE_SCHEMA FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = @t AND TABLE_SCHEMA <> 'dbo'", "@t", table);
                        if (t.Rows.Count > 0) other = string.Join(", ", t.Rows.Cast<DataRow>().Select(r => S(r, "TABLE_SCHEMA")));
                    }
                    catch (Exception) { }
                    p.Short = other != null ? "in schema " + other + ", not dbo" : "table not found";
                    p.Problem = other != null
                        ? "Table " + table + " is in schema " + other + ", not in dbo (the connector uses dbo." + table + ")"
                        : "Table dbo." + table + " was not found: this is not the Balantro database, or the table was never created";
                }
                else if (ex.Number == 229 || ex.Number == 230 || ex.Number == 262)
                {
                    p.Short = "no permission";
                    p.Problem = "The SQL login may not read dbo." + table + " (SELECT permission denied, SQL error " + ex.Number + "). " +
                                "Grant it (script 26: GRANT SELECT ON SCHEMA::dbo TO balantro_connector_role)";
                }
                else
                {
                    p.Short = "SQL error " + ex.Number;
                    p.Problem = "dbo." + table + " could not be checked (SQL error " + ex.Number + ": " + ex.Message + ")";
                }
            }
            return p;
        }

        static string QuoteName(string name) { return "[" + (name ?? "").Replace("]", "]]") + "]"; }

        // ------------------------------------------------------------ party and years

        public PartyInfo FindParty(string companyGuid)
        {
            var t = Query("SELECT id, name, guid, iGroupAlterID, iLedgerAlterID, iStockAlterID, isStockManagement FROM users WHERE guid = @g AND deleted_at IS NULL", "@g", companyGuid);
            if (t.Rows.Count == 0) return null;
            if (t.Rows.Count > 1)
                throw new InvalidOperationException(t.Rows.Count + " Balantro clients have users.guid = " + companyGuid + " (ids " +
                    string.Join(", ", t.Rows.Cast<DataRow>().Select(r => S(r, "id"))) + "). Keep it on one client only.");
            var x = t.Rows[0];
            return new PartyInfo
            {
                Id = ToInt(L(x, "id")), Name = S(x, "name"), Guid = S(x, "guid"),
                GroupAlterId = L(x, "iGroupAlterID"), LedgerAlterId = L(x, "iLedgerAlterID"), StockAlterId = L(x, "iStockAlterID"),
                StockManagement = I(x, "isStockManagement") == 1,
            };
        }

        public List<YearInfo> Years(int partyId)
        {
            var o = new List<YearInfo>();
            foreach (DataRow r in Query("SELECT iYearId, strYear, isCurrentYear, iVchAlterID, decOpeninStockAmount, decClosingStockAmount FROM YearMaster WHERE iPartyId = @p ORDER BY iYearId", "@p", partyId).Rows)
                o.Add(new YearInfo
                {
                    Id = I(r, "iYearId"), PartyId = partyId, StrYear = S(r, "strYear"), IsCurrent = I(r, "isCurrentYear") == 1, VchAlterId = L(r, "iVchAlterID"),
                    OpeningStock = Dn(r, "decOpeninStockAmount"), ClosingStock = Dn(r, "decClosingStockAmount"),
                });
            return o;
        }

        public YearInfo EnsureYear(int partyId, string strYear)
        {
            Tx((c, tx) =>
            {
                using (var cmd = Cmd(c, tx,
                    "IF NOT EXISTS (SELECT 1 FROM YearMaster WITH (UPDLOCK, HOLDLOCK) WHERE iPartyId = @p AND strYear = @y) " +
                    "INSERT INTO YearMaster (strYear, isCurrentYear, iPartyId, iVchAlterID) VALUES (@y, 0, @p, 0)", "@p", partyId, "@y", strYear))
                    cmd.ExecuteNonQuery();
            });
            var list = Years(partyId).Where(y => y.StrYear == strYear).ToList();
            if (list.Count > 1) throw new InvalidOperationException("YearMaster has " + list.Count + " rows for " + strYear + " of client " + partyId + " (ids " + string.Join(", ", list.Select(y => y.Id)) + "). Keep one.");
            return list[0];
        }

        public void SaveYearVchAlterId(int yearId, long alterId)
        {
            Exec("UPDATE YearMaster SET iVchAlterID = @a WHERE iYearId = @y", "@a", ToInt(alterId), "@y", yearId);
        }

        public void SaveManualStock(int yearId, decimal? opening, decimal? closing)
        {
            Exec("UPDATE YearMaster SET decOpeninStockAmount = CASE WHEN @o IS NULL THEN decOpeninStockAmount ELSE @o END, " +
                 "decClosingStockAmount = CASE WHEN @c IS NULL THEN decClosingStockAmount ELSE @c END WHERE iYearId = @y",
                 "@o", opening, "@c", closing, "@y", yearId);
        }

        public void SaveMasterAlterIds(int partyId, long? groupAlter, long? ledgerAlter, long? stockAlter)
        {
            Exec("UPDATE users SET iGroupAlterID = COALESCE(@g, iGroupAlterID), iLedgerAlterID = COALESCE(@l, iLedgerAlterID), iStockAlterID = COALESCE(@s, iStockAlterID) WHERE id = @p",
                 "@g", groupAlter.HasValue ? (object)ToInt(groupAlter.Value) : null, "@l", ledgerAlter.HasValue ? (object)ToInt(ledgerAlter.Value) : null,
                 "@s", stockAlter.HasValue ? (object)ToInt(stockAlter.Value) : null, "@p", partyId);
        }

        // ------------------------------------------------------------ masters

        public List<GroupRec> Groups(int partyId)
        {
            var o = new List<GroupRec>();
            foreach (DataRow r in Query("SELECT iGroupId, strGroupName, iParentGroupId, PartyGUID, IsRevenue, IsReserved FROM GroupMaster WHERE iPartyId = @p", "@p", partyId).Rows)
                o.Add(new GroupRec { Id = I(r, "iGroupId"), Name = S(r, "strGroupName"), ParentId = I(r, "iParentGroupId"), Guid = S(r, "PartyGUID"), IsRevenue = I(r, "IsRevenue") == 1, IsReserved = I(r, "IsReserved") == 1 });
            return o;
        }

        public void SaveGroups(int partyId, List<GroupRec> rows)
        {
            Tx((c, tx) =>
            {
                foreach (var g in rows)
                {
                    if (g.Id == 0)
                    {
                        using (var cmd = Cmd(c, tx, "INSERT INTO GroupMaster (strGroupName, iParentGroupId, PartyGUID, iPartyId, IsRevenue, IsReserved) VALUES (@n, @pa, @g, @p, @r, @rs); SELECT CAST(SCOPE_IDENTITY() AS int);",
                            "@n", g.Name, "@pa", g.ParentId, "@g", g.Guid, "@p", partyId, "@r", g.IsRevenue ? 1 : 0, "@rs", g.IsReserved ? 1 : 0))
                            g.Id = Convert.ToInt32(cmd.ExecuteScalar());
                    }
                    else
                    {
                        using (var cmd = Cmd(c, tx, "UPDATE GroupMaster SET strGroupName = @n, iParentGroupId = @pa, PartyGUID = @g, IsRevenue = @r, IsReserved = @rs WHERE iGroupId = @id AND iPartyId = @p",
                            "@n", g.Name, "@pa", g.ParentId, "@g", g.Guid, "@r", g.IsRevenue ? 1 : 0, "@rs", g.IsReserved ? 1 : 0, "@id", g.Id, "@p", partyId))
                            cmd.ExecuteNonQuery();
                    }
                }
            });
        }

        public List<LedgerRec> Ledgers(int partyId)
        {
            var o = new List<LedgerRec>();
            foreach (DataRow r in Query("SELECT iLedgerId, strCustomerName, strGUID, strParents, decOpBl, decClBl, GSTNo, LedgerAddress, Pincode, StateName, strGstRegistrationType, " +
                                        "iPrimaryGroupId, iSubGroupId, iSubToSubGroupId FROM LedgerMaster WHERE iPartyId = @p", "@p", partyId).Rows)
                o.Add(new LedgerRec
                {
                    Id = I(r, "iLedgerId"), Name = S(r, "strCustomerName"), Guid = S(r, "strGUID"), Parents = S(r, "strParents"), OpBl = S(r, "decOpBl"), ClBl = S(r, "decClBl"),
                    GstNo = S(r, "GSTNo"), Address = S(r, "LedgerAddress"), Pincode = S(r, "Pincode"), State = S(r, "StateName"), RegType = S(r, "strGstRegistrationType"),
                    PrimaryId = I(r, "iPrimaryGroupId"), SubId = I(r, "iSubGroupId"), SubToSubId = I(r, "iSubToSubGroupId"),
                });
            return o;
        }

        // ------------------------------------------------------------ 1.3 bulk saving of masters
        /// <summary>From this many rows the masters are written with one bulk statement instead of one statement per row.</summary>
        public int BulkFromRows = 50;
        /// <summary>Messages about the database (for the log), e.g. when bulk saving fell back to row by row.</summary>
        public Action<string> Notice;
        void Note(string m) { var n = Notice; if (n != null) try { n(m); } catch { } }

        public void SaveLedgers(int partyId, string companyGuid, List<LedgerRec> rows)
        {
            if (rows.Count == 0) return;
            if (rows.Count >= BulkFromRows)
            {
                var ids = rows.Select(r => r.Id).ToList();
                try { SaveLedgersBulk(partyId, companyGuid, rows); return; }
                catch (Exception ex)
                {
                    // nothing was saved (rolled back): the ids given to new rows are taken back and the 1.2 way is used
                    for (int i = 0; i < rows.Count; i++) rows[i].Id = ids[i];
                    Note("Bulk save of " + rows.Count + " ledgers failed (" + ex.Message + "); rolled back and saved row by row instead.");
                }
            }
            SaveLedgersRowByRow(partyId, companyGuid, rows);
        }

        public void SaveStockItems(int partyId, List<StockRec> rows)
        {
            if (rows.Count == 0) return;
            if (rows.Count >= BulkFromRows)
            {
                try { SaveStockItemsBulk(partyId, rows); return; }
                catch (Exception ex) { Note("Bulk save of " + rows.Count + " stock items failed (" + ex.Message + "); rolled back and saved row by row instead."); }
            }
            SaveStockItemsRowByRow(partyId, rows);
        }

        static DataTable TextTable(params string[] cols)
        {
            var t = new DataTable();
            t.Columns.Add("rn", typeof(int));
            t.Columns.Add("id", typeof(int));
            foreach (var c in cols) t.Columns.Add(c, typeof(string));
            return t;
        }

        static void CreateTextTemp(SqlConnection c, SqlTransaction tx, string name, DataTable t)
        {
            var b = new StringBuilder("CREATE TABLE " + name + " (rn int NOT NULL PRIMARY KEY, id int NOT NULL");
            foreach (DataColumn col in t.Columns) if (col.ColumnName != "rn" && col.ColumnName != "id") b.Append(", ").Append(col.ColumnName).Append(" nvarchar(max) NULL");
            b.Append(")");
            using (var cmd = new SqlCommand(b.ToString(), c, tx)) cmd.ExecuteNonQuery();
            BulkInsert(c, tx, name, t);
        }

        void SaveLedgersBulk(int partyId, string companyGuid, List<LedgerRec> rows)
        {
            var t = TextTable("n", "op", "cl", "g", "pa", "g1", "g2", "g3", "gst", "ad", "pin", "st", "rt");
            for (int i = 0; i < rows.Count; i++)
            {
                var l = rows[i];
                t.Rows.Add(i, l.Id, l.Name, l.OpBl, l.ClBl, l.Guid, l.Parents, l.PrimaryId.ToString(CultureInfo.InvariantCulture), l.SubId.ToString(CultureInfo.InvariantCulture),
                           l.SubToSubId.ToString(CultureInfo.InvariantCulture), Db(l.GstNo), Db(l.Address), Db(l.Pincode), Db(l.State), Db(l.RegType));
            }
            var newIds = new Dictionary<int, int>();
            int inserts = rows.Count(r => r.Id == 0), updates = rows.Count - inserts;
            Tx((c, tx) =>
            {
                CreateTextTemp(c, tx, "#led", t);
                int n;
                using (var cmd = Cmd(c, tx, "UPDATE m SET strCustomerName = s.n, decOpBl = s.op, decClBl = s.cl, strGUID = s.g, strParents = s.pa, PartyGUID = @cg, " +
                                            "iPrimaryGroupId = CAST(s.g1 AS int), iSubGroupId = CAST(s.g2 AS int), iSubToSubGroupId = CAST(s.g3 AS int), GSTNo = s.gst, LedgerAddress = s.ad, " +
                                            "Pincode = s.pin, StateName = s.st, strGstRegistrationType = s.rt FROM LedgerMaster m JOIN #led s ON m.iLedgerId = s.id WHERE s.id <> 0 AND m.iPartyId = @p",
                                            "@cg", companyGuid, "@p", partyId))
                    n = cmd.ExecuteNonQuery();
                if (n != updates) throw new InvalidOperationException(updates + " ledgers to update but " + n + " rows matched");
                if (inserts == 0) return;
                using (var cmd = new SqlCommand("CREATE TABLE #ledids (rn int NOT NULL, id int NOT NULL)", c, tx)) cmd.ExecuteNonQuery();
                // MERGE ... ON 1 = 0 only inserts; it is used because its OUTPUT can return the source row number with the new id
                using (var cmd = Cmd(c, tx, "MERGE INTO LedgerMaster AS m USING (SELECT * FROM #led WHERE id = 0) AS s ON 1 = 0 WHEN NOT MATCHED THEN " +
                                            "INSERT (strCustomerName, decOpBl, decClBl, strGUID, strParents, PartyGUID, iPrimaryGroupId, iSubGroupId, iSubToSubGroupId, iPartyId, GSTNo, LedgerAddress, Pincode, StateName, strGstRegistrationType) " +
                                            "VALUES (s.n, s.op, s.cl, s.g, s.pa, @cg, CAST(s.g1 AS int), CAST(s.g2 AS int), CAST(s.g3 AS int), @p, s.gst, s.ad, s.pin, s.st, s.rt) " +
                                            "OUTPUT s.rn, inserted.iLedgerId INTO #ledids (rn, id);", "@cg", companyGuid, "@p", partyId))
                    cmd.ExecuteNonQuery();
                using (var cmd = new SqlCommand("SELECT rn, id FROM #ledids", c, tx))
                using (var rd = cmd.ExecuteReader())
                    while (rd.Read()) newIds[rd.GetInt32(0)] = rd.GetInt32(1);
                if (newIds.Count != inserts) throw new InvalidOperationException(inserts + " ledgers to insert but " + newIds.Count + " ids came back");
            });
            foreach (var kv in newIds) rows[kv.Key].Id = kv.Value;
        }

        void SaveStockItemsBulk(int partyId, List<StockRec> rows)
        {
            var t = TextTable("n", "pa", "u", "q", "v", "g");
            for (int i = 0; i < rows.Count; i++)
            {
                var x = rows[i];
                t.Rows.Add(i, x.Id, x.Name, x.Parent, x.BaseUnits, x.ClosingQty, x.ClosingValue, x.Guid);
            }
            int inserts = rows.Count(r => r.Id == 0), updates = rows.Count - inserts;
            Tx((c, tx) =>
            {
                CreateTextTemp(c, tx, "#stk", t);
                int n;
                using (var cmd = Cmd(c, tx, "UPDATE m SET strItemName = s.n, strParent = s.pa, strBaseUnits = s.u, decClosingBalance = s.q, decClosingValue = s.v, strGUID = s.g " +
                                            "FROM StockItemMaster m JOIN #stk s ON m.iStockIdtemId = s.id WHERE s.id <> 0 AND m.iPartyId = @p", "@p", partyId))
                    n = cmd.ExecuteNonQuery();
                if (n != updates) throw new InvalidOperationException(updates + " stock items to update but " + n + " rows matched");
                if (inserts == 0) return;
                using (var cmd = Cmd(c, tx, "INSERT INTO StockItemMaster (strItemName, strParent, strBaseUnits, decClosingBalance, decClosingValue, iPartyId, strGUID) " +
                                            "SELECT n, pa, u, q, v, @p, g FROM #stk WHERE id = 0 ORDER BY rn", "@p", partyId))
                    n = cmd.ExecuteNonQuery();
                if (n != inserts) throw new InvalidOperationException(inserts + " stock items to insert but " + n + " were inserted");
            });
        }

        void SaveLedgersRowByRow(int partyId, string companyGuid, List<LedgerRec> rows)
        {
            const string cols = "strCustomerName = @n, decOpBl = @op, decClBl = @cl, strGUID = @g, strParents = @pa, PartyGUID = @cg, iPrimaryGroupId = @g1, iSubGroupId = @g2, " +
                                "iSubToSubGroupId = @g3, GSTNo = @gst, LedgerAddress = @ad, Pincode = @pin, StateName = @st, strGstRegistrationType = @rt";
            Tx((c, tx) =>
            {
                foreach (var l in rows)
                {
                    var args = new object[] { "@n", l.Name, "@op", l.OpBl, "@cl", l.ClBl, "@g", l.Guid, "@pa", l.Parents, "@cg", companyGuid, "@g1", l.PrimaryId, "@g2", l.SubId,
                                              "@g3", l.SubToSubId, "@gst", Db(l.GstNo), "@ad", Db(l.Address), "@pin", Db(l.Pincode), "@st", Db(l.State), "@rt", Db(l.RegType), "@p", partyId, "@id", l.Id };
                    if (l.Id == 0)
                    {
                        // the GST mapping columns (CGSTLedgerId, SGSTLedgerId, IGSTLedgerId) are left to the website
                        using (var cmd = Cmd(c, tx, "INSERT INTO LedgerMaster (strCustomerName, decOpBl, decClBl, strGUID, strParents, PartyGUID, iPrimaryGroupId, iSubGroupId, iSubToSubGroupId, " +
                                                    "iPartyId, GSTNo, LedgerAddress, Pincode, StateName, strGstRegistrationType) " +
                                                    "VALUES (@n, @op, @cl, @g, @pa, @cg, @g1, @g2, @g3, @p, @gst, @ad, @pin, @st, @rt); SELECT CAST(SCOPE_IDENTITY() AS int);", args))
                            l.Id = Convert.ToInt32(cmd.ExecuteScalar());
                    }
                    else
                    {
                        using (var cmd = Cmd(c, tx, "UPDATE LedgerMaster SET " + cols + " WHERE iLedgerId = @id AND iPartyId = @p", args))
                            cmd.ExecuteNonQuery();
                    }
                }
            });
        }

        public List<StockRec> StockItems(int partyId)
        {
            var o = new List<StockRec>();
            foreach (DataRow r in Query("SELECT iStockIdtemId, strItemName, strParent, strBaseUnits, decClosingBalance, decClosingValue, strGUID FROM StockItemMaster WHERE iPartyId = @p", "@p", partyId).Rows)
                o.Add(new StockRec { Id = I(r, "iStockIdtemId"), Name = S(r, "strItemName"), Parent = S(r, "strParent"), BaseUnits = S(r, "strBaseUnits"), ClosingQty = S(r, "decClosingBalance"), ClosingValue = S(r, "decClosingValue"), Guid = S(r, "strGUID") });
            return o;
        }

        void SaveStockItemsRowByRow(int partyId, List<StockRec> rows)
        {
            Tx((c, tx) =>
            {
                foreach (var x in rows)
                {
                    var args = new object[] { "@n", x.Name, "@pa", x.Parent, "@u", x.BaseUnits, "@q", x.ClosingQty, "@v", x.ClosingValue, "@g", x.Guid, "@p", partyId, "@id", x.Id };
                    string sql = x.Id == 0
                        ? "INSERT INTO StockItemMaster (strItemName, strParent, strBaseUnits, decClosingBalance, decClosingValue, iPartyId, strGUID) VALUES (@n, @pa, @u, @q, @v, @p, @g)"
                        : "UPDATE StockItemMaster SET strItemName = @n, strParent = @pa, strBaseUnits = @u, decClosingBalance = @q, decClosingValue = @v, strGUID = @g WHERE iStockIdtemId = @id AND iPartyId = @p";
                    using (var cmd = Cmd(c, tx, sql, args)) cmd.ExecuteNonQuery();
                }
            });
        }

        public Dictionary<int, OpClRec> OpCl(int partyId, int yearId)
        {
            var o = new Dictionary<int, OpClRec>();
            foreach (DataRow r in Query("SELECT iLedgerId, decOpBl, decClBl FROM LedgerOpClBalance WHERE iPartyId = @p AND iYearId = @y ORDER BY iOpClId", "@p", partyId, "@y", yearId).Rows)
            {
                int id = I(r, "iLedgerId");
                if (!o.ContainsKey(id)) o[id] = new OpClRec { LedgerId = id, Opening = Convert.ToDecimal(r["decOpBl"]), Closing = Convert.ToDecimal(r["decClBl"]) };
            }
            return o;
        }

        public void ReplaceOpCl(int partyId, int yearId, List<OpClRec> rows)
        {
            var t = new DataTable();
            t.Columns.Add("iPartyId", typeof(int));
            t.Columns.Add("iYearId", typeof(int));
            t.Columns.Add("iLedgerId", typeof(int));
            t.Columns.Add("decOpBl", typeof(decimal));
            t.Columns.Add("decClBl", typeof(decimal));
            foreach (var r in rows) t.Rows.Add(partyId, yearId, r.LedgerId, Math.Round(r.Opening, 2), Math.Round(r.Closing, 2));
            Tx((c, tx) =>
            {
                using (var cmd = Cmd(c, tx, "DELETE FROM LedgerOpClBalance WHERE iPartyId = @p AND iYearId = @y", "@p", partyId, "@y", yearId)) cmd.ExecuteNonQuery();
                BulkInsert(c, tx, "dbo.LedgerOpClBalance", t);
            });
        }

        // ------------------------------------------------------------ vouchers

        static void TempKeys(SqlConnection c, SqlTransaction tx, string name, string sqlType, IEnumerable<object> keys, Type clrType)
        {
            using (var cmd = new SqlCommand("CREATE TABLE " + name + " (k " + sqlType + " NOT NULL PRIMARY KEY)", c, tx)) cmd.ExecuteNonQuery();
            var t = new DataTable();
            t.Columns.Add("k", clrType);
            foreach (var k in keys.Distinct()) t.Rows.Add(k);
            BulkInsert(c, tx, name, t);
        }

        public HashSet<int> ReplaceVouchers(int partyId, int yearId, string companyGuid, ICollection<string> guids, List<VchLineRec> lines)
        {
            var affected = new HashSet<int>();
            var t = new DataTable();
            foreach (var col in new[] { "iLedgerId:i", "trnAccount:s", "vchType:s", "DRAmount:d", "CRAmount:d", "vchNo:s", "strVchDate:s", "decRunningBalance:d", "PartyGUID:s", "iYearId:i", "iPartyId:i", "strGUID:s", "iAlterId:i" })
            {
                var p = col.Split(':');
                t.Columns.Add(p[0], p[1] == "i" ? typeof(int) : p[1] == "d" ? typeof(decimal) : typeof(string));
            }
            foreach (var l in lines)
            {
                // decRunningBalance stays NULL until the running balance step fills it (a NULL marks "to recalculate")
                t.Rows.Add(l.LedgerId, l.Account, l.VchType, Math.Round(l.Dr, 2), Math.Round(l.Cr, 2), l.VchNo, l.DateText, DBNull.Value, companyGuid, yearId, partyId, l.Guid, ToInt(l.AlterId));
                affected.Add(l.LedgerId);
            }
            Tx((c, tx) =>
            {
                if (guids.Count > 0)
                {
                    TempKeys(c, tx, "#g", "varchar(100)", guids.Cast<object>(), typeof(string));
                    using (var cmd = Cmd(c, tx, "SELECT DISTINCT v.iLedgerId FROM VchHistory v JOIN #g ON v.strGUID = #g.k WHERE v.iPartyId = @p", "@p", partyId))
                    using (var rd = cmd.ExecuteReader())
                        while (rd.Read()) affected.Add(rd.GetInt32(0));
                    using (var cmd = Cmd(c, tx, "DELETE v FROM VchHistory v JOIN #g ON v.strGUID = #g.k WHERE v.iPartyId = @p", "@p", partyId)) cmd.ExecuteNonQuery();
                    using (var cmd = new SqlCommand("DROP TABLE #g", c, tx)) cmd.ExecuteNonQuery();
                }
                BulkInsert(c, tx, "dbo.VchHistory", t);
            });
            return affected;
        }

        public HashSet<string> VoucherGuidsOfYear(int partyId, int yearId)
        {
            var o = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DataRow r in Query("SELECT DISTINCT strGUID FROM VchHistory WHERE iPartyId = @p AND iYearId = @y AND strGUID IS NOT NULL AND strGUID <> ''", "@p", partyId, "@y", yearId).Rows)
                o.Add(S(r, "strGUID"));
            return o;
        }

        public HashSet<int> LedgersNeedingRunning(int partyId, int yearId)
        {
            var o = new HashSet<int>();
            foreach (DataRow r in Query("SELECT DISTINCT iLedgerId FROM VchHistory WHERE iPartyId = @p AND iYearId = @y AND decRunningBalance IS NULL", "@p", partyId, "@y", yearId).Rows)
                o.Add(I(r, "iLedgerId"));
            return o;
        }

        public List<RunLine> LinesOfLedgers(int partyId, int yearId, ICollection<int> ledgerIds)
        {
            var o = new List<RunLine>();
            if (ledgerIds.Count == 0) return o;
            using (var c = Open())
            using (var tx = c.BeginTransaction())
            {
                TempKeys(c, tx, "#l", "int", ledgerIds.Cast<object>(), typeof(int));
                using (var cmd = Cmd(c, tx, "SELECT v.iVchId, v.iLedgerId, v.strVchDate, v.DRAmount, v.CRAmount FROM VchHistory v JOIN #l ON v.iLedgerId = #l.k WHERE v.iPartyId = @p AND v.iYearId = @y", "@p", partyId, "@y", yearId))
                using (var rd = cmd.ExecuteReader())
                {
                    while (rd.Read())
                    {
                        var d = Dates.ParseVchText(rd.IsDBNull(2) ? "" : rd.GetString(2));
                        o.Add(new RunLine
                        {
                            VchId = rd.GetInt32(0), LedgerId = rd.GetInt32(1), Date = d.HasValue ? d.Value : DateTime.MinValue,
                            Dr = rd.IsDBNull(3) ? 0 : rd.GetDecimal(3), Cr = rd.IsDBNull(4) ? 0 : rd.GetDecimal(4),
                        });
                    }
                }
                tx.Commit();
            }
            return o;
        }

        public void SaveRunning(List<RunLine> lines)
        {
            if (lines.Count == 0) return;
            var t = new DataTable();
            t.Columns.Add("id", typeof(int));
            t.Columns.Add("bal", typeof(decimal));
            foreach (var l in lines) t.Rows.Add((int)l.VchId, Math.Round(l.Running, 2));
            Tx((c, tx) =>
            {
                using (var cmd = new SqlCommand("CREATE TABLE #r (id int NOT NULL PRIMARY KEY, bal decimal(16,2) NOT NULL)", c, tx)) cmd.ExecuteNonQuery();
                BulkInsert(c, tx, "#r", t);
                using (var cmd = Cmd(c, tx, "UPDATE v SET decRunningBalance = r.bal FROM VchHistory v JOIN #r r ON v.iVchId = r.id")) cmd.ExecuteNonQuery();
            });
        }

        // ------------------------------------------------------------ 1.7.14: non-accounting vouchers (proven exclusion)

        const string LineCols = "v.iVchId, v.strGUID, v.vchType, v.vchNo, v.strVchDate, v.iLedgerId, v.trnAccount, v.DRAmount, v.CRAmount, v.iAlterId";

        static List<ReconcileLine> ReadLines(SqlCommand cmd)
        {
            var o = new List<ReconcileLine>();
            using (var rd = cmd.ExecuteReader())
                while (rd.Read())
                    o.Add(new ReconcileLine
                    {
                        Id = rd.IsDBNull(0) ? 0 : Convert.ToInt64(rd.GetValue(0)), Guid = rd.IsDBNull(1) ? "" : rd.GetString(1).Trim(),
                        VchType = rd.IsDBNull(2) ? "" : rd.GetString(2).Trim(), VchNo = rd.IsDBNull(3) ? "" : Convert.ToString(rd.GetValue(3)).Trim(),
                        DateText = rd.IsDBNull(4) ? "" : rd.GetString(4).Trim(), LedgerId = rd.IsDBNull(5) ? 0 : Convert.ToInt32(rd.GetValue(5)),
                        Account = rd.IsDBNull(6) ? "" : rd.GetString(6).Trim(), Dr = rd.IsDBNull(7) ? 0 : Convert.ToDecimal(rd.GetValue(7)),
                        Cr = rd.IsDBNull(8) ? 0 : Convert.ToDecimal(rd.GetValue(8)), AlterId = rd.IsDBNull(9) ? 0 : Convert.ToInt64(rd.GetValue(9)),
                    });
            return o;
        }

        public Dictionary<string, string> VoucherTypesOfLedgers(int partyId, int yearId, ICollection<int> ledgerIds)
        {
            var o = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (ledgerIds.Count == 0) return o;
            using (var c = Open())
            using (var tx = c.BeginTransaction())
            {
                TempKeys(c, tx, "#l", "int", ledgerIds.Cast<object>(), typeof(int));
                using (var cmd = Cmd(c, tx, "SELECT DISTINCT v.strGUID, v.vchType FROM VchHistory v JOIN #l ON v.iLedgerId = #l.k " +
                                            "WHERE v.iPartyId = @p AND v.iYearId = @y AND v.strGUID IS NOT NULL AND v.strGUID <> ''", "@p", partyId, "@y", yearId))
                using (var rd = cmd.ExecuteReader())
                    while (rd.Read())
                    {
                        string g = rd.GetString(0).Trim();
                        if (!o.ContainsKey(g)) o[g] = rd.IsDBNull(1) ? "" : rd.GetString(1).Trim();
                    }
                tx.Commit();
            }
            return o;
        }

        public List<ReconcileLine> VoucherLinesOfGuids(int partyId, int yearId, ICollection<string> guids)
        {
            if (guids.Count == 0) return new List<ReconcileLine>();
            using (var c = Open())
            using (var tx = c.BeginTransaction())
            {
                TempKeys(c, tx, "#g", "varchar(100)", guids.Cast<object>(), typeof(string));
                List<ReconcileLine> o;
                using (var cmd = Cmd(c, tx, "SELECT " + LineCols + " FROM VchHistory v JOIN #g ON v.strGUID = #g.k WHERE v.iPartyId = @p AND v.iYearId = @y", "@p", partyId, "@y", yearId))
                    o = ReadLines(cmd);
                tx.Commit();
                return o;
            }
        }

        public HashSet<int> RemoveVouchersOfYear(int partyId, int yearId, ICollection<string> guids, int expectedLines)
        {
            var affected = new HashSet<int>();
            if (guids.Count == 0) return affected;
            Tx((c, tx) =>
            {
                TempKeys(c, tx, "#g", "varchar(100)", guids.Cast<object>(), typeof(string));
                using (var cmd = Cmd(c, tx, "SELECT DISTINCT v.iLedgerId FROM VchHistory v JOIN #g ON v.strGUID = #g.k WHERE v.iPartyId = @p AND v.iYearId = @y", "@p", partyId, "@y", yearId))
                using (var rd = cmd.ExecuteReader())
                    while (rd.Read()) affected.Add(rd.GetInt32(0));
                int n;
                using (var cmd = Cmd(c, tx, "DELETE v FROM VchHistory v JOIN #g ON v.strGUID = #g.k WHERE v.iPartyId = @p AND v.iYearId = @y", "@p", partyId, "@y", yearId))
                    n = cmd.ExecuteNonQuery();
                if (n != expectedLines)
                    throw new InvalidOperationException("Non-accounting removal stopped: " + n + " line(s) would be deleted, " + expectedLines + " expected (backed up). Nothing was deleted.");
                using (var cmd = new SqlCommand("DROP TABLE #g", c, tx)) cmd.ExecuteNonQuery();
            });
            return affected;
        }

        public Dictionary<int, decimal> YearMovement(int partyId, int yearId)
        {
            var o = new Dictionary<int, decimal>();
            foreach (DataRow r in Query("SELECT iLedgerId, SUM(ISNULL(DRAmount, 0) + ISNULL(CRAmount, 0)) AS m FROM VchHistory WHERE iPartyId = @p AND iYearId = @y GROUP BY iLedgerId", "@p", partyId, "@y", yearId).Rows)
                o[I(r, "iLedgerId")] = Convert.ToDecimal(r["m"]);
            return o;
        }

        public int VoucherLineCount(int partyId, int yearId)
        {
            return Convert.ToInt32(Scalar("SELECT COUNT(*) FROM VchHistory WHERE iPartyId = @p AND iYearId = @y", "@p", partyId, "@y", yearId));
        }

        // ------------------------------------------------------------ stock

        public void SaveDailyStock(int partyId, int yearId, DateTime day, decimal value)
        {
            Tx((c, tx) =>
            {
                using (var cmd = Cmd(c, tx, "DELETE FROM DailyStock WHERE iPartyId = @p AND iYearId = @y AND stockDate = @d; " +
                                            "INSERT INTO DailyStock (stockDate, decStockVelue, iPartyId, iYearId) VALUES (@d, @v, @p, @y)",
                                            "@p", partyId, "@y", yearId, "@d", day.Date, "@v", Math.Round(value, 3)))
                    cmd.ExecuteNonQuery();
            });
        }

        public DateTime? LastDailyStock(int partyId, int yearId)
        {
            var v = Scalar("SELECT MAX(stockDate) FROM DailyStock WHERE iPartyId = @p AND iYearId = @y", "@p", partyId, "@y", yearId);
            return v == null || v == DBNull.Value ? (DateTime?)null : Convert.ToDateTime(v);
        }

        public int VoucherGuidCount(int partyId, int yearId)
        {
            return Convert.ToInt32(Scalar("SELECT COUNT(DISTINCT strGUID) FROM VchHistory WHERE iPartyId = @p AND iYearId = @y AND strGUID IS NOT NULL AND strGUID <> ''", "@p", partyId, "@y", yearId));
        }

        public Dictionary<DateTime, decimal?> DailyStockOfYear(int partyId, int yearId)
        {
            var o = new Dictionary<DateTime, decimal?>();
            foreach (DataRow r in Query("SELECT stockDate, decStockVelue FROM DailyStock WHERE iPartyId = @p AND iYearId = @y", "@p", partyId, "@y", yearId).Rows)
            {
                var d = Convert.ToDateTime(r["stockDate"]).Date;
                decimal? v = r["decStockVelue"] == DBNull.Value ? (decimal?)null : Convert.ToDecimal(r["decStockVelue"]);
                o[d] = o.ContainsKey(d) ? null : v;     // a day stored twice is rewritten
            }
            return o;
        }

        public void SaveDailyStockDays(int partyId, int yearId, IDictionary<DateTime, decimal> days)
        {
            if (days.Count == 0) return;
            var t = new DataTable();
            t.Columns.Add("k", typeof(DateTime));
            t.Columns.Add("v", typeof(decimal));
            foreach (var kv in days) t.Rows.Add(kv.Key.Date, Math.Round(kv.Value, 3));
            Tx((c, tx) =>
            {
                using (var cmd = new SqlCommand("CREATE TABLE #ds (k date NOT NULL PRIMARY KEY, v decimal(38, 3) NOT NULL)", c, tx)) cmd.ExecuteNonQuery();
                BulkInsert(c, tx, "#ds", t);
                using (var cmd = Cmd(c, tx, "DELETE d FROM DailyStock d JOIN #ds s ON CAST(d.stockDate AS date) = s.k WHERE d.iPartyId = @p AND d.iYearId = @y; " +
                                            "INSERT INTO DailyStock (stockDate, decStockVelue, iPartyId, iYearId) SELECT k, v, @p, @y FROM #ds;", "@p", partyId, "@y", yearId))
                    cmd.ExecuteNonQuery();
            });
        }

        // ------------------------------------------------------------ push

        sealed class PushTables
        {
            public string Header, Items, Gst, Upload, NumberCol, DateCol, PartyCol, AmountCol;
            /// <summary>1.4: Other Charges lines of a sales invoice (optional table, see balantro-sales-invoice.sql).</summary>
            public string Charges;
            public bool HasIsDelete, UploadHasUpdatedAt = true;
        }

        static PushTables Tables(string kind)
        {
            switch (kind)
            {
                case PushKind.Sales: return new PushTables { Header = "sales_transactions", Items = "sales_transaction_items", Gst = "SalesCustomGst", Upload = "bulk_sales_uploads", NumberCol = "invoice_no", DateCol = "date", PartyCol = "party_name", AmountCol = "total_amount", Charges = "sales_transaction_charges" };
                case PushKind.Purchase: return new PushTables { Header = "purchase_transactions", Items = "purchase_transaction_items", Gst = "PurchaseCustomGst", Upload = "bulk_purchase_uploads", NumberCol = "invoice_no", DateCol = "date", PartyCol = "party_name", AmountCol = "total_amount" };
                case PushKind.CreditNote: return new PushTables { Header = "credit_note_transactions", Items = "credit_note_transaction_items", Gst = "CreditNoteCustomGst", Upload = "bulk_credit_note_uploads", UploadHasUpdatedAt = false, NumberCol = "note_no", DateCol = "note_date", PartyCol = "party_name", AmountCol = "total_amount", HasIsDelete = true };
                case PushKind.DebitNote: return new PushTables { Header = "debit_note_transactions", Items = "debit_note_transaction_items", Gst = "DebitNoteCustomGst", Upload = "bulk_debit_note_uploads", UploadHasUpdatedAt = false, NumberCol = "note_no", DateCol = "note_date", PartyCol = "party_name", AmountCol = "total_amount", HasIsDelete = true };
                case PushKind.Journal: return new PushTables { Header = "journal_transactions", Items = "journal_transaction_items", Upload = "bulk_journal_uploads", NumberCol = "journal_no", DateCol = "date", PartyCol = "narration", AmountCol = "total_debit", HasIsDelete = true };
                case PushKind.Bank: return new PushTables { Header = "bank_transactions", Upload = "bulk_bank_uploads", NumberCol = "ref_no", DateCol = "txn_date", PartyCol = "ledger_name", AmountCol = "amount" };
                case PushKind.Ledger: return new PushTables { Header = "ledgers", NumberCol = "Name", DateCol = "created_at", PartyCol = "Parent", AmountCol = "OpeningBalance" };
            }
            throw new ArgumentException("Unknown kind " + kind);
        }

        // ---- which optional columns exist (push results, run log): read once, then pull and push adapt to them

        HashSet<string> cols;

        bool Has(string table, string col)
        {
            if (cols == null)
            {
                var h = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (DataRow r in Query("SELECT TABLE_NAME, COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'dbo'").Rows)
                    h.Add(S(r, "TABLE_NAME") + "." + S(r, "COLUMN_NAME"));
                cols = h;
            }
            return cols.Contains(table + "." + col);
        }

        /// <summary>The push result columns that exist on a table (all optional; see 01-balantro-connector-additions.sql).</summary>
        bool Full(PushTables pt) { return Has(pt.Header, "sync_error") && Has(pt.Header, "push_attempts"); }
        bool LogOn { get { return Has("TallyConnectorRun", "id") && Has("TallyConnectorRunItem", "run_id"); } }

        /// <summary>1.5: the start of sync_error when someone asked for the entry to be sent again (website Tally Sync page)</summary>
        public const string RetryMark = "Retry requested";
        /// <summary>1.7.16: the start of sync_error written by the website when a failed entry was corrected (website v21.x 12-12-2026)</summary>
        public const string CorrectedMark = "Corrected on";

        string Filter(string kind, PushTables pt, bool failedOnly)
        {
            bool full = Has(pt.Header, "sync_error");
            if (kind == PushKind.Ledger)
            {
                if (!full) return failedOnly ? "1 = 0" : "iPartyId = @p AND IsActive = 1";
                // 1.7.16: waiting = no reason in sync_error. An entry with a reason (also an old "Retry requested" mark or the website's
                // "Corrected on" mark) is failed until the Refresh of failed entries returns it to Pending or an approved retry sends it.
                return failedOnly ? "iPartyId = @p AND IsActive = 1 AND sync_error IS NOT NULL"
                                  : "iPartyId = @p AND IsActive = 1 AND sync_error IS NULL";
            }
            if (failedOnly && !full) return "1 = 0";
            // 1.4.1: a refused push keeps status 'saved' (it stays in the portal's TM list, editable, and is sent again by the
            // next Push); "failed" = saved with a reason in sync_error. 'Failed' rows written by 1.4.0 are still listed here.
            string del = pt.HasIsDelete ? " AND ISNULL(is_delete, 0) = 0" : "";
            if (failedOnly) return "iPartyId = @p AND (status = 'Failed' OR (status = 'saved' AND sync_error IS NOT NULL))" + del;
            // 1.5: an entry whose last push failed is not sent again by a normal Push: only on an explicit retry (tab 4
            // "Retry", or "Retry" on the website's Tally Sync page, which writes "Retry requested ..." into sync_error)
            // 1.7.16: a reason in sync_error (also "Retry requested" / "Corrected on") = failed, not waiting: Push never sent those
            // (1.7.0), so counting them as Pending made the Connector and the website disagree. The Refresh of failed entries
            // returns corrected ones to Pending (sync_error NULL).
            if (full) return "iPartyId = @p AND status = 'saved' AND sync_error IS NULL" + del;
            return "iPartyId = @p AND status = 'saved'" + del;
        }

        public DataSet LoadPush(string kind, int partyId, bool failedOnly)
        {
            var pt = Tables(kind);
            var ds = new DataSet();
            string where = Filter(kind, pt, failedOnly);
            var h = Query("SELECT * FROM " + pt.Header + " WHERE " + where + " ORDER BY id", "@p", partyId);
            h.TableName = "Header";
            ds.Tables.Add(h);
            var items = pt.Items != null
                ? Query("SELECT i.* FROM " + pt.Items + " i WHERE i.transaction_id IN (SELECT id FROM " + pt.Header + " WHERE " + where + ")", "@p", partyId)
                : new DataTable();
            items.TableName = "Items";
            ds.Tables.Add(items);
            var gst = pt.Gst != null
                ? Query("SELECT g.* FROM " + pt.Gst + " g WHERE g.transaction_id IN (SELECT id FROM " + pt.Header + " WHERE " + where + ")", "@p", partyId)
                : new DataTable();
            gst.TableName = "Gst";
            ds.Tables.Add(gst);
            var charges = pt.Charges != null && Has(pt.Charges, "transaction_id")
                ? Query("SELECT c.* FROM " + pt.Charges + " c WHERE c.transaction_id IN (SELECT id FROM " + pt.Header + " WHERE " + where + ")", "@p", partyId)
                : new DataTable();
            charges.TableName = "Charges";
            ds.Tables.Add(charges);
            return ds;
        }

        public Dictionary<string, int[]> PushCounts(int partyId)
        {
            var o = new Dictionary<string, int[]>();
            foreach (var k in PushKind.All)
            {
                var pt = Tables(k);
                int waiting = Convert.ToInt32(Scalar("SELECT COUNT(*) FROM " + pt.Header + " WHERE " + Filter(k, pt, false), "@p", partyId));
                int failed = Convert.ToInt32(Scalar("SELECT COUNT(*) FROM " + pt.Header + " WHERE " + Filter(k, pt, true), "@p", partyId));
                o[k] = new[] { waiting, failed };
            }
            return o;
        }

        /// <summary>
        /// Writes the result of one entry. Only columns that exist are written. Without the sync_error column a failed
        /// entry keeps its status 'saved' (as the old connector did) and the reason is only in the logs.
        /// </summary>
        public void SavePushResult(string kind, long id, PushOutcome o)
        {
            var pt = Tables(kind);
            bool ok = o.Status == "Synced";
            bool full = Has(pt.Header, "sync_error");
            var set = new List<string>();
            var args = new List<object> { "@id", id };
            if (kind == PushKind.Ledger)
            {
                if (ok) set.Add("IsActive = 0");
            }
            else
            {
                if (ok) set.Add("status = 'Synced'");
                else set.Add("status = 'saved'");   // 1.4.1: never 'Failed' - the entry stays in TM to be corrected and sent again
            }
            Action<string, string, object> opt = (col, p, v) => { if (Has(pt.Header, col)) { set.Add(col + " = " + p); args.Add(p); args.Add(v); } };
            opt("tally_guid", "@g", ok ? Db(o.TallyGuid) : null);
            opt("tally_master_id", "@m", ok && o.TallyMasterId > 0 ? (object)o.TallyMasterId : null);
            if (kind != PushKind.Ledger) opt("tally_vch_no", "@n", ok ? Db(o.TallyVchNo) : null);
            opt("sync_error", "@e", ok ? null : Db(o.Error));
            if (Has(pt.Header, "pushed_on")) set.Add("pushed_on = SYSDATETIME()");
            if (Has(pt.Header, "push_attempts")) set.Add("push_attempts = ISNULL(push_attempts, 0) + 1");
            if (set.Count == 0) return;          // basic mode and a failure: nothing to record in the table
            if (Has(pt.Header, "updated_at")) set.Add("updated_at = GETDATE()");
            string guard = kind == PushKind.Ledger ? "IsActive = 1" : "status IN ('saved', 'Failed')";
            Exec("UPDATE " + pt.Header + " SET " + string.Join(", ", set) + " WHERE id = @id AND " + guard, args.ToArray());
        }

        public void RecountUploads(string kind, int partyId)
        {
            var pt = Tables(kind);
            if (pt.Upload == null) return;
            // only the uploads of entries that were just synced (pushed_on, or else any upload of the client)
            string which = Has(pt.Header, "pushed_on")
                ? "(SELECT CONVERT(varchar(100), upload_id) FROM " + pt.Header + " WHERE iPartyId = @p AND pushed_on >= DATEADD(hour, -6, SYSDATETIME()))"
                : "(SELECT CONVERT(varchar(100), upload_id) FROM " + pt.Header + " WHERE iPartyId = @p AND status = 'Synced')";
            Exec("UPDATE u SET " +
                 "synced = (SELECT COUNT(*) FROM " + pt.Header + " x WHERE CONVERT(varchar(100), x.upload_id) = CONVERT(varchar(100), u.id) AND x.status = 'Synced'), " +
                 "saved = (SELECT COUNT(*) FROM " + pt.Header + " x WHERE CONVERT(varchar(100), x.upload_id) = CONVERT(varchar(100), u.id) AND x.status = 'saved')" +
                 (Has(pt.Upload, "updated_at") ? ", updated_at = SYSDATETIME() " : " ") +
                 "FROM " + pt.Upload + " u WHERE u.iPartyId = @p AND CONVERT(varchar(100), u.id) IN " + which, "@p", partyId);
        }

        // ------------------------------------------------------------ login check

        public OperatorInfo Operator(long userId, int partyId)
        {
            var t = Query("SELECT u.type, u.role, u.is_active, CASE WHEN u.deleted_at IS NULL THEN 0 ELSE 1 END AS deleted, " +
                          "CASE WHEN EXISTS (SELECT 1 FROM clients_data_entry_operators a WHERE a.client_id = @p AND a.data_entry_operator_id = u.id) THEN 1 ELSE 0 END AS assigned " +
                          "FROM users u WHERE u.id = @u", "@u", userId, "@p", (long)partyId);
            if (t.Rows.Count == 0) return new OperatorInfo();
            var r = t.Rows[0];
            return new OperatorInfo
            {
                Exists = true, Type = S(r, "type"), Role = I(r, "role"),
                IsActive = r["is_active"] != DBNull.Value && Convert.ToBoolean(r["is_active"]) && I(r, "deleted") == 0,
                AssignedToParty = I(r, "assigned") == 1,
            };
        }

        // ------------------------------------------------------------ 1.5.2: delete one financial year's pulled data

        /// <summary>Tables whose rows of one client and year are deleted (in this order). Nothing else is deleted.</summary>
        static readonly string[] YearTables = { "DailyStock", "LedgerOpClBalance", "VchHistory" };
        /// <summary>Year tables the connector does not write: counted for the preview, never deleted.</summary>
        static readonly string[] YearTablesKept = { "BalanceSheetData", "PandLAccount", "ClosingStock" };
        static readonly string[] ClearLogCols = { "iPartyId", "iYearId", "iDailyStockDeleted", "iVchHistoryDeleted", "iLedgerOpClBalanceDeleted",
                                                  "iYearMasterDeleted", "iDeletedBy", "dtDeletedOn", "strIPAddress", "strRemarks" };

        public YearDataCounts YearDataPreview(int partyId, int yearId, long ownRunId)
        {
            cols = null;   // read the table list again: the database may have changed since the connector started
            var all = new Dictionary<int, YearDataCounts>();
            foreach (DataRow r in Query("SELECT iYearId, strYear, isCurrentYear, iVchAlterID, decOpeninStockAmount, decClosingStockAmount FROM YearMaster WHERE iPartyId = @p ORDER BY strYear",
                                        "@p", partyId).Rows)
            {
                var y = new YearDataCounts
                {
                    PartyId = partyId, YearId = I(r, "iYearId"), StrYear = S(r, "strYear"), IsCurrent = I(r, "isCurrentYear") == 1,
                    VchAlterId = L(r, "iVchAlterID"), OpeningStock = Dn(r, "decOpeninStockAmount"), ClosingStock = Dn(r, "decClosingStockAmount"),
                };
                all[y.YearId] = y;
            }
            YearDataCounts res;
            if (!all.TryGetValue(yearId, out res))
                throw new InvalidOperationException("YearMaster row " + yearId + " does not belong to client " + partyId + " (nothing was changed).");

            YearDataCounts x;
            foreach (DataRow r in Query("SELECT iYearId, COUNT(*) AS n, COUNT(DISTINCT strGUID) AS g FROM VchHistory WHERE iPartyId = @p AND iYearId IS NOT NULL GROUP BY iYearId", "@p", partyId).Rows)
                if (all.TryGetValue(I(r, "iYearId"), out x)) { x.VchLines = I(r, "n"); x.Vouchers = I(r, "g"); }
            foreach (DataRow r in Query("SELECT iYearId, COUNT(*) AS n FROM LedgerOpClBalance WHERE iPartyId = @p GROUP BY iYearId", "@p", partyId).Rows)
                if (all.TryGetValue(I(r, "iYearId"), out x)) x.OpClRows = I(r, "n");
            foreach (DataRow r in Query("SELECT iYearId, COUNT(*) AS n FROM DailyStock WHERE iPartyId = @p GROUP BY iYearId", "@p", partyId).Rows)
                if (all.TryGetValue(I(r, "iYearId"), out x)) x.DailyStockRows = I(r, "n");
            // kept tables: counted only (the table names are constants, never data)
            foreach (var t in YearTablesKept)
            {
                if (!Has(t, "iPartyId") || !Has(t, "iYearId")) continue;
                int n = Convert.ToInt32(Scalar("SELECT COUNT(*) FROM dbo.[" + t + "] WHERE iPartyId = @p AND iYearId = @y", "@p", partyId, "@y", yearId));
                if (t == "BalanceSheetData") res.BalanceSheetRows = n; else if (t == "PandLAccount") res.PandLRows = n; else res.ClosingStockRows = n;
            }
            foreach (var y in all.Values) if (y.YearId != yearId) res.OtherYears.Add(y);

            DeleteBlockers(partyId, ownRunId, res.Blocking);
            res.TakenAt = DateTime.Now;
            return res;
        }

        /// <summary>
        /// 1.5.2: what blocks a deletion (both kinds): a login that cannot read the definitions, a foreign key to or an
        /// enabled trigger on the tables, no audit table, another connector action running for the client.
        /// </summary>
        void DeleteBlockers(int partyId, long ownRunId, List<string> into)
        {
            foreach (var t in YearTables.Concat(new[] { "YearMaster" }))
                if (Convert.ToInt32(Scalar("SELECT ISNULL(HAS_PERMS_BY_NAME(N'dbo." + t + "', 'OBJECT', 'VIEW DEFINITION'), 0)")) != 1)
                    into.Add("The database login cannot see the definition of " + t + " (VIEW DEFINITION), so its foreign keys and triggers cannot be checked. " +
                             "A database administrator can grant it: GRANT VIEW DEFINITION ON dbo." + t + " TO <the connector's SQL login or role>.");
            foreach (DataRow r in Query("SELECT OBJECT_NAME(fk.parent_object_id) AS child, fk.name, OBJECT_NAME(fk.referenced_object_id) AS parent FROM sys.foreign_keys fk " +
                                        "WHERE fk.referenced_object_id IN (OBJECT_ID(N'dbo.VchHistory'), OBJECT_ID(N'dbo.LedgerOpClBalance'), OBJECT_ID(N'dbo.DailyStock'))").Rows)
                into.Add("Table " + S(r, "child") + " refers to " + S(r, "parent") + " (foreign key " + S(r, "name") + "): its rows would have to be checked first. Nothing is deleted.");
            foreach (DataRow r in Query("SELECT OBJECT_NAME(parent_id) AS t, name FROM sys.triggers WHERE is_disabled = 0 AND parent_id IN " +
                                        "(OBJECT_ID(N'dbo.VchHistory'), OBJECT_ID(N'dbo.LedgerOpClBalance'), OBJECT_ID(N'dbo.DailyStock'), OBJECT_ID(N'dbo.YearMaster'))").Rows)
                into.Add("Table " + S(r, "t") + " has the trigger " + S(r, "name") + ", which could change other data on a delete. Nothing is deleted.");
            string audit = ClearLogProblem();
            if (audit != null) into.Add("The audit log cannot be written (" + audit + "): a deletion could not be logged, so it is refused. Run sql\\10-clear-data-log.sql.");
            if (LogOn && Convert.ToInt32(Scalar("SELECT COUNT(*) FROM TallyConnectorRun WHERE iPartyId = @p AND status = N'Running' AND id <> @own AND started_on > DATEADD(hour, -6, SYSDATETIME())",
                                                "@p", partyId, "@own", ownRunId)) > 0)
                into.Add("Another connector action is running for this client (run log status Running, started in the last 6 hours). Wait for it to end. " +
                         "(A connector closed or stopped during an action leaves its run as Running: it stops blocking 6 hours after it started.)");
        }

        public YearDeleteResult DeleteYearData(YearDataCounts e, YearDeleteAudit who, string remarks)
        {
            if (e == null || e.YearId <= 0 || e.PartyId <= 0 || string.IsNullOrEmpty(e.StrYear)) throw new ArgumentException("No preview of the year to delete.");
            var res = new YearDeleteResult();
            // One batch, one transaction. XACT_ABORT: any error (or THROW) rolls everything back. No TRUNCATE.
            const string sql =
                "SET XACT_ABORT ON; " +
                "DECLARE @old int, @v int, @o int, @d int, @n int; " +
                "SELECT @old = iVchAlterID FROM YearMaster WITH (UPDLOCK, HOLDLOCK) WHERE iYearId = @y AND iPartyId = @p AND strYear = @s; " +
                "IF @@ROWCOUNT <> 1 THROW 51001, 'The YearMaster row of this client and year was not found or changed. Nothing was deleted.', 1; " +
                "IF @old <> @ea THROW 51002, 'The voucher checkpoint of this year changed after the preview (a pull ran). Nothing was deleted; preview again.', 1; " +
                "SELECT @v = COUNT(*) FROM VchHistory WITH (UPDLOCK, HOLDLOCK) WHERE iPartyId = @p AND iYearId = @y; " +
                "SELECT @o = COUNT(*) FROM LedgerOpClBalance WITH (UPDLOCK, HOLDLOCK) WHERE iPartyId = @p AND iYearId = @y; " +
                "SELECT @d = COUNT(*) FROM DailyStock WITH (UPDLOCK, HOLDLOCK) WHERE iPartyId = @p AND iYearId = @y; " +
                "IF @v <> @ev OR @o <> @eo OR @d <> @ed THROW 51003, 'The number of rows of this year changed after the preview. Nothing was deleted; preview again.', 1; " +
                "DELETE FROM DailyStock WHERE iPartyId = @p AND iYearId = @y; SET @n = @@ROWCOUNT; " +
                "IF @n <> @d THROW 51004, 'DailyStock: the deleted row count differs from the count. Rolled back.', 1; " +
                "DELETE FROM LedgerOpClBalance WHERE iPartyId = @p AND iYearId = @y; SET @n = @@ROWCOUNT; " +
                "IF @n <> @o THROW 51005, 'LedgerOpClBalance: the deleted row count differs from the count. Rolled back.', 1; " +
                "DELETE FROM VchHistory WHERE iPartyId = @p AND iYearId = @y; SET @n = @@ROWCOUNT; " +
                "IF @n <> @v THROW 51006, 'VchHistory: the deleted row count differs from the count. Rolled back.', 1; " +
                "UPDATE YearMaster SET iVchAlterID = 0 WHERE iYearId = @y AND iPartyId = @p AND strYear = @s; " +
                "IF @@ROWCOUNT <> 1 THROW 51007, 'YearMaster: the checkpoint could not be reset. Rolled back.', 1; " +
                "INSERT INTO dbo.ClearDataLog (iPartyId, iYearId, iDailyStockDeleted, iVchHistoryDeleted, iLedgerOpClBalanceDeleted, iYearMasterDeleted, iDeletedBy, dtDeletedOn, strIPAddress, strRemarks) " +
                "VALUES (@p, @y, @d, @v, @o, 0, @who, GETDATE(), @ip, @rm); " +
                "SELECT @old AS oldAlter, @v AS v, @o AS o, @d AS d, CAST(SCOPE_IDENTITY() AS bigint) AS logId;";
            Tx((c, tx) =>
            {
                using (var cmd = Cmd(c, tx, sql, "@p", e.PartyId, "@y", e.YearId, "@s", e.StrYear, "@ea", ToInt(e.VchAlterId),
                                     "@ev", e.VchLines, "@eo", e.OpClRows, "@ed", e.DailyStockRows,
                                     "@who", WhoId(who), "@ip", Cut(who == null ? "" : who.IpAddress, 50), "@rm", Cut(remarks, 1000)))
                using (var rd = cmd.ExecuteReader())
                {
                    if (!rd.Read()) throw new InvalidOperationException("The deletion returned no result; it was rolled back.");
                    res.OldVchAlterId = Convert.ToInt64(rd["oldAlter"]);
                    res.VchLines = Convert.ToInt32(rd["v"]);
                    res.OpClRows = Convert.ToInt32(rd["o"]);
                    res.DailyStockRows = Convert.ToInt32(rd["d"]);
                    res.LogId = rd["logId"] == DBNull.Value ? 0 : Convert.ToInt64(rd["logId"]);
                }
            });
            return res;
        }

        // ------------------------------------------------------------ 1.5.2: Full Data Delete (ALL years of one client)

        static readonly string[] FmTables = { "sales_transactions", "purchase_transactions", "credit_note_transactions", "debit_note_transactions", "bank_transactions", "journal_transactions" };
        static readonly string[] MasterTables = { "LedgerMaster", "GroupMaster", "StockItemMaster" };

        int CountOf(string table, int partyId)
        {
            if (!Has(table, "iPartyId")) return -1;
            return Convert.ToInt32(Scalar("SELECT COUNT(*) FROM dbo.[" + table + "] WHERE iPartyId = @p", "@p", partyId));
        }

        public ClientDataCounts ClientDataPreview(int partyId, long ownRunId)
        {
            cols = null;
            var res = new ClientDataCounts { PartyId = partyId };
            var name = Scalar("SELECT name FROM users WHERE id = @p", "@p", partyId);
            res.ClientName = name == null || name == DBNull.Value ? "" : Convert.ToString(name);
            var byId = new Dictionary<int, YearDataCounts>();
            foreach (DataRow r in Query("SELECT iYearId, strYear, isCurrentYear, iVchAlterID, decOpeninStockAmount, decClosingStockAmount FROM YearMaster WHERE iPartyId = @p ORDER BY strYear", "@p", partyId).Rows)
            {
                var y = new YearDataCounts
                {
                    PartyId = partyId, YearId = I(r, "iYearId"), StrYear = S(r, "strYear"), IsCurrent = I(r, "isCurrentYear") == 1,
                    VchAlterId = L(r, "iVchAlterID"), OpeningStock = Dn(r, "decOpeninStockAmount"), ClosingStock = Dn(r, "decClosingStockAmount"),
                };
                res.Years.Add(y);
                byId[y.YearId] = y;
            }
            YearDataCounts x;
            foreach (DataRow r in Query("SELECT ISNULL(iYearId, -1) AS iYearId, COUNT(*) AS n, COUNT(DISTINCT strGUID) AS g FROM VchHistory WHERE iPartyId = @p GROUP BY ISNULL(iYearId, -1)", "@p", partyId).Rows)
            {
                int n = I(r, "n");
                res.VchLines += n;
                if (byId.TryGetValue(I(r, "iYearId"), out x)) { x.VchLines = n; x.Vouchers = I(r, "g"); } else res.OrphanVchLines += n;
            }
            res.Vouchers = Convert.ToInt32(Scalar("SELECT COUNT(DISTINCT strGUID) FROM VchHistory WHERE iPartyId = @p", "@p", partyId));
            foreach (DataRow r in Query("SELECT iYearId, COUNT(*) AS n FROM LedgerOpClBalance WHERE iPartyId = @p GROUP BY iYearId", "@p", partyId).Rows)
            {
                int n = I(r, "n");
                res.OpClRows += n;
                if (byId.TryGetValue(I(r, "iYearId"), out x)) x.OpClRows = n; else res.OrphanOpClRows += n;
            }
            foreach (DataRow r in Query("SELECT iYearId, COUNT(*) AS n FROM DailyStock WHERE iPartyId = @p GROUP BY iYearId", "@p", partyId).Rows)
            {
                int n = I(r, "n");
                res.DailyStockRows += n;
                if (byId.TryGetValue(I(r, "iYearId"), out x)) x.DailyStockRows = n; else res.OrphanDailyStockRows += n;
            }
            res.YearsChecksum = Convert.ToInt32(Scalar("SELECT ISNULL(CHECKSUM_AGG(CHECKSUM(iYearId, iVchAlterID)), 0) FROM YearMaster WHERE iPartyId = @p", "@p", partyId));
            foreach (var t in YearTablesKept) res.Kept[t] = CountOf(t, partyId);
            foreach (var t in MasterTables) res.Kept[t] = CountOf(t, partyId);
            foreach (var t in FmTables) res.Kept[t] = CountOf(t, partyId);
            if (res.Years.Count == 0 && res.VchLines + res.OpClRows + res.DailyStockRows == 0)
                res.Blocking.Add("This client has no pulled data and no financial years: there is nothing to delete.");
            DeleteBlockers(partyId, ownRunId, res.Blocking);
            res.TakenAt = DateTime.Now;
            return res;
        }

        public YearDeleteResult DeleteClientData(ClientDataCounts e, YearDeleteAudit who, string remarks)
        {
            if (e == null || e.PartyId <= 0) throw new ArgumentException("No preview of the client to delete.");
            var res = new YearDeleteResult();
            // One batch, one transaction, only rows WHERE iPartyId = @p. No TRUNCATE. Masters, FM entries and the YearMaster rows stay.
            const string sql =
                "SET XACT_ABORT ON; " +
                "DECLARE @ny int, @ck int, @v int, @o int, @d int, @n int; " +
                "SELECT @ny = COUNT(*), @ck = ISNULL(CHECKSUM_AGG(CHECKSUM(iYearId, iVchAlterID)), 0) FROM YearMaster WITH (UPDLOCK, HOLDLOCK) WHERE iPartyId = @p; " +
                "IF @ny <> @eny OR @ck <> @eck THROW 52001, 'The financial years of this client or their checkpoints changed after the preview (a pull or a year was added). Nothing was deleted; preview again.', 1; " +
                "SELECT @v = COUNT(*) FROM VchHistory WITH (UPDLOCK, HOLDLOCK) WHERE iPartyId = @p; " +
                "SELECT @o = COUNT(*) FROM LedgerOpClBalance WITH (UPDLOCK, HOLDLOCK) WHERE iPartyId = @p; " +
                "SELECT @d = COUNT(*) FROM DailyStock WITH (UPDLOCK, HOLDLOCK) WHERE iPartyId = @p; " +
                "IF @v <> @ev OR @o <> @eo OR @d <> @ed THROW 52002, 'The number of rows of this client changed after the preview. Nothing was deleted; preview again.', 1; " +
                "DELETE FROM DailyStock WHERE iPartyId = @p; SET @n = @@ROWCOUNT; " +
                "IF @n <> @d THROW 52003, 'DailyStock: the deleted row count differs from the count. Rolled back.', 1; " +
                "DELETE FROM LedgerOpClBalance WHERE iPartyId = @p; SET @n = @@ROWCOUNT; " +
                "IF @n <> @o THROW 52004, 'LedgerOpClBalance: the deleted row count differs from the count. Rolled back.', 1; " +
                "DELETE FROM VchHistory WHERE iPartyId = @p; SET @n = @@ROWCOUNT; " +
                "IF @n <> @v THROW 52005, 'VchHistory: the deleted row count differs from the count. Rolled back.', 1; " +
                "UPDATE YearMaster SET iVchAlterID = 0 WHERE iPartyId = @p; SET @n = @@ROWCOUNT; " +
                "IF @n <> @ny THROW 52006, 'YearMaster: not every checkpoint of the client could be reset. Rolled back.', 1; " +
                "INSERT INTO dbo.ClearDataLog (iPartyId, iYearId, iDailyStockDeleted, iVchHistoryDeleted, iLedgerOpClBalanceDeleted, iYearMasterDeleted, iDeletedBy, dtDeletedOn, strIPAddress, strRemarks) " +
                "VALUES (@p, 0, @d, @v, @o, 0, @who, GETDATE(), @ip, @rm); " +
                "SELECT @ny AS years, @v AS v, @o AS o, @d AS d, CAST(SCOPE_IDENTITY() AS bigint) AS logId;";
            Tx((c, tx) =>
            {
                using (var cmd = Cmd(c, tx, sql, "@p", e.PartyId, "@eny", e.Years.Count, "@eck", e.YearsChecksum,
                                     "@ev", e.VchLines, "@eo", e.OpClRows, "@ed", e.DailyStockRows,
                                     "@who", WhoId(who), "@ip", Cut(who == null ? "" : who.IpAddress, 50), "@rm", Cut(remarks, 1000)))
                using (var rd = cmd.ExecuteReader())
                {
                    if (!rd.Read()) throw new InvalidOperationException("The deletion returned no result; it was rolled back.");
                    res.YearsReset = Convert.ToInt32(rd["years"]);
                    res.VchLines = Convert.ToInt32(rd["v"]);
                    res.OpClRows = Convert.ToInt32(rd["o"]);
                    res.DailyStockRows = Convert.ToInt32(rd["d"]);
                    res.LogId = rd["logId"] == DBNull.Value ? 0 : Convert.ToInt64(rd["logId"]);
                }
            });
            return res;
        }

        public void LogYearDeleteAttempt(int partyId, int yearId, YearDeleteAudit who, string remarks)
        {
            Exec("INSERT INTO dbo.ClearDataLog (iPartyId, iYearId, iDailyStockDeleted, iVchHistoryDeleted, iLedgerOpClBalanceDeleted, iYearMasterDeleted, iDeletedBy, dtDeletedOn, strIPAddress, strRemarks) " +
                 "VALUES (@p, @y, 0, 0, 0, 0, @who, GETDATE(), @ip, @rm)",
                 "@p", partyId, "@y", yearId, "@who", WhoId(who), "@ip", Cut(who == null ? "" : who.IpAddress, 50), "@rm", Cut(remarks, 1000));
        }

        /// <summary>
        /// 1.5.2.2: null when the audit table can be written exactly as the deletions write it (dbo.ClearDataLog with all its
        /// columns, INSERT permission); otherwise the reason, with the database name. It reads only (TOP 0).
        /// </summary>
        public string ClearLogProblem()
        {
            string db = "?";
            try
            {
                db = Convert.ToString(Scalar("SELECT DB_NAME()"));
                Scalar("SELECT COUNT(*) FROM (SELECT TOP 0 iLogId, " + string.Join(", ", ClearLogCols) + " FROM dbo.ClearDataLog) x");
                if (Convert.ToInt32(Scalar("SELECT ISNULL(HAS_PERMS_BY_NAME(N'dbo.ClearDataLog', 'OBJECT', 'INSERT'), 0)")) != 1)
                    return "the database login may not INSERT into dbo.ClearDataLog in database " + db;
                return null;
            }
            catch (SqlException ex)
            {
                return "dbo.ClearDataLog in database " + db + ": " + ex.Message;
            }
        }

        /// <summary>ClearDataLog.iDeletedBy is an int: the Balantro users.id, or NULL when it does not fit.</summary>
        static object WhoId(YearDeleteAudit who)
        {
            if (who == null || who.UserId <= 0 || who.UserId > int.MaxValue) return null;
            return (int)who.UserId;
        }

        static string Cut(string v, int max) { v = v ?? ""; return v.Length <= max ? v : v.Substring(0, max); }

        // ------------------------------------------------------------ run log (optional tables)

        public long StartRun(int partyId, string action, string detail, long userId, string userEmail)
        {
            if (!LogOn) return 0;
            bool who = Has("TallyConnectorRun", "api_user_id");
            return Convert.ToInt64(Scalar("INSERT INTO TallyConnectorRun (iPartyId, action, detail, started_on, status, machine, windows_user" + (who ? ", api_user_id, api_user_email" : "") + ") " +
                                          "VALUES (@p, @a, @d, SYSDATETIME(), 'Running', @m, @w" + (who ? ", @uid, @ue" : "") + "); SELECT CAST(SCOPE_IDENTITY() AS bigint);",
                                          "@p", partyId, "@a", action, "@d", detail, "@m", Environment.MachineName, "@w", Environment.UserName, "@uid", userId, "@ue", userEmail));
        }

        public void EndRun(long runId, string status, string summary)
        {
            if (runId <= 0) return;
            Exec("UPDATE TallyConnectorRun SET ended_on = SYSDATETIME(), status = @s, summary = @m WHERE id = @id", "@s", status, "@m", summary, "@id", runId);
        }

        public void AddRunItem(long runId, string kind, string key, string status, string message)
        {
            if (runId <= 0) return;
            // The installed schema defines kind as nvarchar(50), item_key as nvarchar(300),
            // and status as nvarchar(30). Preserve an overlong kind in the message rather than
            // allowing a SQL truncation error to interrupt run finalisation.
            string safeKind = kind ?? "";
            string safeMessage = message ?? "";
            if (safeKind.Length > 50)
            {
                safeMessage = "[Original kind: " + safeKind + "] " + safeMessage;
                safeKind = "Other";
            }
            string safeKey = key ?? "";
            if (safeKey.Length > 300) safeKey = safeKey.Substring(0, 300);
            string safeStatus = status ?? "";
            if (safeStatus.Length > 30) safeStatus = safeStatus.Substring(0, 30);
            Exec("INSERT INTO TallyConnectorRunItem (run_id, kind, item_key, status, message, created_on) VALUES (@r, @k, @key, @s, @m, SYSDATETIME())",
                 "@r", runId, "@k", safeKind, "@key", safeKey, "@s", safeStatus, "@m", safeMessage);
        }

        public DataTable RunHistory(int partyId, int top)
        {
            if (!LogOn) return Info("The run log tables are not in the database yet (01-balantro-connector-additions.sql). The daily log files are in the log folder.");
            bool who = Has("TallyConnectorRun", "api_user_id");
            return Query("SELECT TOP (@n) id, started_on, ended_on, action, status, summary, detail, " + (who ? "api_user_email AS logged_in_user, " : "") +
                         "machine, windows_user FROM TallyConnectorRun WHERE iPartyId = @p ORDER BY id DESC", "@n", top, "@p", partyId);
        }

        public DataTable RunItems(long runId)
        {
            if (!LogOn) return new DataTable();
            return Query("SELECT kind, item_key, status, message, created_on FROM TallyConnectorRunItem WHERE run_id = @r ORDER BY id", "@r", runId);
        }

        static DataTable Info(string text)
        {
            var t = new DataTable();
            t.Columns.Add("info");
            t.Rows.Add(text);
            return t;
        }

        public DataTable FailedPush(int partyId)
        {
            var parts = new List<string>();
            foreach (var k in PushKind.All)
            {
                var pt = Tables(k);
                if (!Full(pt) || !Has(pt.Header, "pushed_on")) continue;
                string date = k == PushKind.Ledger ? "CAST(NULL AS date)" : "CAST(" + pt.DateCol + " AS date)";
                parts.Add("SELECT '" + k + "' AS kind, CAST(id AS bigint) AS id, CAST(" + pt.NumberCol + " AS nvarchar(300)) AS number, " + date + " AS entry_date, " +
                          "CAST(" + pt.PartyCol + " AS nvarchar(300)) AS party, CAST(" + pt.AmountCol + " AS decimal(18,2)) AS amount, push_attempts AS attempts, pushed_on, " +
                          "CAST(sync_error AS nvarchar(max)) AS reason FROM " + pt.Header + " WHERE " + Filter(k, pt, true));
            }
            if (parts.Count == 0) return Info("The push result columns are not in the database yet (01-balantro-connector-additions.sql): failed entries keep status 'saved' (they stay in the portal's TM list) and the reasons are only in the run results and log files.");
            return Query(string.Join(" UNION ALL ", parts) + " ORDER BY kind, id", "@p", partyId);
        }
    }
}
