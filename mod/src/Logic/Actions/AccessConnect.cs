using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Query;
using Game.Net;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    /// <summary>
    /// Big buildings with their own internal roads (airports, harbours, campuses) only work when every entrance road
    /// meets the city's roads: "roadConnected" can be true for the main lot while the parking or terminal entrances
    /// end in the grass ("No Car Access"). This links each loose entrance road to the nearest local road.
    /// </summary>
    public sealed class AccessConnect
    {
        /// <summary>"No Car Access"-type problems on the building and everything it owns.</summary>
        public static int NoAccessIcons(Entity building)
        {
            var em = G.EM; var own = new HashSet<Entity> { building };
            if (em.HasBuffer<Game.Objects.SubObject>(building)) foreach (var so in em.GetBuffer<Game.Objects.SubObject>(building, true)) own.Add(so.m_SubObject);
            if (em.HasBuffer<Game.Buildings.InstalledUpgrade>(building)) foreach (var u in em.GetBuffer<Game.Buildings.InstalledUpgrade>(building, true)) own.Add(u.m_Upgrade);
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Notifications.Icon>(), ComponentType.ReadOnly<Game.Common.Owner>(), ComponentType.Exclude<Game.Common.Deleted>());
            int n = 0;
            using (var a = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                foreach (var i in a)
                    if (own.Contains(em.GetComponentData<Game.Common.Owner>(i).m_Owner) && (G.NameOfPrefabOf(i) ?? "").IndexOf("Access", StringComparison.OrdinalIgnoreCase) >= 0) n++;
            return n;
        }

        /// <summary>Non-zoned buildings (services, airports, harbours) whose parts show "No Car Access", for the autopilot.</summary>
        public static List<Entity> BuildingsWithoutAccess()
        {
            var em = G.EM; var res = new HashSet<Entity>();
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Notifications.Icon>(), ComponentType.ReadOnly<Game.Common.Owner>(), ComponentType.Exclude<Game.Common.Deleted>());
            using (var a = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                foreach (var i in a)
                {
                    if ((G.NameOfPrefabOf(i) ?? "").IndexOf("No Car Access", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    var o = em.GetComponentData<Game.Common.Owner>(i).m_Owner;
                    for (int k = 0; k < 3 && em.HasComponent<Game.Common.Owner>(o) && !em.HasComponent<Game.Buildings.Building>(o); k++) o = em.GetComponentData<Game.Common.Owner>(o).m_Owner;
                    if (em.HasComponent<Game.Common.Owner>(o) && em.HasComponent<Game.Buildings.Building>(em.GetComponentData<Game.Common.Owner>(o).m_Owner)) o = em.GetComponentData<Game.Common.Owner>(o).m_Owner;   // sub-building -> main
                    if (G.Alive(o) && em.HasComponent<Game.Buildings.Building>(o) && !Driver.IsGrowable(o)) res.Add(o);
                }
            return res.ToList();
        }

        /// <summary>Where the building's "No Car Access" icons sit (on its lot frontage, at the parts that lack a road).</summary>
        public static List<float2> NoAccessSpots(Entity building)
        {
            var em = G.EM; var own = new HashSet<Entity> { building };
            if (em.HasBuffer<Game.Objects.SubObject>(building)) foreach (var so in em.GetBuffer<Game.Objects.SubObject>(building, true)) own.Add(so.m_SubObject);
            if (em.HasBuffer<Game.Buildings.InstalledUpgrade>(building)) foreach (var u in em.GetBuffer<Game.Buildings.InstalledUpgrade>(building, true)) own.Add(u.m_Upgrade);
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Notifications.Icon>(), ComponentType.ReadOnly<Game.Common.Owner>(), ComponentType.Exclude<Game.Common.Deleted>());
            var res = new List<float2>();
            using (var a = q.ToEntityArray(Unity.Collections.Allocator.Temp))
                foreach (var i in a)
                    if (own.Contains(em.GetComponentData<Game.Common.Owner>(i).m_Owner) && (G.NameOfPrefabOf(i) ?? "").IndexOf("Access", StringComparison.OrdinalIgnoreCase) >= 0)
                        res.Add(em.GetComponentData<Game.Notifications.Icon>(i).m_Location.xz);
            return res;
        }

        /// <summary>Loose ends of the building's own roads, each with the nearest point on a public local road.</summary>
        public static List<(float3 end, float2 to, Entity road)> LooseEntrances(Entity building, float reach = 80f)
        {
            var em = G.EM; var res = new List<(float3, float2, Entity)>();
            var roadPf = G.EntityOf(G.FindPrefab<Game.Prefabs.NetPrefab>("Small Road"));
            foreach (var (pos, node, degree) in Scan.ConnectionPoints(building, roadPf))
            {
                if (degree != 1) continue;
                Entity best = Entity.Null; float bd = reach; float2 bp = default;
                foreach (var e in Scan.Nets(pos.xz, reach).Where(e => em.HasComponent<Edge>(e) && !em.HasComponent<Game.Common.Owner>(e) && Scan.NetLayer(G.PrefabOf(e)) == "road"))
                {
                    if ((G.NameOfPrefabOf(e) ?? "").IndexOf("Highway", StringComparison.OrdinalIgnoreCase) >= 0 || em.HasComponent<Game.Net.Elevation>(e)) continue;
                    var bz = em.GetComponentData<Curve>(e).m_Bezier;
                    for (float t = 0.05f; t <= 0.95f; t += 0.025f)
                    {
                        var q = Colossal.Mathematics.MathUtils.Position(bz, t).xz; float d = math.distance(q, pos.xz);
                        if (d < bd) { bd = d; bp = q; best = e; }
                    }
                }
                if (best != Entity.Null) res.Add((pos, bp, best));
            }
            return res;
        }

        [Api("POST /build/connect-access", "Link every loose entrance road of a big building (airport, harbour, campus with its own roads) to the nearest local road, so all its parts get car access (fixes 'No Car Access' on parking/terminal parts). /build/place runs this by itself when a placed building shows No Car Access.",
            Exclusive = true, Args = "building (id); reach (m, default 80); dryRun")]
        IEnumerator Connect(ApiRequest r, JobContext ctx)
        {
            var b = G.RequireEntity(r.Require("building"), "building");
            if (!r.Bool("dryRun")) AutoPilot.AccessTried.Add(Ids.Of(b));   // once per building per load, whoever asks (autopilot or Stadtgeist)
            var loose = LooseEntrances(b, r.Float("reach", 80));
            int before = NoAccessIcons(b);
            var plan = loose.Select(l => new { from = new { x = Math.Round(l.end.x), z = Math.Round(l.end.z) }, to = new { x = Math.Round(l.to.x), z = Math.Round(l.to.y) }, road = Ids.Of(l.road), length = Math.Round(math.distance(l.end.xz, l.to)) }).ToList();
            // entrances along the lot frontage with no road in front: extend the nearest frontage road past them
            var em = G.EM; float2? extendFrom = null, extendTo = null; string extendPrefab = null;
            var spots = NoAccessSpots(b).Where(p => !Scan.Nets(p, 30).Any(e => em.HasComponent<Edge>(e) && !em.HasComponent<Game.Common.Owner>(e) && Scan.NetLayer(G.PrefabOf(e)) == "road" && Scan.DistanceToCurve(e, p) < 25f)).ToList();
            if (loose.Count == 0 && spots.Count > 0)
            {
                var tr = em.GetComponentData<Game.Objects.Transform>(b);
                float2 f = math.normalizesafe(math.rotate(tr.m_Rotation, new float3(0, 0, 1)).xz), a = new float2(f.y, -f.x);
                var c0 = spots.Aggregate(float2.zero, (s2, p) => s2 + p) / spots.Count;
                float tMin = spots.Min(p => math.dot(p - c0, a)), tMax = spots.Max(p => math.dot(p - c0, a));
                // public ground road nodes on the frontage line (same distance from the lot as the spots, within 30 m)
                var nodes = Scan.Nets(c0, 1200, nodes: true).Where(n => em.HasComponent<Game.Net.Node>(n) && !em.HasComponent<Game.Common.Owner>(n) && em.HasBuffer<ConnectedEdge>(n)).Select(n => (n, p: em.GetComponentData<Game.Net.Node>(n).m_Position.xz))
                    .Where(x => math.abs(math.dot(x.p - c0, f)) < 30f && em.GetBuffer<ConnectedEdge>(x.n, true).Length >= 1
                        && em.GetBuffer<ConnectedEdge>(x.n, true).ToNativeArray(Unity.Collections.Allocator.Temp).ToArray().All(ce => Scan.NetLayer(G.PrefabOf(ce.m_Edge)) == "road" && (G.NameOfPrefabOf(ce.m_Edge) ?? "").IndexOf("Highway", StringComparison.OrdinalIgnoreCase) < 0)).ToList();
                var right = nodes.Where(x => math.dot(x.p - c0, a) <= tMin).OrderByDescending(x => math.dot(x.p - c0, a)).FirstOrDefault();
                var left = nodes.Where(x => math.dot(x.p - c0, a) >= tMax).OrderBy(x => math.dot(x.p - c0, a)).FirstOrDefault();
                (Entity n, float2 p) start = default; float2 end = default;
                if (right.n != Entity.Null && (left.n == Entity.Null || tMin - math.dot(right.p - c0, a) <= math.dot(left.p - c0, a) - tMax)) { start = right; end = start.p + a * (tMax - math.dot(start.p - c0, a) + 16f); }
                else if (left.n != Entity.Null) { start = left; end = start.p + a * (tMin - math.dot(start.p - c0, a) - 16f); }
                if (start.n != Entity.Null)
                {
                    extendFrom = start.p; extendTo = end;
                    extendPrefab = G.NameOfPrefabOf(em.GetBuffer<ConnectedEdge>(start.n, true)[0].m_Edge);
                }
                else ctx.Note($"{spots.Count} entrances at the lot front lack a road, and no frontage road ends nearby to extend: build a road along the front from ({c0.x + a.x * tMin:0},{c0.y + a.y * tMin:0}) to ({c0.x + a.x * tMax:0},{c0.y + a.y * tMax:0})");
            }
            var extendPlan = extendFrom.HasValue ? new { prefab = extendPrefab, from = new { x = Math.Round(extendFrom.Value.x), z = Math.Round(extendFrom.Value.y) }, to = new { x = Math.Round(extendTo.Value.x), z = Math.Round(extendTo.Value.y) }, entrances = spots.Count } : null;
            if (extendFrom.HasValue && !r.Bool("dryRun"))
            {
                var o = new Sub.Outcome();
                yield return Sub.Run("/build/net", new { prefab = extendPrefab, points = new[] { new { x = extendFrom.Value.x, z = extendFrom.Value.y }, new { x = extendTo.Value.x, z = extendTo.Value.y } } }, ctx, o);
                if (!o.Ok) ctx.Note("extending the frontage road failed: " + o.Message);
                yield return new WaitSeconds(3f);
                yield return new { ok = o.Ok, extended = extendPlan, noCarAccessBefore = before, noCarAccessAfter = NoAccessIcons(b), note = "the game re-checks access over the next minutes", log = ctx.Log };
                yield break;
            }
            if (r.Bool("dryRun") || loose.Count == 0)
            {
                if (loose.Count == 0 && extendPlan == null && before > 0 && spots.Count == 0) ctx.Note($"{before} 'No Car Access' problems, but every entrance already has a road within 25 m (the game may still be re-checking)");
                yield return new { ok = loose.Count > 0 || extendPlan != null || before == 0, dryRun = r.Bool("dryRun"), noCarAccess = before, links = plan, extend = extendPlan, log = ctx.Log };
                yield break;
            }
            int built = 0;
            foreach (var l in loose)
            {
                var o = new Sub.Outcome();
                yield return Sub.Run("/build/net", new { prefab = "Small Road", points = new[] { new { x = l.end.x, z = l.end.z }, new { x = l.to.x, z = l.to.y } }, snap = "exact", autoPipes = false, autoBridge = false, skipExisting = false }, ctx, o);
                if (o.Ok) built++; else ctx.Note($"link from ({l.end.x:0},{l.end.z:0}) failed: {o.Message}");
            }
            yield return new WaitSeconds(2f);
            int after = NoAccessIcons(b);
            yield return new { ok = built == loose.Count, links = plan, built, noCarAccessBefore = before, noCarAccessAfter = after, note = after > 0 ? "the game re-checks access over the next minutes; check again later" : null, log = ctx.Log };
        }
    }
}
