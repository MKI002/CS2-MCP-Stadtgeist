using System.Collections.Generic;

namespace ClaudeCity.Geist.Contracts
{
    /// <summary>GET /geist/capabilities: what this game install can do. the senses detect, the adapters add their states.</summary>
    public sealed class Capabilities
    {
        public string gameVersion;
        public string modVersion, logicVersion;
        public int logicCopiesLoaded;
        public List<ModInfo> mods = new List<ModInfo>();
        public List<DlcInfo> dlc = new List<DlcInfo>();
        public Dictionary<string, bool> features = new Dictionary<string, bool>();   // "traffic.laneConnections": true ...
        public bool? stub;
    }

    public sealed class ModInfo
    {
        public string id, name, version;
        public bool enabled;
        public AdapterStatus adapter;  // null = no adapter (unknown mods are only listed)
    }

    public sealed class AdapterStatus
    {
        public string name;
        public string state;           // active | disabled | failed | untested-version
        public List<string> testedVersions = new List<string>();
        public string reason;          // why not active
        public List<string> features = new List<string>();   // feature keys it provides
    }

    public sealed class DlcInfo
    {
        public string id, name;
        public bool owned;
    }
}
