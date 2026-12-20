using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Unity.Mathematics;

namespace ClaudeCity.Director
{
    public sealed class OrbitShot : Shot
    {
        public float3 Center; public float Radius, Height, Yaw0, Degrees;
        public OrbitShot(float3 c, float radius, float height, float yaw0, float degrees, float duration)
        { Center = c; Radius = radius; Height = height; Yaw0 = yaw0; Degrees = degrees; Duration = duration; Kind = "orbit"; }
        public override float Ease(float t) => math.saturate(t);   // constant angular speed looks best for orbits
        public override void Eval(float t, out float3 pos, out float pitch, out float yaw)
        {
            float a = math.radians(Yaw0 + Degrees * t);
            pos = Center + new float3(-math.sin(a) * Radius, Height, -math.cos(a) * Radius);
            DirectorSystem.LookAngles(pos, Center, out pitch, out yaw);
        }
    }

    public sealed class CraneShot : Shot
    {
        public float3 Center; public float Radius0, Radius1, H0, H1, Yaw;
        public CraneShot(float3 c, float r0, float r1, float h0, float h1, float yaw, float duration)
        { Center = c; Radius0 = r0; Radius1 = r1; H0 = h0; H1 = h1; Yaw = yaw; Duration = duration; Kind = "crane"; }
        public override void Eval(float t, out float3 pos, out float pitch, out float yaw)
        {
            float a = math.radians(Yaw + 15f * t);
            float r = math.lerp(Radius0, Radius1, t);
            pos = Center + new float3(-math.sin(a) * r, math.lerp(H0, H1, t), -math.cos(a) * r);
            DirectorSystem.LookAngles(pos, Center, out pitch, out yaw);
        }
    }

    public sealed class StaticShot : Shot
    {
        public float3 Pos, Target;
        public StaticShot(float3 pos, float3 target, float duration) { Pos = pos; Target = target; Duration = duration; Kind = "static"; }
        public override void Eval(float t, out float3 pos, out float pitch, out float yaw) { pos = Pos; DirectorSystem.LookAngles(Pos, Target, out pitch, out yaw); }
    }

    /// <summary>
    /// Move along a polyline (street drive, dolly beside a new road, flyover).
    /// Heights are above the terrain at each point; the camera looks ahead along the path or at a fixed target.
    /// </summary>
    public sealed class PathShot : Shot
    {
        readonly List<float3> m_Pts = new List<float3>(); readonly List<float> m_Cum = new List<float>();
        public float Height, Side, LookAhead, LookHeight; public float3? LookAt; float m_Len;
        public PathShot(IList<float3> pts, float height, float side, float lookAhead, float duration, float3? lookAt = null, string kind = "dolly", float lookHeight = -1)
        {
            Height = height; Side = side; LookAhead = lookAhead; LookAt = lookAt; Duration = duration; Kind = kind;
            LookHeight = lookHeight < 0 ? height * 0.6f : lookHeight;
            // resample to ~10 m steps with terrain height for smooth ground-following
            for (int i = 0; i < pts.Count - 1; i++)
            {
                float3 a = pts[i], b = pts[i + 1]; float l = math.distance(a.xz, b.xz); int n = math.max(1, (int)(l / 10f));
                for (int k = 0; k < n; k++) { var p = math.lerp(a, b, k / (float)n); p.y = G.TerrainHeight(p.x, p.z); m_Pts.Add(p); }
            }
            var last = pts[pts.Count - 1]; last.y = G.TerrainHeight(last.x, last.z); m_Pts.Add(last);
            m_Cum.Add(0);
            for (int i = 1; i < m_Pts.Count; i++) m_Cum.Add(m_Cum[i - 1] + math.distance(m_Pts[i].xz, m_Pts[i - 1].xz));
            m_Len = math.max(1, m_Cum[m_Cum.Count - 1]);
            // smooth heights (moving average) so bumps don't shake the camera
            var ys = m_Pts.Select(p => p.y).ToArray();
            for (int i = 0; i < m_Pts.Count; i++) { float s = 0; int c = 0; for (int j = math.max(0, i - 3); j <= math.min(m_Pts.Count - 1, i + 3); j++) { s += ys[j]; c++; } var p = m_Pts[i]; p.y = s / c; m_Pts[i] = p; }
        }
        public float Length => m_Len;
        float3 At(float d, out float3 dir)
        {
            d = math.clamp(d, 0, m_Len);
            int i = 1; while (i < m_Cum.Count - 1 && m_Cum[i] < d) i++;
            float seg = math.max(0.001f, m_Cum[i] - m_Cum[i - 1]);
            dir = math.normalizesafe(m_Pts[i] - m_Pts[i - 1], new float3(0, 0, 1)); dir.y = 0; dir = math.normalizesafe(dir, new float3(0, 0, 1));
            return math.lerp(m_Pts[i - 1], m_Pts[i], (d - m_Cum[i - 1]) / seg);
        }
        public override void Eval(float t, out float3 pos, out float pitch, out float yaw)
        {
            float d = t * m_Len;
            var p = At(d, out var dir);
            float3 right = new float3(dir.z, 0, -dir.x);
            pos = p + right * Side + new float3(0, Height, 0);
            float3 look;
            if (LookAt.HasValue) look = LookAt.Value;
            else { var q = At(d + LookAhead, out _); look = q + right * (Side * 0.5f) + new float3(0, LookHeight, 0); }
            DirectorSystem.LookAngles(pos, look, out pitch, out yaw);
        }
    }

    public static class ShotFactory
    {
        static float Yaw(float3 from, float3 to) => math.degrees(math.atan2(to.x - from.x, to.z - from.z));

        /// <summary>Pick a good cinematic shot for something Claude just built.</summary>
        public static Shot ForBuild(string kind, IList<float3> points, float radius)
        {
            float3 c = points.Aggregate(float3.zero, (a, b) => a + b) / points.Count;
            c.y = G.TerrainHeight(c.x, c.z);
            float len = 0; for (int i = 1; i < points.Count; i++) len += math.distance(points[i].xz, points[i - 1].xz);
            switch (kind)
            {
                case "road":
                    if (len > 150) return new PathShot(points, height: 14, side: 22, lookAhead: 70, duration: math.clamp(len / 22f, 5f, 16f), kind: "road-dolly");
                    return new OrbitShot(c, math.max(80, len), math.max(45, len * 0.5f), Yaw(c, points[0]) + 120, 80, 6);
                case "street":
                    return new PathShot(points, height: 3.5f, side: 0, lookAhead: 40, duration: math.clamp(len / 12f, 6f, 20f), kind: "street-drive", lookHeight: 3f);
                case "building":
                    return new OrbitShot(c + new float3(0, radius * 0.3f, 0), math.max(45, radius * 2.6f), math.max(25, radius * 1.1f), 200, 110, 7);
                case "zone":
                case "district":
                    return new CraneShot(c, radius * 0.6f + 60, radius * 1.6f + 120, 12, radius * 0.9f + 120, 210, 8);
                default:
                    return new CraneShot(c, radius + 80, radius * 1.8f + 150, 40, radius + 200, 200, 7);
            }
        }
    }
}
