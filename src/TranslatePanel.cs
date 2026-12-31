using System;
using System.Drawing;
using System.Windows.Forms;

namespace PrivacyBrowser
{
    // Edge-style translate panel, opened from the translate icon in the address bar:
    // "Translate page?" (from, to, Translate / Not now) or "Translated page" (to, Done / Show original).
    class TranslatePanel : Form
    {
        readonly BrowserForm f;
        readonly int pad, width;
        int y;

        // translate(from or null = detect, to); original() switches back.
        public TranslatePanel(BrowserForm form, bool translated, string pageLang, Action<string, string> translate, Action original)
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
            width = f.D(320);
            y = f.D(14);

            Controls.Add(new Label
            {
                Text = translated ? "Translated page" : "Translate page?",
                Font = Ui.UiFont(Program.Settings.TextPt + 1, FontStyle.Regular),
                AutoSize = false, TextAlign = ContentAlignment.MiddleLeft,
                Location = new Point(pad, y), Size = new Size(width - pad * 2 - f.D(30), f.D(28)), ForeColor = p.Text
            });
            var close = new Label
            {
                Text = Glyph.Close, Font = Ui.GlyphSmall, TextAlign = ContentAlignment.MiddleCenter, Cursor = Cursors.Hand,
                Location = new Point(width - pad - f.D(26), y + f.D(1)), Size = new Size(f.D(26), f.D(26)), ForeColor = p.Text
            };
            close.MouseEnter += (s, e) => close.BackColor = p.Hover;
            close.MouseLeave += (s, e) => close.BackColor = p.Menu;
            close.Click += (s, e) => Close();
            Controls.Add(close);
            y += f.D(38);

            ComboBox fromBox = null;
            if (!translated)
            {
                Caption("Translate from");
                fromBox = Combo(true, pageLang);
            }
            Caption("Translate to");
            var toBox = Combo(false, Program.Settings.TranslateTo);
            y += f.D(4);

            var always = new CheckBox
            {
                AutoSize = false, Location = new Point(pad, y), Size = new Size(width - pad * 2, f.D(28)),
                FlatStyle = FlatStyle.Flat, ForeColor = p.Text, BackColor = p.Menu
            };
            always.FlatAppearance.BorderColor = p.Dim;
            always.FlatAppearance.CheckedBackColor = p.Menu;
            Controls.Add(always);
            y += f.D(40);
            Func<string> from = () => fromBox != null ? Code(fromBox) : pageLang;
            Action updateAlways = () =>
            {
                string lang = from();
                always.Visible = lang != null;
                always.Text = "Always translate pages from " + Translator.Name(lang);
                always.Checked = lang != null && Translator.AlwaysFrom.Contains(lang);
            };
            updateAlways();
            if (fromBox != null) fromBox.SelectedIndexChanged += (s, e) => updateAlways();
            always.CheckedChanged += (s, e) =>
            {
                string lang = from();
                if (lang == null) return;
                if (always.Checked) Translator.AlwaysFrom.Add(lang); else Translator.AlwaysFrom.Remove(lang);
                Program.Settings.Save();
            };

            // The chosen "to" language is remembered (settings.ini) for next time.
            Action saveTo = () => { if (Program.Settings.Set("translateto", Code(toBox))) Program.Settings.Save(); };

            var main = new TextButton(f, translated ? "Done" : "Translate") { Primary = true };
            var second = new TextButton(f, translated ? "Show original" : "Not now");
            int bh = f.D(32);
            second.Size = new Size(TextRenderer.MeasureText(second.Text, Font).Width + f.D(28), bh);
            main.Size = new Size(Math.Max(f.D(72), TextRenderer.MeasureText(main.Text, Font).Width + f.D(28)), bh);
            second.Location = new Point(width - pad - second.Width, y);
            main.Location = new Point(second.Left - f.D(8) - main.Width, y);
            Controls.Add(main);
            Controls.Add(second);
            y += bh + f.D(16);

            if (translated)
            {
                // Like Edge: picking another language translates again straight away.
                toBox.SelectedIndexChanged += (s, e) => { saveTo(); translate(pageLang, Code(toBox)); };
                main.Click += (s, e) => Close();
                second.Click += (s, e) => { original(); Close(); };
            }
            else
            {
                main.Click += (s, e) => { saveTo(); translate(from(), Code(toBox)); Close(); };
                second.Click += (s, e) => Close();
            }
            ClientSize = new Size(width, y);
        }

        void Caption(string text)
        {
            Controls.Add(new Label
            {
                Text = text, AutoSize = false, TextAlign = ContentAlignment.MiddleLeft,
                Location = new Point(pad, y), Size = new Size(width - pad * 2, f.D(22)), ForeColor = f.P.Text
            });
            y += f.D(24);
        }

        // Language drop-down; "from" lists "Detect language" first.
        ComboBox Combo(bool withDetect, string selected)
        {
            var p = f.P;
            var box = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, DrawMode = DrawMode.OwnerDrawFixed,
                BackColor = p.Address, ForeColor = p.Text, MaxDropDownItems = 12, IntegralHeight = false,
                Location = new Point(pad, y), Width = width - pad * 2, ItemHeight = f.D(24)
            };
            if (withDetect) box.Items.Add(new Lang(null, "Detect language"));
            foreach (var l in Translator.Languages) box.Items.Add(new Lang(l[0], l[1]));
            box.SelectedIndex = 0;
            for (int i = 0; i < box.Items.Count; i++) if (((Lang)box.Items[i]).Code == selected) box.SelectedIndex = i;
            box.DrawItem += (s, e) =>
            {
                if (e.Index < 0) return;
                bool sel = (e.State & DrawItemState.Selected) != 0 && (e.State & DrawItemState.ComboBoxEdit) == 0;
                using (var b = new SolidBrush(sel ? p.Hover : p.Address)) e.Graphics.FillRectangle(b, e.Bounds);
                var r = new Rectangle(e.Bounds.X + f.D(6), e.Bounds.Y, e.Bounds.Width - f.D(6), e.Bounds.Height);
                TextRenderer.DrawText(e.Graphics, box.Items[e.Index].ToString(), box.Font, r, p.Text,
                                      TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
            };
            Controls.Add(box);
            y += box.Height + f.D(10);
            return box;
        }

        static string Code(ComboBox box) { return box.SelectedItem is Lang ? ((Lang)box.SelectedItem).Code : null; }

        class Lang
        {
            public readonly string Code, Name;
            public Lang(string code, string name) { Code = code; Name = name; }
            public override string ToString() { return Name; }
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
            using (var pen = new Pen(f.P.Border)) e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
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
