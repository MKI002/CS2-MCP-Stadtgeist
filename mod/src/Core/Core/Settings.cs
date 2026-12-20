using System.Collections.Generic;
using Colossal;
using Colossal.IO.AssetDatabase;
using Game.Modding;
using Game.Settings;
using Game.UI;

namespace ClaudeCity.Core
{
    /// <summary>
    /// The player's switches in Options → ClaudeCity. Every setter copies the switches into <see cref="Player"/>, so a change
    /// counts from the next request on; the game saves the file (ModsSettings/ClaudeCity) by itself.
    /// </summary>
    [FileLocation("ModsSettings/ClaudeCity/ClaudeCity")]
    [SettingsUIGroupOrder(Camera, Building, City, Control)]
    [SettingsUIShowGroupName(Camera, Building, City, Control)]
    public sealed class Settings : ModSetting
    {
        public const string Tab = "General", Camera = "Camera", Building = "Building", City = "City", Control = "Control";

        /// <summary>The instance the options page shows; only it writes into <see cref="Player"/> (the defaults copy the game
        /// compares against must not).</summary>
        public static Settings Active;

        public Settings(IMod mod) : base(mod) { SetDefaults(); }

        bool m_Follow, m_Shots, m_HideUI, m_Cursor, m_Demolish, m_Changes, m_Economy, m_Time, m_Saving; int m_Anim;

        [SettingsUISection(Tab, Camera)] public bool FollowBuilds { get => m_Follow; set { m_Follow = value; Push(); } }
        [SettingsUISection(Tab, Camera)] public bool CinematicShots { get => m_Shots; set { m_Shots = value; Push(); } }
        [SettingsUISection(Tab, Camera)] public bool HideUIInShots { get => m_HideUI; set { m_HideUI = value; Push(); } }

        [SettingsUISlider(min = 0, max = 200, step = 25, unit = Unit.kPercentage)]
        [SettingsUISection(Tab, Building)] public int BuildAnimation { get => m_Anim; set { m_Anim = value; Push(); } }
        [SettingsUISection(Tab, Building)] public bool ShowCursor { get => m_Cursor; set { m_Cursor = value; Push(); } }
        [SettingsUISection(Tab, Building)] public bool AllowDemolition { get => m_Demolish; set { m_Demolish = value; Push(); } }

        [SettingsUISection(Tab, City)] public bool AllowChanges { get => m_Changes; set { m_Changes = value; Push(); } }
        [SettingsUISection(Tab, City)] public bool AllowEconomy { get => m_Economy; set { m_Economy = value; Push(); } }
        [SettingsUISection(Tab, City)] public bool AllowTimeAndWeather { get => m_Time; set { m_Time = value; Push(); } }
        [SettingsUISection(Tab, City)] public bool AllowSaving { get => m_Saving; set { m_Saving = value; Push(); } }

        [SettingsUIButton]
        [SettingsUISection(Tab, Control)] public bool StopNow { set { int n = ApiSystem.Instance?.CancelActions() ?? 0; Mod.Log.Info($"player stopped {n} action(s) from the options"); } }

        /// <summary>Copy the switches into <see cref="Player"/>, where the rest of the mod reads them.</summary>
        public void Push()
        {
            if (Active != this) return;
            Player.FollowBuilds = m_Follow; Player.CinematicShots = m_Shots; Player.HideUIInShots = m_HideUI; Player.ShowCursor = m_Cursor;
            Player.AllowDemolition = m_Demolish; Player.AllowChanges = m_Changes; Player.AllowEconomy = m_Economy;
            Player.AllowTimeAndWeather = m_Time; Player.AllowSaving = m_Saving;
            Pacing.TimeScale = m_Anim / 100f;
        }

        public override void SetDefaults()
        {
            m_Follow = m_Shots = m_HideUI = m_Cursor = m_Demolish = true;
            m_Changes = m_Economy = m_Time = m_Saving = true;
            m_Anim = 100;
            Push();
        }
    }

    /// <summary>Option labels. English is registered for every language the game offers; German has its own.</summary>
    sealed class SettingsLocale : IDictionarySource
    {
        readonly Settings m_S; readonly bool m_German;
        public SettingsLocale(Settings s, bool german) { m_S = s; m_German = german; }

        public IEnumerable<KeyValuePair<string, string>> ReadEntries(IList<IDictionaryEntryError> errors, Dictionary<string, int> indexCounts)
        {
            var d = new Dictionary<string, string> { { m_S.GetSettingsLocaleID(), "ClaudeCity" }, { m_S.GetOptionTabLocaleID(Settings.Tab), m_German ? "Allgemein" : "General" } };
            void Group(string g, string en, string de) => d[m_S.GetOptionGroupLocaleID(g)] = m_German ? de : en;
            void Opt(string p, string en, string enDesc, string de, string deDesc)
            {
                d[m_S.GetOptionLabelLocaleID(p)] = m_German ? de : en;
                d[m_S.GetOptionDescLocaleID(p)] = m_German ? deDesc : enDesc;
            }
            Group(Settings.Camera, "Camera", "Kamera");
            Group(Settings.Building, "Building", "Bauen");
            Group(Settings.City, "What Claude may change", "Was Claude ändern darf");
            Group(Settings.Control, "Control", "Steuerung");

            Opt(nameof(Settings.FollowBuilds), "Camera follows Claude's work", "The camera moves to whatever Claude is building. Off: the camera stays where you put it.",
                "Kamera folgt Claudes Arbeit", "Die Kamera fährt dorthin, wo Claude gerade baut. Aus: Die Kamera bleibt, wo du sie hingestellt hast.");
            Opt(nameof(Settings.CinematicShots), "Cinematic shots", "Orbits, flyovers, street-level drives and city tours. Off: Claude cannot take over the camera for shots.",
                "Kamerafahrten", "Orbits, Überflüge, Fahrten auf Straßenhöhe und Stadttouren. Aus: Claude kann die Kamera nicht für Kamerafahrten übernehmen.");
            Opt(nameof(Settings.HideUIInShots), "Hide the game UI during shots", "A clean picture while a cinematic shot plays. Off: the UI stays visible.",
                "Spieloberfläche bei Kamerafahrten ausblenden", "Ein sauberes Bild während einer Kamerafahrt. Aus: Die Oberfläche bleibt sichtbar.");
            Opt(nameof(Settings.BuildAnimation), "Build animation", "How long Claude takes for each move of the virtual mouse. 100 % looks like a player, 0 % is instant.",
                "Bau-Animation", "Wie lange Claude für jede Bewegung der virtuellen Maus braucht. 100 % wirkt wie ein Spieler, 0 % ist sofort.");
            Opt(nameof(Settings.ShowCursor), "Show Claude's cursor", "The coral cursor and the guide lines while Claude builds.",
                "Claudes Cursor anzeigen", "Der korallfarbene Cursor und die Hilfslinien, während Claude baut.");
            Opt(nameof(Settings.AllowDemolition), "Allow demolishing", "Bulldozing and removing roads, tracks, districts and lines, and building over existing buildings when Claude asks for it.",
                "Abreißen erlauben", "Abreißen und Entfernen von Straßen, Gleisen, Bezirken und Linien, und Bauen über bestehende Gebäude, wenn Claude danach fragt.");
            Opt(nameof(Settings.AllowChanges), "Allow building and changing the city", "Off = look-only mode: Claude can read the city, plan, take screenshots and film, but change nothing.",
                "Bauen und Ändern der Stadt erlauben", "Aus = Nur-zuschauen-Modus: Claude kann die Stadt lesen, planen, Screenshots machen und filmen, aber nichts ändern.");
            Opt(nameof(Settings.AllowEconomy), "Allow taxes, budgets, loans and policies", "Also buying map tiles and unlocking the development tree.",
                "Steuern, Budgets, Kredite und Richtlinien erlauben", "Auch Kartenkacheln kaufen und den Entwicklungsbaum freischalten.");
            Opt(nameof(Settings.AllowTimeAndWeather), "Allow game speed, time of day and weather", "Off: Claude leaves the speed, the clock and the weather to you.",
                "Spieltempo, Tageszeit und Wetter erlauben", "Aus: Tempo, Uhrzeit und Wetter bleiben bei dir.");
            Opt(nameof(Settings.AllowSaving), "Allow saving and loading", "Safety saves before risky changes, and loading one to undo an experiment. Claude's own saves get names of their own.",
                "Speichern und Laden erlauben", "Sicherheitsspeicherstände vor riskanten Änderungen und das Laden eines solchen, um ein Experiment rückgängig zu machen. Claudes eigene Spielstände bekommen eigene Namen.");
            Opt(nameof(Settings.StopNow), "Stop Claude now", "Cancels what Claude is doing and every queued action, and gives you the mouse back.",
                "Claude jetzt stoppen", "Bricht ab, was Claude gerade tut, samt allen wartenden Aktionen, und gibt dir die Maus zurück.");
            return d;
        }

        public void Unload() { }
    }
}
