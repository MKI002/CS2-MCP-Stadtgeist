using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Colossal.Entities;
using ClaudeCity.Geist.Contracts;
using Game.Prefabs;
using Game.SceneFlow;

namespace ClaudeCity.Geist
{
    /// <summary>
    /// GET /geist/capabilities: game version, every loaded code mod with its assembly version (plus the adapter state from
    /// the adapter registry, Adapters.Mods()), DLC content packs with
    /// ownership and how many prefabs each brings, and feature switches the other threads can branch on.
    /// </summary>
    public sealed class CapabilityApi
    {
        [Api("GET /geist/capabilities", "Game version, loaded code mods with version and adapter state (active | disabled | failed | untested-version), DLC content packs (owned, prefab count) and feature switches (e.g. traffic.laneConnections when the Traffic mod's adapter is active).")]
        object Get(ApiRequest r) => Probe();

        public static Capabilities Probe()
        {
            var c = new Capabilities
            {
                gameVersion = Safe(() => Game.Version.current.fullVersion),
                modVersion = Mod.Version, logicVersion = LogicEntry.Version,
                logicCopiesLoaded = AppDomain.CurrentDomain.GetAssemblies().Count(a => a.GetName().Name == "ClaudeCity.Logic"),
            };

            // code mods the game loaded (ExecutableAssets); version = assembly version
            try
            {
                foreach (var mi in GameManager.instance.modManager)
                {
                    string name = Safe(() => mi.asset.name) ?? Safe(() => mi.name);
                    var asm = Safe(() => mi.asset.assembly);
                    c.mods.Add(new ModInfo { id = name, name = name, version = asm?.GetName().Version?.ToString(), enabled = Safe(() => mi.isLoaded) });
                }
            }
            catch (Exception e) { Mod.Log.Warn("geist capabilities: mod list: " + e.Message); }

            try { Adapters(c); } catch (Exception e) { Mod.Log.Warn("geist capabilities: adapters: " + e.Message); }

            // DLC / content packs: every ContentPrefab, owned = its requirements are met; prefabs = how many prefabs need it
            try
            {
                var em = G.EM; var need = new Dictionary<Unity.Entities.Entity, int>();
                foreach (var (_, e, _) in G.AllPrefabs())
                    if (em.TryGetComponent<ContentPrerequisiteData>(e, out var cp)) need[cp.m_ContentPrerequisite] = need.TryGetValue(cp.m_ContentPrerequisite, out var n) ? n + 1 : 1;
                foreach (var (name, e, p) in G.AllPrefabs())
                {
                    if (!(p is ContentPrefab cpf)) continue;
                    string id = cpf.TryGet<DlcRequirement>(out var dr) ? dr.m_Dlc.id.ToString() : name;
                    c.dlc.Add(new DlcInfo { id = id, name = name, owned = Safe(() => cpf.IsAvailable()) });
                    c.features["content." + name + ".prefabs"] = need.TryGetValue(e, out var cnt) && cnt > 0;
                }
            }
            catch (Exception e) { Mod.Log.Warn("geist capabilities: dlc: " + e.Message); }

            c.features["vanilla.roundabout"] = true;
            c.features["senses.pathfailLocations"] = Senses.PathFail.Installed;
            return c;
        }

        /// <summary>Adapter states from ClaudeCity.Geist.Adapters.Adapters.Mods().
        /// Each entry is matched to a loaded mod by name and lends it its adapter; mods only an adapter knows are added.</summary>
        static void Adapters(Capabilities c)
        {
            var fromG = Geist.Adapters.Adapters.Mods();
            foreach (var a in fromG)
            {
                var mod = c.mods.FirstOrDefault(x => string.Equals(x.name, a.name, StringComparison.OrdinalIgnoreCase) || string.Equals(x.id, a.id, StringComparison.OrdinalIgnoreCase));
                if (mod == null) c.mods.Add(mod = a);
                else { mod.adapter = a.adapter; mod.version = mod.version ?? a.version; }
                if (a.adapter != null) foreach (var f in a.adapter.features) c.features[$"{a.adapter.name ?? a.id}.{f}"] = a.adapter.state == "active";
            }
        }

        static T Safe<T>(Func<T> f) { try { return f(); } catch { return default; } }
    }
}
