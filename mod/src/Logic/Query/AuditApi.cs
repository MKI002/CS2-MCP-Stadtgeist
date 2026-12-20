using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Game.Notifications;
using Game.Prefabs;
using Game.Zones;
using Unity.Collections;
using Unity.Entities;

namespace ClaudeCity.Query
{
    /// <summary>
    /// City health check the mod runs on its own: problem icons, zoning nobody builds on, transit stops no line uses.
    /// New or worsened findings go into the issues journal (kind "audit") so they get fixed without anyone pointing at them.
    /// </summary>
    public sealed class AuditApi
    {
        [Api("GET /audit", "Scan the whole city for problems: problem icons by type (no water, no power, no road...), zone types with many empty zoned cells or no demand, zoned cells outside any district (undistricted), and transit stops that no line serves.")]
        object Get(ApiRequest r) { G.RequireCity(); return Run(); }

        static float s_ServiceAt = -1; static List<Dictionary<string, object>> s_Service;
        public static List<Dictionary<string, object>> Run()
        {
            var em = G.EM; var found = new List<Dictionary<string, object>>(); long t0;
            void Add(string key, string text, int count, object where = null) =>
                found.Add(new Dictionary<string, object> { ["key"] = key, ["text"] = text, ["count"] = count, ["where"] = where });

            t0 = Core.Perf.Now();
            // problem icons over buildings and roads
            var icons = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Icon>(), ComponentType.ReadOnly<PrefabRef>() }, None = new[] { ComponentType.ReadOnly<Game.Tools.Temp>(), ComponentType.ReadOnly<Game.Common.Deleted>() } });
            var byType = new Dictionary<string, List<Unity.Mathematics.float3>>();
            using (var arr = icons.ToEntityArray(Allocator.Temp))
                foreach (var e in arr)
                {
                    var icon = em.GetComponentData<Icon>(e);
                    if (icon.m_ClusterLayer == IconClusterLayer.Marker || icon.m_Priority < IconPriority.Problem) continue;
                    if (!Resources.IsOwned(icon.m_Location.x, icon.m_Location.z)) continue;   // wildfires etc. outside the city aren't ours
                    string name = G.NameOfPrefabOf(e) ?? "?";
                    if (!byType.TryGetValue(name, out var l)) byType[name] = l = new List<Unity.Mathematics.float3>();
                    l.Add(icon.m_Location);
                }
            foreach (var kv in byType.Where(k => k.Value.Count >= 3).OrderByDescending(k => k.Value.Count))
                Add("icon:" + kv.Key, $"{kv.Value.Count} buildings/roads show '{kv.Key}'", kv.Value.Count, kv.Value.Take(5).Select(p => new { x = Math.Round(p.x), z = Math.Round(p.z) }));

            Core.Perf.Add("audit icons", t0);
            t0 = Core.Perf.Now();
            // noisy homes: say what makes the noise and where a buffer belongs, before people start chirping about it
            try { found.AddRange(NoiseFindings()); } catch (Exception e) { Mod.Log.Warn("noise audit: " + e.Message); }

            Core.Perf.Add("audit noise", t0);
            t0 = Core.Perf.Now();
            // zoning nobody builds on
            foreach (var (name, e, p) in G.AllPrefabs())
            {
                if (!(p is ZonePrefab z) || G.IsLocked(e)) continue;
                var d = Actions.ZoneActions.DemandFor(name); if (d == null) continue;
                int vacant = Actions.ZoneActions.VacantCells(z);
                if (vacant >= 100 + d.Value.demand * 10 && vacant >= 150)
                    Add("overzoned:" + name, $"{vacant} '{name}' cells are zoned but empty while {d.Value.what} demand is {d.Value.demand}/100", vacant);
            }

            Core.Perf.Add("audit overzoned", t0);
            t0 = Core.Perf.Now();
            // developed land outside any district (the autopilot districts big built-up areas by itself)
            var undistricted = Actions.DistrictAutoActions.Undistricted(out _);
            if (undistricted.Count > 0)
                Add("undistricted", $"{undistricted.Count} zoned cells are not in any district", undistricted.Count,
                    undistricted.GroupBy(c => (UnityEngine.Mathf.FloorToInt(c.p.x / 300), UnityEngine.Mathf.FloorToInt(c.p.y / 300))).OrderByDescending(g => g.Count()).Take(5)
                        .Select(g => new { x = Math.Round(g.Average(c => c.p.x)), z = Math.Round(g.Average(c => c.p.y)), cells = g.Count() }));

            Core.Perf.Add("audit undistricted", t0);
            t0 = Core.Perf.Now();
            // stops no line serves
            var stops = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Game.Routes.TransportStop>(), ComponentType.ReadOnly<Game.Objects.Transform>() }, None = new[] { ComponentType.ReadOnly<Game.Tools.Temp>(), ComponentType.ReadOnly<Game.Common.Deleted>() } });
            var idle = new List<Entity>();
            using (var arr = stops.ToEntityArray(Allocator.Temp))
                foreach (var e in arr)
                {
                    var owner = em.HasComponent<Game.Common.Owner>(e) ? em.GetComponentData<Game.Common.Owner>(e).m_Owner : Entity.Null;
                    if (em.HasComponent<Game.Objects.OutsideConnection>(e) || (owner != Entity.Null && em.HasComponent<Game.Objects.OutsideConnection>(owner))) continue;   // map-edge connections
                    if (!em.HasBuffer<Game.Routes.ConnectedRoute>(e) || em.GetBuffer<Game.Routes.ConnectedRoute>(e, true).Length == 0) idle.Add(e);
                }
            if (idle.Count > 0)
                Add("stops-unused", $"{idle.Count} transit stops are not on any line", idle.Count, idle.Take(8).Select(e => new { id = Ids.Of(e), prefab = G.NameOfPrefabOf(e) }));
            Core.Perf.Add("audit stops", t0);
            t0 = Core.Perf.Now();
            // highway / bridge pieces that end in the air: a missing piece cuts the route
            var nodes = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Game.Net.Node>(), ComponentType.ReadOnly<Game.Net.ConnectedEdge>() }, None = new[] { ComponentType.ReadOnly<Game.Tools.Temp>(), ComponentType.ReadOnly<Game.Common.Deleted>() } });
            var ends = new List<Unity.Mathematics.float3>();
            using (var arr = nodes.ToEntityArray(Allocator.Temp))
                foreach (var n in arr)
                {
                    var ce = em.GetBuffer<Game.Net.ConnectedEdge>(n, true);
                    if (ce.Length != 1) continue;
                    string pn = G.NameOfPrefabOf(ce[0].m_Edge) ?? "";
                    if (pn.IndexOf("Highway", StringComparison.OrdinalIgnoreCase) < 0 && pn.IndexOf("Bridge", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    var p = em.GetComponentData<Game.Net.Node>(n).m_Position;
                    if (!Resources.IsOwned(p.x, p.z)) continue;   // map-edge ends of outside connections
                    ends.Add(p);
                }
            if (ends.Count > 0) Add("dead-end-highway", $"{ends.Count} highway/bridge pieces end without a connection (a missing piece?)", ends.Count, ends.Take(8).Select(p => new { x = Math.Round(p.x), z = Math.Round(p.z) }));
            Core.Perf.Add("audit dead-ends", t0);
            t0 = Core.Perf.Now();
            // messy highway geometry: kinks in a carriageway, crossing/braided carriageways, chains of tiny pieces
            try { found.AddRange(HighwayGeometry()); } catch (Exception e) { Mod.Log.Warn("geometry audit: " + e.Message); }
            // specialized industry: touching / overlapping work areas, and clusters of small same-type extractors
            var exq = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Game.Buildings.Building>(), ComponentType.ReadOnly<Game.Areas.SubArea>() }, None = new[] { ComponentType.ReadOnly<Game.Tools.Temp>(), ComponentType.ReadOnly<Game.Common.Deleted>() } });
            var ex = new List<(Entity b, string prefab, Unity.Mathematics.float2 p, List<Unity.Mathematics.float2> poly)>();
            using (var arr = exq.ToEntityArray(Allocator.Temp))
                foreach (var b in arr)
                {
                    if (!em.HasComponent<Game.Prefabs.PlaceholderBuildingData>(G.PrefabOf(b))) continue;
                    var lot = Actions.AreaActions.LotOf(b); if (lot == Entity.Null) continue;
                    ex.Add((b, G.NameOfPrefabOf(b), Actions.Positions.Of(b).xz, Actions.AreaActions.NodesOf(lot).Select(v => v.xz).ToList()));
                }
            var touching = new List<object>();
            for (int i = 0; i < ex.Count; i++) for (int j = i + 1; j < ex.Count; j++)
            {
                bool t = ex[i].poly.Any(v => Resources.InPolygon(v, ex[j].poly) || Actions.AreaActions.EdgeDistance(v, ex[j].poly) < 8f)
                      || ex[j].poly.Any(v => Resources.InPolygon(v, ex[i].poly) || Actions.AreaActions.EdgeDistance(v, ex[i].poly) < 8f);
                if (t) touching.Add(new { a = Ids.Of(ex[i].b), b = Ids.Of(ex[j].b), at = new { x = Math.Round(ex[i].p.x), z = Math.Round(ex[i].p.y) } });
            }
            if (touching.Count > 0) Add("work-areas-touching", $"{touching.Count} pairs of farm/forestry/ore/oil work areas touch or overlap (they break each other): keep one and grow it with /build/lot", touching.Count, touching.Take(6));
            var clusters = ex.GroupBy(x => x.prefab).Where(g => g.Count() >= 3)
                .Select(g => new { prefab = g.Key, near = g.Count(x => g.Count(y => Unity.Mathematics.math.distance(x.p, y.p) < 400) >= 3) }).Where(c => c.near >= 3).ToList();
            foreach (var c in clusters) Add("extractor-cluster:" + c.prefab, $"{c.near} '{c.prefab}' buildings sit within 400 m of each other: one or two with big fields would do (merge: bulldoze extras, grow the rest with /build/lot)", c.near);
            Core.Perf.Add("audit extractors", t0);
            t0 = Core.Perf.Now();
            try { found.AddRange(Actions.TrafficDoctor.AuditFindings()); } catch (Exception e) { Mod.Log.Warn("traffic audit: " + e.Message); }
            Core.Perf.Add("audit traffic", t0);
            t0 = Core.Perf.Now();
            try { found.AddRange(ChirperAudit.AuditFindings()); } catch (Exception e) { Mod.Log.Warn("chirper audit: " + e.Message); }
            Core.Perf.Add("audit chirper", t0);
            t0 = Core.Perf.Now();
            // ponytail: the service review takes seconds (a visible hitch), so it runs at most every 30 min; faster review = shorter interval
            if (s_ServiceAt < 0) s_ServiceAt = AppDomain.CurrentDomain.GetData("claudecity.serviceAuditAt") as float? ?? -1;   // survives hot reloads (agents reload often)
            if (s_ServiceAt < 0 || UnityEngine.Time.realtimeSinceStartup - s_ServiceAt > 1800) { s_ServiceAt = UnityEngine.Time.realtimeSinceStartup; AppDomain.CurrentDomain.SetData("claudecity.serviceAuditAt", s_ServiceAt); try { s_Service = ClaudeCity.Coverage.ServicePlanner.AuditFindings(); } catch (Exception e) { Mod.Log.Warn("service audit: " + e.Message); } }
            if (s_Service != null) found.AddRange(s_Service);
            Core.Perf.Add("audit services", t0);
            // biggest impact on people first: what stops homes/jobs working, then jams, then comfort, then housekeeping
            foreach (var f in found) f["impact"] = Impact((string)f["key"], (int)f["count"]);
            return found.OrderByDescending(f => (double)f["impact"]).ToList();
        }

        /// <summary>Highway pieces that look and drive badly: sharp kinks where a carriageway continues, carriageways that
        /// cross each other at the same height without a junction (braids), and chains of very short pieces.</summary>
        static List<Dictionary<string, object>> HighwayGeometry()
        {
            var em = G.EM; var res = new List<Dictionary<string, object>>();
            var q = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Game.Net.Edge>(), ComponentType.ReadOnly<Game.Net.Curve>(), ComponentType.ReadOnly<PrefabRef>() }, None = new[] { ComponentType.ReadOnly<Game.Common.Deleted>(), ComponentType.ReadOnly<Game.Tools.Temp>(), ComponentType.ReadOnly<Game.Common.Owner>() } });
            var hw = new List<(Entity e, Game.Net.Edge ed, Colossal.Mathematics.Bezier4x3 bz, float len)>();
            using (var arr = q.ToEntityArray(Allocator.Temp))
                foreach (var e in arr)
                    if ((G.NameOfPrefabOf(e) ?? "").IndexOf("Highway", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        var c = em.GetComponentData<Game.Net.Curve>(e);
                        if (Resources.IsOwned(c.m_Bezier.a.x, c.m_Bezier.a.z) || Resources.IsOwned(c.m_Bezier.d.x, c.m_Bezier.d.z)) hw.Add((e, em.GetComponentData<Game.Net.Edge>(e), c.m_Bezier, c.m_Length));
                    }
            var problems = new List<(Unity.Mathematics.float2 p, string what)>();
            // kinks / tiny pieces at nodes where exactly two highway pieces meet (a plain continuation)
            var byNode = new Dictionary<Entity, List<(Unity.Mathematics.float2 dir, float len)>>();
            foreach (var h in hw)
            {
                void Add(Entity n, Unity.Mathematics.float3 from, Unity.Mathematics.float3 to) { if (!byNode.TryGetValue(n, out var l)) byNode[n] = l = new List<(Unity.Mathematics.float2, float)>(); l.Add((Unity.Mathematics.math.normalizesafe(to.xz - from.xz), h.len)); }
                Add(h.ed.m_Start, h.bz.a, h.bz.b); Add(h.ed.m_End, h.bz.d, h.bz.c);   // direction leaving the node
            }
            foreach (var kv in byNode)
            {
                if (kv.Value.Count != 2 || !em.HasComponent<Game.Net.Node>(kv.Key)) continue;
                if (em.GetBuffer<Game.Net.ConnectedEdge>(kv.Key, true).Length != 2) continue;   // ramps and junctions are fine
                float dev = Unity.Mathematics.math.degrees(Unity.Mathematics.math.acos(Unity.Mathematics.math.clamp(Unity.Mathematics.math.dot(kv.Value[0].dir, -kv.Value[1].dir), -1, 1)));
                var p = em.GetComponentData<Game.Net.Node>(kv.Key).m_Position.xz;
                if (dev > 25) problems.Add((p, $"kink {dev:0} deg"));
                else if (kv.Value[0].len < 25 && kv.Value[1].len < 25) problems.Add((p, "tiny pieces"));
            }
            // braids: two highway pieces crossing at about the same height without sharing a node
            for (int i = 0; i < hw.Count; i++)
                for (int j = i + 1; j < hw.Count; j++)
                {
                    var a = hw[i]; var b = hw[j];
                    if (a.ed.m_Start == b.ed.m_Start || a.ed.m_Start == b.ed.m_End || a.ed.m_End == b.ed.m_Start || a.ed.m_End == b.ed.m_End) continue;
                    if (Unity.Mathematics.math.distance(Colossal.Mathematics.MathUtils.Position(a.bz, 0.5f).xz, Colossal.Mathematics.MathUtils.Position(b.bz, 0.5f).xz) > (a.len + b.len) / 2 + 5) continue;
                    for (int k = 0; k < 8; k++)
                    {
                        var p0 = Colossal.Mathematics.MathUtils.Position(a.bz, k / 8f); var p1 = Colossal.Mathematics.MathUtils.Position(a.bz, (k + 1) / 8f);
                        bool hit = false;
                        for (int m = 0; m < 8 && !hit; m++)
                        {
                            var q0 = Colossal.Mathematics.MathUtils.Position(b.bz, m / 8f); var q1 = Colossal.Mathematics.MathUtils.Position(b.bz, (m + 1) / 8f);
                            var r1 = p1.xz - p0.xz; var r2 = q1.xz - q0.xz; float den = r1.x * r2.y - r1.y * r2.x; if (Unity.Mathematics.math.abs(den) < 1e-4f) continue;
                            float t = ((q0.x - p0.x) * r2.y - (q0.z - p0.z) * r2.x) / den, u = ((q0.x - p0.x) * r1.y - (q0.z - p0.z) * r1.x) / den;
                            if (t < 0 || t > 1 || u < 0 || u > 1) continue;
                            float ya = Unity.Mathematics.math.lerp(p0.y, p1.y, t), yb = Unity.Mathematics.math.lerp(q0.y, q1.y, u);
                            if (Unity.Mathematics.math.abs(ya - yb) < 5f) { problems.Add((Unity.Mathematics.math.lerp(p0.xz, p1.xz, t), "carriageways cross at one level")); hit = true; }
                        }
                        if (hit) break;
                    }
                }
            foreach (var g in problems.GroupBy(x => ((int)Math.Floor(x.p.x / 300), (int)Math.Floor(x.p.y / 300))).Where(g => g.Count() >= 2).OrderByDescending(g => g.Count()).Take(5))
            {
                float cx = g.Average(x => x.p.x), cz = g.Average(x => x.p.y);
                res.Add(new Dictionary<string, object>
                {
                    ["key"] = $"highway-geometry:{Math.Round(cx)},{Math.Round(cz)}",
                    ["text"] = $"messy highway geometry around ({cx:0},{cz:0}): {string.Join(", ", g.GroupBy(x => x.what.StartsWith("kink") ? "kinks" : x.what).Select(k => $"{k.Count()} {k.Key}"))}. Rebuild it cleanly: bulldoze the tangle and place a proper interchange (POST /build/stamp) or straight, symmetric carriageways with smooth ramps",
                    ["count"] = g.Count(),
                    ["where"] = g.Take(8).Select(x => new { x = Math.Round(x.p.x), z = Math.Round(x.p.y), x.what }).ToList(),
                });
            }
            return res;
        }

        /// <summary>Rough "how many people does this hurt, how badly" score for sorting findings.</summary>
        static double Impact(string key, int count)
        {
            string k = key.ToLowerInvariant();
            double w = k.Contains("no water") || k.Contains("no electricity") || k.Contains("no power") || k.Contains("sewage") || k.Contains("pipeline not connected") || k.Contains("no road") || k.Contains("car access") || k.Contains("dirty water") ? 10
                     : k.StartsWith("highway-geometry") ? 4
                     : k.StartsWith("traffic") || k.Contains("highway") || k.Contains("bottleneck") || k.Contains("accident") ? 6
                     : k.StartsWith("service-outgrown") || k.Contains("garbage") || k.Contains("sick") || k.Contains("crime") || k.Contains("fire") ? 5
                     : k.StartsWith("chirper:") || k.StartsWith("noise-homes") || k.Contains("pollution") ? 3
                     : k.StartsWith("work-areas") || k.StartsWith("extractor-cluster") || k.Contains("no customers") || k.Contains("no inputs") ? 2
                     : 1;   // overzoned, undistricted, unused stops, dead ends ...
            return Math.Round(w * Math.Log(1 + count) * 10) / 10;
        }

        /// <summary>Homes with the Noise Pollution icon, grouped by their cause (industry or highway nearby) and place.</summary>
        static List<Dictionary<string, object>> NoiseFindings()
        {
            var em = G.EM; var res = new List<Dictionary<string, object>>();
            var icons = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Icon>(), ComponentType.ReadOnly<Game.Common.Owner>() }, None = new[] { ComponentType.ReadOnly<Game.Common.Deleted>() } });
            var homes = new List<Unity.Mathematics.float2>();
            using (var arr = icons.ToEntityArray(Allocator.Temp))
                foreach (var i in arr)
                {
                    if ((G.NameOfPrefabOf(i) ?? "").IndexOf("Noise", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    var b = em.GetComponentData<Game.Common.Owner>(i).m_Owner;
                    if (G.Alive(b) && em.HasComponent<Game.Buildings.ResidentialProperty>(b)) homes.Add(Actions.Positions.Of(b).xz);
                }
            if (homes.Count < 3) return res;
            // real noise sources: industry (offices also carry IndustrialProperty: not them), and any building whose prefab makes noise
            var srcQ = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Game.Buildings.Building>(), ComponentType.ReadOnly<Game.Objects.Transform>() }, None = new[] { ComponentType.ReadOnly<Game.Common.Deleted>(), ComponentType.ReadOnly<Game.Tools.Temp>(), ComponentType.ReadOnly<Game.Buildings.ResidentialProperty>() } });
            var sources = new List<(Unity.Mathematics.float2 p, string kind, string name, float noise)>();
            using (var arr = srcQ.ToEntityArray(Allocator.Temp))
                foreach (var b in arr)
                {
                    var pf = G.PrefabOf(b);
                    float nz = em.HasComponent<Game.Prefabs.PollutionData>(pf) ? em.GetComponentData<Game.Prefabs.PollutionData>(pf).m_NoisePollution : 0;
                    bool industry = em.HasComponent<Game.Buildings.IndustrialProperty>(b) && !em.HasComponent<Game.Buildings.OfficeProperty>(b);
                    if (!industry && nz <= 0) continue;
                    sources.Add((em.GetComponentData<Game.Objects.Transform>(b).m_Position.xz, industry ? "industry" : "service", G.NameOfPrefabOf(b), industry ? Unity.Mathematics.math.max(nz, 1) : nz));
                }
            (string kind, string name, Unity.Mathematics.float2 at) Cause(Unity.Mathematics.float2 h)
            {
                // the loudest source for its distance within 250 m
                var best = sources.Where(s => Unity.Mathematics.math.distance(s.p, h) < 250).OrderByDescending(s => s.noise / (1 + Unity.Mathematics.math.distance(s.p, h) / 50f)).FirstOrDefault();
                if (best.name != null) return (best.kind, best.name, best.p);
                var hw = Scan.Nets(h, 120).FirstOrDefault(e => (G.NameOfPrefabOf(e) ?? "").Contains("Highway"));
                if (hw != Entity.Null) return ("highway", G.NameOfPrefabOf(hw), Actions.Positions.Of(hw).xz);
                var road = Scan.Nets(h, 60).Where(e => G.EM.HasComponent<Game.Net.Edge>(e) && Scan.NetLayer(G.PrefabOf(e)) == "road").OrderByDescending(e => G.EM.HasComponent<Game.Prefabs.NetGeometryData>(G.PrefabOf(e)) ? G.EM.GetComponentData<Game.Prefabs.NetGeometryData>(G.PrefabOf(e)).m_DefaultWidth : 0f).FirstOrDefault();
                return ("road traffic", road != Entity.Null ? G.NameOfPrefabOf(road) : "busy streets", road != Entity.Null ? Actions.Positions.Of(road).xz : h);
            }
            var causes = homes.Select(h => (h, c: Cause(h))).ToList();
            foreach (var g in causes.GroupBy(x => (x.c.kind, (int)Math.Floor(x.h.x / 400), (int)Math.Floor(x.h.y / 400))).Where(g => g.Count() >= 3).GroupBy(g => g.Key.kind))
            {
                var spots = g.OrderByDescending(x => x.Count()).Take(5).Select(x =>
                {
                    float hx = x.Average(p => p.h.x), hz = x.Average(p => p.h.y);
                    var top = x.GroupBy(p => p.c.name).OrderByDescending(k => k.Count()).First().First().c;
                    return new { x = Math.Round(hx), z = Math.Round(hz), homes = x.Count(), noise = Environment.Pollution(hx, hz).noise, source = top.name, sourceAt = new { x = Math.Round(top.at.x), z = Math.Round(top.at.y) } };
                }).ToList();
                int n = g.Sum(x => x.Count());
                string fix = g.Key == "industry" ? "put an office or commercial buffer (2-3 cell rows) between the homes and the industry, or move the residential edge; trees help a little"
                           : g.Key == "highway" ? "sound barriers along the highway (POST /build/net/replace with a barrier), or offices/commercial along it instead of homes"
                           : g.Key == "service" ? "the named service building is loud (sirens, crowds, machinery): move it to the district edge (POST /build/move) or keep homes 2-3 rows away"
                           : "busy through-traffic on the named road: calm it (Speed Bumps / Heavy Traffic Ban district policies), trees along it, or route through traffic around the homes (traffic loop)";
                res.Add(new Dictionary<string, object> { ["key"] = "noise-homes:" + g.Key, ["text"] = $"{n} homes suffer noise from {g.Key} nearby (noise up to {spots.Max(s => s.noise)}): {fix}", ["count"] = n, ["where"] = spots });
            }
            return res;
        }
    }
}
