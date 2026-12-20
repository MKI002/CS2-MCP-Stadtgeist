using System.Collections.Generic;

namespace ClaudeCity.Geist.Contracts
{
    /// <summary>The master plan (GET|POST /geist/plan). Data, not prose.</summary>
    public sealed class MasterPlan
    {
        public int version = 1;        // format version
        public int revision;           // bumped on every change
        public string city;
        public string created;         // real time ISO 8601
        public Goal goal;
        public PlanBasis basis;
        public List<Phase> phases = new List<Phase>();
        public List<Corridor> corridors = new List<Corridor>();
        public List<PlanSite> sites = new List<PlanSite>();
        public List<PlanDistrict> districts = new List<PlanDistrict>();
        public List<PlannedLine> transit = new List<PlannedLine>();
        public PlanRules rules = new PlanRules();
        public List<PlanRevision> revisions = new List<PlanRevision>();
        public bool? stub;
    }

    public sealed class PlanBasis
    {
        public int population;
        public GeoPoint wind;          // direction the wind blows TO (unit vector x, z); industry plumes follow it
        public GeoPoint center;
        public PlanBounds bounds;
        public float cell = 128;       // planning grid cell, meters
    }

    public sealed class PlanBounds { public GeoPoint min, max; }

    public sealed class Phase
    {
        public string id;              // "P1"
        public int population;         // phase is planned up to this many residents
        public float? radius;          // meters around basis.center
    }

    /// <summary>A road / transit line to build or keep free. reserve = width kept free for widening (building into it is blocked).</summary>
    public sealed class Corridor
    {
        public string id;              // "H1", "A4"
        public string kind;            // highway | arterial | collector | transit | rail
        public List<GeoPoint> points = new List<GeoPoint>();
        public float reserve;          // meters kept free
        public string phase;
        public string prefab, upgradeTo;
        public string why;
    }

    /// <summary>A point kept free for a future junction or facility.</summary>
    public sealed class PlanSite
    {
        public string id;              // "X1"
        public string kind;            // interchange | roundabout | station | depot | hub
        public GeoPoint at;
        public float radius;
        public string phase;
        public List<string> corridors = new List<string>();
        public string why;
        // major interchanges : design now, build order, rough cost, and how it grows phase by phase
        public string design;          // diamond | parclo | cloverleaf | turbine | stack | trumpet (null = not a major interchange)
        public int? order;             // 1 = build first
        public float? cost;            // rough money estimate of the current design (ramps + bridges)
        public List<SiteStage> stages; // design per phase; radius = the largest stage, so the site is reserved for its final form
    }

    /// <summary>One stage of a growing interchange: from this phase on, this design.</summary>
    public sealed class SiteStage
    {
        public string phase, design, note;
        public float radius, cost, rampLength;
    }

    public sealed class PlanDistrict
    {
        public string id, name;
        public string role;            // core | residential-high | residential-medium | residential-low | commercial | office | industry |
                                       // agriculture | forestry | ore | oil | green | services
        public List<GeoPoint> polygon = new List<GeoPoint>();
        public string phase;
        public int capacity;           // residents (or jobs) it should hold
        public string density;         // low | medium | high (zoning density), optional
        public string why;
    }

    public sealed class PlannedLine
    {
        public string id;
        public string mode;            // bus | tram | subway | train
        public string corridor;        // corridor id it runs along
        public List<GeoPoint> stops = new List<GeoPoint>();
        public string phase;
    }

    public sealed class PlanRules
    {
        public float industryPlume = 700;  // meters downwind of industry without homes
        public float minBuffer = 300;      // meters between industry and homes in any direction
    }

    public sealed class PlanRevision
    {
        public int revision, population;
        public string trigger;         // "population doubled"
        public List<string> changes = new List<string>();
    }

    /// <summary>A plan conflict of a planned action (Candidate.planConflicts, POST /geist/plan/check).</summary>
    public sealed class PlanConflict
    {
        public string rule;            // corridor | site | hierarchy | leeward | district-role | other
        public string severity;        // block | warn  (corridor and site reserves block, the rest warns)
        public string reason;
        public string planRef;         // id of the corridor / site / district
    }
}
