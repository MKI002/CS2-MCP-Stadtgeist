using System;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using Game.City;
using Game.Notifications;
using Game.Prefabs;
using Game.Simulation;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Query
{
    public sealed class CityApi
    {
        [Api("GET /city", "City overview: name, population (+ moving in), happiness, health, money, income/expenses per month, XP & milestone, date/time, simulation speed, unemployment.")]
        object Overview(ApiRequest r)
        {
            G.RequireCity();
            var em = G.EM; var cs = G.Sys<CitySystem>();
            var pop = em.HasComponent<Population>(cs.City) ? em.GetComponentData<Population>(cs.City) : default;
            var budget = G.Sys<CityServiceBudgetSystem>();
            var ms = G.Sys<MilestoneSystem>();
            var sim = G.Sys<SimulationSystem>();
            var time = G.Sys<TimeSystem>();
            var hh = G.Sys<CountHouseholdDataSystem>();
            return new
            {
                name = G.Sys<CityConfigurationSystem>().cityName,
                signaturesToPlace = Core.AutoPilot.SignaturesToPlace(),
                population = pop.m_Population, movingIn = pop.m_PopulationWithMoveIn - pop.m_Population,
                happiness = pop.m_AverageHappiness, health = pop.m_AverageHealth,
                money = cs.moneyAmount, incomePerMonth = budget.GetTotalIncome(), expensesPerMonth = -budget.GetTotalExpenses(), balancePerMonth = budget.GetBalance(),
                unemploymentPercent = Math.Round(hh.UnemploymentRate, 1),
                xp = cs.XP, milestone = Progression.CurrentMilestoneName(), nextMilestoneXP = ms.nextRequiredXP,
                date = time.GetCurrentDateTime().ToString("yyyy-MM-dd HH:mm"),
                simulationSpeed = sim.selectedSpeed, paused = sim.selectedSpeed == 0,
            };
        }

        [Api("GET /city/budget", "Monthly income and expenses by source, balance, money, loan.")]
        object Budget(ApiRequest r)
        {
            G.RequireCity();
            var b = G.Sys<CityServiceBudgetSystem>(); var loan = G.Sys<LoanSystem>();
            var inc = Enumerable.Range(0, (int)IncomeSource.Count).ToDictionary(i => ((IncomeSource)i).ToString(), i => b.GetIncome((IncomeSource)i));
            var exp = Enumerable.Range(0, (int)ExpenseSource.Count).ToDictionary(i => ((ExpenseSource)i).ToString(), i => -b.GetExpense((ExpenseSource)i));
            return new
            {
                money = G.Sys<CitySystem>().moneyAmount, totalIncome = b.GetTotalIncome(), totalExpenses = -b.GetTotalExpenses(), balance = b.GetBalance(),
                income = inc.Where(k => k.Value != 0).ToDictionary(k => k.Key, k => k.Value), expenses = exp.Where(k => k.Value != 0).ToDictionary(k => k.Key, k => k.Value),
                loan = new { amount = loan.CurrentLoan.m_Amount, dailyPayment = loan.CurrentLoan.m_DailyPayment, creditworthiness = loan.Creditworthiness },
            };
        }

        [Api("GET /city/demand", "Zone demand (-100..100 like the UI bars) for residential low/medium/high, commercial, industrial, office, plus the top factors explaining each (positive pushes demand up).")]
        object Demand(ApiRequest r)
        {
            G.RequireCity();
            var res = G.Sys<ResidentialDemandSystem>(); var com = G.Sys<CommercialDemandSystem>(); var ind = G.Sys<IndustrialDemandSystem>();
            object F(NativeArray<int> a, Unity.Jobs.JobHandle d)
            {
                d.Complete();
                var l = new List<(string, int)>();
                for (int i = 0; i < a.Length; i++) if (a[i] != 0) l.Add((((DemandFactor)i).ToString(), a[i]));
                return l.OrderByDescending(x => math.abs(x.Item2)).Take(6).ToDictionary(x => x.Item1, x => x.Item2);
            }
            var bd = res.buildingDemand;
            return new
            {
                residential = new
                {
                    low = bd.x, medium = bd.y, high = bd.z, householdDemand = res.householdDemand,
                    lowFactors = F(res.GetLowDensityDemandFactors(out var d1), d1), mediumFactors = F(res.GetMediumDensityDemandFactors(out var d2), d2), highFactors = F(res.GetHighDensityDemandFactors(out var d3), d3),
                },
                commercial = new { demand = com.buildingDemand, factors = F(com.GetDemandFactors(out var d4), d4) },
                industrial = new { demand = math.max(ind.industrialBuildingDemand, ind.storageBuildingDemand), factors = F(ind.GetIndustrialDemandFactors(out var d5), d5) },
                office = new { demand = ind.officeBuildingDemand, factors = F(ind.GetOfficeDemandFactors(out var d6), d6) },
                note = "values like the game's demand bars; factors use the game's internal scale",
            };
        }

        [Api("GET /city/happiness", "City-wide happiness factors exactly like the game's Happiness panel (negative = problem to fix): telecom, crime, pollution, healthcare, education, mail, leisure, taxes, traffic, homelessness, unemployment...")]
        object Happiness(ApiRequest r)
        {
            G.RequireCity();
            var em = G.EM; var hs = G.Sys<CitizenHappinessSystem>();
            var q = em.CreateEntityQuery(ComponentType.ReadOnly<HappinessFactorParameterData>());
            if (q.IsEmptyIgnoreFilter) throw new ApiException(503, "happiness parameters not available yet");
            var pe = q.GetSingletonEntity();
            var buf = em.GetBuffer<HappinessFactorParameterData>(pe, true);
            var locked = hs.GetComponentLookup<Locked>(true);
            var list = new List<(string, int)>();
            for (int i = 0; i < 26; i++)
            {
                float3 v = hs.GetHappinessFactor((CitizenHappinessSystem.HappinessFactor)i, buf, ref locked);
                int x = (int)math.round(v.x);
                if (x != 0) list.Add((((CitizenHappinessSystem.HappinessFactor)i).ToString(), x));
            }
            var pop = em.GetComponentData<Population>(G.Sys<CitySystem>().City);
            return new { averageHappiness = pop.m_AverageHappiness, factors = list.OrderBy(x => x.Item2).ToDictionary(x => x.Item1, x => x.Item2) };
        }

        [Api("GET /city/labor", "Workers, jobs (total/free by education), unemployment, homelessness, age structure, free homes by density.")]
        object Labor(ApiRequest r)
        {
            G.RequireCity();
            var hh = G.Sys<CountHouseholdDataSystem>(); var wp = G.Sys<CountWorkplacesSystem>();
            var tot = wp.GetTotalWorkplaces(); var free = wp.GetFreeWorkplaces();
            object W(Game.Companies.Workplaces w) => new { total = w.TotalCount, uneducated = w.m_Uneducated, poorlyEducated = w.m_PoorlyEducated, educated = w.m_Educated, wellEducated = w.m_WellEducated, highlyEducated = w.m_HighlyEducated };
            return new
            {
                unemploymentPercent = Math.Round(hh.UnemploymentRate, 1), workers = hh.CityWorkerCount, workable = hh.WorkableCitizenCount, homeless = hh.HomelessCitizenCount,
                jobs = W(tot), freeJobs = W(free),
                ages = new { children = hh.ChildrenCount, teens = hh.TeenCount, adults = hh.AdultCount, seniors = hh.SeniorCount },
            };
        }

        [Api("GET /city/services", "Utility balance: electricity production vs consumption, water and sewage capacity vs use, plus key statistics (garbage, crime, healthcare...).")]
        object Services(ApiRequest r)
        {
            G.RequireCity();
            var el = G.Sys<ElectricityStatisticsSystem>(); var wa = G.Sys<WaterStatisticsSystem>();
            return new
            {
                electricity = new { production = el.production, consumption = el.consumption, fulfilled = el.fulfilledConsumption, battery = el.batteryCharge, batteryCapacity = el.batteryCapacity, ok = el.fulfilledConsumption >= el.consumption, imported = math.max(0, el.fulfilledConsumption - el.production) },
                water = new { capacity = wa.freshCapacity, consumption = wa.freshConsumption, fulfilled = wa.fulfilledFreshConsumption, ok = wa.fulfilledFreshConsumption >= wa.freshConsumption },
                sewage = new { capacity = wa.sewageCapacity, consumption = wa.sewageConsumption, fulfilled = wa.fulfilledSewageConsumption, ok = wa.fulfilledSewageConsumption >= wa.sewageConsumption },
            };
        }

        [Api("GET /city/statistics", "Current value of any city statistic (Population, Money, Income, Expense, HouseholdCount, Unemployed, CrimeRate, TouristCount, Wellbeing, Health, EducationCount, CitizensMovedIn, ...). Unknown type lists all.", Args = "type; param")]
        object Statistic(ApiRequest r)
        {
            G.RequireCity();
            var s = G.Sys<CityStatisticsSystem>();
            var name = r.Str("type");
            if (name == null || !Enum.TryParse<StatisticType>(name, true, out var t))
                return new { types = Enum.GetNames(typeof(StatisticType)) };
            return new { type = t.ToString(), value = s.GetStatisticValueLong(t, r.Int("param")) };
        }

        [Api("GET /city/notifications", "Problems the game shows as icons over buildings/roads (no power, no water, garbage piling up, traffic bottleneck, abandoned, fire...). Counts per type plus the top items with location.", Args = "limit (default 40); type (filter substring)")]
        object Notifications(ApiRequest r)
        {
            G.RequireCity();
            var em = G.EM;
            var q = em.CreateEntityQuery(new EntityQueryDesc { All = new[] { ComponentType.ReadOnly<Icon>(), ComponentType.ReadOnly<PrefabRef>() }, None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Game.Common.Deleted>() } });
            var counts = new Dictionary<string, int>(); var items = new List<(int prio, object o)>();
            string filter = r.Str("type");
            using (var arr = q.ToEntityArray(Allocator.Temp))
                foreach (var e in arr)
                {
                    var icon = em.GetComponentData<Icon>(e);
                    if (icon.m_ClusterLayer == IconClusterLayer.Marker) continue;
                    string name = G.NameOfPrefabOf(e) ?? "?";
                    if (filter != null && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    counts[name] = counts.TryGetValue(name, out var n) ? n + 1 : 1;
                    var owner = em.HasComponent<Game.Common.Owner>(e) ? em.GetComponentData<Game.Common.Owner>(e).m_Owner : Entity.Null;
                    items.Add(((int)icon.m_Priority, new { type = name, priority = icon.m_Priority.ToString(), at = icon.m_Location, target = Ids.Of(owner), targetPrefab = G.NameOfPrefabOf(owner) }));
                }
            return new { total = items.Count, counts = counts.OrderByDescending(k => k.Value).ToDictionary(k => k.Key, k => k.Value), items = items.OrderByDescending(i => i.prio).Take(r.Int("limit", 40)).Select(i => i.o).ToList() };
        }
    }
}
