using System.Collections.Generic;

// Senses response types; pure like the other contracts.
namespace ClaudeCity.Geist.Contracts
{
    /// <summary>A place a trip starts or ends: a district, an outside connection or (outside any district) a 1 km grid cell.</summary>
    public sealed class Place
    {
        public string key;      // "district:Mill Island" | "outside:Highway 3" | "cell:3:-2"
        public string label;    // human readable
        public string kind;     // district | outside | cell
        public GeoPoint at;     // center of the trip ends seen (not the district centroid)
    }

    /// <summary>GET /geist/senses/routes: who drives through a junction / segment / area, from where to where.</summary>
    public sealed class RouteSurvey
    {
        public Area where;
        public List<string> segments = new List<string>();   // road segments / nodes that define "through here"
        public int vehicles;                                  // distinct vehicles seen
        public int samples;                                   // snapshots taken
        public float windowMinutes;                           // game minutes covered
        public string gameTime;
        public Dictionary<string, int> byKind = new Dictionary<string, int>();   // car, taxi, truck, transit, service.garbage ...
        public float throughShare;    // origin AND destination farther than throughRadius from the center
        public float throughRadius;
        public float localShare;      // origin or destination within throughRadius
        public int unknownEnds;       // vehicles whose origin or destination could not be read
        public List<OdPair> pairs = new List<OdPair>();        // biggest flows first
        public List<PlaceCount> origins = new List<PlaceCount>(), destinations = new List<PlaceCount>();
        public List<StuckVehicle> stuckServiceVehicles = new List<StuckVehicle>();
        public string note;
    }

    public sealed class OdPair
    {
        public Place from, to;
        public int vehicles;
        public float share;
        public bool through;
        public Dictionary<string, int> byKind = new Dictionary<string, int>();
    }

    public sealed class PlaceCount
    {
        public Place place;
        public int count;
        public float share;
        public Dictionary<string, int> byKind;   // optional
    }

    /// <summary>A service (or any) vehicle standing still on the road.</summary>
    public sealed class StuckVehicle
    {
        public string id, kind, service;     // service: garbage | deathcare | healthcare | fire | police | post | maintenance | transit
        public GeoPoint at;
        public string segment, road;         // segment id and prefab name it stands on
        public string blockedBy;             // game blocker type (Continuing = jam, Signal = red light, ...)
        public float stoppedMinutes;         // game minutes standing (0 when first seen)
        public string target;                // where it wants to go (entity id)
    }

    /// <summary>GET /geist/senses/services: backlog and response time per city service.</summary>
    public sealed class ServiceSenses
    {
        public string gameTime;
        public float trackedMinutes;          // game minutes the response tracker has been watching
        public List<ServiceState> services = new List<ServiceState>();
    }

    public sealed class ServiceState
    {
        public string service;                // garbage | deathcare | healthcare | fire | police | post
        public int backlog;                   // requests / cases waiting right now (metric service.backlog.<service>)
        public int waitingNotDispatched;      // of those: no vehicle assigned yet
        public int failingRequests;           // requests the dispatcher already failed to serve (unreachable / no vehicle)
        public float? responseMinutes;        // mean request-to-done game minutes over the window (metric service.responseMinutes.<service>)
        public float? oldestWaitMinutes;      // longest a request still open has waited (only requests the tracker saw appear)
        public int responseSamples;
        public int vehiclesActive, vehiclesStuck;
        public List<StuckVehicle> stuck = new List<StuckVehicle>();
        public List<PlaceCount> backlogHotspots = new List<PlaceCount>();   // where the waiting cases are
        public Dictionary<string, float> extra = new Dictionary<string, float>();   // e.g. garbageUnits, deadWaiting, buildingsOnFire
    }

    /// <summary>GET /geist/senses/pathfail: trips the pathfinder could not route.</summary>
    public sealed class PathFailureSenses
    {
        public string gameTime;
        public float windowMinutes;
        public float failuresPerHour;         // metric pathfind.failures
        public int queries, failures;         // in the window
        public List<PathFailGroup> bySource = new List<PathFailGroup>();
        public List<PlaceCount> hotspots = new List<PlaceCount>();        // where failing citizens / vehicles / requests are
        public Dictionary<string, int> failedNow = new Dictionary<string, int>();   // entities flagged failed right now, by kind
        public Dictionary<string, int> serviceRequestsFailing = new Dictionary<string, int>();
        public Dictionary<string, int> residentsRemoved = new Dictionary<string, int>();   // game counters since load (NoPathToHome ...)
    }

    public sealed class PathFailGroup
    {
        public string system;                 // the game system that asked (who travels), e.g. TripNeededSystem
        public string origin, destination;    // pathfinder target types
        public int queries, failures;
        public float failShare;
    }

    /// <summary>GET /geist/senses/flow: traffic per segment over the day.</summary>
    public sealed class FlowSenses
    {
        public string gameTime;
        public int hourNow;
        public List<int> comparableHours;     // hours whose traffic is like now (same game-bucket weight), for the lab's baseline
        public int sampledHours;              // hours the own sampler has data for
        public List<SegmentFlow> segments = new List<SegmentFlow>();
    }

    public sealed class SegmentFlow
    {
        public string id, road;
        public GeoPoint at;
        public float length;
        /// <summary>The game's own per-segment traffic memory: 4 day buckets centred on 0, 6, 12, 18 h.</summary>
        public List<FlowBucket> buckets = new List<FlowBucket>();
        /// <summary>Own sampler: vehicles on the segment at each game hour 0..23 (null = not sampled yet), latest day.</summary>
        public List<int?> hourlyVehicles, hourlyStopped;
    }

    public sealed class FlowBucket
    {
        public int hour;          // 0, 6, 12, 18
        public float speed;       // 0..1 share of free-flow speed (the Traffic Flow info view)
        public float volume;      // the game's traffic volume figure
    }

    /// <summary>GET /geist/senses/fields: land value, noise and pollution at a point or over an area.</summary>
    public sealed class FieldSenses
    {
        public Area where;
        public Dictionary<string, FieldStat> fields = new Dictionary<string, FieldStat>();   // landValue, noise, air, ground, groundwater
    }

    public sealed class FieldStat
    {
        public float value;        // at the point / area mean
        public float max, p90;
        public GeoPoint worstAt;   // highest value (lowest for landValue)
        public int samples;
    }
}
