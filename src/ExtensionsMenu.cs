using System;
using System.Drawing;
using System.Windows.Forms;

namespace PrivacyBrowser
{
    // Edge-style extensions menu (puzzle button): each extension with its icon and an eye switch
    // that shows or hides it on the toolbar, then "Manage extensions" and "Get extensions".
    class ExtensionsMenu : Form
    {
        readonly BrowserForm f;
        readonly int pad, width;
        int y;

        public ExtensionsMenu(BrowserForm form)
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
            pad = f.D(8);
            width = f.D(320);
            y = f.D(10);

            Controls.Add(new Label
            {
                Text = "Extensions", Font = Ui.UiFont(Program.Settings.TextPt + 1, FontStyle.Bold), AutoSize = false,
                TextAlign = ContentAlignment.MiddleLeft, Location = new Point(pad + f.D(8), y), Size = new Size(width - pad * 2, f.D(28))
            });
            y += f.D(34);

            int count = 0;
            foreach (var info in Extensions.Loaded.Values) { Row(info); count++; }
            if (count == 0)
            {
                Controls.Add(new Label
                {
                    Text = "No extensions yet. Open an extension's page in the Chrome Web Store or Edge Add-ons and click \"Add to Privacy Browser\" in the address bar.",
                    AutoSize = false, Location = new Point(pad + f.D(8), y), Size = new Size(width - pad * 2 - f.D(16), f.D(66)), ForeColor = p.Dim
                });
                y += f.D(70);
            }
            separator = y + f.D(4);
            y += f.D(10);
            Link(Glyph.Settings, "Manage extensions", () => f.ShowManageExtensions());
            Link(Glyph.Globe, "Get extensions (Chrome Web Store)", () => f.OpenUrlInNewTab("https://chromewebstore.google.com/category/extensions"));
            Link(Glyph.Globe, "Get extensions (Microsoft Edge Add-ons)", () => f.OpenUrlInNewTab("https://microsoftedge.microsoft.com/addons/Microsoft-Edge-Extensions-Home"));
            ClientSize = new Size(width, y + f.D(8));
        }

        int separator;

        // Icon, name (opens its panel) and the eye switch.
        void Row(Extensions.Info info)
        {
            var p = f.P;
            int h = f.D(36);
            bool ok = info.Error == null && info.Id != null;
            string note = info.Error != null ? "  (not loaded)" : !info.Enabled ? "  (off)" : "";
            var name = new RowButton(f, info.Icon, (info.Name ?? System.IO.Path.GetFileName(info.Folder)) + note, ok && info.Enabled)
            {
                Location = new Point(pad, y), Size = new Size(width - pad * 2 - f.D(40), h)
            };
            name.Click += (s, e) =>
            {
                Close();
                if (ok && info.Enabled) f.BeginInvoke((Action)(() => f.OpenExtension(info, null)));   // after the menu is gone
            };
            Controls.Add(name);
            var eye = new RowButton(f, null, info.Pinned ? Glyph.View : Glyph.Hide, ok, true)
            {
                Location = new Point(width - pad - f.D(38), y), Size = new Size(f.D(38), h),
                AccessibleName = info.Pinned ? "Hide from toolbar" : "Show in toolbar"
            };
            f.SetTip(eye, info.Pinned ? "Hide from toolbar" : "Show in toolbar");
            eye.Click += (s, e) => { Extensions.SetPinned(info.Folder, !info.Pinned); Close(); };
            Controls.Add(eye);
            y += h + f.D(2);
        }

        void Link(string glyph, string text, Action click)
        {
            var b = new RowButton(f, null, text, true) { Location = new Point(pad, y), Size = new Size(width - pad * 2, f.D(34)), Glyph = glyph };
            b.Click += (s, e) => { Close(); click(); };
            Controls.Add(b);
            y += f.D(36);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (var pen = new Pen(f.P.Border))
            {
                e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                e.Graphics.DrawLine(pen, pad, separator, Width - pad, separator);
            }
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

        protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); Close(); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape) Close();
        }

        // A flat row: optional icon (image or glyph), text, hover highlight.
        class RowButton : Control
        {
            readonly BrowserForm f;
            readonly Image icon;
            readonly bool active, glyphOnly;
            bool hover;
            public string Glyph;

            public RowButton(BrowserForm form, Image icon, string text, bool active, bool glyphOnly = false)
            {
                f = form;
                this.icon = icon;
                this.active = active;
                this.glyphOnly = glyphOnly;
                Text = text;
                TabStop = false;
                AccessibleRole = AccessibleRole.PushButton;
                Cursor = active ? Cursors.Hand : Cursors.Default;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            }

            protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

            protected override void OnPaint(PaintEventArgs e)
            {
                var p = f.P;
                var g = e.Graphics;
                g.Clear(p.Menu);
                if (hover && active) Ui.Fill(g, p.Hover, new Rectangle(0, 0, Width - 1, Height - 1), f.D(4));
                Color fg = active ? p.Text : p.Disabled;
                if (glyphOnly) { TextRenderer.DrawText(g, Text, Ui.GlyphSmall, ClientRectangle, fg, Ui.Center); return; }
                int x = f.D(8), s = f.D(18);
                if (icon != null)
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(icon, new Rectangle(x, (Height - s) / 2, s, s));
                }
                else if (Glyph != null) TextRenderer.DrawText(g, Glyph, Ui.GlyphSmall, new Rectangle(x, 0, s, Height), fg, Ui.Center);
                var r = new Rectangle(x + s + f.D(10), 0, Width - x - s - f.D(14), Height);
                TextRenderer.DrawText(g, Text, f.Font, r, fg, TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            }
        }
    }
}
