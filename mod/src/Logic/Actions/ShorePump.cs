using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Query;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    /// <summary>
    /// A shore building (water pump, sewage outlet) where no road runs along the bank: lays a short bank road at the
    /// distance the building's lot needs to reach the water, links it to the nearest local road (never a highway), then
    /// places the building on its water side. Tries bank spots nearest first until one has room and a clean link.
    /// </summary>
    public sealed class ShorePump
    {
        sealed class Plan
        {
            public float2 A, B, mid, land; public float2[] link; public float linkLength; public bool fromB; public Entity target;
        }

        [Api("POST /build/shore-pump", "Water pump (or sewage outlet, any shoreline building) on a bank with no road: lays a bank road parallel to the shore at the right inland offset, connects it to the nearest local road with a straight or L-shaped link (never to a highway, never across buildings), then places the building between the road and the water. Tries bank spots along the shore, nearest first.",
            Exclusive = true, Args = "x,z (near the shore); prefab (default WaterPumpingStation01); road (default Small Road); length (bank road, default 80); searchRadius (shore search, default 250); dryRun (only plan)")]
        IEnumerator Build(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            var em = G.EM;
            var at = new float2(r.RequireFloat("x"), r.RequireFloat("z"));
            var prefab = G.FindPrefab<BuildingPrefab>(r.Str("prefab", "WaterPumpingStation01"));
            var road = G.FindPrefab<NetPrefab>(r.Str("road", "Small Road"));
            var pe = G.EntityOf(prefab); var re = G.EntityOf(road);
            float depth = SiteFinder.FootprintOf(pe).y, hw = em.HasComponent<NetGeometryData>(re) ? em.GetComponentData<NetGeometryData>(re).m_DefaultWidth / 2 : 6f;
            float len = math.clamp(r.Float("length", 80), 40, 200);
            float off = hw + depth * 0.7f + 4f;   // road centre from the water: the lot's back half reaches into it

            var shore = WorldApi.ShorePoints(at, math.clamp(r.Float("searchRadius", 250), 60, 600), 8f).Where(s => Resources.IsOwned(s.p.x, s.p.y)).ToList();
            if (shore.Count == 0) throw new ApiException(422, $"no water's edge on owned land near ({at.x:0},{at.y:0}) (GET /world/water)");
            var seeds = new List<(float2 p, float2 land)>();
            foreach (var sp in shore) if (seeds.All(x => math.distance(x.p, sp.p) > len * 0.75f)) seeds.Add(sp);

            Plan plan = null; string why = null;
            foreach (var sd in seeds.Take(12))
            {
                try { plan = MakePlan(sd, shore, len, off, hw); break; }
                catch (ApiException e) { why = why ?? e.Message; ctx.Note($"bank at ({sd.p.x:0},{sd.p.y:0}): {e.Message}"); }
            }
            if (plan == null) throw new ApiException(422, $"no bank spot within reach works: {why}", ctx.Log);

            var from = plan.link[plan.link.Length - 1];
            var route = plan.link.Reverse().Concat(new[] { plan.fromB ? plan.A : plan.B }).ToArray();   // road ... bank end, then along the bank
            var info = new
            {
                bankRoad = new[] { plan.A, plan.B }.Select(p => new { x = Math.Round(p.x), z = Math.Round(p.y) }),
                linkTo = new { id = Ids.Of(plan.target), prefab = G.NameOfPrefabOf(plan.target), x = Math.Round(from.x), z = Math.Round(from.y), length = Math.Round(plan.linkLength), via = plan.link.Length > 2 ? new { x = Math.Round(plan.link[1].x), z = Math.Round(plan.link[1].y) } : null },
                offsetFromWater = Math.Round(off),
            };
            if (r.Bool("dryRun")) { yield return new { ok = true, dryRun = true, plan = info, log = ctx.Log }; yield break; }

            var net = new Sub.Outcome();
            yield return Sub.Run("/build/net", new { prefab = road.name, points = route.Select(p => new { x = p.x, z = p.y }), autoBridge = false }, ctx, net);
            if (!net.Ok) throw new ApiException(422, "the bank road could not be built: " + net.Message, ctx.Log);
            var place = new Sub.Outcome();
            var spot = (plan.A + plan.B) / 2 - plan.land * (hw + 4f);
            yield return Sub.Run("/build/place", new { prefab = prefab.name, at = new { x = spot.x, z = spot.y }, searchRadius = 150 }, ctx, place);
            if (!place.Ok) throw new ApiException(422, "the bank road is built, but placing failed: " + place.Message, ctx.Log);
            yield return new { ok = true, plan = info, placed = place.Result, log = ctx.Log };
        }

        static Plan MakePlan((float2 p, float2 land) s0, List<(float2 p, float2 land)> shore, float len, float off, float hw)
        {
            var em = G.EM; var pl = new Plan();
            var bank = shore.Where(s => math.distance(s.p, s0.p) < len * 0.75f && math.dot(s.land, s0.land) > 0.5f).ToList();
            pl.land = math.normalizesafe(bank.Aggregate(float2.zero, (a, s) => a + s.land));
            var dir = new float2(-pl.land.y, pl.land.x);
            pl.mid = bank.Aggregate(float2.zero, (a, s) => a + s.p) / bank.Count;
            // the bank road: parallel to the shore on dry, owned land
            bool ok = false;
            for (float extra = 0; extra <= 30 && !ok; extra += 5)
            {
                pl.A = pl.mid + pl.land * (off + extra) - dir * len / 2; pl.B = pl.mid + pl.land * (off + extra) + dir * len / 2;
                ok = true;
                for (float t = 0; t <= 1.001f && ok; t += 0.1f)
                {
                    var q = math.lerp(pl.A, pl.B, t);
                    if (!Resources.IsOwned(q.x, q.y) || G.WaterDepth(q.x, q.y) > 0.05f || G.WaterDepth(q.x - pl.land.x * (hw + 2), q.y - pl.land.y * (hw + 2)) > 0.05f) ok = false;
                }
            }
            if (!ok) throw new ApiException(422, $"no dry, owned strip for a road {off:0}-{off + 30:0} m from the water (too narrow or curved)");

            // building lots (grown by the road's half width) and other roads a link must keep off
            var blds = Scan.Objects((pl.A + pl.B) / 2, 650).Where(b => em.HasComponent<Game.Buildings.Building>(b) && em.HasComponent<Game.Objects.Transform>(b)).Select(b =>
            {
                var bp = G.PrefabOf(b); var lot = em.HasComponent<BuildingData>(bp) ? em.GetComponentData<BuildingData>(bp).m_LotSize : new int2(2, 2);
                var tr = em.GetComponentData<Game.Objects.Transform>(b);
                return (p: tr.m_Position.xz, x: math.rotate(tr.m_Rotation, new float3(1, 0, 0)).xz, half: (float2)lot * 4f + hw);
            }).ToList();
            var roads = Scan.Nets((pl.A + pl.B) / 2, 650).Where(e => em.HasComponent<Game.Net.Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) == "road")
                .Select(e => (e, w: (em.HasComponent<NetGeometryData>(G.PrefabOf(e)) ? em.GetComponentData<NetGeometryData>(G.PrefabOf(e)).m_DefaultWidth / 2 : 6f) + hw + 2f)).ToList();
            bool Clear(float2 a, float2 b)
            {
                int n = math.max(2, (int)(math.distance(a, b) / 4f));
                for (int k = 0; k <= n; k++)
                {
                    var q = math.lerp(a, b, (float)k / n);
                    foreach (var o in blds)
                    {
                        var d = q - o.p; if (math.lengthsq(d) > 200f * 200f) continue;
                        if (math.abs(math.dot(d, o.x)) < o.half.x && math.abs(math.dot(d, new float2(-o.x.y, o.x.x))) < o.half.y) return false;
                    }
                }
                return true;
            }
            bool Leg(float2 a, float2 b)
            {
                int n = math.max(2, (int)(math.distance(a, b) / 4f));
                for (int k = 0; k <= n; k++)
                {
                    var w = math.lerp(a, b, (float)k / n);
                    if (G.WaterDepth(w.x, w.y) > 0.05f || !Resources.IsOwned(w.x, w.y)) return false;
                    // no running along or over other roads; only the last metres may touch the road it joins
                    if (math.distance(w, b) > 14f && math.distance(w, a) > 2f && roads.Any(rd => Scan.DistanceToCurve(rd.e, w) < rd.w)) return false;
                }
                return Clear(a, b);
            }
            if (!Clear(pl.A, pl.B) || roads.Any(rd => Scan.DistanceToCurve(rd.e, (pl.A + pl.B) / 2) < rd.w)) throw new ApiException(422, "buildings or roads already on the bank strip");

            // nearest local road (ground level, not a highway or bridge), straight or with one corner
            pl.linkLength = float.MaxValue;
            foreach (var e in roads.Select(x => x.e))
            {
                string pn = G.NameOfPrefabOf(e) ?? "";
                if (pn.IndexOf("Highway", StringComparison.OrdinalIgnoreCase) >= 0 || em.HasComponent<BridgeData>(G.PrefabOf(e)) || em.HasComponent<Game.Net.Elevation>(e)) continue;
                var bz = em.GetComponentData<Game.Net.Curve>(e).m_Bezier;
                foreach (var end in new[] { (p: pl.A, b: false), (p: pl.B, b: true) })
                    for (float t = 0; t <= 1.001f; t += 0.05f)
                    {
                        var q = Colossal.Mathematics.MathUtils.Position(bz, t).xz;
                        if (math.distance(q, end.p) > 500) continue;
                        foreach (var via in new[] { (float2?)null, new float2(end.p.x, q.y), new float2(q.x, end.p.y) })
                        {
                            var path = via.HasValue ? new[] { end.p, via.Value, q } : new[] { end.p, q };
                            float d = 0; for (int k = 1; k < path.Length; k++) d += math.distance(path[k - 1], path[k]);
                            if (d >= pl.linkLength) continue;
                            bool good = true; for (int k = 1; k < path.Length && good; k++) good = Leg(path[k - 1], path[k]);
                            if (good) { pl.linkLength = d; pl.link = path; pl.fromB = end.b; pl.target = e; }
                        }
                    }
            }
            if (pl.link == null) throw new ApiException(422, "no local road within 500 m that a straight or L-shaped link reaches over dry land without crossing buildings or running along other roads");
            return pl;
        }
    }
}
