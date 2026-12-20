using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Query;
using Game.Net;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    /// <summary>
    /// Buildings with their own network connection points (power plants' high-voltage dot, transformers, pumps,
    /// outlets...): find unconnected ones and wire them up with the real Net Tool.
    /// </summary>
    public static class Connections
    {
        public sealed class Stub { public float3 pos; public Entity node; public string layer; public bool connected; public int external; }

        static bool OwnedBy(Entity e, Entity building)
        {
            var em = G.EM; int guard = 0;
            while (e != Entity.Null && em.HasComponent<Game.Common.Owner>(e) && guard++ < 6)
            {
                e = em.GetComponentData<Game.Common.Owner>(e).m_Owner;
                if (e == building) return true;
            }
            return false;
        }

        /// <summary>Connection points of a building on utility layers (dead-end sub-net nodes), with whether something outside attaches.</summary>
        public static List<Stub> Of(Entity building)
        {
            var em = G.EM; var res = new List<Stub>(); var seen = new HashSet<Entity>();
            void Node(Entity n)
            {
                if (n == Entity.Null || !seen.Add(n) || !em.Exists(n) || !em.HasComponent<Game.Net.Node>(n)) return;
                string layer = Scan.NetLayer(G.PrefabOf(n));
                if (layer != "power-line-high" && layer != "power-line-low" && layer != "water-pipe" && layer != "sewage-pipe") return;
                int total = 0, external = 0;
                if (em.HasBuffer<ConnectedEdge>(n))
                    foreach (var ce in em.GetBuffer<ConnectedEdge>(n, true)) { total++; if (!OwnedBy(ce.m_Edge, building)) external++; }
                if (total - external > 1) return;     // internal junction, not a connection point
                res.Add(new Stub { pos = em.GetComponentData<Game.Net.Node>(n).m_Position, node = n, layer = layer, external = external, connected = external > 0 });
            }
            void Visit(Entity owner, int depth)
            {
                if (depth > 2) return;
                if (em.HasBuffer<Game.Net.SubNet>(owner))
                    foreach (var sn in em.GetBuffer<Game.Net.SubNet>(owner, true))
                    {
                        var e = sn.m_SubNet; if (!em.Exists(e)) continue;
                        if (em.HasComponent<Game.Net.Node>(e)) Node(e);
                        else if (em.HasComponent<Edge>(e)) { var ed = em.GetComponentData<Edge>(e); Node(ed.m_Start); Node(ed.m_End); }
                    }
                if (em.HasBuffer<Game.Buildings.InstalledUpgrade>(owner))
                    foreach (var u in em.GetBuffer<Game.Buildings.InstalledUpgrade>(owner, true)) Visit(u.m_Upgrade, depth + 1);
            }
            Visit(building, 0);
            return res;
        }

        public static List<string> Problems(Entity building)
        {
            var em = G.EM;
            if (!em.HasBuffer<Game.Notifications.IconElement>(building)) return new List<string>();
            return em.GetBuffer<Game.Notifications.IconElement>(building, true).AsNativeArray().ToArray().Select(i => G.NameOfPrefabOf(i.m_Icon) ?? "").ToList();
        }

        /// <summary>
        /// Best place to tie into the existing high-voltage network: the middle third of a line span (the game inserts
        /// a new pylon there; aiming at an existing pylon collides with the line corridor), or a loose line end /
        /// another building's connection dot. Never something belonging to 'building'.
        /// </summary>
        public static (Entity node, float3 pos)? NearestHighVoltage(float2 from, Entity building, float maxDist)
        {
            var em = G.EM; (Entity, float3)? best = null; float bd = maxDist;
            foreach (var e in Scan.Nets(from, maxDist, nodes: true))
            {
                if (Scan.NetLayer(G.PrefabOf(e)) != "power-line-high" || OwnedBy(e, building)) continue;
                if (em.HasComponent<Edge>(e))
                {
                    var c = em.GetComponentData<Curve>(e);
                    if (c.m_Length < 60f) continue;                       // too short to insert a pylon safely
                    for (float t = 0.34f; t <= 0.66f; t += 0.04f)
                    {
                        var p = Colossal.Mathematics.MathUtils.Position(c.m_Bezier, t);
                        float d = math.distance(p.xz, from);
                        if (d < bd) { bd = d; best = (e, p); }
                    }
                }
                else if (em.HasComponent<Game.Net.Node>(e))
                {
                    // loose ends of lines and buildings' connection dots are fine to connect to directly
                    int deg = em.HasBuffer<ConnectedEdge>(e) ? em.GetBuffer<ConnectedEdge>(e, true).Length : 0;
                    if (deg > 1) continue;
                    var p = em.GetComponentData<Game.Net.Node>(e).m_Position;
                    float d = math.distance(p.xz, from);
                    if (d < bd) { bd = d; best = (e, p); }
                }
            }
            return best;
        }
    }

    public sealed class ConnectActions
    {
        /// <summary>
        /// Candidate polylines from a building's connection point to a target that don't cut through the building:
        /// leave the stub outwards, then go around the building's (expanded) corners - shortest first.
        /// </summary>
        static List<List<object>> Routes(Entity b, float3 stub, float3 target)
        {
            var em = G.EM; var res = new List<List<float2>>();
            var tr = em.GetComponentData<Game.Objects.Transform>(b);
            var g = em.GetComponentData<ObjectGeometryData>(G.PrefabOf(b)).m_Bounds;
            float yaw = math.degrees(math.atan2(2 * (tr.m_Rotation.value.w * tr.m_Rotation.value.y + tr.m_Rotation.value.x * tr.m_Rotation.value.z), 1 - 2 * (tr.m_Rotation.value.y * tr.m_Rotation.value.y + tr.m_Rotation.value.x * tr.m_Rotation.value.x)));
            var box = SiteFinder.Obb.Make(tr.m_Position.xz, new float2((g.max.x - g.min.x) / 2, (g.max.z - g.min.z) / 2), yaw);
            box.c += box.ax * ((g.min.x + g.max.x) / 2) + box.az * ((g.min.z + g.max.z) / 2);
            float pad = 40f;   // high-voltage corridor half width + pylon spacing margin
            var big = box; big.half += pad;
            float2 s = stub.xz, e = target.xz;
            // outward direction: from the box centre through the stub, snapped to the nearest box axis
            float2 d = s - box.c; float dx = math.dot(d, box.ax) / box.half.x, dz = math.dot(d, box.az) / box.half.y;
            float2 outDir = math.abs(dx) > math.abs(dz) ? box.ax * math.sign(dx) : box.az * math.sign(dz);
            float2 so = s + outDir * 58f;   // HV lines need a long first leg out of the connection dot
            bool Clear(float2 a, float2 c) { for (int i = 1; i < 20; i++) if (box.Contains(math.lerp(a, c, i / 20f), pad - 6)) return false; return true; }
            var corners = Enumerable.Range(0, 4).Select(i => big.Corner(i)).ToList();
            if (Clear(s, e)) res.Add(new List<float2> { s, e });
            if (Clear(so, e)) res.Add(new List<float2> { s, so, e });
            foreach (var c1 in corners)
            {
                if (Clear(so, c1) && Clear(c1, e)) res.Add(new List<float2> { s, so, c1, e });
                foreach (var c2 in corners)
                    if (!c1.Equals(c2) && Clear(so, c1) && Clear(c1, c2) && Clear(c2, e)) res.Add(new List<float2> { s, so, c1, c2, e });
            }
            float Len(List<float2> l) { float L = 0; for (int i = 1; i < l.Count; i++) L += math.distance(l[i - 1], l[i]); return L; }
            return res.OrderBy(Len).Take(4).Select(l => l.Select(p => (object)new { x = p.x, z = p.y }).ToList()).ToList();
        }

        [Api("GET /building/connections", "A building's network connection points (high/low-voltage, water, sewage) and whether each is connected, plus its problem icons (e.g. 'Powerline Not Connected').", Args = "id")]
        object Get(ApiRequest r)
        {
            G.RequireCity();
            var b = G.RequireEntity(r.Require("id"), "building");
            return new
            {
                building = Ids.Of(b), prefab = G.NameOfPrefabOf(b), problems = Connections.Problems(b),
                connections = Connections.Of(b).Select(s => new { s.layer, position = s.pos, s.connected, node = Ids.Of(s.node) }).ToList(),
            };
        }

        [Api("POST /build/connect", "Wire up a building's unconnected connection points with the real Net Tool. High-voltage: to the nearest existing high-voltage line/pylon/transformer (within maxDistance), otherwise a new transformer is placed next to the building and linked with a short line. Tries a straight route first, then dog-leg routes around obstacles.",
            Exclusive = true, Args = "id (building); maxDistance (default 1200)")]
        IEnumerator Connect(ApiRequest r, JobContext ctx)
        {
            var b = G.RequireEntity(r.Require("id"), "building");
            var results = new List<object>();
            foreach (var stub in Connections.Of(b).Where(s => !s.connected && s.layer == "power-line-high").ToList())
            {
                var target = Connections.NearestHighVoltage(stub.pos.xz, b, r.Float("maxDistance", 1200));
                if (target == null)
                {
                    // no grid nearby: a transformer next to the building feeds the local roads
                    ctx.Note("no high-voltage network within reach - placing a transformer next to the building");
                    var po = new Sub.Outcome();
                    yield return Sub.Run("/build/place", new { prefab = "TransformerStation02", x = stub.pos.x, z = stub.pos.z, requireRoad = true, searchRadius = 220, autoConnect = false }, ctx, po);
                    if (!po.Ok) { results.Add(new { stub = stub.pos, ok = false, error = "could not place a transformer: " + po.Message }); continue; }
                    yield return new WaitFrames(8);
                    target = Connections.NearestHighVoltage(stub.pos.xz, b, 400);
                    if (target == null) { results.Add(new { stub = stub.pos, ok = false, error = "transformer placed but its connection point was not found" }); continue; }
                }
                var t = target.Value;
                var routes = Routes(b, stub.pos, t.pos);
                bool done = false; string lastErr = null;
                foreach (var route in routes)
                {
                    if (Connections.Of(b).Any(x => x.node == stub.node && x.connected)) { done = true; break; }   // an earlier attempt already made it
                    var o = new Sub.Outcome();
                    yield return Sub.Run("/build/net", new { prefab = "High-voltage Line", points = route, mode = "straight", snap = "exact", straighten = false, connectFrom = Ids.Of(b) }, ctx, o);
                    if (o.Ok) { done = true; break; }
                    lastErr = o.Message;
                }
                yield return new WaitFrames(6);
                if (!done && Connections.Of(b).Any(x => x.node == stub.node && x.connected)) done = true;
                results.Add(new { stub = stub.pos, to = t.pos, ok = done, error = done ? null : lastErr });
            }
            yield return new WaitFrames(10);
            yield return new { ok = results.All(x => (bool)x.GetType().GetProperty("ok").GetValue(x)), building = Ids.Of(b), connected = results, now = Connections.Of(b).Select(s => new { s.layer, s.connected }).ToList(), problems = Connections.Problems(b), log = ctx.Log };
        }
    }
}
