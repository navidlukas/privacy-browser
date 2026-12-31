# Privacy Browser

A lightweight, portable, privacy-focused web browser for Windows (WebView2, C#) with a Microsoft Edge look.
All browsing data is wiped on exit; only extension settings are kept.

## Download

**[Download the latest Windows version (zip)](download/PrivacyBrowser-Windows.zip?raw=true)**

1. Unzip it anywhere (a USB stick works too).
2. Run `Privacy Browser\App\PrivacyBrowser.exe`.

Needs Windows 10 or 11 with the Microsoft Edge WebView2 Runtime (already built into Windows 11).
Extensions you add are kept in a `Privacy Browser\Extensions` folder next to `App`.

The browser updates itself silently: it checks this repository once a day and installs a newer version when you close it.

More details: [README.txt](README.txt). Source code: [src](src).
