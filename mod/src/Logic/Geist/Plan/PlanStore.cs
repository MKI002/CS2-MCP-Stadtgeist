using System.IO;
using ClaudeCity.Geist.Contracts;
using ClaudeCity.Geist.Journal;
using Newtonsoft.Json;

namespace ClaudeCity.Geist.Plan
{
    /// <summary>
    /// Plan and goal files per city under Mods/ClaudeCity/geist/ (plan/&lt;city&gt;.json + .r&lt;N&gt;.json for every earlier revision,
    /// plan/&lt;city&gt;.html as the export, goal/&lt;city&gt;.json). Files, so they survive hot reloads and restarts. Pure: tested offline.
    /// </summary>
    public sealed class PlanStore
    {
        readonly string m_PlanDir, m_GoalDir, m_Key;
        static readonly JsonSerializerSettings Json = new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore, Formatting = Formatting.Indented };

        public PlanStore(string geistDir, string city)
        {
            m_Key = JournalStore.FileKey(city);
            m_PlanDir = Path.Combine(geistDir, "plan"); m_GoalDir = Path.Combine(geistDir, "goal");
        }

        public string PlanPath => Path.Combine(m_PlanDir, m_Key + ".json");
        public string HtmlPath => Path.Combine(m_PlanDir, m_Key + ".html");
        public string GoalPath => Path.Combine(m_GoalDir, m_Key + ".json");

        public MasterPlan Load() => File.Exists(PlanPath) ? JsonConvert.DeserializeObject<MasterPlan>(File.ReadAllText(PlanPath)) : null;

        /// <summary>Write the plan; the one it replaces is kept as &lt;city&gt;.r&lt;its revision&gt;.json.</summary>
        public void Save(MasterPlan p)
        {
            Directory.CreateDirectory(m_PlanDir);
            var old = Load();
            if (old != null)
            {
                var keep = Path.Combine(m_PlanDir, $"{m_Key}.r{old.revision}.json");
                if (!File.Exists(keep)) File.Copy(PlanPath, keep);
            }
            var tmp = PlanPath + ".tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(p, Json));
            File.Copy(tmp, PlanPath, true); File.Delete(tmp);
        }

        public MasterPlan LoadRevision(int revision)
        {
            var f = Path.Combine(m_PlanDir, $"{m_Key}.r{revision}.json");
            if (File.Exists(f)) return JsonConvert.DeserializeObject<MasterPlan>(File.ReadAllText(f));
            var cur = Load(); return cur?.revision == revision ? cur : null;
        }

        public string Export(MasterPlan p, MapInput map = null)
        {
            Directory.CreateDirectory(m_PlanDir);
            File.WriteAllText(HtmlPath, PlanExport.Html(p, map));
            return HtmlPath;
        }

        public Goal LoadGoal() => File.Exists(GoalPath) ? JsonConvert.DeserializeObject<Goal>(File.ReadAllText(GoalPath)) : null;

        public void SaveGoal(Goal g)
        {
            Directory.CreateDirectory(m_GoalDir);
            File.WriteAllText(GoalPath, JsonConvert.SerializeObject(g, Json));
        }
    }
}
