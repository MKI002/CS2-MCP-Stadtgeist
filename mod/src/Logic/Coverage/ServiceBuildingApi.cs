using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Game.Areas;
using Game.Common;
using Game.Policies;
using Game.Prefabs;
using Game.UI.InGame;
using Unity.Collections;
using Unity.Entities;

namespace ClaudeCity.Query
{
    /// <summary>Service-building info panel actions (on/off, emptying, service districts, historical) and district management.</summary>
    public sealed class ServiceBuildingApi
    {
        static bool PolicyActive(Entity target, Entity policy)
        {
            if (!G.EM.HasBuffer<Policy>(target)) return false;
            foreach (var p in G.EM.GetBuffer<Policy>(target)) if (p.m_Policy == policy) return (p.m_Flags & PolicyFlags.Active) != 0;
            return false;
        }

        static Entity PolicyEntity(string name) => G.EntityOf(G.FindPrefab<PolicyPrefab>(name));
        static string Name(Entity e) => G.Sys<Game.UI.NameSystem>().GetRenderedLabelName(e);

        static object State(Entity b)
        {
            var bd = G.EM.GetComponentData<Game.Buildings.Building>(b);
            return new
            {
                id = Ids.Of(b), name = Name(b),
                active = !PolicyActive(b, PolicyEntity("Out of Service")),
                emptying = PolicyActive(b, PolicyEntity("Empty")),
                historical = (bd.m_Flags & Game.Buildings.BuildingFlags.Historical) != 0,
                serves = G.EM.HasBuffer<ServiceDistrict>(b)
                    ? (G.EM.GetBuffer<ServiceDistrict>(b).Length == 0 ? (object)"whole city" : G.EM.GetBuffer<ServiceDistrict>(b).ToNativeArray(Allocator.Temp).ToArray().Select(d => new { id = Ids.Of(d.m_District), name = Name(d.m_District) }).ToList())
                    : null,
            };
        }

        [Api("POST /building/service", "Info-panel switches of a building: active (false = turn the service building off / out of service, saves upkeep), emptying (landfill / cemetery / storage: haul everything out to free capacity), historical (growable keeps its level and look), serve (district ids this service building is limited to; [] = whole city; like the panel's service-district picker). Call with only id to read the current state.",
            Args = "id (building); active; emptying; historical; serve [district ids] | addServe / removeServe [ids]; showPanel (default true)")]
        IEnumerator Set(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            var b = G.RequireEntity(r.Require("id"), "building");
            if (!G.EM.HasComponent<Game.Buildings.Building>(b)) throw new ApiException(400, "not a building");
            bool change = r.Has("active") || r.Has("emptying") || r.Has("historical") || r.Has("serve") || r.Has("addServe") || r.Has("removeServe");
            var sel = G.Sys<SelectedInfoUISystem>();
            bool show = change && r.Bool("showPanel", true);
            if (show) { sel.SetSelection(b); yield return new WaitFrames(10); }
            var pol = G.Sys<PoliciesUISystem>();
            if (r.Has("active")) pol.SetPolicy(b, PolicyEntity("Out of Service"), !r.Bool("active"));
            if (r.Has("emptying")) pol.SetPolicy(b, PolicyEntity("Empty"), r.Bool("emptying"));
            if (r.Has("historical"))
            {
                var bd = G.EM.GetComponentData<Game.Buildings.Building>(b);
                if (r.Bool("historical")) bd.m_Flags |= Game.Buildings.BuildingFlags.Historical; else bd.m_Flags &= ~Game.Buildings.BuildingFlags.Historical;
                G.EM.SetComponentData(b, bd);
            }
            if (r.Has("serve") || r.Has("addServe") || r.Has("removeServe"))
            {
                if (!G.EM.HasBuffer<ServiceDistrict>(b)) throw new ApiException(400, "this building can't be limited to districts (only city service buildings)");
                var cur = new List<Entity>(G.EM.GetBuffer<ServiceDistrict>(b).ToNativeArray(Allocator.Temp).ToArray().Select(d => d.m_District));
                if (r.Has("serve")) cur = r.Get<string[]>("serve").Select(id => G.RequireEntity(id, "district")).ToList();
                foreach (var id in r.Get<string[]>("addServe") ?? new string[0]) { var d = G.RequireEntity(id, "district"); if (!cur.Contains(d)) cur.Add(d); }
                foreach (var id in r.Get<string[]>("removeServe") ?? new string[0]) cur.Remove(G.RequireEntity(id, "district"));
                if (cur.Any(d => !G.EM.HasComponent<District>(d))) throw new ApiException(400, "serve ids must be districts (GET /districts)");
                var buf = G.EM.GetBuffer<ServiceDistrict>(b);
                buf.Clear();
                foreach (var d in cur) buf.Add(new ServiceDistrict(d));
            }
            if (show) { yield return new WaitSeconds(1.5f); sel.SetSelection(Entity.Null); }
            else yield return new WaitFrames(4);
            yield return State(b);
        }

        [Api("GET /buildings", "List buildings city-wide (default: everything except growable homes/shops/offices/industry): id, name, prefab, kind, position, active. Filter by kind (school, healthcare, garbage, power, water, park, transport, police, fire, deathcare, post, telecom, admin, research, extractor, residential...) or prefab substring.",
            Args = "kind; prefab (substring); limit (default 200)")]
        object Buildings(ApiRequest r)
        {
            G.RequireCity();
            string kind = r.Str("kind"), pf = r.Str("prefab")?.ToLowerInvariant();
            var growable = new HashSet<string> { "residential", "commercial", "office", "industrial" };
            var off = PolicyEntity("Out of Service");
            var q = G.EM.CreateEntityQuery(ComponentType.ReadOnly<Game.Buildings.Building>(), ComponentType.ReadOnly<Game.Objects.Transform>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Game.Tools.Temp>(), ComponentType.Exclude<Owner>());
            using (var a = q.ToEntityArray(Allocator.Temp))
                return a.ToArray().Select(e => (e, k: Scan.BuildingKind(e), p: G.NameOfPrefabOf(e)))
                    .Where(x => kind != null ? x.k == kind : (pf != null || !growable.Contains(x.k)))
                    .Where(x => pf == null || (x.p ?? "").ToLowerInvariant().Contains(pf))
                    .Take(r.Int("limit", 200))
                    .Select(x => { var t = G.EM.GetComponentData<Game.Objects.Transform>(x.e).m_Position; return new { id = Ids.Of(x.e), name = Name(x.e), prefab = x.p, kind = x.k, x = (int)t.x, z = (int)t.z, active = !PolicyActive(x.e, off) }; })
                    .ToList();
        }

        [Api("GET /districts", "Every district: id, name, centre, active district policies.")]
        object Districts(ApiRequest r)
        {
            G.RequireCity();
            var q = G.EM.CreateEntityQuery(ComponentType.ReadOnly<District>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Game.Tools.Temp>());
            using (var a = q.ToEntityArray(Allocator.Temp))
                return a.ToArray().Select(d =>
                {
                    var nodes = G.EM.HasBuffer<Node>(d) ? G.EM.GetBuffer<Node>(d).ToNativeArray(Allocator.Temp).ToArray() : new Node[0];
                    var c = nodes.Length == 0 ? Unity.Mathematics.float3.zero : nodes.Aggregate(Unity.Mathematics.float3.zero, (s, n) => s + n.m_Position) / nodes.Length;
                    var pols = G.EM.HasBuffer<Policy>(d) ? G.EM.GetBuffer<Policy>(d).ToNativeArray(Allocator.Temp).ToArray().Where(p => (p.m_Flags & PolicyFlags.Active) != 0).Select(p => G.PrefabName(p.m_Policy)).ToList() : new List<string>();
                    return new { id = Ids.Of(d), name = Name(d), x = (int)c.x, z = (int)c.z, policies = pols };
                }).ToList();
        }

        [Api("POST /district/delete", "Remove a district (like its info panel's delete button). Buildings and zoning stay; district policies stop applying.", Args = "id (district)")]
        object DeleteDistrict(ApiRequest r)
        {
            G.RequireCity();
            var d = G.RequireEntity(r.Require("id"), "district");
            if (!G.EM.HasComponent<District>(d)) throw new ApiException(400, "not a district");
            G.Sys<Game.EndFrameBarrier>().CreateCommandBuffer().AddComponent<Deleted>(d);
            return new { ok = true, deleted = Ids.Of(d) };
        }
    }
}
