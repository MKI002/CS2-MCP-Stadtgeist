using ClaudeCity.Core;
using Unity.Collections;
using Unity.Entities;

namespace ClaudeCity.Coverage
{
    /// <summary>
    /// Keeps hand-placed (plopped) growables alive where the zone grid can't fully cover their lot (curved lanes, odd blocks):
    /// the game's zone check condemns such a building and the demolition system then removes it. A growable the player marked
    /// historical is one they want to keep, so it never stays condemned. Called from the autopilot tick.
    /// </summary>
    public static class PlopKeeper
    {
        // ponytail: rule is "historical + condemned => keep"; vanilla would still demolish historical houses on dezoned land
        static float s_Next; static EntityQuery? s_Query;
        public static int Update(float now)
        {
            if (now < s_Next || !G.CityLoaded) return 0;
            if (now < float.MaxValue) s_Next = now + 0.2f;   // 5x a second: the demolition roll comes quickly after condemnation
            var em = G.EM;
            var q = s_Query ?? (s_Query = em.CreateEntityQuery(ComponentType.ReadOnly<Game.Buildings.Condemned>(), ComponentType.ReadOnly<Game.Buildings.Building>(), ComponentType.Exclude<Game.Common.Deleted>(), ComponentType.Exclude<Game.Tools.Temp>())).Value;
            if (q.IsEmptyIgnoreFilter) return 0;
            int kept = 0;
            using (var a = q.ToEntityArray(Allocator.Temp))
                foreach (var e in a)
                {
                    if ((em.GetComponentData<Game.Buildings.Building>(e).m_Flags & Game.Buildings.BuildingFlags.Historical) == 0) continue;
                    if (!em.HasComponent<Game.Prefabs.SpawnableBuildingData>(G.PrefabOf(e))) continue;
                    em.RemoveComponent<Game.Buildings.Condemned>(e);
                    try { var icons = G.Sys<Game.Notifications.IconCommandSystem>().CreateCommandBuffer(); icons.Remove(e, G.EM.CreateEntityQuery(ComponentType.ReadOnly<Game.Prefabs.BuildingConfigurationData>()).GetSingleton<Game.Prefabs.BuildingConfigurationData>().m_CondemnedNotification); } catch { }
                    kept++;
                }
            return kept;
        }
    }
}
