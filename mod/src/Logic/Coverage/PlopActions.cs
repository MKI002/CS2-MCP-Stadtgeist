using System.Collections;
using System.Linq;
using ClaudeCity.Actions;
using ClaudeCity.Core;
using Game.Prefabs;
using Newtonsoft.Json.Linq;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Coverage
{
    /// <summary>
    /// "Plop the growables": place a chosen house / shop / office prefab by hand instead of waiting for zoning to pick one.
    /// The game keeps a growable only on matching zoning (ZoneCheckSystem condemns it otherwise), so the lot under it is
    /// zoned to its zone type right after placing, and it is marked historical so it never levels up into another look.
    /// </summary>
    public sealed class PlopActions
    {
        static string Style(string n) => n.Contains("OldTown") ? "old town" : n.Contains("Row") ? "row house" : n.StartsWith("EU_") ? "european" : n.StartsWith("NA_") ? "north american" : "other";

        [Api("GET /growables", "Growable buildings you can place individually with /build/plop: houses, shops, offices, industry, with zone, level, lot size (cells), style/theme (european, north american, old town, row house...) and households / workplaces. Filter by zone (substring), style, level, maxWidth.",
            Args = "zone (e.g. 'Residential Low', 'Mixed Old Town', 'Commercial'); style; level; maxWidth (cells); name (substring); limit (default 60)")]
        object List(ApiRequest r)
        {
            G.RequireCity();
            var em = G.EM;
            string zone = r.Str("zone")?.ToLowerInvariant(), style = r.Str("style")?.ToLowerInvariant(), name = r.Str("name")?.ToLowerInvariant();
            return G.AllPrefabs().Where(x => em.HasComponent<SpawnableBuildingData>(x.entity) && em.HasComponent<BuildingData>(x.entity) && !em.HasComponent<SignatureBuildingData>(x.entity))
                .Select(x =>
                {
                    var sp = em.GetComponentData<SpawnableBuildingData>(x.entity); var bd = em.GetComponentData<BuildingData>(x.entity);
                    var bp = em.HasComponent<BuildingPropertyData>(x.entity) ? em.GetComponentData<BuildingPropertyData>(x.entity) : default;
                    return new { prefab = x.name, zone = G.PrefabName(sp.m_ZonePrefab), level = (int)sp.m_Level, lotCells = new { w = bd.m_LotSize.x, d = bd.m_LotSize.y }, style = Style(x.name), households = bp.m_ResidentialProperties, locked = G.IsLocked(sp.m_ZonePrefab) };
                })
                .Where(x => zone == null || (x.zone ?? "").ToLowerInvariant().Contains(zone))
                .Where(x => style == null || x.style.Contains(style))
                .Where(x => name == null || x.prefab.ToLowerInvariant().Contains(name))
                .Where(x => !r.Has("level") || x.level == r.Int("level"))
                .Where(x => !r.Has("maxWidth") || x.lotCells.w <= r.Int("maxWidth"))
                .OrderBy(x => x.zone).ThenBy(x => x.level).ThenBy(x => x.prefab).Take(r.Int("limit", 60)).ToList();
        }

        [Api("POST /build/plop", "ONLY when the player asks for a specific building/style (never automatically; normal growth comes from zoning). Place one specific growable building (house, shop, office... from GET /growables) by hand, like the 'Plop the Growables' mod: Object Tool placement facing the nearest road, then the lot is zoned to the building's zone so the game keeps it, and it is marked historical so it keeps its look and level. Existing houses in the way are not demolished unless allowDemolish=true.",
            Exclusive = true, Args = "prefab; at {x,z} (next to a road); rotation (optional); historical (default true); search (default true); searchRadius (default 40)")]
        IEnumerator Plop(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            var em = G.EM;
            var prefab = G.FindPrefab<BuildingPrefab>(r.Require("prefab"));
            var pe = G.EntityOf(prefab);
            if (!em.HasComponent<SpawnableBuildingData>(pe)) throw new ApiException(400, $"'{prefab.name}' is not a growable building (GET /growables); use /build/place for service buildings");
            var zonePrefab = em.GetComponentData<SpawnableBuildingData>(pe).m_ZonePrefab;
            if (G.IsLocked(zonePrefab)) throw new ApiException(403, $"its zone '{G.PrefabName(zonePrefab)}' is still locked. {Query.ProgressionApi.WhyLocked(zonePrefab)}");
            var at = Args.Point(r, "at");
            var place = new Sub.Outcome();
            yield return Sub.Run("/build/place", new { prefab = prefab.name, at = new { x = at.x, z = at.z }, rotation = r.Has("rotation") ? (float?)r.Float("rotation") : null, search = r.Bool("search", true), searchRadius = r.Float("searchRadius", 40), requireRoad = true, autoSize = false, allowDemolish = ctx.AllowDemolish }, ctx, place);
            if (!place.Ok) throw new ApiException((place.Error as ApiException)?.Status ?? 500, "placing failed: " + place.Message, place.Details);
            var res = JObject.Parse(Newtonsoft.Json.JsonConvert.SerializeObject(place.Result, ApiResponse.Settings));
            var id = (string)res["placed"]?.FirstOrDefault()?["id"];
            if (id == null) throw new ApiException(500, "placed, but the new building could not be found");
            var b = G.RequireEntity(id);

            // zone exactly the lot cells under it, so ZoneCheckSystem accepts it (its zone type, overwriting what's there)
            var tr = em.GetComponentData<Game.Objects.Transform>(b);
            var lot = em.GetComponentData<BuildingData>(pe).m_LotSize;
            float3 right = math.rotate(tr.m_Rotation, new float3(1, 0, 0)), fwd = math.rotate(tr.m_Rotation, new float3(0, 0, 1));
            float hx = lot.x * 4f - 4f, hz = lot.y * 4f - 4f;   // 8 m cells: from the first cell centre to the last
            var a = tr.m_Position - right * hx + fwd * hz; var c = tr.m_Position + right * hx - fwd * hz;
            var zone = new Sub.Outcome();
            yield return Sub.Run("/build/zone", new { zone = G.PrefabName(zonePrefab), mode = "rect", from = new { x = a.x, z = a.z }, to = new { x = c.x, z = c.z }, overwrite = true, replaceBuilt = true }, ctx, zone);
            if (!zone.Ok) ctx.Note("zoning the lot failed (" + zone.Message + "): the game may condemn the building unless its lot is zoned " + G.PrefabName(zonePrefab));
            if (r.Bool("historical", true) && G.Alive(b))
            {
                var bd = em.GetComponentData<Game.Buildings.Building>(b);
                bd.m_Flags |= Game.Buildings.BuildingFlags.Historical;
                em.SetComponentData(b, bd);
            }
            // the zone check re-runs after the zoning change; give it a moment to lift the condemnation
            for (int w = 0; w < 40 && G.Alive(b) && em.HasComponent<Game.Buildings.Condemned>(b); w++) yield return new WaitFrames(5);
            if (G.Alive(b) && em.HasComponent<Game.Buildings.Condemned>(b))
            {
                // second try: zone the lot again (curved roads give odd cell grids) and wait once more
                var again = new Sub.Outcome();
                yield return Sub.Run("/build/zone", new { zone = G.PrefabName(zonePrefab), mode = "rect", from = new { x = a.x, z = a.z }, to = new { x = c.x, z = c.z }, overwrite = true, replaceBuilt = true }, ctx, again);
                for (int w = 0; w < 40 && G.Alive(b) && em.HasComponent<Game.Buildings.Condemned>(b); w++) yield return new WaitFrames(5);
            }
            if (G.Alive(b) && em.HasComponent<Game.Buildings.Condemned>(b) && r.Bool("historical", true))
            {
                // the zone grid can't cover this lot exactly (curved lane...): keep it anyway, like plop mods do
                PlopKeeper.Update(float.MaxValue);
                ctx.Note("the zone grid doesn't fully cover this lot; the house is kept by the mod (historical) instead");
            }
            bool condemned = G.Alive(b) && em.HasComponent<Game.Buildings.Condemned>(b);
            if (condemned)
            {
                // don't leave a condemned house behind
                var bz = new Sub.Outcome();
                yield return Sub.Run("/build/bulldoze", new { targets = new[] { id }, allowDemolish = true }, ctx, bz);
                ctx.Note(bz.Ok ? "removed the condemned house again" : "could not remove the condemned house: " + bz.Message);
            }
            if (!G.Alive(b) || condemned) throw new ApiException(422, $"the game {(condemned ? "condemned" : "removed")} the plopped {prefab.name}: its lot isn't fully zoned {G.PrefabName(zonePrefab)} (check zoning with /world/at)", ctx.Log);
            yield return new { ok = true, building = id, prefab = prefab.name, zone = G.PrefabName(zonePrefab), historical = r.Bool("historical", true), at = new { x = math.round(tr.m_Position.x), z = math.round(tr.m_Position.z) }, log = ctx.Log };
        }
    }
}
