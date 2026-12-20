using System.Linq;
using ClaudeCity.Core;
using Game.City;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;

namespace ClaudeCity.Query
{
    public static class Progression
    {
        public static string CurrentMilestoneName()
        {
            var em = G.EM;
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<MilestoneLevel>());
            if (q.IsEmptyIgnoreFilter) return null;
            int lvl = q.GetSingleton<MilestoneLevel>().m_AchievedMilestone;
            var mq = em.CreateEntityQuery(ComponentType.ReadOnly<MilestoneData>(), ComponentType.ReadOnly<PrefabData>());
            using (var arr = mq.ToEntityArray(Allocator.Temp))
                foreach (var e in arr)
                    if (em.GetComponentData<MilestoneData>(e).m_Index == lvl) return G.PrefabName(e) + $" (#{lvl})";
            return "#" + lvl;
        }
    }
}
