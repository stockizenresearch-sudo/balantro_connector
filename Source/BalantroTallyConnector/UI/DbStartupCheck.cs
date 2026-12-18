using System;
using System.Data.SqlClient;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using BalantroConnector.App;
using BalantroConnector.Auth;

namespace BalantroConnector.UI
{
    /// <summary>
    /// 1.7.6: the database check that runs AFTER a successful API login and BEFORE the main window.
    /// It opens a SqlConnection with the configured connection string (remote central SQL Server, any host name / IP / port,
    /// SQL login, Encrypt as configured), runs "SELECT 1", and closes it. Nothing is read or written in Balantro tables.
    /// 1.7.11: operators never enter a connection. A missing / unusable connection is provisioned automatically from the Balantro
    /// server (DbProvisioning); a saved connection that SQL Server refuses (password changed on the server) is provisioned again
    /// once. On failure: a plain message with Retry / Exit; "Database settings" only for an elevated Windows administrator.
    /// The connection string and its password are never shown or logged (only server, database and login name).
    /// </summary>
    public static class DbStartupCheck
    {
        /// <summary>Opens a connection and runs SELECT 1. null = OK, else a plain explanation (no password).</summary>
        public static string Test(string connectionString)
        {
            int number;
            return Test(connectionString, out number);
        }

        /// <summary>as Test; sqlNumber = the SQL Server error number of the failure (0 = not a SQL Server error / OK)</summary>
        public static string Test(string connectionString, out int sqlNumber)
        {
            sqlNumber = 0;
            SqlConnectionStringBuilder b;
            try { b = new SqlConnectionStringBuilder(connectionString); }
            catch (Exception ex) { return "The database connection setting is not valid (" + ex.Message + ")."; }
            if (b.ConnectTimeout <= 0 || b.ConnectTimeout > 60) b.ConnectTimeout = 30;   // a remote server may need longer than the default 15 s
            try
            {
                using (var c = new SqlConnection(b.ConnectionString))
                {
                    c.Open();
                    using (var cmd = new SqlCommand("SELECT 1", c) { CommandTimeout = 30 })
                        cmd.ExecuteScalar();
                }
                return null;
            }
            catch (Exception ex)
            {
                var sql = ex as SqlException ?? ex.GetBaseException() as SqlException;
                if (sql != null) sqlNumber = sql.Number;
                return SqlHelp.Explain(ex);
            }
        }

        /// <summary>
        /// 1.7.11: no usable connection on this computer: get it from the Balantro server (tested, then saved encrypted for this PC).
        /// Retry / Exit on failure (the operator decides; nothing retries on its own). true = provisioned (or saved by an administrator).
        /// </summary>
        public static bool EnsureProvisioned(AppConfig cfg, AuthSession session)
        {
            while (true)
            {
                var r = RunWithProgress("Setting up the connection to the Balantro database for this computer...",
                                        () => DbProvisioning.ProvisionAndTest(cfg, session),
                                        new DbProvisioning.Result { UserMessage = "The setup was interrupted before it finished. Click Retry.", LogDetail = "interrupted" });
                if (r.Ok) return true;
                using (var f = new ConnectionProblemForm("The Connector could not be set up on this computer yet.", "(automatic setup)", r.UserMessage,
                                                         AdminAccess.IsElevatedAdministrator))
                {
                    var answer = f.ShowDialog();
                    if (answer == DialogResult.Retry) continue;
                    if (answer != DialogResult.Yes) return false;   // Exit
                }
                if (OpenSettingsAsAdministrator(cfg)) return true;
            }
        }

        /// <summary>
        /// Runs the check (with a small "Connecting..." window) until it succeeds or the operator chooses Exit.
        /// true = connected; false = the operator chose Exit.
        /// </summary>
        public static bool EnsureConnected(AppConfig cfg, AuthSession session)
        {
            bool provisionedAgain = false;
            while (true)
            {
                int number = 0;
                string error;
                if (cfg.ConnectionString == "") error = "The database connection is not set on this computer.";
                else
                {
                    string cs = cfg.ConnectionString;
                    var res = RunWithProgress("Connecting to the Balantro database:\r\n" + cfg.DatabaseLabel, () =>
                    {
                        int n;
                        string e = Test(cs, out n);
                        return Tuple.Create(e, n);
                    }, Tuple.Create("The connection test was interrupted before it finished. Click Retry.", 0));   // never "OK" unless the test said so
                    error = res.Item1;
                    number = res.Item2;
                }
                if (error == null)
                {
                    FileLog.Write("Database connection OK: " + cfg.DatabaseLabel);
                    return true;
                }
                FileLog.Write("Database connection failed (" + cfg.DatabaseLabel + "): " + error.Replace("\r\n", " "));
                // 1.7.11: SQL Server refused the saved login / database (e.g. the password was changed on the server): get it again, once
                if (!provisionedAgain && session != null && (cfg.ConnectionString == "" || DbProvisioning.IsCredentialProblem(number)))
                {
                    provisionedAgain = true;
                    FileLog.Write("The saved database connection was refused (SQL error " + number + "); getting it again from the Balantro server.");
                    var r = RunWithProgress("Updating the connection to the Balantro database for this computer...",
                                            () => DbProvisioning.ProvisionAndTest(cfg, session),
                                            new DbProvisioning.Result { UserMessage = "interrupted", LogDetail = "interrupted" });
                    if (r.Ok) continue;   // tested and saved: the loop confirms it
                    error += "\r\n\r\nGetting the connection again from the Balantro server did not help: " + r.UserMessage;
                }
                bool admin = AdminAccess.IsElevatedAdministrator;
                using (var f = new ConnectionProblemForm("Your login is fine, but the Balantro database cannot be reached.",
                                                         cfg.ConnectionString == "" ? "(not set)" : cfg.DatabaseLabel, error, admin))
                {
                    var answer = f.ShowDialog();
                    if (answer == DialogResult.Retry) continue;
                    if (answer != DialogResult.Yes) return false;   // Exit
                }
                OpenSettingsAsAdministrator(cfg);   // saved or not: the loop tests the (new) setting again
            }
        }

        /// <summary>the maintenance window, for an elevated Windows administrator only. true = a tested connection was saved.</summary>
        public static bool OpenSettingsAsAdministrator(AppConfig cfg)
        {
            if (!AdminAccess.IsElevatedAdministrator)
            {
                MessageBox.Show(AdminAccess.HowTo, "Balantro Tally Connector", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
            FileLog.Write("Database settings opened by Windows administrator " + Environment.UserName + ".");
            using (var s = new DbSettingsForm(cfg) { StartPosition = FormStartPosition.CenterScreen })
                return s.ShowDialog() == DialogResult.OK;
        }

        static T RunWithProgress<T>(string text, Func<T> work, T interrupted)
        {
            T result = interrupted;
            using (var f = new Form
            {
                Text = "Balantro Tally Connector", FormBorderStyle = FormBorderStyle.FixedDialog, ControlBox = false, StartPosition = FormStartPosition.CenterScreen,
                ClientSize = new Size(440, 110), Font = new Font("Segoe UI", 9.5f), ShowInTaskbar = true,
            })
            {
                f.Controls.Add(new Label { Left = 16, Top = 16, Width = 408, Height = 40, Text = text });
                f.Controls.Add(new ProgressBar { Left = 16, Top = 66, Width = 408, Height = 18, Style = ProgressBarStyle.Marquee });
                f.Shown += (s, e) => Task.Factory.StartNew(work).ContinueWith(t =>
                {
                    if (!t.IsFaulted) result = t.Result;
                    else FileLog.Write("Unexpected error: " + t.Exception.GetBaseException().Message);
                    f.Close();
                }, TaskScheduler.FromCurrentSynchronizationContext());
                f.ShowDialog();
            }
            return result;
        }
    }

    /// <summary>1.7.6 / 1.7.11: a database problem with Retry / Exit, and "Database settings" for an elevated administrator only.</summary>
    public sealed class ConnectionProblemForm : Form
    {
        public ConnectionProblemForm(string headline, string target, string error, bool showSettings)
        {
            Text = "Balantro Tally Connector - database connection";
            Font = new Font("Segoe UI", 9.5f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(620, 420);
            Controls.Add(new Label { Left = 16, Top = 14, Width = 588, Height = 44, Font = new Font("Segoe UI", 11f, FontStyle.Bold), ForeColor = Color.FromArgb(178, 0, 0),
                                     Text = headline });
            Controls.Add(new Label { Left = 16, Top = 58, Width = 588, Height = 20, Text = "Database: " + target });
            Controls.Add(new TextBox { Left = 16, Top = 84, Width = 588, Height = 250, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                                       BackColor = Color.White, Text = error });
            Controls.Add(new Label { Left = 16, Top = 340, Width = 588, Height = 34, ForeColor = Color.DimGray,
                                     Text = showSettings
                                         ? "Database settings: you are running as administrator and can enter the connection of this computer by hand. Retry: try again. Exit: close the Connector."
                                         : "Retry: try again (for example after connecting the VPN). Exit: close the Connector. If it keeps failing, send this message to your administrator." });
            var retry = new Button { Text = "Retry", Left = 418, Top = 380, Width = 90, Height = 30, DialogResult = DialogResult.Retry };
            var exit = new Button { Text = "Exit", Left = 514, Top = 380, Width = 90, Height = 30, DialogResult = DialogResult.Cancel };
            Controls.AddRange(new Control[] { retry, exit });
            if (showSettings)
                Controls.Add(new Button { Text = "Database settings...", Left = 16, Top = 380, Width = 170, Height = 30, DialogResult = DialogResult.Yes });
            AcceptButton = retry;
            CancelButton = exit;
        }
    }
}
