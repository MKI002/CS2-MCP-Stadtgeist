using System;
using System.Collections.Generic;
using System.Linq;

// Pure workbench model: no Unity / game references, so it compiles into the offline test project (mod/tests/Geist.Tests)
// and is fed from fixtures there and from the live city in game (Game/SnapshotBuilder.cs).
namespace ClaudeCity.Geist.Workbench
{
    /// <summary>The escalation ladder. Cheapest, most reversible first; Removal includes Braess (taking a link away).</summary>
    public enum Rung { Settings = 1, SmallBuild = 2, NetworkAdd = 3, Rebuild = 4, Removal = 5 }

    public enum Reversibility { Full, Load, None }   // Full: an undo step restores it; Load: only the safety save

    /// <summary>A problem from the problem board (thread B), reduced to what the workbench needs.</summary>
    public sealed class Problem
    {
        public string Id, Kind = "traffic", Area;   // Kind: traffic | junction | service | transit | utilities | jobs | inputs | nuisance | growth
        public double X, Z, Radius = 300, Severity;  // Severity: the board's number (traffic: ~vehicles stuck)
        public List<string> Segs = new List<string>(), Nodes = new List<string>();
        public string ServiceId, ServiceKind;        // service problems
        public double DemandVph;                     // traffic: vehicles per hour wanting through the hotspot (0 = sum of its seg flows)
    }

    public sealed class Node { public string Id, Control = "none"; public double X, Z; public bool LaneSettings; }   // LaneSettings: the Traffic mod has custom lanes/priorities here

    public sealed class Seg
    {
        public string Id, A, B, Prefab;
        public int Cls;                 // 0 local, 1 collector, 2 arterial, 3 highway
        public int Lanes = 2;
        public double Length, Flow, Capacity, SpeedRatio = 1;   // flow/capacity in vehicles per hour (both directions)
        public bool Oneway, Bridge;
        public int Homes, Jobs;         // along this segment (growables that only reach the city through it count here)
        public double TravelTime => Length / Math.Max(3, 13.9 * (Cls >= 3 ? 2 : Cls >= 2 ? 1.2 : 1) * Math.Max(0.15, SpeedRatio));
    }

    /// <summary>A trip bundle (thread A's routes): where cars come from and go to and which segments they use.</summary>
    public sealed class Route { public string Id; public double FromX, FromZ, ToX, ToZ, Vph; public List<string> Segs = new List<string>(); public string FromArea, ToArea; }

    /// <summary>Cars per hour turning at a junction from one segment into another.</summary>
    public sealed class Movement { public string Node, From, To, Turn; public double Vph; }   // Turn: L | R | S | U

    public sealed class Building { public string Id, Name; public double X, Z, W = 16, D = 16; public bool Protected; public int Homes, Jobs; }

    public sealed class Upgrade { public string Prefab; public double Adds, Cost; public bool NeedsLand; }

    public sealed class ServiceSite
    {
        public string Id, Kind, Prefab; public double X, Z, Capacity, Usage, Backlog, Cost, Budget = 100;
        public List<Upgrade> Upgrades = new List<Upgrade>();
        public string AccessSeg;
        public string BiggerPrefab; public double BiggerCapacity, BiggerCost;   // the next bigger unlocked variant of this service
    }

    /// <summary>A transit stop; Line null = no line serves it.</summary>
    public sealed class Stop { public string Id, Line, Seg, Prefab = "EU_BusStop01"; public double X, Z; }

    public sealed class DemandPoint { public string Kind; public double X, Z, Amount; }

    public sealed class Line { public string Id, Mode = "Bus", Prefab = "Bus Line"; public List<string> Segs = new List<string>(); public int Vehicles; public double Riders, CapacityPerVehicle = 50; }

    /// <summary>A zoned block (one road block of one zone type).</summary>
    public sealed class ZoneBlock { public string Id, Type; public double X, Z; public int Cells, Empty, Homes, Jobs; public bool InPlume; public double Noise; }   // Type: residential | commercial | office | industry

    /// <summary>A resource industry misses (No Inputs) and how the city could get it.</summary>
    public sealed class Shortage { public string Resource, Extractor; public int Buildings, LocalProducers; public double X, Z; public double? SiteX, SiteZ; public bool CargoTerminal, OutsideRail, OutsideShip; }

    /// <summary>Buildings without a utility, and the nearest network that has spare capacity.</summary>
    public sealed class UtilityGap { public string Kind; public int Buildings; public double X, Z, NetX, NetZ, Surplus; public string NetPrefab; }   // Kind: water | sewage | power

    public sealed class Labor { public double Workers, Jobs, FreeJobs, Unemployment; }

    /// <summary>An earlier try near here. Candidate = what was executed (the lab's record), compared step by step with
    /// its arguments (LabPolicy.SameAction); without it the signature decides (offline fixtures, old journal lines).</summary>
    public sealed class HistoryEntry { public string Id, Signature, Result; public double X, Z, SeverityAt; public DateTime Time; public ClaudeCity.Geist.Contracts.Candidate Candidate; }   // Result: kept | rolledBack | failed

    /// <summary>Everything a generator may look at. Lists are a slice of the city around the problem.</summary>
    public sealed class Snapshot
    {
        public Problem Problem = new Problem();
        public List<Node> Nodes = new List<Node>();
        public List<Seg> Segs = new List<Seg>();
        public List<Route> Routes = new List<Route>();
        public List<Movement> Movements = new List<Movement>();
        public List<Building> Buildings = new List<Building>();
        public List<ServiceSite> Services = new List<ServiceSite>();
        public List<DemandPoint> Demand = new List<DemandPoint>();
        public List<Line> Lines = new List<Line>();
        public List<HistoryEntry> History = new List<HistoryEntry>();
        public List<ZoneBlock> Zones = new List<ZoneBlock>();
        public List<Stop> Stops = new List<Stop>();
        public List<Shortage> Shortages = new List<Shortage>();
        public List<UtilityGap> Utilities = new List<UtilityGap>();
        public Labor Labor = new Labor();
        public Dictionary<string, double> ZoneDemand = new Dictionary<string, double>();   // zone demand 0..100: residential, commercial, industry, office
        public Dictionary<string, double> Taxes = new Dictionary<string, double>();     // area -> rate %
        public double WindX = 1, WindZ;                                                  // direction the wind blows TO
        public ClaudeCity.Geist.Contracts.MasterPlan Plan;                               // thread E's plan (growth issues)
        public int Population;
        public HashSet<string> PlanBuilt = new HashSet<string>();                        // corridor ids already on the map
        public List<Node> OutsideAccess = new List<Node>();                              // where a city road can start: ends of existing local roads first, else highway ramp ends
        public List<Rect> Owned = new List<Rect>();
        public string Theme = "EU";                                                      // EU | NA: zone names follow the map's theme
        public List<Node> Shore = new List<Node>();                                      // owned land at the water's edge (outlets, pumps)
        public List<Node> CleanGround = new List<Node>();
        /// <summary>A free lot of size x size m at or near (x, z) - nothing on it (roads, highways, buildings), even ground.
        /// Game: the site finder without the road requirement; offline: the point itself.</summary>
        public Func<double, double, double, (double x, double z)?> Free = (x, z, size) => (x, z);                                // owned spots with clean groundwater
        public Dictionary<string, double> PrefabCost = new Dictionary<string, double>(); // construction cost by prefab name (game)                                      // owned map tiles (empty = not known, no check)
        public bool OwnedAt(double x, double z) => Owned.Count == 0 || Owned.Any(r => x >= r.X0 && x <= r.X1 && z >= r.Z0 && z <= r.Z1);
        public bool OwnedLine(double ax, double az, double bx, double bz)
        {
            int n = Math.Max(1, (int)(Geo.Dist(ax, az, bx, bz) / 20));
            for (int i = 0; i <= n; i++) if (!OwnedAt(ax + (bx - ax) * i / n, az + (bz - az) * i / n)) return false;
            return true;
        }
        public bool LocalRoads;                                                          // the city has any non-highway road yet
        public HashSet<string> Supplied = new HashSet<string>();                         // power | water | sewage the city already produces
        public double Money = 1e9;
        public HashSet<string> Locked = new HashSet<string>();         // prefab names still locked (empty = everything unlocked)
        public HashSet<string> Capabilities = new HashSet<string>();   // e.g. "mod:traffic", from thread A's capability probe
        /// <summary>Checks a planned new road (polyline, width): null = buildable, else why not. Game: TrafficDoctor's route
        /// check (own land, water, protected buildings); offline: buildings and segments of this snapshot.</summary>
        public Func<IList<(double x, double z)>, double, string> RouteProblem;
        /// <summary>Masterplan conflicts of a candidate (thread E). Stub: none.</summary>
        public Func<Candidate, List<Conflict>> PlanConflicts = c => new List<Conflict>();

        // ---- lookups ------------------------------------------------------------------------------------------------
        Dictionary<string, Node> m_N; Dictionary<string, Seg> m_S;
        public Node N(string id) { if (m_N == null) m_N = Nodes.ToDictionary(n => n.Id); return id != null && m_N.TryGetValue(id, out var n) ? n : null; }
        public Seg S(string id) { if (m_S == null) m_S = Segs.ToDictionary(s => s.Id); return id != null && m_S.TryGetValue(id, out var s) ? s : null; }
        public IEnumerable<Seg> At(string node) => Segs.Where(s => s.A == node || s.B == node);
        public int Degree(string node) => At(node).Count();
        public (double x, double z) Mid(Seg s) { var a = N(s.A); var b = N(s.B); return ((a.X + b.X) / 2, (a.Z + b.Z) / 2); }
        public bool IsLocked(string prefab) => prefab != null && Locked.Contains(prefab);
        public void Reindex() { m_N = null; m_S = null; }
    }

    public sealed class Effect
    {
        public string Metric = "traffic.stuckShare";   // Contracts.Metrics key
        public double Relief;       // expected share of the problem removed, 0..1 (before confidence)
        public double Confidence = 0.5;
        public string Reasoning;
        public double Value => Relief * Confidence;
    }

    public sealed class Prereq { public string Kind, What, How; public bool Met = true; }   // Kind: unlock | money | tiles | capability | safetySave | gate

    public sealed class Rect { public double X0, Z0, X1, Z1; }

    public sealed class Conflict { public string Kind, What; }   // Kind: masterplan | adapter-reset ...

    public sealed class Step { public string Path; public object Args; public bool Check;   // Check: the workbench dry-runs it before offering the candidate
        public bool UndoFromDryRun;   // its counter-action comes from its own dry run (grid lines), filled in by the game
 public Step(string path, object args) { Path = path; Args = args; } }

    public sealed class Candidate
    {
        public string Id, Generator, Title, Detail;
        public Rung Rung;
        public double Cost, Upkeep;
        public Effect Effect = new Effect();
        public List<string> Buildings = new List<string>(), Protected = new List<string>();
        public int HomesLost, JobsLost;
        public Reversibility Reversible = Reversibility.Full;
        public List<Step> Undo = new List<Step>();
        public List<Prereq> Prereqs = new List<Prereq>();
        public List<Conflict> PlanConflicts = new List<Conflict>();
        public List<string> Touches = new List<string>();      // node ids the change rebuilds (adapter settings there get reset)
        public List<Step> Steps = new List<Step>();             // the dry-run plan the lab executes
        public double MeasureX, MeasureZ, MeasureRadius;        // where the lab measures
        public bool Feasible = true; public string WhyNot;
        public string TriedBefore, TriedId;                     // "rolled-back 2026-11-08 10:12 ..." and its journal entry id
        public bool Blocked;                                     // same thing, same place, situation unchanged
        public string Gate;                                      // why a high rung isn't allowed yet
        public string Signature => Generator + ":" + Title;
        public bool Viable => Feasible && !Blocked && Gate == null && Prereqs.All(p => p.Met || p.Kind == "safetySave");
    }
}
