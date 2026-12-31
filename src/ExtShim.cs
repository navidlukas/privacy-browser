using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace PrivacyBrowser
{
    // The engine (WebView2) does not tell extensions about tabs: a message from a page has no
    // sender.tab, and chrome.tabs finds nothing. Bitwarden's passkeys and uBlock's panel need it.
    // This helper fills the gap: a small script in each page (top frame) reports itself to the
    // extension's background, which then answers sender.tab, chrome.tabs.query/get/sendMessage/reload
    // and the tab events from that list. The extension's own files are not changed, only its
    // manifest.json gains the helper (the original is kept as pb-manifest-original.json).
    static class ExtShim
    {
        static readonly JavaScriptSerializer json = new JavaScriptSerializer();

        public const string CoreFile = "pb-shim-core.js", ContentFile = "pb-cs.js", WorkerFile = "pb-bg.js", OriginalFile = "pb-manifest-original.json";

        // Adds the helper to the extension's manifest (again from the original each time, so updates are picked up).
        static readonly HashSet<string> done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static bool HasHelper(string manifest) { return manifest.Contains(CoreFile) || manifest.Contains(WorkerFile) || manifest.Contains(ContentFile); }

        public static void Patch(string folder)
        {
            lock (done) { if (!done.Add(folder)) return; }   // once per run (every session loads the same folder)
            try
            {
                string mf = Path.Combine(folder, "manifest.json"), orig = Path.Combine(folder, OriginalFile);
                string current = File.ReadAllText(mf), text = current;
                if (HasHelper(current))
                {
                    // Already has the helper: start again from the saved original. Never from a copy that has it.
                    if (!File.Exists(orig)) return;
                    text = File.ReadAllText(orig);
                    if (HasHelper(text)) return;
                }
                else File.WriteAllText(orig, current);

                var m = json.DeserializeObject(text) as Dictionary<string, object>;
                if (m == null) return;
                bool any = false;

                object bgo;
                var bg = m.TryGetValue("background", out bgo) ? bgo as Dictionary<string, object> : null;
                if (bg != null)
                {
                    object sw, scripts;
                    if (bg.TryGetValue("service_worker", out sw) && sw is string)
                    {
                        // The starter sits next to the original worker, so the worker's own relative file loads still work.
                        string file = ((string)sw).TrimStart('/').Replace("\\", "/");
                        int slash = file.LastIndexOf('/');
                        string dir = slash < 0 ? "" : file.Substring(0, slash + 1), name = file.Substring(slash + 1).Replace("'", "\\'");
                        object type;
                        bool module = bg.TryGetValue("type", out type) && (type as string) == "module";
                        Directory.CreateDirectory(Path.Combine(folder, dir.Replace('/', Path.DirectorySeparatorChar)));
                        File.WriteAllText(Path.Combine(folder, (dir + WorkerFile).Replace('/', Path.DirectorySeparatorChar)), module
                            ? "import '/" + CoreFile + "';\nimport './" + name + "';\n"
                            : "importScripts('/" + CoreFile + "', './" + name + "');\n");
                        bg["service_worker"] = dir + WorkerFile;
                        any = true;
                    }
                    else if (bg.TryGetValue("scripts", out scripts) && scripts is object[])
                    {
                        var list = new List<object> { CoreFile };
                        list.AddRange((object[])scripts);
                        bg["scripts"] = list.ToArray();
                        any = true;
                    }
                }

                // The page script only goes where the extension already has access (no new access).
                object cso, hpo;
                var cs = m.TryGetValue("content_scripts", out cso) && cso is object[] ? (object[])cso : new object[0];
                var matches = new List<object>();
                foreach (var e in cs)
                {
                    var d = e as Dictionary<string, object>;
                    object mo;
                    if (d != null && d.TryGetValue("matches", out mo) && mo is object[])
                        foreach (var p in (object[])mo) if (p is string && !matches.Contains(p)) matches.Add(p);
                }
                if (m.TryGetValue("host_permissions", out hpo) && hpo is object[] && (int)(m.ContainsKey("manifest_version") ? Convert.ToInt32(m["manifest_version"]) : 2) == 3)
                    foreach (var p in (object[])hpo)
                        if (p is string && System.Text.RegularExpressions.Regex.IsMatch((string)p, @"^(<all_urls>|(\*|https?|file)://)") && !matches.Contains(p)) matches.Add(p);
                {
                    if (matches.Count > 0)
                    {
                        var entries = new List<object>
                        {
                            new Dictionary<string, object> { { "matches", matches.ToArray() }, { "js", new object[] { ContentFile } }, { "run_at", "document_start" } }
                        };
                        entries.AddRange(cs);
                        m["content_scripts"] = entries.ToArray();
                        File.WriteAllText(Path.Combine(folder, ContentFile), Content);
                        any = true;
                    }
                }

                if (!any) { if (current != text) File.WriteAllText(mf, text); return; }
                File.WriteAllText(Path.Combine(folder, CoreFile), Core);
                string patched = json.Serialize(m);
                if (patched != current) File.WriteAllText(mf, patched);
            }
            catch { }
        }

        // In each page's top frame (the extension's own script world).
        public const string Content = @"(function () {
'use strict';
if (window !== top || globalThis.__pbcs || typeof chrome === 'undefined' || !chrome.runtime || !chrome.runtime.id) return;
globalThis.__pbcs = 1;
var rt = chrome.runtime, om = rt.onMessage, list = [], add = om.addListener, rem = om.removeListener, port = null, first = true;
om.addListener = function (fn) { if (list.indexOf(fn) < 0) list.push(fn); return add.call(om, fn); };
om.removeListener = function (fn) { var i = list.indexOf(fn); if (i >= 0) list.splice(i, 1); return rem.call(om, fn); };
function state() { return { url: location.href, title: document.title, vis: document.visibilityState === 'visible' }; }
function deliver(m) {
  var done = false, wait = false;
  function reply(r) { if (done) return; done = true; try { if (port) port.postMessage({ pb: 'resp', n: m.n, r: r }); } catch (e) {} }
  var sender = { id: rt.id, origin: 'chrome-extension://' + rt.id, url: 'chrome-extension://' + rt.id + '/' };
  list.slice().forEach(function (fn) {
    try {
      var r = fn(m.msg, sender, reply);
      if (r === true) wait = true;
      else if (r && typeof r.then === 'function') { wait = true; r.then(reply, function () { reply(); }); }
    } catch (e) {}
  });
  if (!wait) reply(undefined);
}
function connect() {
  if (port || (!first && document.visibilityState !== 'visible')) return;
  try { port = rt.connect({ name: 'pb-tab' }); } catch (e) { port = null; return; }
  port.onMessage.addListener(function (m) {
    if (!m) return;
    if (m.pb === 'msg') deliver(m);
    else if (m.pb === 'reload') location.reload();
    else if (m.pb === 'go' && /^https?:/i.test(m.url)) location.href = m.url;
  });
  port.onDisconnect.addListener(function () { void rt.lastError; port = null; if (document.visibilityState === 'visible') setTimeout(connect, 300); });
  port.postMessage({ pb: 'hello', s: state() });
}
connect(); first = false;
function update() { if (!port) connect(); else try { port.postMessage({ pb: 'state', s: state() }); } catch (e) {} }
document.addEventListener('visibilitychange', update);
addEventListener('focus', update);
addEventListener('pageshow', update);
addEventListener('load', update);
})();
";

        // In the extension's background, and (put in by the browser) in its own pages: panels, windows.
        public const string Core = @"(function () {
'use strict';
var G = globalThis;
if (G.__pbshim || typeof chrome === 'undefined' || !chrome.runtime || !chrome.runtime.id || !chrome.tabs) return;
var isBg = typeof window === 'undefined';
try { if (!isBg && chrome.extension && chrome.extension.getBackgroundPage && chrome.extension.getBackgroundPage() === window) isBg = true; } catch (e) {}
if (!isBg && location.protocol !== 'chrome-extension:') return;
G.__pbshim = 1;
var rt = chrome.runtime, ct = chrome.tabs, WIN = 1000000, BASE = 1000000, L;
var slice = Array.prototype.slice;
var N = {};
['query', 'get', 'sendMessage', 'reload', 'update', 'remove'].forEach(function (k) { if (typeof ct[k] === 'function') N[k] = ct[k]; });
function native(k, a) {
  return new Promise(function (res, rej) {
    if (!N[k]) return rej(new Error('Not supported'));
    try {
      var p = N[k].apply(ct, a.concat([function (r) { var e = rt.lastError; if (e) rej(new Error(e.message)); else res(r); }]));
      if (p && typeof p.then === 'function') p.then(res, rej);
    } catch (e) { rej(e); }
  });
}
function over(obj, name, fn) {
  if (!obj) return;
  var f = function () {
    var a = slice.call(arguments), cb = typeof a[a.length - 1] === 'function' ? a.pop() : null;
    var p = Promise.resolve().then(function () { return fn.apply(null, a); });
    if (cb) { p.then(function (r) { cb(r); }, function () { cb(); }); return; }
    return p;
  };
  try { obj[name] = f; } catch (e) {}
  try { if (obj[name] !== f) Object.defineProperty(obj, name, { value: f, configurable: true, writable: true }); } catch (e) {}
}
function esc(s) { return s.replace(/[.*+?^${}()|[\]\\\/]/g, '\\$&'); }
function urlMatch(p, u) {
  return (Array.isArray(p) ? p : [p]).some(function (x) {
    if (x === '<all_urls>') return /^(https?|file|ftp):/i.test(u);
    var m = /^(\*|[a-z][a-z0-9+.-]*):\/\/([^\/]*)(\/.*)$/i.exec(x);
    if (!m) return false;
    var h = m[2], hre = h === '*' ? '[^/]*' : h.indexOf('*.') === 0 ? '(?:[^/]*\\.)?' + esc(h.slice(2)) : esc(h);
    return new RegExp('^' + (m[1] === '*' ? 'https?' : esc(m[1])) + ':\\/\\/' + hre + '(?::\\d+)?' + esc(m[3]).replace(/\\\*/g, '.*') + '$', 'i').test(u);
  });
}

if (isBg) {
  var tabs = new Map(), calls = new Map(), callN = 0, ev = { act: [], upd: [], rem: [] };
  function hash(s) { var x = 2166136261; for (var i = 0; i < s.length; i++) { x ^= s.charCodeAt(i); x = Math.imul(x, 16777619); } return x >>> 0; }
  function newId(doc) { var id; do { id = BASE + 1 + ((doc ? hash(doc) : (Math.random() * 4e9) >>> 0) % 999983); doc = null; } while (false); return id; }
  function activeTab() { var b = null; tabs.forEach(function (t) { if (t.vis && (!b || t.last > b.last)) b = t; }); return b; }
  function tid(t) { return t.realId !== undefined ? t.realId : t.id; }
  function byAny(id) { var hit = tabs.get(id) || null; if (!hit) tabs.forEach(function (t) { if (t.realId === id) hit = t; }); return hit; }
  function info(t) {
    var a = activeTab(), on = !!a && a === t, i;
    if (t.nat) i = Object.assign({}, t.nat);
    else i = { index: 0, windowId: WIN, incognito: false, pinned: false, audible: false, discarded: false, autoDiscardable: true,
               mutedInfo: { muted: false }, groupId: -1, width: 0, height: 0 };
    i.id = tid(t); i.active = on; i.highlighted = on; i.selected = on; i.url = t.url; i.title = t.title || i.title || t.url;
    i.status = 'complete'; i.lastAccessed = t.last;
    return i;
  }
  // The engine's own tab for a page: from the message itself, else the one tab showing that address.
  function resolve(t, s) {
    if (s && s.tab && typeof s.tab.id === 'number' && s.tab.id >= 0) { t.realId = s.tab.id; t.nat = s.tab; return; }
    if (t.realId !== undefined || !N.query) return;
    native('query', [{}]).then(function (r) {
      if (t.realId !== undefined || tabs.get(t.id) !== t) return;
      var taken = {};
      tabs.forEach(function (x) { if (x !== t && x.realId !== undefined) taken[x.realId] = 1; });
      var c = (r || []).filter(function (x) { return x && x.url === t.url && !taken[x.id]; });
      if (c.length) { t.realId = c[0].id; t.nat = c[0]; }
    }, function () {});
  }
  function fire(l, a) { l.slice().forEach(function (fn) { try { fn.apply(null, a); } catch (e) {} }); }
  function tabFor(s) {
    if (!s || s.tab || !s.url || !/^(https?|file):/i.test(s.url)) return null;
    var hit = null, top = s.frameId === 0 || s.frameId === undefined;
    if (top && s.documentId) tabs.forEach(function (t) { if (!hit && t.doc === s.documentId) hit = t; });
    if (!hit && top) tabs.forEach(function (t) { if (t.url === s.url && (!hit || t.last > hit.last)) hit = t; });
    if (!hit) hit = activeTab();
    if (!hit && top) { hit = { id: newId(s.documentId), port: null, url: s.url, title: '', vis: true, last: Date.now(), doc: s.documentId }; tabs.set(hit.id, hit); resolve(hit, null); }
    return hit;
  }
  function patch(s) { var t = tabFor(s); if (t) try { s.tab = info(t); if (s.frameId === undefined) s.frameId = 0; } catch (e) {} }

  var om = rt.onMessage, omAdd = om.addListener, omRem = om.removeListener, omMap = new Map();
  var oc = rt.onConnect, ocAdd = oc.addListener, ocRem = oc.removeListener, ocMap = new Map();

  ocAdd.call(oc, function (port) {
    if (!port || port.name !== 'pb-tab') return;
    var s = port.sender || {}, old = null;
    if (s.documentId) tabs.forEach(function (x) { if (x.doc === s.documentId) old = x; });
    var t = { id: old ? old.id : newId(s.documentId), port: port, url: s.url || '', title: '', vis: false, last: old ? old.last : 0, doc: s.documentId };
    if (old) { t.realId = old.realId; t.nat = old.nat; }
    tabs.set(t.id, t);
    resolve(t, s);
    port.onMessage.addListener(function (m) {
      if (!m) return;
      if (m.pb === 'hello' || m.pb === 'state') {
        var before = activeTab(), st = m.s || {};
        if (st.url && st.url !== t.url) { t.url = st.url; if (!t.nat || t.nat.url !== t.url) { t.realId = undefined; t.nat = null; resolve(t, null); } }
        t.title = st.title || ''; t.vis = !!st.vis;
        if (t.vis) t.last = Date.now();
        if (m.pb === 'hello') fire(ev.upd, [tid(t), { status: 'complete', url: t.url }, info(t)]);
        var now = activeTab();
        if (now && now !== before) fire(ev.act, [{ tabId: tid(now), windowId: now.nat ? now.nat.windowId : WIN }]);
      } else if (m.pb === 'resp') {
        var c = calls.get(m.n);
        if (c) { calls.delete(m.n); c.res(m.r); }
      }
    });
    port.onDisconnect.addListener(function () {
      void rt.lastError;
      calls.forEach(function (c, n) { if (c.t === t) { calls.delete(n); c.rej(new Error('Could not establish connection. Receiving end does not exist.')); } });
      if (tabs.get(t.id) === t) { tabs.delete(t.id); fire(ev.rem, [tid(t), { windowId: t.nat ? t.nat.windowId : WIN, isWindowClosing: false }]); }
    });
  });

  // Requests from the extension's own pages (panel, window).
  omAdd.call(om, function (m, s, resp) {
    if (!m || !m.__pb || !s || !s.url || s.url.indexOf('chrome-extension://' + rt.id + '/') !== 0) return;
    var f = L[m.__pb];
    if (!f) return;
    Promise.resolve().then(function () { return f.apply(null, m.a || []); })
      .then(function (v) { resp({ v: v }); }, function (e) { resp({ err: String(e && e.message || e) }); });
    return true;
  });

  om.addListener = function (fn) {
    var w = function (msg, sender) { if (msg && msg.__pb) return; patch(sender); return fn.apply(this, arguments); };
    omMap.set(fn, w); return omAdd.call(om, w);
  };
  om.removeListener = function (fn) { var w = omMap.get(fn); omMap.delete(fn); return omRem.call(om, w || fn); };
  om.hasListener = function (fn) { return omMap.has(fn); };
  oc.addListener = function (fn) {
    var w = function (port) { if (port && port.name === 'pb-tab') return; patch(port && port.sender); return fn.apply(this, arguments); };
    ocMap.set(fn, w); return ocAdd.call(oc, w);
  };
  oc.removeListener = function (fn) { var w = ocMap.get(fn); ocMap.delete(fn); return ocRem.call(oc, w || fn); };
  oc.hasListener = function (fn) { return ocMap.has(fn); };

  [['onActivated', 'act'], ['onUpdated', 'upd'], ['onRemoved', 'rem']].forEach(function (p) {
    var e = ct[p[0]];
    if (!e || !e.addListener) return;
    var a = e.addListener, r = e.removeListener;
    e.addListener = function (fn) { ev[p[1]].push(fn); try { return a.call(e, fn); } catch (x) {} };
    e.removeListener = function (fn) { var i = ev[p[1]].indexOf(fn); if (i >= 0) ev[p[1]].splice(i, 1); try { return r.call(e, fn); } catch (x) {} };
  });

  function fits(q, i) {
    if (q.active !== undefined && i.active !== q.active) return false;
    if (q.highlighted !== undefined && i.highlighted !== q.highlighted) return false;
    if (q.url && !urlMatch(q.url, i.url || '')) return false;
    if (q.status && q.status !== 'complete') return false;
    return true;
  }
  L = {
    query: function (q) {
      q = q || {};
      // Every page is its own engine window, so 'the active tab' is the one you are looking at in the browser.
      var a = activeTab();
      if (q.active === true && a && q.windowId === undefined) { var ai = info(a); return fits(q, ai) ? [ai] : []; }
      var nq = Object.assign({}, q);
      delete nq.active; delete nq.highlighted; delete nq.currentWindow; delete nq.lastFocusedWindow;
      return native('query', [nq]).then(function (r) { return r || []; }, function () { return []; }).then(function (r) {
        var seen = {}, out = [];
        r.forEach(function (x) {
          if (!x) return;
          var t = byAny(x.id), i = t ? info(t) : Object.assign({}, x, { active: false, highlighted: false, selected: false });
          seen[i.id] = 1;
          if (fits(q, i)) out.push(i);
        });
        if (q.windowId === undefined) tabs.forEach(function (t) { var i = info(t); if (!seen[i.id] && fits(q, i)) out.push(i); });
        out.sort(function (x, y) { return (y.active ? 1 : 0) - (x.active ? 1 : 0); });
        return out;
      });
    },
    get: function (id) { var t = byAny(id); return t ? info(t) : native('get', [id]); },
    send: function (id, msg, opts) {
      var t = byAny(id);
      if (t && t.port && !(opts && opts.frameId)) return new Promise(function (res, rej) { var n = ++callN; calls.set(n, { res: res, rej: rej, t: t }); t.port.postMessage({ pb: 'msg', n: n, msg: msg }); });
      if (t && t.realId === undefined) return Promise.reject(new Error('Could not establish connection. Receiving end does not exist.'));
      return native('sendMessage', opts ? [id, msg, opts] : [id, msg]);
    },
    reload: function (id) {
      var t = id === undefined ? activeTab() : byAny(id);
      if (!t || !t.port) return native('reload', id === undefined ? [] : [id]);
      t.port.postMessage({ pb: 'reload' });
    },
    update: function (id, props) {
      if (typeof id === 'object' && id) { props = id; id = undefined; }
      var t = id === undefined ? activeTab() : byAny(id);
      if (!t) return native('update', id === undefined ? [props] : [id, props]);
      if (props && props.url && t.port) t.port.postMessage({ pb: 'go', url: props.url });
      return info(t);
    },
    remove: function (ids) {
      var l = Array.isArray(ids) ? ids : [ids];
      if (l.every(function (i) { return !byAny(i); })) return native('remove', [ids]);
    }
  };

  // Per-tab toolbar badges and icons: only for the tab you are looking at.
  [chrome.action, chrome.browserAction].forEach(function (A) {
    if (!A) return;
    ['setBadgeText', 'setBadgeBackgroundColor', 'setBadgeTextColor', 'setIcon', 'setTitle', 'setPopup', 'enable', 'disable'].forEach(function (k) {
      var f = A[k];
      if (typeof f !== 'function') return;
      var w = function () {
        var a = slice.call(arguments), d = a[0], id = (d && typeof d === 'object') ? d.tabId : (k === 'enable' || k === 'disable') ? d : undefined;
        var ft = id !== undefined ? byAny(id) : null;
        if (ft && ft.realId === undefined) {
          var at = activeTab();
          var cb = typeof a[a.length - 1] === 'function' ? a[a.length - 1] : null;
          if (at !== ft) { if (cb) cb(); return Promise.resolve(); }
          if (typeof d === 'object') { d = Object.assign({}, d); delete d.tabId; a[0] = d; } else a.shift();
        }
        return f.apply(A, a);
      };
      try { A[k] = w; } catch (e) {}
    });
  });
} else {
  var pom = rt.onMessage, pomAdd = pom.addListener, pomRem = pom.removeListener, pomMap = new Map();
  pom.addListener = function (fn) { var w = function (msg) { if (msg && msg.__pb) return; return fn.apply(this, arguments); }; pomMap.set(fn, w); return pomAdd.call(pom, w); };
  pom.removeListener = function (fn) { var w = pomMap.get(fn); pomMap.delete(fn); return pomRem.call(pom, w || fn); };
  pom.hasListener = function (fn) { return pomMap.has(fn); };
  var ask = function (op, a) {
    return new Promise(function (res, rej) {
      rt.sendMessage({ __pb: op, a: a }, function (r) {
        var e = rt.lastError;
        if (e || !r) return rej(new Error(e ? e.message : 'No answer'));
        if (r.err) rej(new Error(r.err)); else res(r.v);
      });
    });
  };
  L = {
    query: function (q) { return ask('query', [q || {}]); },
    get: function (id) { return ask('get', [id]); },
    send: function (id, msg, opts) { return ask('send', opts ? [id, msg, opts] : [id, msg]); },
    reload: function (id) { return ask('reload', id === undefined ? [] : [id]); },
    update: function (id, props) { return ask('update', props === undefined ? [id] : [id, props]); },
    remove: function (ids) { return ask('remove', [ids]); }
  };
}
// chrome.windows.create: the engine opens the window but answers with nothing.
// Find the window it opened (by its address) and answer with that, as Edge does.
var cw = chrome.windows;
if (cw && typeof cw.create === 'function' && typeof cw.getAll === 'function') {
  var nCreate = cw.create, nGetAll = cw.getAll;
  var all = function () { return new Promise(function (res) { try { var p = nGetAll.call(cw, { populate: true }, function (r) { void rt.lastError; res(r || []); }); if (p && p.then) p.then(res, function () { res([]); }); } catch (e) { res([]); } }); };
  over(cw, 'create', function (data) {
    data = data || {};
    var want = [].concat(data.url || []).map(function (u) { try { return new URL(u, 'chrome-extension://' + rt.id + '/').href; } catch (e) { return String(u); } });
    var strip = function (u) { return String(u || '').split('#')[0]; };
    return all().then(function (before) {
      var known = {};
      before.forEach(function (w) { known[w.id] = 1; });
      return new Promise(function (res) {
        var done = false;
        try {
          var p = nCreate.call(cw, data, function (w) { void rt.lastError; if (w && typeof w.id === 'number') { done = true; res(w); } });
          if (p && p.then) p.then(function (w) { if (!done && w && typeof w.id === 'number') { done = true; res(w); } }, function () {});
        } catch (e) {}
        var tries = 0;
        (function look() {
          if (done) return;
          all().then(function (now) {
            if (done) return;
            var hit = null;
            now.forEach(function (w) {
              if (hit || known[w.id]) return;
              var urls = (w.tabs || []).map(function (t) { return strip(t.url || t.pendingUrl); });
              if (!want.length || want.some(function (u) { return urls.indexOf(strip(u)) >= 0; })) hit = w;
            });
            if (hit) { done = true; res(hit); }
            else if (++tries < 40) setTimeout(look, 100);
            else { done = true; res(undefined); }
          });
        })();
      });
    });
  });
}
// Closing an extension window or tab: the engine cannot close windows the browser made for it,
// so the page itself is asked to close (window.close works for windows opened for it).
var cwRem = cw && cw.remove, ctRem = N.remove;
var tell = function (m) { try { rt.sendMessage(m, function () { void rt.lastError; }); } catch (e) {} };
if (cwRem) over(cw, 'remove', function (id) {
  tell({ __pb: 'closewin', id: id });
  // The page closes its own window first (the engine's close leaves an empty window behind); then the engine's close.
  return new Promise(function (res) { setTimeout(function () { try { var p = cwRem.call(cw, id, function () { void rt.lastError; res(); }); if (p && p.then) p.then(res, res); } catch (e) { res(); } }, 500); });
});
var lRemove = L.remove;
L.remove = function (ids) { [].concat(ids).forEach(function (i) { tell({ __pb: 'closetab', id: i }); }); return lRemove(ids); };
if (!isBg) pomAdd.call(pom, function (m) {
  if (!m || (m.__pb !== 'closewin' && m.__pb !== 'closetab')) return;
  var close = function (x) { if (!x || x.id !== m.id) return; try { if (window.chrome && chrome.webview) chrome.webview.postMessage('pb:close'); } catch (e) {} try { window.close(); } catch (e) {} };
  try { if (m.__pb === 'closewin') chrome.windows.getCurrent(function (w) { void rt.lastError; close(w); }); else ct.getCurrent(function (t) { void rt.lastError; close(t); }); } catch (e) {}
});
over(ct, 'query', L.query);
over(ct, 'get', L.get);
over(ct, 'sendMessage', L.send);
over(ct, 'reload', L.reload);
over(ct, 'update', L.update);
over(ct, 'remove', L.remove);
})();
";
    }
}
