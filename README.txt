PRIVACY BROWSER
===============

Run:     App\PrivacyBrowser.exe
Portable: copy the whole App folder anywhere (USB stick etc.).

Needs on the PC that runs it: Windows 10/11 (WebView2 runtime and .NET Framework 4.8 are built in).

PRIVACY
- Two modes. NORMAL mode (always at start): extensions run; browsing data sits in the temporary
  engine folder while open, is deleted when a tab closes and wiped on exit. Third-party cookies
  cannot be blocked in this mode. PRIVATE mode (spy button next to the fire button, restarts the
  browser): every tab is InPrivate, everything lives in memory only, extensions are off.
  The spy button shows a lit "InPrivate" pill in private mode; click it to go back to normal mode.
- Extensions (normal mode, puzzle button, like Edge): each extension with an eye switch to show or
  hide its icon on the toolbar; "Manage extensions" (on/off, remove, details); "Get extensions".
  On an extension's page in the Chrome Web Store or Edge Add-ons, click "Add to Privacy Browser"
  in the address bar. Kept in Privacy Browser\Extensions\ (separate from App, not needed to run);
  their own settings and your choices in Extensions\Data\ (never browsing data).
  Puzzle icon inside the address bar (right of the lock): each extension has its own On / Off switch for that site (e.g. uBlock off on Gmail,
  Bitwarden on); forgotten on exit like all site choices.
  Extension panels and windows see the tab you are on (the browser adds this for them).
- The engine's working folder is App\Data\Session-<id>. On close its files are overwritten
  with zeros, then deleted. Only settings.ini (browser settings) stays.
  If the browser ever crashes, leftovers are deleted on the next start.
- Tracking prevention: Strict by default (menu > Settings). Each site can have its own level (lock icon).
- Third-party cookies: blocked by default in private mode (Settings). A site can allow them (lock icon).
  Normal mode cannot block them (an engine limit), so the switch only shows in private mode.
- Site choices (lock icon, extensions on/off) cover the whole site: mail.google.com and
  accounts.google.com share google.com's choices, so sign-ins stay in one session.
- Extension settings follow the extensions when the browser folder moves (another folder or a
  USB drive letter). Removing an extension also deletes its saved data.
- Fingerprinting protection: on by default (Settings). Can be switched off per site (lock icon).
- Secure DNS (DNS over HTTPS): Cloudflare by default; Quad9, DNS4EU, AdGuard, Control D, NextDNS,
  Google, Ali DNS, Fastest or Off in Settings. No fallback. Changes apply straight away.
  The browser does its own look-ups, so it works however Windows DNS is set up. Everything uses it:
  pages, Translate, the site panel, AutoDPI. The provider is reached by its fixed IP (no Windows DNS at all).
- Updates: once a day the browser checks github.com/navidlukas/privacy-browser (through Secure DNS).
  A newer version downloads silently, is checked by SHA-256 and goes in when you close the browser.
  Settings, extensions and their data are kept. No logs; only the day of the last check is saved.
- AutoDPI (DPI button right of the address bar): starts by itself the first time a site fails to load
  (once per site; never again for a site you turned off). Finds a ByeDPI setting that opens the current site
  when your internet provider blocks it. Browser-only, no admin rights, Secure DNS still used.
  Needs ciadpi.exe from https://github.com/hufrea/byedpi/releases in App\ByeDPI\.
  Only sites with AutoDPI on (and the servers their pages load from) use it; all other sites connect directly.
  Tested sites are kept in memory only and forgotten on exit.
- Password saving and autofill: off.
- HTTPS first: http:// pages are tried as https:// first, http only if https fails.
- settings.ini keeps only browser settings: search engine, home page, tracking prevention, third-party cookies, fingerprinting protection, Secure DNS, text size, page zoom, theme, translate languages.
- Pop-ups blocked (except ones you click). Camera/mic and location: ask. Notifications: blocked.
  Change per site with the lock icon in the address bar (also shows the site IP address and server name). Site choices are forgotten on exit.
- Closing a tab deletes cookies and site storage of every site it visited,
  unless another open tab still uses that site.
- Downloads always ask where to save.
- Translate (like Edge): translate icon in the address bar on pages in another language, or right-click a page.
  Choose the language to translate from and to; Show original switches back. Text goes to Google Translate
  only when you translate. "Translate to" and "Always translate pages from ..." are saved in settings.ini
  (language codes only, no pages or history).
- Fire button (right of the address bar): closes, deletes everything, restarts fresh in the same mode.
- The browser always starts maximized. Menu > About shows all of this inside the browser.

SHORTCUTS
Ctrl+T new tab        Ctrl+W close tab       Ctrl+N new window
Ctrl+L address bar    F5 reload              Alt+Left / Alt+Right back / forward
Ctrl+Tab next tab     Ctrl+P print           Ctrl+F find     Ctrl+Plus/Minus/0 zoom
Middle-click a tab to close it. Double-click empty tab bar to maximize.

MENU (... button):  New tab, New window, Zoom, Print, Find, Settings, About, Exit.
SETTINGS page: tracking prevention, third-party cookies, fingerprinting protection, search engine (DuckDuckGo / Google / Google ENG = English, US results), home page (search engine / empty / custom),
  interface text size (Small / Medium / Large / Extra large), default page zoom (90-150%), Secure DNS, theme.
