using System;
using System.Drawing;
using System.Windows.Forms;
using Microsoft.Web.WebView2.WinForms;

namespace PrivacyBrowser
{
    // An extension's popup (like the panel Edge shows under an extension button).
    class ExtensionPanel : Form
    {
        readonly BrowserForm f;
        readonly WebView2 view;

        readonly Point anchor;   // top-right corner on screen (under the button)

        public ExtensionPanel(BrowserForm form, string url, bool inPrivate, string profileName, Point anchorTopRight)
        {
            anchor = anchorTopRight;
            f = form;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            KeyPreview = true;
            BackColor = f.P.Menu;
            // Starts tiny and invisible, then takes the size the extension's page asks for (like Edge).
            Opacity = 0;
            ClientSize = new Size(f.D(380), f.D(560));   // room to lay out until the page's own size is known
            Location = new Point(anchor.X - Width, anchor.Y);
            Padding = new Padding(1);
            view = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = f.P.Menu };
            Controls.Add(view);
            Start(url, inPrivate, profileName);
        }

        async void Start(string url, bool inPrivate, string profileName)
        {
            try
            {
                var env = await Program.GetEnvironment();
                var opts = env.CreateCoreWebView2ControllerOptions();
                opts.IsInPrivateModeEnabled = inPrivate;
                opts.ProfileName = profileName;
                await view.EnsureCoreWebView2Async(env, opts);
                if (IsDisposed) return;
                Program.NoteBrowserPid((int)view.CoreWebView2.BrowserProcessId);
                // Links from the panel open as tabs in the browser.
                view.CoreWebView2.NewWindowRequested += (s, e) => { e.Handled = true; f.OpenUrlInNewTab(e.Uri); };
                view.CoreWebView2.WindowCloseRequested += (s, e) => BeginInvoke((Action)Close);
                view.CoreWebView2.NavigationCompleted += (s, e) => FitToPage();
                await view.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(ExtShim.Core);
                if (IsDisposed) return;
                view.CoreWebView2.Navigate(url);
            }
            catch (Exception ex)
            {
                if (!IsDisposed) { Close(); MessageBox.Show(f, "The extension panel could not open:\n\n" + ex.Message, "Extensions"); }
            }
        }

        // Like Edge: the panel takes the page's preferred size (its widest content, at most 800 x 600)
        // and keeps following it while the page changes (pages that build themselves after loading).
        const string Measure =
            "(()=>{var d=document.documentElement,b=document.body;if(!b)return '';var o=d.style.width;d.style.width='max-content';" +
            "var w=Math.ceil(d.getBoundingClientRect().width);d.style.width=o;" +
            "var h=Math.ceil(Math.max(b.getBoundingClientRect().height,b.scrollHeight));return w+','+h+','+window.devicePixelRatio})()";

        bool fitting;

        async void FitToPage()
        {
            if (fitting) return;
            fitting = true;
            Size last = Size.Empty;
            int still = 0;   // checks in a row without a size change: then checked once a second
            for (int tick = 0; !IsDisposed; tick++)
            {
                try
                {
                    await System.Threading.Tasks.Task.Delay(tick == 0 ? 80 : still > 6 ? 1000 : 300);
                    if (IsDisposed || view.CoreWebView2 == null) return;
                    var parts = (await view.CoreWebView2.ExecuteScriptAsync(Measure)).Trim('"').Split(',');
                    int w, h;
                    // The page's own pixel scale (display scale x zoom), not the window's: they differ after moving
                    // between screens, and using the wrong one made the panel shrink step by step.
                    double scale;
                    if (parts.Length == 3 && int.TryParse(parts[0], out w) && int.TryParse(parts[1], out h) && w > 0 && h > 0 &&
                        double.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out scale) && scale > 0)
                    {
                        var size = new Size((int)(Math.Min(Math.Max(w, 160), 800) * scale) + 2, (int)(Math.Min(Math.Max(h, 60), 600) * scale) + 2);
                        if (IsDisposed) return;
                        if (Math.Abs(size.Width - last.Width) <= 2 && Math.Abs(size.Height - last.Height) <= 2) still++;
                        else
                        {
                            still = 0;
                            last = size;
                            ClientSize = size;
                            Location = new Point(anchor.X - Width, anchor.Y);
                        }
                    }
                }
                catch { }
                if (!shown && !IsDisposed && (tick >= 1 || last != Size.Empty)) { Opacity = 1; shown = true; Activate(); }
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

        // Closes when you click elsewhere, but not while it is still invisible and sizing itself
        // (the menu it was opened from closing at the same moment must not close it).
        bool shown;
        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (shown) Close();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape) Close();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            view.Dispose();
            base.OnFormClosed(e);
        }
    }
}
