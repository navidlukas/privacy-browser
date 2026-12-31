using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace PrivacyBrowser
{
    enum Perm { Ask, Allow, Block }

    // Per-site choices. Kept in memory only: forgotten when the browser closes.
    class SitePrefs
    {
        public string Tracking;                   // null = browser default, else strict | normal | off
        public string ThirdParty;                 // null = browser default, else block | allow
        public string Fingerprint;                // null = browser default, else on | off
        public bool Popups;                       // default: blocked
        public HashSet<string> ExtOff = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // extensions off on this site (folder names)
        public Perm Media = Perm.Ask;             // camera + microphone
        public Perm Location = Perm.Ask;
        public Perm Notifications = Perm.Block;
    }

    // Small segmented switch: [ Ask | Allow | Block ]
    class Segmented : Control
    {
        readonly BrowserForm f;
        readonly string[] options;
        int selected, hover = -1;
        public event Action<int> Changed;

        public Segmented(BrowserForm form, string[] opts, int sel)
        {
            f = form;
            options = opts;
            selected = sel;
            TabStop = false;
            Size = new Size(opts.Length * f.D(58), f.D(28));
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        Rectangle Seg(int i)
        {
            int w = Width / options.Length;
            return new Rectangle(i * w, 0, i == options.Length - 1 ? Width - i * w : w, Height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = f.P;
            var g = e.Graphics;
            g.Clear(p.Menu);
            Ui.Fill(g, p.Strip, new Rectangle(0, 0, Width - 1, Height - 1), f.D(6));
            for (int i = 0; i < options.Length; i++)
            {
                var r = Seg(i);
                var inner = new Rectangle(r.X + f.D(2), r.Y + f.D(2), r.Width - f.D(4), r.Height - f.D(4));
                Color fg = p.Text;
                if (i == selected)
                {
                    Ui.Fill(g, p.Accent, inner, f.D(5));
                    fg = p.Dark ? Color.Black : Color.White;
                }
                else if (i == hover) Ui.Fill(g, p.Hover, inner, f.D(5));
                TextRenderer.DrawText(g, options[i], f.Font, r, fg, Ui.Center);
            }
        }

        int Hit(Point pt)
        {
            for (int i = 0; i < options.Length; i++) if (Seg(i).Contains(pt)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = Hit(e.Location);
            if (h != hover) { hover = h; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            int h = Hit(e.Location);
            if (e.Button != MouseButtons.Left || h < 0 || h == selected) return;
            selected = h;
            Invalidate();
            if (Changed != null) Changed(h);
        }
    }

    // Plain rounded text button.
    class TextButton : Control
    {
        readonly BrowserForm f;
        bool hover;
        public bool Primary;   // main action: filled, like Edge's "Done" / "Translate"

        public TextButton(BrowserForm form, string text)
        {
            f = form;
            Text = text;
            TabStop = false;
            AccessibleRole = AccessibleRole.PushButton;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = f.P;
            var g = e.Graphics;
            g.Clear(p.Menu);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var path = Ui.Rounded(new Rectangle(0, 0, Width - 1, Height - 1), f.D(6)))
            {
                Color back = Primary ? (hover ? Ui.Blend(p.Text, p.Menu, 0.15f) : p.Text) : hover ? p.Hover : p.Strip;
                using (var b = new SolidBrush(back)) g.FillPath(b, path);
                if (!Primary) using (var pen = new Pen(p.Border)) g.DrawPath(pen, path);
            }
            TextRenderer.DrawText(g, Text, f.Font, ClientRectangle, Primary ? p.Menu : p.Text, Ui.Center);
        }
    }

    // Panel opened from the lock / info icon in the address bar.
    class SiteInfoForm : Form
    {
        readonly BrowserForm f;
        readonly List<int> separators = new List<int>();
        int y;
        readonly int pad;
        int width;

        // extensionsOnly: the drop-down of the puzzle icon in the address bar (extensions on this site).
        public SiteInfoForm(BrowserForm form, string host, bool secure, SitePrefs prefs, Action clearCookies, bool extensionsOnly = false)
        {
            f = form;
            var p = f.P;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            KeyPreview = true;
            BackColor = p.Menu;
            ForeColor = p.Text;
            Font = f.Font;
            pad = f.D(16);
            width = f.D(380);
            y = f.D(12);
            bool web = host != null;
            if (extensionsOnly)
            {
                width = f.D(340);
                ExtensionSection(prefs, host);
                ClientSize = new Size(width, y + f.D(6));
                return;
            }

            Controls.Add(new Label
            {
                Text = web ? host : "Browser page",
                Font = Ui.UiFont(Program.Settings.TextPt, FontStyle.Bold),
                AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
                Location = new Point(pad, y), Size = new Size(width - pad * 2, f.D(26)), ForeColor = p.Text
            });
            y += f.D(28);

            InfoLine(secure ? Glyph.Lock : Glyph.Info,
                !web ? "This page belongs to the browser itself"
                     : secure ? "Connection is secure (HTTPS)" : "Connection is not secure");
            if (web)
            {
                var ipLabel = InfoLine(Glyph.Globe, "IP address: looking up...");
                var nameLabel = InfoLine("", "Reverse name: looking up...");
                nameLabel.ForeColor = p.Dim;
                LookUp(ipLabel, nameLabel, host);
            }
            y += f.D(8);

            if (web)
            {
                Separator();
                string[] ask = { "Ask", "Allow", "Block" };
                string[] levels = { null, "strict", "normal", "off" };
                RowWide("Tracking prevention for this site  (browser default: " + Settings.LevelName(Program.Settings.Tracking) + ")",
                    new[] { "Default", "Strict", "Normal", "Off" }, Math.Max(0, Array.IndexOf(levels, prefs.Tracking)),
                    i => { prefs.Tracking = levels[i]; Program.ApplySettingsAll(); });
                string[] cookie = { null, "allow", "block" };
                if (Program.PrivateMode)   // normal mode cannot block them, so no switch that does nothing
                Row("Third-party cookies", new[] { "Default", "Allow", "Block" }, Math.Max(0, Array.IndexOf(cookie, prefs.ThirdParty)),
                    i => { prefs.ThirdParty = cookie[i]; Program.ApplySettingsAll(); });
                string[] fp = { null, "on", "off" };
                Row("Fingerprinting protection", new[] { "Default", "On", "Off" }, Math.Max(0, Array.IndexOf(fp, prefs.Fingerprint)),
                    i => { prefs.Fingerprint = fp[i]; Program.ApplySettingsAll(); f.ReloadSite(host); });
                Row("Pop-ups", new[] { "Allow", "Block" }, prefs.Popups ? 0 : 1, i => prefs.Popups = i == 0);
                Row("Camera and microphone", ask, (int)prefs.Media, i => prefs.Media = (Perm)i);
                Row("Location", ask, (int)prefs.Location, i => prefs.Location = (Perm)i);
                Row("Notifications", ask, (int)prefs.Notifications, i => prefs.Notifications = (Perm)i);
                y += f.D(4);
                Separator();

                var btn = new TextButton(f, "Clear cookies for this site")
                {
                    Location = new Point(pad, y), Size = new Size(width - pad * 2, f.D(34))
                };
                btn.Click += (s, e) => { if (clearCookies != null) clearCookies(); Close(); };
                Controls.Add(btn);
                y += f.D(42);

                Controls.Add(new Label
                {
                    Text = "These choices are forgotten when the browser closes.",
                    AutoSize = false, TextAlign = ContentAlignment.MiddleLeft,
                    Location = new Point(pad, y), Size = new Size(width - pad * 2, f.D(22)), ForeColor = p.Dim
                });
                y += f.D(24);
            }

            ClientSize = new Size(width, y + f.D(10));
        }

        // Icon + one line of text. Returns the text label.
        Label InfoLine(string glyph, string text)
        {
            Controls.Add(new Label
            {
                Text = glyph, Font = Ui.GlyphSmall, AutoSize = false, TextAlign = ContentAlignment.MiddleLeft,
                Location = new Point(pad, y), Size = new Size(f.D(22), f.D(24)), ForeColor = f.P.Text
            });
            var label = new Label
            {
                Text = text, AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
                Location = new Point(pad + f.D(24), y), Size = new Size(width - pad * 2 - f.D(24), f.D(24)), ForeColor = f.P.Text
            };
            Controls.Add(label);
            y += f.D(26);
            return label;
        }

        // IP address (IPv4 first, at most two) and the server's reverse DNS name.
        static async void LookUp(Label ipLabel, Label nameLabel, string host)
        {
            string ipText = "not found", nameText = "none";
            try
            {
                // Through Secure DNS, like every other look-up.
                var list = await SecureDns.ResolveAll(host);
                if (list.Count > 0)
                {
                    ipText = string.Join(", ", list.GetRange(0, Math.Min(2, list.Count)));
                    if (!ipLabel.IsDisposed) ipLabel.Text = "IP address: " + ipText;
                    nameText = await SecureDns.Reverse(list[0]) ?? "none";
                }
            }
            catch { }
            if (!ipLabel.IsDisposed) ipLabel.Text = "IP address: " + ipText;
            if (!nameLabel.IsDisposed) nameLabel.Text = "Reverse name: " + nameText;
        }

        void Separator()
        {
            separators.Add(y);
            y += f.D(12);
        }

        // Label on its own line, switch across the full width below it.
        void RowWide(string label, string[] options, int selected, Action<int> onChange)
        {
            Controls.Add(new Label
            {
                Text = label, AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
                Location = new Point(pad, y), Size = new Size(width - pad * 2, f.D(22)), ForeColor = f.P.Text
            });
            y += f.D(24);
            var seg = new Segmented(f, options, selected) { Location = new Point(pad, y) };
            seg.Width = width - pad * 2;
            seg.Changed += onChange;
            Controls.Add(seg);
            y += seg.Height + f.D(12);
        }

        // Own section: one switch per extension, e.g. uBlock off on Gmail while Bitwarden stays on. False if none.
        bool ExtensionSection(SitePrefs prefs, string host)
        {
            var p = f.P;
            var exts = new List<Extensions.Info>();
            foreach (var ext in Extensions.Loaded.Values) if (ext.Enabled && ext.Error == null) exts.Add(ext);
            if (exts.Count > 0)
            {
                var note = new Label
                {
                    Text = "forgotten on exit", AutoSize = true, ForeColor = p.Dim
                };
                Controls.Add(note);
                note.Location = new Point(width - pad - note.PreferredWidth, y + (f.D(24) - note.PreferredHeight) / 2);
                Controls.Add(new Label
                {
                    Text = "Extensions on this site", Font = Ui.UiFont(Program.Settings.TextPt, FontStyle.Bold), AutoSize = false,
                    TextAlign = ContentAlignment.MiddleLeft, Location = new Point(pad, y), Size = new Size(note.Left - pad - f.D(8), f.D(24)), ForeColor = p.Text
                });
                y += f.D(26);
                Controls.Add(new Label
                {
                    Text = host, AutoSize = false, AutoEllipsis = true, ForeColor = p.Dim,
                    Location = new Point(pad, y), Size = new Size(width - pad * 2, f.D(22)), TextAlign = ContentAlignment.MiddleLeft
                });
                y += f.D(28);
                foreach (var ext in exts)
                {
                    string key = System.IO.Path.GetFileName(ext.Folder);
                    ExtRow(ext, prefs.ExtOff.Contains(key) ? 1 : 0, i =>
                    {
                        if (i == 1) prefs.ExtOff.Add(key); else prefs.ExtOff.Remove(key);
                        Program.ApplySettingsAll();
                    });
                }
                y += f.D(4);
            }
            return exts.Count > 0;
        }

        // Extension icon, name and its On / Off switch.
        void ExtRow(Extensions.Info ext, int selected, Action<int> onChange)
        {
            var seg = new Segmented(f, new[] { "On", "Off" }, selected);
            seg.Location = new Point(width - pad - seg.Width, y);
            seg.Changed += onChange;
            int s = f.D(18);
            if (ext.Icon != null)
                Controls.Add(new PictureBox
                {
                    Image = ext.Icon, SizeMode = PictureBoxSizeMode.Zoom, Location = new Point(pad, y + (seg.Height - s) / 2), Size = new Size(s, s)
                });
            Controls.Add(new Label
            {
                Text = ext.Name ?? System.IO.Path.GetFileName(ext.Folder), AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
                Location = new Point(pad + s + f.D(10), y), Size = new Size(seg.Left - pad - s - f.D(18), seg.Height), ForeColor = f.P.Text
            });
            Controls.Add(seg);
            y += seg.Height + f.D(8);
        }

        void Row(string label, string[] options, int selected, Action<int> onChange)
        {
            var seg = new Segmented(f, options, selected);
            seg.Location = new Point(width - pad - seg.Width, y);
            seg.Changed += onChange;
            Controls.Add(new Label
            {
                Text = label, AutoSize = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
                Location = new Point(pad, y), Size = new Size(seg.Left - pad - f.D(8), seg.Height), ForeColor = f.P.Text
            });
            Controls.Add(seg);
            y += seg.Height + f.D(8);
        }

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ClassStyle |= 0x20000; return cp; }   // drop shadow
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.SetDwm(Handle, 33, 2);   // Windows 11 rounded corners
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var pen = new Pen(f.P.Border))
            {
                e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                foreach (int sy in separators) e.Graphics.DrawLine(pen, pad, sy, Width - pad, sy);
            }
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            Close();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape) Close();
        }
    }
}
