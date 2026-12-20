using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Colossal.UI.Binding;
using Game.Simulation;
using Game.UI.InGame;
using Unity.Entities;

namespace ClaudeCity.Core
{
    /// <summary>
    /// Things a player does without thinking: dismiss "milestone reached" / "signature building unlocked" popups after
    /// viewers had a moment to see them (and remember what was unlocked), and run the simulation at full speed while
    /// Claude is idle.
    /// </summary>
    public static class AutoPilot
    {
        // Every habit is off until a client turns it on (POST /autopilot): installed alone, the mod never acts by itself.
        public static bool AutoSpeed = false;
        public static int Measuring;   // > 0 while a traffic measurement runs: always full speed
        public static float IdleSpeed = 8f, WorkSpeed = 1f, IdleDelaySeconds = 2f;
        public static bool AutoDismissPopups = false;
        public static float PopupHoldSeconds = 6f;

        public struct Event { public int seq; public string time; public string type; public string text; public string prefab; }
        static readonly List<Event> s_Events = new List<Event>();
        static int s_Seq;
        public static void Add(string type, string text, string prefab = null)
        {
            var date = "";
            try { date = G.Sys<TimeSystem>().GetCurrentDateTime().ToString("yyyy-MM-dd HH:mm"); } catch { }
            s_Events.Add(new Event { seq = ++s_Seq, time = date, type = type, text = text, prefab = prefab });
            if (s_Events.Count > 200) s_Events.RemoveAt(0);
            Mod.Log.Info($"[event] {type}: {text}");
        }
        public static IEnumerable<Event> Since(int seq) => s_Events.Where(e => e.seq > seq);
        public static int LastSeq => s_Seq;

        /// <summary>Signature buildings that are unlocked but not placed yet (each can be built once).</summary>
        public static List<string> SignaturesToPlace()
        {
            var res = new List<string>(); var em = G.EM;
            foreach (var (name, e, p) in G.AllPrefabs())
                if (em.HasComponent<Game.Prefabs.SignatureBuildingData>(e) && !G.IsLocked(e) && !em.HasComponent<Game.Prefabs.PlacedSignatureBuildingData>(e)) res.Add(name);
            return res;
        }

        static float s_IdleSince = -1, s_MilestoneSeen = -1, s_SignatureSeen = -1;
        static Entity s_LastMilestone; static readonly HashSet<Entity> s_SeenSignatures = new HashSet<Entity>();
        static FieldInfo s_MilestoneBindingField, s_SignatureBindingField;
        static bool s_WorkSpeedApplied;

        public static void Update(bool busy)
        {
            if (!G.CityLoaded) { s_IdleSince = -1; return; }
            float now = UnityEngine.Time.realtimeSinceStartup;
            try { Perf.Begin(); Speed(busy, now); Perf.End("Speed"); } catch (Exception e) { Mod.Log.Warn("autospeed: " + e.Message); AutoSpeed = false; }
            try { Perf.Begin(); ClaudeCity.Coverage.PlopKeeper.Update(now); Perf.End("PlopKeeper"); } catch (Exception e) { Mod.Log.Warn("plop keeper: " + e.Message); }
            try { UiWatchdog(now); } catch { }
            try { ClaudeCity.Director.ShotSafety.Update(); } catch (Exception e) { Mod.Log.Warn("shot safety: " + e.Message); }
            try { Perf.Begin(); Popups(now); Perf.End("Popups"); } catch (Exception e) { Mod.Log.Warn("popups: " + e.Message); AutoDismissPopups = false; }
            try { Perf.Begin(); AutoSave(busy, now); Perf.End("AutoSave"); } catch (Exception e) { Mod.Log.Warn("autosave: " + e.Message); s_SaveAt = now + 600; }
            try { Perf.Begin(); Audit(busy, now); Perf.End("Audit"); } catch (Exception e) { Mod.Log.Warn("audit: " + e.Message); s_AuditAt = now + 600; }
            // one project at a time: while one is open the autopilot's own building work waits (audits still run)
            if (Project == null) {
            try { Perf.Begin(); Districts(busy, now); Perf.End("Districts"); } catch (Exception e) { Mod.Log.Warn("auto districts: " + e.Message); s_DistrictAt = now + 1800; }
            try { Perf.Begin(); TrafficHabit(busy, now); Perf.End("TrafficHabit"); } catch (Exception e) { Mod.Log.Warn("auto traffic: " + e.Message); s_TrafficAt = now + 1800; }
            }
        }

        /// <summary>Every ~10 min, after 2 idle minutes: when a built-up area of >= AutoDistrictMinCells zoned cells has no district,
        /// queue POST /build/district/auto like any other action (it waits behind actions that arrive first).</summary>
        public static bool AutoDistrict = false;
        public static float AutoDistrictEverySeconds = 600; public static int AutoDistrictMinCells = 150;
        static float s_DistrictAt = -1, s_LastBusy = -1;
        static void Districts(bool busy, float now)
        {
            if (busy || s_LastBusy < 0) { s_LastBusy = now; return; }
            // scheduled job "autoDistricts" (Stadtgeist: geist.replace.autoDistricts); the busy bookkeeping above stays, TrafficHabit needs it
            if (!AutoDistrict || now - s_LastBusy < 120 || Geist.GeistSettings.Replaces(Geist.GeistSettings.JobAutoDistricts)) return;
            if (s_DistrictAt < 0) s_DistrictAt = now + 180;
            if (now < s_DistrictAt) return;
            s_DistrictAt = now + AutoDistrictEverySeconds;
            var cells = Actions.DistrictAutoActions.Undistricted(out var centre);
            if (cells.Count < AutoDistrictMinCells) return;
            if (Actions.DistrictAutoActions.Plans(cells, centre, 1, 80, 0.3f, Actions.DistrictAutoActions.Avoid).Count == 0) return;   // new districts or extensions
            var q = typeof(ApiSystem).GetField("m_Incoming", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(ApiSystem.Instance) as System.Collections.Concurrent.ConcurrentQueue<ApiRequest>;
            if (q == null) { Mod.Log.Warn("auto districts: cannot queue actions"); AutoDistrict = false; return; }
            Mod.Log.Info($"autopilot: {cells.Count} zoned cells outside districts -> POST /build/district/auto");
            q.Enqueue(new ApiRequest("POST", "/build/district/auto", "", "{}"));
        }

        /// <summary>Every minute while idle: a city-wide traffic snapshot for the smoothed hotspot list. Every ~30 min after 2 idle
        /// minutes (never during a paused demolition): when earlier fixes need re-checking or a severe local hotspot has a step
        /// left, queue POST /traffic/monitor (re-measures fixed areas, follows up / escalates, else fixes the worst hotspot).</summary>
        public static bool AutoTraffic = false;
        public static float AutoTrafficEverySeconds = 1800;
        static float s_TrafficAt = -1, s_TrafficSampleAt = -1;
        static void TrafficHabit(bool busy, float now)
        {
            if (busy || PauseHold || s_LastBusy < 0 || Actions.TrafficDoctor.Busy) return;
            if (now >= s_TrafficSampleAt) { s_TrafficSampleAt = now + 60; Actions.TrafficDoctor.Sample(); }
            // scheduled job "autoTraffic" (Stadtgeist: geist.replace.autoTraffic); the snapshot above stays, it feeds /traffic/hotspots
            if (!AutoTraffic || now - s_LastBusy < 120 || Geist.GeistSettings.Replaces(Geist.GeistSettings.JobAutoTraffic)) return;
            if (s_TrafficAt < 0) s_TrafficAt = now + 600;
            if (now < s_TrafficAt) return;
            s_TrafficAt = now + AutoTrafficEverySeconds;
            var h = Actions.TrafficDoctor.AutoCandidate(Actions.TrafficDoctor.Severe, sample: false);
            if (h == null && Actions.TrafficDoctor.DeployedAreas().Count == 0) return;
            var q = typeof(ApiSystem).GetField("m_Incoming", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(ApiSystem.Instance) as System.Collections.Concurrent.ConcurrentQueue<ApiRequest>;
            if (q == null) { Mod.Log.Warn("auto traffic: cannot queue actions"); AutoTraffic = false; return; }
            Mod.Log.Info($"autopilot: traffic {(h != null ? $"hotspot {h.id} severity {h.severity}" : "re-check of fixed areas")} -> POST /traffic/monitor");
            q.Enqueue(new ApiRequest("POST", "/traffic/monitor", "", "{\"autoFix\":true}"));
        }

        /// <summary>Every few minutes while idle: check the city and journal problems that are new or got clearly worse.</summary>
        static float s_AuditAt = -1; static readonly Dictionary<string, int> s_AuditSeen = new Dictionary<string, int>();
        public static float AuditEverySeconds = 300;
        /// <summary>Let the audit fix what it finds (dangling pipes, buildings no road reaches, services citizens complain about).</summary>
        public static bool AuditFixes = false;
        /// <summary>Rotating safety saves ("Claude autosave 1..3"): every AutoSaveMinutes while idle, and before risky jobs.</summary>
        public static float AutoSaveMinutes = 0; static float s_SaveAt = -1; static int s_SaveSlot;
        public static string NextSaveName() => $"Claude autosave {(s_SaveSlot++ % 3) + 1}";
        static void AutoSave(bool busy, float now)
        {
            if (AutoSaveMinutes <= 0) return;
            if (s_SaveAt < 0) { s_SaveAt = now + AutoSaveMinutes * 60; return; }
            if (busy || now < s_SaveAt) return;
            s_SaveAt = now + AutoSaveMinutes * 60;
            var q = typeof(ApiSystem).GetField("m_Incoming", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(ApiSystem.Instance) as System.Collections.Concurrent.ConcurrentQueue<ApiRequest>;
            q?.Enqueue(new ApiRequest("POST", "/game/save", "", Newtonsoft.Json.JsonConvert.SerializeObject(new { name = NextSaveName() })));
        }

        /// <summary>Set while a big demolition runs: the sim stays paused and speed changes are refused until it ends.</summary>
        public static bool PauseHold;
        static readonly Dictionary<string, float> s_ChirpActed = new Dictionary<string, float>();
        static readonly HashSet<string> s_AccessTried = new HashSet<string>();
        /// <summary>Buildings whose access was tried this load (autopilot and Stadtgeist share it: once per building per load).</summary>
        public static HashSet<string> AccessTried => s_AccessTried;
        static void Audit(bool busy, float now)
        {
            if (busy || AuditEverySeconds <= 0) return;
            if (s_AuditAt < 0)
            {
                s_AuditAt = now + 60;
                // remember what earlier loads of this logic already reported, so a hot reload doesn't repeat it all
                try
                {
                    if (System.IO.File.Exists(Issues.FilePath))
                        foreach (var line in System.IO.File.ReadAllLines(Issues.FilePath))
                        {
                            var j = Newtonsoft.Json.Linq.JObject.Parse(line);
                            if ((string)j["kind"] != "audit" || !DateTime.TryParse((string)j["time"], out var t) || (DateTime.Now - t).TotalHours > 3) continue;
                            s_AuditSeen[(string)j["path"]] = (int)Newtonsoft.Json.Linq.JObject.Parse((string)j["response"])["count"];
                        }
                }
                catch (Exception e) { Mod.Log.Warn("audit history: " + e.Message); }
                return;
            }
            if (now < s_AuditAt) return;
            s_AuditAt = now + AuditEverySeconds;
            var findings = Query.AuditApi.Run();
            foreach (var f in findings)
            {
                string key = (string)f["key"]; int count = (int)f["count"];
                if (s_AuditSeen.TryGetValue(key, out var was) && count < was * 1.2f + 2) continue;
                s_AuditSeen[key] = count;
                Issues.Write(new Newtonsoft.Json.Linq.JObject { ["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), ["kind"] = "audit", ["path"] = key, ["response"] = Newtonsoft.Json.JsonConvert.SerializeObject(f) });
            }
            // the audit itself (journaling findings above) stays: it is a feeder of the Stadtgeist problem board
            // scheduled job "auditFixes" (Stadtgeist: geist.replace.auditFixes): pipe cleanup + road links to unreachable buildings
            if (!AuditFixes) return;
            if (!Geist.GeistSettings.Replaces(Geist.GeistSettings.JobAuditFixes))
            {
            // leftovers that serve nothing are removed right away
            if (Actions.PipeCleanup.Dangling().Count > 0) Queue("/build/pipes/cleanup");
            // big buildings with entrances that no road reaches: link / extend roads to them (once per building per load)
            foreach (var b in Actions.AccessConnect.BuildingsWithoutAccess()) if (s_AccessTried.Add(Ids.Of(b))) Queue("/build/connect-access", new { building = Ids.Of(b) });
            }
            // scheduled job "chirperServices" (Stadtgeist: geist.replace.chirperServices)
            if (Geist.GeistSettings.Replaces(Geist.GeistSettings.JobChirperServices)) return;
            // citizens complaining about a service in one place: grow that service there (upgrades first, else a new building)
            foreach (var f in findings.Where(f => ((string)f["key"]).StartsWith("chirper:") && f.TryGetValue("service", out var s) && s != null))
            {
                string svc = (string)f["service"];
                if (s_ChirpActed.TryGetValue(svc, out var at) && now - at < 7200) continue;   // ponytail: per-load memory, a reload may act once more
                var spot = (f["where"] as System.Collections.IEnumerable)?.Cast<object>().FirstOrDefault();
                if (spot == null) continue;
                var j = Newtonsoft.Json.Linq.JObject.FromObject(spot);
                s_ChirpActed[svc] = now;
                Mod.Log.Info($"autopilot: chirps about {svc} around ({j["x"]},{j["z"]}) -> POST /build/service/expand");
                Queue("/build/service/expand", new { service = svc, x = (float)j["x"], z = (float)j["z"] });
            }
        }

        /// <summary>The game UI (money, population...) must never stay hidden: a hide without a running cinematic shot is undone after 60 s.</summary>
        static float s_UiHiddenSince = -1, s_CamIdleSince = -1;
        static void UiWatchdog(float now)
        {
            var d = ClaudeCity.Director.DirectorSystem.Instance; if (d == null) return;
            var t = d.GetType();
            bool hidden = (bool)(t.GetField("m_UIHidden", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(d) ?? false);
            bool shot = t.GetField("m_Shot", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(d) != null;
            // the camera too: after an action the director keeps following its last target; give the camera back when idle
            bool acting = ApiSystem.Instance != null && ApiSystem.Instance.ActionRunning;
            if (!acting && !shot && d.CurrentMode == ClaudeCity.Director.DirectorSystem.Mode.Follow)
            {
                if (s_CamIdleSince < 0) s_CamIdleSince = now;
                else if (now - s_CamIdleSince > 8) { d.Release(); s_CamIdleSince = -1; Mod.Log.Info("autopilot: no action for 8 s - camera given back to the player"); }
            }
            else s_CamIdleSince = -1;
            if (!hidden || shot) { s_UiHiddenSince = -1; return; }
            if (s_UiHiddenSince < 0) { s_UiHiddenSince = now; return; }
            if (now - s_UiHiddenSince > 60) { d.SetUIHidden(false); s_UiHiddenSince = -1; Mod.Log.Info("autopilot: game UI was hidden for 60 s without a shot - shown again"); }
        }

        /// <summary>Queue an action like a request from outside (runs when the mod is free).</summary>
        /// <summary>The one project being worked on (null = none): the autopilot doesn't start its own work meanwhile.</summary>
        public static Newtonsoft.Json.Linq.JObject Project   // kept across hot reloads
        {
            get => AppDomain.CurrentDomain.GetData("claudecity.project") is string j ? Newtonsoft.Json.Linq.JObject.Parse(j) : null;
            set => AppDomain.CurrentDomain.SetData("claudecity.project", value?.ToString(Newtonsoft.Json.Formatting.None));
        }
        static readonly List<(string path, object args)> s_Held = new List<(string, object)>();

        public static void Queue(string path, object args = null)
        {
            if (Project != null) { if (!s_Held.Any(h => h.path == path)) s_Held.Add((path, args)); return; }   // runs when the project closes
            Enqueue(path, args);
        }
        /// <summary>Close the project: held autopilot work runs now.</summary>
        public static List<string> ReleaseHeld() { var l = s_Held.ToList(); s_Held.Clear(); foreach (var h in l) Enqueue(h.path, h.args); return l.Select(h => h.path).ToList(); }
        static void Enqueue(string path, object args)
        {
            var q = typeof(ApiSystem).GetField("m_Incoming", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(ApiSystem.Instance) as System.Collections.Concurrent.ConcurrentQueue<ApiRequest>;
            q?.Enqueue(new ApiRequest("POST", path, "", Newtonsoft.Json.JsonConvert.SerializeObject(args ?? new { })));
        }

        static void Speed(bool busy, float now)
        {
            if (!AutoSpeed || !Player.AllowTimeAndWeather) return;   // the player keeps the speed (options)
            var sim = G.Sys<SimulationSystem>();
            if (sim == null || sim.selectedSpeed <= 0f) return;      // respect a pause (player, or a planned stop)
            if (Measuring > 0) busy = false;
            if (ClaudeCity.Director.ShotSafety.CleanShotPlaying)   // cinematic shots run at real speed (playtest feedback)
            {
                s_IdleSince = -1; s_WorkSpeedApplied = false;
                if (sim.selectedSpeed != 1f) { Mod.Log.Info("autopilot: cinematic shot -> speed 1"); sim.selectedSpeed = 1f; }
                return;
            }
            if (busy)
            {
                s_IdleSince = -1;
                if (!s_WorkSpeedApplied && WorkSpeed > 0 && sim.selectedSpeed != WorkSpeed) { Mod.Log.Info($"autopilot: action -> speed {WorkSpeed}"); sim.selectedSpeed = WorkSpeed; }
                s_WorkSpeedApplied = true;
                return;
            }
            s_WorkSpeedApplied = false;
            if (s_IdleSince < 0) s_IdleSince = now;
            if (now - s_IdleSince >= IdleDelaySeconds && sim.selectedSpeed < IdleSpeed) { Mod.Log.Info($"autopilot: idle -> speed {IdleSpeed}"); sim.selectedSpeed = IdleSpeed; }
        }

        static void Popups(float now)
        {
            var ms = G.Sys<MilestoneUISystem>();
            if (ms != null)
            {
                s_MilestoneBindingField = s_MilestoneBindingField ?? typeof(MilestoneUISystem).GetField("m_UnlockedMilestoneBinding", BindingFlags.Instance | BindingFlags.NonPublic);
                var b = s_MilestoneBindingField?.GetValue(ms) as ValueBinding<Entity>;
                var m = b?.value ?? Entity.Null;
                if (m != Entity.Null)
                {
                    if (m != s_LastMilestone)
                    {
                        s_LastMilestone = m; s_MilestoneSeen = now;
                        Add("milestone", $"Milestone reached: {G.PrefabName(m) ?? m.ToString()}", G.PrefabName(m));
                    }
                    if (AutoDismissPopups && now - s_MilestoneSeen >= PopupHoldSeconds)
                    {
                        b.Update(Entity.Null);
                        s_LastMilestone = Entity.Null;
                    }
                }
            }
            var sg = G.Sys<SignatureBuildingUISystem>();
            if (sg != null)
            {
                s_SignatureBindingField = s_SignatureBindingField ?? typeof(SignatureBuildingUISystem).GetField("m_UnlockSignaturesBinding", BindingFlags.Instance | BindingFlags.NonPublic);
                var b = s_SignatureBindingField?.GetValue(sg) as ValueBinding<List<Entity>>;
                var list = b?.value;
                if (list != null && list.Count > 0)
                {
                    if (s_SignatureSeen < 0) s_SignatureSeen = now;
                    foreach (var e in list)
                        if (s_SeenSignatures.Add(e)) Add("signature-unlocked", $"Signature building unlocked: {G.PrefabName(e)} - place it with build_place", G.PrefabName(e));
                    if (AutoDismissPopups && now - s_SignatureSeen >= PopupHoldSeconds)
                    {
                        sg.ClearUnlockedSignature();
                        s_SignatureSeen = -1;
                    }
                }
                else s_SignatureSeen = -1;
            }
        }
    }
}
