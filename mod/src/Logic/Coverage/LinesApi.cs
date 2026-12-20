using System.Collections;
using System.Linq;
using System.Reflection;
using ClaudeCity.Core;
using Game.Common;
using Game.Prefabs;
using Game.Routes;
using Game.UI.InGame;
using Unity.Collections;
using Unity.Entities;

namespace ClaudeCity.Query
{
    /// <summary>Line panel + Transportation overview: list lines and change what a player can change on them.</summary>
    public sealed class LinesApi
    {
        static EntityQuery LineQuery() => G.EM.CreateEntityQuery(ComponentType.ReadOnly<Game.Routes.Route>(), ComponentType.ReadOnly<TransportLine>(), ComponentType.ReadOnly<PrefabRef>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Game.Tools.Temp>());

        static UITransportConfigurationPrefab Config()
        {
            var q = G.EM.CreateEntityQuery(ComponentType.ReadOnly<UITransportConfigurationData>());
            return G.Prefabs.GetSingletonPrefab<UITransportConfigurationPrefab>(q);
        }

        static object Describe(Entity e)
        {
            var d = TransportUIUtils.BuildTransportLine(e, G.EM, G.Prefabs);
            var tl = G.EM.GetComponentData<TransportLine>(e);
            return new
            {
                id = Ids.Of(e), name = G.Sys<Game.UI.NameSystem>().GetRenderedLabelName(e), prefab = G.NameOfPrefabOf(e),
                type = d.type.ToString(), cargo = d.isCargo, d.active, d.visible,
                schedule = ((RouteSchedule)d.schedule).ToString(), color = "#" + UnityEngine.ColorUtility.ToHtmlStringRGB(d.color),
                lengthM = (int)d.length, d.stops, d.vehicles, onBoard = d.cargo, usagePct = (int)(d.usage * 100),
                ticketPrice = TicketPolicy(e), currentFare = tl.m_TicketPrice,   // policy = the panel's slider (null = city default fee)
            };
        }

        static float? TicketPolicy(Entity line)
        {
            var pe = G.EntityOf(Config().m_TicketPricePolicy);
            if (G.EM.HasBuffer<Game.Policies.Policy>(line))
                foreach (var p in G.EM.GetBuffer<Game.Policies.Policy>(line))
                    if (p.m_Policy == pe && (p.m_Flags & Game.Policies.PolicyFlags.Active) != 0) return p.m_Adjustment;
            return null;
        }

        [Api("GET /transit/lines", "Every public transport / cargo line like the Transportation Overview: type, stops, vehicles, people/cargo on board, usage %, ticket price, schedule (DayAndNight|Day|Night), color, active (in service), visible on the map.", Args = "type (optional filter, e.g. Bus, Tram, Train, Subway)")]
        object Lines(ApiRequest r)
        {
            G.RequireCity();
            string type = r.Str("type");
            using (var a = LineQuery().ToEntityArray(Allocator.Temp))
                return a.ToArray().Where(e => type == null || TransportUIUtils.BuildTransportLine(e, G.EM, G.Prefabs).type.ToString().ToLowerInvariant().Contains(type.ToLowerInvariant())).Select(Describe).ToList();
        }

        [Api("POST /transit/line/set", "Change a line like its info panel / the Transportation Overview: vehicles (count, like the slider), ticketPrice (0 = free), schedule DayAndNight|Day|Night, active (false = out of service), visible (map), color (#RRGGBB), name. The line panel opens briefly so viewers see it.",
            Args = "id (line); vehicles; ticketPrice; schedule; active; visible; color; name; showPanel (default true)")]
        IEnumerator Set(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            var line = G.RequireEntity(r.Require("id"), "line");
            if (!G.EM.HasComponent<TransportLine>(line)) throw new ApiException(400, "not a transport line (ids from GET /transit/lines)");
            var cfg = Config();
            var pol = G.Sys<PoliciesUISystem>();
            var sel = G.Sys<SelectedInfoUISystem>();
            bool show = r.Bool("showPanel", true) || r.Has("vehicles");
            if (show) { sel.SetSelection(line); yield return new WaitFrames(6); }

            if (r.Has("ticketPrice"))
            {
                var pe = G.EntityOf(cfg.m_TicketPricePolicy);
                var sl = G.EM.GetComponentData<PolicySliderData>(pe);
                int price = r.Int("ticketPrice");
                pol.SetPolicy(line, pe, price > 0, UnityEngine.Mathf.Clamp(price, sl.m_Range.min, sl.m_Range.max));
            }
            if (r.Has("schedule"))
            {
                string s = r.Str("schedule").ToLowerInvariant();
                pol.SetPolicy(line, G.EntityOf(cfg.m_DayRoutePolicy), s == "day");
                pol.SetPolicy(line, G.EntityOf(cfg.m_NightRoutePolicy), s == "night");
            }
            if (r.Has("active")) pol.SetPolicy(line, G.EntityOf(cfg.m_OutOfServicePolicy), !r.Bool("active"));
            if (r.Has("visible"))
            {
                if (r.Bool("visible")) G.EM.RemoveComponent<HiddenRoute>(line); else G.EM.AddComponent<HiddenRoute>(line);
            }
            if (r.Has("color") && UnityEngine.ColorUtility.TryParseHtmlString(r.Str("color").StartsWith("#") ? r.Str("color") : "#" + r.Str("color"), out var col))
                G.EM.SetComponentData(line, new Color(col));
            if (r.Has("name")) G.Sys<Game.UI.NameSystem>().SetCustomName(line, r.Str("name"));

            object range = null;
            if (r.Has("vehicles"))
            {
                // The line panel's vehicle slider converts a count into the policy adjustment using the line's
                // stable round-trip duration, which only VehicleCountSection computes. Use it like the slider does.
                var sec = G.Sys<VehicleCountSection>();
                var bf = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                for (int i = 0; i < 30 && (float)typeof(VehicleCountSection).GetProperty("stableDuration", bf).GetValue(sec) <= 0; i++) yield return new WaitFrames(2);
                int min = (int)typeof(VehicleCountSection).GetProperty("vehicleCountMin", bf).GetValue(sec);
                int max = (int)typeof(VehicleCountSection).GetProperty("vehicleCountMax", bf).GetValue(sec);
                int want = UnityEngine.Mathf.Clamp(r.Int("vehicles"), min, max);
                typeof(VehicleCountSection).GetMethod("OnSetVehicleCount", bf).Invoke(sec, new object[] { (float)want });
                range = new { requested = r.Int("vehicles"), set = want, min, max };
            }
            yield return new WaitFrames(8);
            if (show) { yield return new WaitSeconds(1.5f); sel.SetSelection(Entity.Null); }
            yield return new { ok = true, line = Describe(line), vehicles = range };
        }

        [Api("POST /transit/line/delete", "Delete a transit line (like the Transportation Overview's delete button). Its stops stay.", Args = "id (line)")]
        object Delete(ApiRequest r)
        {
            G.RequireCity();
            var line = G.RequireEntity(r.Require("id"), "line");
            if (!G.EM.HasComponent<TransportLine>(line)) throw new ApiException(400, "not a transport line");
            G.Sys<Game.EndFrameBarrier>().CreateCommandBuffer().AddComponent<Deleted>(line);
            return new { ok = true, deleted = Ids.Of(line) };
        }
    }
}
