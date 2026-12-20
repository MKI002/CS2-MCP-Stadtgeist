using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Geist.Contracts;
using ClaudeCity.Geist.Journal;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Plan
{
    /// <summary>/geist/plan*, /geist/goal and /geist/journal*: the master plan, the goal and the planner journal of the loaded city, as files under Mods/ClaudeCity/geist/.</summary>
    public sealed class PlanApi
    {
        public static string GeistDir => Path.Combine(LogicLoader.Dir, "geist");
        static string s_City; static JournalStore s_Journal; static PlanStore s_Store; static MasterPlan s_Plan; static DateTime s_PlanTime;

        /// <summary>Stores of the loaded city (a different city name = different files).</summary>
        public static JournalStore Journal { get { Sync(); return s_Journal; } }
        public static PlanStore Store { get { Sync(); return s_Store; } }
        static void Sync()
        {
            string city = MapSampler.CityName();
            if (city == s_City && s_Journal != null) return;
            s_City = city; s_Journal = new JournalStore(Path.Combine(GeistDir, "journal"), city); s_Store = new PlanStore(GeistDir, city); s_Plan = null;
        }

        /// <summary>The current plan (cached; re-read when the file changed), or null.</summary>
        public static MasterPlan Current
        {
            get
            {
                var st = Store; var t = File.Exists(st.PlanPath) ? File.GetLastWriteTimeUtc(st.PlanPath) : DateTime.MinValue;
                if (s_Plan == null || t != s_PlanTime) { s_Plan = st.Load(); s_PlanTime = t; }
                return s_Plan;
            }
        }

        public static JournalEntry Log(JournalEntry e) => Journal.Append(e, SafePopulation(), Senses.SenseUtil.GameTime());
        static int SafePopulation() { try { return MapSampler.Population(); } catch { return 0; } }

        // ---------- plan ----------
        [Api("GET /geist/plan", "The master plan of the loaded city (Mods/ClaudeCity/geist/plan/<city>.json): road hierarchy as corridors with kept-free width, junction/station sites, districts with roles, transit backbone, phases by population, revisions. Also whether a milestone revision is due. 404 when the city has no plan yet (POST /geist/plan makes one).", Args = "summary (bool: counts instead of the full plan)")]
        object Get(ApiRequest r)
        {
            G.RequireCity();
            var p = Current ?? throw new ApiException(404, "no master plan for this city yet: POST /geist/plan makes one from the goal and the map");
            string due = PlanRevise.Due(p, MapSampler.Population(), Store.LoadGoal());
            if (r.Bool("summary")) return new { p.city, p.revision, p.created, p.goal, phases = p.phases, districts = p.districts.Count, corridors = p.corridors.Count, sites = p.sites.Count, transit = p.transit.Count, revisionDue = due, html = Store.HtmlPath };
            var o = JObject.FromObject(p); o["revisionDue"] = due; o["html"] = Store.HtmlPath;
            return o;
        }

        [Api("POST /geist/plan", "Make the master plan from the goal (GET /geist/goal, or population / reserveFor / text here) and the map: samples terrain, water, resources, tiles, wind, existing highways/rail and outside connections, then plans districts, corridors, sites, transit and phases; writes the plan file and an HTML view, logs it to the journal. With an existing plan it is revised instead (built corridors stay, ids stay). plan = a full MasterPlan sets it as is.", Args = "population, reserveFor, text (goal, optional); fresh (bool: ignore the old plan); plan (MasterPlan, optional)")]
        object Post(ApiRequest r)
        {
            G.RequireCity();
            if (r.Has("plan"))
            {
                var set = r.Args["plan"].ToObject<MasterPlan>();
                var old = Current; set.revision = (old?.revision ?? 0) + 1; set.city = set.city ?? MapSampler.CityName(); set.created = set.created ?? DateTime.UtcNow.ToString("s");
                Store.Save(set); Store.Export(set);
                Log(new JournalEntry { kind = JournalKinds.Plan, title = $"master plan set by hand (revision {set.revision})", refs = new JournalRefs { planRevision = set.revision } });
                return new { ok = true, set.revision, file = Store.PlanPath, html = Store.HtmlPath };
            }
            var goal = GoalFrom(r);
            if (r.Has("population") || r.Has("reserveFor") || r.Has("text")) Store.SaveGoal(goal);   // the goal given here is the city's goal now
            return Make(goal, r.Bool("fresh") ? null : Current, r.Bool("fresh") || Current == null ? "created" : "revised on request");
        }

        [Api("POST /geist/plan/revise", "Milestone revision: re-plan when due (population doubled since the last revision, a phase reached, goal changed) or with force=true. Built corridors keep their place and id; the changes go to the journal.", Args = "force (bool)")]
        object Revise(ApiRequest r)
        {
            G.RequireCity();
            var p = Current ?? throw new ApiException(404, "no master plan yet: POST /geist/plan");
            string due = PlanRevise.Due(p, MapSampler.Population(), Store.LoadGoal());
            if (due == null && !r.Bool("force")) return new { ok = true, revised = false, reason = "not due", p.revision };
            return Make(Store.LoadGoal() ?? p.goal, p, due ?? "forced");
        }

        static object Make(Goal goal, MasterPlan prev, string trigger)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var map = MapSampler.Sample();
            long sampleMs = sw.ElapsedMilliseconds;
            var res = PlanGenerator.Generate(map, goal, DateTime.UtcNow.ToString("s"), prev);
            var plan = prev == null ? res.plan : PlanRevise.Merge(prev, res.plan, c => PlanRevise.BuiltShare(map, c), map.population, trigger);
            Store.Save(plan);
            Store.Export(plan, map);
            s_Plan = null;
            var changes = plan.revisions.Last().changes;
            Log(new JournalEntry
            {
                kind = JournalKinds.Plan, title = prev == null ? $"master plan created for {goal.population:N0} (room for {goal.reserveFor:N0})" : $"master plan revision {plan.revision}: {trigger}",
                reason = string.Join("; ", changes), refs = new JournalRefs { planRevision = plan.revision }, tags = new List<string> { "plan" },
            });
            if (prev != null)
                EventBus.Shared.Raise(EventTypes.PlanRevisionDue, $"master plan revised ({trigger}): revision {plan.revision}", value: map.population,
                    data: JObject.FromObject(new { plan.revision, trigger, changes }));
            return new
            {
                ok = true, plan.revision, trigger, notes = res.notes, changes, file = Store.PlanPath, html = Store.HtmlPath,
                districts = plan.districts.Count, corridors = plan.corridors.Count, sites = plan.sites.Count, phases = plan.phases,
                center = plan.basis.center, windTowards = Geo.Compass(P2.Of(plan.basis.wind)), ms = new { sample = sampleMs, total = sw.ElapsedMilliseconds },
            };
        }

        [Api("POST /geist/plan/blocked", "Internal: the answer (422 + conflicts) for a build request the master plan blocked (geist.planEnforce). Not for direct use.")]
        object Blocked(ApiRequest r) => PlanHook.Blocked(r);

        [Api("POST /geist/plan/check", "Does a planned build action fit the master plan? Give the action as path + args (as you would POST it). verdict ok | warn | block with conflicts (rule corridor | site | hierarchy | leeward | district-role | phase, severity, reason, planRef). Block = a placed building in a corridor's kept-free width or a reserved site; the rest warns. Build actions are also checked automatically while geist.enabled (enforced only with geist.planEnforce).", Args = "path (e.g. /build/place); args (object)")]
        object Check(ApiRequest r)
        {
            G.RequireCity();
            var p = Current; if (p == null) return new PlanCheckResult { summary = "no master plan yet: nothing to check against" };
            return PlanCheck.Check(p, r.Require("path"), r.Token("args") as JObject ?? new JObject(), MapSampler.Population());
        }

        [Api("GET /geist/plan/at", "What the master plan says about a point: district (name, role, phase), corridors whose kept-free width covers it, sites around it.", Args = "x, z")]
        object At(ApiRequest r)
        {
            G.RequireCity();
            var p = Current ?? throw new ApiException(404, "no master plan yet: POST /geist/plan");
            var at = new P2(r.RequireFloat("x"), r.RequireFloat("z"));
            return new
            {
                district = p.districts.Where(d => Geo.InPolygon(at, d.polygon.Select(P2.Of).ToList())).Select(d => new { d.id, d.name, d.role, d.density, d.phase, d.why }).FirstOrDefault(),
                corridors = p.corridors.Select(c => new { c, d = Geo.PolyDist(at, c.points.Select(P2.Of).ToList(), out _) }).Where(x => x.d < x.c.reserve / 2 + 30)
                    .Select(x => new { x.c.id, x.c.kind, x.c.phase, x.c.reserve, distance = Math.Round(x.d), inside = x.d < x.c.reserve / 2, x.c.prefab, x.c.upgradeTo, x.c.why }).ToList(),
                sites = p.sites.Where(s => P2.Dist(at, P2.Of(s.at)) < s.radius + 50).Select(s => new { s.id, s.kind, s.phase, s.radius, distance = Math.Round(P2.Dist(at, P2.Of(s.at))), s.why }).ToList(),
            };
        }

        [Api("POST /geist/plan/export", "Write the master plan as an HTML page (map with districts, corridors, sites, wind; phases, districts and revisions as tables) and return its path.")]
        object Export(ApiRequest r)
        {
            G.RequireCity();
            var p = Current ?? throw new ApiException(404, "no master plan yet: POST /geist/plan");
            return new { html = Store.Export(p, MapSampler.Sample()) };
        }

        [Api("GET /geist/plan/input", "The map as the planner sees it (MapInput: 128 m raster of height, water, tile ownership, resources, built cells; highways/rail; outside connections; wind). For fixtures and debugging; large.", Args = "cell (m, default 128)")]
        object Input(ApiRequest r) { G.RequireCity(); return MapSampler.Sample(r.Float("cell", 128)); }

        // ---------- goal ----------
        [Api("GET /geist/goal", "The goal of the loaded city (Mods/ClaudeCity/geist/goal/<city>.json): text, target population, reserveFor, bounds (minHappiness, moneyStable, minMoney). 404 when none is set.")]
        object GetGoal(ApiRequest r) { G.RequireCity(); return Store.LoadGoal() ?? throw new ApiException(404, "no goal set for this city: POST /geist/goal"); }

        [Api("POST /geist/goal", "Set the goal of the loaded city (Contracts.Goal). The master plan copies it when it is made; a changed goal makes a plan revision due. Logged to the journal.", Args = "text, population, reserveFor, speed, bounds {minHappiness, moneyStable, minMoney}")]
        object SetGoal(ApiRequest r)
        {
            G.RequireCity();
            var g = r.Args.ToObject<Goal>(); if (g.bounds == null) g.bounds = new Bounds();
            if (g.population == null && string.IsNullOrEmpty(g.text)) throw new ApiException(400, "give at least text or population");
            Store.SaveGoal(g);
            Log(new JournalEntry { kind = JournalKinds.Goal, title = g.text ?? $"{g.population:N0} residents", reason = $"population {g.population}, reserve {g.reserveFor}, happiness >= {g.bounds.minHappiness}, money stable {g.bounds.moneyStable}" });
            return g;
        }

        static Goal GoalFrom(ApiRequest r)
        {
            var g = Store.LoadGoal() ?? new Goal { population = 10000, reserveFor = 250000 };
            if (r.Has("population")) g.population = r.Int("population");
            if (r.Has("reserveFor")) g.reserveFor = r.Int("reserveFor");
            if (r.Has("text")) g.text = r.Str("text");
            g.population = PlanRevise.Pop(g); g.reserveFor = PlanRevise.Reserve(g);
            return g;
        }

        // ---------- journal ----------
        [Api("GET /geist/journal", "The planner journal, newest first (goal, decisions with reasons, experiments with measured results, plan revisions, compacted lessons). Filter by place (x, z, radius or entity), issueType (or domain), kind (comma list), action (endpoint or generator), since/until (ISO time), text.", Args = "x, z, radius (default 200), entity, issueType, kind, action, since, until, text, limit (default 50), lessons (default true)")]
        object GetJournal(ApiRequest r)
        {
            G.RequireCity();
            var q = new JournalQuery
            {
                at = r.Has("x") ? new P2(r.Float("x"), r.Float("z")) : (P2?)null, radius = r.Float("radius", 200), entity = r.Str("entity"),
                issueType = r.Str("issueType"), kind = r.Str("kind"), actionPath = r.Str("action"), text = r.Str("text"), limit = r.Int("limit", 50), lessons = r.Bool("lessons", true),
            };
            if (r.Has("since")) q.since = Time(r.Str("since")); if (r.Has("until")) q.until = Time(r.Str("until"));
            return Journal.Query(q);
        }

        [Api("POST /geist/journal", "Append a journal entry (Contracts.JournalEntry; kind and title required; id, time, gameTime, population are filled in). Results of an experiment come as a new entry with refs.experiment.", Args = "JournalEntry fields")]
        object PostJournal(ApiRequest r)
        {
            G.RequireCity();
            try { return Log(r.Args.ToObject<JournalEntry>()); } catch (ArgumentException e) { throw new ApiException(400, e.Message); }
        }

        [Api("GET /geist/journal/tried", "What has already been tried at this place? Per measure (action endpoint or generator): count, last outcome with its metric numbers, population then, whether the situation changed measurably since (population +50 % or metric 20 % off the old baseline), and advice (don't repeat / may retry / kept).", Args = "x, z, radius (default 60), entity, action, metric (current value of the result metric, optional)")]
        object Tried(ApiRequest r)
        {
            G.RequireCity();
            return Journal.Tried(new P2(r.RequireFloat("x"), r.RequireFloat("z")), r.Float("radius", 60), MapSampler.Population(), r.Str("entity"), r.Str("action"), r.OptFloat("metric"));
        }

        [Api("POST /geist/journal/compact", "Compact the journal now: all but the newest raw lines (goals and plan entries stay) move to the archive file and fold into lessons per place, issue type and measure. Runs by itself above 2000 lines.")]
        object Compact(ApiRequest r) { G.RequireCity(); return Journal.Compact(); }

        [Api("POST /geist/journal/import", "Import the traffic doctor's history (traffic-fix steps in issues.jsonl, with before/after badness and kept/rolled back) into this city's journal as experiments, one per changed junction. Skips what was imported before. Only for the city those fixes were made in.", Args = "since (ISO time, optional)")]
        object Import(ApiRequest r)
        {
            G.RequireCity();
            DateTime? since = r.Has("since") ? Time(r.Str("since")) : (DateTime?)null;
            var have = new HashSet<string>(Journal.Entries().Where(e => e.tags != null && e.tags.Contains("imported")).Select(e => e.time + "|" + e.action?.generator + "|" + e.at?.x + "," + e.at?.z));
            int added = 0, seen = 0;
            foreach (var line in File.Exists(Issues.FilePath) ? File.ReadLines(Issues.FilePath) : Enumerable.Empty<string>())
            {
                if (!line.Contains("\"traffic-fix\"")) continue;
                JObject j; try { j = JObject.Parse(line); } catch { continue; }
                foreach (var e in LegacyImport.FromTrafficFix(j))
                {
                    seen++;
                    if (since.HasValue && JournalStore.TryTime(e.time, out var t) && t < since.Value) continue;
                    if (!have.Add(e.time + "|" + e.action?.generator + "|" + e.at?.x + "," + e.at?.z)) continue;
                    e.population = -1;   // unknown back then
                    Journal.Append(e, 0, e.gameTime); added++;
                }
            }
            return new { ok = true, added, seen, total = Journal.Entries().Count };
        }

        static DateTime Time(string s) => JournalStore.TryTime(s, out var t) ? t : throw new ApiException(400, $"not a time: {s}");

        // ---------- milestone revisions ----------
        static float s_NextCheck;
        /// <summary>From the update hook: every ~2 min while idle, revise the plan when a milestone is reached (only while geist.enabled and a plan exists).</summary>
        public static void Tick(bool busy)
        {
            // caches for the plan check on the HTTP thread (PlanHook), refreshed about once a second
            if (UnityEngine.Time.frameCount % 60 == 0)
                try { if (G.CityLoaded) { PlanHook.Plan = Current; PlanHook.Population = MapSampler.Population(); } else PlanHook.Plan = null; }
                catch (Exception e) { Mod.Log.Warn("geist plan cache: " + e.Message); }
            if (busy || UnityEngine.Time.realtimeSinceStartup < s_NextCheck) return;
            s_NextCheck = UnityEngine.Time.realtimeSinceStartup + 120;
            try
            {
                if (!GeistSettings.IsEnabled || !G.CityLoaded) return;
                var p = Current; if (p == null) return;
                string due = PlanRevise.Due(p, MapSampler.Population(), Store.LoadGoal());
                if (due != null) Make(Store.LoadGoal() ?? p.goal, p, due);
            }
            catch (Exception e) { Mod.Log.Warn("geist plan revision: " + e.Message); }
        }
    }
}
