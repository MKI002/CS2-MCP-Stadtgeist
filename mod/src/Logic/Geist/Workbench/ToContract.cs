using System;
using System.Collections.Generic;
using System.Linq;
using C = ClaudeCity.Geist.Contracts;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Workbench
{
    /// <summary>The workbench result in the shared contract (GET /geist/issue/candidates).</summary>
    public static class ToContract
    {
        public static C.CandidateList List(Result r, string issueId, Snapshot s = null)
        {
            var list = new C.CandidateList { issueId = issueId, rungNow = (int)r.Current, rungReason = r.Why };
            int n = 0;
            foreach (var c in r.Candidates) list.candidates.Add(One(c, issueId, ++n, s));
            return list;
        }

        public static C.Candidate One(Candidate c, string issueId, int n, Snapshot s = null)
        {
            var k = new C.Candidate
            {
                id = $"{issueId}/{c.Generator}/{n}", issueId = issueId, generator = c.Generator, rung = (int)c.Rung, title = c.Title,
                rationale = c.Effect.Reasoning + (c.Detail != null ? ". " + c.Detail : ""),
                cost = new C.Cost { money = (int)Math.Round(c.Cost), upkeepPerMonth = (int)Math.Round(c.Upkeep), demolishedBuildings = c.Buildings.Count + c.Protected.Count, gameMinutes = c.Rung == Rung.Settings ? 60 : 120 },
                // "action" only with real counter-steps; a change without them (new entity whose id isn't known yet) needs the safety save
                reversible = c.Reversible == Reversibility.Full && c.Undo.Count > 0 ? C.Reversibility.Action : c.Reversible == Reversibility.None ? C.Reversibility.None : C.Reversibility.Load,
                affected = new C.Affected { buildings = c.Buildings.Count + c.Protected.Count, households = c.HomesLost, protectedBuildings = c.Protected.ToList() },
                steps = c.Steps.Select(x => Step(s, x)).ToList(),
                undo = c.Reversible == Reversibility.Full && c.Undo.Count > 0 ? c.Undo.Select(x => Step(s, x)).ToList() : null,
                prerequisites = c.Prereqs.Where(p => p.Kind != "safetySave").Select(p => new C.Prerequisite { kind = p.Kind, what = p.What, met = p.Met }).ToList(),
                planConflicts = c.PlanConflicts.Select(x => new C.PlanConflict { rule = x.Kind, severity = "warn", reason = x.What }).ToList(),
                triedBefore = c.TriedBefore == null ? new System.Collections.Generic.List<string>() : new System.Collections.Generic.List<string> { c.TriedId ?? c.TriedBefore },
                measureArea = new C.Area { center = new C.GeoPoint((float)c.MeasureX, (float)c.MeasureZ), radius = (float)Math.Max(100, c.MeasureRadius) },
                metrics = { c.Effect.Metric },
                confidence = (float)c.Effect.Confidence, feasible = c.Feasible, whyNot = c.WhyNot ?? (c.Gate != null ? c.Gate.Substring(c.Gate.IndexOf(": ") + 2) : c.Blocked ? "tried here before: " + c.TriedBefore : null),
                gate = c.Gate != null ? c.Gate.Substring(0, c.Gate.IndexOf(':')) : c.Blocked ? "tried-here-unchanged" : null, blocked = c.Blocked, touches = c.Touches.Count > 0 ? c.Touches.ToList() : null,
            };
            k.expected.Add(new C.Effect { metric = c.Effect.Metric, change = -(float)Math.Round(c.Effect.Value, 3), reason = $"{c.Effect.Relief:P0} less if it works, {c.Effect.Confidence:P0} sure" });
            if (c.Effect.Metric.StartsWith("traffic.")) k.metrics.Add(C.Metrics.TrafficFlow);
            if (c.Generator == "plan-phase") { k.metrics.Add(C.Metrics.Balance); k.cost.gameMinutes = 180; }   // growth is slow: D's 3-hour window
            return k;
        }

        // endpoints that take x,z instead of a node id
        static readonly HashSet<string> s_NodeByPos = new HashSet<string> { "/build/traffic-control", "/build/roundabout/vanilla", "/build/roundabout/remove", "/traffic/optimize-junction" };

        /// <summary>Entity ids change when the lab loads a safety save, so steps name places where the endpoint allows it
        /// (junctions by x,z, segments by points), and every id that stays is listed in idsAt with its position.</summary>
        public static C.ActionStep Step(Snapshot s, Step st)
        {
            var a = st.Args == null ? new JObject() : JObject.FromObject(st.Args);
            var step = new C.ActionStep { path = st.Path, args = a };
            if (s == null) return step;
            (double x, double z)? Pos(string id)
            {
                if (id == null) return null;
                var n = s.N(id); if (n != null) return (n.X, n.Z);
                var g = s.S(id); if (g != null) return s.Mid(g);
                var b = s.Buildings.FirstOrDefault(o => o.Id == id); if (b != null) return (b.X, b.Z);
                var v = s.Services.FirstOrDefault(o => o.Id == id); if (v != null && (v.X != 0 || v.Z != 0)) return (v.X, v.Z);
                var t = s.Stops.FirstOrDefault(o => o.Id == id); if (t != null) return (t.X, t.Z);
                return null;
            }
            if (s_NodeByPos.Contains(st.Path) && a["segment"] == null && a["node"]?.Type == JTokenType.String && Pos((string)a["node"]) is { } np)
            { a.Remove("node"); a["x"] = Math.Round(np.x); a["z"] = Math.Round(np.z); }
            string arr = st.Path == "/build/bulldoze" ? "targets" : st.Path == "/build/net/replace" || st.Path == "/build/zone/road" ? "segments" : null;
            if (arr != null && a[arr] is JArray ids && ids.Count > 0 && ids.All(i => s.S((string)i) != null))
            {
                a.Remove(arr);
                a["points"] = new JArray(ids.Select(i => { var m = s.Mid(s.S((string)i)); return new JObject { ["x"] = Math.Round(m.x), ["z"] = Math.Round(m.z) }; }));
            }
            var at = new Dictionary<string, C.GeoPoint>();
            foreach (var p in a.Properties())
            {
                if (p.Value.Type == JTokenType.String && Pos((string)p.Value) is { } q) at[p.Name] = new C.GeoPoint((float)Math.Round(q.x), (float)Math.Round(q.z));
                else if (p.Value is JArray ja)
                    for (int i = 0; i < ja.Count; i++)
                        if (ja[i].Type == JTokenType.String && Pos((string)ja[i]) is { } qi) at[$"{p.Name}[{i}]"] = new C.GeoPoint((float)Math.Round(qi.x), (float)Math.Round(qi.z));
            }
            if (at.Count > 0) step.idsAt = at;
            return step;
        }
    }
}
