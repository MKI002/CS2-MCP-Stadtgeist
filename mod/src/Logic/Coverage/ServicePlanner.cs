using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Query;
using Game.Buildings;
using Game.Citizens;
using Game.Prefabs;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Coverage
{
    /// <summary>
    /// Which size of school / clinic / station fits an area: local demand (people by age around a point) against the capacity
    /// of every variant and its upgrades, and a review of existing service buildings the area has outgrown.
    /// </summary>
    public sealed partial class ServicePlanner
    {
        sealed class Kind
        {
            public string Name, Unit; public int Level;   // Level: school education level (0 = not a school)
            public Func<Entity, bool> IsPrefab;           // prefab entity of this kind
            public Func<Entity, Entity, int> Capacity;    // (building or Null, prefab) -> capacity incl. upgrades when building given
            public Func<Entity, int?> Usage;              // building -> people using it now (null = unknown)
            public Func<Pop, float> Demand;               // capacity units the population needs
            public Func<Pop, float> Max = p => float.MaxValue;   // the most this population could ever use (e.g. every teen in high school)
        }
        struct Pop { public int children, teens, adults, elderly; public int All => children + teens + adults + elderly; }

        static int Cap<T>(Entity b, Entity pf, Func<T, int> f) where T : unmanaged, IComponentData, ICombineData<T>
        {
            var em = G.EM;
            if (b != Entity.Null && UpgradeUtils.TryGetCombinedComponent<T>(em, b, pf, out var c)) return f(c);
            return em.HasComponent<T>(pf) ? f(em.GetComponentData<T>(pf)) : 0;
        }
        static int? Buf<T>(Entity b) where T : unmanaged, IBufferElementData => G.EM.HasBuffer<T>(b) ? G.EM.GetBuffer<T>(b).Length : (int?)null;
        static bool SchoolLevel(Entity pf, int lvl) => G.EM.HasComponent<SchoolData>(pf) && G.EM.GetComponentData<SchoolData>(pf).m_EducationLevel == lvl;

        // ponytail: per-capita ratios are rough rules of thumb, not the game's formulas; usage of existing buildings (students,
        // patients) is the real signal and wins where it is known. Tune the numbers here if the game disagrees.
        static readonly Kind[] s_Kinds =
        {
            new Kind { Name = "elementary", Unit = "students", Level = 1, IsPrefab = pf => SchoolLevel(pf, 1), Capacity = (b, pf) => Cap<SchoolData>(b, pf, d => d.m_StudentCapacity), Usage = Buf<Game.Buildings.Student>, Demand = p => p.children * 0.9f, Max = p => p.children * 1.1f },
            new Kind { Name = "highschool", Unit = "students", Level = 2, IsPrefab = pf => SchoolLevel(pf, 2), Capacity = (b, pf) => Cap<SchoolData>(b, pf, d => d.m_StudentCapacity), Usage = Buf<Game.Buildings.Student>, Demand = p => p.teens * 0.8f, Max = p => p.teens * 1.1f },
            new Kind { Name = "college", Unit = "students", Level = 3, IsPrefab = pf => SchoolLevel(pf, 3), Capacity = (b, pf) => Cap<SchoolData>(b, pf, d => d.m_StudentCapacity), Usage = Buf<Game.Buildings.Student>, Demand = p => p.adults * 0.06f, Max = p => p.adults * 0.15f },
            new Kind { Name = "university", Unit = "students", Level = 4, IsPrefab = pf => SchoolLevel(pf, 4), Capacity = (b, pf) => Cap<SchoolData>(b, pf, d => d.m_StudentCapacity), Usage = Buf<Game.Buildings.Student>, Demand = p => p.adults * 0.04f, Max = p => p.adults * 0.1f },
            new Kind { Name = "healthcare", Unit = "patients", IsPrefab = pf => G.EM.HasComponent<HospitalData>(pf), Capacity = (b, pf) => Cap<HospitalData>(b, pf, d => d.m_PatientCapacity), Usage = Buf<Game.Buildings.Patient>, Demand = p => p.All / 120f + p.elderly / 60f },
            new Kind { Name = "police", Unit = "patrol cars", IsPrefab = pf => G.EM.HasComponent<PoliceStationData>(pf) && G.EM.GetComponentData<PoliceStationData>(pf).m_PatrolCarCapacity > 0, Capacity = (b, pf) => Cap<PoliceStationData>(b, pf, d => d.m_PatrolCarCapacity), Usage = b => null, Demand = p => p.All / 1200f },
            new Kind { Name = "fire", Unit = "fire engines", IsPrefab = pf => G.EM.HasComponent<FireStationData>(pf) && G.EM.GetComponentData<FireStationData>(pf).m_FireEngineCapacity > 0, Capacity = (b, pf) => Cap<FireStationData>(b, pf, d => d.m_FireEngineCapacity), Usage = b => null, Demand = p => p.All / 1500f },
            new Kind { Name = "deathcare", Unit = "hearses", IsPrefab = pf => G.EM.HasComponent<DeathcareFacilityData>(pf) && G.EM.GetComponentData<DeathcareFacilityData>(pf).m_HearseCapacity > 0, Capacity = (b, pf) => Cap<DeathcareFacilityData>(b, pf, d => d.m_HearseCapacity), Usage = b => null, Demand = p => p.All / 2500f + p.elderly / 800f },
            new Kind { Name = "post", Unit = "post vans", IsPrefab = pf => G.EM.HasComponent<PostFacilityData>(pf) && G.EM.GetComponentData<PostFacilityData>(pf).m_PostVanCapacity > 0, Capacity = (b, pf) => Cap<PostFacilityData>(b, pf, d => d.m_PostVanCapacity), Usage = b => null, Demand = p => p.All / 1500f },
            new Kind { Name = "garbage", Unit = "garbage trucks", IsPrefab = pf => G.EM.HasComponent<GarbageFacilityData>(pf) && G.EM.GetComponentData<GarbageFacilityData>(pf).m_VehicleCapacity > 0, Capacity = (b, pf) => Cap<GarbageFacilityData>(b, pf, d => d.m_VehicleCapacity), Usage = b => null, Demand = p => p.All / 1500f },
        };

        static Kind KindOf(string s) => s_Kinds.FirstOrDefault(k => k.Name.Equals(s, StringComparison.OrdinalIgnoreCase))
            ?? throw new ApiException(400, "service must be one of: " + string.Join(", ", s_Kinds.Select(k => k.Name)));

        // counting citizens is the expensive part: reuse a count for the same ~200 m cell for a minute (review / audit ask a lot)
        static readonly Dictionary<(int, int, int), (float t, Pop p)> s_PopCache = new Dictionary<(int, int, int), (float, Pop)>();
        static Pop PeopleAround(float2 c, float radius)
        {
            var key = ((int)math.floor(c.x / 200), (int)math.floor(c.y / 200), (int)radius);
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (s_PopCache.TryGetValue(key, out var hit) && now - hit.t < 60) return hit.p;
            var pop = Count(c, radius);
            if (s_PopCache.Count > 2000) s_PopCache.Clear();
            s_PopCache[key] = (now, pop);
            return pop;
        }

        static Pop Count(float2 c, float radius)
        {
            var em = G.EM; var pop = new Pop();
            foreach (var b in Scan.Objects(c, radius))
            {
                if (!em.HasComponent<ResidentialProperty>(b) || !em.HasBuffer<Renter>(b)) continue;
                foreach (var rent in em.GetBuffer<Renter>(b))
                {
                    if (!em.HasBuffer<HouseholdCitizen>(rent.m_Renter)) continue;
                    foreach (var hc in em.GetBuffer<HouseholdCitizen>(rent.m_Renter))
                    {
                        if (!em.HasComponent<Citizen>(hc.m_Citizen)) continue;
                        switch (em.GetComponentData<Citizen>(hc.m_Citizen).GetAge())
                        {
                            case CitizenAge.Child: pop.children++; break;
                            case CitizenAge.Teen: pop.teens++; break;
                            case CitizenAge.Adult: pop.adults++; break;
                            default: pop.elderly++; break;
                        }
                    }
                }
            }
            return pop;
        }

        static List<(Entity e, string name, int cap, int cost, bool locked)> Variants(Kind k)
        {
            var em = G.EM;
            return G.AllPrefabs().Where(x => k.IsPrefab(x.entity) && em.HasComponent<BuildingData>(x.entity) && em.HasComponent<UIObjectData>(x.entity) && !em.HasComponent<ServiceUpgradeData>(x.entity))
                .Select(x => (x.entity, x.name, k.Capacity(Entity.Null, x.entity), em.HasComponent<PlaceableObjectData>(x.entity) ? (int)em.GetComponentData<PlaceableObjectData>(x.entity).m_ConstructionCost : 0, G.IsLocked(x.entity)))
                .Where(v => v.Item3 > 0).OrderBy(v => v.Item3).ThenBy(v => v.Item4).ToList();
        }

        /// <summary>Upgrades of a building's prefab that add capacity of this kind and aren't installed yet.</summary>
        static List<object> FreeUpgrades(Kind k, Entity building)
        {
            var em = G.EM; var pf = G.PrefabOf(building);
            if (!em.HasBuffer<BuildingUpgradeElement>(pf)) return new List<object>();
            var installed = em.HasBuffer<InstalledUpgrade>(building) ? em.GetBuffer<InstalledUpgrade>(building).ToNativeArray(Allocator.Temp).ToArray().Select(u => G.PrefabOf(u.m_Upgrade)).ToList() : new List<Entity>();
            return em.GetBuffer<BuildingUpgradeElement>(pf).ToNativeArray(Allocator.Temp).ToArray().Select(u => u.m_Upgrade)
                .Where(u => !installed.Contains(u)).Select(u => (u, add: k.Capacity(Entity.Null, u)))
                .Where(x => x.add > 0)
                .Select(x => (object)new { upgrade = G.PrefabName(x.u), adds = x.add, locked = G.IsLocked(x.u), cost = em.HasComponent<PlaceableObjectData>(x.u) ? (int)em.GetComponentData<PlaceableObjectData>(x.u).m_ConstructionCost : 0, placeable = em.HasComponent<PlaceableObjectData>(x.u) }).ToList();
        }

        /// <summary>Upgrades to install on these buildings (fullest first, biggest gain first) until 'gap' is closed; unlocked only.</summary>
        static List<(Entity building, Entity upgrade, int adds, bool placeable)> UpgradePlan(Kind k, IEnumerable<Entity> buildings, float gap, float2? near = null)
        {
            var em = G.EM; var plan = new List<(Entity, Entity, int, bool)>(); float left = gap;
            // closest to the spot asked about first (when given), then the fullest
            var order = buildings.OrderBy(b => near.HasValue ? (int)(math.distance(Actions.Positions.Of(b).xz, near.Value) / 150f) : 0)
                .ThenByDescending(b => { int c = k.Capacity(b, G.PrefabOf(b)); var u = k.Usage(b); return u.HasValue && c > 0 ? u.Value / (float)c : 0.5f; });
            foreach (var b in order)
            {
                if (left <= 0) break;
                var pf = G.PrefabOf(b);
                if (!em.HasBuffer<BuildingUpgradeElement>(pf)) continue;
                var installed = em.HasBuffer<InstalledUpgrade>(b) ? em.GetBuffer<InstalledUpgrade>(b).ToNativeArray(Allocator.Temp).ToArray().Select(u => G.PrefabOf(u.m_Upgrade)).ToList() : new List<Entity>();
                foreach (var (u, add) in em.GetBuffer<BuildingUpgradeElement>(pf).ToNativeArray(Allocator.Temp).ToArray().Select(x => x.m_Upgrade)
                             .Where(u => !installed.Contains(u) && !G.IsLocked(u)).Select(u => (u, add: k.Capacity(Entity.Null, u))).Where(x => x.add > 0).OrderByDescending(x => x.add))
                {
                    if (left <= 0) break;
                    plan.Add((b, u, add, em.HasComponent<PlaceableObjectData>(u)));
                    left -= add;
                }
            }
            return plan;
        }

        static object Describe(List<(Entity building, Entity upgrade, int adds, bool placeable)> plan) => plan.Select(p => new
        {
            building = Ids.Of(p.building), buildingPrefab = G.NameOfPrefabOf(p.building), upgrade = G.PrefabName(p.upgrade), p.adds,
            call = p.placeable ? $"POST /build/place {{prefab:'{G.PrefabName(p.upgrade)}', parent:'{Ids.Of(p.building)}', at: next to the building}}" : $"POST /build/upgrade {{building:'{Ids.Of(p.building)}', prefab:'{G.PrefabName(p.upgrade)}'}}",
        }).ToList();

        static List<Entity> Existing(Kind k, float2? c = null, float radius = 0)
        {
            var q = G.EM.CreateEntityQuery(ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<Game.Objects.Transform>(), ComponentType.Exclude<Game.Common.Deleted>(), ComponentType.Exclude<Game.Tools.Temp>(), ComponentType.Exclude<Game.Common.Owner>());
            using (var a = q.ToEntityArray(Allocator.Temp))
                return a.ToArray().Where(e => k.IsPrefab(G.PrefabOf(e)) && (c == null || math.distance(Actions.Positions.Of(e).xz, c.Value) <= radius)).ToList();
        }

        [Api("GET /plan/service", "Which size of a service building fits an area: counts the people living within 'radius' (children, teens, adults, elderly), what they need (students, patients, patrol cars...), what nearby buildings of that service already provide (capacity incl. upgrades, current use), and recommends the variant that closes the gap (bigger school, hospital instead of clinic...) or an upgrade of an existing building. Use before /build/place for any service building.",
            Args = "prefab (optional: dry-run of place's auto-size for that prefab at x,z); service elementary|highschool|college|university|healthcare|police|fire|deathcare|post|garbage; x,z; radius (m, default 1000)")]
        object Plan(ApiRequest r)
        {
            G.RequireCity();
            if (r.Has("prefab"))
            {
                // dry run of what /build/place's auto-size would do for this prefab here
                var req = G.FindPrefab<PrefabBase>(r.Str("prefab"));
                var big = PickVariant(req, G.Ground(r.RequireFloat("x"), r.RequireFloat("z")), out var why);
                return new { requested = req.name, place = big?.name ?? req.name, upsized = big != null, why };
            }
            var k = KindOf(r.Require("service"));
            var c = new float2(r.RequireFloat("x"), r.RequireFloat("z")); float rad = r.Float("radius", 1000);
            var pop = PeopleAround(c, rad);
            float need = k.Demand(pop);
            var near = Existing(k, c, rad).Select(e => (e, cap: k.Capacity(e, G.PrefabOf(e)), use: k.Usage(e))).ToList();
            int have = near.Sum(x => x.cap);
            need = Adjust(k, pop, have, near.Select(x => x.use).ToList());
            float gap = need - have;
            var vars = Variants(k);
            var open = vars.Where(v => !v.locked).ToList();
            var pick = gap <= 0 ? (open.Count > 0 ? open[0] : default) : open.FirstOrDefault(v => v.cap >= gap);
            if (gap > 0 && pick.e == Entity.Null && open.Count > 0) pick = open.Last();
            var ups = gap > 0 ? UpgradePlan(k, near.Select(x => x.e), gap) : new List<(Entity building, Entity upgrade, int adds, bool placeable)>();
            float afterUps = gap - ups.Sum(u => u.adds);
            if (gap > 0 && afterUps > 0) pick = open.FirstOrDefault(v => v.cap >= afterUps).e != Entity.Null ? open.First(v => v.cap >= afterUps) : (open.Count > 0 ? open.Last() : default);
            string advice = gap <= 0 ? $"covered: nearby {k.Name} buildings provide {have} {k.Unit} for a need of about {need:0}"
                : afterUps <= 0 ? $"short by about {gap:0} {k.Unit}: install {ups.Count} upgrade(s) on the existing buildings (adds {ups.Sum(u => u.adds)}), no new building needed - POST /build/service/expand does it"
                : $"short by about {gap:0} {k.Unit}: " + (ups.Count > 0 ? $"first install {ups.Count} upgrade(s) (adds {ups.Sum(u => u.adds)}), then " : "") + $"build {pick.name} ({pick.cap} {k.Unit})" + (pick.cap < afterUps ? $"; even the biggest unlocked variant isn't enough, so plan {(int)math.ceil(afterUps / math.max(1, pick.cap))}" : "");
            return new
            {
                service = k.Name, unit = k.Unit, radius = rad, people = new { pop.children, pop.teens, pop.adults, pop.elderly, total = pop.All },
                need = math.round(need), have, gap = math.round(gap), recommended = afterUps > 0 ? pick.name : null, upgradesFirst = Describe(ups), advice,
                existing = near.Select(x => new { id = Ids.Of(x.e), prefab = G.NameOfPrefabOf(x.e), capacity = x.cap, inUse = x.use, upgrades = FreeUpgrades(k, x.e) }).ToList(),
                variants = vars.Select(v => new { prefab = v.name, capacity = v.cap, cost = v.cost, v.locked, unlock = v.locked ? ProgressionApi.WhyLocked(v.e) : null }).ToList(),
            };
        }

        static IEnumerable<Dictionary<string, object>> Review(string only = null)
        {
            foreach (var k in s_Kinds.Where(x => only == null || x.Name.Equals(only, StringComparison.OrdinalIgnoreCase)))
            {
                var all = Existing(k);
                if (all.Count == 0)
                {
                    // none at all although the city needs one (playtest: 8 600 residents, no high school): say so
                    var smallest = Variants(k).Where(v => !v.locked).OrderBy(v => v.cap).FirstOrDefault();
                    if (smallest.e == Entity.Null) continue;
                    var city = PeopleAround(float2.zero, 100000f); float need = k.Demand(city);
                    if (need < math.max(1, smallest.cap * 0.5f)) continue;
                    yield return new Dictionary<string, object>
                    {
                        ["key"] = $"service-missing:{k.Name}", ["text"] = $"no {k.Name} building at all: the city's {city.All} residents need ~{need:0} {k.Unit} (the smallest, {smallest.name}, has {smallest.cap})",
                        ["count"] = 1, ["where"] = null, ["building"] = null, ["service"] = k.Name, ["verdict"] = "missing", ["capacity"] = 0, ["need"] = math.round(need), ["inUse"] = null,
                        ["proposal"] = $"place a {k.Name} building where most of the people it serves live (GET /plan/service service={k.Name} for the size, /plan/effect or plan_site for the spot)",
                    };
                    continue;
                }
                var open = Variants(k).Where(v => !v.locked).ToList();
                foreach (var b in all)
                {
                    var c = Actions.Positions.Of(b).xz;
                    var pop = PeopleAround(c, 1000);
                    // share the area's need between the buildings of this kind that also serve it, by capacity
                    var peers = Existing(k, c, 1000);
                    int cap = k.Capacity(b, G.PrefabOf(b)), total = math.max(1, peers.Sum(p => k.Capacity(p, G.PrefabOf(p))));
                    float share = k.Demand(pop) * cap / total;
                    int? use = k.Usage(b);
                    // full only matters when the area's other buildings of this kind are nearly full too (students spill over)
                    var peerUse = peers.Select(p => k.Usage(p)).ToList();
                    bool areaFull = peerUse.All(u => u.HasValue) && peerUse.Sum(u => u.Value) >= 0.85f * total;
                    // ...and only if the people living here could actually use more (not just pupils from elsewhere)
                    bool full = use.HasValue && cap > 0 && use.Value >= cap * 0.95f && areaFull && Adjust(k, pop, total, peerUse) > total * 1.05f;
                    string verdict = full || (share > cap * 1.3f && (!use.HasValue || use.Value >= cap * 0.7f)) ? "outgrown" : share < cap * 0.25f && (!use.HasValue || use.Value < cap * 0.3f) ? "oversized" : "ok";
                    if (verdict == "ok" || (verdict == "oversized" && k.Name == "garbage")) continue;   // garbage sites serve the whole city
                    var upPlan = UpgradePlan(k, new[] { b }, math.max(1, share - cap));
                    var bigger = open.FirstOrDefault(v => v.cap >= share && v.cap > cap);
                    var smaller = open.FirstOrDefault(v => v.cap >= share);
                    string proposal = verdict == "outgrown"
                        ? (upPlan.Count > 0 ? $"upgrade it first: {string.Join(", ", upPlan.Select(u => G.PrefabName(u.upgrade) + " (+" + u.adds + ")"))}" + (upPlan.Sum(u => u.adds) >= math.max(1, share - cap) ? "" : bigger.e != Entity.Null ? $", then replace with {bigger.name} or add a second {k.Name} building" : $", then add another {k.Name} building nearby")
                            : bigger.e != Entity.Null ? $"replace with {bigger.name} ({bigger.cap} {k.Unit}) or add a second {k.Name} building nearby" : $"add another {k.Name} building nearby")
                        : (smaller.e != Entity.Null && smaller.cap < cap && smaller.e != G.PrefabOf(b) ? $"could be a smaller {smaller.name}, or move it where more people live" : "move it where more people live");
                    yield return new Dictionary<string, object>
                    {
                        ["key"] = $"service-{verdict}:{k.Name}:{Ids.Of(b)}", ["text"] = $"{G.NameOfPrefabOf(b)} ({k.Name}) is {verdict}: capacity {cap} {k.Unit}, area need ~{share:0}{(use.HasValue ? $", in use {use}" : "")}. Proposal: {proposal}",
                        ["count"] = 1, ["where"] = new { x = (int)c.x, z = (int)c.y }, ["building"] = Ids.Of(b), ["service"] = k.Name, ["verdict"] = verdict, ["capacity"] = cap, ["need"] = math.round(share), ["inUse"] = use, ["proposal"] = proposal,
                    };
                }
            }
        }

        [Api("GET /plan/service/review", "Review every service building (schools, healthcare, police, fire, deathcare, post, garbage): flags ones the area has OUTGROWN (full, or the people around need far more) or that are OVERSIZED, each with a proposal: install an upgrade, replace with a bigger variant, add a second one, or move it.", Args = "service (optional filter)")]
        object ReviewApi(ApiRequest r) { G.RequireCity(); return Review(r.Str("service")).ToList(); }

        /// <summary>
        /// For /build/place: given the service building the caller asked for, the variant of the same service that fits the
        /// area around 'at' (null = keep the requested one). Never picks a locked or smaller-than-requested variant.
        /// </summary>
        public const float NearRadius = 250f;

        /// <summary>Real use beats the rule of thumb: mostly-empty buildings cap the need, all-full ones raise it (people are turned away).</summary>
        static float Adjust(Kind k, Pop pop, int have, List<int?> uses)
        {
            float need = k.Demand(pop), max = k.Max(pop);
            if (uses.Count > 0 && uses.All(u => u.HasValue))
            {
                int used = uses.Sum(u => u.Value);
                if (used < 0.7f * have) need = math.min(need, used * 1.3f);
                // all full: people are turned away, but never more than the age group living here (full schools also
                // draw pupils from further away, so a full building alone doesn't prove local need)
                else if (used >= 0.95f * have) need = math.max(need, math.min(have * 1.25f, max));
            }
            return math.min(need, max);
        }

        public static PrefabBase PickVariant(PrefabBase requested, float3 at, out string why)
        {
            why = null;
            var pe = G.EntityOf(requested);
            var k = s_Kinds.FirstOrDefault(x => x.IsPrefab(pe));
            if (k == null || G.EM.HasComponent<ServiceUpgradeData>(pe)) return null;
            int reqCap = k.Capacity(Entity.Null, pe);
            var pop = PeopleAround(at.xz, 1000);
            float need = k.Demand(pop);
            var near = Existing(k, at.xz, 1000).Select(e => (cap: k.Capacity(e, G.PrefabOf(e)), use: k.Usage(e))).ToList();
            int have = near.Sum(x => x.cap);
            need = Adjust(k, pop, have, near.Select(x => x.use).ToList());
            float gap = need - have;
            if (gap <= 0) return null;
            var upPlan = UpgradePlan(k, Existing(k, at.xz, 1000), gap);
            if (upPlan.Count > 0 && upPlan.Sum(u => u.adds) >= gap)
            {
                why = $"upgrades on existing {k.Name} buildings would add {upPlan.Sum(u => u.adds)} {k.Unit} (need ~{gap:0}): {string.Join(", ", upPlan.Select(u => G.PrefabName(u.upgrade) + " on " + Ids.Of(u.building)))}. Consider POST /build/service/expand instead of a new building";
                return null;
            }
            gap -= upPlan.Sum(u => u.adds);
            if (gap <= reqCap) return null;
            var open = Variants(k).Where(v => !v.locked && v.cap > reqCap).ToList();
            if (open.Count == 0) return null;
            // best fit first, then smaller bigger-than-requested ones; a variant only counts if it fits on a free road-side
            // lot close to the requested spot (a bigger building far away serves other people)
            var want = open.FirstOrDefault(v => v.cap >= gap);
            var order = open.Where(v => want.e == Entity.Null || v.cap <= want.cap).OrderByDescending(v => v.cap).ToList();
            foreach (var v in order)
            {
                var fp = Query.SiteFinder.FootprintOf(v.e);
                if (Query.SiteFinder.Find(at.xz, fp.x, fp.y, NearRadius, true, null, 1).Count == 0) continue;
                why = $"the area needs about {gap:0} more {k.Unit} than nearby {k.Name} buildings provide; {requested.name} has {reqCap}, so placing {v.name} ({v.cap}) instead"
                    + (v.e != order[0].e ? $" ({order[0].name} would fit the need better but has no free lot within {NearRadius:0} m)" : "");
                return G.Prefabs.GetPrefab<PrefabBase>(v.e);
            }
            why = $"the area needs about {gap:0} more {k.Unit}, but no bigger {k.Name} variant has a free lot within {NearRadius:0} m; keeping {requested.name}";
            return null;
        }

        [Api("POST /build/service/expand", "Grow a service where the area needs more: installs the upgrades from /plan/service on the existing buildings (classroom extensions, garages, extra wings...) like a player using the upgrade menu, fullest buildings first, until the gap is closed. Places no new building; reports any gap left so you can place one (use /plan/service's recommendation).",
            Exclusive = true, Args = "building (id) OR service + x,z; radius (default 1000); max (upgrades, default 4); fallback (default true: when no upgrade fits, run /build/service/solve)")]
        System.Collections.IEnumerator Expand(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            Kind k; float2 c; Entity target = Entity.Null;
            if (r.Has("building") || r.Has("id"))
            {
                // a building given: its own service and position, and only it gets upgraded
                var b0 = G.RequireEntity(r.Str("building") ?? r.Str("id"), "building"); target = b0;
                k = s_Kinds.FirstOrDefault(x => x.IsPrefab(G.PrefabOf(b0))) ?? throw new ApiException(400, $"{G.NameOfPrefabOf(b0)} isn't a service building the planner knows");
                c = Actions.Positions.Of(b0).xz;
            }
            else { k = KindOf(r.Require("service")); c = new float2(r.RequireFloat("x"), r.RequireFloat("z")); }
            float rad = r.Float("radius", 1000);
            var near = Existing(k, c, rad);
            int have = near.Sum(e => k.Capacity(e, G.PrefabOf(e)));
            float need = Adjust(k, PeopleAround(c, rad), have, near.Select(e => k.Usage(e)).ToList());
            float gap = need - have;
            if (gap <= 0) { yield return new { ok = true, installed = 0, gap = 0, note = $"covered: {have} {k.Unit} for a need of about {need:0}" }; yield break; }
            var plan = (target != Entity.Null ? UpgradePlan(k, new[] { target }, gap) : UpgradePlan(k, near, gap, c)).Take(r.Int("max", 4)).ToList();
            var done = new List<object>(); var failed = new List<object>();
            foreach (var p in plan)
            {
                var o = new Sub.Outcome();
                yield return Sub.Run("/build/upgrade", new { building = Ids.Of(p.building), prefab = G.PrefabName(p.upgrade) }, ctx, o);   // tries every side of the building
                if (o.Ok) { done.Add(new { building = Ids.Of(p.building), upgrade = G.PrefabName(p.upgrade), p.adds }); gap -= p.adds; }
                else failed.Add(new { building = Ids.Of(p.building), upgrade = G.PrefabName(p.upgrade), error = o.Message });
            }
            if (done.Count == 0 && gap > 0 && r.Bool("fallback", true))
            {
                // the upgrades don't fit: let the cost-benefit planner choose (clear the side, move, or a second building)
                var solve = new Sub.Outcome();
                yield return Sub.Run("/build/service/solve", new { service = k.Name, x = c.x, z = c.y }, ctx, solve);
                yield return new { ok = solve.Ok, installed = 0, failed, fallback = solve.Ok ? solve.Result : (object)solve.Message, log = ctx.Log };
                yield break;
            }
            var open = Variants(k).Where(v => !v.locked).ToList();
            var pick = gap > 0 ? (open.FirstOrDefault(v => v.cap >= gap).e != Entity.Null ? open.First(v => v.cap >= gap).name : open.LastOrDefault().name) : null;
            yield return new { ok = failed.Count == 0, installed = done.Count, upgrades = done, failed, gapLeft = math.max(0, math.round(gap)), thenBuild = pick, log = ctx.Log };
        }

        /// <summary>For the city audit: outgrown service buildings, one finding per service type.</summary>
        public static List<Dictionary<string, object>> AuditFindings() =>
            Review().Where(f => (string)f["verdict"] == "outgrown").GroupBy(f => (string)f["service"])
                .Select(g => new Dictionary<string, object> { ["key"] = "service-outgrown:" + g.Key, ["text"] = $"{g.Count()} {g.Key} building(s) outgrown by their area: upgrade them first (POST /build/service/expand), see GET /plan/service/review", ["count"] = g.Count(), ["where"] = g.Take(5).Select(f => f["where"]).ToList() })
                .ToList();
    }
}
