using System;
using System.IO;
using ClaudeCity.Core;
using ClaudeCity.Geist.Contracts;
using ClaudeCity.Geist.Plan;

namespace ClaudeCity.Geist.Journal
{
    /// <summary>GET|POST /geist/lessons: the global, map-independent lessons (Mods/ClaudeCity/geist/lessons.jsonl).</summary>
    public sealed class LessonApi
    {
        public static LessonStore Store => new LessonStore(Path.Combine(LogicLoader.Dir, "geist", "lessons.jsonl"));

        [Api("GET /geist/lessons", "Lessons learned across all cities (global file Mods/ClaudeCity/geist/lessons.jsonl): key action|prefabKind|cause, cause, measured context, the fix that worked, count, cities, status open|rule, rule reference. Most frequent first. Read them before planning a build.", Args = "status (open|rule), prefabKind, action, cause, text")]
        object Get(ApiRequest r) => Store.Query(r.Str("status"), r.Str("prefabKind"), r.Str("action"), r.Str("cause"), r.Str("text"));

        [Api("POST /geist/lessons", "Add a lesson or add to it (same key = action|prefabKind|cause): count goes up (count = how many to add, default 1; 0 with fix/status/rule only updates), the city is added, newest message and context win, fix/status/rule are kept once given. Context holds measured values (groundwater level, slope, distance to shore, tile owned, milestone), not coordinates.", Args = "Lesson fields: key or action + prefabKind + cause; prefab, message, context {}, fix, count, status, rule")]
        object Post(ApiRequest r)
        {
            string city = null; try { if (G.CityLoaded) city = MapSampler.CityName(); } catch { }
            try { return Store.Upsert(r.Args.ToObject<Lesson>(), city); }
            catch (ArgumentException e) { throw new ApiException(400, e.Message); }
        }
    }
}
