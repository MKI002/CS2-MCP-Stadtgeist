using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Query;
using Unity.Entities;
using Unity.Mathematics;
using C = ClaudeCity.Geist.Contracts;

namespace ClaudeCity.Geist.Workbench
{
    public sealed class WorkbenchApi
    {
        [Api("GET /geist/issue/candidates", "Workbench (Stadtgeist): solution candidates for one issue along the escalation ladder (rung 1 settings, 2 small builds, 3 network additions, 4 rebuild, 5 removal / Braess), each with cost, expected effect and why, affected (protected separately), reversibility, prerequisites, plan conflicts, journal history and the steps the lab runs. rungNow says which rung is up and why; higher rungs only with a reason, removal only for big problems with exhausted lower rungs. For traffic issues it first surveys who drives through (thread A's routes, 'survey' game minutes). Plans only; builds nothing.",
            Args = "id (issue id from GET /geist/issues) OR kind traffic|junction|service|utilities|jobs|inputs|nuisance|transit + x,z (+ radius, severity, service, segments [ids], nodes [ids]); survey (game minutes of route survey for traffic, default 10, 0 = none); legacy (default true: include the existing planners)")]
        IEnumerator Candidates(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            Problem p;
            if (r.Has("id"))
            {
                var issue = FindIssue(r.Str("id")) ?? throw new ApiException(404, $"issue '{r.Str("id")}' is not on the board (GET /geist/issues)");
                p = SnapshotBuilder.ProblemOf(issue);
            }
            else
            {
                p = new Problem
                {
                    Id = $"adhoc:{r.Str("kind", "traffic")}:{r.RequireFloat("x"):0},{r.RequireFloat("z"):0}", Kind = r.Str("kind", "traffic"), X = r.RequireFloat("x"), Z = r.RequireFloat("z"),
                    Radius = r.Float("radius", 300), Severity = r.Float("severity", 50), ServiceKind = r.Str("service"),
                };
                if (r.Has("segments")) p.Segs.AddRange(r.Get<List<string>>("segments"));
                if (r.Has("nodes")) p.Nodes.AddRange(r.Get<List<string>>("nodes"));
            }
            var s = SnapshotBuilder.Build(p);
            float minutes = r.Float("survey", 10);
            if ((p.Kind == "traffic" || p.Kind == "junction") && minutes > 0)
            {
                C.RouteSurvey survey = null;
                var c = new float2((float)p.X, (float)p.Z);
                var nets = p.Segs.Concat(p.Nodes).Select(id => { try { return Ids.Parse(id); } catch { return Entity.Null; } }).Where(G.Alive).ToList();
                if (nets.Count == 0) nets = Scan.Nets(c, math.min(400, (float)p.Radius), nodes: true).Where(e => Scan.NetLayer(G.PrefabOf(e)) == "road").ToList();
                if (nets.Count > 0) yield return Senses.Routes.Survey(nets, c, (float)p.Radius, math.min(minutes, 60), math.max(500, 3 * (float)p.Radius), 15, x => survey = x);
                if (survey != null) AddRoutes(s, survey);
            }
            var gens = Generators.Pure();
            if (r.Bool("legacy", true)) gens.AddRange(LegacyGenerators.All());
            var res = Ladder.Run(s, gens);
            foreach (var e in res.Errors) ctx.Note("warning: generator failed: " + e);
            // steps the generators marked Check (the risky first steps of a stage) are dry-run now: a candidate whose
            // dry run fails is not offered as feasible, so the lab never builds it and reloads
            foreach (var cand in res.Candidates.Where(x => x.Feasible && x.Steps.Any(st => st.Check)))
                foreach (var st in cand.Steps.Where(st => st.Check))
                {
                    var args = Newtonsoft.Json.Linq.JObject.FromObject(st.Args); args["dryRun"] = true;
                    var o = new Sub.Outcome();
                    yield return Sub.Run(st.Path, args, ctx, o);
                    string why = !o.Ok ? o.Message : null;
                    if (why == null && o.Result != null)
                    {
                        var j = Newtonsoft.Json.Linq.JToken.FromObject(o.Result, Newtonsoft.Json.JsonSerializer.Create(ApiResponse.Settings)) as Newtonsoft.Json.Linq.JObject;
                        if (j?["ok"]?.Type == Newtonsoft.Json.Linq.JTokenType.Boolean && !(bool)j["ok"]) why = (string)j["error"] ?? "ok:false";
                    }
                    if (why == null) continue;
                    cand.Feasible = false; cand.WhyNot = $"dry run of {st.Path} failed: {why}";
                    res.Why += $" | {cand.Title}: {cand.WhyNot}";
                    break;
                }
            // open lessons (thread E's store) for the same action and kind of prefab: name the fix or refuse the candidate
            try
            {
                var lr = Router.Find("GET", "/geist/lessons");
                if (lr != null && !lr.IsJob)
                {
                    var lessons = LessonCheck.Parse(Newtonsoft.Json.Linq.JToken.FromObject(lr.Method.Invoke(lr.Target, new object[] { new ApiRequest("GET", "/geist/lessons", "status=open", null) }), Newtonsoft.Json.JsonSerializer.Create(ApiResponse.Settings)));
                    foreach (var cand in res.Candidates) LessonCheck.Apply(cand, lessons);
                }
            }
            catch (Exception e) { ctx.Note("lessons not read: " + e.Message); }
            // location needs of every building a candidate places, with the same check /build/place makes (SiteNeeds):
            // a spot below the threshold makes the candidate infeasible, otherwise its grade goes into the detail
            foreach (var cand in res.Candidates.Where(x => x.Feasible))
                foreach (var st in cand.Steps.Where(st => st.Path == "/build/place"))
                {
                    var a = Newtonsoft.Json.Linq.JObject.FromObject(st.Args);
                    var pf = G.FindPrefab<Game.Prefabs.PrefabBase>((string)a["prefab"] ?? "", false); var at = a["at"];
                    if (pf == null || at == null || a["parent"] != null) continue;
                    var v = Actions.SiteNeeds.Check(G.EntityOf(pf), G.Ground((float)at["x"], (float)at["z"]));
                    if (v == null) continue;
                    if (v.refuse != null && (v.alternative == null || Math.Sqrt(Math.Pow(v.alternative.Value.x - (float)at["x"], 2) + Math.Pow(v.alternative.Value.z - (float)at["z"], 2)) > ((float?)a["searchRadius"] ?? 80) + 40))
                    { cand.Feasible = false; cand.WhyNot = $"{a["prefab"]}: {v.refuse}" + (v.alternative != null ? $"; best spot nearby ({v.alternative.Value.x:0},{v.alternative.Value.z:0})" : ""); break; }
                    cand.Detail = (cand.Detail == null ? "" : cand.Detail + "; ") + $"{a["prefab"]} site: {v.need} {v.grade} ({v.score:P0})";
                }
            // build-up counter-actions that only the step's own dry run can tell (the grid's exact lines)
            foreach (var cand in res.Candidates.Where(x => x.Feasible && x.Steps.Any(st => st.UndoFromDryRun)))
            {
                var undo = new Dictionary<Step, Step>();
                foreach (var st in cand.Steps.Where(st => st.UndoFromDryRun))
                {
                    var args = Newtonsoft.Json.Linq.JObject.FromObject(st.Args); args["dryRun"] = true;
                    var o = new Sub.Outcome();
                    yield return Sub.Run(st.Path, args, ctx, o);
                    if (!o.Ok || o.Result == null) continue;
                    var j = Newtonsoft.Json.Linq.JToken.FromObject(o.Result, Newtonsoft.Json.JsonSerializer.Create(ApiResponse.Settings));
                    var lines = j.SelectToken("plan.plan") as Newtonsoft.Json.Linq.JArray; if (lines == null || lines.Count == 0) continue;
                    var pts = lines.SelectMany(l => PlanPhaseGenerator.Along(new List<(double x, double z)> { ((double)l["from"]["x"], (double)l["from"]["z"]), ((double)l["to"]["x"], (double)l["to"]["z"]) }))
                        .Select(q => new { x = Math.Round(q.x), z = Math.Round(q.z) }).ToArray();
                    undo[st] = new Step("/build/bulldoze", new { points = pts });
                }
                var all = Enumerable.Reverse(cand.Steps).Select(st => PlanPhaseGenerator.Undo(st) ?? (undo.TryGetValue(st, out var u) ? u : null)).ToList();
                if (all.All(u => u != null)) { cand.Undo = all; cand.Reversible = Reversibility.Full; }
            }
            var list = ToContract.List(res, p.Id, s);
            ctx.Result = list;
        }

        /// <summary>the senses' origin-destination pairs become routes on the snapshot's road graph (shortest path between
        /// the nearest junctions of both ends), so the generators see where the traffic through the hotspot comes from.</summary>
        static void AddRoutes(Snapshot s, C.RouteSurvey sv)
        {
            float perHour = sv.windowMinutes > 0 ? 60f / sv.windowMinutes : 1;
            int n = 0;
            foreach (var pr in sv.pairs.Where(x => x.from?.at != null && x.to?.at != null))
            {
                var a = Geo.Nearest(s, pr.from.at.x, pr.from.at.z, x => s.Degree(x.Id) > 0); var b = Geo.Nearest(s, pr.to.at.x, pr.to.at.z, x => s.Degree(x.Id) > 0);
                if (a == null || b == null || a == b) continue;
                var path = Geo.Path(s, a.Id, b.Id); if (path == null || path.Count == 0) continue;
                s.Routes.Add(new Route { Id = "od" + (++n), FromArea = pr.from.label, ToArea = pr.to.label, FromX = pr.from.at.x, FromZ = pr.from.at.z, ToX = pr.to.at.x, ToZ = pr.to.at.z, Vph = pr.vehicles * perHour, Segs = path });
            }
        }

        static C.Issue FindIssue(string id)
        {
            var route = Router.Find("GET", "/geist/issues");
            if (route == null || route.IsJob) return null;
            var board = Newtonsoft.Json.Linq.JToken.FromObject(route.Method.Invoke(route.Target, new object[] { new ApiRequest("GET", "/geist/issues", "", null) }),
                Newtonsoft.Json.JsonSerializer.Create(ApiResponse.Settings)).ToObject<C.IssueBoard>();
            return board.issues.FirstOrDefault(i => i.id == id);
        }
    }
}
