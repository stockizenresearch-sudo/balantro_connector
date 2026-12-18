using System;
using System.Linq;
using System.Threading;
using BalantroConnector.Auth;
using BalantroConnector.Store;
using BalantroConnector.Sync;
using TallySync;

namespace BalantroConnector.App
{
    /// <summary>
    /// 1.7.0 (Phase 5.3, M-05): BalantroTallyConnector.exe /auto-pull - started by Windows Task Scheduler under the dedicated Data
    /// Entry Operator service account. For every company open in Tally on THIS computer it pulls only when ALL hold:
    ///  - the company is registered for this host (script 23; Connector.Open refuses otherwise),
    ///  - its schedule (script 22) is ON (default OFF) and due (interval + optional window),
    ///  - the service account is an active Data Entry Operator assigned to the client (the normal login check),
    ///  - no other Connector holds the company lock.
    /// It NEVER pushes: no Push / Retry / Confirm method is called from here (decision M-05: automatic push never).
    /// Openings that differ from Tally are not overwritten (as in the window: they wait for an operator).
    /// Exit code: 0 all due pulls done (or nothing due), 1 at least one failed, 2 no service login, 3 login refused, 4 scripts missing, 5 busy,
    /// 6 (1.7.11) the database connection of this computer could not be provisioned / reached.
    /// Log: the normal connector log folder, lines starting with [auto-pull].
    /// </summary>
    static class Headless
    {
        static void Log(string m) { FileLog.Write("[auto-pull] " + m); }

        public static int AutoPull(AppConfig cfg)
        {
            Log("started on " + Environment.MachineName + ", Connector " + Connector.ConnectorVersion);
            var sl = ServiceLogin.Load();
            if (sl == null) { Log("No service login is saved for this Windows account: run BalantroTallyConnector.exe /save-service-login once as this account."); return 2; }
            AuthSession user;
            try { user = new AuthService(cfg.LoginApiUrl, cfg.Auth).Login(sl.Email, sl.Password); }
            catch (Exception ex) { Log("Login refused for " + sl.Email + ": " + ex.Message); return 3; }
            finally { sl.Password = ""; }

            // 1.7.11: no usable connection on this PC = provisioned automatically with the service login (tested, then saved for this PC);
            // a saved connection that SQL Server refuses (password changed on the server) is provisioned again once.
            if (cfg.ConnectionString == "")
            {
                var p = DbProvisioning.ProvisionAndTest(cfg, user);
                if (!p.Ok) { Log("The database connection could not be set up: " + p.LogDetail + ". Nothing was done."); return 6; }
                Log("Database connection provisioned for this computer: " + cfg.DatabaseLabel);
            }
            else
            {
                int number;
                string error = BalantroConnector.UI.DbStartupCheck.Test(cfg.ConnectionString, out number);
                if (error != null && DbProvisioning.IsCredentialProblem(number))
                {
                    Log("The saved database connection was refused (SQL error " + number + "); getting it again from the Balantro server.");
                    var p = DbProvisioning.ProvisionAndTest(cfg, user);
                    if (!p.Ok) { Log("The database connection could not be renewed: " + p.LogDetail + ". Nothing was done."); return 6; }
                }
                else if (error != null) { Log("The Balantro database cannot be reached (" + cfg.DatabaseLabel + "): " + error.Replace("\r\n", " ") + " Nothing was done."); return 6; }
            }

            var store = new SqlStore(cfg.ConnectionString) { CommandTimeoutSeconds = cfg.SqlCommandTimeoutSeconds, BulkFromRows = cfg.BulkFromRows };
            ICompanyStore cs = store;
            if (!cs.RegistryInstalled() || !cs.LocksInstalled()) { Log("The automatic pull needs database scripts 22 and 23. Nothing was done."); return 4; }
            var c = new Connector(store, new TallyClient(cfg.TallyHost, cfg.TallyPort), user, cfg.Auth);
            ConnectorSetup.Configure(c, cfg, System.IO.Path.Combine(Settings.Folder, "State"));
            c.Log += Log;

            var ct = CancellationToken.None;
            int failed = 0, done = 0;
            System.Collections.Generic.List<TallyCompany> companies;
            try { companies = c.Companies(ct); }
            catch (Exception ex) { Log("Tally is not reachable: " + ex.Message); return 1; }
            foreach (var co in companies)
            {
                Session s;
                try { s = c.Open(co.Name, ct); }
                catch (Exception ex) { Log("\"" + co.Name + "\" skipped: " + ex.Message); continue; }
                var sch = cs.Schedule(s.Party.Id, s.Company.GUID);
                if (sch == null || !sch.Enabled) { Log("\"" + co.Name + "\": automatic pull is OFF."); continue; }
                if (!sch.DueAt(DateTime.UtcNow, DateTime.Now)) { Log("\"" + co.Name + "\": not due yet."); continue; }
                string status = "Done", msg;
                try
                {
                    c.SelectYear(s, YearInfo.Name(YearInfo.StartOf(DateTime.Today)));
                    var reports = new System.Collections.Generic.List<SyncReport>();
                    if (sch.Masters) reports.Add(c.PullMasters(s, false, ct));
                    if (sch.Vouchers && sch.Stock) reports.Add(c.PullAll(s, ct));
                    else if (sch.Vouchers) reports.Add(c.PullVouchers(s, ct));
                    else if (sch.Stock) reports.Add(c.PullDailyStock(s, null, ct));
                    var bad = reports.Where(r => !r.Ok).ToList();
                    if (bad.Count > 0)
                    {
                        status = bad.Any(r => r.Errors.Any(e => e.StartsWith("Another Connector is working"))) ? "Busy" : "Failed";
                        msg = string.Join(" | ", bad.SelectMany(r => r.Errors).Take(3));
                    }
                    else msg = string.Join("; ", reports.Select(r => r.Action + ": " + r.Summary()));
                    if (reports.Any(r => r.HeldOpenings.Count > 0))
                        msg = "Openings differ from Tally and were NOT saved: an operator must confirm them in the Connector window. " + msg;
                }
                catch (Exception ex) { status = "Failed"; msg = ex.Message; }
                if (status == "Done") done++; else failed++;
                Log("\"" + co.Name + "\": " + status + " - " + msg);
                try { cs.ScheduleRan(sch.Id, status, msg, Environment.MachineName); }
                catch (Exception ex) { Log("the schedule result could not be written: " + ex.Message); }
            }
            Log("finished: " + done + " done, " + failed + " not done.");
            return failed > 0 ? 1 : 0;
        }
    }
}
