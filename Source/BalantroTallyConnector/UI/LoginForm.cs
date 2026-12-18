using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using BalantroConnector.App;
using BalantroConnector.Auth;

namespace BalantroConnector.UI
{
    /// <summary>Login with the Balantro account (login API). Only allowed user types (Data Entry Operator) get in.</summary>
    public sealed class LoginForm : Form
    {
        readonly AppConfig cfg;
        readonly TextBox txtEmail, txtPassword;
        readonly Button btnLogin;
        readonly Label lblMsg;
        readonly Label lblInfo;
        /// <summary>1.7.15: a line shown above the fields (for example why the operator was logged out)</summary>
        public string Notice { set { lblInfo.Text = value; lblInfo.ForeColor = Color.DarkRed; } }

        /// <summary>the login, when DialogResult is OK</summary>
        public AuthSession Session;
        /// <summary>1.7.0: /save-service-login only - keep the password of a successful login so it can be stored DPAPI-protected</summary>
        public bool KeepPasswordForService;
        public string ServicePassword;

        public LoginForm(AppConfig cfg, string email, bool again)
        {
            this.cfg = cfg;
            Text = again ? "Balantro Tally Connector - log in again" : "Balantro Tally Connector - log in";
            Font = new Font("Segoe UI", 9.5f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(440, 250);

            var title = new Label { Left = 20, Top = 16, Width = 400, Height = 24, Font = new Font("Segoe UI", 12f, FontStyle.Bold), Text = "Log in with your Balantro account" };
            var info = new Label { Left = 20, Top = 44, Width = 400, Height = 36, Text = again ? "Your login has expired. Log in again to continue." : "Data Entry Operators only. Pull and push need a valid login." };
            lblInfo = info;
            Controls.Add(title);
            Controls.Add(info);
            Controls.Add(new Label { Left = 20, Top = 92, Width = 80, Text = "Email" });
            txtEmail = new TextBox { Left = 110, Top = 89, Width = 300, Text = email ?? "" };
            Controls.Add(new Label { Left = 20, Top = 124, Width = 80, Text = "Password" });
            txtPassword = new TextBox { Left = 110, Top = 121, Width = 300, UseSystemPasswordChar = true };
            lblMsg = new Label { Left = 20, Top = 152, Width = 400, Height = 44, ForeColor = Color.Firebrick };
            btnLogin = new Button { Text = "Log in", Left = 230, Top = 204, Width = 90, Height = 30 };
            var btnCancel = new Button { Text = "Cancel", Left = 326, Top = 204, Width = 90, Height = 30, DialogResult = DialogResult.Cancel };
            btnLogin.Click += (s, e) => DoLogin();
            Controls.AddRange(new Control[] { txtEmail, txtPassword, lblMsg, btnLogin, btnCancel });
            AcceptButton = btnLogin;
            CancelButton = btnCancel;
            Shown += (s, e) => { if (txtEmail.Text != "") txtPassword.Focus(); else txtEmail.Focus(); };
        }

        void DoLogin()
        {
            string email = txtEmail.Text.Trim(), pw = txtPassword.Text;
            btnLogin.Enabled = false;
            lblMsg.ForeColor = Color.DimGray;
            lblMsg.Text = "Checking...";
            Task.Factory.StartNew(() => new AuthService(cfg.LoginApiUrl, cfg.Auth).Login(email, pw)).ContinueWith(t =>
            {
                btnLogin.Enabled = true;
                txtPassword.Text = "";
                if (t.IsFaulted)
                {
                    var ex = t.Exception.GetBaseException();
                    lblMsg.ForeColor = Color.Firebrick;
                    lblMsg.Text = ex is AuthException ? ex.Message : "Login failed: " + ex.Message;
                    FileLog.Write("Login refused for " + email + ": " + lblMsg.Text);
                    txtPassword.Focus();
                    return;
                }
                Session = t.Result;
                if (KeepPasswordForService) ServicePassword = pw;
                FileLog.Write("Login: " + Session);
                DialogResult = DialogResult.OK;
                Close();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }
    }
}
