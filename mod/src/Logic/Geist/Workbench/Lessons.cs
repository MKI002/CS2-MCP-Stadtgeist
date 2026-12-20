using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Workbench
{
    /// <summary>A lesson as the workbench reads it (GET /geist/lessons, thread E's store): what failed for which kind of prefab.</summary>
    public sealed class LessonRef { public string id, key, action, prefab, prefabKind, cause, message, fix, status; public int count; }

    /// <summary>
    /// Before a candidate is offered: open lessons for the same action and kind of prefab. A lesson with a known fix is
    /// named in the candidate (so Claude applies it); one without a fix makes the candidate infeasible with a pointer to
    /// it. Lessons that came up twice become fixed rules in code (Ladder.KnownToFail, SiteNeeds, the generators) and are
    /// then status=rule, which needs no check here.
    /// </summary>
    public static class LessonCheck
    {
        public static string KindOf(string prefab) => prefab == null ? null : Regex.Replace(prefab, @"\d+$", "").Trim();

        public static void Apply(Candidate c, IEnumerable<LessonRef> lessons)
        {
            var open = lessons.Where(l => l.status != "rule").ToList();
            if (open.Count == 0) return;
            foreach (var st in c.Steps)
            {
                var kind = KindOf((string)JObject.FromObject(st.Args ?? new object())["prefab"]);
                if (kind == null) continue;
                foreach (var l in open.Where(l => l.action == st.Path && (l.prefabKind ?? KindOf(l.prefab)) == kind))
                {
                    if (!string.IsNullOrEmpty(l.fix)) c.Detail = (c.Detail == null ? "" : c.Detail + "; ") + $"lesson {l.id} ({l.cause}): {l.fix}";
                    else if (c.Feasible) { c.Feasible = false; c.WhyNot = $"lesson {l.id}: {st.Path} with {kind} failed before ({l.cause}: {l.message}) and no fix is known yet"; }
                }
            }
        }

        public static List<LessonRef> Parse(JToken t)
        {
            var arr = t as JArray ?? t?["lessons"] as JArray ?? t?["entries"] as JArray;
            return arr == null ? new List<LessonRef>() : arr.Select(x => x.ToObject<LessonRef>()).Where(x => x != null).ToList();
        }
    }
}
