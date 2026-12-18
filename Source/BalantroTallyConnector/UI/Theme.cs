using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace BalantroConnector.UI
{
    /// <summary>
    /// 1.7.3: the Connector design system: one place for colours, fonts, buttons, cards and icons.
    /// Light theme; navy / blue accent; green = OK, amber = attention, orange = not available, red = error or destructive only.
    /// Fonts are Segoe UI 9 pt or larger for everything the user must read (8.25 pt only for secondary hints).
    /// </summary>
    static class Theme
    {
        public static readonly Color Page = Color.FromArgb(243, 245, 248);
        public static readonly Color CardBack = Color.White;
        public static readonly Color Border = Color.FromArgb(218, 223, 230);
        public static readonly Color Navy = Color.FromArgb(22, 43, 84);
        public static readonly Color NavyText = Color.FromArgb(196, 210, 235);
        public static readonly Color Blue = Color.FromArgb(29, 92, 186);
        public static readonly Color BlueLight = Color.FromArgb(232, 240, 252);
        public static readonly Color Text = Color.FromArgb(31, 41, 55);
        public static readonly Color Muted = Color.FromArgb(96, 106, 120);
        public static readonly Color Green = Color.FromArgb(21, 128, 61);
        public static readonly Color GreenLight = Color.FromArgb(231, 246, 236);
        public static readonly Color Amber = Color.FromArgb(166, 98, 0);
        public static readonly Color AmberLight = Color.FromArgb(255, 245, 224);
        public static readonly Color Orange = Color.FromArgb(194, 84, 0);
        public static readonly Color OrangeLight = Color.FromArgb(255, 238, 224);
        public static readonly Color Red = Color.FromArgb(185, 28, 28);
        public static readonly Color RedLight = Color.FromArgb(253, 235, 235);
        public static readonly Color Grey = Color.FromArgb(120, 128, 140);
        public static readonly Color GreyLight = Color.FromArgb(238, 240, 243);

        public static readonly Font Body = new Font("Segoe UI", 9f);
        public static readonly Font BodyBold = new Font("Segoe UI", 9f, FontStyle.Bold);
        public static readonly Font Small = new Font("Segoe UI", 8.25f);
        public static readonly Font CardTitle = new Font("Segoe UI", 10.5f, FontStyle.Bold);
        public static readonly Font Status = new Font("Segoe UI", 11f, FontStyle.Bold);
        public static readonly Font AppTitle = new Font("Segoe UI", 13f, FontStyle.Bold);
        public static readonly Font Tab = new Font("Segoe UI", 9.75f);
        public static readonly Font Big = new Font("Segoe UI", 15f, FontStyle.Bold);
        public static readonly Font Mono = new Font("Consolas", 9.5f);
        /// <summary>Segoe UI Symbol has the arrows / signs used for the icons on every Windows from 7 on.</summary>
        public const string SymbolFont = "Segoe UI Symbol";

        // ------------------------------------------------------------------ buttons

        static Button Flat(string text, Color back, Color fore, Color border, int width)
        {
            var b = new Button
            {
                Text = text, FlatStyle = FlatStyle.Flat, BackColor = back, ForeColor = fore, Font = BodyBold, Height = 32, Width = width,
                Cursor = Cursors.Hand, UseVisualStyleBackColor = false, Margin = new Padding(4), TextAlign = ContentAlignment.MiddleCenter,
            };
            b.FlatAppearance.BorderColor = border;
            b.FlatAppearance.BorderSize = 1;
            b.FlatAppearance.MouseOverBackColor = ControlPaint.Light(back, 0.15f);
            return b;
        }

        /// <summary>the main action of a card (blue)</summary>
        public static Button Primary(string text, int width = 140) { return Flat(text, Blue, Color.White, Blue, width); }
        /// <summary>a normal action (white, blue text)</summary>
        public static Button Secondary(string text, int width = 140) { return Flat(text, Color.White, Blue, Border, width); }
        /// <summary>only for the FINAL destructive step (red)</summary>
        public static Button Danger(string text, int width = 140) { return Flat(text, Red, Color.White, Red, width); }
        /// <summary>a quiet button on the page background</summary>
        public static Button Quiet(string text, int width = 140) { return Flat(text, Page, Muted, Border, width); }

        // ------------------------------------------------------------------ labels

        public static Label Lbl(string text, Font font = null, Color? color = null)
        {
            return new Label { Text = text, Font = font ?? Body, ForeColor = color ?? Text, AutoSize = false, AutoEllipsis = true, Dock = DockStyle.Fill,
                               TextAlign = ContentAlignment.MiddleLeft, BackColor = Color.Transparent, Margin = new Padding(0) };
        }

        /// <summary>a label that wraps over several lines (fixed height given by its table row)</summary>
        public static Label WrapLbl(string text, Font font = null, Color? color = null)
        {
            return new Label { Text = text, Font = font ?? Body, ForeColor = color ?? Text, AutoSize = false, Dock = DockStyle.Fill,
                               TextAlign = ContentAlignment.TopLeft, BackColor = Color.Transparent, Margin = new Padding(0, 2, 0, 0) };
        }

        // ------------------------------------------------------------------ layout helpers

        /// <summary>A table with the given column styles (e.g. "120", "50%", "auto") and row styles; no borders.</summary>
        public static TableLayoutPanel Table(string[] cols, string[] rows)
        {
            var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = cols.Length, RowCount = rows.Length, Margin = new Padding(0), Padding = new Padding(0),
                                           BackColor = Color.Transparent };
            foreach (var c in cols) t.ColumnStyles.Add(ColumnOf(c));
            foreach (var r in rows) t.RowStyles.Add(RowOf(r));
            return t;
        }

        static ColumnStyle ColumnOf(string s)
        {
            if (s == "auto") return new ColumnStyle(SizeType.AutoSize);
            if (s.EndsWith("%")) return new ColumnStyle(SizeType.Percent, float.Parse(s.TrimEnd('%'), System.Globalization.CultureInfo.InvariantCulture));
            return new ColumnStyle(SizeType.Absolute, float.Parse(s, System.Globalization.CultureInfo.InvariantCulture));
        }

        static RowStyle RowOf(string s)
        {
            if (s == "auto") return new RowStyle(SizeType.AutoSize);
            if (s.EndsWith("%")) return new RowStyle(SizeType.Percent, float.Parse(s.TrimEnd('%'), System.Globalization.CultureInfo.InvariantCulture));
            return new RowStyle(SizeType.Absolute, float.Parse(s, System.Globalization.CultureInfo.InvariantCulture));
        }

        public static DataGridView Grid()
        {
            var g = new DataGridView
            {
                ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false, RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.DisplayedCells,
                BackgroundColor = Color.White, BorderStyle = BorderStyle.None, Dock = DockStyle.Fill, EnableHeadersVisualStyles = false,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing, ColumnHeadersHeight = 30,
                CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal, GridColor = Border, Font = Body,
            };
            g.ColumnHeadersDefaultCellStyle.BackColor = GreyLight;
            g.ColumnHeadersDefaultCellStyle.ForeColor = Text;
            g.ColumnHeadersDefaultCellStyle.Font = BodyBold;
            g.ColumnHeadersDefaultCellStyle.SelectionBackColor = GreyLight;
            g.DefaultCellStyle.SelectionBackColor = BlueLight;
            g.DefaultCellStyle.SelectionForeColor = Text;
            g.DefaultCellStyle.Padding = new Padding(4, 0, 4, 0);
            g.RowTemplate.Height = 26;
            g.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(250, 251, 252);
            return g;
        }

        // ------------------------------------------------------------------ status colours

        public enum Tone { Ok, Attention, Unavailable, Error, Neutral, Info }

        public static Color Fore(Tone t)
        {
            switch (t)
            {
                case Tone.Ok: return Green;
                case Tone.Attention: return Amber;
                case Tone.Unavailable: return Orange;
                case Tone.Error: return Red;
                case Tone.Info: return Blue;
                default: return Grey;
            }
        }

        public static Color Back(Tone t)
        {
            switch (t)
            {
                case Tone.Ok: return GreenLight;
                case Tone.Attention: return AmberLight;
                case Tone.Unavailable: return OrangeLight;
                case Tone.Error: return RedLight;
                case Tone.Info: return BlueLight;
                default: return GreyLight;
            }
        }

        /// <summary>The symbol shown with a status: tick, warning sign, cross, information, dash.</summary>
        public static string Symbol(Tone t)
        {
            switch (t)
            {
                case Tone.Ok: return "\u2714";          // heavy check mark
                case Tone.Attention: return "\u26A0";   // warning sign
                case Tone.Unavailable: return "\u26A0";
                case Tone.Error: return "\u2716";       // heavy multiplication x
                case Tone.Info: return "\u2139";        // information source
                default: return "\u2014";               // em dash
            }
        }

        /// <summary>Tone of a run / request status word (history, reconciliation).</summary>
        public static Tone OfStatus(string status)
        {
            string s = (status ?? "").Trim().ToLowerInvariant();
            if (s == "done" || s == "ok" || s == "synced" || s == "completed" || s == "success") return Tone.Ok;
            if (s == "failed" || s == "error") return Tone.Error;
            if (s == "running" || s == "requested") return Tone.Info;
            if (s == "refused" || s == "cancelled" || s == "stopped" || s == "interrupted") return Tone.Attention;
            return Tone.Neutral;
        }

        // ------------------------------------------------------------------ icons

        static readonly Dictionary<string, Bitmap> icons = new Dictionary<string, Bitmap>();

        /// <summary>
        /// A small icon drawn from a symbol character of Segoe UI Symbol (present on Windows 7 and later), with GDI+ so the bitmap keeps
        /// a transparent background. Only characters of that font are used: arrows, warning sign, scales, identical-to sign.
        /// </summary>
        public static Bitmap Glyph(string symbol, Color color, int size = 20)
        {
            string key = symbol + "|" + color.ToArgb() + "|" + size;
            Bitmap b;
            if (icons.TryGetValue(key, out b)) return b;
            b = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(b))
            using (var f = new Font(SymbolFont, size * 0.66f, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var br = new SolidBrush(color))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.Clear(Color.Transparent);
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                g.DrawString(symbol, f, br, new RectangleF(0, 0, size, size), sf);
            }
            icons[key] = b;
            return b;
        }

        /// <summary>the first non-transparent background behind a control (for painting rounded corners)</summary>
        public static Color EffectiveBack(Control c)
        {
            while (c != null && c.BackColor.A < 255) c = c.Parent;
            return c != null ? c.BackColor : Page;
        }

        public static GraphicsPath Rounded(Rectangle r, int radius)
        {
            int d = radius * 2;
            var p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    /// <summary>
    /// 1.7.3: a white card with rounded corners and a thin border: a title, an optional one-line subtitle, optional buttons on the
    /// right of the title, and the content in <see cref="Body"/>. The corners are painted in the parent's colour, so no
    /// transparency is needed (WinForms has no real transparency).
    /// </summary>
    sealed class Card : Panel
    {
        public readonly Panel Body;
        public readonly Label TitleLabel, SubtitleLabel;
        public readonly FlowLayoutPanel Actions;
        public Color Accent = Color.Empty;   // optional coloured line on the left (status cards)

        public Card(string title, string subtitle = null)
        {
            DoubleBuffered = true;
            BackColor = Theme.CardBack;
            Padding = new Padding(14, 10, 14, 12);
            Margin = new Padding(6);
            Dock = DockStyle.Fill;
            var head = Theme.Table(new[] { "100%", "auto" }, subtitle == null ? new[] { "26" } : new[] { "24", "20" });
            head.Dock = DockStyle.Top;
            head.Height = subtitle == null ? 30 : 48;
            head.BackColor = Theme.CardBack;
            TitleLabel = Theme.Lbl(title, Theme.CardTitle, Theme.Navy);
            head.Controls.Add(TitleLabel, 0, 0);
            if (subtitle != null)
            {
                SubtitleLabel = Theme.Lbl(subtitle, Theme.Small, Theme.Muted);
                head.Controls.Add(SubtitleLabel, 0, 1);
            }
            Actions = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, FlowDirection = FlowDirection.LeftToRight,
                                            Margin = new Padding(0), Padding = new Padding(0), BackColor = Theme.CardBack, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            head.Controls.Add(Actions, 1, 0);
            if (subtitle != null) head.SetRowSpan(Actions, 2);
            Body = new Panel { Dock = DockStyle.Fill, BackColor = Theme.CardBack, Padding = new Padding(0, 4, 0, 0) };
            Controls.Add(Body);
            Controls.Add(head);
            Body.BringToFront();   // docked last = takes the space left under the title
        }

        public Button AddAction(Button b)
        {
            b.Height = 28;
            b.Margin = new Padding(6, 0, 0, 0);
            Actions.Controls.Add(b);
            return b;
        }

        protected override void OnResize(EventArgs e) { base.OnResize(e); Invalidate(); }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            var parentBack = Theme.EffectiveBack(Parent);
            e.Graphics.Clear(parentBack);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = Theme.Rounded(r, 8))
            using (var fill = new SolidBrush(BackColor))
            using (var pen = new Pen(Theme.Border))
            {
                e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(pen, path);
            }
            if (Accent != Color.Empty)
                using (var a = new SolidBrush(Accent)) e.Graphics.FillRectangle(a, 1, 10, 4, Height - 20);
        }
    }

    /// <summary>1.7.3: a coloured status panel (light background, coloured left bar, symbol, headline, secondary line).</summary>
    sealed class StatusBanner : Panel
    {
        readonly Label symbol, headline, detail;
        Theme.Tone tone = Theme.Tone.Neutral;

        public StatusBanner()
        {
            DoubleBuffered = true;
            Dock = DockStyle.Fill;
            Margin = new Padding(0);
            Padding = new Padding(14, 6, 10, 6);
            var t = Theme.Table(new[] { "40", "100%" }, new[] { "60%", "40%" });
            t.BackColor = Color.Transparent;
            symbol = new Label { Font = new Font(Theme.SymbolFont, 18f), TextAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Fill, BackColor = Color.Transparent };
            headline = Theme.Lbl("", Theme.Status);
            detail = Theme.Lbl("", Theme.Small, Theme.Muted);
            t.Controls.Add(symbol, 0, 0);
            t.SetRowSpan(symbol, 2);
            t.Controls.Add(headline, 1, 0);
            t.Controls.Add(detail, 1, 1);
            Controls.Add(t);
        }

        public void Set(Theme.Tone t, string head, string secondary)
        {
            tone = t;
            BackColor = Theme.Back(t);
            symbol.Text = Theme.Symbol(t);
            symbol.ForeColor = Theme.Fore(t);
            headline.Text = head;
            headline.ForeColor = t == Theme.Tone.Neutral ? Theme.Text : Theme.Fore(t);
            detail.Text = secondary;
            Invalidate();
        }

        public Theme.Tone Tone { get { return tone; } }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            base.OnPaintBackground(e);
            using (var a = new SolidBrush(Theme.Fore(tone))) e.Graphics.FillRectangle(a, 0, 0, 5, Height);
        }
    }

    /// <summary>1.7.3: one number with a caption (result summaries: Added, Changed, Unchanged, Failed, Removed).</summary>
    sealed class Tile : Panel
    {
        readonly Label number, caption;
        readonly Theme.Tone tone;

        public Tile(string text, Theme.Tone t)
        {
            tone = t;
            Dock = DockStyle.Fill;
            Margin = new Padding(0, 0, 8, 0);
            BackColor = Theme.Back(t);
            Padding = new Padding(10, 2, 6, 2);
            var tb = Theme.Table(new[] { "100%" }, new[] { "58%", "42%" });
            number = Theme.Lbl("-", Theme.Big, Theme.Fore(t));
            caption = Theme.Lbl(text, Theme.Small, Theme.Muted);
            tb.Controls.Add(number, 0, 0);
            tb.Controls.Add(caption, 0, 1);
            Controls.Add(tb);
        }

        public void Set(int? n) { number.Text = n.HasValue ? n.Value.ToString("#,0") : "-"; number.ForeColor = n.HasValue && n.Value > 0 ? Theme.Fore(tone) : Theme.Grey; }
    }
}
