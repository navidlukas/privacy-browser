using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PrivacyBrowser
{
    // A window an extension opens itself (like Bitwarden's passkey window): a real small window,
    // as in Edge, not a tab. Same session as the tab it came from.
    class ExtensionWindow : Form
    {
        readonly BrowserForm f;
        readonly WebView2 view;

        ExtensionWindow(BrowserForm form, Size size)
        {
            f = form;
            Text = "Extension";
            Icon = form.Icon;
            BackColor = f.P.Menu;
            StartPosition = FormStartPosition.Manual;
            ClientSize = size;
            var wa = Screen.FromControl(form).WorkingArea;
            Location = new Point(wa.Left + (wa.Width - Width) / 2, wa.Top + (wa.Height - Height) / 2);
            view = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = f.P.Menu };
            Controls.Add(view);
        }

        // Creates the window and its engine, ready to be handed to the extension as its new window.
        public static async Task<CoreWebView2> Open(BrowserForm form, CoreWebView2WindowFeatures features, bool inPrivate, string profileName)
        {
            int w = 380, h = 600;
            try { if (features != null && features.HasSize && features.Width > 100 && features.Height > 100) { w = (int)features.Width; h = (int)features.Height; } } catch { }
            var win = new ExtensionWindow(form, new Size(form.D(Math.Min(w, 1000)), form.D(Math.Min(h, 900))));
            win.Show(form);
            try
            {
                var env = await Program.GetEnvironment();
                var opts = env.CreateCoreWebView2ControllerOptions();
                opts.IsInPrivateModeEnabled = inPrivate;
                opts.ProfileName = profileName;
                await win.view.EnsureCoreWebView2Async(env, opts);
                if (win.IsDisposed) return null;
                var core = win.view.CoreWebView2;
                Program.NoteBrowserPid((int)core.BrowserProcessId);
                core.Settings.IsPasswordAutosaveEnabled = false;
                core.Settings.IsGeneralAutofillEnabled = false;
                await core.AddScriptToExecuteOnDocumentCreatedAsync(ExtShim.Core);
                if (win.IsDisposed) return null;
                core.DocumentTitleChanged += (s, e) => { if (!win.IsDisposed) win.Text = string.IsNullOrEmpty(core.DocumentTitle) ? "Extension" : core.DocumentTitle; };
                core.WindowCloseRequested += (s, e) => win.BeginInvoke((Action)win.Close);
                // The extension closed this window (its page asks the browser, as window.close cannot close it).
                core.WebMessageReceived += (s, e) =>
                {
                    string m = null;
                    try { m = e.TryGetWebMessageAsString(); } catch { }
                    if (m == "pb:close" && (e.Source ?? "").StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase))
                        win.BeginInvoke((Action)win.Close);
                };
                // A page opened as an extension's window can be laid out for the wrong size until the window
                // changes size: nudge it once it has loaded, so its content shows (Bitwarden's passkey window).
                core.NavigationCompleted += (s, e) => win.Nudge();
                core.DOMContentLoaded += (s, e) => win.Nudge();
                core.NewWindowRequested += async (s, e) =>
                {
                    if (e.Uri != null && e.Uri.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase))
                    {
                        var d = e.GetDeferral();
                        try { var c = await Open(form, e.WindowFeatures, inPrivate, profileName); if (c != null) e.NewWindow = c; else e.Handled = true; }
                        catch { e.Handled = true; }
                        finally { d.Complete(); }
                        return;
                    }
                    e.Handled = true;
                    form.OpenUrlInNewTab(e.Uri);
                };
                return core;
            }
            catch
            {
                if (!win.IsDisposed) win.Close();
                return null;
            }
        }

        async void Nudge()
        {
            foreach (int ms in new[] { 50, 400, 1200 })
            {
                await Task.Delay(ms);
                if (IsDisposed || WindowState != FormWindowState.Normal) return;
                var size = ClientSize;
                ClientSize = new Size(size.Width + 1, size.Height);
                ClientSize = size;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Native.SetDwm(Handle, 20, f.P.Dark ? 1 : 0);   // dark title bar to match the theme
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            view.Dispose();
            base.OnFormClosed(e);
        }
    }
}
