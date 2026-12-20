using System;
using System.Collections.Generic;
using System.Reflection;
using ClaudeCity.Core;
using ClaudeCity.Query;
using Colossal.Mathematics;
using Game.Buildings;
using Game.Prefabs;
using Game.Rendering;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Director
{
    /// <summary>Rules for every cinematic shot (playtest feedback): the camera never flies into a building or the ground,
    /// world icons / street and district names / overlays are hidden while a clean (hideUI) shot plays, and the
    /// simulation runs at speed 1 during it.</summary>
    public static class ShotSafety
    {
        public const float SideMargin = 3f, TopMargin = 5f, GroundMargin = 2.5f;   // street shots run 8 m from facades

        public sealed class Hit { public float t; public float3 pos; public string what, id; public float needY; }

        /// <summary>First point of the shot's path that is inside a building (footprint + SideMargin, below roof + TopMargin)
        /// or closer than GroundMargin to the terrain; null when the whole path is clear.</summary>
        public static Hit Check(Shot s, int samples = 160)
        {
            var em = G.EM;
            var boxes = new Dictionary<Entity, (Game.Objects.Transform tr, Bounds3 b)>();
            for (int i = 0; i <= samples; i++)
            {
                float t = i / (float)samples;
                s.Eval(t, out var p, out _, out _);
                float ground = G.TerrainHeight(p.x, p.z);
                if (p.y < ground + GroundMargin) return new Hit { t = t, pos = p, what = "terrain", needY = ground + GroundMargin };
                foreach (var e in Scan.Objects(p.xz, 90))
                {
                    if (!boxes.TryGetValue(e, out var box))
                    {
                        box = default;
                        if (em.HasComponent<Building>(e) && em.HasComponent<Game.Objects.Transform>(e))
                        {
                            var pf = G.PrefabOf(e);
                            if (em.HasComponent<ObjectGeometryData>(pf)) box = (em.GetComponentData<Game.Objects.Transform>(e), em.GetComponentData<ObjectGeometryData>(pf).m_Bounds);
                        }
                        boxes[e] = box;
                    }
                    if (box.b.max.y <= box.b.min.y) continue;   // not a building
                    var local = math.mul(math.inverse(box.tr.m_Rotation), p - box.tr.m_Position);
                    float dx = math.max(0, math.max(box.b.min.x - local.x, local.x - box.b.max.x));
                    float dz = math.max(0, math.max(box.b.min.z - local.z, local.z - box.b.max.z));
                    float top = box.tr.m_Position.y + box.b.max.y;
                    if (dx <= SideMargin && dz <= SideMargin && p.y < top + TopMargin)
                        return new Hit { t = t, pos = p, what = G.NameOfPrefabOf(e), id = Ids.Of(e), needY = top + TopMargin };
                }
            }
            return null;
        }

        public static ApiException Refusal(Hit h) => new ApiException(422,
            $"camera path hits {(h.what == "terrain" ? "the ground" : h.what + " " + h.id)} at {h.t:P0} of the shot " +
            $"(camera at ({h.pos.x:0},{h.pos.y:0},{h.pos.z:0}), needs y >= {h.needY:0}): raise height, widen radius or move the path; allowClip=true skips this check");

        // ---- life in the picture: wait for people / traffic before rolling (playtest feedback) ----

        /// <summary>The ground area a shot looks at: centroid of its camera positions, radius to the farthest + 40 m.</summary>
        public static (float2 c, float r) Area(Shot s)
        {
            var pts = new List<float2>();
            for (int i = 0; i <= 12; i++) { s.Eval(i / 12f, out var p, out _, out _); pts.Add(p.xz); }
            float2 c = default; foreach (var p in pts) c += p; c /= pts.Count;
            float r = 0; foreach (var p in pts) r = math.max(r, math.distance(p, c));
            return (c, r + 40);
        }

        /// <summary>Moving people and moving vehicles (cars, buses, bikes) inside the area right now.</summary>
        public static (int people, int vehicles) Life(float2 c, float r)
        {
            var em = G.EM; int people = 0, vehicles = 0; float r2 = r * r;
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Objects.Moving>(), ComponentType.ReadOnly<Game.Objects.Transform>(), ComponentType.Exclude<Game.Common.Deleted>());
            using (var arr = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                foreach (var e in arr)
                {
                    if (math.distancesq(em.GetComponentData<Game.Objects.Transform>(e).m_Position.xz, c) > r2) continue;
                    if (em.HasComponent<Game.Creatures.Human>(e)) people++;
                    else if (em.HasComponent<Game.Vehicles.Vehicle>(e)) vehicles++;
                }
            return (people, vehicles);
        }

        // ---- clean picture: world icons, names and overlays off while a hideUI shot plays ----
        const string Key = "claudecity.overlayHiddenByShot";   // kept across hot reloads
        static bool HiddenByUs { get => AppDomain.CurrentDomain.GetData(Key) is bool b && b; set => AppDomain.CurrentDomain.SetData(Key, value); }

        /// <summary>Icons, names, overlays, the mouse cursor and the hover highlight (a building turning blue under the
        /// mouse) all off - the same switches photo mode uses. Undone only if we set them.</summary>
        public static void HideOverlay(bool hide)
        {
            var rs = G.World?.GetExistingSystemManaged<RenderingSystem>(); if (rs == null) return;
            var ray = G.World.GetExistingSystemManaged<Game.Tools.ToolRaycastSystem>();
            if (hide)
            {
                if (!HiddenByUs)
                {
                    if (rs.hideOverlay && ray != null && (ray.raycastFlags & Game.Common.RaycastFlags.FreeCameraDisable) != 0) return;   // photo mode has it
                    HiddenByUs = true;
                }
                rs.hideOverlay = true;
                if (ray != null) ray.raycastFlags |= Game.Common.RaycastFlags.FreeCameraDisable;
                UnityEngine.Cursor.visible = false;   // set every frame: the game shows it again on its own
            }
            else if (HiddenByUs)
            {
                rs.hideOverlay = false;
                if (ray != null) ray.raycastFlags &= ~Game.Common.RaycastFlags.FreeCameraDisable;
                UnityEngine.Cursor.visible = true;
                HiddenByUs = false;
            }
        }

        static readonly FieldInfo s_ShotField = typeof(DirectorSystem).GetField("m_Shot", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>A clean (hideUI) cinematic shot is on screen right now.</summary>
        public static bool CleanShotPlaying
        {
            get { var d = DirectorSystem.Instance; return d != null && s_ShotField?.GetValue(d) is Shot s && s.HideUI; }
        }

        static Shot s_Vetted;
        static readonly HashSet<Shot> s_Cleared = new HashSet<Shot>();
        /// <summary>The caller has checked this shot already (or allowed clipping on purpose).</summary>
        public static void MarkVetted(Shot s) { if (s_Cleared.Count > 64) s_Cleared.Clear(); s_Cleared.Add(s); }

        /// <summary>Called every frame by the autopilot: icons follow the shot, and any shot that reached the director
        /// some other way (auto-film after a build) is checked once and skipped if it would fly through a building.</summary>
        public static void Update()
        {
            var d = DirectorSystem.Instance;
            if (d != null && s_ShotField?.GetValue(d) is Shot s && !ReferenceEquals(s, s_Vetted))
            {
                s_Vetted = s;
                var hit = s_Cleared.Remove(s) ? null : Check(s, 80);
                if (hit != null) { s_ShotField.SetValue(d, null); Mod.Log.Info($"shot safety: skipped a {s.Kind} shot ({Refusal(hit).Message})"); }
            }
            HideOverlay(CleanShotPlaying);
        }
    }
}
