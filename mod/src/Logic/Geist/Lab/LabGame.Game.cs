using System;
using System.Collections;
using System.Linq;
using ClaudeCity.Core;
using Colossal.IO.AssetDatabase;
using Game.Assets;
using Game.Simulation;
using Game.SceneFlow;

namespace ClaudeCity.Geist.Lab
{
    /// <summary>
    /// Safety saves the lab can wait for, and loading a save (the lab's last-resort rollback). Both go through the game's
    /// own "SaveLoadGame" task queue, exactly like the menu's Save / Continue buttons.
    /// </summary>
    public static class LabGame
    {
        static SaveGameMetadata Find(string name) =>
            AssetDatabase.global.GetAssets(default(SearchFilter<SaveGameMetadata>))
                .Where(m => m != null && m.isValidSaveGame && m.target != null && string.Equals(m.target.displayName, name, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(m => m.target.lastModified).FirstOrDefault();

        public static object List() =>
            AssetDatabase.global.GetAssets(default(SearchFilter<SaveGameMetadata>))
                .Where(m => m != null && m.target != null)
                .OrderByDescending(m => m.target.lastModified)
                .Select(m => new { name = m.target.displayName, city = m.target.cityName, m.target.population, saved = m.target.lastModified.ToString("yyyy-MM-dd HH:mm") })
                .ToList();

        /// <summary>Save and wait until the file is written. ok[0] = success. Refuses names that look like a player's own save
        /// unless they start with one of the lab's prefixes, so the lab can never overwrite the player's own cities.</summary>
        public static IEnumerator Save(string name, bool[] ok, Action<string> note = null)
        {
            ok[0] = false;
            G.RequireCity();
            if (!IsLabName(name)) throw new ApiException(400, $"the lab only saves under its own names (starting with '{string.Join("' or '", LabPrefixes)}')");
            var menu = G.Sys<Game.UI.Menu.MenuUISystem>();
            var info = menu.GetSaveInfo(false);
            bool done = false;
            Colossal.TaskManager.instance.EnqueueTask("SaveLoadGame", async () =>
            {
                UnityEngine.RenderTexture preview = null;
                try
                {
                    preview = Game.UI.ScreenCaptureHelper.CreateRenderTarget("SaveGamePanel", 680, 383);
                    Game.UI.ScreenCaptureHelper.CaptureScreenshot(UnityEngine.Camera.main, preview, new Game.UI.Menu.MenuHelpers.SaveGamePreviewSettings());
                    ok[0] = await GameManager.instance.Save(name, info, AssetDatabase.user, preview);
                }
                catch (Exception e) { note?.Invoke("save failed: " + e.Message); Mod.Log.Warn("lab save failed: " + e); }
                finally { if (preview != null) UnityEngine.Object.Destroy(preview); done = true; }
            }, 1);
            yield return new WaitUntil(() => done, 120);
            if (!done) note?.Invoke($"save '{name}' did not finish within 120 s");
        }

        /// <summary>Load a save by its name (same steps as the menu's Continue). Waits until the city runs again.</summary>
        public static IEnumerator Load(string name, bool[] ok, Action<string> note = null)
        {
            ok[0] = false;
            var meta = Find(name) ?? throw new ApiException(404, $"no save named '{name}'");
            bool done = false;
            Colossal.TaskManager.instance.EnqueueTask("SaveLoadGame", async () =>
            {
                try
                {
                    var world = Unity.Entities.World.DefaultGameObjectInjectionWorld;
                    world.GetOrCreateSystemManaged<Game.UI.MapMetadataSystem>().mapName = meta.target.mapName;
                    world.GetOrCreateSystemManaged<Game.UI.MapMetadataSystem>().prefabReferences = meta.target.prefabReferences;
                    world.GetOrCreateSystemManaged<Game.Prefabs.Modes.GameModeSystem>().overrideMode = meta.target.gameMode;
                    ok[0] = await GameManager.instance.Load(Game.GameMode.Game, Colossal.Serialization.Entities.Purpose.LoadGame, meta);
                }
                catch (Exception e) { note?.Invoke("load failed: " + e.Message); Mod.Log.Warn("lab load failed: " + e); }
                finally { done = true; }
            }, 1);
            yield return new WaitUntil(() => done, 300);
            yield return new WaitUntil(() => G.CityLoaded && !GameManager.instance.isGameLoading, 300);
            yield return new WaitSeconds(3);   // let the first simulation frames run before anyone reads the city
            if (!done) note?.Invoke($"load '{name}' did not finish within 300 s");
        }

        public static readonly string[] LabPrefixes = { "Stadtgeist ", "Claude autosave" };
        public static bool IsLabName(string n) => !string.IsNullOrWhiteSpace(n) && LabPrefixes.Any(p => n.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    public sealed class LabGameApi
    {
        [Api("GET /geist/lab/saves", "Saved games (name, city, population, when), newest first.")]
        object Saves(ApiRequest r) => LabGame.List();

        [Api("POST /geist/lab/save", "Save under a lab name ('Stadtgeist ...' or 'Claude autosave ...') and wait until it is written.", Exclusive = true, Args = "name")]
        IEnumerator Save(ApiRequest r, JobContext ctx)
        {
            var ok = new bool[1]; var name = r.Require("name");
            yield return LabGame.Save(name, ok, ctx.Note);
            yield return new { ok = ok[0], saved = name, log = ctx.Log };
        }

        [Api("POST /geist/lab/load", "Load a saved game by name and wait until the city runs. Hold .game-lock first: this swaps the city for every thread.", Exclusive = true, Args = "name")]
        IEnumerator Load(ApiRequest r, JobContext ctx)
        {
            var ok = new bool[1]; var name = r.Require("name");
            yield return LabGame.Load(name, ok, ctx.Note);
            yield return new { ok = ok[0], loaded = name, log = ctx.Log };
        }
    }
}
