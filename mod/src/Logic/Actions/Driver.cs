using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ClaudeCity.Core;
using ClaudeCity.Director;
using ClaudeCity.Input;
using Game.Common;
using Game.Notifications;
using Game.Prefabs;
using Game.Tools;
using Game.UI.InGame;
using HarmonyLib;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    /// <summary>What the game's validation says about the current tool preview.</summary>
    public sealed class Feedback
    {
        public sealed class Issue { public string type, severity, advice, blocker, blockerPrefab; public float3 at; }
        public List<Issue> errors = new List<Issue>(), warnings = new List<Issue>();
        public int cost;
        public bool applyAllowed;
        public bool Ok => errors.Count == 0 && applyAllowed;
        public string Summary()
        {
            if (Ok) return warnings.Count == 0 ? "ok" : "ok with warnings: " + string.Join("; ", warnings.Select(w => w.type + (w.blockerPrefab != null ? $" ({w.blockerPrefab})" : "")));
            if (errors.Count == 0) return "the game does not allow applying here yet (no valid preview)";
            return string.Join("; ", errors.Select(e => e.type + (e.blockerPrefab != null ? $" with {e.blockerPrefab} {e.blocker}" : "") + $" at ({e.at.x:0},{e.at.z:0})" + (e.advice != null ? $" -> {e.advice}" : "")));
        }
    }

    /// <summary>Building blocks for driving the real game tools with the virtual mouse, visibly.</summary>
    public static class Driver
    {
        public const int SettleFrames = 4;

        static readonly MethodInfo s_SelectAsset = AccessTools.Method(typeof(ToolbarUISystem), "SelectAsset", new[] { typeof(Entity), typeof(bool) });
        static readonly MethodInfo s_SelectToolMode = AccessTools.Method(typeof(ToolUISystem), "SelectToolMode", new[] { typeof(int) });

        public static IEnumerator Begin()
        {
            G.RequireCity();
            // never cut away from a cinematic shot that is still playing
            var dir = Director.DirectorSystem.Instance;
            if (dir != null && dir.ShotPlaying)
                yield return new WaitUntil(() => !dir.ShotPlaying, 45f);
            if (!VirtualInput.Active)
            {
                var cam = G.Sys<Game.Rendering.CameraUpdateSystem>().activeCameraController;
                if (cam != null) VirtualInput.MoveTo(cam.pivot);
                VirtualInput.Activate();
                yield return new WaitFrames(2);
            }
        }

        /// <summary>Leave the tool like a player would (back to the default tool) and release the mouse.</summary>
        public static IEnumerator End(bool keepTool = false)
        {
            VirtualInput.ReleaseAll();
            yield return new WaitFrames(2);
            if (!keepTool) G.Tools.activeTool = G.Sys<DefaultToolSystem>();
            // close any info panel the action opened (lot editing, moving, upgrades) so it doesn't block the view
            if (!keepTool) G.Tools.selected = Entity.Null;
            yield return new WaitFrames(2);
            VirtualInput.Deactivate();
        }

        /// <summary>Select an asset exactly like clicking it in the build menu (menu, category and tool open on screen).</summary>
        public static IEnumerator SelectPrefab(PrefabBase prefab, JobContext ctx, bool allowLocked = false)
        {
            // let the camera arrive over the work area first, so viewers see where we are about to build
            var dirc = Director.DirectorSystem.Instance;
            if (dirc != null && dirc.AutoFollow && !dirc.FollowSettled)
            {
                yield return new WaitUntil(() => dirc.FollowSettled, 2.5f);
                yield return new WaitSeconds(0.35f);
            }
            var e = G.EntityOf(prefab);
            if (!allowLocked && G.IsLocked(e))
                throw new ApiException(403, $"'{prefab.name}' is still locked. {Query.ProgressionApi.WhyLocked(e)}");
            bool viaUI = false;
            try
            {
                var tb = G.World.GetExistingSystemManaged<ToolbarUISystem>();
                if (tb != null && s_SelectAsset != null && !(prefab is AreaPrefab)) { s_SelectAsset.Invoke(tb, new object[] { e, true }); viaUI = true; }
            }
            catch (Exception ex) { ctx.Note("toolbar select failed, using direct activation: " + ex.Message); }
            if (!viaUI || G.Tools.activePrefab != prefab) G.Tools.ActivatePrefabTool(prefab);
            // (the object tool in upgrade mode doesn't report its prefab through GetPrefab, so check it directly)
            var wait = new WaitUntil(() => G.Tools.activePrefab == prefab || (G.Tools.activeTool?.GetPrefab() == prefab) || (G.Tools.activeTool is ObjectToolSystem ot && ot.prefab == prefab), 3);
            yield return wait;
            if (wait.TimedOut) throw new ApiException(500, $"the game did not activate a tool for '{prefab.name}' (active tool: {G.Tools.activeTool?.toolID})");
            yield return new WaitSeconds(0.35f);   // let the viewer see the menu/tool panel open
            yield return new WaitFrames(3);
        }

        /// <summary>Change the active tool's mode and update the on-screen mode buttons.</summary>
        public static void SetToolMode(int modeIndex)
        {
            try
            {
                var ui = G.World.GetExistingSystemManaged<ToolUISystem>();
                if (ui != null && s_SelectToolMode != null) { s_SelectToolMode.Invoke(ui, new object[] { modeIndex }); return; }
            }
            catch (Exception e) { Mod.Log.Warn("SelectToolMode: " + e.Message); }
        }

        /// <summary>Glide the virtual mouse to a point at a human-ish speed (camera follows), then let the preview settle.</summary>
        public static IEnumerator Glide(float3 to, float speedMps = 0, bool ground = true)
        {
            if (ground) to.y = G.TerrainHeight(to.x, to.z);
            float3 from = VirtualInput.Target;
            float dist = math.distance(from.xz, to.xz);
            // a long way off (e.g. the cursor is still where the last action was): don't sweep across the map - the
            // camera follows the cursor and would be dragged back and forth. Pop the cursor in next to the target.
            if (dist > 200f)
            {
                var near = to - new float3(math.normalizesafe((to - from).xz).x, 0, math.normalizesafe((to - from).xz).y) * 40f;
                if (ground) near.y = G.TerrainHeight(near.x, near.z);
                VirtualInput.MoveTo(near);
                from = near; dist = 40f;
            }
            if (speedMps <= 0) speedMps = math.clamp(dist * 1.2f, 120f, 900f);
            float dur = Pacing.TimeScale <= 0.01f ? 0 : math.min(2.5f, dist / speedMps) * Pacing.TimeScale;
            float start = UnityEngine.Time.realtimeSinceStartup;
            while (dur > 0)
            {
                float t = (UnityEngine.Time.realtimeSinceStartup - start) / dur;
                if (t >= 1) break;
                float e = 0.5f - 0.5f * math.cos(math.PI * t);
                var p = math.lerp(from, to, e);
                if (ground) p.y = G.TerrainHeight(p.x, p.z);
                VirtualInput.MoveTo(p);
                DirectorSystem.Instance?.NudgeFollow(p);
                yield return null;
            }
            VirtualInput.MoveTo(to);
            yield return new WaitFrames(SettleFrames);
        }

        /// <summary>Move the mouse along a path while a button is held (drags, painting) in small steps.</summary>
        public static IEnumerator Drag(IList<float3> path, float stepMeters = 12f, float speedMps = 220f)
        {
            for (int i = 1; i < path.Count; i++)
            {
                float3 a = path[i - 1], b = path[i]; float d = math.distance(a.xz, b.xz);
                int n = math.max(1, (int)(d / stepMeters));
                for (int k = 1; k <= n; k++)
                {
                    var p = math.lerp(a, b, k / (float)n); p.y = G.TerrainHeight(p.x, p.z);
                    VirtualInput.MoveTo(p);
                    DirectorSystem.Instance?.NudgeFollow(p);
                    yield return new WaitFrames(2);
                    if (Pacing.TimeScale > 0.01f) yield return new WaitSeconds(stepMeters / speedMps);
                }
            }
            yield return new WaitFrames(SettleFrames);
        }

        public static IEnumerator Click(Btn b = Btn.Apply)
        {
            VirtualInput.Click(b);
            yield return new WaitFrames(3);
        }

        /// <summary>
        /// Click apply only if the game accepts it right now; otherwise throw a precise explanation of what blocks it
        /// (so the AI can adapt instead of blindly retrying).
        /// </summary>
        public static IEnumerator ClickChecked(JobContext ctx, string what, Btn b = Btn.Apply, float waitValidSeconds = 1.5f)
        {
            var wait = new WaitUntil(() => (b == Btn.Apply ? VirtualInput.ApplyAllowed : VirtualInput.SecondaryAllowed) && Read().errors.Count == 0, waitValidSeconds);
            yield return wait;
            var fb = Read();
            bool allowed = b == Btn.Apply ? VirtualInput.ApplyAllowed : VirtualInput.SecondaryAllowed;
            if (!allowed || fb.errors.Count > 0)
                throw new ApiException(422, $"cannot {what}: {fb.Summary()}", fb);
            if (!ctx.AllowDemolish)
            {
                var victims = fb.warnings.Where(w => w.type == "OverlapExisting" && w.blocker != null && IsRealBuilding(w.blocker)).Select(w => $"{w.blockerPrefab} {w.blocker}").Distinct().ToList();
                if (victims.Count > 0)
                    throw new ApiException(422, $"cannot {what}: it would demolish existing buildings ({string.Join(", ", victims)}). Shift the route/spot, or pass allowDemolish=true if that is intended.", fb);
            }
            int growables = fb.warnings.Count(w => w.type == "OverlapExisting" && w.blocker != null && !IsRealBuilding(w.blocker) && IsAnyBuilding(w.blocker));
            if (growables > 0) ctx.Note($"{what}: replaces {growables} zoned building(s) (they regrow elsewhere)");
            var other = fb.warnings.Where(w => !(w.type == "OverlapExisting" && w.blocker != null && IsAnyBuilding(w.blocker))).ToList();
            if (other.Count > 0) ctx.Note($"{what}: warnings " + string.Join("; ", other.Select(w => w.type).Distinct()));
            VirtualInput.Click(b);
            yield return new WaitFrames(3);
        }


        /// <summary>A building the player placed (service, power plant, landmark, park...). Zoned growables (houses, shops,
        /// offices, factories that spawn on zoning) are NOT protected: roads and buildings may replace them freely.</summary>
        public static bool IsRealBuilding(string id)
        {
            try { var e = Ids.Parse(id); return IsProtected(e); } catch { return false; }
        }
        static bool IsAnyBuilding(string id) { try { var e = Ids.Parse(id); return G.EM.Exists(e) && G.EM.HasComponent<Game.Buildings.Building>(e); } catch { return false; } }
        public static bool IsProtected(Entity e)
        {
            var em = G.EM;
            if (!em.Exists(e) || !em.HasComponent<Game.Buildings.Building>(e)) return false;
            return !IsGrowable(e);
        }
        public static bool IsGrowable(Entity e)
        {
            var pf = G.PrefabOf(e);
            return pf != Entity.Null && G.EM.HasComponent<Game.Prefabs.SpawnableBuildingData>(pf);
        }

        /// <summary>Like ClickChecked but reports failure through a callback instead of aborting the coroutine, so callers can clean up.</summary>
        public static IEnumerator ClickCheckedSafe(JobContext ctx, string what, Action<Exception> onFail, Btn b = Btn.Apply)
        {
            var inner = ClickChecked(ctx, what, b);
            while (true)
            {
                object cur;
                try { if (!inner.MoveNext()) yield break; cur = inner.Current; }
                catch (Exception e) { onFail(e); yield break; }
                yield return cur;
            }
        }

        // ---------------------------------------------------------------------------------------------
        static EntityQuery s_IconQuery, s_ErrorQuery, s_TempQuery;
        /// <summary>Read the validation state of the current tool preview (errors with blockers, warnings, cost).</summary>
        public static Feedback Read()
        {
            var em = G.EM;
            if (s_IconQuery == default)
            {
                s_IconQuery = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Icon>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<PrefabRef>() }, None = new[] { ComponentType.ReadOnly<Deleted>() } });
                s_ErrorQuery = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Error>() }, None = new[] { ComponentType.ReadOnly<Deleted>() } });
                s_TempQuery = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Temp>() }, None = new[] { ComponentType.ReadOnly<Deleted>() } });
            }
            var fb = new Feedback { applyAllowed = VirtualInput.ApplyAllowed };
            using (var icons = s_IconQuery.ToEntityArray(Allocator.Temp))
                foreach (var ie in icons)
                {
                    var prefab = em.GetComponentData<PrefabRef>(ie).m_Prefab;
                    if (!em.HasComponent<ToolErrorData>(prefab)) continue;
                    var icon = em.GetComponentData<Icon>(ie);
                    var type = em.GetComponentData<ToolErrorData>(prefab).m_Error;
                    var issue = new Feedback.Issue { type = type.ToString(), at = icon.m_Location, advice = Advice(type) };
                    if (em.HasComponent<Target>(ie))
                    {
                        var t = em.GetComponentData<Target>(ie).m_Target;
                        if (t != Entity.Null && em.Exists(t)) { issue.blocker = Ids.Of(t); issue.blockerPrefab = G.NameOfPrefabOf(t); }
                    }
                    if (icon.m_Priority >= IconPriority.MajorProblem) { issue.severity = "error"; fb.errors.Add(issue); }
                    else { issue.severity = "warning"; fb.warnings.Add(issue); }
                }
            // errors without icons (rare) still block
            if (fb.errors.Count == 0 && !s_ErrorQuery.IsEmptyIgnoreFilter)
                using (var errs = s_ErrorQuery.ToEntityArray(Allocator.Temp))
                    foreach (var e in errs.Take(5))
                        fb.errors.Add(new Feedback.Issue { type = "Error", severity = "error", blocker = Ids.Of(e), blockerPrefab = G.NameOfPrefabOf(e), at = Positions.Of(e) });
            using (var temps = s_TempQuery.ToComponentDataArray<Temp>(Allocator.Temp))
                foreach (var t in temps) fb.cost += t.m_Cost;
            return fb;
        }

        public static string Advice(ErrorType t)
        {
            switch (t)
            {
                case ErrorType.OverlapExisting: return "something already occupies this space (see blocker); move/shift, pick another spot, or demolish the blocker first";
                case ErrorType.NotEnoughMoney: return "not enough money; wait for income, take a loan, or build something cheaper";
                case ErrorType.InWater: return "cannot be placed in water";
                case ErrorType.SteepSlope: return "terrain too steep; shorten the segment, follow the contour, or use a different route";
                case ErrorType.TightCurve: return "curve too tight; use wider curves or more control points";
                case ErrorType.ShortDistance: return "segment/points too close; use longer segments";
                case ErrorType.LongDistance: return "too far (e.g. lot node too far from its building, or segment too long)";
                case ErrorType.ExceedsCityLimits: return "outside the owned map tiles; buy the tile first";
                case ErrorType.AlreadyExists: return "a unique building of this type already exists";
                case ErrorType.InvalidShape: return "invalid polygon (self-intersection or points too close to an edge)";
                case ErrorType.NoRoadAccess: return "needs a road connection; place it facing a road";
                case ErrorType.NotOnShoreline: return "must be placed on the shoreline";
                case ErrorType.NoWater: return "needs water here";
                case ErrorType.NoGroundWater: return "no groundwater here (check the groundwater map)";
                case ErrorType.LowElevation: return "elevation too low for this crossing; raise the road or use a bridge";
                case ErrorType.NotEnoughClearance: return "not enough vertical clearance above/below another road";
                case ErrorType.SmallArea: return "area too small; make it larger";
                case ErrorType.AlreadyUpgraded: return "this upgrade is already installed";
                case ErrorType.ExceedsLotLimits: return "outside the allowed lot area";
                default: return null;
            }
        }
    }

    public static class Positions
    {
        public static float3 Of(Entity e)
        {
            var em = G.EM;
            if (em.HasComponent<Game.Objects.Transform>(e)) return em.GetComponentData<Game.Objects.Transform>(e).m_Position;
            if (em.HasComponent<Game.Net.Curve>(e)) return Colossal.Mathematics.MathUtils.Position(em.GetComponentData<Game.Net.Curve>(e).m_Bezier, 0.5f);
            if (em.HasComponent<Game.Net.Node>(e)) return em.GetComponentData<Game.Net.Node>(e).m_Position;
            return default;
        }
    }
}
