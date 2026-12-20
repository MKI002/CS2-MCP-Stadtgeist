using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ClaudeCity.Geist.Contracts;
using ClaudeCity.Geist.Plan;
using Newtonsoft.Json;

namespace ClaudeCity.Geist.Journal
{
    /// <summary>Query of GET /geist/journal.</summary>
    public sealed class JournalQuery
    {
        public P2? at; public double radius = 200;
        public string entity, issueType, kind, text, actionPath;
        public DateTime? since, until;
        public int limit = 50;
        public bool lessons = true;    // include the compacted lessons (kind "lesson")
    }

    /// <summary>One kind of measure tried at a place (GET /geist/journal/tried).</summary>
    public sealed class TriedAction
    {
        public string action, summary, generator;
        public int count, level;
        public string lastTime, lastOutcome, metric, why;
        public float? before, after, delta;
        public int populationThen;
        public bool situationChanged;   // population grew >= 50 % since, or the metric moved >= 20 % from the baseline back then
        public string advice;           // "don't repeat" | "may retry: ..." | "kept, it works"
    }

    public sealed class TriedPage
    {
        public GeoPoint at; public float radius;
        public List<TriedAction> tried = new List<TriedAction>();
        public string summary;
    }

    /// <summary>
    /// The planner journal: one JSON line per entry in Mods/ClaudeCity/geist/journal/&lt;city&gt;.jsonl, append-only, so it survives
    /// hot reloads and restarts. Compaction moves old raw lines to &lt;city&gt;.archive.jsonl (nothing is deleted) and folds them into
    /// lessons (&lt;city&gt;.digest.json): per place (100 m), issue type and measure the count, last outcome and best result.
    /// Pure file + JSON code: tested offline.
    /// </summary>
    public sealed class JournalStore
    {
        public const string LessonKind = "lesson";
        public int CompactAbove = 2000, KeepRecent = 200;
        readonly string m_Live, m_Digest, m_Archive;
        static readonly object s_Lock = new object();
        List<JournalEntry> m_Cache; long m_CacheLen = -1; DateTime m_CacheTime;

        public JournalStore(string dir, string city)
        {
            Directory.CreateDirectory(dir);
            string f = FileKey(city);
            m_Live = Path.Combine(dir, f + ".jsonl"); m_Digest = Path.Combine(dir, f + ".digest.json"); m_Archive = Path.Combine(dir, f + ".archive.jsonl");
        }

        /// <summary>City name reduced to file-name characters ("Cape Coral" -> "Cape_Coral").</summary>
        public static string FileKey(string city)
        {
            var s = new string((city ?? "city").Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray()).Trim('_');
            return s.Length == 0 ? "city" : s;
        }

        // ---------- write ----------
        public JournalEntry Append(JournalEntry e, int population, string gameTime, DateTime? now = null)
        {
            if (e == null || string.IsNullOrWhiteSpace(e.kind) || string.IsNullOrWhiteSpace(e.title)) throw new ArgumentException("kind and title are required");
            lock (s_Lock)
            {
                var all = Entries();
                e.id = "j-" + (all.Select(x => ParseId(x.id)).DefaultIfEmpty(ArchivedMaxId()).Max() + 1).ToString("000000");
                e.time = e.time ?? (now ?? DateTime.UtcNow).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                if (e.population == 0) e.population = population;   // -1 = unknown (imported history)
                e.gameTime = e.gameTime ?? gameTime;
                File.AppendAllText(m_Live, (EndsTorn(m_Live) ? "\n" : "") + JsonConvert.SerializeObject(e, Formatting.None, Json) + "\n");
                m_CacheLen = -1;
                if (all.Count + 1 > CompactAbove) Compact();
                return e;
            }
        }

        // ---------- read ----------
        public List<JournalEntry> Entries()
        {
            lock (s_Lock)
            {
                var fi = new FileInfo(m_Live);
                if (!fi.Exists) return m_Cache = new List<JournalEntry>();
                if (m_Cache != null && fi.Length == m_CacheLen && fi.LastWriteTimeUtc == m_CacheTime) return m_Cache;
                m_Cache = ReadLines(m_Live); m_CacheLen = fi.Length; m_CacheTime = fi.LastWriteTimeUtc;
                return m_Cache;
            }
        }

        public List<JournalEntry> Lessons() => File.Exists(m_Digest) ? JsonConvert.DeserializeObject<List<JournalEntry>>(File.ReadAllText(m_Digest), Json) ?? new List<JournalEntry>() : new List<JournalEntry>();

        public JournalPage Query(JournalQuery q)
        {
            var src = Entries().AsEnumerable().Reverse();
            if (q.lessons) src = src.Concat(Lessons().OrderByDescending(l => l.time, StringComparer.Ordinal));
            var hits = src.Where(e => Match(e, q)).ToList();
            return new JournalPage { total = hits.Count, entries = hits.Take(Math.Max(1, q.limit)).ToList() };
        }

        static bool Match(JournalEntry e, JournalQuery q)
        {
            if (q.at.HasValue)
            {
                bool near = e.at != null && P2.Dist(P2.Of(e.at), q.at.Value) <= q.radius + Math.Max(0, e.radius);
                bool byEntity = q.entity != null && e.entities != null && e.entities.Contains(q.entity);
                if (!near && !byEntity) return false;
            }
            else if (q.entity != null && (e.entities == null || !e.entities.Contains(q.entity))) return false;
            if (q.issueType != null && !Eq(e.issueType, q.issueType) && !Eq(e.domain, q.issueType)) return false;
            if (q.kind != null && !q.kind.Split(',').Any(k => Eq(e.kind, k.Trim()))) return false;
            if (q.actionPath != null && !Eq(e.action?.path, q.actionPath) && !Eq(e.action?.generator, q.actionPath)) return false;
            if (q.since.HasValue || q.until.HasValue)
            {
                if (!TryTime(e.time, out var t)) return false;
                if (q.since.HasValue && t < q.since.Value || q.until.HasValue && t > q.until.Value) return false;
            }
            if (!string.IsNullOrEmpty(q.text))
            {
                string hay = string.Join(" ", e.title, e.reason, e.action?.summary, e.action?.path, e.issueType, e.domain, e.tags == null ? null : string.Join(" ", e.tags));
                if (hay.IndexOf(q.text, StringComparison.OrdinalIgnoreCase) < 0) return false;
            }
            return true;
        }

        /// <summary>
        /// "What have we already tried here?": decisions and experiments with an action near the place, grouped by measure, with the
        /// last outcome and whether the situation has measurably changed since (rule: never the same twice at the same place unless it has).
        /// </summary>
        public TriedPage Tried(P2 at, double radius, int populationNow, string entity = null, string action = null, float? metricNow = null)
        {
            var q = new JournalQuery { at = at, radius = radius, entity = entity, actionPath = action, kind = "decision,experiment," + LessonKind, limit = int.MaxValue };
            var hits = Query(q).entries.Where(e => e.action != null && (e.action.path != null || e.action.generator != null)).ToList();
            var page = new TriedPage { at = at.Geo, radius = (float)radius };
            foreach (var grp in hits.GroupBy(e => e.action.generator ?? e.action.path))
            {
                // newest first; a lesson stands for older attempts
                var last = grp.First(e => e.kind != LessonKind || grp.All(x => x.kind == LessonKind));
                var withResult = grp.FirstOrDefault(e => e.result != null && e.result.outcome != "pending") ?? last;
                int count = grp.Sum(e => e.kind == LessonKind ? Math.Max(1, LessonCount(e)) : e.kind == JournalKinds.Experiment || e.result != null ? 1 : 0);
                var r = withResult.result;
                bool grew = withResult.population > 0 && populationNow >= withResult.population * 1.5;
                bool moved = metricNow.HasValue && r != null && Math.Abs(r.before) > 1e-6 && Math.Abs(metricNow.Value - r.before) / Math.Abs(r.before) >= 0.2;
                var t = new TriedAction
                {
                    action = grp.Key, summary = last.action.summary, generator = last.action.generator, level = last.action.level,
                    count = Math.Max(1, count), lastTime = withResult.time, lastOutcome = r?.outcome ?? "pending", metric = r?.metric,
                    before = r?.before, after = r?.after, delta = r?.delta, populationThen = withResult.population,
                    situationChanged = grew || moved, why = withResult.reason,
                };
                t.advice = t.lastOutcome == "kept" ? "kept: it works, build on it"
                         : t.lastOutcome == "pending" ? "still running: wait for its result"
                         : t.situationChanged ? $"may retry: {(grew ? $"population {withResult.population:N0} -> {populationNow:N0}" : $"{r.metric} moved from {r.before:0.##} to {metricNow:0.##}")}"
                         : "don't repeat: same situation as when it failed";
                page.tried.Add(t);
            }
            page.tried = page.tried.OrderByDescending(x => x.lastTime, StringComparer.Ordinal).ToList();
            page.summary = page.tried.Count == 0 ? "nothing tried here yet"
                : string.Join("; ", page.tried.Select(x => $"{x.summary ?? x.action}: {x.lastOutcome}{(x.delta.HasValue && x.metric != null ? $" ({x.metric} {x.delta:+0.##;-0.##;0})" : "")}, {x.advice}"));
            return page;
        }

        // ---------- compaction ----------
        /// <summary>Move all but the newest raw lines (and every goal / plan entry) to the archive and fold them into lessons.</summary>
        public object Compact()
        {
            lock (s_Lock)
            {
                var all = Entries();
                if (all.Count <= KeepRecent) return new { archived = 0, lessons = Lessons().Count, kept = all.Count };
                var keep = new HashSet<JournalEntry>(all.Skip(all.Count - KeepRecent));
                foreach (var e in all) if (e.kind == JournalKinds.Goal || e.kind == JournalKinds.Plan) keep.Add(e);
                var old = all.Where(e => !keep.Contains(e)).ToList();
                var lessons = Lessons();
                foreach (var e in old.Where(e => e.kind != JournalKinds.Note))
                {
                    string key = LessonKey(e);
                    var l = lessons.FirstOrDefault(x => x.tags != null && x.tags.Contains(key));
                    if (l == null)
                    {
                        l = new JournalEntry { id = "L-" + (lessons.Count + 1).ToString("0000"), kind = LessonKind, domain = e.domain, issueType = e.issueType, radius = Math.Max(50, e.radius),
                            at = e.at == null ? null : new GeoPoint((float)(Math.Round(e.at.x / 100) * 100), (float)(Math.Round(e.at.z / 100) * 100)),
                            action = e.action == null ? null : new JournalAction { path = e.action.path, summary = e.action.summary, level = e.action.level, generator = e.action.generator },
                            tags = new List<string> { key, "count:0" } };
                        lessons.Add(l);
                    }
                    int n = LessonCount(l) + (e.kind == JournalKinds.Observation ? 0 : 1);
                    l.tags[1] = "count:" + n;
                    if (string.CompareOrdinal(e.time, l.time) >= 0)
                    {
                        l.time = e.time; l.population = e.population; l.title = e.title; l.reason = e.reason;
                        if (e.result != null && e.result.outcome != "pending") l.result = e.result;
                    }
                    if (e.result != null && l.result != null && e.result.delta > l.result.delta && e.result.outcome == "kept") l.reason = (l.reason ?? "") + $" | best: {e.result.metric} {e.result.delta:+0.##} ({e.time})";
                    foreach (var en in e.entities ?? new List<string>()) { if (l.entities == null) l.entities = new List<string>(); if (!l.entities.Contains(en)) l.entities.Add(en); }
                }
                File.AppendAllText(m_Archive, string.Concat(old.Select(e => JsonConvert.SerializeObject(e, Formatting.None, Json) + "\n")));
                File.WriteAllText(m_Digest, JsonConvert.SerializeObject(lessons, Formatting.Indented, Json));
                var tmp = m_Live + ".tmp";
                File.WriteAllText(tmp, string.Concat(all.Where(keep.Contains).Select(e => JsonConvert.SerializeObject(e, Formatting.None, Json) + "\n")));
                File.Copy(tmp, m_Live, true); File.Delete(tmp);
                m_CacheLen = -1;
                return new { archived = old.Count, lessons = lessons.Count, kept = keep.Count };
            }
        }

        static string LessonKey(JournalEntry e) =>
            $"lesson:{(e.at == null ? "-" : $"{Math.Round(e.at.x / 100) * 100:0},{Math.Round(e.at.z / 100) * 100:0}")}:{e.issueType ?? e.domain ?? "-"}:{e.action?.generator ?? e.action?.path ?? e.kind}";
        static int LessonCount(JournalEntry l) => l.tags?.Where(t => t.StartsWith("count:")).Select(t => int.TryParse(t.Substring(6), out int n) ? n : 0).FirstOrDefault() ?? 0;

        // ---------- helpers ----------
        static readonly JsonSerializerSettings Json = new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore };
        static bool Eq(string a, string b) => a != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        /// <summary>The file ends without a newline (a crash mid-write): the next line must not glue onto the torn one.</summary>
        static bool EndsTorn(string path)
        {
            if (!File.Exists(path)) return false;
            using (var f = File.OpenRead(path)) { if (f.Length == 0) return false; f.Seek(-1, SeekOrigin.End); return f.ReadByte() != '\n'; }
        }
        static int ParseId(string id) => id != null && id.StartsWith("j-") && int.TryParse(id.Substring(2), out int n) ? n : 0;
        int ArchivedMaxId()
        {
            if (!File.Exists(m_Archive)) return 0;
            var last = File.ReadLines(m_Archive).LastOrDefault(l => l.Trim().Length > 0);
            try { return last == null ? 0 : ParseId(JsonConvert.DeserializeObject<JournalEntry>(last).id); } catch { return 0; }
        }
        public static bool TryTime(string s, out DateTime t) =>
            DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t);
        static List<JournalEntry> ReadLines(string path)
        {
            var list = new List<JournalEntry>();
            foreach (var line in File.ReadLines(path))
            {
                if (line.Trim().Length == 0) continue;
                try { var e = JsonConvert.DeserializeObject<JournalEntry>(line); if (e != null) list.Add(e); } catch { /* a torn last line after a crash must not lose the journal */ }
            }
            return list;
        }
    }
}
