using System;
using System.Collections.Generic;

namespace ClaudeCity.Core
{
    /// <summary>
    /// What the player allows, set in the game's Options → ClaudeCity (Settings.cs) and read everywhere.
    /// The player always wins: a client cannot switch any of this back on. Defaults = everything allowed.
    /// </summary>
    public static class Player
    {
        // camera
        public static bool FollowBuilds = true, CinematicShots = true, HideUIInShots = true;
        // building
        public static bool ShowCursor = true, AllowDemolition = true;
        // city
        public static bool AllowChanges = true, AllowEconomy = true, AllowTimeAndWeather = true, AllowSaving = true;

        public const string Where = "Options → ClaudeCity";

        enum Need { Cinematic, Demolition, Economy, Time, Saving, Change }

        // every rule that matches the path must be allowed ("/x/" = prefix, "/x" = the path and its sub-paths)
        static readonly (string path, Need need)[] s_Rules =
        {
            ("/camera/shot", Need.Cinematic), ("/camera/showcase", Need.Cinematic), ("/camera/follow", Need.Cinematic),
            ("/build/bulldoze", Need.Demolition), ("/build/roundabout/remove", Need.Demolition), ("/net/remove-tracks", Need.Demolition),
            ("/net/strip-tracks", Need.Demolition), ("/district/delete", Need.Demolition), ("/transit/line/delete", Need.Demolition),
            ("/economy/", Need.Economy), ("/policies", Need.Economy), ("/map/tiles/buy", Need.Economy), ("/progression/devtree/unlock", Need.Economy),
            ("/simulation", Need.Time), ("/world/time", Need.Time), ("/world/weather", Need.Time),
            ("/game/save", Need.Saving), ("/geist/lab/save", Need.Saving), ("/geist/lab/load", Need.Saving),
            ("/build/", Need.Change), ("/net/", Need.Change), ("/district/", Need.Change), ("/transit/line", Need.Change),
            ("/traffic/fix", Need.Change), ("/traffic/optimize-junction", Need.Change), ("/geist/experiment", Need.Change),
            ("/geist/adapters/traffic/", Need.Change), ("/name", Need.Change), ("/building/service", Need.Change),
            ("/economy/", Need.Change), ("/policies", Need.Change), ("/map/tiles/buy", Need.Change), ("/progression/devtree/unlock", Need.Change),
            ("/geist/lab/load", Need.Change),
        };

        static readonly HashSet<string> s_Free = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "/geist/experiment/cancel", "/geist/plan/blocked" };

        /// <summary>Null when the request may run, else why not (answered with 403). Only requests from outside are checked:
        /// the steps of an allowed action run as part of it.</summary>
        public static string Refusal(string method, string path, bool dryRun = false, bool autoFix = false)
        {
            if (method != "POST" || s_Free.Contains(path) || dryRun || path.EndsWith("/plan", StringComparison.OrdinalIgnoreCase)) return null;
            autoFix &= path.Equals("/traffic/monitor", StringComparison.OrdinalIgnoreCase);
            foreach (var (rule, need) in s_Rules)
                if (Matches(path, rule) && !Allowed(need)) return Text(need);
            if (autoFix && !AllowChanges) return Text(Need.Change);
            return null;
        }

        static bool Matches(string path, string rule) =>
            rule.EndsWith("/") ? path.StartsWith(rule, StringComparison.OrdinalIgnoreCase)
                               : path.Equals(rule, StringComparison.OrdinalIgnoreCase) || path.StartsWith(rule + "/", StringComparison.OrdinalIgnoreCase);

        static bool Allowed(Need n)
        {
            switch (n)
            {
                case Need.Cinematic: return CinematicShots;
                case Need.Demolition: return AllowDemolition;
                case Need.Economy: return AllowEconomy;
                case Need.Time: return AllowTimeAndWeather;
                case Need.Saving: return AllowSaving;
                default: return AllowChanges;
            }
        }

        static string Text(Need n)
        {
            string what;
            switch (n)
            {
                case Need.Cinematic: what = "cinematic camera shots"; break;
                case Need.Demolition: what = "demolishing and removing"; break;
                case Need.Economy: what = "changing taxes, budgets, loans, policies and buying land"; break;
                case Need.Time: what = "changing game speed, time of day and weather"; break;
                case Need.Saving: what = "saving and loading games"; break;
                default: what = "changing the city (look-only mode)"; break;
            }
            return $"the player turned off {what} in {Where}. Tell the player, don't retry.";
        }

        public static object Describe() => new
        {
            followBuilds = FollowBuilds, cinematicShots = CinematicShots, hideUIInShots = HideUIInShots, showCursor = ShowCursor, allowChanges = AllowChanges, allowDemolition = AllowDemolition, allowEconomy = AllowEconomy,
            allowTimeAndWeather = AllowTimeAndWeather, allowSaving = AllowSaving, setIn = Where,
        };
    }
}
