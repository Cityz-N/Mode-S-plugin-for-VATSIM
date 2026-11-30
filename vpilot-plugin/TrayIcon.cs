// EHS Link tray icon: shows whether your selections are being shared and lets you switch it off
// for this session or for good for the current aircraft. Runs its own WinForms message loop on a
// dedicated STA thread, so it never touches vPilot's (WPF) UI thread.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace EhsLink
{
    internal enum TrayState { Standby, Sending, Off, Unreadable, SendingUnverified }

    internal sealed class TrayIcon : IDisposable
    {
        /// <summary>User ticked/unticked "Send EHS data" (true = send).</summary>
        public event Action<bool> SendChanged;
        /// <summary>User ticked/unticked "Never for this aircraft" (true = never send for it).</summary>
        public event Action<string, bool> NeverChanged;

        private Thread _thread;
        private ApplicationContext _ctx;
        private Control _invoker;
        private NotifyIcon _icon;
        private ToolStripMenuItem _status, _send, _never;
        private Icon[] _icons;
        private readonly ManualResetEventSlim _ready = new ManualResetEventSlim();
        private string _title;            // aircraft the "Never" item refers to
        private TrayState _shown = (TrayState)(-1);
        private string _shownTip, _shownStatus;

        public void Start()
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "EHS Link tray" };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            _ready.Wait(5000);
        }

        private void Run()
        {
            try
            {
                _invoker = new Control();
                _invoker.CreateControl();
                var h = _invoker.Handle;   // force the handle so BeginInvoke works

                _icons = new[] { MakeIcon(TrayState.Standby), MakeIcon(TrayState.Sending), MakeIcon(TrayState.Off), MakeIcon(TrayState.Unreadable),
                                 MakeIcon(TrayState.SendingUnverified) };

                _status = new ToolStripMenuItem("EHS Link " + EhsLinkPlugin.Version) { Enabled = false };
                _send = new ToolStripMenuItem("Send EHS data") { Checked = true, CheckOnClick = true };
                _send.CheckedChanged += (s, e) => { var h2 = SendChanged; if (h2 != null) h2(_send.Checked); };
                _never = new ToolStripMenuItem("Never for this aircraft") { CheckOnClick = true, Enabled = false };
                _never.Click += (s, e) => { var h2 = NeverChanged; if (h2 != null && _title != null) h2(_title, _never.Checked); };

                var menu = new ContextMenuStrip();
                menu.Items.Add(_status);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add(_send);
                menu.Items.Add(_never);

                _icon = new NotifyIcon
                {
                    Icon = _icons[0],
                    Text = "EHS Link: waiting",
                    ContextMenuStrip = menu,
                    Visible = true,
                };
                // Left click opens the same menu (NotifyIcon only does that for right click).
                _icon.MouseUp += (s, e) =>
                {
                    if (e.Button != MouseButtons.Left) return;
                    var mi = typeof(NotifyIcon).GetMethod("ShowContextMenu",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    try { mi?.Invoke(_icon, null); } catch { }
                };

                _ctx = new ApplicationContext();
                _ready.Set();
                Application.Run(_ctx);
            }
            catch { _ready.Set(); }
            finally
            {
                try { if (_icon != null) { _icon.Visible = false; _icon.Dispose(); } } catch { }
            }
        }

        /// <summary>Thread-safe. statusLine is the grey first menu line, tip the hover text.</summary>
        public void Update(TrayState state, string tip, string statusLine, bool sending, string aircraftTitle, bool never)
        {
            var inv = _invoker;
            if (inv == null || !inv.IsHandleCreated) return;
            try
            {
                inv.BeginInvoke((Action)(() =>
                {
                    if (_icon == null) return;
                    if (state != _shown) { _icon.Icon = _icons[(int)state]; _shown = state; }
                    var t = Clip("EHS Link: " + tip, 63);   // NotifyIcon.Text limit on .NET Framework
                    if (t != _shownTip) { _icon.Text = t; _shownTip = t; }
                    if (statusLine != _shownStatus) { _status.Text = statusLine; _shownStatus = statusLine; }
                    if (_send.Checked != sending) _send.Checked = sending;   // raises CheckedChanged only on change
                    _title = string.IsNullOrEmpty(aircraftTitle) ? null : aircraftTitle;
                    if (_never.Enabled != (_title != null)) _never.Enabled = _title != null;
                    var nt = _title == null ? "Never for this aircraft" : "Never for this aircraft (" + Clip(_title, 40) + ")";
                    if (_never.Text != nt) _never.Text = nt;
                    if (_never.Checked != never) _never.Checked = never;
                }));
            }
            catch { /* tray already gone */ }
        }

        public void Dispose()
        {
            var inv = _invoker;
            try
            {
                if (inv != null && inv.IsHandleCreated)
                    inv.Invoke((Action)(() =>
                    {
                        if (_icon != null) { _icon.Visible = false; _icon.Dispose(); _icon = null; }
                        _ctx?.ExitThread();
                    }));
            }
            catch { }
        }

        private static string Clip(string s, int max) => s.Length <= max ? s : s.Substring(0, max - 1) + "…";

        // ------------------------------------------------------------------ icon drawing
        // A rounded badge reading "EHS" in pixel letters: green with a full bar = sending, red with
        // a dark slash = switched off, blue with a full bar = sending from a standard reading or
        // draft profile (not verified), yellow = this aircraft can't be read (no usable profile),
        // grey with faint letters = standing by (not connected / sim or module not running).

        [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr h);

        private static readonly string[][] Glyphs =
        {
            new[] { "###", "#..", "##.", "#..", "###" },   // E
            new[] { "#.#", "#.#", "###", "#.#", "#.#" },   // H
            new[] { "###", "#..", "###", "..#", "###" },   // S
        };

        private static Icon MakeIcon(TrayState state)
        {
            int s = Math.Max(16, SystemInformation.SmallIconSize.Width);
            using (var bmp = new Bitmap(s, s))
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                Color fill = state == TrayState.Sending ? Color.FromArgb(22, 163, 74)
                           : state == TrayState.Off ? Color.FromArgb(220, 38, 38)
                           : state == TrayState.Unreadable ? Color.FromArgb(250, 204, 21)
                           : state == TrayState.SendingUnverified ? Color.FromArgb(37, 99, 235)
                           : Color.FromArgb(100, 116, 139);
                // yellow is too light for white letters
                Color ink = state == TrayState.Unreadable ? Color.FromArgb(30, 30, 30) : Color.White;
                float r = s * 0.22f, inset = 0.5f;
                using (var path = RoundedRect(inset, inset, s - 1 - inset, s - 1 - inset, r))
                using (var b = new SolidBrush(fill))
                using (var edge = new Pen(Color.FromArgb(160, 0, 0, 0), Math.Max(1f, s / 16f)))
                {
                    g.FillPath(b, path);
                    g.DrawPath(edge, path);
                }

                // "EHS" in a 3x5 pixel font, crisp at 16 px and scaled by whole pixels above that.
                g.SmoothingMode = SmoothingMode.None;
                int k = Math.Max(1, s / 16);
                int textW = 11 * k, textH = 5 * k;
                int ox = (s - textW) / 2, oy = (s - textH) / 2 - k;   // a little above centre: room for the bar
                int alpha = state == TrayState.Standby ? 170 : 255;
                using (var white = new SolidBrush(Color.FromArgb(alpha, ink)))
                {
                    for (int letter = 0; letter < 3; letter++)
                        for (int row = 0; row < 5; row++)
                            for (int col = 0; col < 3; col++)
                                if (Glyphs[letter][row][col] == '#')
                                    g.FillRectangle(white, ox + (letter * 4 + col) * k, oy + row * k, k, k);
                    // signal bar under the letters: full when sending, short otherwise
                    int barW = state == TrayState.Sending || state == TrayState.SendingUnverified ? textW : 3 * k;
                    g.FillRectangle(white, ox, oy + textH + k, barW, k);
                }
                if (state == TrayState.Off)
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var slash = new Pen(Color.FromArgb(230, 30, 0, 0), Math.Max(1.5f, s / 10f)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        g.DrawLine(slash, s * 0.15f, s * 0.85f, s * 0.85f, s * 0.15f);
                }

                var h = bmp.GetHicon();
                try { return (Icon)Icon.FromHandle(h).Clone(); }
                finally { DestroyIcon(h); }
            }
        }

        private static GraphicsPath RoundedRect(float x, float y, float x2, float y2, float r)
        {
            var p = new GraphicsPath();
            float d = r * 2;
            p.AddArc(x, y, d, d, 180, 90);
            p.AddArc(x2 - d, y, d, d, 270, 90);
            p.AddArc(x2 - d, y2 - d, d, d, 0, 90);
            p.AddArc(x, y2 - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }
}
