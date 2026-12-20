using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Geist.Contracts;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist
{
    /// <summary>
    /// The events behind GET /geist/events. Any Geist part raises into EventBus.Shared (the board: issue.*, bound.violated,
    /// pathfind.spike; the lab: experiment.done; plan/journal: plan.revise ...). seq starts at 1 per Logic load, as the contract says.
    /// </summary>
    public sealed class EventBus
    {
        public static readonly EventBus Shared = new EventBus();
        public const int Max = 500;
        readonly List<GeistEvent> m_Events = new List<GeistEvent>();
        readonly object m_Lock = new object();
        int m_Seq;
        /// <summary>Game time for new events ("yyyy-MM-dd HH:mm"); the game side sets it, tests leave it null.</summary>
        public Func<string> GameTime = () => null;

        public int Seq { get { lock (m_Lock) return m_Seq; } }

        public GeistEvent Raise(string type, string text, string issueId = null, float? value = null, JObject data = null, string experimentId = null, string gameTime = null)
        {
            var e = new GeistEvent { type = type, text = text, issueId = issueId, value = value, data = data, experimentId = experimentId, time = DateTime.Now.ToString("s"), gameTime = gameTime ?? GameTime() };
            lock (m_Lock)
            {
                e.seq = ++m_Seq; m_Events.Add(e);
                if (m_Events.Count > Max) m_Events.RemoveAt(0);
            }
            return e;
        }

        public EventBatch Since(int since)
        {
            lock (m_Lock) return new EventBatch { seq = m_Seq, events = m_Events.Where(e => e.seq > since).ToList() };
        }
    }
}
