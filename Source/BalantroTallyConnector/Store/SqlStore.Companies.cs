using System;
using System.Data;
using System.Data.SqlClient;

namespace BalantroConnector.Store
{
    /// <summary>1.7.0: dbo.TallyCompanyRegistry (23), dbo.TallyCompanyLock and dbo.TallyPullSchedule (22). UTC times, parameters only.</summary>
    public sealed partial class SqlStore : ICompanyStore
    {
        public bool RegistryInstalled() { return Has("TallyCompanyRegistry", "id"); }
        public bool LocksInstalled() { return Has("TallyCompanyLock", "iPartyId") && Has("TallyPullSchedule", "id"); }

        static RegistryRow Reg(DataTable t)
        {
            if (t.Rows.Count == 0) return null;
            var r = t.Rows[0];
            return new RegistryRow { Id = Convert.ToInt64(r["id"]), PartyId = Convert.ToInt32(r["iPartyId"]), CompanyGuid = Convert.ToString(r["company_guid"]),
                                     CompanyName = Convert.ToString(r["company_name"]), TallyHost = Convert.ToString(r["tally_host"]) };
        }

        public RegistryRow ActiveRegistration(int partyId)
        {
            if (!RegistryInstalled()) return null;
            return Reg(Query("SELECT TOP 1 id, iPartyId, company_guid, company_name, tally_host FROM dbo.TallyCompanyRegistry WHERE iPartyId = @p AND status = 'Active'", "@p", partyId));
        }

        public RegistryRow ActiveRegistrationByGuid(string companyGuid)
        {
            if (!RegistryInstalled()) return null;
            return Reg(Query("SELECT TOP 1 id, iPartyId, company_guid, company_name, tally_host FROM dbo.TallyCompanyRegistry WHERE company_guid = @g AND status = 'Active'", "@g", companyGuid ?? ""));
        }

        public void RegistrySeen(long registryId, string machine, string version, string tallyCompanyName)
        {
            Exec("UPDATE dbo.TallyCompanyRegistry SET last_seen_on = SYSUTCDATETIME(), last_seen_machine = @m, last_seen_version = @v, last_seen_company = @c " +
                 "WHERE id = @id AND status = 'Active'", "@id", registryId, "@m", N(machine, 100), "@v", N(version, 20), "@c", N(tallyCompanyName, 255));
        }

        public CompanyLockRow TryLock(int partyId, string companyGuid, string machine, string email, string action, long runId, int leaseMinutes)
        {
            CompanyLockRow holder = null;
            try
            {
                Tx((c, tx) =>
                {
                    // UPDLOCK + HOLDLOCK on the key (also when there is no row yet): a second connector waits here until this one commits
                    using (var rd = Cmd(c, tx, "SELECT holder_machine, holder_email, action, acquired_on, expires_on, " +
                                               "CASE WHEN expires_on < SYSUTCDATETIME() THEN 1 ELSE 0 END FROM dbo.TallyCompanyLock WITH (UPDLOCK, HOLDLOCK) " +
                                               "WHERE iPartyId = @p AND company_guid = @g", "@p", partyId, "@g", companyGuid ?? "").ExecuteReader())
                    {
                        if (rd.Read())
                        {
                            bool expired = rd.GetInt32(5) == 1, mine = string.Equals(rd.GetString(0), machine ?? "", StringComparison.OrdinalIgnoreCase);
                            if (!expired && !mine)
                            {
                                holder = new CompanyLockRow { Machine = rd.GetString(0), Email = rd.IsDBNull(1) ? "" : rd.GetString(1), Action = rd.GetString(2),
                                                              AcquiredUtc = DateTime.SpecifyKind(rd.GetDateTime(3), DateTimeKind.Utc),
                                                              ExpiresUtc = DateTime.SpecifyKind(rd.GetDateTime(4), DateTimeKind.Utc) };
                                return;
                            }
                        }
                    }
                    // an expired lease (a crashed connector) or this computer's own lock is replaced
                    Cmd(c, tx, "DELETE FROM dbo.TallyCompanyLock WHERE iPartyId = @p AND company_guid = @g", "@p", partyId, "@g", companyGuid ?? "").ExecuteNonQuery();
                    Cmd(c, tx, "INSERT INTO dbo.TallyCompanyLock (iPartyId, company_guid, holder_machine, holder_email, action, connector_run_id, acquired_on, expires_on) " +
                               "VALUES (@p, @g, @m, @e, @a, @r, SYSUTCDATETIME(), DATEADD(minute, @l, SYSUTCDATETIME()))",
                        "@p", partyId, "@g", companyGuid ?? "", "@m", N(machine, 100), "@e", N(email, 255), "@a", N(action, 100),
                        "@r", runId > 0 ? (object)runId : DBNull.Value, "@l", Math.Max(5, leaseMinutes)).ExecuteNonQuery();
                });
            }
            catch (SqlException ex)
            {
                if (ex.Number != 2627 && ex.Number != 2601) throw;
                holder = new CompanyLockRow { Machine = "another computer", Action = "an action that started at the same moment", AcquiredUtc = DateTime.UtcNow, ExpiresUtc = DateTime.UtcNow };
            }
            return holder;
        }

        public void ReleaseLock(int partyId, string companyGuid, string machine)
        {
            Exec("DELETE FROM dbo.TallyCompanyLock WHERE iPartyId = @p AND company_guid = @g AND holder_machine = @m", "@p", partyId, "@g", companyGuid ?? "", "@m", machine ?? "");
        }

        public PullScheduleRow Schedule(int partyId, string companyGuid)
        {
            if (!LocksInstalled()) return null;
            var t = Query("SELECT id, enabled, pull_masters, pull_vouchers, pull_stock, every_minutes, window_from, window_to, last_run_on FROM dbo.TallyPullSchedule " +
                          "WHERE iPartyId = @p AND company_guid = @g", "@p", partyId, "@g", companyGuid ?? "");
            if (t.Rows.Count == 0) return null;
            var r = t.Rows[0];
            return new PullScheduleRow
            {
                Id = Convert.ToInt64(r["id"]), Enabled = Convert.ToBoolean(r["enabled"]), Masters = Convert.ToBoolean(r["pull_masters"]),
                Vouchers = Convert.ToBoolean(r["pull_vouchers"]), Stock = Convert.ToBoolean(r["pull_stock"]), EveryMinutes = Convert.ToInt32(r["every_minutes"]),
                WindowFrom = r["window_from"] == DBNull.Value ? (TimeSpan?)null : (TimeSpan)r["window_from"],
                WindowTo = r["window_to"] == DBNull.Value ? (TimeSpan?)null : (TimeSpan)r["window_to"],
                LastRunUtc = r["last_run_on"] == DBNull.Value ? (DateTime?)null : DateTime.SpecifyKind(Convert.ToDateTime(r["last_run_on"]), DateTimeKind.Utc),
            };
        }

        public void ScheduleRan(long scheduleId, string status, string message, string machine)
        {
            Exec("UPDATE dbo.TallyPullSchedule SET last_run_on = SYSUTCDATETIME(), last_status = @s, last_message = @msg, last_machine = @m WHERE id = @id",
                 "@id", scheduleId, "@s", status, "@msg", N(message, 1000), "@m", N(machine, 100));
        }
    }
}
