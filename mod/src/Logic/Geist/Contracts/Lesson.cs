using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist.Contracts
{
    /// <summary>
    /// A map-independent lesson (GET|POST /geist/lessons): what failed, why, in which measured
    /// situation, and what worked instead. Global for all cities (Mods/ClaudeCity/geist/lessons.jsonl), so knowledge survives new maps.
    /// </summary>
    public sealed class Lesson
    {
        public string id;              // "L-0001"; filled in on POST
        public string key;             // action|prefabKind|cause, e.g. "/build/place|GroundwaterPumpingStation|NoGroundWater" (filled in when missing)
        public string action, prefab, prefabKind;
        public string cause;           // game or mod error type: NoGroundWater, ShoreRequired, NoRoadAccess, Slope, OverlapExisting, NotOwned ...
        public string message;         // the latest error text
        public JObject context;        // measured values (groundwater level, slope, distance to shore, tile owned, milestone ...), never coordinates as the lesson
        public string fix;             // what worked afterwards (action + kind of argument)
        public int count;              // how often it happened (on POST: how many to add, default 1)
        public List<string> cities = new List<string>();
        public string firstSeen, lastSeen;
        public string status;          // open | rule
        public string rule;            // reference once built in (function / commit)
    }

    /// <summary>GET /geist/lessons response.</summary>
    public sealed class LessonPage
    {
        public List<Lesson> lessons = new List<Lesson>();
        public int total;
        public string file;
    }
}
