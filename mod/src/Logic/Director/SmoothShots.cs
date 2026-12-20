using System.Collections.Generic;
using ClaudeCity.Core;
using Unity.Mathematics;

namespace ClaudeCity.Director
{
    /// <summary>Soft start and stop, constant speed in between (trapezoid speed profile): no jerk when a move begins or ends.</summary>
    public static class SmoothEase
    {
        public static float Trapezoid(float t, float ramp = 0.18f)
        {
            t = math.saturate(t); float a = math.clamp(ramp, 0.01f, 0.5f), v = 1f / (1f - a);   // peak speed so the area is 1
            if (t < a) return 0.5f * v * t * t / a;
            if (t > 1 - a) { float u = 1 - t; return 1 - 0.5f * v * u * u / a; }
            return 0.5f * v * a + v * (t - a);
        }
    }

    /// <summary>Orbit at constant angular speed with eased start/stop.</summary>
    public sealed class SmoothOrbitShot : Shot
    {
        readonly float3 m_Center; readonly float m_Radius, m_Height, m_Yaw0, m_Degrees;
        public SmoothOrbitShot(float3 c, float radius, float height, float yaw0, float degrees, float duration)
        { m_Center = c; m_Radius = radius; m_Height = height; m_Yaw0 = yaw0; m_Degrees = degrees; Duration = duration; Kind = "orbit"; }
        public override float Ease(float t) => SmoothEase.Trapezoid(t);
        public override void Eval(float t, out float3 pos, out float pitch, out float yaw)
        {
            float a = math.radians(m_Yaw0 + m_Degrees * t);
            pos = m_Center + new float3(-math.sin(a) * m_Radius, m_Height, -math.cos(a) * m_Radius);
            DirectorSystem.LookAngles(pos, m_Center, out pitch, out yaw);
        }
    }

    /// <summary>Move along a Catmull-Rom spline through the given points (street drive, dolly, flyover): position, side
    /// offset, height and look target all follow the curve continuously, so corners are rounded and the view never snaps.</summary>
    public sealed class SmoothPathShot : Shot
    {
        readonly List<float3> m_P = new List<float3>();   // dense samples on the spline, y = smoothed terrain
        readonly List<float> m_Cum = new List<float>();
        readonly float m_Height, m_Side, m_LookAhead, m_LookHeight; readonly float3? m_LookAt; readonly float m_Len;

        public SmoothPathShot(IList<float3> pts, float height, float side, float lookAhead, float duration, string kind, float lookHeight = -1, float3? lookAt = null)
        {
            m_Height = height; m_Side = side; m_LookAhead = lookAhead; m_LookAt = lookAt; Duration = duration; Kind = kind;
            m_LookHeight = lookHeight < 0 ? height * 0.6f : lookHeight;
            int n = pts.Count;
            for (int i = 0; i < n - 1; i++)
            {
                float3 p0 = pts[math.max(0, i - 1)], p1 = pts[i], p2 = pts[i + 1], p3 = pts[math.min(n - 1, i + 2)];
                int steps = math.max(2, (int)(math.distance(p1.xz, p2.xz) / 2f));
                for (int k = 0; k < steps; k++) m_P.Add(CatmullRom(p0, p1, p2, p3, k / (float)steps));
            }
            m_P.Add(pts[n - 1]);
            for (int i = 0; i < m_P.Count; i++) { var p = m_P[i]; p.y = G.TerrainHeight(p.x, p.z); m_P[i] = p; }
            // heights: wide moving average (~40 m) so the camera glides over bumps
            var ys = new float[m_P.Count]; for (int i = 0; i < ys.Length; i++) ys[i] = m_P[i].y;
            for (int i = 0; i < m_P.Count; i++) { float s = 0; int c = 0; for (int j = math.max(0, i - 10); j <= math.min(ys.Length - 1, i + 10); j++) { s += ys[j]; c++; } var p = m_P[i]; p.y = s / c; m_P[i] = p; }
            m_Cum.Add(0);
            for (int i = 1; i < m_P.Count; i++) m_Cum.Add(m_Cum[i - 1] + math.distance(m_P[i].xz, m_P[i - 1].xz));
            m_Len = math.max(1, m_Cum[m_Cum.Count - 1]);
        }

        static float3 CatmullRom(float3 p0, float3 p1, float3 p2, float3 p3, float t)
        {
            float t2 = t * t, t3 = t2 * t;
            return 0.5f * (2 * p1 + (p2 - p0) * t + (2 * p0 - 5 * p1 + 4 * p2 - p3) * t2 + (3 * p1 - p0 - 3 * p2 + p3) * t3);
        }

        public float Length => m_Len;
        public override float Ease(float t) => SmoothEase.Trapezoid(t);

        float3 At(float d)
        {
            if (d <= 0) return m_P[0] + (m_P.Count > 1 ? math.normalizesafe(m_P[0] - m_P[1]) * -d : default);
            if (d >= m_Len) { int l = m_P.Count - 1; return m_P[l] + (l > 0 ? math.normalizesafe(m_P[l] - m_P[l - 1]) * (d - m_Len) : default); }
            int lo = 0, hi = m_Cum.Count - 1;
            while (hi - lo > 1) { int mid = (lo + hi) / 2; if (m_Cum[mid] < d) lo = mid; else hi = mid; }
            return math.lerp(m_P[lo], m_P[hi], (d - m_Cum[lo]) / math.max(0.001f, m_Cum[hi] - m_Cum[lo]));
        }

        /// <summary>Heading from a 24 m wide chord, not one sample step: turns are spread out instead of jumping.</summary>
        float3 Dir(float d)
        {
            var v = At(d + 12) - At(d - 12); v.y = 0;
            return math.normalizesafe(v, new float3(0, 0, 1));
        }

        public override void Eval(float t, out float3 pos, out float pitch, out float yaw)
        {
            float d = t * m_Len;
            var dir = Dir(d); var right = new float3(dir.z, 0, -dir.x);
            pos = At(d) + right * m_Side + new float3(0, m_Height, 0);
            float3 look;
            if (m_LookAt.HasValue) look = m_LookAt.Value;
            else { float da = d + m_LookAhead; var dirA = Dir(da); look = At(da) + new float3(dirA.z, 0, -dirA.x) * (m_Side * 0.5f) + new float3(0, m_LookHeight, 0); }
            DirectorSystem.LookAngles(pos, look, out pitch, out yaw);
        }
    }
}
