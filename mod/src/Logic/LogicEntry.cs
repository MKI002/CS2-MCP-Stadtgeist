using ClaudeCity.Core;

namespace ClaudeCity
{
    /// <summary>Called by the core every time this assembly is (re)loaded.</summary>
    public static class LogicEntry
    {
        public const string Version = "1.1.0";
        public static void Init()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Hooks.OnUpdate = busy => { AutoPilot.Update(busy); Geist.Plan.PlanApi.Tick(busy); try { Geist.Diagnosis.DiagnosisApi.Update(busy); } catch (System.Exception e) { Mod.Log.Warn("geist diagnosis: " + e.Message); } };
            Hooks.OnCancel = () => AutoPilot.Measuring = 0;
            try { G.InvalidatePrefabIndex(); } catch { }
            long t1 = sw.ElapsedMilliseconds;
            try { Perf.Install(); } catch (System.Exception e) { Mod.Log.Warn("perf not installed: " + e.Message); }
            try { Issues.Install(); } catch (System.Exception e) { Mod.Log.Warn("issues journal not installed: " + e.Message); }
            try { Director.ClearOfToolPanel.Install(); } catch (System.Exception e) { Mod.Log.Warn("camera panel offset not installed: " + e.Message); }
            try { Geist.SettingsApi.Install(); } catch (System.Exception e) { Mod.Log.Warn("geist settings not loaded: " + e.Message); }
            try { Geist.Senses.SensesApi.Install(); } catch (System.Exception e) { Mod.Log.Warn("geist senses not installed: " + e.Message); }
            try { Geist.Plan.PlanHook.Install(); } catch (System.Exception e) { Mod.Log.Warn("geist plan hook not installed: " + e.Message); }
            Mod.Log.Info($"ClaudeCity logic {Version} ready (init {sw.ElapsedMilliseconds} ms, prefab index {t1} ms)");
        }
    }
}
