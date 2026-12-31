using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Web.WebView2.Core;

namespace PrivacyBrowser
{
    // Translate (address bar icon or right-click): the page's text is translated where it is (Google Translate),
    // like Edge's translator. Only on request; the original text is kept in the page to switch back.
    static class Translator
    {
        static readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        static readonly string Key = "__pbt" + Guid.NewGuid().ToString("N");   // where the page keeps its original text

        const int MaxChars = 4000, MaxItems = 100, Parallel = 4;

        // Languages offered (Google Translate codes), sorted by name.
        public static readonly string[][] Languages =
        {
            new[] { "ar", "Arabic" }, new[] { "zh-CN", "Chinese (Simplified)" }, new[] { "zh-TW", "Chinese (Traditional)" },
            new[] { "nl", "Dutch" }, new[] { "en", "English" }, new[] { "fr", "French" }, new[] { "de", "German" },
            new[] { "el", "Greek" }, new[] { "iw", "Hebrew" }, new[] { "hi", "Hindi" }, new[] { "hu", "Hungarian" },
            new[] { "id", "Indonesian" }, new[] { "it", "Italian" }, new[] { "ja", "Japanese" }, new[] { "ko", "Korean" },
            new[] { "fa", "Persian" }, new[] { "pl", "Polish" }, new[] { "pt", "Portuguese" }, new[] { "ro", "Romanian" },
            new[] { "ru", "Russian" }, new[] { "es", "Spanish" }, new[] { "sv", "Swedish" }, new[] { "th", "Thai" },
            new[] { "tr", "Turkish" }, new[] { "uk", "Ukrainian" }, new[] { "ur", "Urdu" }, new[] { "vi", "Vietnamese" },
        };

        // "Always translate pages from ...": saved in settings.ini (translatealways=de,ar).
        public static readonly HashSet<string> AlwaysFrom = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public static bool IsLanguage(string code) { foreach (var l in Languages) if (l[0] == code) return true; return false; }

        public static string Name(string code)
        {
            foreach (var l in Languages) if (l[0] == code) return l[1];
            return code == null ? "Unknown" : code;
        }

        // A page's language tag ("de-DE", "zh-Hant") as one of our codes, or null.
        public static string Normalize(string tag)
        {
            if (string.IsNullOrEmpty(tag)) return null;
            tag = tag.Trim().Replace('_', '-').ToLowerInvariant();
            if (tag.StartsWith("zh")) return tag.Contains("tw") || tag.Contains("hk") || tag.Contains("hant") ? "zh-TW" : "zh-CN";
            string main = tag.Split('-')[0];
            if (main == "he") main = "iw";
            return main.Length >= 2 && main.Length <= 3 ? main : null;
        }

        // Collects the page's visible text (not code, inputs, or parts marked "don't translate").
        static string CollectScript()
        {
            return "(()=>{const skip='script,style,noscript,textarea,code,pre,svg,math,template,[translate=no],.notranslate,[contenteditable]';" +
                   "const w=document.createTreeWalker(document.body,NodeFilter.SHOW_TEXT,{acceptNode(n){const p=n.parentElement;" +
                   "return n.nodeValue&&/\\p{L}/u.test(n.nodeValue)&&p&&!p.closest(skip)?1:2;}});" +
                   "const nodes=[];for(let n;(n=w.nextNode())&&nodes.length<20000;)nodes.push(n);" +
                   "window['" + Key + "']={nodes,orig:nodes.map(n=>n.nodeValue)};return nodes.map(n=>n.nodeValue.trim());})()";
        }

        // Puts translations in place, keeping the spaces around each text.
        static string ApplyScript(Dictionary<string, string> done)
        {
            return "((t)=>{const s=window['" + Key + "'];if(!s)return;for(const i in t){const o=s.orig[i];" +
                   "s.nodes[i].nodeValue=o.match(/^\\s*/)[0]+t[i]+o.match(/\\s*$/)[0];}})(" + json.Serialize(done) + ")";
        }

        public static Task Restore(CoreWebView2 c)
        {
            return c.ExecuteScriptAsync("(()=>{const s=window['" + Key + "'];if(!s)return;s.nodes.forEach((n,i)=>n.nodeValue=s.orig[i]);delete window['" + Key + "'];})()");
        }

        // Translates the page; stops when current() turns false (page left or "Show original").
        // Returns the page's language as detected by Google ("en" = already English), or null if nothing was found.
        public static async Task<string> Run(CoreWebView2 c, Func<bool> current, string from, string to)
        {
            var texts = json.Deserialize<string[]>(await c.ExecuteScriptAsync(CollectScript())) ?? new string[0];
            // Each different text is sent once.
            var unique = new List<string>();
            var where = new Dictionary<string, List<int>>();
            for (int i = 0; i < texts.Length; i++)
            {
                List<int> l;
                if (!where.TryGetValue(texts[i], out l)) { where[texts[i]] = l = new List<int>(); unique.Add(texts[i]); }
                l.Add(i);
            }
            if (unique.Count == 0) return null;

            // Batches, translated a few at a time, top of the page first.
            var batches = new List<List<string>>();
            List<string> cur = null;
            int chars = 0;
            foreach (var t in unique)
            {
                if (cur == null || cur.Count >= MaxItems || chars + t.Length > MaxChars) { batches.Add(cur = new List<string>()); chars = 0; }
                cur.Add(t);
                chars += t.Length;
            }
            string lang = null;
            for (int b = 0; b < batches.Count && current(); b += Parallel)
            {
                var work = new List<Task<object[]>>();
                for (int k = b; k < Math.Min(b + Parallel, batches.Count); k++) work.Add(Ask(batches[k], from ?? "auto", to));
                await Task.WhenAll(work);
                if (!current()) break;
                var done = new Dictionary<string, string>();
                for (int k = 0; k < work.Count; k++)
                {
                    var batch = batches[b + k];
                    var res = work[k].Result;
                    for (int i = 0; i < batch.Count && i < res.Length; i++)
                    {
                        var pair = res[i] as object[];
                        string text = pair != null && pair.Length > 0 ? pair[0] as string : res[i] as string;
                        if (pair != null && pair.Length > 1 && lang == null) lang = pair[1] as string;
                        if (text != null) foreach (int idx in where[batch[i]]) done[idx.ToString()] = text;
                    }
                }
                await c.ExecuteScriptAsync(ApplyScript(done));
            }
            return lang ?? from ?? "";   // "" = translated, language not reported
        }

        static async Task<object[]> Ask(List<string> batch, string from, string to)
        {
            var form = new System.Text.StringBuilder();
            foreach (var t in batch) form.Append(form.Length > 0 ? "&q=" : "q=").Append(Uri.EscapeDataString(t));
            // Google's address is looked up through Secure DNS, like everything else.
            var url = new Uri("https://translate.googleapis.com/translate_a/t?client=gtx&sl=" + from + "&tl=" + to + "&format=text");
            var ip = await SecureDns.Resolve(url.Host);
            var body = await SecureHttp.Send(url, ip == null ? null : new[] { ip }, "POST",
                                             System.Text.Encoding.UTF8.GetBytes(form.ToString()), "application/x-www-form-urlencoded", timeoutMs: 15000);
            return json.DeserializeObject(System.Text.Encoding.UTF8.GetString(body)) as object[] ?? new object[0];
        }
    }
}
