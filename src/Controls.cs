using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace PrivacyBrowser
{
    // All Windows API calls in one place.
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct NCCALCSIZE_PARAMS { public RECT R0, R1, R2; public IntPtr Pos; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO { public int Size; public RECT Monitor, Work; public int Flags; }

        [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        // ---- Child processes that close together with the browser (Windows job object) ----
        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION Basic;
            public ulong IoReadOps, IoWriteOps, IoOtherOps, IoReadBytes, IoWriteBytes, IoOtherBytes;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll")] static extern IntPtr CreateJobObject(IntPtr attributes, string name);
        [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int size);
        [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        static IntPtr job;

        public static void KillWithBrowser(System.Diagnostics.Process p)
        {
            try
            {
                if (job == IntPtr.Zero)
                {
                    job = CreateJobObject(IntPtr.Zero, null);
                    var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                    info.Basic.LimitFlags = 0x2000;   // kill all processes when the browser's handle closes
                    SetInformationJobObject(job, 9, ref info, Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION)));
                }
                AssignProcessToJobObject(job, p.Handle);
            }
            catch { }
        }

        [DllImport("user32.dll")] public static extern IntPtr MonitorFromRect(ref RECT rc, int flags);
        [DllImport("user32.dll")] public static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
        [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int processId);

        public static void SetDwm(IntPtr hwnd, int attr, int value)
        {
            try { DwmSetWindowAttribute(hwnd, attr, ref value, 4); } catch { }
        }

        // Screen point packed into a mouse message's lParam.
        public static Point PointFromLParam(IntPtr lParam)
        {
            int lp = unchecked((int)(long)lParam);
            return new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF));
        }
    }

    static class Glyph
    {
        // Segoe MDL2 Assets (built into Windows 10/11)
        public const string Back = "", Forward = "", Refresh = "", Stop = "",
            More = "", Add = "", Close = "", Lock = "",
            Info = "", Globe = "", Check = "",
            Translate = "\uF2B7", Puzzle = "\uEA86", View = "\uE890", Hide = "\uED1A", Settings = "\uE713", Minimize = "\uE921", Maximize = "\uE922", Restore = "\uE923", WinClose = "\uE8BB";
    }

    static class Ui
    {
        // Edge's interface font: Segoe UI Variable on Windows 11, Segoe UI on Windows 10.
        static readonly string uiFamily = Installed("Segoe UI Variable Text") ? "Segoe UI Variable Text" : "Segoe UI";

        static bool Installed(string family)
        {
            using (var f = new Font(family, 9f)) return f.Name == family;   // Windows substitutes missing fonts
        }

        public static Font UiFont(float size, FontStyle style = FontStyle.Regular)
        {
            return new Font(uiFamily, size, style);
        }

        // Icon fonts grow and shrink with the interface text size.
        public static Font GlyphFont, GlyphSmall, GlyphTiny;
        static float glyphScale;

        public static void ScaleGlyphs(float scale)
        {
            if (scale == glyphScale) return;
            glyphScale = scale;
            GlyphFont = new Font("Segoe MDL2 Assets", 10f * scale);
            GlyphSmall = new Font("Segoe MDL2 Assets", 9f * scale);
            GlyphTiny = new Font("Segoe MDL2 Assets", 7f * scale);
        }
        public const TextFormatFlags Center = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                                              TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;

        public static GraphicsPath Rounded(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d <= 0) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // Orange flame icon for the "clear everything and restart" button.
        public static void DrawFire(Graphics g, Rectangle r, float s)
        {
            float w = 16 * s, x0 = r.X + (r.Width - w) / 2f, y0 = r.Y + (r.Height - w) / 2f;
            Func<float, float, PointF> P = (x, y) => new PointF(x0 + x * s, y0 + y * s);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = new GraphicsPath())
            {
                path.AddBezier(P(8, 0.5f), P(11, 3.5f), P(13.5f, 6), P(13.5f, 10));
                path.AddBezier(P(13.5f, 10), P(13.5f, 13.3f), P(11, 15.5f), P(8, 15.5f));
                path.AddBezier(P(8, 15.5f), P(5, 15.5f), P(2.5f, 13.3f), P(2.5f, 10));
                path.AddBezier(P(2.5f, 10), P(2.5f, 7.5f), P(3.8f, 5.8f), P(5, 4.8f));
                path.AddBezier(P(5, 4.8f), P(5.1f, 6.6f), P(6.2f, 7.6f), P(7.2f, 7.2f));
                path.AddBezier(P(7.2f, 7.2f), P(8.4f, 5.6f), P(8.6f, 3), P(8, 0.5f));
                path.CloseFigure();
                using (var b = new SolidBrush(Color.FromArgb(247, 99, 12))) g.FillPath(b, path);
            }
            using (var path = new GraphicsPath())
            {
                path.AddBezier(P(8, 8.5f), P(9.8f, 10), P(10.6f, 11), P(10.6f, 12.4f));
                path.AddBezier(P(10.6f, 12.4f), P(10.6f, 13.8f), P(9.4f, 14.6f), P(8, 14.6f));
                path.AddBezier(P(8, 14.6f), P(6.6f, 14.6f), P(5.4f, 13.8f), P(5.4f, 12.4f));
                path.AddBezier(P(5.4f, 12.4f), P(5.4f, 11), P(6.2f, 10), P(8, 8.5f));
                path.CloseFigure();
                using (var b = new SolidBrush(Color.FromArgb(255, 185, 0))) g.FillPath(b, path);
            }
        }

        public static Color Blend(Color a, Color b, float t)
        {
            return Color.FromArgb(255, (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        // Active tab: rounded top corners plus outward curves at the bottom.
        public static GraphicsPath ActiveTab(Rectangle r, int radius)
        {
            var p = new GraphicsPath();
            int d = radius * 2, bottom = r.Bottom;
            p.AddArc(r.X - d, bottom - d, d, d, 90, -90);
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right, bottom - d, d, d, 180, -90);
            p.CloseFigure();
            return p;
        }

        // Fills a rounded rectangle.
        public static void Fill(Graphics g, Color c, Rectangle r, int radius)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(c))
            using (var path = Rounded(r, radius))
                g.FillPath(b, path);
        }
    }

    class Palette
    {
        public bool Dark;
        public Color Strip, Toolbar, Hover, Pressed, Text, Dim, Disabled, Address, Border, Accent, Content, Menu;

        public static Palette Get(bool dark)
        {
            if (dark)
                return new Palette
                {
                    Dark = true, Strip = C(0x1C1C1C), Toolbar = C(0x2E2E2E), Hover = C(0x3D3D3D), Pressed = C(0x4A4A4A),
                    Text = C(0xF0F0F0), Dim = C(0xB0B0B0), Disabled = C(0x707070), Address = C(0x1F1F1F),
                    Border = C(0x4A4A4A), Accent = C(0x4CC2FF), Content = C(0x202020), Menu = C(0x2B2B2B)
                };
            return new Palette
            {
                Strip = C(0xE8E8E8), Toolbar = C(0xF9F9F9), Hover = C(0xE0E0E0), Pressed = C(0xD0D0D0),
                Text = C(0x1F1F1F), Dim = C(0x5F5F5F), Disabled = C(0xA0A0A0), Address = C(0xFFFFFF),
                Border = C(0xD1D1D1), Accent = C(0x0F6CBD), Content = C(0xFFFFFF), Menu = C(0xF9F9F9)
            };
        }

        public static bool IsDark(string mode)
        {
            if (mode == "dark") return true;
            if (mode == "light") return false;
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k == null ? null : k.GetValue("AppsUseLightTheme");
                    if (v is int) return (int)v == 0;
                }
            }
            catch { }
            return false;
        }

        static Color C(int rgb)
        {
            return Color.FromArgb(255, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);
        }
    }

    // Flat toolbar button that draws one icon glyph.
    class GlyphButton : Control
    {
        readonly BrowserForm f;
        bool hover, down;
        public Action<Graphics, Rectangle> CustomIcon;

        public GlyphButton(BrowserForm form, string glyph)
        {
            f = form;
            Text = glyph;
            TabStop = false;
            AccessibleRole = AccessibleRole.PushButton;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left) { down = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = f.P;
            var g = e.Graphics;
            g.Clear(p.Toolbar);
            if (Enabled && (hover || down))
                Ui.Fill(g, down ? p.Pressed : p.Hover, new Rectangle(0, 0, Width - 1, Height - 1), f.D(4));
            if (CustomIcon != null) CustomIcon(g, ClientRectangle);
            else TextRenderer.DrawText(g, Text, Ui.GlyphFont, ClientRectangle, Enabled ? p.Text : p.Disabled, Ui.Center);
        }
    }

    // Rounded address field with a lock / info icon.
    class AddressBox : Panel
    {
        readonly BrowserForm f;
        public readonly TextBox Box;
        public bool Secure;
        public int TranslateIcon;   // 0 hidden, 1 page can be translated, 2 page is translated
        public string StoreLabel;   // "Add to Privacy Browser" on an extension's store page, else null
        public bool ShowExt;        // puzzle icon right of the lock: extensions on this site
        bool hoverExt;
        bool selectOnUp, hoverIcon, hoverTranslate, hoverStore;

        public AddressBox(BrowserForm form)
        {
            f = form;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Box = new TextBox { BorderStyle = BorderStyle.None };
            Box.AccessibleName = "Address and search bar";
            Controls.Add(Box);
            Box.Enter += (s, e) => { selectOnUp = true; Invalidate(); };
            Box.Leave += (s, e) => { Invalidate(); f.UpdateAddress(true); };
            Box.MouseUp += (s, e) => { if (selectOnUp && Box.SelectionLength == 0) Box.SelectAll(); selectOnUp = false; };
            Resize += (s, e) => LayoutBox();
            MouseDown += (s, e) =>
            {
                if (IconRect.Contains(e.Location)) f.ShowSiteInfo();
                else if (ShowExt && ExtRect.Contains(e.Location)) f.ShowSiteExtensions();
                else if (TranslateIcon != 0 && TranslateRect.Contains(e.Location)) f.ShowTranslate();
                else if (StoreLabel != null && StoreRect.Contains(e.Location)) f.AddFromStorePage();
                else Box.Focus();
            };
            MouseMove += (s, e) =>
            {
                bool x = ShowExt && ExtRect.Contains(e.Location);
                if (x != hoverExt) { hoverExt = x; Invalidate(); f.SetTip(this, x ? "Extensions on this site" : "View site information"); }
                bool h = IconRect.Contains(e.Location), t = TranslateIcon != 0 && TranslateRect.Contains(e.Location),
                     st = StoreLabel != null && StoreRect.Contains(e.Location);
                if (h != hoverIcon || t != hoverTranslate || st != hoverStore)
                {
                    hoverIcon = h; hoverTranslate = t; hoverStore = st; Invalidate();
                    Cursor = st ? Cursors.Hand : Cursors.Default;
                    f.SetTip(this, t ? (TranslateIcon == 2 ? "Translated page" : "Translate page") : x ? "Extensions on this site" : "View site information");
                }
            };
            MouseLeave += (s, e) => { if (hoverIcon || hoverTranslate || hoverStore || hoverExt) { hoverIcon = hoverTranslate = hoverStore = hoverExt = false; Invalidate(); } };
            f.SetTip(this, "View site information");
        }

        Rectangle IconRect { get { int s = Height - f.D(6); return new Rectangle(f.D(4), f.D(3), s, s); } }
        public Rectangle ExtRect { get { var r = IconRect; return new Rectangle(r.Right + f.D(2), r.Y, r.Width, r.Height); } }

        public void SetExt(bool show)
        {
            if (show == ShowExt) return;
            ShowExt = show;
            LayoutBox();
            Invalidate();
        }
        public Rectangle TranslateRect { get { int s = Height - f.D(6); return new Rectangle(Width - s - f.D(4), f.D(3), s, s); } }

        // The store pill sits left of the translate icon (or at the right end).
        public Rectangle StoreRect
        {
            get
            {
                if (StoreLabel == null) return Rectangle.Empty;
                int w = TextRenderer.MeasureText(StoreLabel, f.Font).Width + f.D(36), h = Height - f.D(8);
                int right = TranslateIcon != 0 ? TranslateRect.Left - f.D(4) : Width - f.D(5);
                return new Rectangle(right - w, f.D(4), w, h);
            }
        }

        public void SetStore(string label)
        {
            if (label == StoreLabel) return;
            StoreLabel = label;
            LayoutBox();
            Invalidate();
        }

        public void SetTranslate(int state)
        {
            if (state == TranslateIcon) return;
            TranslateIcon = state;
            LayoutBox();
            Invalidate();
        }

        public void LayoutBox()
        {
            int left = ShowExt ? ExtRect.Right + f.D(6) : f.D(36);
            Box.Location = new Point(left, (Height - Box.Height) / 2);
            int right = StoreLabel != null ? StoreRect.Left - f.D(6) : TranslateIcon != 0 ? TranslateRect.Left - f.D(4) : Width - f.D(14);
            Box.Width = Math.Max(10, right - left);
        }

        public void ApplyTheme()
        {
            Box.Font = f.Font;
            LayoutBox();
            Box.BackColor = f.P.Address;
            Box.ForeColor = f.P.Text;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = f.P;
            var g = e.Graphics;
            g.Clear(p.Toolbar);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Ui.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Height / 2))
            {
                using (var b = new SolidBrush(p.Address)) g.FillPath(b, path);
                using (var pen = new Pen(Box.Focused ? p.Accent : p.Border)) g.DrawPath(pen, path);
            }
            var ir = IconRect;
            if (hoverIcon)
                using (var b = new SolidBrush(p.Hover)) g.FillEllipse(b, ir);
            TextRenderer.DrawText(g, Secure ? Glyph.Lock : Glyph.Info, Ui.GlyphSmall, ir, Secure ? p.Text : p.Dim, Ui.Center);
            if (ShowExt)
            {
                var er = ExtRect;
                if (hoverExt) using (var b = new SolidBrush(p.Hover)) g.FillEllipse(b, er);
                TextRenderer.DrawText(g, Glyph.Puzzle, Ui.GlyphSmall, er, p.Text, Ui.Center);
            }
            if (TranslateIcon != 0)
            {
                var tr = TranslateRect;
                if (hoverTranslate) using (var b = new SolidBrush(p.Hover)) g.FillEllipse(b, tr);
                TextRenderer.DrawText(g, Glyph.Translate, Ui.GlyphSmall, tr, TranslateIcon == 2 ? p.Accent : p.Text, Ui.Center);
            }
            if (StoreLabel != null)
            {
                var sr = StoreRect;
                bool add = StoreLabel.StartsWith("Add to");
                Color back = add ? (hoverStore ? Ui.Blend(p.Accent, p.Address, 0.2f) : p.Accent) : p.Strip;
                Color fore = add ? (p.Dark ? Color.Black : Color.White) : p.Dim;
                using (var path = Ui.Rounded(sr, sr.Height / 2)) using (var b = new SolidBrush(back)) g.FillPath(b, path);
                var gr = new Rectangle(sr.X + f.D(8), sr.Y, f.D(16), sr.Height);
                TextRenderer.DrawText(g, add ? Glyph.Add : Glyph.Check, Ui.GlyphSmall, gr, fore, Ui.Center);
                TextRenderer.DrawText(g, StoreLabel, f.Font, new Rectangle(gr.Right + f.D(4), sr.Y, sr.Right - gr.Right - f.D(8), sr.Height), fore,
                                      TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
            }
        }
    }

    // Edge-style top row: tabs + window buttons, drawn by hand (replaces the Windows title bar).
    class TabStrip : Control
    {
        readonly BrowserForm f;
        readonly Timer spin = new Timer { Interval = 33 };   // loading spinner
        int hover = -1, hoverWin = -1, pressWin = -1, drag = -1, angle;
        bool hoverClose, hoverPlus;
        Point downAt;

        public TabStrip(BrowserForm form)
        {
            f = form;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            spin.Tick += (s, e) =>
            {
                angle = (angle + 12) % 360;
                if (!f.Tabs.Exists(t => t.Loading)) spin.Stop();
                Invalidate();
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) spin.Dispose();
            base.Dispose(disposing);
        }

        int Pad { get { return f.D(4); } }
        int BtnW { get { return f.D(46); } }

        int TabWidth
        {
            get
            {
                int n = Math.Max(1, f.Tabs.Count);
                int avail = Width - Pad - f.D(40) - BtnW * 3 - f.D(48);
                return Math.Max(f.D(48), Math.Min(f.D(240), avail / n));
            }
        }

        Rectangle TabRect(int i) { int w = TabWidth; return new Rectangle(Pad + i * w, 0, w, Height); }
        Rectangle CloseRect(Rectangle r) { int s = f.D(20); return new Rectangle(r.Right - s - f.D(8), r.Top + (r.Height - s) / 2, s, s); }
        Rectangle PlusRect { get { int s = f.D(30); return new Rectangle(Pad + f.Tabs.Count * TabWidth + f.D(4), (Height - s) / 2, s, s); } }
        Rectangle WinBtn(int i) { return new Rectangle(Width - BtnW * (3 - i), 0, BtnW, Height); }   // 0 min, 1 max, 2 close
        bool HasClose(int i) { return TabWidth >= f.D(90) || f.Tabs[i] == f.Active; }

        int HitTab(Point pt)
        {
            for (int i = 0; i < f.Tabs.Count; i++) if (TabRect(i).Contains(pt)) return i;
            return -1;
        }

        int HitWin(Point pt)
        {
            for (int i = 0; i < 3; i++) if (WinBtn(i).Contains(pt)) return i;
            return -1;
        }

        // Empty space and the top edge are handed to the window: drag, double-click, snap, resize.
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x84) // WM_NCHITTEST
            {
                var pt = PointToClient(Native.PointFromLParam(m.LParam));
                bool edge = f.WindowState != FormWindowState.Maximized && pt.Y < f.D(5);
                bool empty = HitTab(pt) < 0 && !PlusRect.Contains(pt) && HitWin(pt) < 0;
                if (edge || empty) { m.Result = (IntPtr)(-1); return; }   // HTTRANSPARENT
            }
            base.WndProc(ref m);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var p = f.P;
            g.Clear(p.Strip);
            g.SmoothingMode = SmoothingMode.AntiAlias;

            for (int i = 0; i < f.Tabs.Count; i++)
            {
                var t = f.Tabs[i];
                var r = TabRect(i);
                bool active = t == f.Active;

                if (active)
                {
                    // Edge style: rounded top, curved "flares" joining the toolbar below
                    using (var b = new SolidBrush(p.Toolbar))
                    using (var path = Ui.ActiveTab(r, f.D(8)))
                        g.FillPath(b, path);
                }
                else if (i == hover)
                {
                    // Edge style: soft, fully rounded pill floating inside the tab
                    Ui.Fill(g, Ui.Blend(p.Strip, p.Toolbar, 0.65f),
                        new Rectangle(r.X + f.D(4), r.Y + f.D(5), r.Width - f.D(8), r.Height - f.D(9)), f.D(8));
                }
                else if (i + 1 < f.Tabs.Count && f.Tabs[i + 1] != f.Active && i + 1 != hover)
                {
                    using (var pen = new Pen(p.Border))
                        g.DrawLine(pen, r.Right, r.Top + f.D(11), r.Right, r.Bottom - f.D(11));
                }

                int isz = f.D(16);
                var ir = new Rectangle(r.X + f.D(12), r.Y + (r.Height - isz) / 2, isz, isz);
                if (t.Loading)
                {
                    // Edge-style spinning ring
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var pen = new Pen(p.Accent, f.D(2)))
                        g.DrawArc(pen, Rectangle.Inflate(ir, -f.D(1), -f.D(1)), angle, 270);
                    if (!spin.Enabled) spin.Start();
                }
                else if (t.Icon != null) g.DrawImage(t.Icon, ir);
                else TextRenderer.DrawText(g, Glyph.Globe, Ui.GlyphSmall, ir, p.Dim, Ui.Center);

                bool close = HasClose(i);
                int right = close ? CloseRect(r).Left - f.D(2) : r.Right - f.D(8);
                var tr = new Rectangle(ir.Right + f.D(8), r.Y, Math.Max(0, right - ir.Right - f.D(8)), r.Height);
                TextRenderer.DrawText(g, t.Title, f.Font, tr, p.Text,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                // Edge fades long titles out instead of showing "..."
                int fade = f.D(24);
                if (tr.Width > fade && TextRenderer.MeasureText(t.Title, f.Font).Width > tr.Width)
                {
                    Color bg = active ? p.Toolbar : i == hover ? Ui.Blend(p.Strip, p.Toolbar, 0.65f) : p.Strip;
                    var fr = new Rectangle(tr.Right - fade, tr.Y + f.D(5), fade, tr.Height - f.D(10));
                    using (var lg = new LinearGradientBrush(new Rectangle(fr.X - 1, fr.Y, fr.Width + 2, fr.Height),
                               Color.FromArgb(0, bg), bg, LinearGradientMode.Horizontal))
                        g.FillRectangle(lg, fr);
                }

                if (close)
                {
                    var cr = CloseRect(r);
                    if (i == hover && hoverClose) Ui.Fill(g, active ? p.Hover : p.Pressed, cr, f.D(4));
                    TextRenderer.DrawText(g, Glyph.Close, Ui.GlyphTiny, cr, p.Text, Ui.Center);
                }
            }

            var pr = PlusRect;
            if (hoverPlus) Ui.Fill(g, p.Hover, pr, f.D(4));
            TextRenderer.DrawText(g, Glyph.Add, Ui.GlyphSmall, pr, p.Text, Ui.Center);

            // Minimize / maximize / close
            g.SmoothingMode = SmoothingMode.None;
            string[] glyphs = { Glyph.Minimize, f.WindowState == FormWindowState.Maximized ? Glyph.Restore : Glyph.Maximize, Glyph.WinClose };
            for (int i = 0; i < 3; i++)
            {
                var r = WinBtn(i);
                Color fg = p.Text;
                if (i == hoverWin)
                {
                    Color bg = i == 2 ? Color.FromArgb(196, 43, 28) : (pressWin == i ? p.Pressed : p.Hover);
                    using (var b = new SolidBrush(bg)) g.FillRectangle(b, r);
                    if (i == 2) fg = Color.White;
                }
                TextRenderer.DrawText(g, glyphs[i], Ui.GlyphTiny, r, fg, Ui.Center);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            // Drag a tab sideways to move it.
            if (drag >= 0 && e.Button == MouseButtons.Left && Math.Abs(e.X - downAt.X) > f.D(6))
            {
                int to = Math.Max(0, Math.Min(f.Tabs.Count - 1, (e.X - Pad) / TabWidth));
                if (to != drag && drag < f.Tabs.Count)
                {
                    var t = f.Tabs[drag];
                    f.Tabs.RemoveAt(drag);
                    f.Tabs.Insert(to, t);
                    drag = to;
                    Invalidate();
                }
            }
            int h = HitTab(e.Location);
            bool hc = h >= 0 && HasClose(h) && CloseRect(TabRect(h)).Contains(e.Location);
            bool hp = PlusRect.Contains(e.Location);
            int hw = HitWin(e.Location);
            if (h != hover || hc != hoverClose || hp != hoverPlus || hw != hoverWin)
            {
                hover = h; hoverClose = hc; hoverPlus = hp; hoverWin = hw;
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            hover = hoverWin = pressWin = -1; hoverClose = hoverPlus = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            int h = HitTab(e.Location);
            if (e.Button == MouseButtons.Left)
            {
                int w = HitWin(e.Location);
                if (w >= 0) { pressWin = w; Invalidate(); return; }
                if (PlusRect.Contains(e.Location)) { f.NewTab(); return; }
                if (h < 0) return;
                var t = f.Tabs[h];
                if (HasClose(h) && CloseRect(TabRect(h)).Contains(e.Location)) f.CloseTab(t);
                else { f.SelectTab(t); f.FocusPage(); drag = h; downAt = e.Location; }
                hover = -1;
                Invalidate();
            }
            else if (e.Button == MouseButtons.Middle && h >= 0)
            {
                f.CloseTab(f.Tabs[h]);
                hover = -1;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            drag = -1;
            int w = pressWin;
            pressWin = -1;
            if (e.Button != MouseButtons.Left || w < 0 || HitWin(e.Location) != w) { Invalidate(); return; }
            hoverWin = -1;
            Invalidate();
            if (w == 0) f.WindowState = FormWindowState.Minimized;
            else if (w == 1) f.WindowState = f.WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
            else f.Close();
        }
    }

    // Menu colours for light / dark.
    class MenuRenderer : ToolStripProfessionalRenderer
    {
        readonly Palette p;

        public MenuRenderer(Palette p) : base(new MenuColors(p))
        {
            this.p = p;
            RoundedEdges = false;
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = p.Text;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? p.Text : p.Disabled;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            TextRenderer.DrawText(e.Graphics, Glyph.Check, Ui.GlyphSmall, e.ImageRectangle, p.Text, Ui.Center);
        }
    }

    class MenuColors : ProfessionalColorTable
    {
        readonly Palette p;
        public MenuColors(Palette p) { this.p = p; UseSystemColors = false; }

        public override Color ToolStripDropDownBackground { get { return p.Menu; } }
        public override Color ImageMarginGradientBegin { get { return p.Menu; } }
        public override Color ImageMarginGradientMiddle { get { return p.Menu; } }
        public override Color ImageMarginGradientEnd { get { return p.Menu; } }
        public override Color MenuBorder { get { return p.Border; } }
        public override Color MenuItemBorder { get { return p.Hover; } }
        public override Color MenuItemSelected { get { return p.Hover; } }
        public override Color MenuItemSelectedGradientBegin { get { return p.Hover; } }
        public override Color MenuItemSelectedGradientEnd { get { return p.Hover; } }
        public override Color MenuItemPressedGradientBegin { get { return p.Hover; } }
        public override Color MenuItemPressedGradientMiddle { get { return p.Hover; } }
        public override Color MenuItemPressedGradientEnd { get { return p.Hover; } }
        public override Color SeparatorDark { get { return p.Border; } }
        public override Color SeparatorLight { get { return p.Menu; } }
        public override Color CheckBackground { get { return p.Menu; } }
        public override Color CheckSelectedBackground { get { return p.Hover; } }
        public override Color CheckPressedBackground { get { return p.Hover; } }
    }
}
