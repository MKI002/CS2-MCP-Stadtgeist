using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Core
{
    /// <summary>Requests started with async=true, so long actions never block an HTTP call (the cloud bridge times out at 60 s).</summary>
    public static class AsyncJobs
    {
        static readonly Dictionary<string, (ApiRequest req, DateTime started)> s_Jobs = new Dictionary<string, (ApiRequest, DateTime)>();
        static int s_Next;
        public static string Register(ApiRequest r)
        {
            lock (s_Jobs)
            {
                foreach (var old in s_Jobs.Where(kv => (DateTime.UtcNow - kv.Value.started).TotalHours > 2).Select(kv => kv.Key).ToList()) s_Jobs.Remove(old);
                var id = "j" + (++s_Next);
                s_Jobs[id] = (r, DateTime.UtcNow);
                return id;
            }
        }
        /// <summary>Wait up to waitMs for the job, then report status (and the action's result when done).</summary>
        public static object Status(string id, int waitMs)
        {
            ApiRequest r; DateTime started;
            lock (s_Jobs) { if (!s_Jobs.TryGetValue(id ?? "", out var j)) return new { status = "unknown", job = id }; r = j.req; started = j.started; }
            if (!r.IsDone && waitMs > 0) r.Wait(Math.Min(waitMs, 50000));
            if (!r.IsDone) return new { status = "running", job = id, path = r.Path, seconds = Math.Round((DateTime.UtcNow - started).TotalSeconds) };
            JToken body; try { body = JToken.Parse(r.Response.Body ?? "null"); } catch { body = r.Response.Body; }
            return new { status = r.Response.Status < 400 ? "done" : "failed", job = id, path = r.Path, httpStatus = r.Response.Status, result = body };
        }
    }
}
