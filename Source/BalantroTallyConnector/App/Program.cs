using System;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using BalantroConnector.Auth;
using BalantroConnector.UI;

namespace BalantroConnector.App
{
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            args = args ?? new string[0];
            // 1.7.5: before ANY setting is read - a renamed exe (e.g. BalantroTallyConnector2.exe) still uses BalantroTallyConnector.exe.config
            string configNote = AppConfig.UseStandardConfigIfExeRenamed();
            bool auto = args.Any(a => string.Equals(a, "/auto-pull", StringComparison.OrdinalIgnoreCase));
            bool saveLogin = args.Any(a => string.Equals(a, "/save-service-login", StringComparison.OrdinalIgnoreCase));
            bool removeLogin = args.Any(a => string.Equals(a, "/remove-service-login", StringComparison.OrdinalIgnoreCase));
            // 1.7.11: maintenance by a Windows administrator (elevated): enter / correct the database connection of this PC by hand
            bool dbSettings = args.Any(a => string.Equals(a, "/database-settings", StringComparison.OrdinalIgnoreCase));
            // one connector at a time on this computer: two would read and write the same sync counters.
            // 1.7.0: Global\ so that the window (one Windows account) and the scheduled auto pull (the service account) exclude each other
            bool first;
            Mutex mutex;
            try { mutex = new Mutex(true, @"Global\BalantroTallyConnector", out first); }
            catch (UnauthorizedAccessException) { mutex = null; first = false; }   // held by another Windows account: it is running
            using (mutex)
            {
                if (auto)
                {
                    // 1.7.0 headless automatic PULL (never push): see App\Headless.cs
                    if (!first) { FileLog.Write("[auto-pull] another Connector is running on this computer; nothing was done."); return 5; }
                    AppConfig acfg;
                    try { acfg = AppConfig.Load(); }
                    catch (Exception ex) { FileLog.Write("[auto-pull] the .config file cannot be read: " + ex.Message); return 4; }
                    if (configNote != null) FileLog.Write("[auto-pull] " + configNote);
                    if (acfg.Problems.Count > 0)
                    {
                        foreach (var n in acfg.Notes) FileLog.Write("[auto-pull] Settings: " + n);
                        FileLog.Write("[auto-pull] cannot start: " + string.Join("; ", acfg.Problems));
                        return 4;
                    }
                    if (acfg.ConnectionMissing)   // 1.7.11: provisioned automatically after the service login (Headless)
                        FileLog.Write("[auto-pull] the database connection of this computer is " + (acfg.ConnectionUnreadable ? "not usable (" + acfg.ConnectionUnreadableReason + ")" : "not set") +
                                      "; it is requested from the Balantro server after the login.");
                    try { return Headless.AutoPull(acfg); }
                    catch (Exception ex) { FileLog.Write("[auto-pull] UNHANDLED " + ex); return 1; }
                }
                if (removeLogin)
                {
                    MessageBox.Show(ServiceLogin.Remove() ? "The saved service login of this Windows account was removed." : "No service login is saved for this Windows account.",
                                    "Balantro Tally Connector", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 0;
                }
                if (!first)
                {
                    MessageBox.Show("The Balantro Tally Connector is already running.", "Balantro Tally Connector", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 0;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += (s, e) => { FileLog.Write("UNHANDLED " + e.Exception); MessageBox.Show(e.Exception.Message, "Balantro Tally Connector", MessageBoxButtons.OK, MessageBoxIcon.Error); };
                AppDomain.CurrentDomain.UnhandledException += (s, e) => FileLog.Write("UNHANDLED " + e.ExceptionObject);

                // settings from BalantroTallyConnector.exe.config (next to the exe)
                // 1.7.5: nothing about the DATABASE is needed to show the login screen. A missing or unreadable connection
                // string (e.g. encrypted on the developer PC and copied) no longer stops the start-up: it is set up after the login.
                if (configNote != null) FileLog.Write(configNote);
                AppConfig cfg;
                try { cfg = AppConfig.Load(); }
                catch (Exception ex)
                {
                    // only a damaged settings file (not valid XML) gets here
                    MessageBox.Show("The settings file cannot be read:\r\n" + AppDomain.CurrentDomain.SetupInformation.ConfigurationFile + "\r\n\r\n" + ex.Message +
                                    "\r\n\r\nReplace it with the " + AppConfig.StandardConfigName + " of the installation package.",
                                    "Balantro Tally Connector", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 0;
                }
                FileLog.Write("Settings file: " + cfg.ConfigFile + "; database connection of this computer (" + cfg.ConnectionStore + "): " +
                              (cfg.ConnectionUnreadable ? "not usable" : cfg.ConnectionMissing ? "not set" : cfg.DatabaseLabel));   // 1.7.10 (no password)
                foreach (var n in cfg.Notes) FileLog.Write("Settings: " + n);
                if (cfg.Problems.Count > 0)
                {
                    MessageBox.Show("Please correct the settings file first:\r\n" + cfg.ConfigFile + "\r\n\r\n- " + string.Join("\r\n- ", cfg.Problems),
                                    "Balantro Tally Connector", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return 0;
                }

                if (dbSettings)
                {
                    // 1.7.11: administrators only (elevated). Not part of the operator workflow.
                    if (!AdminAccess.IsElevatedAdministrator)
                    {
                        MessageBox.Show(AdminAccess.HowTo, "Balantro Tally Connector", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        return 0;
                    }
                    if (DbStartupCheck.OpenSettingsAsAdministrator(cfg))
                        MessageBox.Show("The database connection of this computer was tested and saved (encrypted for this computer).\r\n\r\n" +
                                        "Operators can now start the Connector normally.", "Balantro Tally Connector", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 0;
                }

                if (saveLogin)
                {
                    // 1.7.0: run once AS the service account: log in, then the login is kept DPAPI-protected for /auto-pull
                    using (var login = new LoginForm(cfg, "", false) { KeepPasswordForService = true })
                    {
                        if (login.ShowDialog() != DialogResult.OK || login.ServicePassword == null) return 0;
                        if (!EnsureDatabase(cfg, login.Session)) return 0;
                        ServiceLogin.Save(login.Session.Email, login.ServicePassword);
                        login.ServicePassword = null;
                        FileLog.Write("Service login saved for " + login.Session.Email + " (Windows account " + Environment.UserName + ").");
                        MessageBox.Show("The service login of " + login.Session.Email + " is saved for this Windows account (" + Environment.UserName + ").\r\n\r\n" +
                                        "Schedule BalantroTallyConnector.exe /auto-pull in Windows Task Scheduler under this account. It only PULLS companies whose automatic pull is ON " +
                                        "on the website; it never pushes.", "Balantro Tally Connector", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    return 0;
                }

                // no login, no connector: the main window only opens with a valid Data Entry Operator login
                var settings = Settings.Load();
                string idleNotice = null;
                while (true)
                {
                    AuthSession user;
                    using (var login = new LoginForm(cfg, settings.LastEmail, false))
                    {
                        if (idleNotice != null) login.Notice = idleNotice;   // 1.7.15
                        idleNotice = null;
                        if (login.ShowDialog() != DialogResult.OK) return 0;
                        user = login.Session;
                    }
                    settings = Settings.Load();
                    settings.LastEmail = user.Email;
                    try { settings.Save(); } catch (Exception) { }
                    // 1.7.5: the database connection of THIS computer, asked for only now (after a successful API login)
                    if (!EnsureDatabase(cfg, user)) return 0;
                    using (var main = new MainForm(cfg, user))
                    {
                        Application.Run(main);
                        if (!main.LoggedOut) return 0;
                        if (main.IdleLoggedOut)
                            idleNotice = "You were logged out after " + IdleTracker.Text(cfg.Auth.IdleTimeout) + " without activity. Log in again.";
                    }
                }
            }
        }

        /// <summary>
        /// 1.7.5 / 1.7.6 / 1.7.10 / 1.7.11: makes sure this computer has a WORKING database connection, AFTER the login.
        /// Missing (new PC) or unusable (copied / damaged file): provisioned automatically from the Balantro server with this login
        /// (tested with SELECT 1, then saved encrypted for this PC) - the operator never enters SQL details. Then SELECT 1.
        /// false = the operator chose Exit. Nothing retries without the operator choosing Retry.
        /// </summary>
        static bool EnsureDatabase(AppConfig cfg, AuthSession session)
        {
            if (cfg.ConnectionMissing)
            {
                FileLog.Write(cfg.ConnectionUnreadable
                    ? "Database connection of this computer not usable: " + cfg.ConnectionUnreadableReason + (cfg.ConnectionBackupFile != "" ? " Backup: " + cfg.ConnectionBackupFile : "") +
                      " Requesting it from the Balantro server."
                    : "Database connection of this computer not set (" + cfg.ConnectionMissingDetail + "). Requesting it from the Balantro server.");
                if (!DbStartupCheck.EnsureProvisioned(cfg, session)) return false;
            }
            // 1.7.6: a real connection (SELECT 1) to the configured central SQL Server before the main window opens
            return DbStartupCheck.EnsureConnected(cfg, session);
        }
    }
}
