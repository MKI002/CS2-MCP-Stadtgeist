using System;
using System.Collections.Generic;

namespace ClaudeCity.Geist.Plan
{
    [Flags]
    public enum CellFlag : ushort
    {
        None = 0, Owned = 1, Buyable = 2, Built = 4, Road = 8,
        Fertile = 16, Forest = 32, Ore = 64, Oil = 128,
        Highway = 256, Rail = 512, Edge = 1024,   // Edge: outside the playable area (never buyable)
    }

    /// <summary>An existing net line (highway / rail) as a polyline, so the plan builds on it instead of beside it.</summary>
    public sealed class NetLine { public string kind; public List<P2> points = new List<P2>(); }

    /// <summary>A link to the outside world at the map edge: road (highway=true for a motorway), train, ship, air.</summary>
    public sealed class OutsideLink { public string kind; public bool highway; public P2 at; }

    /// <summary>
    /// Everything the master planner needs about a map, as plain data. Built in-game by MapSampler,
    /// offline from fixtures (JSON) or synthetic maps in the tests.
    /// </summary>
    public sealed class MapInput
    {
        public string city;
        public P2 min;            // world position of cell (0,0)'s lower corner
        public double cell = 128;
        public int w, h;
        public float[] height;    // terrain height per cell (m)
        public float[] water;     // water depth per cell (m)
        public CellFlag[] flags;
        public P2 wind;           // prevailing wind (direction the air moves TO, length = strength)
        public int population;
        public List<OutsideLink> links = new List<OutsideLink>();
        public List<NetLine> nets = new List<NetLine>();

        public int Index(int i, int j) => j * w + i;
        public P2 Center(int i, int j) => new P2(min.x + (i + 0.5) * cell, min.z + (j + 0.5) * cell);
        public bool Cell(P2 p, out int i, out int j)
        {
            i = (int)Math.Floor((p.x - min.x) / cell); j = (int)Math.Floor((p.z - min.z) / cell);
            return i >= 0 && j >= 0 && i < w && j < h;
        }
        public bool Has(int k, CellFlag f) => (flags[k] & f) != 0;

        public static MapInput Blank(int w, int h, double cell = 128)
        {
            var m = new MapInput { w = w, h = h, cell = cell, min = new P2(-w * cell / 2, -h * cell / 2) };
            m.height = new float[w * h]; m.water = new float[w * h]; m.flags = new CellFlag[w * h];
            for (int k = 0; k < m.flags.Length; k++) m.flags[k] = CellFlag.Buyable;
            return m;
        }
    }
}
