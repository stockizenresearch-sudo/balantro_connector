using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using BalantroConnector.App;
using BalantroConnector.Auth;
using BalantroConnector.Store;
using BalantroConnector.Sync;
using TallySync;

namespace BalantroConnector.UI
{
    /// <summary>
    /// 1.7.3: the screen of the Connector, redesigned (header, six sections, Connection dashboard, cards, readable tables).
    /// Only layout and display live here. Every button calls the same action methods as 1.7.2 (in MainForm.cs or here, unchanged
    /// in what they do): Connect, Use this year, Pull, Push, approved retries, confirmations, reconcile, the two deletes.
    /// The layout uses TableLayoutPanel rows / columns (percent and fixed sizes) and docking, not fixed screen positions, so it
    /// follows the window size. The Connection screen is sized to fit a 1280 x 720 screen without scrolling.
    /// </summary>
    public sealed partial class MainForm
    {
        // ---- shell
        TabControl tabs;
        Label hdrUser, hdrCompany, hdrYear, hdrSession;
        TextBox txtLog;
        Panel pnlLog;
        Button btnLog, btnStop;
        ProgressBar progress;
        Label lblProgress, lblLast;
        ToolTip tip, tipCopy;
        static readonly Color ChipBack = Color.FromArgb(38, 63, 110);

        // ---- Connection dashboard
        ComboBox cboCompany, cboYear;
        Card cardTally, cardDb;
        Label lblTallyState, lblTallyAddr, lblTallyCount;
        Label lblDbState, lblDbName, lblDbClient;
        Label lblClient;
        Panel pnlYearSel;
        Label lblYearSel, lblYearDates, lblYear;
        StatusBanner coBanner;
        Label lblCoMsg, lblCoOpen, lblCoRegName, lblCoClient, lblCoCopy;
        TextBox txtCoGuid, txtCoRegGuid;
        Button btnCopyId, btnNavFailed;
        CompanyIdentityInfo coInfo;

        // ---- Pull
        CheckBox chkFull, chkStockFrom, chkFullCheck;
        DateTimePicker dtStockFrom;
        TextBox txtOpenStock, txtCloseStock;
        GroupBox grpManual;
        DataGridView gridPull;

        // ---- Push
        DataGridView gridPush;
        readonly Dictionary<string, Label> pushCountLabels = new Dictionary<string, Label>();

        // ---- Failed entries
        DataGridView gridFailed;
        TextBox txtFailedDetail;
        Label lblFailedInfo;
        Label lblPushNote;     // 1.7.17: result of the Refresh of failed entries (Push tab banner)

        // ---- Activity history
        DataGridView gridRuns, gridRunItems;
        TextBox txtRunDetail;

        // ---- Reconciliation
        DataGridView gridRec, gridRecResult;
        CheckBox chkRecV, chkRecL, chkRecS;
        Label lblRec;

        /// <summary>the result summary (Added / Changed / Unchanged / Failed / Removed) shown above each result table</summary>
        sealed class ResultSummary { public Tile[] Tiles; public Label Status; }
        readonly Dictionary<DataGridView, ResultSummary> summaries = new Dictionary<DataGridView, ResultSummary>();

        // ================================================================== shell

        void BuildUi()
        {
            tip = new ToolTip { AutoPopDelay = 20000, InitialDelay = 400, ReshowDelay = 200 };
            tipCopy = new ToolTip();

            // status bar (bottom): progress, current step, last message, activity log, Stop
            var status = new Panel { Dock = DockStyle.Bottom, Height = 38, BackColor = Color.White, Padding = new Padding(10, 5, 10, 5) };
            status.Paint += (s, e) => { using (var pen = new Pen(Theme.Border)) e.Graphics.DrawLine(pen, 0, 0, status.Width, 0); };
            var st = Theme.Table(new[] { "170", "34%", "66%", "auto", "auto" }, new[] { "100%" });
            progress = new ProgressBar { Dock = DockStyle.Fill, Margin = new Padding(0, 5, 12, 5) };
            lblProgress = Theme.Lbl("Ready", Theme.BodyBold);
            lblLast = Theme.Lbl("", Theme.Small, Theme.Muted);
            btnLog = Theme.Quiet("Show activity log", 150);
            btnLog.Height = 28;
            btnLog.Margin = new Padding(8, 0, 0, 0);
            btnLog.Click += (s, e) => ToggleLog();
            tip.SetToolTip(btnLog, "Show or hide the detailed activity log of this session (also saved in the daily log file).");
            btnStop = Theme.Secondary("Stop", 90);
            btnStop.Height = 28;
            btnStop.Margin = new Padding(8, 0, 0, 0);
            btnStop.Enabled = false;
            btnStop.Click += (s, e) => { if (cts != null) { cts.Cancel(); AppendLog("Stopping after the current step..."); } };
            tip.SetToolTip(btnStop, "Stop the running action safely after its current step. What was saved stays saved.");
            st.Controls.Add(progress, 0, 0);
            st.Controls.Add(lblProgress, 1, 0);
            st.Controls.Add(lblLast, 2, 0);
            st.Controls.Add(btnLog, 3, 0);
            st.Controls.Add(btnStop, 4, 0);
            status.Controls.Add(st);

            // activity log (hidden by default so the Connection screen fits; "Show activity log" opens it)
            pnlLog = new Panel { Dock = DockStyle.Bottom, Height = 180, Visible = false, BackColor = Theme.Page, Padding = new Padding(8, 6, 8, 4) };
            txtLog = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Consolas", 8.5f),
                                   BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle };
            pnlLog.Controls.Add(txtLog);

            tabs = new TabControl { Dock = DockStyle.Fill, Font = Theme.Tab, Padding = new Point(14, 6), ShowToolTips = true, ImageList = TabIcons() };
            tabs.TabPages.Add(ConnectionTab());
            tabs.TabPages.Add(PullTab());
            tabs.TabPages.Add(PushTab());
            tabs.TabPages.Add(FailedTab());
            tabs.TabPages.Add(HistoryTab());
            tabs.TabPages.Add(ReconcileTab());
            tabs.SelectedIndexChanged += (s, e) =>
            {
                if (tabs.SelectedIndex == 2) RefreshCounts();
                if (tabs.SelectedIndex == 3) RefreshFailed();
                if (tabs.SelectedIndex == 4) RefreshHistory();
                if (tabs.SelectedIndex == 5) RefreshReconcile(false);
            };

            var header = Header();
            // docking order: the last control added is docked first (outermost)
            Controls.Add(tabs);
            Controls.Add(pnlLog);
            Controls.Add(status);
            Controls.Add(header);
            tabs.BringToFront();

            // the login validity shown in the header follows the clock
            var clock = new System.Windows.Forms.Timer { Interval = 60000 };
            clock.Tick += (s, e) => ShowUser();
            clock.Start();
        }

        void ToggleLog()
        {
            pnlLog.Visible = !pnlLog.Visible;
            btnLog.Text = pnlLog.Visible ? "Hide activity log" : "Show activity log";
        }

        ImageList TabIcons()
        {
            var il = new ImageList { ImageSize = new Size(20, 20), ColorDepth = ColorDepth.Depth32Bit };
            foreach (var sym in new[] { "\u21C4", "\u2193", "\u2191", "\u26A0", "\u2261", "\u2696" })
                il.Images.Add(Theme.Glyph(sym, Theme.Blue, 20));
            return il;
        }

        TabPage Page(string text, int icon, string tooltip)
        {
            return new TabPage(text + "  ") { ImageIndex = icon, ToolTipText = tooltip, BackColor = Theme.Page, Padding = new Padding(6), UseVisualStyleBackColor = false };
        }

        Panel Header()
        {
            var h = new Panel { Dock = DockStyle.Top, Height = 54, BackColor = Theme.Navy, Padding = new Padding(14, 0, 12, 0) };
            var t = Theme.Table(new[] { "auto", "100%" }, new[] { "100%" });
            t.BackColor = Theme.Navy;
            var title = new FlowLayoutPanel { AutoSize = true, WrapContents = false, BackColor = Theme.Navy, Margin = new Padding(0), Anchor = AnchorStyles.Left };
            title.Controls.Add(new Label { Text = "\u21C4", Font = new Font(Theme.SymbolFont, 17f), ForeColor = Color.White, AutoSize = true, Margin = new Padding(0, 11, 8, 0) });
            title.Controls.Add(new Label { Text = "Balantro Tally Connector", Font = Theme.AppTitle, ForeColor = Color.White, AutoSize = true, Margin = new Padding(0, 14, 6, 0) });
            title.Controls.Add(new Label { Text = "v" + typeof(MainForm).Assembly.GetName().Version.ToString(3), Font = Theme.Small, ForeColor = Theme.NavyText,
                                           AutoSize = true, Margin = new Padding(0, 20, 0, 0) });
            var right = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false, BackColor = Theme.Navy,
                                              Margin = new Padding(0), Padding = new Padding(0, 12, 0, 0) };
            var logout = new Button { Text = "Log out", FlatStyle = FlatStyle.Flat, BackColor = Theme.Navy, ForeColor = Color.White, Font = Theme.BodyBold,
                                      Width = 90, Height = 30, Cursor = Cursors.Hand, UseVisualStyleBackColor = false, Margin = new Padding(10, 0, 0, 0) };
            logout.FlatAppearance.BorderColor = Theme.NavyText;
            logout.FlatAppearance.MouseOverBackColor = ChipBack;
            logout.Click += (s, e) => LogOut();
            actionControls.Add(logout);
            tip.SetToolTip(logout, "Log out and return to the login window.");
            hdrSession = Chip();
            hdrYear = Chip();
            hdrCompany = Chip();
            hdrUser = Chip();
            right.Controls.Add(logout);
            right.Controls.Add(hdrSession);
            right.Controls.Add(hdrYear);
            right.Controls.Add(hdrCompany);
            right.Controls.Add(hdrUser);
            t.Controls.Add(title, 0, 0);
            t.Controls.Add(right, 1, 0);
            h.Controls.Add(t);
            return h;
        }

        static Label Chip()
        {
            return new Label { AutoSize = false, Height = 30, ForeColor = Color.White, BackColor = ChipBack, Font = Theme.Body, TextAlign = ContentAlignment.MiddleCenter,
                               Margin = new Padding(6, 0, 0, 0), AutoEllipsis = true, Padding = new Padding(6, 0, 6, 0) };
        }

        static void SetChip(Label l, string text, int maxWidth)
        {
            l.Text = text;
            l.Width = Math.Min(maxWidth, TextRenderer.MeasureText(text, l.Font).Width + 24);
        }

        /// <summary>"DataEntryOperator" -> "Data Entry Operator"</summary>
        static string RoleText(string type)
        {
            return Regex.Replace(type ?? "", "(?<=[a-z])(?=[A-Z])", " ");
        }

        void ShowUser()
        {
            if (hdrUser == null) return;
            SetChip(hdrUser, "\u263A  " + user.Name + "  \u00B7  " + RoleText(user.Type), 260);
            SetChip(hdrCompany, session != null ? "Company: " + session.Company.Name : "Company: not connected", 260);
            SetChip(hdrYear, session != null && session.Year != null ? "Year: " + session.Year.StrYear : "Year: not selected", 130);
            bool valid = user.IsValid;
            SetChip(hdrSession, (valid ? "Session until " : "Session expired at ") + user.ExpiresUtc.ToLocalTime().ToString("HH:mm"), 170);
            hdrSession.BackColor = valid ? ChipBack : Theme.Red;
            tip.SetToolTip(hdrUser, user.Name + " <" + user.Email + ">  (" + user.Type + ")");
            tip.SetToolTip(hdrCompany, session != null ? "Tally company \"" + session.Company.Name + "\" - Balantro client " + session.Party : "Connect to a company on the Connection screen.");
            tip.SetToolTip(hdrSession, "Your login is valid until " + user.ExpiresUtc.ToLocalTime().ToString("dd-MM-yyyy HH:mm") + " (MaxSessionHours). After that, Pull and Push ask you to log in again. " +
                                       "1.7.15: without mouse or keyboard activity for " + BalantroConnector.App.IdleTracker.Text(cfg.Auth.IdleTimeout) + " you are logged out (a running action is never interrupted).");
        }

        /// <summary>registers a button as an action control (disabled while an action runs)</summary>
        Button Act(Button b, EventHandler click, string tooltip = null, bool isAction = true)
        {
            b.Click += click;
            if (isAction) actionControls.Add(b);
            if (tooltip != null) tip.SetToolTip(b, tooltip);
            return b;
        }

        // ================================================================== 1. Connection dashboard

        TabPage ConnectionTab()
        {
            var p = Page("Connection", 0, "Is Tally connected, is Balantro connected, is the correct company open, and which financial year is selected.");
            var root = Theme.Table(new[] { "57%", "43%" }, new[] { "100%" });
            root.BackColor = Theme.Page;

            var left = Theme.Table(new[] { "50%", "50%" }, new[] { "138", "100%" });
            left.BackColor = Theme.Page;
            left.Controls.Add(TallyCard(), 0, 0);
            left.Controls.Add(BalantroCard(), 1, 0);
            var ver = VerificationCard();
            left.Controls.Add(ver, 0, 1);
            left.SetColumnSpan(ver, 2);

            var right = Theme.Table(new[] { "100%" }, new[] { "128", "158", "100%", "50" });
            right.BackColor = Theme.Page;
            right.Controls.Add(CompanyCard(), 0, 0);
            right.Controls.Add(YearCard(), 0, 1);
            right.Controls.Add(QuickNavCard(), 0, 2);
            right.Controls.Add(MaintenanceStrip(), 0, 3);

            root.Controls.Add(left, 0, 0);
            root.Controls.Add(right, 1, 0);
            p.Controls.Add(root);
            cboCompany.SelectedIndexChanged += (s, e) =>
            {
                if (fillingCompanies) return;   // filled by the program: the caller shows the check
                // 1.7.12: another company chosen = the session of the previous company ends (no Pull / Push for it any more)
                string chosen = cboCompany.SelectedItem != null ? cboCompany.SelectedItem.ToString() : "";
                if (session != null && !Util.EqualFold(session.Company.Name.Trim(), chosen.Trim()))
                    Disconnect("another company (\"" + chosen + "\") was chosen in the list");
                ClearCompanyInfo("The company chosen in the list changed. Click Refresh company to check it, or Connect.");
            };
            return p;
        }

        Card TallyCard()
        {
            cardTally = new Card("TallyPrime");
            cardTally.AddAction(Act(Theme.Secondary("Test connection", 130), (s, e) => TestTally(), "Ask TallyPrime which companies are open. Nothing is changed."));
            var t = Theme.Table(new[] { "100%" }, new[] { "26", "22", "22", "100%" });
            lblTallyState = Theme.Lbl("", Theme.BodyBold);
            lblTallyAddr = Theme.Lbl("Server: " + cfg.TallyHost + ":" + cfg.TallyPort, Theme.Body, Theme.Muted);
            lblTallyCount = Theme.Lbl("Companies open: -", Theme.Body, Theme.Muted);
            t.Controls.Add(lblTallyState, 0, 0);
            t.Controls.Add(lblTallyAddr, 0, 1);
            t.Controls.Add(lblTallyCount, 0, 2);
            cardTally.Body.Controls.Add(t);
            tip.SetToolTip(lblTallyAddr, "TallyHost / TallyPort in the .config file. TallyPrime must allow XML access: F1 Help > Settings > Connectivity: Server or Both.");
            SetTallyState(Theme.Tone.Neutral, "Not tested yet", null);
            return cardTally;
        }

        void SetTallyState(Theme.Tone tone, string text, int? count)
        {
            lblTallyState.Text = "\u25CF  " + text;
            lblTallyState.ForeColor = tone == Theme.Tone.Neutral ? Theme.Grey : Theme.Fore(tone);
            cardTally.Accent = tone == Theme.Tone.Neutral ? Color.Empty : Theme.Fore(tone);
            cardTally.Invalidate();
            if (count.HasValue) lblTallyCount.Text = "Companies open: " + count.Value;
        }

        Card BalantroCard()
        {
            cardDb = new Card("Balantro");
            cardDb.AddAction(Act(Theme.Secondary("Test", 64), (s, e) => TestDatabase(), "Check the connection to the Balantro database and its tables. Nothing is changed."));
            var settingsBtn = cardDb.AddAction(Theme.Quiet("Settings \u25BE", 96));
            var menu = new ContextMenuStrip();
            menu.ShowItemToolTips = true;
            var dbItem = menu.Items.Add("Database connection... (administrator)", null, (s, e) => EditDatabase());
            // 1.7.11: maintenance only; operators never change the connection (it is provisioned automatically)
            dbItem.Enabled = AdminAccess.IsElevatedAdministrator;
            if (!dbItem.Enabled) dbItem.ToolTipText = AdminAccess.HowTo;
            menu.Items.Add("Open the .config file", null, (s, e) => OpenConfig());
            settingsBtn.Click += (s, e) => menu.Show(settingsBtn, new Point(0, settingsBtn.Height));
            tip.SetToolTip(settingsBtn, "Change the database connection, or open the settings file.");
            var t = Theme.Table(new[] { "100%" }, new[] { "26", "22", "22", "100%" });
            lblDbState = Theme.Lbl("", Theme.BodyBold);
            lblDbName = Theme.Lbl("", Theme.Body, Theme.Muted);
            lblDbClient = Theme.Lbl("Client: not connected", Theme.Body, Theme.Muted);
            t.Controls.Add(lblDbState, 0, 0);
            t.Controls.Add(lblDbName, 0, 1);
            t.Controls.Add(lblDbClient, 0, 2);
            cardDb.Body.Controls.Add(t);
            SetDbState(Theme.Tone.Neutral, "Not tested yet");
            return cardDb;
        }

        void SetDbState(Theme.Tone tone, string text)
        {
            lblDbState.Text = "\u25CF  " + text;
            lblDbState.ForeColor = tone == Theme.Tone.Neutral ? Theme.Grey : Theme.Fore(tone);
            cardDb.Accent = tone == Theme.Tone.Neutral ? Color.Empty : Theme.Fore(tone);
            cardDb.Invalidate();
        }

        Card CompanyCard()
        {
            var c = new Card("Tally Company");
            tip.SetToolTip(c.TitleLabel, "Choose the company open in TallyPrime, then connect it to its Balantro client.");
            var t = Theme.Table(new[] { "100%", "auto", "auto" }, new[] { "38", "100%" });
            cboCompany = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 6, 8, 0), Font = Theme.Body };
            tip.SetToolTip(cboCompany, "The companies open in TallyPrime.");
            t.Controls.Add(cboCompany, 0, 0);
            var refresh = Act(Theme.Secondary("Refresh list", 104), (s, e) => LoadCompanies(), "Read the list of companies open in TallyPrime again.");
            refresh.Margin = new Padding(0, 2, 6, 0);
            t.Controls.Add(refresh, 1, 0);
            var connect = Act(Theme.Primary("Connect", 104), (s, e) => ConnectCompany(),
                              "Connect to the chosen company: finds its Balantro client by the company ID and checks the registration. Nothing is pulled or pushed.");
            connect.Margin = new Padding(0, 2, 0, 0);
            t.Controls.Add(connect, 2, 0);
            lblClient = Theme.Lbl("Not connected. Choose the company and click Connect.", Theme.Body, Theme.Muted);
            t.Controls.Add(lblClient, 0, 1);
            t.SetColumnSpan(lblClient, 3);
            c.Body.Controls.Add(t);
            return c;
        }

        Card YearCard()
        {
            var c = new Card("Financial Year");
            tip.SetToolTip(c.TitleLabel, "Pull and Push work on the selected financial year only.");
            var t = Theme.Table(new[] { "100%", "auto" }, new[] { "38", "100%" });
            cboYear = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 6, 8, 0), Font = Theme.Body };
            t.Controls.Add(cboYear, 0, 0);
            var use = Act(Theme.Primary("Use this year", 112), (s, e) => ChooseYear(), "Select this financial year for Pull and Push.");
            use.Margin = new Padding(0, 2, 0, 0);
            t.Controls.Add(use, 1, 0);
            pnlYearSel = new Panel { Dock = DockStyle.Fill, BackColor = Theme.GreyLight, Margin = new Padding(0, 4, 0, 0), Padding = new Padding(10, 2, 10, 2) };
            var y = Theme.Table(new[] { "55%", "45%" }, new[] { "55%", "45%" });
            lblYearSel = Theme.Lbl("No year selected yet", Theme.CardTitle, Theme.Grey);
            lblYearDates = Theme.Lbl("Pull and Push work on the selected year only.", Theme.Small, Theme.Muted);
            lblYear = Theme.WrapLbl("", Theme.Small, Theme.Muted);
            y.Controls.Add(lblYearSel, 0, 0);
            y.Controls.Add(lblYearDates, 0, 1);
            y.Controls.Add(lblYear, 1, 0);
            y.SetRowSpan(lblYear, 2);
            pnlYearSel.Controls.Add(y);
            t.Controls.Add(pnlYearSel, 0, 1);
            t.SetColumnSpan(pnlYearSel, 2);
            c.Body.Controls.Add(t);
            return c;
        }

        Card QuickNavCard()
        {
            var c = new Card("Go to");
            var t = Theme.Table(new[] { "50%", "50%" }, new[] { "50%", "50%" });
            t.Controls.Add(Nav("\u2193", "Pull from Tally", "Bring Tally data into Balantro", 1), 0, 0);
            t.Controls.Add(Nav("\u2191", "Push to Tally", "Send saved entries to Tally", 2), 1, 0);
            btnNavFailed = Nav("\u26A0", "Failed Entries", "Entries Tally did not accept", 3);
            t.Controls.Add(btnNavFailed, 0, 1);
            t.Controls.Add(Nav("\u2261", "Activity History", "What was done, and when", 4), 1, 1);
            c.Body.Controls.Add(t);
            return c;
        }

        Button Nav(string symbol, string title, string sub, int tab)
        {
            var b = new Button
            {
                Text = title + "\r\n" + sub, Font = Theme.Body, ForeColor = Theme.Text, BackColor = Color.White, FlatStyle = FlatStyle.Flat, Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft, ImageAlign = ContentAlignment.MiddleLeft, TextImageRelation = TextImageRelation.ImageBeforeText,
                Image = Theme.Glyph(symbol, Theme.Blue, 26), Margin = new Padding(3), Padding = new Padding(8, 0, 4, 0), Cursor = Cursors.Hand, UseVisualStyleBackColor = false,
            };
            b.FlatAppearance.BorderColor = Theme.Border;
            b.FlatAppearance.MouseOverBackColor = Theme.BlueLight;
            b.Click += (s, e) => tabs.SelectedIndex = tab;
            tip.SetToolTip(b, "Open " + title + ".");
            return b;
        }

        Control MaintenanceStrip()
        {
            var t = Theme.Table(new[] { "auto", "100%" }, new[] { "100%" });
            t.BackColor = Theme.Page;
            t.Padding = new Padding(6, 4, 6, 4);
            var b = Act(Theme.Quiet("Data Cleanup & Maintenance...", 220), (s, e) => OpenMaintenance(),
                        "Delete the pulled data of one financial year or of all years from Balantro, so it can be pulled again. Each option asks for confirmation.");
            t.Controls.Add(b, 0, 0);
            t.Controls.Add(Theme.Lbl("Delete pulled data of one year or all years (Balantro only, never Tally).", Theme.Small, Theme.Muted), 1, 0);
            return t;
        }

        /// <summary>1.7.3: opens the maintenance window; the chosen delete runs through the unchanged DeleteYearData / FullDataDelete.</summary>
        void OpenMaintenance()
        {
            if (cts != null) { Warn("Another action is running."); return; }
            MaintenanceForm.Choice choice;
            using (var f = new MaintenanceForm(session != null ? session.Company.Name : "", session != null ? session.Party.ToString() : "",
                                               session != null && session.Year != null ? session.Year.StrYear : null, session != null))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
                choice = f.Chosen;
            }
            if (choice == MaintenanceForm.Choice.OneYear) DeleteYearData();
            else if (choice == MaintenanceForm.Choice.AllYears) FullDataDelete();
        }

        // ---- Company Verification

        Card VerificationCard()
        {
            var c = new Card("Company Verification", "Checks that the company open in TallyPrime is the company registered for this Balantro account.");
            c.AddAction(Act(Theme.Secondary("Refresh company", 140), (s, e) => RefreshCompanyInfo(),
                            "Read the company open in TallyPrime again and compare it with the registered company. Nothing is changed."));
            var t = Theme.Table(new[] { "50%", "50%" }, new[] { "62", "58", "100%" });
            coBanner = new StatusBanner();
            t.Controls.Add(coBanner, 0, 0);
            t.SetColumnSpan(coBanner, 2);
            lblCoMsg = Theme.WrapLbl("", Theme.Body);
            lblCoMsg.Margin = new Padding(2, 6, 2, 0);
            t.Controls.Add(lblCoMsg, 0, 1);
            t.SetColumnSpan(lblCoMsg, 2);
            t.Controls.Add(CompanyBlock(true), 0, 2);
            t.Controls.Add(CompanyBlock(false), 1, 2);
            c.Body.Controls.Add(t);
            ClearCompanyInfo("Click Test connection or Refresh company to check the company open in TallyPrime.");
            return c;
        }

        Panel CompanyBlock(bool current)
        {
            var p = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Page, Margin = new Padding(current ? 0 : 5, 6, current ? 5 : 0, 0), Padding = new Padding(10, 6, 10, 6) };
            var t = Theme.Table(new[] { "100%" }, new[] { "20", "17", "26", "17", "28", "100%" });
            t.Controls.Add(Theme.Lbl(current ? "Current Tally Company" : "Registered Balantro Company", Theme.BodyBold, Theme.Navy), 0, 0);
            t.Controls.Add(Theme.Lbl(current ? "The company open in TallyPrime now." : "The company linked to this Balantro account.", Theme.Small, Theme.Muted), 0, 1);
            var name = Theme.Lbl("-", Theme.CardTitle, Theme.Text);
            t.Controls.Add(name, 0, 2);
            t.Controls.Add(Theme.Lbl("Company ID (GUID)", Theme.Small, Theme.Muted), 0, 3);
            // read-only but selectable: the exact ID can also be selected and copied with Ctrl+C
            var id = new TextBox { ReadOnly = true, BackColor = Color.White, Font = Theme.Mono, Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 2, 0, 0) };
            t.Controls.Add(id, 0, 4);
            if (current)
            {
                lblCoOpen = name;
                txtCoGuid = id;
                var row = Theme.Table(new[] { "auto", "100%" }, new[] { "100%" });
                btnCopyId = Act(Theme.Secondary("Copy ID", 100), (s, e) => CopyCompanyGuid(),
                                "Copy this company ID exactly as TallyPrime reported it to the Windows clipboard.", false);
                btnCopyId.Height = 26;
                btnCopyId.Margin = new Padding(0, 3, 8, 0);
                lblCoCopy = Theme.Lbl("", Theme.Small, Theme.Muted);
                row.Controls.Add(btnCopyId, 0, 0);
                row.Controls.Add(lblCoCopy, 1, 0);
                t.Controls.Add(row, 0, 5);
            }
            else
            {
                lblCoRegName = name;
                txtCoRegGuid = id;
                lblCoClient = Theme.Lbl("Balantro account: -", Theme.Body, Theme.Muted);
                t.Controls.Add(lblCoClient, 0, 5);
            }
            p.Controls.Add(t);
            return p;
        }

        void ClearCompanyInfo(string why)
        {
            if (coBanner == null) return;
            coInfo = null;
            lblCoOpen.Text = cboCompany != null && cboCompany.SelectedItem != null ? cboCompany.SelectedItem.ToString() : "-";
            lblCoOpen.ForeColor = Theme.Text;
            txtCoGuid.Text = "";
            lblCoRegName.Text = "-";
            lblCoRegName.ForeColor = Theme.Text;
            txtCoRegGuid.Text = "";
            lblCoClient.Text = "Balantro account: " + (session != null ? session.Party.Name : "-");
            lblCoCopy.Text = "";
            coBanner.Set(Theme.Tone.Neutral, "Not checked yet", "Click Refresh company to check.");
            lblCoMsg.ForeColor = Theme.Text;
            lblCoMsg.Text = why + " Pull and Push always check the company themselves before they read or write anything.";
        }

        /// <summary>
        /// 1.7.3: the verification result in plain words. Green only for a real match with the same name; a name difference is amber
        /// (never green); a wrong company is red; Tally / company not available is orange. The technical status stays in the small line.
        /// </summary>
        void Friendly(CompanyIdentityInfo i, out Theme.Tone tone, out string head, out string explain)
        {
            string reg = i.RegisteredName != "" ? "\"" + i.RegisteredName + "\"" : "the registered company";
            switch (i.Status)
            {
                case CompanyMatchStatus.Match:
                    bool connected = session != null && Util.EqualFold(session.Company.Name.Trim(), i.OpenName.Trim());
                    if (!i.NamesDiffer)
                    {
                        tone = Theme.Tone.Ok;
                        head = connected ? "Correct company verified and connected. You can continue." : "Correct company verified.";
                        explain = "The company open in TallyPrime is the company registered for this Balantro account (same company ID and name)." +
                                  (connected ? "" : " Click Connect to start (a Pull or Push also connects first).");
                    }
                    else
                    {
                        tone = Theme.Tone.Attention;
                        head = "Company ID matches, but company names differ.";
                        explain = "Please verify the company before continuing. TallyPrime: \"" + i.OpenName + "\"; registered: " + reg + ". " +
                                  "Pull and Push ask you to confirm each time until the names agree. The registered company is never changed automatically.";
                    }
                    return;
                case CompanyMatchStatus.Mismatch:
                    tone = Theme.Tone.Error;
                    head = "Wrong company detected. Pull and Push are blocked.";
                    explain = "Open in TallyPrime: \"" + i.OpenName + "\". Registered for this Balantro account: " + reg + ". " +
                              (Util.EqualFold(i.OpenName.Trim(), i.RegisteredName.Trim()) ? "The names are the same but the company IDs differ: it is another company with the same name (for example a copy). " : "") +
                              "Open the registered company in TallyPrime and click Refresh company. The registered company is never changed automatically.";
                    return;
                case CompanyMatchStatus.NotSelectedInTally:
                    tone = Theme.Tone.Error;
                    head = "Another company is selected in TallyPrime. Pull and Push are blocked.";
                    explain = "Selected in TallyPrime: \"" + i.TallySelectedName + "\". Chosen in the Connector: \"" + i.SelectedName + "\". " +
                              "Select the same company in both: click Refresh company to take TallyPrime's selected company, or select this company in TallyPrime.";
                    return;
                case CompanyMatchStatus.TallyUnavailable:
                    tone = Theme.Tone.Unavailable;
                    head = "Tally is not available. Please open TallyPrime and try again.";
                    explain = "TallyPrime must be running and allow XML access (F1 Help > Settings > Connectivity: Server or Both, port " + cfg.TallyPort + "). Pull and Push are blocked meanwhile.";
                    return;
                case CompanyMatchStatus.NotOpen:
                    tone = Theme.Tone.Unavailable;
                    head = "The selected company is not open in TallyPrime.";
                    explain = "Open it in TallyPrime (or choose another company in the list), then click Refresh company. Pull and Push are blocked meanwhile.";
                    return;
                case CompanyMatchStatus.MissingGuid:
                    tone = Theme.Tone.Error;
                    head = "Company ID is missing. Pull and Push are blocked.";
                    explain = (i.OpenGuid == "" && i.OpenName != "" ? "TallyPrime did not report an ID for \"" + i.OpenName + "\"." : "The registered company has no ID in Balantro.") +
                              " Without both IDs the company cannot be verified. Ask your administrator.";
                    return;
                case CompanyMatchStatus.NotRegistered:
                    tone = Theme.Tone.Error;
                    head = "This company is not registered for Balantro. Pull and Push are blocked.";
                    explain = "A Super Admin registers it on the Balantro website (Tally Companies). Nothing is registered automatically.";
                    return;
                case CompanyMatchStatus.Ambiguous:
                    tone = Theme.Tone.Error;
                    head = "More than one matching company is open. Pull and Push are blocked.";
                    explain = "Close the other company (or the copy) in TallyPrime, then click Refresh company.";
                    return;
                default:
                    tone = Theme.Tone.Error;
                    head = "The company could not be checked. Pull and Push are blocked.";
                    explain = "Try Refresh company. If it happens again, open the activity log and send it to support.";
                    return;
            }
        }

        void ShowCompanyInfo(CompanyIdentityInfo i)
        {
            if (i == null || coBanner == null) return;
            coInfo = i;
            lblCoOpen.Text = i.OpenName != "" ? i.OpenName : (i.SelectedName != "" ? i.SelectedName + " (not open)" : "-");
            txtCoGuid.Text = i.OpenGuidRaw;   // exactly as TallyPrime reported it
            lblCoRegName.Text = i.RegisteredName != "" ? i.RegisteredName : "-";
            txtCoRegGuid.Text = i.RegisteredGuid;
            lblCoClient.Text = "Balantro account: " + (i.ClientId.HasValue ? i.ClientName : "not found for this company");
            tip.SetToolTip(lblCoRegName, i.RegisteredSource != "" ? "From: " + i.RegisteredSource : "");
            tip.SetToolTip(lblCoClient, i.ClientId.HasValue ? i.ClientName + " (users.id " + i.ClientId.Value + ")" : "");
            lblCoCopy.Text = "";
            Theme.Tone tone;
            string head, explain;
            Friendly(i, out tone, out head, out explain);
            coBanner.Set(tone, head, "Technical status: " + i.StatusText + (i.NamesDiffer ? " (names differ)" : "") + "   \u00B7   checked " + i.CheckedAt.ToString("HH:mm:ss"));
            lblCoMsg.Text = explain;
            tip.SetToolTip(lblCoMsg, "Technical detail: " + i.Message + (i.Notes.Count > 0 ? " " + string.Join(" ", i.Notes) : "") +
                                     (i.TallySelectedName != "" ? "\r\nSelected in TallyPrime: " + i.TallySelectedName : ""));
            Color nameColor = tone == Theme.Tone.Attention || tone == Theme.Tone.Error ? Theme.Fore(tone) : Theme.Text;
            lblCoOpen.ForeColor = nameColor;
            lblCoRegName.ForeColor = nameColor;
            if (i.Status == CompanyMatchStatus.TallyUnavailable) SetTallyState(Theme.Tone.Unavailable, "Not available", null);
            else SetTallyState(Theme.Tone.Ok, "Connected", i.OpenCount >= 0 ? (int?)i.OpenCount : null);
            AppendLog("Company check " + i);
        }

        /// <summary>
        /// Re-reads the open company and the registration. Read-only: nothing is registered, changed or written.
        /// 1.7.12: everything is read from TallyPrime NOW (no earlier result is used): the open companies, TallyPrime's SELECTED company
        /// (selected in the list automatically), and that company's own GUID; then the registered company is compared. If the
        /// company to check is not the connected one, the old session ends - no restart needed after switching companies.
        /// </summary>
        void RefreshCompanyInfo()
        {
            if (!EnsureLogin()) return;
            string chosen = cboCompany.SelectedItem != null ? cboCompany.SelectedItem.ToString() : "";
            string last = settings.LastCompany;
            var c = conn ?? NewConnector();
            var s = session;
            RunSimple("Checking the companies in TallyPrime", ct =>
            {
                var list = c.Companies(ct);
                string selected = null;
                try { selected = c.TallySelectedCompany(ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { selected = null; }
                string name = PickCompany(list, selected, chosen, last);
                var info = name != "" ? c.CompanyInfo(name, s, ct) : null;
                return Tuple.Create(list, selected, name, info);
            }, r =>
            {
                FillCompanies(r.Item1, r.Item3);
                AppendLog("TallyPrime: " + r.Item1.Count + " compan" + (r.Item1.Count == 1 ? "y" : "ies") + " open" +
                          (r.Item2 != null ? "; selected in TallyPrime: \"" + r.Item2 + "\"" : "; TallyPrime did not say which company is selected") + ".");
                if (session != null && !Util.EqualFold(session.Company.Name.Trim(), r.Item3.Trim()))
                    Disconnect(r.Item3 == "" ? "no company is open in TallyPrime" : "the company to use is now \"" + r.Item3 + "\"");
                if (r.Item4 == null)
                {
                    SetTallyState(Theme.Tone.Ok, "Connected", r.Item1.Count);
                    ClearCompanyInfo("No company is open in TallyPrime. Open the company in TallyPrime and click Refresh company.");
                    return;
                }
                ShowCompanyInfo(r.Item4);
            });
        }

        /// <summary>
        /// Copies the company ID EXACTLY as TallyPrime reported it (CompanyIdentityInfo.OpenGuidRaw: not trimmed, not reformatted)
        /// to the Windows clipboard, reads the clipboard back, and says whether it worked.
        /// </summary>
        void CopyCompanyGuid()
        {
            string guid = coInfo != null ? coInfo.OpenGuidRaw : "";
            if (string.IsNullOrEmpty(guid))
            {
                CopyNotice(false, "Nothing copied: there is no company ID yet. Click Refresh company first.");
                AppendLog("Copy GUID: nothing to copy (no GUID).");
                return;
            }
            try
            {
                // copy = true keeps the text after the Connector closes; retries because another program may hold the clipboard
                Clipboard.SetDataObject(guid, true, 5, 200);
                string back = Clipboard.GetText();
                if (back != guid) throw new InvalidOperationException("the clipboard holds different text after copying");
                CopyNotice(true, "Company GUID copied successfully.");
                AppendLog("Copy GUID: copied " + guid + " (" + coInfo.OpenName + ") to the clipboard.");
            }
            catch (Exception ex)
            {
                CopyNotice(false, "Could not copy the Company GUID: " + ex.Message + ". Select the ID and press Ctrl+C instead.");
                AppendLog("ERROR: Copy GUID failed: " + ex.Message);
            }
        }

        void CopyNotice(bool ok, string text)
        {
            lblCoCopy.ForeColor = ok ? Theme.Green : Theme.Red;
            lblCoCopy.Text = (ok ? "\u2714 " : "\u2716 ") + text;
            tip.SetToolTip(lblCoCopy, text);
            try
            {
                tipCopy.ToolTipTitle = ok ? "Copied" : "Copy failed";
                tipCopy.ToolTipIcon = ok ? ToolTipIcon.Info : ToolTipIcon.Error;
                tipCopy.Show(text, btnCopyId, 0, -48, 2500);
            }
            catch (Exception) { }   // the coloured line is the notification; the balloon is extra
        }

        /// <summary>
        /// 1.7.3: when the last company check of the connected company found the same ID but different names, every action asks
        /// first (default No). The Connector itself still checks the ID before reading or writing anything.
        /// </summary>
        bool ConfirmIfNamesDiffer()
        {
            var chk = conn != null ? conn.LastCompanyCheck : null;
            if (coInfo != null && session != null && coInfo.ClientId.HasValue && coInfo.ClientId.Value == session.Party.Id && (chk == null || coInfo.CheckedAt > chk.CheckedAt))
                chk = coInfo;
            if (chk == null || !chk.Allowed || !chk.NamesDiffer) return true;
            return MessageBox.Show(this, "Company ID matches, but company names differ.\r\n\r\nOpen in TallyPrime:  \"" + chk.OpenName + "\"\r\nRegistered for this Balantro account:  \"" +
                                   chk.RegisteredName + "\"\r\n\r\nPlease verify the company before continuing. Continue only if you are sure this is the right company.\r\n\r\nContinue?",
                                   "Please verify the company", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        // ---- connection actions (same work as 1.7.2; only what they show changed)

        void TestTally()
        {
            if (!EnsureLogin()) return;
            var c = NewConnector();
            SetTallyState(Theme.Tone.Neutral, "Checking...", null);
            RunSimple("Testing Tally at " + cfg.TallyHost + ":" + cfg.TallyPort, ct =>
            {
                try { return Tuple.Create(c.Companies(ct), (string)null); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { return Tuple.Create((List<TallyCompany>)null, SqlHelp.Explain(ex)); }
            }, r =>
            {
                if (r.Item1 == null)
                {
                    SetTallyState(Theme.Tone.Unavailable, "Not available", null);
                    lblTallyCount.Text = "Companies open: -";
                    tip.SetToolTip(lblTallyState, r.Item2);
                    AppendLog("Tally is not available: " + r.Item2);
                    return;
                }
                SetTallyState(Theme.Tone.Ok, "Connected", r.Item1.Count);
                string msg = "Tally answered. Companies open: " + (r.Item1.Count == 0 ? "none (open the company in Tally)" : string.Join("; ", r.Item1.Select(x => x.Name + " (GUID " + x.GUID + ")")));
                tip.SetToolTip(lblTallyCount, string.Join("\r\n", r.Item1.Select(x => x.Name + "  -  ID " + x.GUID)));
                tip.SetToolTip(lblTallyState, "");
                AppendLog(msg);
                RefreshCompanyInfo();   // 1.7.12: fills the list with TallyPrime's selected company chosen, and checks it
            });
        }

        void ShowDb()
        {
            if (lblDbName == null) return;
            lblDbName.Text = "Database: " + cfg.DatabaseLabel;
            tip.SetToolTip(lblDbName, "Database: " + cfg.DatabaseLabel + "\r\nSaved for this computer (encrypted) in:\r\n" + cfg.ConnectionStore);   // 1.7.10
        }

        /// <summary>Change the database connection: tested, saved encrypted for this computer (1.7.10: ProgramData), used at once (connect to the company again).</summary>
        void EditDatabase()
        {
            if (cts != null) { Warn("Stop the running action first."); return; }
            if (!AdminAccess.IsElevatedAdministrator) { Warn(AdminAccess.HowTo); return; }   // 1.7.11
            using (var f = new DbSettingsForm(cfg))
            {
                if (f.ShowDialog(this) != DialogResult.OK) return;
            }
            store = NewStore();
            conn = null;
            session = null;
            lblClient.Text = "Not connected (the database was changed: click Connect).";
            lblDbClient.Text = "Client: not connected";
            SetDbState(Theme.Tone.Neutral, "Changed - not tested yet");
            ClearCompanyInfo("The database was changed.");
            cboYear.Items.Clear();
            ShowYearNone();
            ShowDb();
            ShowUser();
            AppendLog("Database connection changed: " + cfg.DatabaseLabel);
        }

        void TestDatabase()
        {
            SetDbState(Theme.Tone.Neutral, "Checking...");
            RunSimple("Testing the database " + cfg.DatabaseLabel, ct =>
            {
                try
                {
                    var problems = store.CheckSchema();
                    if (problems.Count == 0) return Tuple.Create(Theme.Tone.Ok, "Connected", "Connected. All tables and columns the connector uses are present.");
                    bool blocking = problems.Any(x => x.Blocking);
                    return Tuple.Create(blocking ? Theme.Tone.Error : Theme.Tone.Attention, blocking ? "Connected - tables missing" : "Connected - " + problems.Count + " note(s)",
                                        "Connected. " + problems.Count + " note(s):\r\n" + string.Join("\r\n", problems.Take(12).Select(x => (x.Blocking ? "MISSING: " : "") + x.Message)) +
                                        (problems.Count > 12 ? "\r\n..." : ""));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { return Tuple.Create(Theme.Tone.Error, "Not connected", SqlHelp.Explain(ex)); }
            }, r =>
            {
                SetDbState(r.Item1, r.Item2);
                tip.SetToolTip(lblDbState, r.Item3);
                AppendLog(r.Item3);
                if (r.Item1 != Theme.Tone.Ok) Warn(r.Item3);
            });
        }

        /// <param name="after">1.7.12: run after the connection and the year are ready (a Pull / Push that was waiting for Connect)</param>
        void ConnectCompany(Action after = null)
        {
            if (connecting) return;
            if (cboCompany.SelectedItem == null) { Warn("Click Refresh company (or Test connection): it selects the company open in TallyPrime."); return; }
            if (!EnsureLogin()) return;
            string company = cboCompany.SelectedItem.ToString();
            var c = NewConnector();
            connecting = true;
            RunSimple("Connecting to \"" + company + "\"", ct =>
            {
                var problems = store.CheckSchema();
                var blocking = problems.Where(x => x.Blocking).ToList();
                if (blocking.Count > 0)
                    throw new TallySyncException("The database is missing what the connector needs:\r\n" + string.Join("\r\n", blocking.Take(12).Select(x => x.Message)) +
                                                 (blocking.Count > 12 ? "\r\n... (" + blocking.Count + " in all; Test database shows all)" : ""));
                foreach (var x in problems) c.Info("Note: " + x.Message);
                Session s;
                try { s = c.Open(company, ct); }
                catch (CompanyMismatchException ex) { var mi = ex.Info; BeginInvoke(new Action(() => ShowCompanyInfo(mi))); throw; }
                catch (OperationCanceledException) { throw; }
                catch (Exception)
                {
                    // 1.7.12: any other refusal (for example no Balantro client has this GUID): still show what TallyPrime reports for this
                    // company - its GUID and the registered company - so the box is never left blank; then report the refusal
                    CompanyIdentityInfo shown = null;
                    try { shown = c.CompanyInfo(company, null, ct); }
                    catch (Exception) { shown = null; }
                    if (shown != null) BeginInvoke(new Action(() => ShowCompanyInfo(shown)));
                    throw;
                }
                return Tuple.Create(s, c.FinancialYears(s), c.DefaultYear(s));
            }, r =>
            {
                connecting = false;
                conn = c;
                session = r.Item1;
                settings.LastCompany = company;
                ShowCompanyInfo(c.LastCompanyCheck);
                lblClient.Text = "Connected to " + session.Party.Name;
                lblClient.ForeColor = Theme.Green;
                tip.SetToolTip(lblClient, "Balantro client: " + session.Party.Name + " (users.id " + session.Party.Id + ")\r\nTally company ID: " + session.Company.GUID +
                                          "\r\nStock: " + (session.Party.StockManagement ? "entered by hand (isStockManagement = 1)" : "from Tally (DailyStock)"));
                lblDbClient.Text = "Client: " + session.Party.Name;
                SetDbState(Theme.Tone.Ok, "Connected");
                cboYear.Items.Clear();
                foreach (var y in r.Item2) cboYear.Items.Add(y);
                string want = r.Item2.Contains(settings.LastYear) ? settings.LastYear : r.Item3;
                cboYear.SelectedItem = r.Item2.Contains(want) ? want : (r.Item2.Count > 0 ? r.Item2[0] : null);
                grpManual.Enabled = session.Party.StockManagement;
                SaveSettings();
                ShowUser();
                ChooseYear(after);
                RefreshReconcile(true);   // 1.6.0: only tells the operator about website requests; nothing is run
                RefreshCounts();
            }, () =>
            {
                // 1.7.12: a failed Connect never leaves the previous company's session behind
                connecting = false;
                Disconnect("Connect to \"" + company + "\" did not succeed");
            });
        }

        void ShowYearNone()
        {
            pnlYearSel.BackColor = Theme.GreyLight;
            lblYearSel.Text = "No year selected yet";
            lblYearSel.ForeColor = Theme.Grey;
            lblYearDates.Text = "Pull and Push work on the selected year only.";
            lblYear.Text = "";
        }

        /// <param name="after">1.7.12: run when the year is selected (or when there is no year to select)</param>
        void ChooseYear(Action after = null)
        {
            if (conn == null || session == null) { Warn("Connect first."); return; }
            if (cboYear.SelectedItem == null) { if (after != null) after(); return; }
            if (!EnsureLogin()) return;
            string y = cboYear.SelectedItem.ToString();
            RunSimple(null, ct => conn.SelectYear(session, y), yi =>
            {
                pnlYearSel.BackColor = Theme.BlueLight;
                lblYearSel.Text = "\u2714  Selected: " + yi.StrYear;
                lblYearSel.ForeColor = Theme.Navy;
                lblYearDates.Text = "From " + yi.From.ToString("dd-MM-yyyy") + "  to  " + yi.To.ToString("dd-MM-yyyy");
                ShowYearProgress(yi);
                if (session.Party.StockManagement)
                {
                    txtOpenStock.Text = yi.OpeningStock.HasValue ? (-yi.OpeningStock.Value).ToString("0.00") : "";
                    txtCloseStock.Text = yi.ClosingStock.HasValue ? (-yi.ClosingStock.Value).ToString("0.00") : "";
                }
                settings.LastYear = yi.StrYear;
                ShowUser();
                ShowDb();
                SaveSettings();
                Text = "Balantro Tally Connector - " + session.Company.Name + " - " + yi.StrYear;
                if (after != null) after();
            });
        }

        void ShowYearProgress(YearInfo yi)
        {
            lblYear.Text = "Vouchers synced up to change no. " + yi.VchAlterId + " (Tally is at " + session.Company.AltVchId + ")." +
                           (session.Party.StockManagement ? "\r\nHand-entered stock: opening " + Show(yi.OpeningStock) + ", closing " + Show(yi.ClosingStock) : "");
            tip.SetToolTip(lblYear, "YearMaster id " + yi.Id + "; voucher AlterID checkpoint " + yi.VchAlterId + " (Tally AltVchId " + session.Company.AltVchId + ").");
        }

        // ================================================================== 2. Pull from Tally

        TabPage PullTab()
        {
            var p = Page("Pull from Tally", 1, "Bring masters, vouchers and stock from the connected Tally company into Balantro. Tally is only read.");
            var root = Theme.Table(new[] { "33%", "34%", "33%" }, new[] { "246", "100%" });
            root.BackColor = Theme.Page;

            // ---- Pull Masters
            var m = new Card("Pull Masters", "Import groups, ledgers and stock items from Tally into Balantro.");
            var mt = Theme.Table(new[] { "100%" }, new[] { "24", "44", "100%" });
            mt.Controls.Add(Theme.Lbl("Includes:  Groups  \u00B7  Ledgers  \u00B7  Stock items", Theme.Body, Theme.Muted), 0, 0);
            chkFull = new CheckBox { Text = "Full refresh: read every master again, not only the changes (slower)", Dock = DockStyle.Fill, Font = Theme.Body, AutoSize = false };
            tip.SetToolTip(chkFull, "Normally only masters changed in Tally since the last pull are read.");
            mt.Controls.Add(chkFull, 0, 1);
            var pm = Act(Theme.Primary("Pull Masters", 160), (s, e) => PullMastersClick(), "Import groups, ledgers and stock items from Tally.");
            pm.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            mt.Controls.Add(pm, 0, 2);
            m.Body.Controls.Add(mt);
            root.Controls.Add(m, 0, 0);

            // ---- Pull Transactions
            var tr = new Card("Pull Transactions", "Import the accounting data of the selected financial year.");
            var tt = Theme.Table(new[] { "140", "100%" }, new[] { "40", "40", "30", "40" });
            tt.Controls.Add(Act(Theme.Secondary("Pull Vouchers", 132), (s, e) => PullLong("Pull Vouchers", (c, tk) => c.PullVouchers(session, tk)), "Import accounting transactions from Tally."), 0, 0);
            tt.Controls.Add(Theme.WrapLbl("Import accounting transactions (vouchers) of the selected year from Tally.", Theme.Small, Theme.Muted), 1, 0);
            tt.Controls.Add(Act(Theme.Secondary("Pull Daily Stock", 132), (s, e) =>
            {
                DateTime? from = chkStockFrom.Checked ? dtStockFrom.Value.Date : (DateTime?)null;
                PullLong("Pull Daily Stock", (c, tk) => c.PullDailyStock(session, from, tk));
            }, "Import the daily closing stock values from Tally."), 0, 1);
            tt.Controls.Add(Theme.WrapLbl("Daily closing stock values of the selected year (not used when stock is entered by hand).", Theme.Small, Theme.Muted), 1, 1);
            var fromRow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = new Padding(0), BackColor = Color.White };
            chkStockFrom = new CheckBox { Text = "Daily stock only from", AutoSize = true, Font = Theme.Body, Margin = new Padding(0, 5, 4, 0) };
            dtStockFrom = new DateTimePicker { Width = 120, Format = DateTimePickerFormat.Short, Margin = new Padding(0, 2, 0, 0) };
            fromRow.Controls.Add(chkStockFrom);
            fromRow.Controls.Add(dtStockFrom);
            tt.Controls.Add(fromRow, 1, 2);
            tt.Controls.Add(Act(Theme.Primary("Pull All", 132), (s, e) => PullLong("Pull All", (c, tk) => c.PullAll(session, tk)),
                                "Stock items, then the vouchers of the selected year, then daily stock (when stock comes from Tally)."), 0, 3);
            tt.Controls.Add(Theme.WrapLbl("Synchronize in one step: stock items, the vouchers of the year, then daily stock. (Groups and ledgers: Pull Masters.)", Theme.Small, Theme.Muted), 1, 3);
            tr.Body.Controls.Add(tt);
            root.Controls.Add(tr, 1, 0);

            // ---- Additional Operations
            var ad = new Card("Additional Operations", "Maintenance tasks for the selected financial year.");
            var at = Theme.Table(new[] { "140", "100%" }, new[] { "40", "26", "100%" });
            at.Controls.Add(Act(Theme.Secondary("Recalculate", 132), (s, e) => PullLong("Recalculate running balances", (c, tk) => c.RecalculateYear(session, tk)),
                                "Recalculate the running ledger balances of the selected year from the saved vouchers. Tally is not read."), 0, 0);
            at.Controls.Add(Theme.WrapLbl("Recalculate running balances of the year from the vouchers already saved in Balantro.", Theme.Small, Theme.Muted), 1, 0);
            chkFullCheck = new CheckBox { Text = "Full check: ignore the saved state (slower; use when told by support)", Dock = DockStyle.Fill, Font = Theme.Small, AutoSize = false };
            at.Controls.Add(chkFullCheck, 0, 1);
            at.SetColumnSpan(chkFullCheck, 2);
            grpManual = new GroupBox { Text = "Stock entered by hand (only for clients who keep stock by hand)", Dock = DockStyle.Fill, Enabled = false, Font = Theme.Small,
                                       ForeColor = Theme.Muted, Padding = new Padding(8, 4, 8, 4) };
            var gt = Theme.Table(new[] { "auto", "50%", "auto", "50%" }, new[] { "30", "36" });
            gt.Controls.Add(new Label { Text = "Opening", AutoSize = true, Font = Theme.Body, ForeColor = Theme.Text, Margin = new Padding(0, 7, 4, 0) }, 0, 0);
            txtOpenStock = new TextBox { Dock = DockStyle.Fill, Font = Theme.Body, Margin = new Padding(0, 3, 8, 0) };
            gt.Controls.Add(txtOpenStock, 1, 0);
            gt.Controls.Add(new Label { Text = "Closing", AutoSize = true, Font = Theme.Body, ForeColor = Theme.Text, Margin = new Padding(0, 7, 4, 0) }, 2, 0);
            txtCloseStock = new TextBox { Dock = DockStyle.Fill, Font = Theme.Body, Margin = new Padding(0, 3, 0, 0) };
            gt.Controls.Add(txtCloseStock, 3, 0);
            var save = Act(Theme.Secondary("Save Manual Stock", 150), (s, e) => SaveManualStock(), "Save the opening and closing stock typed here for the selected year.");
            save.Height = 30;
            gt.Controls.Add(save, 0, 1);
            gt.SetColumnSpan(save, 4);
            grpManual.Controls.Add(gt);
            at.Controls.Add(grpManual, 0, 2);
            at.SetColumnSpan(grpManual, 2);
            ad.Body.Controls.Add(at);
            root.Controls.Add(ad, 2, 0);

            // ---- result
            gridPull = Theme.Grid();
            var res = ResultCard("Last pull result", gridPull);
            root.Controls.Add(res, 0, 1);
            root.SetColumnSpan(res, 3);
            p.Controls.Add(root);
            return p;
        }

        void PullMastersClick()
        {
            bool full = chkFull.Checked;
            if (full)
            {
                if (!Ready(false, PullMastersClick)) return;
                if (MessageBox.Show(this, "Full refresh of masters for \"" + session.Company.Name + "\"?\r\n\r\nEvery group, ledger and stock item is read again from Tally. " +
                                    "This can take several minutes for a large company. You can stop it safely with Stop.", "Pull Masters",
                                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            }
            RunAction((c, tk) => c.PullMasters(session, full, tk), gridPull, false);
        }

        /// <summary>confirmation before an operation that may take time, then the unchanged action</summary>
        void PullLong(string what, Func<Connector, System.Threading.CancellationToken, SyncReport> action)
        {
            if (!Ready(true, () => PullLong(what, action))) return;
            if (MessageBox.Show(this, what + " for \"" + session.Company.Name + "\", financial year " + session.Year.StrYear + "?\r\n\r\n" +
                                "This can take several minutes. Tally is only read. You can stop it safely with Stop; what was saved stays saved.", what,
                                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            RunAction(action, gridPull, true);
        }

        // ================================================================== 3. Push to Tally

        static string PushText(string kind)
        {
            switch (kind)
            {
                case PushKind.Ledger: return "Create the new ledgers made in Balantro in the connected Tally company.";
                case PushKind.Sales: return "Send saved sales invoices from Balantro to the connected Tally company.";
                case PushKind.Purchase: return "Send saved purchase invoices from Balantro to the connected Tally company.";
                case PushKind.CreditNote: return "Send saved credit notes from Balantro to the connected Tally company.";
                case PushKind.DebitNote: return "Send saved debit notes from Balantro to the connected Tally company.";
                case PushKind.Journal: return "Send saved journal vouchers from Balantro to the connected Tally company.";
                case PushKind.Bank: return "Send saved bank payments, receipts and contra entries to the connected Tally company.";
            }
            return "";
        }

        static string PushShort(string kind)
        {
            switch (kind)
            {
                case PushKind.Ledger: return "Ledgers";
                case PushKind.CreditNote: return "Credit Notes";
                case PushKind.DebitNote: return "Debit Notes";
                case PushKind.Journal: return "Journal";
                case PushKind.Bank: return "Bank";
            }
            return PushKind.Title(kind);
        }

        TabPage PushTab()
        {
            var p = Page("Push to Tally", 2, "Send saved Balantro entries of the selected year to the connected Tally company.");
            var root = Theme.Table(new[] { "64%", "36%" }, new[] { "64", "100%" });
            root.BackColor = Theme.Page;

            // ---- explanation + Push All / Refresh counts
            var banner = new Panel { Dock = DockStyle.Fill, BackColor = Theme.BlueLight, Margin = new Padding(6), Padding = new Padding(12, 6, 10, 6) };
            var bt = Theme.Table(new[] { "100%", "auto", "auto" }, new[] { "50%", "50%" });
            bt.Controls.Add(Theme.Lbl("\u2139  An entry is marked as Synced only after Tally confirms it.", Theme.BodyBold, Theme.Navy), 0, 0);
            lblPushNote = Theme.Lbl("Entries Tally does not accept stay saved in Balantro with the reason (see Failed Entries). Nothing is created twice; Tally data is never changed or deleted.",
                                    Theme.Small, Theme.Muted);
            bt.Controls.Add(lblPushNote, 0, 1);
            var refresh = Act(Theme.Secondary("Refresh counts", 130), (s, e) => RefreshCounts(), "Count the pending and failed entries again.", false);
            refresh.Anchor = AnchorStyles.Right;
            bt.Controls.Add(refresh, 1, 0);
            bt.SetRowSpan(refresh, 2);
            var all = Act(Theme.Primary("Push All", 130), (s, e) => ConfirmPush(cfg.PushAllIncludesLedgers ? "all kinds (ledgers first)" : "all voucher kinds (new ledgers only with the Ledgers card)",
                                                                                   () => RunAction((c, tk) => c.PushAll(session, false, tk), gridPush, true)),
                          cfg.PushAllIncludesLedgers ? "Push every kind, ledgers first." : "Push every voucher kind. New ledgers are pushed only with the Ledgers card.");
            all.Anchor = AnchorStyles.Right;
            bt.Controls.Add(all, 2, 0);
            bt.SetRowSpan(all, 2);
            banner.Controls.Add(bt);
            root.Controls.Add(banner, 0, 0);
            root.SetColumnSpan(banner, 2);

            // ---- one card per kind (4 + 3)
            var grid = Theme.Table(new[] { "25%", "25%", "25%", "25%" }, new[] { "50%", "50%" });
            grid.BackColor = Theme.Page;
            int i = 0;
            foreach (var k in PushKind.All)
            {
                grid.Controls.Add(PushCard(k), i % 4, i / 4);
                i++;
            }
            root.Controls.Add(grid, 0, 1);

            gridPush = Theme.Grid();
            root.Controls.Add(ResultCard("Last push result", gridPush, true), 1, 1);
            p.Controls.Add(root);
            return p;
        }

        Card PushCard(string kind)
        {
            string k = kind;
            var c = new Card(PushShort(kind));
            bool restricted = (kind == PushKind.Sales || kind == PushKind.CreditNote) && cfg.BlockNumberedPushIntoAutomatic;
            var t = Theme.Table(new[] { "100%", "auto" }, new[] { "46", "26", restricted ? "30" : "0", "100%" });
            var text = Theme.WrapLbl(PushText(kind), Theme.Small, Theme.Muted);
            t.Controls.Add(text, 0, 0);
            t.SetColumnSpan(text, 2);
            var counts = Theme.Lbl("Pending -  \u00B7  Failed -", Theme.BodyBold, Theme.Text);
            pushCountLabels[kind] = counts;
            t.Controls.Add(counts, 0, 1);
            t.SetColumnSpan(counts, 2);
            var b = Act(Theme.Secondary("Push " + PushShort(kind), 150), (s, e) => ConfirmPush(PushKind.Title(k), () => RunAction((cn, tk) => cn.Push(session, k, false, tk), gridPush, true)),
                        PushText(kind));
            b.Margin = new Padding(0, 2, 0, 0);
            b.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
            t.Controls.Add(b, 0, 3);
            t.SetColumnSpan(b, 2);
            if (restricted)
            {
                var note = Theme.WrapLbl("\u26A0 Not sent into voucher types with Automatic numbering (safety rule until the T5 test).", Theme.Small, Theme.Amber);
                t.Controls.Add(note, 0, 2);
                t.SetColumnSpan(note, 2);
                tip.SetToolTip(note, "BlockNumberedPushIntoAutomatic = true in the .config. This protects Tally voucher numbering and is not changed by this screen.");
            }
            c.Body.Controls.Add(t);
            return c;
        }

        void RefreshCounts()
        {
            if (conn == null || session == null) return;
            if (!LoginStillValid()) return;   // 1.3: no error per tab change after the login expired
            var c0 = conn; var s0 = session;
            string note = null;
            RunSimple(null, ct => { note = RefreshFailedQuietly(c0, s0); return c0.PushCounts(s0); }, counts =>
            {
                ShowRefreshNote(note);
                int failed = 0;
                foreach (var k in PushKind.All)
                {
                    int[] v;
                    Label l;
                    if (!pushCountLabels.TryGetValue(k, out l)) continue;
                    if (counts.TryGetValue(k, out v))
                    {
                        l.Text = "Pending " + v[0] + "  \u00B7  Failed " + v[1];
                        l.ForeColor = v[1] > 0 ? Theme.Red : Theme.Text;
                        failed += v[1];
                    }
                    else { l.Text = "Pending -  \u00B7  Failed -"; l.ForeColor = Theme.Text; }
                }
                ShowFailedCount(failed);
            });
        }

        void ShowFailedCount(int failed)
        {
            if (btnNavFailed == null) return;
            btnNavFailed.Text = "Failed Entries" + (failed > 0 ? "  (" + failed + ")" : "") + "\r\n" + (failed > 0 ? "Need attention" : "Entries Tally did not accept");
            btnNavFailed.Image = Theme.Glyph("\u26A0", failed > 0 ? Theme.Red : Theme.Blue, 26);
            btnNavFailed.ForeColor = failed > 0 ? Theme.Red : Theme.Text;
        }

        // ================================================================== 4. Failed Entries

        TabPage FailedTab()
        {
            // 1.7.0 (Phase 5.2): no direct Retry and no "Mark as already in Tally" here. A retry is requested on the website by a Data Entry
            // Operator and approved there by a Supervisor / Manager / Super Admin; "Confirm from Tally" is requested there too.
            var p = Page("Failed Entries", 3, "Entries Tally did not accept, with the reason. Retries are requested and approved on the website.");
            var root = Theme.Table(new[] { "62%", "38%" }, new[] { "66", "100%" });
            root.BackColor = Theme.Page;

            var bar = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Margin = new Padding(6), Padding = new Padding(10, 6, 10, 6) };
            var bt = Theme.Table(new[] { "auto", "auto", "auto", "100%" }, new[] { "100%" });
            bt.Controls.Add(Act(Theme.Secondary("Refresh", 100), (s, e) => RefreshFailed(), "Read the list again.", false), 0, 0);
            bt.Controls.Add(Act(Theme.Primary("Run approved retries", 180), (s, e) =>
                ConfirmPush("the retries approved on the website", () => RunAction((c, tk) => c.RunApprovedRetries(session, tk), null, true)),
                "Send again only the entries whose retry was approved on the website."), 1, 0);
            bt.Controls.Add(Act(Theme.Secondary("Run confirmations", 160), (s, e) =>
            {
                if (!Ready(true)) return;
                // nothing is sent to Tally: it is only searched
                RunAction((c, tk) => c.RunConfirmations(session, tk), null, true);
            }, "Search Tally for entries that may already be there (requested on the website). Nothing is sent."), 2, 0);
            bt.Controls.Add(Theme.WrapLbl("Retry and Confirm from Tally are requested and approved on the website (Tally Sync > Push History). Entries Tally may already have are never sent again automatically.",
                                          Theme.Small, Theme.Muted), 3, 0);
            bar.Controls.Add(bt);
            root.Controls.Add(bar, 0, 0);
            root.SetColumnSpan(bar, 2);

            var list = new Card("Entries that need attention");
            lblFailedInfo = Theme.Lbl("Connect to a company to see its failed entries.", Theme.Body, Theme.Muted);
            lblFailedInfo.Dock = DockStyle.Top;
            lblFailedInfo.Height = 24;
            gridFailed = Theme.Grid();
            gridFailed.MultiSelect = true;
            HideColumns(gridFailed, "kind", "id", "full_reason", "last_attempt", "next_step");
            AmountColumn(gridFailed, "Amount");
            BadgeColumn(gridFailed, "Status");
            gridFailed.SelectionChanged += (s, e) => ShowFailedDetail();
            list.Body.Controls.Add(gridFailed);
            list.Body.Controls.Add(lblFailedInfo);
            gridFailed.BringToFront();
            root.Controls.Add(list, 0, 1);

            var det = new Card("Details", "The full reason and the technical message of the selected entry.");
            txtFailedDetail = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
                                            BackColor = Color.White, Font = Theme.Body };
            det.Body.Controls.Add(txtFailedDetail);
            root.Controls.Add(det, 1, 1);
            p.Controls.Add(root);
            return p;
        }

        static string ShortReason(string reason)
        {
            string r = (reason ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            int dot = r.IndexOf(". ", StringComparison.Ordinal);
            if (dot > 20 && dot < 110) r = r.Substring(0, dot + 1);
            return r.Length > 110 ? r.Substring(0, 107) + "..." : r;
        }

        static object Cell(DataRow r, string col) { return r.Table.Columns.Contains(col) && r[col] != DBNull.Value ? r[col] : null; }

        void RefreshFailed()
        {
            if (conn == null || session == null) return;
            if (!LoginStillValid()) return;   // 1.3: no error per tab change after the login expired
            var c0 = conn; var s0 = session;
            string note = null;
            RunSimple(null, ct => { note = RefreshFailedQuietly(c0, s0); return c0.FailedPushExplained(s0); }, t => { ShowRefreshNote(note); ShowFailed(t); });
        }

        /// <summary>
        /// 1.7.16: Refresh (Failed Entries, Push counts) first returns failed entries corrected on the website to Pending, so the
        /// lists and counts show the website's latest state. Its result goes to the activity log; a problem never stops the list.
        /// </summary>
        static string RefreshFailedQuietly(Connector c, Session s)
        {
            // 1.7.17: the result is shown (Push banner + activity log) instead of being hidden; a problem never stops the counts / list
            if (c == null || s == null) return null;
            try
            {
                var r = c.RefreshFailedEntries(s);
                if (r.Problem != null) return "Refresh of failed entries could not run: " + r.Problem;
                if (r.Returned == 0 && r.KeptFailed == 0) return r.Checked > 0 ? "Refresh: " + r.Checked + " failed entr" + (r.Checked == 1 ? "y" : "ies") + " checked; none corrected on the website since its failed push (see Failed Entries > What to do)." : null;
                return "Refresh: " + (r.Returned > 0 ? r.Returned + " corrected entr" + (r.Returned == 1 ? "y" : "ies") + " moved from Failed to Pending" : "") +
                       (r.Returned > 0 && r.KeptFailed > 0 ? "; " : "") +
                       (r.KeptFailed > 0 ? r.KeptFailed + " corrected entr" + (r.KeptFailed == 1 ? "y stays" : "ies stay") + " failed for safety (see Failed Entries > What to do)" : "") + ".";
            }
            catch (AuthException) { throw; }
            catch (Exception ex) { return "Refresh of failed entries could not run: " + SqlHelp.Explain(ex); }
        }

        void ShowRefreshNote(string note)
        {
            if (string.IsNullOrEmpty(note)) return;
            AppendLog(note);
            if (lblPushNote != null)
            {
                lblPushNote.Text = note;
                lblPushNote.ForeColor = note.Contains("could not run") || note.Contains("stay") ? Theme.Red : Theme.Navy;
            }
        }

        void ShowFailed(DataTable t)
        {
            txtFailedDetail.Text = "";
            if (!t.Columns.Contains("kind"))
            {
                // basic mode: an information table (one text) instead of the list
                gridFailed.DataSource = null;
                string info = t.Rows.Count > 0 ? Convert.ToString(t.Rows[0][0]) : "";
                lblFailedInfo.Text = info;
                txtFailedDetail.Text = info;
                return;
            }
            var v = new DataTable();
            v.Columns.Add("kind");
            v.Columns.Add("id", typeof(long));
            foreach (var c in new[] { "Entry type", "Voucher no.", "Date", "Party" }) v.Columns.Add(c);
            v.Columns.Add("Amount", typeof(decimal));
            foreach (var c in new[] { "Attempts", "Reason", "Status", "full_reason", "last_attempt", "next_step" }) v.Columns.Add(c);
            foreach (DataRow r in t.Rows)
            {
                string kind = Convert.ToString(Cell(r, "kind"));
                object date = Cell(r, "entry_date"), amount = Cell(r, "amount"), attempts = Cell(r, "attempts"), pushed = Cell(r, "pushed_on");
                string reason = Convert.ToString(Cell(r, "reason"));
                v.Rows.Add(kind, Convert.ToInt64(Cell(r, "id") ?? 0L), PushShort(kind), Convert.ToString(Cell(r, "number")),
                           date != null ? Convert.ToDateTime(date).ToString("dd-MM-yyyy") : "", Convert.ToString(Cell(r, "party")),
                           amount != null ? (object)Convert.ToDecimal(amount) : DBNull.Value, attempts != null ? Convert.ToString(attempts) : "",
                           ShortReason(reason), Convert.ToString(Cell(r, "state") ?? "Failed"), reason, pushed != null ? Convert.ToDateTime(pushed).ToString("dd-MM-yyyy HH:mm") : "",
                           Convert.ToString(Cell(r, "next_step") ?? ""));
            }
            gridFailed.DataSource = v;
            lblFailedInfo.Text = v.Rows.Count == 0 ? "\u2714  No failed entries." : v.Rows.Count + " entr" + (v.Rows.Count == 1 ? "y needs" : "ies need") + " attention. Select one to see the full reason.";
            lblFailedInfo.ForeColor = v.Rows.Count == 0 ? Theme.Green : Theme.Red;
            ShowFailedCount(v.Rows.Count);
        }

        void ShowFailedDetail()
        {
            if (gridFailed.SelectedRows.Count == 0) return;
            var r = gridFailed.SelectedRows[0].DataBoundItem as DataRowView;
            if (r == null || !r.Row.Table.Columns.Contains("full_reason")) return;
            txtFailedDetail.Text =
                "Entry type:    " + r["Entry type"] + "\r\n" +
                "Voucher no.:   " + r["Voucher no."] + "\r\n" +
                "Date:          " + r["Date"] + "\r\n" +
                "Party:         " + r["Party"] + "\r\n" +
                "Amount:        " + (r["Amount"] == DBNull.Value ? "" : Convert.ToDecimal(r["Amount"]).ToString("#,0.00")) + "\r\n" +
                "Attempts:      " + r["Attempts"] + "\r\n" +
                "Last attempt:  " + r["last_attempt"] + "\r\n" +
                "Status:        " + r["Status"] + " (still saved in Balantro; not in Tally)\r\n\r\n" +
                "Reason (full technical message):\r\n" + r["full_reason"] + "\r\n\r\n" +
                "What to do: " + (r.Row.Table.Columns.Contains("next_step") && Convert.ToString(r["next_step"]) != "" ? Convert.ToString(r["next_step"])
                    : "correct the entry on the Balantro website and save it, then click Refresh counts; or request a retry there (Tally Sync > Push History) and, after approval, click Run approved retries here.") +
                "\r\n\r\nBalantro id: " + r["id"] + " (" + r["kind"] + ")";
        }

        // ================================================================== 5. Activity History

        TabPage HistoryTab()
        {
            var p = Page("Activity History", 4, "Every Pull, Push and other operation of this client: when, result and details.");
            var root = Theme.Table(new[] { "60%", "40%" }, new[] { "52", "55%", "45%" });
            root.BackColor = Theme.Page;
            var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, BackColor = Theme.Page, Margin = new Padding(6, 6, 6, 0), WrapContents = false };
            bar.Controls.Add(Act(Theme.Secondary("Refresh", 100), (s, e) => RefreshHistory(), "Read the history again.", false));
            bar.Controls.Add(Act(Theme.Quiet("Open log folder", 140), (s, e) => { try { System.Diagnostics.Process.Start(FileLog.Folder); } catch (Exception ex) { Warn(ex.Message); } },
                                 "Open the folder with the daily log files (for support).", false));
            root.Controls.Add(bar, 0, 0);
            root.SetColumnSpan(bar, 2);

            var runs = new Card("Operations", "Newest first. Select one to see what happened.");
            gridRuns = Theme.Grid();
            HideColumns(gridRuns, "id", "full_summary", "detail", "user", "machine", "windows_user");
            BadgeColumn(gridRuns, "Status");
            gridRuns.SelectionChanged += (s, e) => ShowRunItems();
            runs.Body.Controls.Add(gridRuns);
            root.Controls.Add(runs, 0, 1);
            root.SetColumnSpan(runs, 2);

            var det = new Card("Selected operation");
            txtRunDetail = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
                                         BackColor = Color.White, Font = Theme.Body };
            det.Body.Controls.Add(txtRunDetail);
            root.Controls.Add(det, 0, 2);
            var items = new Card("Items of the selected operation");
            gridRunItems = Theme.Grid();
            BadgeColumn(gridRunItems, "Result");
            items.Body.Controls.Add(gridRunItems);
            root.Controls.Add(items, 1, 2);
            p.Controls.Add(root);
            return p;
        }

        static string Stamp(object o) { return o == null ? "" : Convert.ToDateTime(o).ToString("dd-MM-yyyy HH:mm:ss"); }

        void RefreshHistory()
        {
            if (conn == null || session == null) return;
            if (!LoginStillValid()) return;   // 1.3: no error per tab change after the login expired
            RunSimple(null, ct => conn.History(session), ShowHistory);
        }

        void ShowHistory(DataTable t)
        {
            txtRunDetail.Text = "";
            gridRunItems.DataSource = null;
            if (!t.Columns.Contains("id"))
            {
                gridRuns.DataSource = null;
                txtRunDetail.Text = t.Rows.Count > 0 ? Convert.ToString(t.Rows[0][0]) : "";
                return;
            }
            var v = new DataTable();
            v.Columns.Add("id", typeof(long));
            foreach (var c in new[] { "Operation", "Financial year", "Started", "Completed", "Status", "Summary", "full_summary", "detail", "user", "machine", "windows_user" })
                v.Columns.Add(c);
            var yearRe = new Regex(@"(\d{4}-\d{4})\s*$");
            foreach (DataRow r in t.Rows)
            {
                string detail = Convert.ToString(Cell(r, "detail"));
                var m = yearRe.Match(detail);
                string summary = Convert.ToString(Cell(r, "summary"));
                v.Rows.Add(Convert.ToInt64(r["id"]), Convert.ToString(Cell(r, "action")), m.Success ? m.Groups[1].Value : "", Stamp(Cell(r, "started_on")), Stamp(Cell(r, "ended_on")),
                           Convert.ToString(Cell(r, "status")), summary.Length > 120 ? summary.Substring(0, 117) + "..." : summary, summary, detail,
                           Convert.ToString(Cell(r, "logged_in_user")), Convert.ToString(Cell(r, "machine")), Convert.ToString(Cell(r, "windows_user")));
            }
            gridRuns.DataSource = v;
        }

        void ShowRunItems()
        {
            if (conn == null || gridRuns.SelectedRows.Count == 0) return;
            var r = gridRuns.SelectedRows[0].DataBoundItem as DataRowView;
            // 1.3.1: in basic mode the history list is an information table without an "id" column - nothing to show
            if (r == null || !r.Row.Table.Columns.Contains("id") || r["id"] == DBNull.Value) { gridRunItems.DataSource = null; return; }
            long id = Convert.ToInt64(r["id"]);
            txtRunDetail.Text =
                "Operation:       " + r["Operation"] + "\r\n" +
                "Company / year:  " + r["detail"] + "\r\n" +
                "Status:          " + r["Status"] + "\r\n" +
                "Started:         " + r["Started"] + "\r\n" +
                "Completed:       " + r["Completed"] + "\r\n" +
                "By:              " + r["user"] + " on " + r["machine"] + (Convert.ToString(r["windows_user"]) != "" ? " (Windows user " + r["windows_user"] + ")" : "") + "\r\n\r\n" +
                "Summary:\r\n" + Convert.ToString(r["full_summary"]).Replace(" - ", "\r\n").Replace(", ", "\r\n") + "\r\n\r\nRun id: " + id;
            RunSimple(null, ct => conn.HistoryItems(session, id), t =>
            {
                var v = new DataTable();
                foreach (var c in new[] { "Type", "Item", "Result", "Message", "Time" }) v.Columns.Add(c);
                foreach (DataRow x in t.Rows)
                    v.Rows.Add(Convert.ToString(Cell(x, "kind")), Convert.ToString(Cell(x, "item_key")), Convert.ToString(Cell(x, "status")),
                               Convert.ToString(Cell(x, "message")), Stamp(Cell(x, "created_on")));
                gridRunItems.DataSource = v;
            });
        }

        // ================================================================== 6. Reconciliation

        TabPage ReconcileTab()
        {
            // 1.6.0 (Phase 5.1): reconciliation Tally <-> Balantro. READ ONLY for financial data: it writes only the reconciliation tables and
            // the run log. Runs only when the operator clicks and confirms; never automatically.
            var p = Page("Reconciliation", 5, "Compare Tally with Balantro and list the differences. Nothing is changed in Tally or Balantro.");
            var root = Theme.Table(new[] { "100%" }, new[] { "96", "55%", "45%" });
            root.BackColor = Theme.Page;

            var bar = new Panel { Dock = DockStyle.Fill, BackColor = Color.White, Margin = new Padding(6), Padding = new Padding(10, 6, 10, 6) };
            var bt = Theme.Table(new[] { "auto", "auto", "auto", "auto", "100%", "auto" }, new[] { "38", "100%" });
            bt.Controls.Add(Act(Theme.Secondary("Refresh", 100), (s, e) => RefreshReconcile(false), "Read the requests and runs again.", false), 0, 0);
            bt.Controls.Add(Act(Theme.Primary("Run selected request", 170), (s, e) => RunRequestedReconcile(), "Run the website request selected in the list."), 1, 0);
            bt.Controls.Add(Act(Theme.Secondary("Reconcile selected year", 180), (s, e) => ReconcileThisYear(), "Compare the selected financial year now (the ticked parts)."), 2, 0);
            var checks = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(8, 6, 0, 0), BackColor = Color.White };
            chkRecV = new CheckBox { Text = "Vouchers", AutoSize = true, Checked = true, Font = Theme.Body };
            chkRecL = new CheckBox { Text = "Ledgers", AutoSize = true, Checked = true, Font = Theme.Body };
            chkRecS = new CheckBox { Text = "Stock", AutoSize = true, Checked = true, Font = Theme.Body };
            checks.Controls.AddRange(new Control[] { chkRecV, chkRecL, chkRecS });
            bt.Controls.Add(checks, 3, 0);
            bt.Controls.Add(Act(Theme.Quiet("Release stuck run...", 160), (s, e) => ReleaseStuckReconcile(),
                                "Mark a run left 'Running' by a closed or crashed Connector as Failed. Only that run row is changed."), 5, 0);
            lblRec = Theme.WrapLbl("Compares Tally with Balantro and saves only the differences; the website shows them. It never changes, pulls, repairs or deletes " +
                                   "Tally or Balantro data. Website requests wait here until you run them.", Theme.Small, Theme.Muted);
            bt.Controls.Add(lblRec, 0, 1);
            bt.SetColumnSpan(lblRec, 6);
            bar.Controls.Add(bt);
            root.Controls.Add(bar, 0, 0);

            var req = new Card("Requests and runs", "Pending requests from the website and recent runs with their match percentage.");
            gridRec = Theme.Grid();
            HideColumns(gridRec, "id");
            BadgeColumn(gridRec, "Status");
            req.Body.Controls.Add(gridRec);
            root.Controls.Add(req, 0, 1);

            gridRecResult = Theme.Grid();
            root.Controls.Add(ResultCard("Result of the last reconciliation", gridRecResult), 0, 2);
            p.Controls.Add(root);
            return p;
        }

        // ================================================================== shared: result card, grid helpers

        /// <summary>a card with the result summary (Added, Changed, Unchanged, Failed, Removed + status) above the detail table</summary>
        Card ResultCard(string title, DataGridView grid, bool compact = false)
        {
            var c = new Card(title);
            var rs = new ResultSummary
            {
                Tiles = new[] { new Tile("Added", Theme.Tone.Ok), new Tile("Changed", Theme.Tone.Info), new Tile("Unchanged", Theme.Tone.Neutral),
                                new Tile("Failed", Theme.Tone.Error), new Tile("Removed", Theme.Tone.Attention) },
                Status = Theme.WrapLbl("No result yet.", Theme.BodyBold, Theme.Muted),
            };
            TableLayoutPanel t;
            if (!compact)
            {
                // one row: five tiles and the status
                t = Theme.Table(new[] { "17%", "17%", "17%", "17%", "17%", "15%" }, new[] { "58", "100%" });
                for (int i = 0; i < rs.Tiles.Length; i++) t.Controls.Add(rs.Tiles[i], i, 0);
                t.Controls.Add(rs.Status, 5, 0);
                t.Controls.Add(grid, 0, 1);
                t.SetColumnSpan(grid, 6);
            }
            else
            {
                // narrow column: two rows of three (five tiles and the status)
                t = Theme.Table(new[] { "33%", "34%", "33%" }, new[] { "56", "56", "100%" });
                for (int i = 0; i < rs.Tiles.Length; i++)
                {
                    rs.Tiles[i].Margin = new Padding(0, 0, 6, 6);
                    t.Controls.Add(rs.Tiles[i], i % 3, i / 3);
                }
                t.Controls.Add(rs.Status, 2, 1);
                t.Controls.Add(grid, 0, 2);
                t.SetColumnSpan(grid, 3);
            }
            grid.Margin = new Padding(0, 8, 0, 0);
            BadgeColumn(grid, "Result");
            c.Body.Controls.Add(t);
            summaries[grid] = rs;
            return c;
        }

        /// <summary>
        /// Which summary tile a count of a report belongs to (0 Added, 1 Changed, 2 Unchanged, 3 Failed, 4 Removed; -1 = detail only).
        /// Decided from the count's name as the Connector writes it (e.g. "Ledgers added", "Vouchers removed (deleted in Tally)").
        /// </summary>
        static int Category(string key)
        {
            string k = (key ?? "").ToLowerInvariant();
            // 1.7.13: "Ledgers not matching Tally" is not a failure: every voucher was saved, the ledger total differs from Tally.
            //         It is shown in the warnings and as "Check / Not matching Tally" rows (with the reconciliation), not on the Failed tile.
            //         "Non-accounting vouchers found (report only)" changes nothing and is not counted on a tile either.
            if (k.Contains("not saved") || k.Contains("held") || k.Contains("waiting") || k.Contains("outside") || k.Contains("run id") || k.Contains("asked") ||
                k.Contains("checked against") || k.Contains("not found") || k.Contains("not stored") || k.Contains("not matching") ||
                k.Contains("report only") || k.Contains("non-accounting vouchers found")) return -1;
            if (k.Contains("failed") || k.Contains("ambiguous")) return 3;
            if (k.Contains("removed") || k.Contains("deleted")) return 4;
            if (k.Contains("reset") || k.Contains("changed") || k.Contains("updated") || k.Contains("confirmed")) return 1;
            if (k.Contains("unchanged") || k.Contains("kept") || k.Contains("matching tally")) return 2;
            if (k.Contains("added") || k.Contains("saved") || k.Contains("synced")) return 0;
            return -1;
        }

        void ShowReport(SyncReport r, DataGridView target)
        {
            var t = new DataTable();
            t.Columns.Add("What"); t.Columns.Add("Item"); t.Columns.Add("Result"); t.Columns.Add("Details");
            // 1.7.15: where a voucher of an error is, in Balantro and in Tally (N/A when not known; nothing made up)
            bool refs = r.Issues.Any(i => i.Ref != null);
            if (refs) { t.Columns.Add("Voucher type"); t.Columns.Add("Voucher date"); t.Columns.Add("Balantro no."); t.Columns.Add("Balantro ref."); t.Columns.Add("Tally no."); }
            Action<object[]> add = v => { var row = t.NewRow(); for (int k = 0; k < v.Length && k < t.Columns.Count; k++) row[k] = v[k]; t.Rows.Add(row); };
            add(new object[] { r.Action, "", r.Ok ? "Done" : "Not completed", string.Join(" | ", r.Errors) });
            foreach (var c in r.Counts) add(new object[] { c.Key, "", c.Value.ToString("#,0"), "" });
            foreach (var w in r.Warnings) add(new object[] { "Warning", "", "", w });
            foreach (var i in r.Issues.Take(5000))
            {
                if (i.Ref == null) { add(new object[] { i.Kind, i.Key, i.Status, i.Message }); continue; }
                var x = i.Ref;
                add(new object[] { i.Kind, i.Key, i.Status, i.Message, VoucherRef.Na(x.VoucherType), x.Date.HasValue ? x.Date.Value.ToString("dd-MM-yyyy") : "N/A",
                                   VoucherRef.Na(x.BalantroNo), VoucherRef.Na(x.BalantroRef), VoucherRef.Na(x.TallyNo) });
            }
            // 1.7.15: every failed / refused voucher as one line in the activity log and the log file, with the same labels
            // (search the log file for "Balantro Voucher No: G/0113" or "Tally Voucher No: 125")
            int logged = 0;
            foreach (var i in r.Issues.Where(i => i.Ref != null && !Util.EqualFold(i.Status, "Synced")))
            {
                if (logged++ >= 500) { AppendLog("... more voucher errors in the result list (" + r.Issues.Count(z => z.Ref != null) + " in all)."); break; }
                AppendLog("VOUCHER ERROR  " + i.Ref.Line(i.Status, i.Message));
            }
            ResultSummary rs;
            if (target != null)
            {
                target.DataSource = t;
                if (summaries.TryGetValue(target, out rs))
                {
                    var sums = new int?[5];
                    foreach (var c in r.Counts)
                    {
                        int cat = Category(c.Key);
                        if (cat >= 0) sums[cat] = (sums[cat] ?? 0) + c.Value;
                    }
                    for (int i = 0; i < 5; i++) rs.Tiles[i].Set(sums[i] ?? 0);
                    rs.Status.Text = (r.Ok ? "\u2714 Done" : "\u2716 Not completed") + "\r\n" + r.Action + (r.Warnings.Count > 0 ? "\r\n" + r.Warnings.Count + " warning(s)" : "");
                    rs.Status.ForeColor = r.Ok ? (r.Warnings.Count > 0 ? Theme.Amber : Theme.Green) : Theme.Red;
                    tip.SetToolTip(rs.Status, r.Summary());
                }
            }
            lblProgress.Text = (r.Ok ? "Done: " : "Not completed: ") + r.Action;
            tip.SetToolTip(lblProgress, r.Summary());
            AppendLog(r.Action + ": " + r.Summary());
            if (!r.Ok) MessageBox.Show(this, r.Action + " did not complete.\r\n\r\n" + string.Join("\r\n", r.Errors.Take(5)), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            if (tabs.SelectedIndex == 3) RefreshFailed();
            if (session != null && session.Year != null) ShowYearProgress(session.Year);
        }

        static void HideColumns(DataGridView g, params string[] names)
        {
            g.DataBindingComplete += (s, e) =>
            {
                foreach (var n in names) if (g.Columns.Contains(n)) g.Columns[n].Visible = false;
            };
        }

        static void AmountColumn(DataGridView g, string name)
        {
            g.DataBindingComplete += (s, e) =>
            {
                if (!g.Columns.Contains(name)) return;
                g.Columns[name].DefaultCellStyle.Format = "#,0.00";
                g.Columns[name].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
            };
        }

        /// <summary>status words shown as coloured badges (Done green, Failed red, Running / Requested blue, Refused amber)</summary>
        static void BadgeColumn(DataGridView g, string name)
        {
            g.CellFormatting += (s, e) =>
            {
                if (e.ColumnIndex < 0 || e.RowIndex < 0 || g.Columns[e.ColumnIndex].Name != name || e.Value == null) return;
                var tone = Theme.OfStatus(Convert.ToString(e.Value));
                if (tone == Theme.Tone.Neutral) return;
                e.CellStyle.BackColor = Theme.Back(tone);
                e.CellStyle.ForeColor = Theme.Fore(tone);
                e.CellStyle.SelectionBackColor = Theme.Back(tone);
                e.CellStyle.SelectionForeColor = Theme.Fore(tone);
                e.CellStyle.Font = Theme.BodyBold;
            };
        }

        // ================================================================== progress, busy, log

        void Busy(bool on)
        {
            foreach (var c in actionControls) c.Enabled = !on;
            btnStop.Enabled = on;
            if (!on) { progress.Style = ProgressBarStyle.Blocks; progress.Value = 0; }
            if (on) lblProgress.Text = "Working...";
            UseWaitCursor = false;
        }

        void ShowProgress(string stage, long done, long total)
        {
            lblProgress.Text = stage + (total > 0 ? " (" + done + " / " + total + ")" : "");
            if (total > 0)
            {
                progress.Style = ProgressBarStyle.Blocks;
                progress.Maximum = 1000;
                progress.Value = (int)Math.Max(0, Math.Min(1000, done * 1000 / total));
            }
            else progress.Style = ProgressBarStyle.Marquee;
        }

        void AppendLog(string line)
        {
            FileLog.Write(line);
            if (txtLog.TextLength > 400000) txtLog.Text = txtLog.Text.Substring(200000);
            txtLog.AppendText(line + Environment.NewLine);
            if (lblLast != null) lblLast.Text = (line ?? "").Replace("\r", " ").Replace("\n", " ");
        }
    }
}
