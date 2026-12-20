using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace ClaudeCity.Core
{
    /// <summary>Yield instructions for action coroutines (time is unscaled real time, works while the sim is paused).</summary>
    public abstract class Wait { public abstract bool Done(); }
    public sealed class WaitFrames : Wait
    {
        int m_Left; public WaitFrames(int n) { m_Left = n; }
        public override bool Done() => m_Left-- <= 0;
    }
    public sealed class WaitSeconds : Wait
    {
        readonly float m_Until; public WaitSeconds(float s) { m_Until = Time.realtimeSinceStartup + Mathf.Max(0, s * Pacing.TimeScale); }
        public override bool Done() => Time.realtimeSinceStartup >= m_Until;
    }
    public sealed class WaitUntil : Wait
    {
        readonly Func<bool> m_Cond; readonly float m_Deadline; public bool TimedOut;
        public WaitUntil(Func<bool> cond, float timeoutSeconds = 10) { m_Cond = cond; m_Deadline = Time.realtimeSinceStartup + timeoutSeconds; }
        public override bool Done() { if (m_Cond()) return true; if (Time.realtimeSinceStartup > m_Deadline) { TimedOut = true; return true; } return false; }
    }

    /// <summary>Global pacing: how "human/cinematic" actions look. 1 = showcase speed, 0.25 = brisk, 0 = instant-ish.</summary>
    public static class Pacing
    {
        public static float TimeScale = 1f;
    }

    public sealed class JobContext
    {
        public object Result;
        public bool AllowDemolish;   // building over existing buildings is only allowed when explicitly requested
        public readonly List<string> Log = new List<string>();
        public void Note(string s) { Log.Add(s); Mod.Log.Info("[job] " + s); }
    }

    sealed class Job
    {
        public ApiRequest Request; public JobContext Ctx = new JobContext();
        readonly Stack<IEnumerator> m_Stack = new Stack<IEnumerator>();
        Wait m_Wait;
        public bool Exclusive;
        public Job(ApiRequest r, IEnumerator e, bool exclusive) { Request = r; m_Stack.Push(e); Exclusive = exclusive; }

        /// <summary>Advance one frame. Returns true when finished (Request completed).</summary>
        public bool Step()
        {
            try
            {
                int guard = 0;
                while (true)
                {
                    if (m_Wait != null) { if (!m_Wait.Done()) return false; m_Wait = null; }
                    if (m_Stack.Count == 0) { Request.Complete(ApiResponse.Ok(Ctx.Result ?? new { ok = true, log = Ctx.Log })); return true; }
                    var top = m_Stack.Peek();
                    if (!top.MoveNext()) { m_Stack.Pop(); continue; }
                    var cur = top.Current;
                    if (cur is Wait w) { m_Wait = w; continue; }
                    if (cur is IEnumerator nested) { m_Stack.Push(nested); continue; }
                    if (cur == null) return false;                  // yield return null => next frame
                    Ctx.Result = cur;                               // any other value = result, keep going
                    if (++guard > 10000) return false;
                }
            }
            catch (ApiException e) { Request.Complete(ApiResponse.Fail(e.Status, e.Message, e.Details ?? (Ctx.Log.Count > 0 ? Ctx.Log : null))); return true; }
            catch (Exception e)
            {
                Mod.Log.Warn($"job {Request.Path} failed: {e}");
                Request.Complete(ApiResponse.Fail(500, $"{e.GetType().Name}: {e.Message}", Ctx.Log.Count > 0 ? Ctx.Log : null));
                return true;
            }
        }
    }
}
