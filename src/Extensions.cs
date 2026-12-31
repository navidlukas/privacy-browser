using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Web.WebView2.Core;

namespace PrivacyBrowser
{
    // Extensions (normal mode only; private mode runs without them). They live in their own folder next to App, so App can be copied without them:
    //   Privacy Browser\Extensions\<extension>\   unpacked extensions (one folder each, with manifest.json)
    //   Privacy Browser\Extensions\Data\          the extensions' own settings, kept between runs
    // Only the extensions' own storage is copied to Extensions\Data on exit; browsing data is still wiped.
    static class Extensions
    {
        public static readonly string Dir = Path.GetFullPath(Path.Combine(Program.AppDir, "..", "Extensions"));
        static readonly string DataDir = Path.Combine(Dir, "Data");

        public class Info
        {
            public string Folder, Name, Id, Popup, Error, Version, Description, StoreId;
            public System.Drawing.Image Icon;
            public bool Enabled { get { return !Disabled.Contains(Key(Folder)); } }
            public bool Pinned { get { return Pins.Contains(Key(Folder)); } }
        }

        // Extension folder -> what loading it gave (name, id, or the error).
        public static readonly Dictionary<string, Info> Loaded = new Dictionary<string, Info>(StringComparer.OrdinalIgnoreCase);
        // Session -> extension folders already added to it this run.
        static readonly Dictionary<string, HashSet<string>> added = new Dictionary<string, HashSet<string>>();
        // A session's engine object from a tab that is still open (an object from a closed tab cannot be used).
        public static Func<string, CoreWebView2Profile> LiveProfile = name => null;
        // Session -> extension folder -> the engine's extension object (to switch it off or remove it).

        static readonly JavaScriptSerializer json = new JavaScriptSerializer();

        // Your choices (Extensions\Data\extensions.ini): toolbar icons shown, extensions switched off.
        static readonly HashSet<string> Pins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> Disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static string PrefsFile { get { return Path.Combine(DataDir, "extensions.ini"); } }
        static string Key(string folder) { return Path.GetFileName(folder); }

        // Something changed (added, removed, switched, pinned): the windows redraw.
        public static event Action Changed;
        static void OnChanged() { var c = Changed; if (c != null) c(); }

        static Extensions()
        {
            try
            {
                if (File.Exists(PrefsFile))
                    foreach (var line in File.ReadAllLines(PrefsFile))
                    {
                        int i = line.IndexOf('=');
                        if (i <= 0) continue;
                        var set = line.StartsWith("pinned=") ? Pins : line.StartsWith("disabled=") ? Disabled : null;
                        if (set != null) foreach (var v in line.Substring(i + 1).Split(',')) if (v.Trim().Length > 0) set.Add(v.Trim());
                    }
            }
            catch { }
        }

        static void SavePrefs()
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                File.WriteAllLines(PrefsFile, new[] { "pinned=" + string.Join(",", Pins), "disabled=" + string.Join(",", Disabled) });
            }
            catch { }
        }

        static IEnumerable<string> Folders()
        {
            if (!Directory.Exists(Dir)) yield break;
            foreach (var d in Directory.GetDirectories(Dir))
            {
                string name = Path.GetFileName(d);
                if (name.Equals("Data", StringComparison.OrdinalIgnoreCase) || name.StartsWith("_")) continue;
                if (File.Exists(Path.Combine(d, "manifest.json"))) yield return d;
            }
        }

        // Reads every extension's name and icon at start, before the engine runs,
        // so the toolbar shows its final layout (and pinned icons) straight away.
        public static void Preload()
        {
            foreach (var folder in Folders()) if (!Loaded.ContainsKey(folder)) Loaded[folder] = Describe(folder);
        }

        // Adds to a session every extension it does not have yet (called for each new tab view).
        // skip: extensions switched off for the sites of this session (folder names).
        public static async Task Load(CoreWebView2Profile profile, string profileName, string[] skip)
        {
            if (profile == null) return;
            HashSet<string> done;
            if (!added.TryGetValue(profileName, out done)) added[profileName] = done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool any = false;
            foreach (var folder in Folders())
                if (!done.Contains(folder) && Array.IndexOf(skip, Key(folder)) < 0) { await Add(profile, folder); done.Add(folder); any = true; }
            // A session that had no open tab when you switched an extension off or removed it still has it as it was:
            // bring it in line now, before its next page loads.
            try
            {
                foreach (var ext in await profile.GetBrowserExtensionsAsync())
                {
                    Info info = null;
                    foreach (var i in Loaded.Values) if (i.Id == ext.Id) { info = i; break; }
                    if (info == null || Array.IndexOf(skip, Key(info.Folder)) >= 0) { await ext.RemoveAsync(); continue; }
                    if (ext.IsEnabled != info.Enabled) await ext.EnableAsync(info.Enabled);
                }
            }
            catch { }
            if (any) OnChanged();
        }

        static async Task Add(CoreWebView2Profile profile, string folder)
        {
            Info info;
            if (!Loaded.TryGetValue(folder, out info)) Loaded[folder] = info = Describe(folder);
            ExtShim.Patch(folder);   // tab details the engine leaves out (passkeys, extension panels)
            try
            {
                var ext = await profile.AddBrowserExtensionAsync(folder);
                info.Id = ext.Id;
                info.Name = ext.Name;
                info.Error = null;
                if (!info.Enabled) await ext.EnableAsync(false);
            }
            catch (Exception ex) { info.Error = ex.Message; }
        }

        // Name, version, description, icon and panel page from the extension's manifest.json.
        static Info Describe(string folder)
        {
            var info = new Info { Folder = folder };
            string key = Key(folder);
            if (Regex.IsMatch(key, "^[a-p]{32}$")) info.StoreId = key;
            try
            {
                var m = json.DeserializeObject(File.ReadAllText(Path.Combine(folder, "manifest.json"))) as Dictionary<string, object>;
                if (m == null) return info;
                info.Version = m.ContainsKey("version") ? m["version"] as string : null;
                info.Description = Localize(folder, m, m.ContainsKey("description") ? m["description"] as string : null);
                info.Name = Localize(folder, m, m.ContainsKey("name") ? m["name"] as string : null);
                foreach (var k in new[] { "action", "browser_action", "page_action" })
                {
                    object a;
                    if (m.TryGetValue(k, out a) && a is Dictionary<string, object>)
                    {
                        object p;
                        if (((Dictionary<string, object>)a).TryGetValue("default_popup", out p) && p is string) { info.Popup = ((string)p).TrimStart('/'); break; }
                    }
                }
                // The icon closest to 32 px.
                object icons;
                if (m.TryGetValue("icons", out icons) && icons is Dictionary<string, object>)
                {
                    string best = null;
                    int bestDiff = int.MaxValue;
                    foreach (var kv in (Dictionary<string, object>)icons)
                    {
                        int size;
                        if (int.TryParse(kv.Key, out size) && kv.Value is string && Math.Abs(size - 32) < bestDiff) { bestDiff = Math.Abs(size - 32); best = (string)kv.Value; }
                    }
                    if (best != null)
                    {
                        string file = Path.Combine(folder, best.TrimStart('/'));
                        if (File.Exists(file)) using (var img = System.Drawing.Image.FromFile(file)) info.Icon = new System.Drawing.Bitmap(img, 32, 32);
                    }
                }
            }
            catch { }
            return info;
        }

        // "__MSG_appName__" -> the text from _locales (English, else the extension's default language).
        static string Localize(string folder, Dictionary<string, object> manifest, string text)
        {
            if (text == null || !text.StartsWith("__MSG_") || !text.EndsWith("__")) return text;
            string key = text.Substring(6, text.Length - 8);
            var langs = new List<string> { "en", "en_US", "en_GB" };
            if (manifest.ContainsKey("default_locale")) langs.Add(manifest["default_locale"] as string);
            foreach (var lang in langs)
            {
                try
                {
                    string file = Path.Combine(folder, "_locales", lang ?? "", "messages.json");
                    if (!File.Exists(file)) continue;
                    var msgs = json.DeserializeObject(File.ReadAllText(file)) as Dictionary<string, object>;
                    foreach (var kv in msgs)
                        if (kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && kv.Value is Dictionary<string, object>)
                            return ((Dictionary<string, object>)kv.Value)["message"] as string;
                }
                catch { }
            }
            return text;
        }

        // ---------- Your choices ----------

        public static void SetPinned(string folder, bool pinned)
        {
            if (pinned) Pins.Add(Key(folder)); else Pins.Remove(Key(folder));
            SavePrefs();
            OnChanged();
        }

        public static async Task SetEnabled(string folder, bool enabled)
        {
            if (enabled) Disabled.Remove(Key(folder)); else Disabled.Add(Key(folder));
            SavePrefs();
            foreach (var ext in await Find(folder)) try { await ext.EnableAsync(enabled); } catch { }
            OnChanged();
        }

        // The extension in every session that has an open tab.
        static async Task<List<CoreWebView2BrowserExtension>> Find(string folder)
        {
            var list = new List<CoreWebView2BrowserExtension>();
            Info info;
            if (!Loaded.TryGetValue(folder, out info) || info.Id == null) return list;
            foreach (var name in new List<string>(added.Keys))
            {
                var p = LiveProfile(name);
                if (p == null) continue;
                try { foreach (var e in await p.GetBrowserExtensionsAsync()) if (e.Id == info.Id) list.Add(e); } catch { }
            }
            return list;
        }

        // Takes the extension out of every session and deletes its folder.
        public static async Task Remove(string folder)
        {
            foreach (var ext in await Find(folder)) try { await ext.RemoveAsync(); } catch { }
            foreach (var d in added.Values) d.Remove(folder);
            Loaded.Remove(folder);
            Pins.Remove(Key(folder));
            Disabled.Remove(Key(folder));
            SavePrefs();
            for (int i = 0; i < 10 && Directory.Exists(folder); i++)
            {
                try { Directory.Delete(folder, true); } catch { await Task.Delay(300); }
            }
            Prune(CurrentIds());   // its saved settings and data go too
            OnChanged();
        }

        // ---------- Adding from the Chrome Web Store or Edge Add-ons ----------

        // The extension id on a store page (null if the page is not an extension's store page).
        public static string StoreIdOf(string url)
        {
            Uri u;
            if (url == null || !Uri.TryCreate(url, UriKind.Absolute, out u)) return null;
            bool store = u.Host == "chromewebstore.google.com" || (u.Host == "chrome.google.com" && u.AbsolutePath.StartsWith("/webstore/")) ||
                         (u.Host == "microsoftedge.microsoft.com" && u.AbsolutePath.StartsWith("/addons/"));
            if (!store) return null;
            var m = Regex.Match(u.AbsolutePath, "/detail/(?:[^/]+/)?([a-p]{32})(?:/|$)");
            return m.Success ? m.Groups[1].Value : null;
        }

        public static bool IsInstalled(string storeId)
        {
            return storeId != null && Directory.Exists(Path.Combine(Dir, storeId));
        }

        // Accepts a store page link or a 32-letter id. Returns the extension's name.
        public static async Task<string> AddFromStore(string link)
        {
            var m = Regex.Match(link ?? "", "(?<![a-p])([a-p]{32})(?![a-p])");
            if (!m.Success) throw new Exception("That is not an extension store link.");
            string id = m.Groups[1].Value;
            bool edge = (link ?? "").IndexOf("microsoftedge.microsoft.com", StringComparison.OrdinalIgnoreCase) >= 0;
            var url = new Uri(edge
                ? "https://edge.microsoft.com/extensionwebstorebase/v1/crx?response=redirect&x=id%3D" + id + "%26installsource%3Dondemand%26uc"
                : "https://clients2.google.com/service/update2/crx?response=redirect&prodversion=130.0&acceptformat=crx2,crx3&x=id%3D" + id + "%26uc");
            byte[] crx = await SecureHttp.Download(url, allowHttp: true);   // the signature check below makes plain http safe
            VerifyCrx(crx, id);
            string folder = Path.Combine(Dir, id);
            if (Loaded.ContainsKey(folder)) await Remove(folder);   // reinstall
            await Task.Run(() => Unpack(crx, folder));
            foreach (var name in new List<string>(added.Keys))
            {
                var p = LiveProfile(name);
                if (p != null) { await Add(p, folder); added[name].Add(folder); }   // sessions without an open tab get it when one opens
                // (a session for sites with extensions switched off still gets a new extension: the new one is not on its list)
            }
            Info info;
            if (!Loaded.TryGetValue(folder, out info)) Loaded[folder] = info = Describe(folder);
            OnChanged();
            if (info.Error != null) throw new Exception(info.Error);
            return info.Name ?? id;
        }

        // ---------- Signature check ----------

        // A .crx (version 3) must be signed by the key the extension's id comes from: the first 16 bytes of
        // SHA-256(public key) spell the id (a-p). So a changed or swapped download is refused.
        static void VerifyCrx(byte[] crx, string id)
        {
            if (crx.Length < 16 || crx[0] != 'C' || crx[1] != 'r' || crx[2] != '2' || crx[3] != '4' || BitConverter.ToUInt32(crx, 4) != 3)
                throw new Exception("The download is not a signed extension.");
            int headerLen = (int)BitConverter.ToUInt32(crx, 8), zipStart = 12 + headerLen;
            if (zipStart > crx.Length) throw new Exception("The download is damaged.");
            byte[] crxId = null, signedData = null;
            var proofs = new List<Tuple<byte[], byte[]>>();
            foreach (var f in Proto(crx, 12, zipStart))
            {
                if (f.Item1 == 2)        // sha256_with_rsa proof: public_key = 1, signature = 2
                {
                    byte[] key = null, sig = null;
                    foreach (var g in Proto(crx, f.Item2, f.Item2 + f.Item3))
                    {
                        if (g.Item1 == 1) key = Slice(crx, g.Item2, g.Item3);
                        if (g.Item1 == 2) sig = Slice(crx, g.Item2, g.Item3);
                    }
                    if (key != null && sig != null) proofs.Add(Tuple.Create(key, sig));
                }
                else if (f.Item1 == 10000)   // signed_header_data: crx_id = 1
                {
                    signedData = Slice(crx, f.Item2, f.Item3);
                    foreach (var g in Proto(signedData, 0, signedData.Length)) if (g.Item1 == 1) crxId = Slice(signedData, g.Item2, g.Item3);
                }
            }
            if (crxId == null || IdFromBytes(crxId) != id) throw new Exception("The download is not the requested extension.");
            // The signed message: "CRX3 SignedData" + NUL byte, length of signed_header_data (4 bytes), signed_header_data, the zip.
            var msg = new MemoryStream();
            var prefix = System.Text.Encoding.ASCII.GetBytes("CRX3 SignedData\0");
            msg.Write(prefix, 0, prefix.Length);
            msg.Write(BitConverter.GetBytes(signedData.Length), 0, 4);
            msg.Write(signedData, 0, signedData.Length);
            msg.Write(crx, zipStart, crx.Length - zipStart);
            byte[] message = msg.ToArray();
            using (var sha = System.Security.Cryptography.SHA256.Create())
                foreach (var p in proofs)
                {
                    var hash = sha.ComputeHash(p.Item1);
                    if (IdFromBytes(Slice(hash, 0, 16)) != id) continue;   // not the extension's own key
                    using (var rsa = new System.Security.Cryptography.RSACng())
                    {
                        rsa.ImportParameters(RsaKey(p.Item1));
                        if (rsa.VerifyData(message, p.Item2, System.Security.Cryptography.HashAlgorithmName.SHA256,
                                           System.Security.Cryptography.RSASignaturePadding.Pkcs1)) return;
                    }
                }
            throw new Exception("The extension's signature is not valid.");
        }

        static string IdFromBytes(byte[] b)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var x in b) { sb.Append((char)('a' + (x >> 4))); sb.Append((char)('a' + (x & 15))); }
            return sb.ToString();
        }

        static byte[] Slice(byte[] b, int start, int len)
        {
            var r = new byte[len];
            Array.Copy(b, start, r, 0, len);
            return r;
        }

        // Length-delimited fields of a protobuf message: (field number, start, length).
        static IEnumerable<Tuple<int, int, int>> Proto(byte[] b, int pos, int end)
        {
            while (pos < end)
            {
                long key = Varint(b, ref pos);
                int wire = (int)(key & 7), field = (int)(key >> 3);
                if (wire == 2) { int len = (int)Varint(b, ref pos); if (pos + len > end) yield break; yield return Tuple.Create(field, pos, len); pos += len; }
                else if (wire == 0) Varint(b, ref pos);
                else if (wire == 5) pos += 4;
                else if (wire == 1) pos += 8;
                else yield break;
            }
        }

        static long Varint(byte[] b, ref int pos)
        {
            long v = 0;
            for (int shift = 0; pos < b.Length && shift < 64; shift += 7)
            {
                byte x = b[pos++];
                v |= (long)(x & 0x7F) << shift;
                if ((x & 0x80) == 0) break;
            }
            return v;
        }

        // RSA public key from its DER form (SubjectPublicKeyInfo -> BIT STRING -> modulus, exponent).
        static System.Security.Cryptography.RSAParameters RsaKey(byte[] der)
        {
            int pos = 0;
            Der(der, ref pos, 0x30);                 // SubjectPublicKeyInfo
            int alg = Der(der, ref pos, 0x30); pos += alg;   // algorithm (skipped)
            Der(der, ref pos, 0x03); pos++;          // BIT STRING, unused-bits byte
            Der(der, ref pos, 0x30);                 // RSAPublicKey
            int n = Der(der, ref pos, 0x02); var mod = Unsigned(Slice(der, pos, n)); pos += n;
            int e = Der(der, ref pos, 0x02); var exp = Unsigned(Slice(der, pos, e));
            return new System.Security.Cryptography.RSAParameters { Modulus = mod, Exponent = exp };
        }

        // Reads a DER tag and length; returns the length, pos at the content.
        static int Der(byte[] b, ref int pos, byte tag)
        {
            if (b[pos++] != tag) throw new Exception("Bad extension key.");
            int len = b[pos++];
            if ((len & 0x80) != 0) { int count = len & 0x7F; len = 0; for (int i = 0; i < count; i++) len = (len << 8) | b[pos++]; }
            return len;
        }

        static byte[] Unsigned(byte[] v)
        {
            int i = 0;
            while (i < v.Length - 1 && v[i] == 0) i++;
            return Slice(v, i, v.Length - i);
        }

        // A .crx file is a short header followed by a zip.
        static void Unpack(byte[] crx, string folder)
        {
            if (crx.Length < 16 || crx[0] != 'C' || crx[1] != 'r' || crx[2] != '2' || crx[3] != '4') throw new Exception("The download is not an extension.");
            uint version = BitConverter.ToUInt32(crx, 4);
            long start = version == 3 ? 12 + BitConverter.ToUInt32(crx, 8)
                                      : 16 + (long)BitConverter.ToUInt32(crx, 8) + BitConverter.ToUInt32(crx, 12);
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            Directory.CreateDirectory(folder);
            string root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
            using (var zip = new ZipArchive(new MemoryStream(crx, (int)start, crx.Length - (int)start), ZipArchiveMode.Read))
            {
                foreach (var e in zip.Entries)
                {
                    string target = Path.GetFullPath(Path.Combine(folder, e.FullName));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;   // never outside the folder
                    if (e.FullName.EndsWith("/")) { Directory.CreateDirectory(target); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    using (var src = e.Open())
                    using (var dst = File.Create(target)) src.CopyTo(dst);
                }
            }
            // "_metadata" (the store's signature) is not part of the extension; names starting with "_" are refused.
            string meta = Path.Combine(folder, "_metadata");
            if (Directory.Exists(meta)) Directory.Delete(meta, true);
        }

        // ---------- Extension settings kept between runs ----------

        // Engine folder of the sessions (profiles): EBWebView\WV2Profile_<session name>.
        static string ProfilesRoot { get { return Path.Combine(Program.SessionDir, "EBWebView"); } }
        const string ProfileFolder = "WV2Profile_";

        // Only the extensions' own storage, never site data (the extension activity log is left out: it can hold page addresses).
        static bool IsExtensionData(string name)
        {
            return name.IndexOf("Extension", StringComparison.OrdinalIgnoreCase) >= 0 && !name.StartsWith("ExtensionActivity", StringComparison.OrdinalIgnoreCase);
        }

        // Before the engine starts (normal mode only): put saved extension settings into this run's sessions.
        public static void Restore()
        {
            try
            {
                if (!Directory.Exists(DataDir)) return;
                Migrate();
                Prune(CurrentIds());
                foreach (var prof in Directory.GetDirectories(DataDir))
                    Copy(prof, Path.Combine(ProfilesRoot, ProfileFolder + Path.GetFileName(prof)));
            }
            catch { }
        }

        // ---------- Extension ids and the saved data ----------

        // The engine names an extension loaded from a folder after that folder's full path
        // (first half of SHA-256 of the path as UTF-16, written with the letters a-p). Moving the browser
        // (another folder, or a USB stick with another drive letter) gives every extension a new id.
        public static string IdFor(string folder)
        {
            string path = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar);
            if (path.Length > 1 && path[1] == ':') path = char.ToUpperInvariant(path[0]) + path.Substring(1);
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return IdFromBytes(Slice(sha.ComputeHash(System.Text.Encoding.Unicode.GetBytes(path)), 0, 16));
        }

        // Extensions\Data\ids.ini: extension folder = the id its saved data is filed under.
        static string IdsFile { get { return Path.Combine(DataDir, "ids.ini"); } }

        static Dictionary<string, string> CurrentIds()
        {
            var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in Folders())
            {
                Info info;
                ids[Key(folder)] = Loaded.TryGetValue(folder, out info) && info.Id != null ? info.Id : IdFor(folder);
            }
            return ids;
        }

        static void WriteIds(Dictionary<string, string> ids)
        {
            var lines = new List<string>();
            foreach (var kv in ids) lines.Add(kv.Key + "=" + kv.Value);
            try { Directory.CreateDirectory(DataDir); File.WriteAllLines(IdsFile, lines); } catch { }
        }

        // The browser folder moved: refile each extension's saved data under its new id.
        static void Migrate()
        {
            var now = CurrentIds();
            if (File.Exists(IdsFile))
                foreach (var line in File.ReadAllLines(IdsFile))
                {
                    int i = line.IndexOf('=');
                    if (i <= 0) continue;
                    string folder = line.Substring(0, i).Trim(), old = line.Substring(i + 1).Trim(), id;
                    if (now.TryGetValue(folder, out id) && old != id && Regex.IsMatch(old, "^[a-p]{32}$"))
                        foreach (var prof in Directory.GetDirectories(DataDir)) Rename(prof, old, id);
                }
            WriteIds(now);
        }

        // Renames every file or folder whose name holds the old id (deepest first).
        static void Rename(string dir, string oldId, string newId)
        {
            foreach (var d in Directory.GetDirectories(dir)) Rename(d, oldId, newId);
            foreach (var entry in Directory.GetFileSystemEntries(dir))
            {
                string name = Path.GetFileName(entry);
                if (name.IndexOf(oldId, StringComparison.Ordinal) < 0) continue;
                string target = Path.Combine(dir, name.Replace(oldId, newId));
                try
                {
                    if (Directory.Exists(target) || File.Exists(target)) { DeleteEntry(entry); continue; }   // newer data already there
                    if (Directory.Exists(entry)) Directory.Move(entry, target); else File.Move(entry, target);
                }
                catch { }
            }
        }

        // Deletes saved data (files and folders named by an id) of extensions that are no longer installed.
        static void Prune(Dictionary<string, string> ids)
        {
            try
            {
                if (!Directory.Exists(DataDir)) return;
                var keep = new HashSet<string>(ids.Values);
                foreach (var prof in Directory.GetDirectories(DataDir)) PruneIn(prof, keep);
            }
            catch { }
        }

        static void PruneIn(string dir, HashSet<string> keep)
        {
            foreach (var entry in Directory.GetFileSystemEntries(dir))
            {
                var m = Regex.Match(Path.GetFileName(entry), "(?<![a-p])[a-p]{32}(?![a-p])");
                if (m.Success && !keep.Contains(m.Value)) { DeleteEntry(entry); continue; }
                if (Directory.Exists(entry)) PruneIn(entry, keep);
            }
        }

        static void DeleteEntry(string entry)
        {
            try
            {
                if (Directory.Exists(entry))
                {
                    foreach (var f in Directory.GetFiles(entry, "*", SearchOption.AllDirectories)) Program.Wipe(f);
                    Directory.Delete(entry, true);
                }
                else Program.Wipe(entry);
            }
            catch { }
        }


        // A session for sites with some extensions off starts with the saved settings of the main session
        // (so, for example, the password manager keeps its settings there too).
        public static void Prepare(string profileName, string baseProfileName)
        {
            try
            {
                string target = Path.Combine(ProfilesRoot, ProfileFolder + profileName), source = Path.Combine(DataDir, baseProfileName);
                if (!Directory.Exists(target) && Directory.Exists(source)) Copy(source, target);
            }
            catch { }
        }

        // After the engine closed, before the session is wiped: save the extensions' storage.
        public static void Save()
        {
            try
            {
                if (!Directory.Exists(Dir) || !Directory.Exists(ProfilesRoot)) return;
                foreach (var prof in Directory.GetDirectories(ProfilesRoot))
                {
                    string folderName = Path.GetFileName(prof);
                    if (!folderName.StartsWith(ProfileFolder + "pb") || folderName.Contains("-x")) continue;   // per-site copies are not kept
                    string name = folderName.Substring(ProfileFolder.Length);
                    var parts = new List<string>();
                    foreach (var d in Directory.GetFileSystemEntries(prof)) if (IsExtensionData(Path.GetFileName(d))) parts.Add(d);
                    string idb = Path.Combine(prof, "IndexedDB");
                    if (Directory.Exists(idb))
                        foreach (var d in Directory.GetDirectories(idb, "chrome-extension_*")) parts.Add(d);
                    if (parts.Count == 0) continue;
                    string target = Path.Combine(DataDir, name);
                    if (Directory.Exists(target)) Directory.Delete(target, true);
                    foreach (var part in parts)
                    {
                        string rel = part.Substring(prof.Length).TrimStart(Path.DirectorySeparatorChar);
                        string dst = Path.Combine(target, rel);
                        if (Directory.Exists(part)) Copy(part, dst);
                        else { Directory.CreateDirectory(Path.GetDirectoryName(dst)); File.Copy(part, dst, true); }
                    }
                }
                var ids = CurrentIds();
                WriteIds(ids);
                Prune(ids);
            }
            catch { }
        }

        static void Copy(string from, string to)
        {
            Directory.CreateDirectory(to);
            foreach (var f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
            foreach (var d in Directory.GetDirectories(from)) Copy(d, Path.Combine(to, Path.GetFileName(d)));
        }
    }
}
