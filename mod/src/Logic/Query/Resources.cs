using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Game.Areas;
using Game.Simulation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Query
{
    /// <summary>Natural resources (fertility, ore, oil, forest), owned land, existing lots: what a work area can use.</summary>
    public static class Resources
    {
        static NativeArray<NaturalResourceCell> s_Map; static int s_Frame = -1;
        static NativeArray<NaturalResourceCell> Map()
        {
            int f = UnityEngine.Time.frameCount;
            if (f != s_Frame)
            {
                var sys = G.Sys<NaturalResourceSystem>();
                s_Map = sys.GetMap(true, out var deps); deps.Complete(); s_Frame = f;
            }
            return s_Map;
        }

        public static MapFeature FeatureFromName(string prefabName)
        {
            var n = prefabName ?? "";
            if (n.IndexOf("Agricult", StringComparison.OrdinalIgnoreCase) >= 0) return MapFeature.FertileLand;
            if (n.IndexOf("Forest", StringComparison.OrdinalIgnoreCase) >= 0) return MapFeature.Forest;
            if (n.IndexOf("Oil", StringComparison.OrdinalIgnoreCase) >= 0) return MapFeature.Oil;
            if (n.IndexOf("Stone", StringComparison.OrdinalIgnoreCase) >= 0) return MapFeature.None;   // stone quarries need no deposit
            if (n.IndexOf("Ore", StringComparison.OrdinalIgnoreCase) >= 0 || n.IndexOf("Coal", StringComparison.OrdinalIgnoreCase) >= 0) return MapFeature.Ore;
            return MapFeature.None;
        }

        /// <summary>Remaining amount (base - used) at a point; forest = 1 per tree within 8 m (approximation).</summary>
        public static float Amount(MapFeature f, float x, float z)
        {
            var map = Map();
            if (!map.IsCreated || map.Length == 0) return 0;
            var p = new float3(x, 0, z);
            NaturalResourceAmount a;
            switch (f)
            {
                case MapFeature.FertileLand: a = NaturalResourceSystem.GetFertilityAmount(p, map); break;
                case MapFeature.Oil: a = NaturalResourceSystem.GetOilAmount(p, map); break;
                case MapFeature.Ore: a = NaturalResourceSystem.GetOreAmount(p, map); break;
                default: return 0;
            }
            return math.max(0, a.m_Base - a.m_Used);
        }

        // ---- owned land --------------------------------------------------------------------------------
        static EntityQuery s_Tiles; static World s_W;
        static List<(TileBounds b, bool owned)> s_TileCache; static int s_TileFrame = -1;
        public static bool IsOwned(float x, float z)
        {
            if (s_TileCache == null || UnityEngine.Time.frameCount - s_TileFrame > 120 || s_W != G.World)
            {
                if (s_W != G.World) { s_W = G.World; s_Tiles = G.EM.CreateEntityQuery(ComponentType.ReadOnly<MapTile>(), ComponentType.ReadOnly<Game.Areas.Node>()); }
                s_TileCache = new List<(TileBounds, bool)>(); var em = G.EM;
                using (var es = s_Tiles.ToEntityArray(Allocator.TempJob))
                    foreach (var e in es)
                    {
                        var nodes = em.GetBuffer<Game.Areas.Node>(e, true); if (nodes.Length == 0) continue;
                        float2 mn = nodes[0].m_Position.xz, mx = mn;
                        for (int i = 1; i < nodes.Length; i++) { mn = math.min(mn, nodes[i].m_Position.xz); mx = math.max(mx, nodes[i].m_Position.xz); }
                        s_TileCache.Add((new TileBounds(mn, mx), !em.HasComponent<Game.Common.Native>(e)));
                    }
                s_TileFrame = UnityEngine.Time.frameCount;
            }
            foreach (var (b, owned) in s_TileCache)
                if (x >= b.min.x && x <= b.max.x && z >= b.min.y && z <= b.max.y) return owned;
            return false;
        }

        /// <summary>Bounds of every owned map tile (min, max).</summary>
        public static List<(float2 min, float2 max)> OwnedTiles()
        {
            IsOwned(0, 0);   // refresh the cache
            return s_TileCache.Where(t => t.owned).Select(t => (t.b.min, t.b.max)).ToList();
        }

        // ---- existing lots (other work areas) -----------------------------------------------------------
        public static List<List<float2>> LotPolygons(float2 c, float r, Entity except)
        {
            var res = new List<List<float2>>(); var em = G.EM;
            foreach (var a in Scan.Areas(c, r))
            {
                if (a == except || !em.HasComponent<Game.Areas.Lot>(a)) continue;
                var nodes = em.GetBuffer<Game.Areas.Node>(a, true);
                res.Add(Enumerable.Range(0, nodes.Length).Select(i => nodes[i].m_Position.xz).ToList());
            }
            return res;
        }

        public static bool InPolygon(float2 p, IList<float2> poly)
        {
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
                if ((poly[i].y > p.y) != (poly[j].y > p.y) && p.x < (poly[j].x - poly[i].x) * (p.y - poly[i].y) / (poly[j].y - poly[i].y) + poly[i].x) inside = !inside;
            return inside;
        }
    }

    struct TileBounds { public float2 min, max; public TileBounds(float2 a, float2 b) { min = a; max = b; } }
}
