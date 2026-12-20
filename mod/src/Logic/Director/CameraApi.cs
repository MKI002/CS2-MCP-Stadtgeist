using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Actions;
using ClaudeCity.Core;
using ClaudeCity.Query;
using Game.Buildings;
using Game.Net;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Director
{
    public sealed class CameraApi
    {
        static DirectorSystem D => DirectorSystem.Instance ?? throw new ApiException(503, "camera director not ready");

        [Api("GET /camera", "Current camera state and director mode.")]
        object Get(ApiRequest r) { G.RequireCity(); return D.Describe(); }

        [Api("POST /camera/look", "Smoothly glide the normal game camera to frame a point/area (UI stays visible). The camera then stays there (director 'follow' mode) until released.",
            Args = "x,z; radius (area to fit, default 150); yaw (deg, 0 = looking north); pitch (deg, 10-89); drift (deg/s slow orbit, default 0); hold (default true: keep the view until released)")]
        object Look(ApiRequest r)
        {
            G.RequireCity();
            var c = G.Ground(r.RequireFloat("x"), r.RequireFloat("z"));
            D.SetFollowTarget(c, r.Float("radius", 150), r.OptFloat("yaw"), r.OptFloat("pitch"));
            D.SetIdleDrift(r.Float("drift", 0));
            D.Hold = r.Bool("hold", true);
            return D.Describe();
        }

        [Api("POST /camera/shot", "Play a cinematic camera move on the free camera. Types: orbit (circle a point), crane (rise up and back to reveal), dolly (glide beside a path at height), street (drive along a street at eye level), flyover (high pass along a path looking down), static (hold a view). Waits until finished if wait=true.",
            Args = "type; x,z (center) or points [{x,z}] (path for dolly/street/flyover); radius; height; duration (s); degrees (orbit sweep); side (dolly offset m); hideUI (default true: game UI, world icons, names, overlays, mouse cursor and hover highlight off, sim at speed 1 while it plays); wait (default true); fov; allowClip (default false: a path that passes through a building or the ground is refused with 422); minLife (default 10: wait until at least this many moving people + vehicles are in the shot's area, 0 = don't wait); lifeWait (s, default 45: give up waiting after this)")]
        IEnumerator ShotJob(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            var shot = Build(r);
            shot.HideUI = r.Bool("hideUI", true);
            if (r.Has("fov")) shot.Fov = r.Float("fov");
            if (!r.Bool("allowClip", false)) { var hit = ShotSafety.Check(shot); if (hit != null) throw ShotSafety.Refusal(hit); }
            // life in the picture first (playtest feedback): people in a car-free quarter, traffic in a big city
            int minLife = (int)r.Float("minLife", 10); var area = ShotSafety.Area(shot); var life = ShotSafety.Life(area.c, area.r);
            float waitStart = UnityEngine.Time.realtimeSinceStartup, nextCount = waitStart;
            if (minLife > 0 && life.people + life.vehicles < minLife)
                yield return new WaitUntil(() =>
                {
                    float now = UnityEngine.Time.realtimeSinceStartup; if (now < nextCount) return false; nextCount = now + 2f;
                    life = ShotSafety.Life(area.c, area.r); return life.people + life.vehicles >= minLife;
                }, r.Float("lifeWait", 45));
            float waited = UnityEngine.Time.realtimeSinceStartup - waitStart;
            if (shot.HideUI) ShotSafety.HideOverlay(true);
            ShotSafety.MarkVetted(shot);
            D.Play(shot);
            if (r.Bool("wait", true)) yield return new WaitUntil(() => !D.ShotPlaying, shot.Duration + 5);
            yield return new { ok = true, shot = shot.Kind, duration = shot.Duration, life = new { life.people, life.vehicles, waitedSeconds = (int)waited, enough = life.people + life.vehicles >= minLife } };
        }

        static Shot Build(ApiRequest r)
        {
            string type = (r.Str("type", "orbit") ?? "orbit").ToLowerInvariant();
            float dur = r.Float("duration", 0);
            List<float3> pts = r.Has("points") ? Args.Points(r, "points", 2) : null;
            float3 c = r.Has("x") ? G.Ground(r.Float("x"), r.Float("z")) : pts != null ? Args.Center(pts) : throw new ApiException(400, "give x,z or points");
            c.y = G.TerrainHeight(c.x, c.z);
            float rad = r.Float("radius", 150);
            switch (type)
            {
                case "orbit": return new SmoothOrbitShot(c + new float3(0, r.Float("lookHeight", 10), 0), rad, r.Float("height", rad * 0.6f), r.Float("yaw", 200), r.Float("degrees", 120), dur > 0 ? dur : 9);
                case "crane": return new CraneShot(c, rad * 0.5f, rad * 1.5f, r.Float("height", 15), rad + r.Float("height", 15) + 120, r.Float("yaw", 200), dur > 0 ? dur : 8);
                case "dolly": Need(pts); return new SmoothPathShot(pts, r.Float("height", 25), r.Float("side", 30), 80, dur > 0 ? dur : 10, "dolly");
                case "street": Need(pts); return new SmoothPathShot(pts, r.Float("height", 3.5f), r.Float("side", 0), 45, dur > 0 ? dur : 12, "street", lookHeight: 3f);
                case "flyover": Need(pts); return new SmoothPathShot(pts, r.Float("height", 220), 0, 260, dur > 0 ? dur : 12, "flyover", lookHeight: 0);
                case "static":
                    var pos = c + new float3(-rad * 0.7f, rad * 0.6f, -rad * 0.7f);
                    return new StaticShot(pos, c, dur > 0 ? dur : 5);
                default: throw new ApiException(400, "unknown shot type " + type);
            }
        }
        static void Need(List<float3> p) { if (p == null) throw new ApiException(400, "this shot needs points [{x,z},...] along a path"); }

        [Api("POST /camera/showcase", "Automatic cinematic tour of the city (or around a point): the director picks interesting spots (big/new/service buildings, busy avenues) and films them with varied shots. Great between building phases.",
            Args = "duration (s, default 40); x,z,radius (optional focus area); hideUI (default true); wait (default true)")]
        IEnumerator Showcase(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            float total = r.Float("duration", 40);
            float2? focus = r.Has("x") ? new float2(r.Float("x"), r.Float("z")) : (float2?)null;
            float rad = r.Float("radius", 1500);
            var shots = Planner.Showcase(total, focus, rad);
            int clipped = shots.RemoveAll(s => ShotSafety.Check(s) != null);   // never fly through a building
            if (clipped > 0) Mod.Log.Info($"showcase: dropped {clipped} shot(s) whose path hits a building or the ground");
            foreach (var s in shots) { s.HideUI = r.Bool("hideUI", true); ShotSafety.MarkVetted(s); D.Play(s); }
            if (shots.Count > 0 && shots[0].HideUI) ShotSafety.HideOverlay(true);
            if (r.Bool("wait", true)) yield return new WaitUntil(() => !D.ShotPlaying, total + 20);
            yield return new { ok = true, shots = shots.Select(s => new { s.Kind, s.Duration }).ToList() };
        }

        [Api("POST /camera/stop", "Stop cinematic shots (camera returns to the normal view).")]
        object Stop(ApiRequest r) { D.StopShots(); return D.Describe(); }

        [Api("POST /camera/release", "Give the camera back to the player (no more automatic framing).")]
        object Release(ApiRequest r) { D.Release(); return D.Describe(); }

        [Api("POST /camera/settings", "Director settings: autoFollow (frame every action automatically), autoFilm (cinematic shot after each build), followSharpness (1 = lazy, 5 = snappy).",
            Args = "autoFollow; autoFilm; followSharpness")]
        object Settings(ApiRequest r)
        {
            if (r.Has("autoFollow")) D.AutoFollow = r.Bool("autoFollow");
            if (r.Has("autoFilm")) D.AutoFilm = r.Bool("autoFilm");
            if (r.Has("followSharpness")) D.FollowSharpness = math.clamp(r.Float("followSharpness"), 0.3f, 10);
            return D.Describe();
        }

        [Api("POST /camera/follow", "Chase-cam: follow a moving vehicle or citizen near a point (or by id) with the game's orbit camera. Stop with /camera/release.",
            Args = "id (entity) or x,z (follow the nearest moving car); zoom (default 40)")]
        object Follow(ApiRequest r)
        {
            G.RequireCity();
            var em = G.EM;
            Entity target = r.Has("id") ? G.RequireEntity(r.Str("id")) : Entity.Null;
            if (target == Entity.Null)
            {
                var c = new float2(r.RequireFloat("x"), r.RequireFloat("z"));
                var q = em.CreateEntityQuery(Unity.Entities.ComponentType.ReadOnly<Game.Vehicles.Car>(), Unity.Entities.ComponentType.ReadOnly<Game.Objects.Moving>(), Unity.Entities.ComponentType.ReadOnly<Game.Objects.Transform>());
                using (var cars = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                {
                    float best = 400;
                    foreach (var car in cars)
                    {
                        float d = math.distance(em.GetComponentData<Game.Objects.Transform>(car).m_Position.xz, c);
                        if (d < best) { best = d; target = car; }
                    }
                }
                if (target == Entity.Null) throw new ApiException(404, "no moving car within 400 m");
            }
            D.Release();
            var cam = G.Sys<Game.Rendering.CameraUpdateSystem>();
            var orbit = cam.orbitCameraController;
            orbit.followedEntity = target;
            orbit.TryMatchPosition(cam.activeCameraController);
            cam.activeCameraController = orbit;
            orbit.mode = Game.OrbitCameraController.Mode.PhotoMode;
            orbit.zoom = r.Float("zoom", 40);
            return new { following = Ids.Of(target), prefab = G.NameOfPrefabOf(target) };
        }

        [Api("POST /ui/hide", "Hide or show the game UI (for clean shots).", Args = "hidden (bool)")]
        object HideUI(ApiRequest r) { D.SetUIHidden(r.Bool("hidden", true)); return new { hidden = r.Bool("hidden", true) }; }

        [Api("POST /world/time", "Freeze the visible time of day (sun/lighting, like photo mode) for golden-hour or night shots; the simulation clock keeps running. auto=true goes back to the normal day/night cycle.",
            Args = "hour (0-24, e.g. 18.5 = 18:30); auto (bool)")]
        object Time(ApiRequest r)
        {
            G.RequireCity();
            var ps = G.Sys<Game.Simulation.PlanetarySystem>();
            if (r.Bool("auto")) ps.overrideTime = false;
            else if (r.Has("hour")) { ps.overrideTime = true; ps.time = math.clamp(r.Float("hour"), 0f, 23.99f); }
            return new { frozen = ps.overrideTime, hour = Math.Round(ps.time, 2) };
        }

        [Api("POST /world/weather", "Override the weather for shots: rain/snow, clouds, fog (0-1 each). Note: overrides feed the climate the simulation sees too. auto=true clears all overrides.",
            Args = "rain (0-1); clouds (0-1); fog (0-1); snow (bool: freezing temperature so precipitation falls as snow); auto (bool)")]
        object Weather(ApiRequest r)
        {
            G.RequireCity();
            var c = G.Sys<Game.Simulation.ClimateSystem>();
            if (r.Bool("auto"))
            {
                c.precipitation.overrideState = false; c.cloudiness.overrideState = false; c.fog.overrideState = false; c.temperature.overrideState = false;
            }
            if (r.Has("rain")) c.precipitation.overrideValue = math.saturate(r.Float("rain"));
            if (r.Has("clouds")) c.cloudiness.overrideValue = math.saturate(r.Float("clouds"));
            if (r.Has("fog")) c.fog.overrideValue = math.saturate(r.Float("fog"));
            if (r.Has("snow")) { if (r.Bool("snow")) c.temperature.overrideValue = -5f; else c.temperature.overrideState = false; }
            return new
            {
                rain = c.precipitation.overrideState ? c.precipitation.overrideValue : (float?)null,
                clouds = c.cloudiness.overrideState ? c.cloudiness.overrideValue : (float?)null,
                fog = c.fog.overrideState ? c.fog.overrideValue : (float?)null,
                temperature = c.temperature.overrideState ? c.temperature.overrideValue : (float?)null,
                note = "null = natural weather"
            };
        }
    }

    /// <summary>Chooses showcase spots and shots.</summary>
    public static class Planner
    {
        public static List<Shot> Showcase(float total, float2? focus, float radius)
        {
            var em = G.EM;
            var q = em.CreateEntityQuery(Unity.Entities.ComponentType.ReadOnly<Building>(), Unity.Entities.ComponentType.ReadOnly<Game.Objects.Transform>(), Unity.Entities.ComponentType.Exclude<Game.Common.Deleted>(), Unity.Entities.ComponentType.Exclude<Game.Tools.Temp>());
            var spots = new List<(float3 p, float score, string kind)>();
            using (var arr = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                foreach (var e in arr)
                {
                    var p = em.GetComponentData<Game.Objects.Transform>(e).m_Position;
                    if (focus.HasValue && math.distance(p.xz, focus.Value) > radius) continue;
                    var pf = G.PrefabOf(e);
                    float size = em.HasComponent<Game.Prefabs.ObjectGeometryData>(pf) ? em.GetComponentData<Game.Prefabs.ObjectGeometryData>(pf).m_Size.y : 5;
                    var kind = Scan.BuildingKind(e);
                    float score = size + (kind == "residential" || kind == "commercial" || kind == "office" ? 0 : 15) + UnityEngine.Random.value * 10;
                    spots.Add((p, score, kind));
                }
            var picks = new List<(float3 p, float score, string kind)>();
            foreach (var s in spots.OrderByDescending(s => s.score))
            {
                if (picks.Any(x => math.distance(x.p.xz, s.p.xz) < 250)) continue;
                picks.Add(s);
                if (picks.Count >= math.max(2, (int)(total / 8))) break;
            }
            var shots = new List<Shot>();
            if (picks.Count == 0) return shots;
            float each = total / (picks.Count + 1);
            // opening: high crane over the city centre
            var all = picks.Select(p => p.p).ToList();
            var center = all.Aggregate(float3.zero, (a, b) => a + b) / all.Count; center.y = G.TerrainHeight(center.x, center.z);
            shots.Add(new CraneShot(center, 300, 900, 80, 600, UnityEngine.Random.Range(0, 360), each));
            int i = 0;
            foreach (var p in picks)
            {
                switch (i++ % 3)
                {
                    case 0: shots.Add(new OrbitShot(p.p + new float3(0, 15, 0), 120, 60, UnityEngine.Random.Range(0, 360), 100, each)); break;
                    case 1: shots.Add(new CraneShot(p.p, 60, 220, 8, 160, UnityEngine.Random.Range(0, 360), each)); break;
                    default:
                        var a = p.p + new float3(-200, 0, -60); var b = p.p + new float3(200, 0, 60);
                        shots.Add(new PathShot(new List<float3> { a, b }, 35, 0, 120, each, p.p, "flyby")); break;
                }
            }
            return shots;
        }
    }
}
