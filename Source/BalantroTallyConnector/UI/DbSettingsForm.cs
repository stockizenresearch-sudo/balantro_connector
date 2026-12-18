using System;
using System.Data.SqlClient;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using BalantroConnector.App;

namespace BalantroConnector.UI
{
    /// <summary>
    /// Enter, test and save the connection to the Balantro SQL Server database. 1.7.10: saved only after a successful test, encrypted
    /// for THIS computer in %ProgramData%\BalantroConnector\database.dat (never in BalantroTallyConnector.exe.config).
    /// </summary>
    public sealed class DbSettingsForm : Form
    {
        readonly AppConfig cfg;
        readonly TextBox txtServer, txtPort, txtDb, txtUser, txtPw;
        readonly ComboBox cboAuth;
        readonly CheckBox chkEncrypt, chkTrust;
        readonly LinkLabel lnkAdvanced;
        readonly Label lblResult;

        /// <summary>1.7.8: the dedicated least-privilege SQL login (sql script 26); never 'sa'</summary>
        public const string DefaultSqlLogin = "balantro_connector";
        readonly Button btnTest, btnSave;

        public DbSettingsForm(AppConfig cfg)
        {
            this.cfg = cfg;
            Text = "Balantro database connection";
            Font = new Font("Segoe UI", 9.5f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(560, 470);

            int y = 14;
            Controls.Add(new Label { Left = 16, Top = y, Width = 530, Height = 52, Text = "Connection to the central Balantro SQL Server (the website's DB_HOST, DB_PORT and DB_DATABASE). Nothing is installed on this PC. The connection is tested, then saved encrypted for this computer only." });
            y += 60;
            Func<string, TextBox> row = label =>
            {
                Controls.Add(new Label { Left = 16, Top = y + 3, Width = 130, Text = label });
                var t = new TextBox { Left = 150, Top = y, Width = 390 };
                Controls.Add(t);
                y += 32;
                return t;
            };
            txtServer = row("Server (host)");
            Controls.Add(new Label { Left = 150, Top = y - 6, Width = 390, Height = 18, ForeColor = Color.DimGray, Font = new Font("Segoe UI", 8f), Text = "host name or IP of the central SQL Server, e.g. sql.example.in or 203.0.113.10" });
            y += 14;
            txtPort = row("Port");
            txtDb = row("Database");
            Controls.Add(new Label { Left = 16, Top = y + 3, Width = 130, Text = "Login" });
            cboAuth = new ComboBox { Left = 150, Top = y, Width = 250, DropDownStyle = ComboBoxStyle.DropDownList };
            cboAuth.Items.AddRange(new object[] { "SQL Server login", "Windows login" });
            Controls.Add(cboAuth);
            y += 32;
            txtUser = row("User");
            txtPw = row("Password");
            txtPw.UseSystemPasswordChar = true;
            // 1.7.8: Encrypt=True and TrustServerCertificate=True by default (business decision: operators are never asked about
            // certificates). The two options are hidden behind "Advanced" so ordinary operators do not see them.
            lnkAdvanced = new LinkLabel { Left = 150, Top = y, Width = 390, Height = 20, Text = "Show advanced connection settings" };
            Controls.Add(lnkAdvanced);
            y += 24;
            chkEncrypt = new CheckBox { Left = 150, Top = y, Width = 160, Text = "Encrypt connection", Checked = true, Visible = false };
            chkTrust = new CheckBox { Left = 320, Top = y, Width = 220, Text = "Trust server certificate", Checked = true, Visible = false };
            Controls.Add(chkEncrypt);
            Controls.Add(chkTrust);
            lnkAdvanced.LinkClicked += (s, e) =>
            {
                bool show = !chkEncrypt.Visible;
                chkEncrypt.Visible = chkTrust.Visible = show;
                lnkAdvanced.Text = show ? "Hide advanced connection settings" : "Show advanced connection settings";
            };
            y += 30;
            lblResult = new Label { Left = 16, Top = y, Width = 530, Height = 470 - y - 56, AutoSize = false };
            Controls.Add(lblResult);
            btnTest = new Button { Text = "Test connection", Left = 16, Top = 426, Width = 140, Height = 30 };
            btnSave = new Button { Text = "Save", Left = 352, Top = 426, Width = 90, Height = 30 };
            var btnCancel = new Button { Text = "Cancel", Left = 450, Top = 426, Width = 90, Height = 30, DialogResult = DialogResult.Cancel };
            btnTest.Click += (s, e) => Test(false);
            btnSave.Click += (s, e) => Test(true);
            Controls.AddRange(new Control[] { btnTest, btnSave, btnCancel });
            CancelButton = btnCancel;
            cboAuth.SelectedIndexChanged += (s, e) => { txtUser.Enabled = txtPw.Enabled = cboAuth.SelectedIndex == 0; };
            Fill();
            // 1.7.8: no prompt for "Trust server certificate" (it is the default). Switching ENCRYPTION off still asks: encryption stays on.
            chkEncrypt.CheckedChanged += (s, e) =>
            {
                if (!chkEncrypt.Checked && MessageBox.Show(this, "Switch encryption OFF?\r\n\r\nThe SQL login, the password and all Balantro data would then travel " +
                        "unencrypted over the network. Do not do this for a remote server.", Text,
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    chkEncrypt.Checked = true;
            };
        }

        void Fill()
        {
            // 1.7.6: no local server is assumed: the central SQL Server is entered by the administrator
            // 1.7.8: new connection = Encrypt on, Trust server certificate on, dedicated login balantro_connector
            txtServer.Text = "";
            txtPort.Text = "1433";
            txtDb.Text = "Balantro";
            txtUser.Text = DefaultSqlLogin;
            cboAuth.SelectedIndex = 0;
            chkEncrypt.Checked = true;
            chkTrust.Checked = true;
            if (cfg.ConnectionString == "") return;
            try
            {
                var b = new SqlConnectionStringBuilder(cfg.ConnectionString);
                string host, port, err;
                SplitServer(b.DataSource ?? "", "", out host, out port, out err);   // also repairs a saved "host,1433,1433"
                txtServer.Text = AppConfig.IsPlaceholder(host) ? "" : host;
                txtPort.Text = AppConfig.IsPlaceholder(host) && port == "" ? "1433" : port;
                if (!AppConfig.IsPlaceholder(b.InitialCatalog) && b.InitialCatalog != "") txtDb.Text = b.InitialCatalog;
                cboAuth.SelectedIndex = b.IntegratedSecurity ? 1 : 0;
                if (!b.IntegratedSecurity && !AppConfig.IsPlaceholder(b.UserID) && (b.UserID ?? "") != "") txtUser.Text = b.UserID;
                txtPw.Text = AppConfig.IsPlaceholder(b.Password) ? "" : b.Password;
                // 1.7.8: a value written in the saved string is kept as it is; a value that is not written gets the 1.7.8 default (True)
                chkEncrypt.Checked = HasKey(cfg.ConnectionString, "Encrypt") ? b.Encrypt : true;
                chkTrust.Checked = HasKey(cfg.ConnectionString, "TrustServerCertificate") ? b.TrustServerCertificate : true;
            }
            catch (Exception) { }
            // an administrator's saved non-default choice stays visible, so it is not changed by accident
            if (!chkEncrypt.Checked || !chkTrust.Checked)
            {
                chkEncrypt.Visible = chkTrust.Visible = true;
                lnkAdvanced.Text = "Hide advanced connection settings";
            }
        }

        /// <summary>true when the connection string explicitly contains the keyword (spaces and case ignored, e.g. "Trust Server Certificate")</summary>
        static bool HasKey(string cs, string key)
        {
            string flat = (cs ?? "").Replace(" ", "").ToLowerInvariant();
            key = key.ToLowerInvariant();
            return flat.StartsWith(key + "=") || flat.Contains(";" + key + "=");
        }

        /// <summary>
        /// 1.7.8: Server and Port are separate. A port typed into the Server box ("YOUR_SQL_SERVER,1433", "host:1433", "tcp:host,1433")
        /// is moved out of it, so the connection string never gets "host,1433,1433". A port in the Server box that differs from the
        /// Port box is an error (the user must choose). Named instances (host\INSTANCE) and IPv6 addresses are left as they are.
        /// </summary>
        internal static bool SplitServer(string serverText, string portText, out string host, out string port, out string error)
        {
            host = (serverText ?? "").Trim();
            port = (portText ?? "").Trim();
            error = null;
            if (host.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) host = host.Substring(4).Trim();
            // a repeated port ("host,1433,1433") collapses to one; every port found in the Server box is collected
            string found = null;
            while (true)
            {
                int comma = host.LastIndexOf(',');
                if (comma < 0) break;
                string p = host.Substring(comma + 1).Trim();
                host = host.Substring(0, comma).Trim();
                if (p == "") continue;
                if (found != null && found != p) { error = "The Server box contains two different ports (" + p + " and " + found + "). Enter the host only, and the port in the Port box."; return false; }
                found = p;
            }
            if (found == null && host.IndexOf(':') > 0 && host.IndexOf(':') == host.LastIndexOf(':'))   // "host:1433" (one colon only: not IPv6)
            {
                int colon = host.IndexOf(':');
                found = host.Substring(colon + 1).Trim();
                host = host.Substring(0, colon).Trim();
            }
            if (found != null)
            {
                int n;
                if (!int.TryParse(found, out n) || n < 1 || n > 65535) { error = "'" + found + "' after the server name is not a port number. Enter the host only in the Server box, and the port in the Port box."; return false; }
                if (port != "" && port != found) { error = "The Server box contains port " + found + " but the Port box says " + port + ". Enter the host only in the Server box, and the port in the Port box."; return false; }
                port = found;
            }
            return true;
        }

        /// <summary>
        /// 1.7.6: builds on the EXISTING connection string, so options the administrator set there (e.g. a longer Connect Timeout,
        /// MultiSubnetFailover, Application Name, a "tcp:" prefix) are kept; only the fields of this window are replaced.
        /// </summary>
        string Build()
        {
            string server, port, err;
            SplitServer(txtServer.Text, txtPort.Text, out server, out port, out err);   // already validated in Test()
            SqlConnectionStringBuilder b;
            try { b = new SqlConnectionStringBuilder(cfg.ConnectionString ?? ""); }
            catch (Exception) { b = new SqlConnectionStringBuilder(); }
            string oldDs = b.DataSource ?? "";
            bool tcp = oldDs.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase) || (oldDs == "" && port != "");
            if (txtServer.Text.Trim().StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) tcp = true;
            b.DataSource = (tcp ? "tcp:" : "") + (port == "" ? server : server + "," + port);
            b.InitialCatalog = txtDb.Text.Trim();
            b.Encrypt = chkEncrypt.Checked;
            b.TrustServerCertificate = chkTrust.Checked;
            if (!HasKey(cfg.ConnectionString, "Connect Timeout") && !HasKey(cfg.ConnectionString, "Connection Timeout") && !HasKey(cfg.ConnectionString, "Timeout"))
                b.ConnectTimeout = 30;   // remote server: 30 s unless the administrator set another value
            if (string.IsNullOrEmpty(b.ApplicationName) || b.ApplicationName == ".Net SqlClient Data Provider") b.ApplicationName = "BalantroTallyConnector";
            if (cboAuth.SelectedIndex == 1)
            {
                b.IntegratedSecurity = true;
                b.Remove("User ID");
                b.Remove("Password");
            }
            else { b.IntegratedSecurity = false; b.UserID = txtUser.Text.Trim(); b.Password = txtPw.Text; }
            return b.ConnectionString;
        }

        void Test(bool save)
        {
            string host, port, err;
            if (!SplitServer(txtServer.Text, txtPort.Text, out host, out port, out err)) { Show(err, false); return; }
            if (host == "") { Show("Enter the host name or IP address of the central Balantro SQL Server.", false); return; }
            if (txtDb.Text.Trim() == "") { Show("Enter the database (usually Balantro).", false); return; }
            // 1.7.8: show the user what is used: host in Server, port in Port (a "tcp:" prefix typed by an administrator is kept in Build)
            if (!txtServer.Text.Trim().StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) txtServer.Text = host;
            txtPort.Text = port;
            int p;
            if (cboAuth.SelectedIndex == 0 && (txtUser.Text.Trim() == "" || txtPw.Text == "")) { Show("Enter the SQL login name and its password (the dedicated login " + DefaultSqlLogin + ", not 'sa').", false); return; }
            if (txtPort.Text.Trim() != "" && !int.TryParse(txtPort.Text.Trim(), out p)) { Show("The port must be a number (usually 1433), or empty for a named instance.", false); return; }
            string cs = Build();
            btnTest.Enabled = btnSave.Enabled = false;
            Show("Connecting...", true);
            Task.Factory.StartNew(() =>
            {
                using (var c = new SqlConnection(cs))
                {
                    c.Open();
                    using (var cmd = new SqlCommand("SELECT DB_NAME(), CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(50)), " +
                                                    "CASE WHEN OBJECT_ID('dbo.users') IS NOT NULL AND OBJECT_ID('dbo.VchHistory') IS NOT NULL THEN 1 ELSE 0 END", c))
                    using (var r = cmd.ExecuteReader())
                    {
                        r.Read();
                        return Tuple.Create(r.GetString(0), r.GetString(1), r.GetInt32(2) == 1);
                    }
                }
            }).ContinueWith(t =>
            {
                btnTest.Enabled = btnSave.Enabled = true;
                if (t.IsFaulted) { Show("Not connected.\r\n" + SqlHelp.Explain(t.Exception.GetBaseException()), false); return; }
                if (!t.Result.Item3) { Show("Connected to '" + t.Result.Item1 + "' (SQL Server " + t.Result.Item2 + "), but it has no users / VchHistory tables: this is not the Balantro database.", false); return; }
                string ok = "Connected to '" + t.Result.Item1 + "' (SQL Server " + t.Result.Item2 + "). The Balantro tables are there.";
                if (cboAuth.SelectedIndex == 0 && string.Equals(txtUser.Text.Trim(), "sa", StringComparison.OrdinalIgnoreCase))
                    ok += "\r\nNote: 'sa' works, but the dedicated login '" + DefaultSqlLogin + "' (rights on the Balantro tables only) should be used.";
                if (!save) { Show(ok, true); return; }
                var saveError = cfg.SaveConnectionString(cs);   // 1.7.9: renamed from 'err' (CS0136: Test() already has a local 'err')
                if (saveError != null) { Show(saveError, false); return; }
                FileLog.Write("Database connection saved for this computer (" + cfg.ConnectionStore + "): " + cfg.DatabaseLabel);   // no password
                DialogResult = DialogResult.OK;
                Close();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        void Show(string text, bool good)
        {
            lblResult.ForeColor = good ? Color.DarkGreen : Color.Firebrick;
            lblResult.Text = text;
        }
    }
}
