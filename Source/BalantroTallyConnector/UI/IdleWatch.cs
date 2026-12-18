using System;
using System.Drawing;
using System.Windows.Forms;
using BalantroConnector.App;

namespace BalantroConnector.UI
{
    /// <summary>
    /// 1.7.15: feeds <see cref="IdleTracker"/> with the operator's real input in ANY window of the connector (main window, dialogs,
    /// message boxes): mouse buttons, wheel, keys, and mouse movement to a new position. Messages produced by timers, list
    /// refreshes or background work are not input and are ignored.
    /// </summary>
    public sealed class IdleWatch : IMessageFilter
    {
        const int WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104, WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_RBUTTONDOWN = 0x0204,
                  WM_MBUTTONDOWN = 0x0207, WM_MOUSEWHEEL = 0x020A, WM_XBUTTONDOWN = 0x020B, WM_MOUSEHWHEEL = 0x020E, WM_NCLBUTTONDOWN = 0x00A1,
                  WM_NCMOUSEMOVE = 0x00A0;
        readonly IdleTracker tracker;
        Point lastPos = new Point(int.MinValue, int.MinValue);

        public IdleWatch(IdleTracker tracker) { this.tracker = tracker; }

        public bool PreFilterMessage(ref Message m)
        {
            switch (m.Msg)
            {
                case WM_KEYDOWN: case WM_SYSKEYDOWN: case WM_LBUTTONDOWN: case WM_RBUTTONDOWN: case WM_MBUTTONDOWN:
                case WM_MOUSEWHEEL: case WM_MOUSEHWHEEL: case WM_XBUTTONDOWN: case WM_NCLBUTTONDOWN:
                    tracker.Input(DateTime.UtcNow);
                    break;
                case WM_MOUSEMOVE: case WM_NCMOUSEMOVE:
                    // Windows also sends WM_MOUSEMOVE when a window appears under a still pointer: only a new position counts
                    var p = Cursor.Position;
                    if (p != lastPos) { if (lastPos.X != int.MinValue) tracker.Input(DateTime.UtcNow); lastPos = p; }
                    break;
            }
            return false;   // never swallows a message
        }
    }

    /// <summary>1.7.15: the warning before the idle logout (not modal: any input in the connector closes it).</summary>
    public sealed class IdleWarningForm : Form
    {
        readonly Label lbl;
        public event Action StayClicked, LogOutClicked;

        public IdleWarningForm()
        {
            Text = "Balantro Tally Connector - still working?";
            Font = Theme.Body;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(440, 150);
            lbl = new Label { Left = 16, Top = 14, Width = 408, Height = 76 };
            var stay = new Button { Text = "Stay logged in", Left = 284, Top = 104, Width = 140, Height = 30 };
            var outBtn = new Button { Text = "Log out now", Left = 136, Top = 104, Width = 140, Height = 30 };
            stay.Click += (s, e) => { var h = StayClicked; if (h != null) h(); };
            outBtn.Click += (s, e) => { var h = LogOutClicked; if (h != null) h(); };
            Controls.AddRange(new Control[] { lbl, outBtn, stay });
            AcceptButton = stay;
        }

        public void SetCountdown(TimeSpan left, string timeoutText)
        {
            int sec = Math.Max(0, (int)Math.Ceiling(left.TotalSeconds));
            lbl.Text = "There has been no mouse or keyboard activity in the connector for a while. For security you will be logged out in " +
                       (sec / 60) + ":" + (sec % 60).ToString("00") + " (after " + timeoutText + " without activity).\r\n\r\n" +
                       "A running Pull or Push is never interrupted.";
        }
    }
}
