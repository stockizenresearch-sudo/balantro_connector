using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace BalantroConnector.UI
{
    /// <summary>
    /// "Data Cleanup &amp; Maintenance" (1.7.3; layout rebuilt in 1.7.4).
    ///
    /// This window only EXPLAINS the two existing delete operations and lets the operator choose one. It deletes nothing itself:
    /// the choice is handed back to MainForm.OpenMaintenance, which calls the unchanged DeleteYearData / FullDataDelete. Those keep
    /// their rights check, client-assignment check, preview window (YearDeleteForm / FullDeleteForm), typed confirmation (the year;
    /// or FULL DELETE + the company name), last Yes/No question, single SQL transaction and ClearDataLog audit.
    ///
    /// 1.7.4 layout: every height comes from the content (AutoSize rows, wrapping labels), not from fixed pixel rows, so nothing is
    /// clipped at 100 % or 125 % display scaling. The cards scroll vertically when the screen is too small; the Close bar is docked
    /// at the bottom and always visible; labels wrap to the window width, so there is never a horizontal scroll bar.
    /// The action buttons are blue (red is used only for the final button in the confirmation windows that follow).
    /// </summary>
    public sealed class MaintenanceForm : Form
    {
        public enum Choice { None, OneYear, AllYears }

        /// <summary>what the operator chose (None = closed)</summary>
        public Choice Chosen { get; private set; }

        const int Gap = 14;              // space between cards
        const int CardPad = 20;          // inner padding of a card
        readonly Panel host;             // scrolls vertically when needed
        readonly TableLayoutPanel stack; // header + the two cards, one below the other
        /// <summary>wrapping labels and how wide each may be for a given content width</summary>
        readonly List<KeyValuePair<Label, Func<int, int>>> wraps = new List<KeyValuePair<Label, Func<int, int>>>();

        public MaintenanceForm(string company, string client, string year, bool connected)
        {
            Text = "Data Cleanup & Maintenance";
            Font = Theme.Body;
            BackColor = Theme.Page;
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;

            // ---- bottom bar: always visible (docked, outside the scrolling area)
            var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, RowCount = 1,
                                                BackColor = Color.White, Padding = new Padding(CardPad, 10, CardPad, 10) };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            bottom.Paint += (s, e) => { using (var pen = new Pen(Theme.Border)) e.Graphics.DrawLine(pen, 0, 0, bottom.Width, 0); };
            var who = Wrap("Who may delete: the user types in YearDataDeleteUserTypes / FullDataDeleteUserTypes of the .config, and only for an assigned client. " +
                           "Cancel at any step changes nothing.", Theme.Small, Theme.Muted, w => w - 200);
            who.Anchor = AnchorStyles.Left;
            bottom.Controls.Add(who, 0, 0);
            var close = Sized(Theme.Secondary("Close", 120), 120);
            close.DialogResult = DialogResult.Cancel;
            close.Anchor = AnchorStyles.Right;
            bottom.Controls.Add(close, 1, 0);
            CancelButton = close;

            // ---- scrolling content
            host = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Page, Padding = new Padding(Gap + 4, Gap, Gap + 4, Gap) };
            stack = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, BackColor = Theme.Page };
            stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            host.Controls.Add(stack);

            // header
            var title = Wrap("Data Cleanup & Maintenance", Theme.AppTitle, Theme.Navy, w => w);
            title.Margin = new Padding(0, 0, 0, 4);
            Add(title);
            var sub = Wrap("Manage and reset pulled Tally data safely. These operations affect Balantro data only, never TallyPrime.", Theme.Body, Theme.Muted, w => w);
            sub.Margin = new Padding(0, 0, 0, connected ? Gap : 6);
            Add(sub);
            if (!connected)
            {
                var nc = Wrap("\u26A0  No company is connected. Connect to the company on the Connection screen first: both operations work only on the connected company.",
                              Theme.BodyBold, Theme.Amber, w => w);
                nc.Margin = new Padding(0, 0, 0, Gap);
                Add(nc);
            }

            // card 1
            Add(OperationCard(
                "Delete Data for One Financial Year",
                "Remove pulled vouchers, ledger opening / closing balances and daily stock data for the selected financial year.",
                new[] { "Pulled Vouchers (VchHistory)", "Ledger Opening / Closing Balances (LedgerOpClBalance)", "Daily Stock (DailyStock)",
                        "Voucher checkpoint for the selected year (set back to 0)" },
                new[] { "Other financial years", "Ledgers and Groups", "Stock Items", "Sales, Purchase, Credit Notes and Debit Notes",
                        "Bank and Journal entries", "The financial year record and its stock values", "Other clients", "All TallyPrime data" },
                connected, client, company, year ?? "(no year selected)",
                "Next: a preview shows the exact number of rows of this year. You then type the financial year exactly to confirm.",
                "Review & Delete Financial Year",
                connected && year != null,
                connected && year == null ? "Choose the financial year on the Connection screen (Use this year) first." : null,
                Choice.OneYear));

            // card 2
            Add(OperationCard(
                "Delete All Financial Years",
                "Remove pulled accounting vouchers, ledger balances and daily stock data for all financial years of the selected client.",
                new[] { "Pulled Vouchers", "Ledger Opening / Closing Balances", "Daily Stock", "Voucher checkpoints for all financial years (set back to 0)" },
                new[] { "Ledgers and Groups", "Stock Items", "All FM entries (Sales, Purchase, Notes, Bank, Journal)", "Financial year records and stock values",
                        "Other clients", "All TallyPrime data" },
                connected, client, company, "ALL financial years of this client",
                "Next: a preview lists every year with its counts. You then type FULL DELETE and the company name exactly, and answer a last Yes / No question.",
                "Review & Delete All Data",
                connected, null, Choice.AllYears));

            Controls.Add(host);
            Controls.Add(bottom);
            host.BringToFront();   // docked last = fills the space above the bottom bar

            // ---- size: a comfortable width, scaled with the display DPI; height = content, at most the screen
            float scale;
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) scale = g.DpiX / 96f;   // the screen DPI (no window handle needed)
            var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            int width = Math.Min((int)(900 * scale), wa.Width - 40);
            MinimumSize = new Size(Math.Min((int)(620 * scale), wa.Width - 40), Math.Min((int)(420 * scale), wa.Height - 40));
            ClientSize = new Size(width, 400);
            ApplyWrapWidths();
            int chrome = Height - ClientSize.Height;
            int content = stack.GetPreferredSize(new Size(stack.Width, 0)).Height + host.Padding.Vertical + bottom.GetPreferredSize(new Size(ClientSize.Width, 0)).Height;
            Height = Math.Min(content + chrome + 4, wa.Height - 40);
            host.Resize += (s, e) => ApplyWrapWidths();
        }

        // ------------------------------------------------------------------ layout helpers

        void Add(Control c)
        {
            stack.RowCount = stack.Controls.Count + 1;
            stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            stack.Controls.Add(c, 0, stack.Controls.Count);
        }

        /// <summary>
        /// A label that wraps: AutoSize with a maximum width that follows the window (MaximumSize is set again on every resize),
        /// so its height always fits its text.
        /// </summary>
        Label Wrap(string text, Font font, Color color, Func<int, int> widthFor)
        {
            var l = new Label { Text = text, Font = font, ForeColor = color, AutoSize = true, BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, 6) };
            wraps.Add(new KeyValuePair<Label, Func<int, int>>(l, widthFor));
            return l;
        }

        /// <summary>the width of the content column (inside the scroll padding, minus a vertical scroll bar when one is shown)</summary>
        void ApplyWrapWidths()
        {
            // keep room for a vertical scroll bar even before it appears, so a label never becomes wider than the window
            int client = host.ClientSize.Width > 0 ? host.ClientSize.Width : ClientSize.Width;
            int w = client - host.Padding.Horizontal - (host.VerticalScroll.Visible ? 0 : SystemInformation.VerticalScrollBarWidth);
            if (w < 200) w = 200;
            foreach (var kv in wraps) kv.Key.MaximumSize = new Size(Math.Max(120, kv.Value(w)), 0);
        }

        static Button Sized(Button b, int minWidth)
        {
            b.AutoSize = true;
            b.AutoSizeMode = AutoSizeMode.GrowOnly;
            b.MinimumSize = new Size(minWidth, 38);
            b.Padding = new Padding(14, 4, 14, 4);
            b.Margin = new Padding(0);
            return b;
        }

        /// <summary>one operation: title, description, deleted / retained lists, applies-to box, next step, action button</summary>
        Control OperationCard(string title, string description, string[] deleted, string[] kept, bool connected, string client, string company, string yearText,
                              string next, string buttonText, bool enabled, string disabledReason, Choice choice)
        {
            var card = new CardPanel { Margin = new Padding(0, 0, 0, Gap) };
            int inner = CardPad * 2;   // card padding left + right

            var t = Wrap(title, Theme.CardTitle, Theme.Navy, w => w - inner);
            t.Font = new Font("Segoe UI", 12f, FontStyle.Bold);
            t.Margin = new Padding(0, 0, 0, 4);
            card.AddRow(t);
            card.AddRow(Wrap(description, Theme.Body, Theme.Text, w => w - inner));

            // deleted (left) | retained (right)
            var lists = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, RowCount = 2, Dock = DockStyle.Fill,
                                               BackColor = Color.White, Margin = new Padding(0, 6, 0, 8) };
            lists.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            lists.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            lists.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            lists.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Func<int, int> half = w => (w - inner) / 2 - 16;
            lists.Controls.Add(Wrap("\u26A0  Data to be deleted", Theme.BodyBold, Theme.Amber, half), 0, 0);
            lists.Controls.Add(Wrap("\u2714  Data retained", Theme.BodyBold, Theme.Green, half), 1, 0);
            lists.Controls.Add(Wrap(Bullets(deleted), Theme.Body, Theme.Text, half), 0, 1);
            lists.Controls.Add(Wrap(Bullets(kept), Theme.Body, Theme.Green, half), 1, 1);
            card.AddRow(lists);

            // applies to
            var box = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, Dock = DockStyle.Fill, BackColor = Theme.BlueLight,
                                             Padding = new Padding(12, 8, 12, 4), Margin = new Padding(0, 0, 0, 8) };
            box.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            box.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            int r = 0;
            Action<string, string> line = (caption, value) =>
            {
                box.RowCount = r + 1;
                box.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                var c = new Label { Text = caption, AutoSize = true, Font = Theme.Body, ForeColor = Theme.Muted, Margin = new Padding(0, 0, 12, 4), BackColor = Color.Transparent };
                box.Controls.Add(c, 0, r);
                box.Controls.Add(Wrap(value, Theme.BodyBold, Theme.Text, w => w - inner - 180), 1, r);
                r++;
            };
            line("Applies to client:", connected ? client : "-");
            line("Tally company:", connected ? company : "-");
            line("Financial year:", connected ? yearText : "-");
            card.AddRow(box);

            // next step (amber information)
            card.AddRow(Wrap("\u2139  " + next, Theme.Body, Theme.Amber, w => w - inner));
            if (disabledReason != null) card.AddRow(Wrap("\u26A0  " + disabledReason, Theme.BodyBold, Theme.Amber, w => w - inner));

            // action button (blue, clearly a button; right-aligned)
            var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.RightToLeft, WrapContents = false,
                                            Dock = DockStyle.Fill, BackColor = Color.White, Margin = new Padding(0, 6, 0, 0) };
            var b = Sized(Theme.Primary(buttonText, 280), 280);
            b.Enabled = enabled;
            if (!enabled) { b.BackColor = Theme.GreyLight; b.ForeColor = Theme.Grey; b.FlatAppearance.BorderColor = Theme.Border; }
            b.Click += (s, e) => { Chosen = choice; DialogResult = DialogResult.OK; Close(); };
            row.Controls.Add(b);
            card.AddRow(row);
            return card;
        }

        static string Bullets(string[] items)
        {
            return "\u2022  " + string.Join("\r\n\u2022  ", items);
        }

        /// <summary>
        /// A white card with rounded corners whose height follows its content: a one-column TableLayoutPanel with AutoSize rows.
        /// It stretches to the width of the window (Dock = Fill in its AutoSize row).
        /// </summary>
        sealed class CardPanel : TableLayoutPanel
        {
            public CardPanel()
            {
                DoubleBuffered = true;
                AutoSize = true;
                AutoSizeMode = AutoSizeMode.GrowAndShrink;
                ColumnCount = 1;
                ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                Dock = DockStyle.Fill;
                BackColor = Color.White;
                Padding = new Padding(CardPad, 16, CardPad, 16);
            }

            public void AddRow(Control c)
            {
                RowCount = Controls.Count + 1;
                RowStyles.Add(new RowStyle(SizeType.AutoSize));
                Controls.Add(c, 0, Controls.Count);
            }

            protected override void OnResize(EventArgs e) { base.OnResize(e); Invalidate(); }

            protected override void OnPaintBackground(PaintEventArgs e)
            {
                e.Graphics.Clear(Theme.EffectiveBack(Parent));
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = Theme.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), 10))
                using (var fill = new SolidBrush(Color.White))
                using (var pen = new Pen(Theme.Border))
                {
                    e.Graphics.FillPath(fill, path);
                    e.Graphics.DrawPath(pen, path);
                }
            }
        }
    }
}
