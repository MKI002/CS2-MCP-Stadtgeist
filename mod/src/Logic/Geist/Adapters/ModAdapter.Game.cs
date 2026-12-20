using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ClaudeCity.Core;
using ClaudeCity.Geist.Contracts;
using HarmonyLib;

namespace ClaudeCity.Geist.Adapters
{
    /// <summary>
    /// One adapter per foreign mod. Probe() = detect, check the version, resolve every type/member it needs (self test),
    /// then install its patches. Without the mod only the detection runs: no patch, no type access, nothing changes.
    /// Any later failure calls Disable(): patches out, nothing offered any more.
    /// </summary>
    public abstract class ModAdapter
    {
        public abstract string Id { get; }
        public abstract string ModName { get; }                 // assembly name of the mod
        public abstract string[] TestedVersions { get; }
        public abstract string[] Features { get; }              // feature keys, e.g. "traffic.laneConnections"
        protected abstract string MarkerType { get; }           // a type that proves it is really this mod's assembly

        public string Version { get; private set; }
        public bool Installed { get; private set; }
        public bool Probed { get; private set; }
        public AdapterStatus Status { get; private set; } = new AdapterStatus { state = "disabled", reason = "not probed yet" };
        public bool Active => Status.state == "active";
        /// <summary>Untested versions may still be read, but never driven (no build actions).</summary>
        public bool Readable => Active || Status.state == "untested-version";

        protected string HarmonyId => "claudecity.logic.geist." + Id;

        /// <summary>Resolve every type and member (throw MissingMemberException naming what is missing).</summary>
        protected abstract void Resolve(Assembly asm);
        /// <summary>Install the Harmony patches (only called once Resolve passed and the version is tested).</summary>
        protected virtual void Patch(Harmony h) { }

        public void Probe()
        {
            Probed = true;
            try { new Harmony(HarmonyId).UnpatchAll(HarmonyId); } catch { }   // also drops patches of the previously loaded logic
            Assembly asm;
            try { asm = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == ModName && a.GetType(MarkerType, false) != null); }
            catch (Exception e) { Set("failed", "detection failed: " + e.Message); return; }
            Installed = asm != null;
            Version = asm == null ? null : AdapterRules.VersionString(asm.GetName().Version);
            string err = null;
            if (asm != null) try { Resolve(asm); } catch (Exception e) { err = e.Message; }
            var (state, reason) = AdapterRules.Decide(ModName, Version, TestedVersions, err);
            if (state != "active") { Set(state, reason); return; }
            try { Patch(new Harmony(HarmonyId)); }
            catch (Exception e) { Disable("patching failed: " + e.Message, "failed"); return; }
            Set("active", null);
        }

        public void Disable(string reason, string state = "disabled")
        {
            try { new Harmony(HarmonyId).UnpatchAll(HarmonyId); } catch { }
            Set(state, reason);
            Mod.Log.Warn($"[geist] adapter {Id} {state}: {reason}");
        }

        void Set(string state, string reason)
        {
            Status = new AdapterStatus { name = Id, state = state, reason = reason, testedVersions = TestedVersions.ToList(), features = state == "active" ? Features.ToList() : new List<string>() };
        }

        public ModInfo Info => new ModInfo { id = Id, name = ModName, version = Version, enabled = Installed, adapter = Status };

        // ---- reflection helpers for Resolve -------------------------------------------------------
        protected static Type NeedType(Assembly a, string name) => a.GetType(name, false) ?? throw new MissingMemberException($"type {name} missing");
        protected static FieldInfo NeedField(Type t, string name) => AccessTools.Field(t, name) ?? throw new MissingMemberException($"field {t.Name}.{name} missing");
        protected static PropertyInfo NeedProp(Type t, string name) => AccessTools.Property(t, name) ?? throw new MissingMemberException($"property {t.Name}.{name} missing");
        protected static MethodInfo NeedMethod(Type t, string name, Type[] args = null) => AccessTools.Method(t, name, args) ?? throw new MissingMemberException($"method {t.Name}.{name} missing");
    }

    /// <summary>All adapters. the senses list Adapters.All in /geist/capabilities.</summary>
    public static class Adapters
    {
        public static readonly TrafficAdapter Traffic = new TrafficAdapter();
        static readonly ModAdapter[] s_All = { Traffic };

        /// <summary>Every adapter, probed on first access.</summary>
        public static IEnumerable<ModAdapter> All { get { foreach (var a in s_All) if (!a.Probed) a.Probe(); return s_All; } }
        public static void ProbeAll() { foreach (var a in s_All) a.Probe(); }
        /// <summary>For /geist/capabilities (senses): one ModInfo per adapter, adapter status attached.</summary>
        public static List<ModInfo> Mods() => All.Select(a => a.Info).ToList();
    }

    public sealed class AdaptersApi
    {
        [Api("GET /geist/adapters", "Mod adapters (Stadtgeist): per foreign mod whether it is installed, its version, the adapter state (active | disabled | failed | untested-version), why, and which features it provides. Without a mod nothing changes.", Args = "probe (true = detect again)")]
        object List(ApiRequest r)
        {
            if (r.Bool("probe")) Adapters.ProbeAll();
            return new { mods = Adapters.Mods() };
        }
    }
}
