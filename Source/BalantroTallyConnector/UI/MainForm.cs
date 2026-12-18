using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using BalantroConnector.App;
using BalantroConnector.Auth;
using BalantroConnector.Store;
using BalantroConnector.Sync;
using TallySync;

namespace BalantroConnector.UI
{
    /// <summary>
    /// The connector window. Every action runs on a background thread; the window stays responsive and can stop it.
    /// 1.7.3: the layout and everything that only fills the screen is in MainForm.Layout.cs (and UI/Theme.cs, UI/MaintenanceForm.cs);
    /// this file keeps the actions, the safety checks and the delete / reconcile / push flows unchanged.
    /// </summary>
    public sealed partial class MainForm : Form
    {
        readonly Settings settings = Settings.Load();
        readonly AppConfig cfg;
        SqlStore store;
        AuthSession user;
        Connector conn;
        /// <summary>true when the window was closed with "Log out" (the login window then opens again)</summary>
        public bool LoggedOut;
        /// <summary>1.7.15: true when the logout was the idle logout (the login window then says why)</summary>
        public bool IdleLoggedOut;
        IdleTracker idle;
        IdleWatch idleWatch;
        IdleWarningForm idleWarn;
        bool idleWaitNoted;
        Session session;
        CancellationTokenSource cts;
        readonly List<Control> actionControls = new List<Control>();
        // the screen controls are declared in MainForm.Layout.cs (1.7.3)

        public MainForm(AppConfig cfg, AuthSession user)
        {
            this.cfg = cfg;
            this.user = user;
            store = NewStore();
            Text = "Balantro Tally Connector " + typeof(MainForm).Assembly.GetName().Version.ToString(3);
            Font = Theme.Body;
            BackColor = Theme.Page;
            // 1.7.3: the Connection screen is laid out for a 1280 x 720 screen (working area about 1280 x 680) and larger.
            MinimumSize = new Size(1000, 600);
            var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            Size = new Size(Math.Min(1440, wa.Width), Math.Min(880, wa.Height));
            StartPosition = FormStartPosition.CenterScreen;
            if (wa.Width < 1440 || wa.Height < 880) WindowState = FormWindowState.Maximized;
            BuildUi();
            LoadSettings();
            FileLog.Cleanup();
            AppendLog("Log file: " + FileLog.Today);
            AppendLog("Logged in as " + user + ", valid until " + user.ExpiresUtc.ToLocalTime().ToString("HH:mm"));
            AppendLog("Settings: " + cfg.ConfigFile + "; database " + cfg.DatabaseLabel + " (saved for this computer in " + cfg.ConnectionStore + "); Tally " + cfg.TallyHost + ":" + cfg.TallyPort);
            foreach (var n in cfg.Notes) AppendLog("Note: " + n);
            ShowUser();
            ShowDb();
            StartIdleWatch();
            FormClosing += (s, e) =>
            {
                if (cts != null && !cts.IsCancellationRequested &&
                    MessageBox.Show(this, "An action is still running. Stop it and close?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                { e.Cancel = true; return; }
                if (cts != null) cts.Cancel();
                SaveSettings();
            };
        }

        // ================================================================ layout


        static string LocalTime(DateTime? utc)
        {
            return utc.HasValue ? DateTime.SpecifyKind(utc.Value, DateTimeKind.Utc).ToLocalTime().ToString("dd-MM-yyyy HH:mm") : "";
        }

        /// <summary>Lists the open requests and recent runs. notifyOnly = after Connect: a log line (and a hint) when requests are waiting.</summary>
        void RefreshReconcile(bool notifyOnly)
        {
            if (conn == null || session == null) { if (!notifyOnly && lblRec != null) lblRec.Text = "Connect to the company first (tab 1)."; return; }
            var c = conn;
            var s = session;
            RunSimple(null, ct =>
            {
                if (!notifyOnly) return c.ReconcileList(s);
                // after Connect: a database without the Phase 5 tables (or any error) must not disturb the 1.5.x work
                try { return c.ReconcileList(s); }
                catch (Exception ex) { return new Connector.ReconcileOverview { Problem = ex.Message }; }
            }, o =>
            {
                if (session != s) return;
                if (o.Problem != null)
                {
                    lblRec.Text = "Reconciliation is not available: " + o.Problem;
                    if (!notifyOnly) AppendLog("Reconciliation: " + o.Problem);
                    gridRec.DataSource = null;
                    return;
                }
                var t = new DataTable();
                t.Columns.Add("id", typeof(long));
                foreach (var col in new[] { "Status", "Year", "Period", "Scope", "From", "Requested by", "Requested", "Started", "Ended", "Run by", "Match %", "Truncated", "Message" })
                    t.Columns.Add(col);
                foreach (var r in o.Runs)
                    t.Rows.Add(r.Id, r.Status, r.StrYear, r.DateFrom.ToString("dd-MM-yyyy") + " to " + r.DateTo.ToString("dd-MM-yyyy"), r.Scope, r.RequestedFrom,
                               r.RequestedByEmail, LocalTime(r.RequestedOnUtc), LocalTime(r.StartedOnUtc), LocalTime(r.EndedOnUtc), r.RunByEmail,
                               r.MatchPercent.HasValue ? r.MatchPercent.Value.ToString("0.00") : "", r.IsTruncated ? "Yes" : "", r.ErrorMessage);
                gridRec.DataSource = t;
                lblRec.Text = o.Requested == 0
                    ? "No website request is waiting for " + s.Company.Name + ". Times are shown in this computer's time (stored in UTC)."
                    : o.Requested + " website request(s) waiting. Select one and click Run requested (nothing runs on its own).";
                if (o.Interrupted > 0) AppendLog("Reconciliation: " + o.Interrupted + " run(s) left Running by this computer were marked Failed (interrupted).");
                if (notifyOnly && o.Requested > 0)
                    AppendLog("Reconciliation: " + o.Requested + " request(s) from the website are waiting for this company. Open tab 6 and click Run requested to run one.");
            });
        }

        long? SelectedReconcileId(out string status, out string year)
        {
            status = year = "";
            if (gridRec == null || gridRec.SelectedRows.Count == 0) return null;
            var r = gridRec.SelectedRows[0].DataBoundItem as DataRowView;
            if (r == null || r["id"] == DBNull.Value) return null;
            status = Convert.ToString(r["Status"]);
            year = Convert.ToString(r["Year"]);
            return Convert.ToInt64(r["id"]);
        }

        void RunRequestedReconcile()
        {
            if (!Ready(false, RunRequestedReconcile)) return;
            string status, year;
            var id = SelectedReconcileId(out status, out year);
            if (!id.HasValue) { Warn("Select a request (status Requested) in the list first."); return; }
            if (status != "Requested") { Warn("Run #" + id.Value + " is " + status + ". Only a request with status Requested can be run."); return; }
            if (!ConfirmReconcile("website request #" + id.Value + " (" + year + ")")) return;
            long rid = id.Value;
            RunAction((c, tk) => c.Reconcile(session, rid, null, tk), gridRecResult, false);
        }

        void ReconcileThisYear()
        {
            if (!Ready(true, ReconcileThisYear)) return;
            var parts = new List<string>();
            if (chkRecV.Checked) parts.Add("Vouchers");
            if (chkRecL.Checked) parts.Add("Ledgers");
            if (chkRecS.Checked) parts.Add("Stock");
            if (parts.Count == 0) { Warn("Tick vouchers, ledgers and/or stock."); return; }
            string scope = string.Join(",", parts);
            if (!ConfirmReconcile(session.Year.StrYear + " (" + scope + ")")) return;
            RunAction((c, tk) => c.Reconcile(session, null, scope, tk), gridRecResult, true);
        }

        void ReleaseStuckReconcile()
        {
            if (!Ready(false)) return;
            string status, year;
            var id = SelectedReconcileId(out status, out year);
            if (!id.HasValue || status != "Running") { Warn("Select a run with status Running first."); return; }
            if (MessageBox.Show(this, "Mark run #" + id.Value + " (" + year + ") as Failed?\r\n\r\nDo this only when no connector (on this or another computer) " +
                                "is still working on it - for example after the connector was closed or crashed during the run. Only this run row is changed.",
                                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            if (!EnsureLogin()) return;
            var c = conn; var s = session; long rid = id.Value;
            RunSimple(null, ct => c.ReconcileRelease(s, rid), m => { AppendLog(m); RefreshReconcile(false); });
        }

        bool ConfirmReconcile(string what)
        {
            return MessageBox.Show(this,
                "Reconcile " + what + " for \"" + session.Company.Name + "\"?\r\n\r\n" +
                "The connector reads Tally and Balantro and saves only the list of differences. It does not change, pull, repair or delete " +
                "any data in Tally or Balantro. A large year can take several minutes; Stop ends it safely (nothing is saved).",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        // ================================================================ settings

        void LoadSettings() { }

        void SaveSettings()
        {
            try
            {
                if (cboCompany.SelectedItem != null) settings.LastCompany = cboCompany.SelectedItem.ToString();
                if (cboYear.SelectedItem != null) settings.LastYear = cboYear.SelectedItem.ToString();
                settings.Save();
            }
            catch (Exception ex) { AppendLog("Settings not saved: " + ex.Message); }
        }

        static string StateFolder
        {
            get { return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BalantroConnector", "State"); }
        }

        SqlStore NewStore()
        {
            var st = new SqlStore(cfg.ConnectionString) { CommandTimeoutSeconds = cfg.SqlCommandTimeoutSeconds, BulkFromRows = cfg.BulkFromRows };
            st.Notice = m => { try { BeginInvoke(new Action(() => AppendLog("Database: " + m))); } catch (Exception) { } };
            return st;
        }

        TallyClient NewTallyClient() { return new TallyClient(cfg.TallyHost, cfg.TallyPort); }

        /// <summary>A connector for the logged-in user (it refuses everything once the login has expired).</summary>
        Connector NewConnector()
        {
            var c = new Connector(store, NewTallyClient(), user, cfg.Auth);
            ConnectorSetup.Configure(c, cfg, StateFolder);   // 1.7.0: the same settings as the headless auto pull
            c.ForceFullCheck = chkFullCheck != null && chkFullCheck.Checked;
            // 1.7.12: the window checks that the chosen company is TallyPrime's selected company (the auto pull does not)
            c.ActiveCompanyCheck = cfg.TallyActiveCompanyCheck == "Off" ? Connector.ActiveCheckMode.Off
                                 : cfg.TallyActiveCompanyCheck == "Warn" ? Connector.ActiveCheckMode.Warn : Connector.ActiveCheckMode.Block;
            c.Log += m => BeginInvoke(new Action(() => AppendLog(m)));
            c.Progress += (stage, done, total) => BeginInvoke(new Action(() => ShowProgress(stage, done, total)));
            return c;
        }

        /// <summary>Before every pull and push: the login must still be valid; if it expired, log in again (same user only).</summary>
        bool EnsureLogin()
        {
            if (user.IsValid) return true;
            using (var f = new LoginForm(cfg, user.Email, true))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return false;
                if (f.Session.UserId != user.UserId) { Warn("Please log in again as " + user.Email + ", or use Log out to change the user."); return false; }
                user = f.Session;
            }
            if (conn != null) conn = NewConnector();
            ShowUser();
            ShowDb();
            AppendLog("Logged in again as " + user);
            return true;
        }

        // ================================================================ 1.7.15 idle logout

        /// <summary>
        /// 120 minutes (IdleLogoutMinutes) without mouse / keyboard input in the connector = logged out, like the Log out button.
        /// Timers, list refreshes and a running Pull / Push are not input. A running action is never interrupted: the logout
        /// waits for it to end. A warning with a countdown comes first (IdleWarningMinutes).
        /// </summary>
        void StartIdleWatch()
        {
            idle = new IdleTracker(cfg.Auth.IdleTimeout, cfg.Auth.IdleWarning, DateTime.UtcNow);
            if (!idle.Enabled) { AppendLog("Idle logout is off (IdleLogoutMinutes = 0)."); return; }
            idleWatch = new IdleWatch(idle);
            Application.AddMessageFilter(idleWatch);
            FormClosed += (s, e) => { Application.RemoveMessageFilter(idleWatch); HideIdleWarning(); };
            var t = new System.Windows.Forms.Timer { Interval = 1000 };
            t.Tick += (s, e) => IdleTick();
            t.Start();
            FormClosed += (s, e) => t.Dispose();
            AppendLog("Idle logout: after " + IdleTracker.Text(idle.Timeout) + " without mouse or keyboard activity (a running action is never interrupted).");
        }

        void IdleTick()
        {
            if (LoggedOut || IsDisposed) return;
            var now = DateTime.UtcNow;
            switch (idle.Check(now, cts != null || connecting))
            {
                case IdleTracker.State.Active:
                    HideIdleWarning();
                    idleWaitNoted = false;
                    break;
                case IdleTracker.State.Warning:
                    if (idleWarn == null)
                    {
                        idleWarn = new IdleWarningForm();
                        idleWarn.StayClicked += () => { idle.Input(DateTime.UtcNow); HideIdleWarning(); };
                        idleWarn.LogOutClicked += () => { HideIdleWarning(); LogOut(); };
                        idleWarn.SetCountdown(idle.Remaining(now), IdleTracker.Text(idle.Timeout));
                        idleWarn.Show(this);
                    }
                    else idleWarn.SetCountdown(idle.Remaining(now), IdleTracker.Text(idle.Timeout));
                    break;
                case IdleTracker.State.LogoutWhenActionEnds:
                    HideIdleWarning();
                    if (!idleWaitNoted)
                    {
                        idleWaitNoted = true;
                        AppendLog("No activity for " + IdleTracker.Text(idle.Timeout) + ": you are logged out when the running action ends (it is not interrupted).");
                    }
                    break;
                case IdleTracker.State.LogoutNow:
                    IdleLogOut();
                    break;
            }
        }

        void HideIdleWarning()
        {
            if (idleWarn == null) return;
            var w = idleWarn;
            idleWarn = null;
            try { w.Close(); w.Dispose(); } catch (Exception) { }
        }

        void IdleLogOut()
        {
            HideIdleWarning();
            // a confirmation window left open is cancelled (Cancel changes nothing in every one of them); a message box cannot be
            // closed from here, so the logout waits until it is answered (the timer looks again every second)
            foreach (var f in Application.OpenForms.Cast<Form>().Where(f => f != this && f.Modal).ToList())
            {
                try { f.DialogResult = DialogResult.Cancel; f.Close(); } catch (Exception) { }
            }
            if (!CanFocus) return;
            LoggedOut = true;
            IdleLoggedOut = true;
            AppendLog("Logged out after " + IdleTracker.Text(idle.Timeout) + " without activity: " + user.Email);
            Close();
        }

        void LogOut()
        {
            if (cts != null) { Warn("Stop the running action first."); return; }
            LoggedOut = true;
            AppendLog("Logged out: " + user.Email);
            Close();
        }

        void OpenConfig()
        {
            try { System.Diagnostics.Process.Start("notepad.exe", "\"" + cfg.ConfigFile + "\""); }
            catch (Exception ex) { Warn(ex.Message); }
        }

        // ================================================================ connection actions

        // ---- 1.7.1 / 1.7.2 Tally Company Information

        /// <summary>1.7.12: Refresh list reads the companies AND TallyPrime's selected company again (the same fresh check as Refresh company)</summary>
        void LoadCompanies()
        {
            RefreshCompanyInfo();
        }

        /// <summary>true while the list is filled by the program (not a choice of the operator)</summary>
        bool fillingCompanies;
        /// <summary>true while Connect runs (Pull / Push wait for it)</summary>
        bool connecting;

        /// <summary>1.7.12: fills the list and selects <paramref name="select"/> (the company chosen by PickCompany)</summary>
        void FillCompanies(List<TallyCompany> list, string select)
        {
            fillingCompanies = true;
            try
            {
                cboCompany.Items.Clear();
                foreach (var c in list) cboCompany.Items.Add(c.Name);
                int i = select != null ? cboCompany.Items.IndexOf(select) : -1;
                if (i < 0) i = cboCompany.Items.IndexOf(settings.LastCompany);
                if (cboCompany.Items.Count > 0) cboCompany.SelectedIndex = i >= 0 ? i : 0;
            }
            finally { fillingCompanies = false; }
        }

        /// <summary>
        /// 1.7.12: which company to check: TallyPrime's selected company when TallyPrime says which; otherwise the company chosen in the
        /// list (if still open), then the last used one, then the first open one.
        /// </summary>
        static string PickCompany(List<TallyCompany> list, string selectedInTally, string chosen, string last)
        {
            if (list == null || list.Count == 0) return "";
            foreach (var want in new[] { selectedInTally, chosen, last })
            {
                if (string.IsNullOrEmpty(want)) continue;
                var hit = list.FirstOrDefault(x => Util.EqualFold((x.Name ?? "").Trim(), want.Trim()));
                if (hit != null) return hit.Name;
            }
            return list[0].Name;
        }

        /// <summary>
        /// 1.7.12: ends the session (connector, client, year). Called when another company is chosen, TallyPrime selects another company,
        /// or a Connect fails: Pull and Push can then never run for the previous company.
        /// </summary>
        void Disconnect(string why)
        {
            if (conn == null && session == null) return;
            string was = session != null ? session.Company.Name : "";
            conn = null;
            session = null;
            lblClient.Text = "Not connected" + (was != "" ? " (was \"" + was + "\")" : "") + ". Choose the company and click Connect.";
            lblClient.ForeColor = Theme.Muted;
            tip.SetToolTip(lblClient, "");
            lblDbClient.Text = "Client: not connected";
            cboYear.Items.Clear();
            ShowYearNone();
            grpManual.Enabled = false;
            Text = "Balantro Tally Connector " + typeof(MainForm).Assembly.GetName().Version.ToString(3);
            AppendLog("Disconnected" + (was != "" ? " from \"" + was + "\"" : "") + ": " + why);
        }

        static string Show(decimal? d) { return d.HasValue ? d.Value.ToString("0.00") : "-"; }

        /// <summary>
        /// 1.5.2: Full Data Delete (ALL years of the connected client). Separate from the one-year delete: its own button,
        /// right (FullDataDeleteUserTypes), preview of every year, FULL DELETE + the company name typed, and a last No-default question.
        /// </summary>
        void FullDataDelete()
        {
            if (!Ready(false)) return;
            if (!EnsureLogin()) return;
            var c = conn;
            var s = session;
            RunSimple("Full Data Delete: counting the data of every year of " + s.Party, ct => c.PreviewFullDelete(s), p =>
            {
                if (session != s) { Warn("The company changed meanwhile. Nothing was deleted."); return; }
                string words, company;
                bool go;
                using (var f = new FullDeleteForm(s.Company.Name, s.Party.ToString(), p))
                {
                    go = f.ShowDialog(this) == DialogResult.OK;
                    words = f.TypedWords;
                    company = f.TypedCompany;
                }
                if (go)
                    go = MessageBox.Show(this, "LAST CHECK\r\n\r\nDelete the pulled data of ALL " + p.Years.Count + " financial year(s) of " + s.Party + " (Tally company \"" + s.Company.Name +
                                         "\") from the Balantro database?\r\n\r\nVchHistory " + p.VchLines + " lines, LedgerOpClBalance " + p.OpClRows + " rows, DailyStock " + p.DailyStockRows +
                                         " rows.\r\nMasters, FM entries and Tally are not touched.", "Full Data Delete - ALL years",
                                         MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
                if (!go)
                {
                    RunSimple(null, ct => { c.FullDeleteCancelled(s, p); return true; }, x => AppendLog("Full Data Delete: cancelled, nothing changed."));
                    return;
                }
                RunAction((cn, tk) => cn.FullDataDelete(s, p, words, company, tk), null, false);
            });
        }

        /// <summary>
        /// 1.5.2: Delete Financial Year Data. 1) preview (read only; refused for non-administrators), 2) the operator types
        /// the year exactly, 3) the deletion runs as one action (one SQL transaction). Cancel = nothing changes (logged).
        /// </summary>
        void DeleteYearData()
        {
            if (!Ready(true)) return;
            if (!EnsureLogin()) return;
            var year = session.Year;
            if (cboYear.SelectedItem != null && cboYear.SelectedItem.ToString() != year.StrYear)
            {
                Warn("The year in use is " + year.StrYear + ", but " + cboYear.SelectedItem + " is selected in the list. Click \"Use this year\" first, so there is no doubt which year is deleted.");
                return;
            }
            var c = conn;
            var s = session;
            RunSimple("Delete year data " + year.StrYear + ": counting what would be deleted", ct => c.PreviewYearDelete(s), p =>
            {
                if (session != s || session.Year == null || session.Year.Id != p.YearId) { Warn("The company or year changed meanwhile. Nothing was deleted."); return; }
                string typed;
                bool go;
                using (var f = new YearDeleteForm(s.Company.Name, s.Party.ToString(), p))
                {
                    go = f.ShowDialog(this) == DialogResult.OK;
                    typed = f.TypedYear;
                }
                // 1.7.15: a last explicit Yes / No, as Full Data Delete has (default No)
                if (go)
                    go = MessageBox.Show(this, "LAST CHECK\r\n\r\nDelete the pulled data of the financial year " + p.StrYear + " of " + s.Party + " (Tally company \"" + s.Company.Name +
                                         "\") from the Balantro database?\r\n\r\nVchHistory " + p.VchLines + " lines, LedgerOpClBalance " + p.OpClRows + " rows, DailyStock " + p.DailyStockRows +
                                         " rows. Other years, masters, FM entries and Tally are not touched.", "Delete Financial Year Data - " + p.StrYear,
                                         MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
                if (!go)
                {
                    RunSimple(null, ct => { c.YearDeleteCancelled(s, p); return true; }, x => AppendLog("Delete year data " + p.StrYear + ": cancelled, nothing changed."));
                    return;
                }
                RunAction((cn, tk) => cn.DeleteYearData(s, p, typed, tk), null, true);
            });
        }

        void SaveManualStock()
        {
            decimal o, c;
            decimal? op = null, cl = null;
            if (txtOpenStock.Text.Trim() != "") { if (!decimal.TryParse(txtOpenStock.Text.Trim(), out o)) { Warn("Opening stock is not a number."); return; } op = o; }
            if (txtCloseStock.Text.Trim() != "") { if (!decimal.TryParse(txtCloseStock.Text.Trim(), out c)) { Warn("Closing stock is not a number."); return; } cl = c; }
            RunAction((x, tk) => x.SaveManualStock(session, op, cl, tk), gridPull, true);
        }

        void ConfirmPush(string what, Action go)
        {
            if (!Ready(true, () => ConfirmPush(what, go))) return;
            if (MessageBox.Show(this, "Send " + what + " of " + session.Year.StrYear + " to the Tally company \"" + session.Company.Name + "\"?\r\n\r\n" +
                                "Check that this is the right company (not a live company when you are testing with demo data).",
                                "Push to Tally", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            go();
        }

        /// <summary>Silent check used by automatic refreshes: false (and one log line) when the login has expired.</summary>
        bool LoginStillValid()
        {
            if (user != null && user.IsValid) { expiredNoted = false; return true; }
            if (!expiredNoted) { expiredNoted = true; AppendLog("The login has expired: lists are not refreshed. Log in again (Pull/Push asks for it)."); }
            return false;
        }
        bool expiredNoted;

        string SelectedFailedKind()
        {
            if (gridFailed.SelectedRows.Count == 0) return null;
            var r = gridFailed.SelectedRows[0].DataBoundItem as DataRowView;
            // 1.3: the list can be an information table without a "kind" column (basic mode) - no crash
            if (r == null || !r.Row.Table.Columns.Contains("kind")) return null;
            return Convert.ToString(r["kind"]);
        }

        // ================================================================ refresh grids

        // ================================================================ running actions

        /// <param name="retry">1.7.12: when not connected, Connect the chosen company (with its full company check) and then run this again</param>
        bool Ready(bool needYear, Action retry = null)
        {
            if (cts != null) { Warn("Another action is running."); return false; }
            if (connecting) { Warn("Connecting to the company - please wait a moment."); return false; }
            string chosen = cboCompany.SelectedItem != null ? cboCompany.SelectedItem.ToString() : "";
            if (session != null && chosen != "" && !Util.EqualFold(session.Company.Name.Trim(), chosen.Trim()))
                Disconnect("the company chosen in the list (\"" + chosen + "\") is not the connected company");
            if (conn == null || session == null)
            {
                if (retry != null && chosen != "" && EnsureLogin())
                {
                    AppendLog("Not connected to \"" + chosen + "\" yet: connecting first (with the company check).");
                    ConnectCompany(retry);
                    return false;
                }
                Warn(chosen == "" ? "No company chosen. Click Refresh company (Connection screen): it selects the company open in TallyPrime. Then click Connect."
                                  : "Not connected to \"" + chosen + "\". Click Connect (Connection screen).");
                tabs.SelectedIndex = 0;
                return false;
            }
            if (needYear && session.Year == null) { Warn("Choose the financial year first (Connection screen)."); tabs.SelectedIndex = 0; return false; }
            return true;
        }

        void RunAction(Func<Connector, CancellationToken, SyncReport> action, DataGridView target, bool needYear)
        {
            if (!Ready(needYear, () => RunAction(action, target, needYear))) return;
            if (!ConfirmIfNamesDiffer()) return;   // 1.7.3: a name warning never passes silently
            if (!EnsureLogin()) return;
            var c = conn;
            Busy(true);
            cts = new CancellationTokenSource();
            var token = cts.Token;
            Task.Factory.StartNew(() => action(c, token), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).ContinueWith(t =>
            {
                Busy(false);
                cts = null;
                if (c.LastCompanyCheck != null && c.LastCompanyCheck != coInfo) ShowCompanyInfo(c.LastCompanyCheck);   // 1.7.1
                if (t.IsFaulted) { Error(SqlHelp.Explain(t.Exception.GetBaseException())); return; }
                if (t.IsCanceled) { AppendLog("Stopped."); return; }
                ShowReport(t.Result, target);
                RefreshCounts();
                if (tabs.SelectedIndex == 5) RefreshReconcile(false);
                // 1.5.1: openings of an already-synced year that differ from Tally were held: ask before saving them
                if (t.Result.HeldOpenings.Count > 0) BeginInvoke(new Action(() => AskHeldOpenings(t.Result, target)));
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        /// <summary>
        /// 1.5.1: shows every held opening (saved value, Tally's value, difference). Only when the operator types the
        /// confirmation word are they saved, by pulling the year again with exactly these values (anything changed since
        /// is held again). Cancel = nothing changes; the next pull shows them again.
        /// </summary>
        void AskHeldOpenings(SyncReport r, DataGridView target)
        {
            if (session == null || session.Year == null || session.Year.Id != r.HeldOpeningsYearId)
            {
                AppendLog("Held opening balances were not shown: the financial year was changed. Pull the year again to see them.");
                return;
            }
            var list = r.HeldOpenings.ToList();
            string year = session.Year.StrYear;
            using (var f = new OpeningsConfirmForm(year, list))
            {
                if (f.ShowDialog(this) != DialogResult.OK)
                {
                    AppendLog(list.Count + " opening balance(s) of " + year + " left as saved (not confirmed). They are shown again after the next pull.");
                    return;
                }
            }
            int yearId = r.HeldOpeningsYearId;
            AppendLog("Confirmed by " + conn.User.Email + ": save " + list.Count + " opening balance(s) of " + year + " from Tally.");
            RunAction((c, tk) => c.PullVouchersWithConfirmedOpenings(session, yearId, list, tk), target, true);
        }

        void RunSimple<T>(string message, Func<CancellationToken, T> work, Action<T> done)
        {
            RunSimple(message, work, done, null);
        }

        /// <summary>1.7.12: as RunSimple; <paramref name="failed"/> runs (on the UI thread) when the work failed or was cancelled</summary>
        void RunSimple<T>(string message, Func<CancellationToken, T> work, Action<T> done, Action failed)
        {
            if (message != null) AppendLog(message + "...");
            var ct = new CancellationTokenSource(TimeSpan.FromMinutes(5)).Token;
            Task.Factory.StartNew(() => work(ct), ct).ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    if (failed != null) failed();
                    Error(SqlHelp.Explain(t.Exception.GetBaseException()));
                    return;
                }
                if (t.IsCanceled) { if (failed != null) failed(); return; }
                try { done(t.Result); } catch (Exception ex) { Error(ex.Message); }
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        void Warn(string m) { MessageBox.Show(this, m, Text, MessageBoxButtons.OK, MessageBoxIcon.Information); }

        void Error(string m)
        {
            AppendLog("ERROR: " + m);
            MessageBox.Show(this, m, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>
    /// 1.5.2: the preview of "Delete Financial Year Data": what is deleted, what stays, the other years (untouched),
    /// and the year typed exactly to confirm. Delete is enabled only when the year matches and nothing blocks.
    /// </summary>
    public sealed class YearDeleteForm : Form
    {
        public string TypedYear { get { return txt.Text.Trim(); } }
        readonly TextBox txt;

        public YearDeleteForm(string company, string client, YearDataCounts p)
        {
            Text = "Delete Financial Year Data - " + p.StrYear;
            Font = new Font("Segoe UI", 9f);
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(760, 560);
            var nl = "\r\n";
            var b = new System.Text.StringBuilder();
            b.Append("Tally company: " + company + nl + "Balantro client: " + client + nl);
            b.Append("Financial year: " + p.StrYear + " (YearMaster id " + p.YearId + (p.IsCurrent ? ", current year" : "") + ")" + nl + nl);
            b.Append("WILL BE DELETED from the Balantro database (this client and this year only):" + nl);
            b.Append("  Vouchers (VchHistory):        " + p.Vouchers + " vouchers, " + p.VchLines + " ledger lines" + nl);
            b.Append("  Ledger opening/closing (LedgerOpClBalance): " + p.OpClRows + " rows" + nl);
            b.Append("  Daily stock (DailyStock):     " + p.DailyStockRows + " rows" + nl + nl);
            b.Append("WILL BE RESET:" + nl);
            b.Append("  YearMaster id " + p.YearId + ": voucher checkpoint iVchAlterID " + p.VchAlterId + " -> 0. The row, its id and the stock values (opening " +
                     Amt(p.OpeningStock) + ", closing " + Amt(p.ClosingStock) + ") are kept." + nl + nl);
            b.Append("NOT DELETED (shown only):" + nl);
            b.Append("  BalanceSheetData " + Cnt(p.BalanceSheetRows) + ", PandLAccount " + Cnt(p.PandLRows) + ", ClosingStock " + Cnt(p.ClosingStockRows) + " rows of this year" + nl);
            b.Append("  Ledgers, groups and stock items (masters); Sales, Purchase, Credit/Debit Notes, Bank and Journal entries (FM); anything in Tally." + nl + nl);
            b.Append("OTHER YEARS (not touched):" + nl);
            if (p.OtherYears.Count == 0) b.Append("  none" + nl);
            foreach (var o in p.OtherYears)
                b.Append("  " + o.StrYear + " (id " + o.YearId + "): VchHistory " + o.VchLines + ", LedgerOpClBalance " + o.OpClRows + ", DailyStock " + o.DailyStockRows + ", iVchAlterID " + o.VchAlterId + nl);
            if (p.Blocking.Count > 0)
            {
                b.Append(nl + "CANNOT DELETE:" + nl);
                foreach (var x in p.Blocking) b.Append("  - " + x + nl);
            }
            else b.Append(nl + "After deleting, Pull Vouchers (and Pull Daily Stock) read " + p.StrYear + " again from Tally." + nl);

            var info = new TextBox
            {
                Left = 12, Top = 12, Width = 736, Height = 420, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
                Font = new Font("Consolas", 9f), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right, Text = b.ToString()
            };
            var lbl = new Label { Left = 12, Top = 444, Width = 736, Height = 36, Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                                  Text = "To delete, type the financial year exactly as shown (" + p.StrYear + ") and press Delete. Cancel changes nothing." };
            txt = new TextBox { Left = 12, Top = 484, Width = 200, Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
            var ok = new Button { Text = "Delete", Left = 566, Top = 520, Width = 88, Enabled = false, DialogResult = DialogResult.OK, ForeColor = Color.DarkRed,
                                  Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
            var cancel = new Button { Text = "Cancel", Left = 660, Top = 520, Width = 88, DialogResult = DialogResult.Cancel, Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
            bool blocked = p.Blocking.Count > 0;
            txt.Enabled = !blocked;
            // 1.7.15: the state of the confirmation next to the input; when deletion is blocked, WHY (it was only at the end of the
            // preview text above, so the disabled box looked like a fault)
            var hint = new Label { Left = 222, Top = 480, Width = 526, Height = blocked ? 70 : 34, Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                                   ForeColor = blocked ? Color.DarkRed : Color.DimGray, Text = DeleteConfirm.YearHint(p.Blocking, "", p.StrYear) };
            if (blocked) { ClientSize = new Size(ClientSize.Width, ClientSize.Height + 40); info.Height -= 40; }
            txt.TextChanged += (s, e) =>
            {
                ok.Enabled = DeleteConfirm.YearOk(p.Blocking, txt.Text, p.StrYear);
                hint.Text = DeleteConfirm.YearHint(p.Blocking, txt.Text, p.StrYear);
                hint.ForeColor = ok.Enabled ? Color.DarkGreen : (blocked ? Color.DarkRed : Color.DimGray);
            };
            Controls.AddRange(new Control[] { info, lbl, txt, hint, ok, cancel });
            CancelButton = cancel;
            ActiveControl = blocked ? (Control)cancel : txt;
            if (blocked) { info.SelectionStart = info.TextLength; info.ScrollToCaret(); }
        }

        static string Cnt(int? n) { return n.HasValue ? n.Value.ToString() : "-"; }
        static string Amt(decimal? d) { return d.HasValue ? d.Value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) : "-"; }
    }

    /// <summary>
    /// 1.5.2: the preview of Full Data Delete: every year of the client with its counts, rows not linked to a year, the
    /// tables that stay, and two texts typed exactly: FULL DELETE and the Tally company name.
    /// </summary>
    public sealed class FullDeleteForm : Form
    {
        public string TypedWords { get { return txtWords.Text.Trim(); } }
        public string TypedCompany { get { return txtCompany.Text.Trim(); } }
        readonly TextBox txtWords, txtCompany;

        public FullDeleteForm(string company, string client, ClientDataCounts p)
        {
            Text = "FULL DATA DELETE - ALL financial years - " + company;
            Font = new Font("Segoe UI", 9f);
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(820, 640);
            BackColor = Color.MistyRose;
            var nl = "\r\n";
            var b = new System.Text.StringBuilder();
            b.Append("FULL DATA DELETE - THIS IS NOT THE ONE-YEAR DELETE. EVERY FINANCIAL YEAR OF THE CLIENT IS AFFECTED." + nl + nl);
            b.Append("Tally company: " + company + nl + "Balantro client: " + client + nl + nl);
            b.Append("WILL BE DELETED from the Balantro database (this client only, all years):" + nl);
            b.Append(string.Format("  {0,-12} {1,8} {2,10} {3,10} {4,10} {5,12}", "Year", "YearId", "Vouchers", "VchLines", "OpCl", "DailyStock") + nl);
            foreach (var y in p.Years)
                b.Append(string.Format("  {0,-12} {1,8} {2,10} {3,10} {4,10} {5,12}", y.StrYear, y.YearId, y.Vouchers, y.VchLines, y.OpClRows, y.DailyStockRows) + nl);
            if (p.OrphanVchLines + p.OrphanOpClRows + p.OrphanDailyStockRows > 0)
                b.Append(string.Format("  {0,-12} {1,8} {2,10} {3,10} {4,10} {5,12}", "(no year)", "-", "-", p.OrphanVchLines, p.OrphanOpClRows, p.OrphanDailyStockRows) +
                         "   <- rows of this client whose iYearId is not one of its years" + nl);
            b.Append(string.Format("  {0,-12} {1,8} {2,10} {3,10} {4,10} {5,12}", "TOTAL", "", p.Vouchers, p.VchLines, p.OpClRows, p.DailyStockRows) + nl + nl);
            b.Append("WILL BE RESET: YearMaster.iVchAlterID -> 0 for all " + p.Years.Count + " year(s). The rows, ids and stock values are kept." + nl + nl);
            b.Append("NOT DELETED (rows of this client, shown only):" + nl);
            foreach (var kv in p.Kept) b.Append("  " + kv.Key + ": " + (kv.Value < 0 ? "-" : kv.Value.ToString()) + nl);
            b.Append("  Nothing is sent to Tally. Other clients are not touched." + nl);
            if (p.Blocking.Count > 0)
            {
                b.Append(nl + "CANNOT DELETE:" + nl);
                foreach (var x in p.Blocking) b.Append("  - " + x + nl);
            }
            var info = new TextBox
            {
                Left = 12, Top = 12, Width = 796, Height = 440, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
                Font = new Font("Consolas", 9f), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right, Text = b.ToString()
            };
            var l1 = new Label { Left = 12, Top = 462, Width = 796, Height = 20, Anchor = AnchorStyles.Bottom | AnchorStyles.Left, Text = "1. Type " + Connector.FullDeleteWords + " (capital letters):" };
            txtWords = new TextBox { Left = 12, Top = 484, Width = 300, Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
            var l2 = new Label { Left = 12, Top = 514, Width = 796, Height = 20, Anchor = AnchorStyles.Bottom | AnchorStyles.Left, Text = "2. Type the Tally company name exactly: " + company };
            txtCompany = new TextBox { Left = 12, Top = 536, Width = 500, Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
            var ok = new Button { Text = "Delete ALL years", Left = 586, Top = 598, Width = 128, Enabled = false, DialogResult = DialogResult.OK, ForeColor = Color.White,
                                  BackColor = Color.DarkRed, UseVisualStyleBackColor = false, Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
            var cancel = new Button { Text = "Cancel", Left = 720, Top = 598, Width = 88, DialogResult = DialogResult.Cancel, Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
            bool blocked = p.Blocking.Count > 0;
            txtWords.Enabled = txtCompany.Enabled = !blocked;
            // 1.7.15: the state of the confirmation, or why it is blocked, next to the inputs
            var hint = new Label { Left = 12, Top = 564, Width = 566, Height = 32, Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                                   ForeColor = blocked ? Color.DarkRed : Color.DimGray, Text = DeleteConfirm.FullHint(p.Blocking, "", "", company) };
            if (blocked) { hint.Top = 556; hint.Height = 80; ClientSize = new Size(ClientSize.Width, ClientSize.Height + 40); info.Height -= 40; }
            EventHandler check = (s, e) =>
            {
                ok.Enabled = DeleteConfirm.FullOk(p.Blocking, txtWords.Text, txtCompany.Text, company);
                hint.Text = DeleteConfirm.FullHint(p.Blocking, txtWords.Text, txtCompany.Text, company);
                hint.ForeColor = ok.Enabled ? Color.DarkGreen : (blocked ? Color.DarkRed : Color.DimGray);
            };
            txtWords.TextChanged += check;
            txtCompany.TextChanged += check;
            Controls.AddRange(new Control[] { info, l1, txtWords, l2, txtCompany, hint, ok, cancel });
            CancelButton = cancel;
            ActiveControl = blocked ? (Control)cancel : txtWords;
            if (blocked) { info.SelectionStart = info.TextLength; info.ScrollToCaret(); }
        }
    }

    /// <summary>1.5.1: lists the held opening balances and asks the operator to type SAVE OPENINGS before they are saved.</summary>
    public sealed class OpeningsConfirmForm : Form
    {
        public const string Word = "SAVE OPENINGS";

        public OpeningsConfirmForm(string year, List<OpeningDiff> list)
        {
            Text = "Opening balances of " + year + " differ from Tally";
            Font = new Font("Segoe UI", 9f);
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(760, 520);
            var lbl = new Label
            {
                Left = 12, Top = 10, Width = 736, Height = 64, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Text = list.Count + " ledger opening balance(s) of " + year + " are already saved in Balantro and differ from what Tally gives now. " +
                       "They were NOT changed. Check them in Tally first. To save Tally's values, type " + Word + " and press Save. " +
                       "Cancel keeps the saved values (the next pull shows them again)."
            };
            var txtList = new TextBox
            {
                Left = 12, Top = 78, Width = 736, Height = 366, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
                Font = new Font("Consolas", 9f), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                Text = string.Join("\r\n", list.Select(d => d.ToString())) + "\r\n\r\nTotal difference: " +
                       list.Sum(d => d.Difference).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
            };
            var txt = new TextBox { Left = 12, Top = 456, Width = 300, Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
            var ok = new Button { Text = "Save", Left = 566, Top = 484, Width = 88, Enabled = false, DialogResult = DialogResult.OK, Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
            var cancel = new Button { Text = "Cancel", Left = 660, Top = 484, Width = 88, DialogResult = DialogResult.Cancel, Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
            txt.TextChanged += (s, e) => ok.Enabled = txt.Text.Trim() == Word;
            Controls.AddRange(new Control[] { lbl, txtList, txt, ok, cancel });
            CancelButton = cancel;
        }
    }

    /// <summary>Asks the user to type a word (a database name) before a step that writes to a non-test database.</summary>
    public sealed class ConfirmForm : Form
    {
        public ConfirmForm(string title, string message, string expected)
        {
            Text = title;
            Font = new Font("Segoe UI", 9f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(520, 230);
            var lbl = new Label { Left = 12, Top = 12, Width = 496, Height = 120, Text = message };
            var txt = new TextBox { Left = 12, Top = 140, Width = 496 };
            var ok = new Button { Text = "Confirm", Left = 326, Top = 182, Width = 88, Enabled = false, DialogResult = DialogResult.OK };
            var cancel = new Button { Text = "Cancel", Left = 420, Top = 182, Width = 88, DialogResult = DialogResult.Cancel };
            txt.TextChanged += (s, e) => ok.Enabled = txt.Text.Trim() == expected;
            Controls.AddRange(new Control[] { lbl, txt, ok, cancel });
            AcceptButton = ok;
            CancelButton = cancel;
        }
    }
}
