using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Newtonsoft.Json.Linq;
using Unity.Mathematics;

namespace ClaudeCity.Actions
{
    public static class Args
    {
        /// <summary>Parse [{x,z},...] or [[x,z],...] into ground points.</summary>
        public static List<float3> Points(ApiRequest r, string key = "points", int min = 1)
        {
            var tok = r.Token(key);
            if (tok is JValue v && v.Type == JTokenType.String) tok = JToken.Parse((string)v);
            var list = new List<float3>();
            if (tok is JArray arr)
                foreach (var it in arr)
                {
                    float x, z;
                    if (it is JArray a) { x = (float)a[0]; z = (float)a[a.Count > 2 ? 2 : 1]; }
                    else { x = (float)it["x"]; z = (float)it["z"]; }
                    list.Add(G.Ground(x, z));
                }
            if (list.Count < min) throw new ApiException(400, $"'{key}' needs at least {min} points like [{{\"x\":-1200,\"z\":800}}, ...]");
            return list;
        }

        /// <summary>Parse {x,z} (or [x,z]) into a ground point.</summary>
        public static float3 Point(ApiRequest r, string key)
        {
            var t = r.Token(key) ?? throw new ApiException(400, $"missing required argument '{key}' like {{\"x\":-1200,\"z\":800}}");
            if (t is JValue v && v.Type == JTokenType.String) t = JToken.Parse((string)v);
            return t is JArray a ? G.Ground((float)a[0], (float)a[a.Count > 2 ? 2 : 1]) : G.Ground((float)t["x"], (float)t["z"]);
        }

        public static float3 Center(IList<float3> pts) { var c = pts.Aggregate(float3.zero, (a, b) => a + b) / pts.Count; return c; }
        public static float Radius(IList<float3> pts) { var c = Center(pts); return pts.Max(p => math.distance(p.xz, c.xz)); }
    }
}
