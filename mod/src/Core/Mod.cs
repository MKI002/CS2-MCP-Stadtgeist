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
            LoadSettings();
            updateSystem.UpdateAt<Core.ApiSystem>(SystemUpdatePhase.UIUpdate);
            updateSystem.UpdateBefore<Director.DirectorSystem, Game.Rendering.CameraUpdateSystem>(SystemUpdatePhase.PreCulling);
            updateSystem.UpdateBefore<Input.VirtualCursorRenderSystem, Game.Rendering.OverlayRenderSystem>(SystemUpdatePhase.Rendering);
        }

        Core.Settings m_Settings;

        /// <summary>The player's switches in Options → ClaudeCity (labels in English for every language, German for German).</summary>
        void LoadSettings()
        {
            try
            {
                m_Settings = new Core.Settings(this);
                Core.Settings.Active = m_Settings;
                m_Settings.RegisterInOptionsUI();
                var loc = Game.SceneFlow.GameManager.instance.localizationManager;
                foreach (var id in loc.GetSupportedLocales())
                    loc.AddSource(id, new Core.SettingsLocale(m_Settings, id.StartsWith("de")));
                Colossal.IO.AssetDatabase.AssetDatabase.global.LoadSettings(Name, m_Settings, new Core.Settings(this));
                m_Settings.Push();
                Log.Info("settings loaded: " + Newtonsoft.Json.JsonConvert.SerializeObject(Core.Player.Describe()));
            }
            catch (System.Exception e) { Log.Error(e, "settings could not be loaded, everything stays allowed"); }
        }

        public void OnDispose()
        {
            m_Settings?.UnregisterInOptionsUI();
            Log.Info($"{Name} disposing");
            Core.ApiSystem.Instance?.Shutdown();
            m_Harmony?.UnpatchAll("claude.claudecity");
        }
    }
}
