using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace ClaudeCity.Core
{
    /// <summary>Callbacks the hot-reloadable logic assembly plugs into the core.</summary>
    public static class Hooks
    {
        public static Action<bool> OnUpdate;   // every frame; arg = an exclusive action is running/queued
        public static Action OnCancel;         // actions were cancelled
    }

    /// <summary>
    /// Loads ClaudeCity.Logic (all API endpoints, planners, actions) from Mods/ClaudeCity/ClaudeCity.Logic.bin and
    /// reloads it whenever that file changes, so the game never needs a restart for logic updates.
    /// </summary>
    public static class LogicLoader
    {
        public static string Dir => Path.Combine(UnityEngine.Application.persistentDataPath, "Mods", "ClaudeCity");
        public static string FilePath => Path.Combine(Dir, "ClaudeCity.Logic.bin");
        public static Assembly Current { get; private set; }
        public static string Version { get; private set; } = "none";
        public static string LastError { get; private set; }
        static DateTime s_Stamp; static long s_Size;
        static int s_Generation;

        public static bool Changed()
        {
            try { var fi = new FileInfo(FilePath); return fi.Exists && (fi.LastWriteTimeUtc != s_Stamp || fi.Length != s_Size) && (DateTime.UtcNow - fi.LastWriteTimeUtc).TotalSeconds > 1.5; }
            catch { return false; }
        }

        public static bool Load(Func<Type, object> factory)
        {
            try
            {
                var fi = new FileInfo(FilePath);
                if (!fi.Exists) { LastError = "logic file not found: " + FilePath; Mod.Log.Warn(LastError); return false; }
                var bytes = File.ReadAllBytes(FilePath);
                var pdbPath = Path.Combine(Dir, "ClaudeCity.Logic.pdbbin");
                var asm = File.Exists(pdbPath) ? Assembly.Load(bytes, File.ReadAllBytes(pdbPath)) : Assembly.Load(bytes);
                s_Stamp = fi.LastWriteTimeUtc; s_Size = fi.Length;
                Hooks.OnUpdate = null; Hooks.OnCancel = null;
                Router.ReplaceLogicRoutes(asm, factory);
                var entry = asm.GetTypes().FirstOrDefault(t => t.Name == "LogicEntry");
                entry?.GetMethod("Init", BindingFlags.Public | BindingFlags.Static)?.Invoke(null, null);
                Current = asm; s_Generation++;
                Version = $"{asm.GetName().Version} #{s_Generation} ({fi.LastWriteTime:HH:mm:ss})";
                LastError = null;
                Mod.Log.Info($"logic loaded: {Version}");
                return true;
            }
            catch (Exception e)
            {
                LastError = e.ToString();
                Mod.Log.Error(e, "logic load failed");
                return false;
            }
        }
    }
}
