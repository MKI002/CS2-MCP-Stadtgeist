using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ClaudeCity.Geist.Contracts;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Journal
{
    /// <summary>
    /// The global lesson file (one JSON line per lesson, keyed by key = action|prefabKind|cause). POST upserts: a known key counts up,
    /// adds the city, takes the newest message and measured context, and keeps a fix / status / rule once given. Written whole (it stays
    /// small: one line per kind of mistake), atomically, so it survives crashes, hot reloads and new maps. Pure: tested offline.
    /// </summary>
    public sealed class LessonStore
    {
        readonly string m_Path;
        static readonly object s_Lock = new object();
        static readonly JsonSerializerSettings Json = new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore };

        public LessonStore(string path) { m_Path = path; }
        public string FilePath => m_Path;

        public static string KeyOf(Lesson l) => string.Join("|", l.action ?? "-", l.prefabKind ?? l.prefab ?? "-", l.cause ?? "-");

        public List<Lesson> All()
        {
            lock (s_Lock)
            {
                var list = new List<Lesson>();
                if (!File.Exists(m_Path)) return list;
                foreach (var line in File.ReadLines(m_Path))
                {
                    if (line.Trim().Length == 0) continue;
                    try { var l = JsonConvert.DeserializeObject<Lesson>(line); if (l != null) list.Add(l); } catch { /* torn line after a crash */ }
                }
                return list;
            }
        }

        public LessonPage Query(string status = null, string prefabKind = null, string action = null, string cause = null, string text = null)
        {
            bool Eq(string a, string b) => b == null || string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            var hits = All().Where(l => Eq(l.status, status) && Eq(l.prefabKind, prefabKind) && Eq(l.action, action) && Eq(l.cause, cause)
                    && (text == null || string.Join(" ", l.key, l.message, l.fix, l.prefab).IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0))
                .OrderByDescending(l => l.count).ThenByDescending(l => l.lastSeen, StringComparer.Ordinal).ToList();
            return new LessonPage { lessons = hits, total = hits.Count, file = m_Path };
        }

        /// <summary>Create the lesson or add to the one with the same key. count in the request = occurrences to add (default 1; 0 with fix/status/rule only updates).</summary>
        public Lesson Upsert(Lesson add, string city, DateTime? now = null)
        {
            if (add == null) throw new ArgumentException("no lesson");
            if (string.IsNullOrWhiteSpace(add.key) && (add.action == null || add.cause == null)) throw new ArgumentException("give key, or action and cause (and prefabKind)");
            string key = string.IsNullOrWhiteSpace(add.key) ? KeyOf(add) : add.key;
            string t = (now ?? DateTime.UtcNow).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            lock (s_Lock)
            {
                var all = All();
                var l = all.FirstOrDefault(x => x.key == key);
                if (l == null)
                {
                    l = new Lesson { id = "L-" + (all.Count + 1).ToString("0000"), key = key, firstSeen = t, status = "open", count = 0, cities = new List<string>() };
                    all.Add(l);
                }
                l.action = add.action ?? l.action; l.prefab = add.prefab ?? l.prefab; l.prefabKind = add.prefabKind ?? l.prefabKind; l.cause = add.cause ?? l.cause;
                l.message = add.message ?? l.message;
                if (add.context != null) { if (l.context == null) l.context = new JObject(); l.context.Merge(add.context, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace }); }
                l.fix = add.fix ?? l.fix;
                l.status = add.status ?? l.status;
                l.rule = add.rule ?? l.rule;
                bool updateOnly = add.count == 0 && (add.fix != null || add.status != null || add.rule != null) && l.count > 0;
                l.count += add.count > 0 ? add.count : updateOnly ? 0 : 1;
                if (l.cities == null) l.cities = new List<string>();
                foreach (var c in (add.cities ?? new List<string>()).Concat(city == null ? Enumerable.Empty<string>() : new[] { city }))
                    if (!string.IsNullOrEmpty(c) && !l.cities.Contains(c)) l.cities.Add(c);
                l.lastSeen = t;
                Directory.CreateDirectory(Path.GetDirectoryName(m_Path));
                var tmp = m_Path + ".tmp";
                File.WriteAllText(tmp, string.Concat(all.Select(x => JsonConvert.SerializeObject(x, Formatting.None, Json) + "\n")));
                File.Copy(tmp, m_Path, true); File.Delete(tmp);
                return l;
            }
        }
    }
}
