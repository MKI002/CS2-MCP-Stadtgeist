using System;
using System.Linq;
using System.Text.RegularExpressions;
using ClaudeCity.Core;
using Game.City;
using Game.Common;
using Game.Events;
using Game.Simulation;
using Game.Triggers;
using Unity.Collections;
using Unity.Entities;

namespace ClaudeCity.Query
{
    /// <summary>What the player reads to understand the city: Statistics graphs, Chirper, Event journal.</summary>
    public sealed class FeedApi
    {
        static string Loc(string id) => id != null && Game.SceneFlow.GameManager.instance.localizationManager.activeDictionary.TryGetValue(id, out var v) ? v : null;
        static string Name(Entity e) => G.Alive(e) ? G.Sys<Game.UI.NameSystem>().GetRenderedLabelName(e) : null;
        // 262144 frames = one in-game day (TimeSystem.kTicksPerDay)
        static double DaysAgo(uint frame) => Math.Round((G.Sys<SimulationSystem>().frameIndex - (double)frame) / 262144.0, 2);

        [Api("GET /city/statistics/history", "History of a city statistic like the Statistics panel graph (32 samples per in-game day): e.g. Population, Money, Income, Expense, Unemployed, CrimeRate, Wellbeing, Health, TouristCount. Returns the last 'days' days, 'perDay' points per day, oldest first.",
            Args = "type; param (default 0); days (default 7); perDay (default 4, max 32)")]
        object History(ApiRequest r)
        {
            G.RequireCity();
            if (!Enum.TryParse<StatisticType>(r.Require("type"), true, out var t)) return new { error = "unknown type", types = Enum.GetNames(typeof(StatisticType)) };
            var s = G.Sys<CityStatisticsSystem>();
            s.CompleteWriters();
            var all = s.GetStatisticDataArrayLong(t, r.Int("param"));
            int perDay = Math.Max(1, Math.Min(32, r.Int("perDay", 4))), step = 32 / perDay;
            int n = Math.Min(all.Length, r.Int("days", 7) * 32);
            var pts = Enumerable.Range(0, n).Where(i => (n - 1 - i) % step == 0).Select(i => new { daysAgo = Math.Round((n - 1 - i) / 32.0, 2), value = all[all.Length - n + i] }).ToList();
            return new { type = t.ToString(), samples = all.Length, points = pts };
        }

        [Api("GET /city/chirper", "Chirper feed, newest first: what citizens and services say (complaints point at problems: no power, traffic, garbage, taxes...). topic = the chirp's prefab name (stable), text = localized message with names filled in.", Args = "limit (default 20); topic (substring filter)")]
        object Chirper(ApiRequest r)
        {
            G.RequireCity();
            var q = G.EM.CreateEntityQuery(ComponentType.ReadOnly<Chirp>(), ComponentType.ReadOnly<Game.Prefabs.PrefabRef>(), ComponentType.Exclude<Deleted>(), ComponentType.Exclude<Game.Tools.Temp>());
            var ui = G.Sys<Game.UI.InGame.ChirperUISystem>();
            string topic = r.Str("topic")?.ToLowerInvariant();
            using (var a = q.ToEntityArray(Allocator.Temp))
                return a.ToArray().Select(e => (e, c: G.EM.GetComponentData<Chirp>(e), p: G.NameOfPrefabOf(e)))
                    .Where(x => topic == null || (x.p ?? "").ToLowerInvariant().Contains(topic))
                    .OrderByDescending(x => x.c.m_CreationFrame).Take(r.Int("limit", 20))
                    .Select(x =>
                    {
                        string text = Loc(ui.GetMessageID(x.e));
                        var links = G.EM.HasBuffer<ChirpEntity>(x.e) ? G.EM.GetBuffer<ChirpEntity>(x.e).ToNativeArray(Allocator.Temp).ToArray().Select(l => l.m_Entity).ToArray() : new Entity[0];
                        if (text != null) text = Regex.Replace(text, @"\{LINK_(\d+)\}", m => { int i = int.Parse(m.Groups[1].Value) - 1; return i >= 0 && i < links.Length ? Name(links[i]) ?? "?" : m.Value; });
                        return new { topic = x.p, text, sender = Name(x.c.m_Sender), likes = x.c.m_Likes, daysAgo = DaysAgo(x.c.m_CreationFrame), links = links.Where(G.Alive).Select(Ids.Of).ToList() };
                    }).ToList();
        }

        [Api("GET /city/journal", "Event journal (the game's journal of city events: fires, disasters, crime waves, special events), newest first: what it was, when, whether it's over, and its tracked data/effects.", Args = "limit (default 20)")]
        object Journal(ApiRequest r)
        {
            G.RequireCity();
            var q = G.EM.CreateEntityQuery(ComponentType.ReadOnly<EventJournalEntry>(), ComponentType.Exclude<Deleted>());
            using (var a = q.ToEntityArray(Allocator.Temp))
                return a.ToArray().Select(e => (e, j: G.EM.GetComponentData<EventJournalEntry>(e)))
                    .OrderByDescending(x => x.j.m_StartFrame).Take(r.Int("limit", 20))
                    .Select(x => new
                    {
                        id = Ids.Of(x.e), @event = G.NameOfPrefabOf(x.j.m_Event) ?? G.NameOfPrefabOf(x.e), daysAgo = DaysAgo(x.j.m_StartFrame),
                        completed = G.EM.HasComponent<EventJournalCompleted>(x.e),
                        data = G.EM.HasBuffer<EventJournalData>(x.e) ? G.EM.GetBuffer<EventJournalData>(x.e).ToNativeArray(Allocator.Temp).ToArray().ToDictionary(d => d.m_Type.ToString(), d => d.m_Value) : null,
                        effects = G.EM.HasBuffer<EventJournalCityEffect>(x.e) ? G.EM.GetBuffer<EventJournalCityEffect>(x.e).ToNativeArray(Allocator.Temp).ToArray().ToDictionary(d => d.m_Type.ToString(), d => new { from = d.m_StartValue, to = d.m_Value }) : null,
                    }).ToList();
        }
    }
}
