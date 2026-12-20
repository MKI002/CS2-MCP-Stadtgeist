using System;
using System.Collections.Generic;
using System.Linq;
using Game.Common;
using Game.Prefabs;
using Game.SceneFlow;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Core
{
    /// <summary>Shortcuts into the game world (main thread only).</summary>
    public static class G
    {
        public static World World => World.DefaultGameObjectInjectionWorld;
        public static EntityManager EM => World.EntityManager;
        public static T Sys<T>() where T : ComponentSystemBase => World.GetOrCreateSystemManaged<T>();
        public static PrefabSystem Prefabs => Sys<PrefabSystem>();
        public static ToolSystem Tools => Sys<ToolSystem>();

        public static bool CityLoaded
        {
            get { var gm = GameManager.instance; return gm != null && gm.gameMode == Game.GameMode.Game && !gm.isGameLoading; }
        }
        public static void RequireCity() { if (!CityLoaded) throw new ApiException(409, "no city is loaded (load a save or start a new city first)"); }

        // ---- prefabs -------------------------------------------------------------------------------
        static Dictionary<string, List<Entity>> s_ByName;
        static int s_PrefabCount;
        public static void InvalidatePrefabIndex() { s_ByName = null; }

        static void EnsureIndex()
        {
            var q = EM.CreateEntityQuery(ComponentType.ReadOnly<PrefabData>());
            int n = q.CalculateEntityCount();
            if (s_ByName != null && n == s_PrefabCount) return;
            s_ByName = new Dictionary<string, List<Entity>>(StringComparer.OrdinalIgnoreCase);
            using (var arr = q.ToEntityArray(Allocator.Temp))
                foreach (var e in arr)
                {
                    if (!Prefabs.TryGetPrefab<PrefabBase>(e, out var p) || p == null) continue;
                    if (!s_ByName.TryGetValue(p.name, out var l)) s_ByName[p.name] = l = new List<Entity>(1);
                    l.Add(e);
                }
            s_PrefabCount = n;
        }

        public static IEnumerable<(string name, Entity entity, PrefabBase prefab)> AllPrefabs()
        {
            EnsureIndex();
            foreach (var kv in s_ByName)
                foreach (var e in kv.Value)
                    if (Prefabs.TryGetPrefab<PrefabBase>(e, out var p)) yield return (kv.Key, e, p);
        }

        /// <summary>Find a prefab by exact name (case-insensitive), optionally of a given C# type.</summary>
        public static T FindPrefab<T>(string name, bool require = true) where T : PrefabBase
        {
            EnsureIndex();
            if (name != null && s_ByName.TryGetValue(name.Trim(), out var list))
                foreach (var e in list)
                    if (Prefabs.TryGetPrefab<PrefabBase>(e, out var p) && p is T t) return t;
            if (!require) return null;
            var close = name == null ? new string[0] : s_ByName.Keys.Where(k => k.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0).Take(12).ToArray();
            throw new ApiException(404, $"no {typeof(T).Name} named '{name}'" + (close.Length > 0 ? $". Did you mean: {string.Join(", ", close)}?" : ". Use GET /prefabs?query=... to search."));
        }

        public static Entity EntityOf(PrefabBase p) => Prefabs.GetEntity(p);
        public static bool IsLocked(Entity prefabEntity) => EM.HasComponent<Locked>(prefabEntity) && EM.IsComponentEnabled<Locked>(prefabEntity);
        public static bool IsLocked(PrefabBase p) => IsLocked(EntityOf(p));

        public static Entity PrefabOf(Entity e) => e != Entity.Null && EM.Exists(e) && EM.HasComponent<PrefabRef>(e) ? EM.GetComponentData<PrefabRef>(e).m_Prefab : Entity.Null;
        public static string PrefabName(Entity prefabEntity) => prefabEntity != Entity.Null && Prefabs.TryGetPrefab<PrefabBase>(prefabEntity, out var p) ? p.name : null;
        public static string NameOfPrefabOf(Entity e) => PrefabName(PrefabOf(e));

        public static bool Alive(Entity e) => e != Entity.Null && EM.Exists(e) && !EM.HasComponent<Deleted>(e);

        public static Entity RequireEntity(string id, string what = "entity")
        {
            var e = Ids.Parse(id);
            if (!Alive(e)) throw new ApiException(404, $"{what} {id} does not exist (it may have been demolished or replaced; look it up again)");
            return e;
        }

        // ---- terrain ---------------------------------------------------------------------------------
        // NOTE: never call GetHeightData(true) from here - waitForPending blocks on a GPU readback
        // and, called repeatedly from the main thread, it hung/crashed the game. Use the CPU copy
        // the camera uses, cached once per frame, and guard against it not existing yet.
        static TerrainHeightData s_Heights; static int s_HeightsFrame = -1;
        public static float TerrainHeight(float x, float z)
        {
            int f = UnityEngine.Time.frameCount;
            if (f != s_HeightsFrame) { s_Heights = Sys<TerrainSystem>().GetHeightData(false); s_HeightsFrame = f; }
            if (!s_Heights.isCreated || s_Heights.heights.Length < 4 || s_Heights.resolution.x < 4) return 0f;
            var data = s_Heights;
            return TerrainUtils.SampleHeight(ref data, new float3(x, 0, z));
        }
        /// <summary>Surface water depth at a point (0 = dry). CPU copy of the water simulation, never blocks on the GPU.</summary>
        static Game.Simulation.WaterSurfaceData<Game.Simulation.SurfaceWater> s_Water; static int s_WaterFrame = -1;
        public static float WaterDepth(float x, float z)
        {
            int f = UnityEngine.Time.frameCount;
            if (f != s_WaterFrame)
            {
                var ws = Sys<Game.Simulation.WaterSystem>();
                if (ws == null) return 0f;
                s_Water = ws.GetSurfaceData(out var deps); deps.Complete(); s_WaterFrame = f;
            }
            if (!s_Water.isCreated || s_Water.depths.Length < 4 || s_Water.resolution.x < 2) return 0f;
            var data = s_Water;
            return Game.Simulation.WaterUtils.SampleDepth(ref data, new float3(x, 0, z));
        }
        public static float3 Ground(float x, float z) => new float3(x, TerrainHeight(x, z), z);

        public static string Money(long v) => v.ToString("N0");
    }
}
