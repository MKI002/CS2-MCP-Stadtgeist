using System.Collections;
using System.Linq;
using ClaudeCity.Input;
using Game.SceneFlow;
using Game.Simulation;
using Unity.Entities;

namespace ClaudeCity.Core
{
    public sealed class MetaApi
    {
        [Api("GET /ping", "Check the mod is alive; returns version, whether a city is loaded and whether an action is running.")]
        object Ping(ApiRequest r)
        {
            var gm = GameManager.instance;
            return new
            {
                mod = Mod.Name, version = Mod.Version,
                gameMode = gm?.gameMode.ToString(), loading = gm?.isGameLoading,
                cityLoaded = gm != null && gm.gameMode == Game.GameMode.Game && !gm.isGameLoading,
                actionRunning = ApiSystem.Instance.ActionRunning, currentAction = ApiSystem.Instance.CurrentAction,
                pacing = Pacing.TimeScale, virtualMouse = VirtualInput.Active,
                player = Player.Describe(), buildAnimation = Pacing.TimeScale,   // what the player allows (Options → ClaudeCity); a 403 names the switch
            };
        }

        [Api("POST /project", "Work on one thing at a time: open a project (e.g. 'arena cloverleaf') before a multi-step job and close it after (done=true). While a project is open the autopilot starts none of its own work (auto-districts, traffic fixes, service growth, cleanups wait and run when it closes; audits keep journaling).",
            Args = "name (open/replace); x,z (optional focus); done=true (close)")]
        object ProjectSet(ApiRequest r)
        {
            if (r.Bool("done"))
            {
                var was = AutoPilot.Project; AutoPilot.Project = null;
                var released = AutoPilot.ReleaseHeld();
                return new { ok = true, closed = (string)was?["name"], released };
            }
            var pj = new Newtonsoft.Json.Linq.JObject { ["name"] = r.Require("name"), ["since"] = System.DateTime.Now.ToString("HH:mm:ss") };
            if (r.Has("x")) { pj["x"] = r.Float("x"); pj["z"] = r.Float("z"); }
            AutoPilot.Project = pj;
            return new { ok = true, project = AutoPilot.Project };
        }

        [Api("GET /project", "The project being worked on (null = none) and the autopilot work held until it closes.")]
        object ProjectGet(ApiRequest r) => new { project = AutoPilot.Project };

        [Api("GET /help", "List every endpoint with its description and arguments.")]
        object Help(ApiRequest r)
        {
            string filter = r.Str("filter");
            return Router.All.Where(x => filter == null || x.Info.Path.Contains(filter) || x.Info.Description.ToLowerInvariant().Contains(filter.ToLowerInvariant()))
                .Select(x => new { route = x.Info.Method + " " + x.Info.Path, x.Info.Description, args = x.Info.Args, action = x.IsJob });
        }

        [Api("POST /pacing", "Set how cinematic actions look: scale 1 = showcase speed (default), 0.3 = brisk, 0 = as fast as possible.", Args = "scale:number")]
        object SetPacing(ApiRequest r) { Pacing.TimeScale = UnityEngine.Mathf.Clamp(r.Float("scale", 1), 0, 5); return new { pacing = Pacing.TimeScale }; }

        [Api("POST /autopilot", "Background habits, all off until turned on here: autoSpeed (run the sim at idleSpeed while no action runs, workSpeed during actions; a pause is always respected), autoDismissPopups (close milestone / signature-unlock popups after popupHoldSeconds), autoDistrict (district built-up land outside districts every ~10 min when idle), autoTraffic (every ~30 min when idle: POST /traffic/monitor - re-check fixed traffic areas and follow up, else fix the worst severe local hotspot), auditFixes (every ~5 min when idle: remove dangling pipes, link buildings no road reaches, grow services citizens complain about), autoSaveMinutes (rotating saves 'Claude autosave 1..3', 0 = off).",
            Args = "autoSpeed; idleSpeed (default 8); workSpeed (default 1, 0 = don't change); autoDismissPopups; popupHoldSeconds (default 6); autoDistrict; autoTraffic; auditFixes; autoSaveMinutes")]
        object SetAutoPilot(ApiRequest r)
        {
            if (r.Has("autoSpeed")) AutoPilot.AutoSpeed = r.Bool("autoSpeed");
            if (r.Has("idleSpeed")) AutoPilot.IdleSpeed = UnityEngine.Mathf.Clamp(r.Float("idleSpeed"), 1, 8);
            if (r.Has("workSpeed")) AutoPilot.WorkSpeed = UnityEngine.Mathf.Clamp(r.Float("workSpeed"), 0, 8);
            if (r.Has("autoDismissPopups")) AutoPilot.AutoDismissPopups = r.Bool("autoDismissPopups");
            if (r.Has("popupHoldSeconds")) AutoPilot.PopupHoldSeconds = UnityEngine.Mathf.Clamp(r.Float("popupHoldSeconds"), 0, 60);
            if (r.Has("autoDistrict")) AutoPilot.AutoDistrict = r.Bool("autoDistrict");
            if (r.Has("autoTraffic")) AutoPilot.AutoTraffic = r.Bool("autoTraffic");
            if (r.Has("auditFixes")) AutoPilot.AuditFixes = r.Bool("auditFixes");
            if (r.Has("autoSaveMinutes")) AutoPilot.AutoSaveMinutes = UnityEngine.Mathf.Clamp(r.Float("autoSaveMinutes"), 0, 240);
            return new { AutoPilot.AutoSpeed, AutoPilot.IdleSpeed, AutoPilot.WorkSpeed, AutoPilot.AutoDismissPopups, AutoPilot.PopupHoldSeconds, AutoPilot.AutoDistrict, AutoPilot.AutoTraffic, AutoPilot.AuditFixes, AutoPilot.AutoSaveMinutes };
        }

        [Api("GET /events", "What happened in the city since a sequence number: milestones reached, signature buildings unlocked (to place), ... Poll with since=<last seq>. signaturesToPlace always lists every unlocked signature building not built yet.", Args = "since (default 0)")]
        object Events(ApiRequest r) => new { last = AutoPilot.LastSeq, events = AutoPilot.Since(r.Int("since", 0)).ToList(), signaturesToPlace = AutoPilot.SignaturesToPlace() };

        [Api("GET /issues", "The mod's problem journal (Mods/ClaudeCity/issues.jsonl): failed actions and actions that finished with warnings, newest last, with their arguments and responses.", Args = "limit (default 20)")]
        object IssuesList(ApiRequest r)
        {
            if (!System.IO.File.Exists(Issues.FilePath)) return new { count = 0, issues = new object[0] };
            var lines = System.IO.File.ReadAllLines(Issues.FilePath);
            return new { count = lines.Length, issues = lines.Skip(System.Math.Max(0, lines.Length - r.Int("limit", 20))).Select(l => Newtonsoft.Json.Linq.JToken.Parse(l)).ToList() };
        }

        [Api("POST /actions/cancel", "Cancel the running action and everything queued; releases the virtual mouse.")]
        object Cancel(ApiRequest r) => new { cancelled = ApiSystem.Instance.CancelActions() };

        [Api("GET /debug/input", "Debug: input action names seen by the virtual mouse patches.")]
        object DebugInput(ApiRequest r) => new { active = VirtualInput.Active, target = VirtualInput.Target, applyAllowed = VirtualInput.ApplyAllowed, secondaryAllowed = VirtualInput.SecondaryAllowed };
    }
}
