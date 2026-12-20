using Colossal.Logging;
using Game;
using Game.Modding;
using HarmonyLib;

namespace ClaudeCity
{
    public sealed class Mod : IMod
    {
        public const string Name = "ClaudeCity";
        public const string Version = "1.0.0";
        public static readonly ILog Log = LogManager.GetLogger(Name).SetShowsErrorsInUI(false);
        Harmony m_Harmony;

        public void OnLoad(UpdateSystem updateSystem)
        {
            Log.Info($"{Name} {Version} loading");
            m_Harmony = new Harmony("claude.claudecity");
            try { m_Harmony.PatchAll(typeof(Mod).Assembly); Log.Info("Harmony patches applied"); }
            catch (System.Exception e) { Log.Error(e, "Harmony patching failed - virtual mouse will not work"); }
            updateSystem.UpdateAt<Core.ApiSystem>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateBefore<Director.DirectorSystem, Game.Rendering.CameraUpdateSystem>(SystemUpdatePhase.PreCulling);
            updateSystem.UpdateBefore<Input.VirtualCursorRenderSystem, Game.Rendering.OverlayRenderSystem>(SystemUpdatePhase.Rendering);
        }

        public void OnDispose()
        {
            Log.Info($"{Name} disposing");
            Core.ApiSystem.Instance?.Shutdown();
            m_Harmony?.UnpatchAll("claude.claudecity");
        }
    }
}
