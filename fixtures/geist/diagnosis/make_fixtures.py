"""Builds the problem-board fixtures (fixtures/geist/diagnosis/*.json). The real lab city states are
fixtures/grantley-labor-a|b; these frames add what one snapshot cannot show: growth over time, wandering jams and
senses data (/geist/senses/*, synthetic where marked). Each fixture = frames of recorded endpoint answers in the exact
shape the mod returns them; the board reads them unchanged. Run: python make_fixtures.py (deterministic)."""
import json, math, os, random

HERE = os.path.dirname(os.path.abspath(__file__))
rnd = random.Random(42)


def icons(kind, n, cx, cz, spread, prio="Warning", prefab="Building"):
    return [{"type": kind, "priority": prio, "at": {"x": round(cx + rnd.uniform(-spread, spread), 1), "y": 50.0, "z": round(cz + rnd.uniform(-spread, spread), 1)},
             "target": f"{rnd.randint(1000, 99999)}:1", "targetPrefab": prefab} for _ in range(n)]


def notifications(*groups):
    items = [i for g in groups for i in g]
    counts = {}
    for i in items:
        counts[i["type"]] = counts.get(i["type"], 0) + 1
    return {"total": len(items), "counts": dict(sorted(counts.items(), key=lambda kv: -kv[1])), "items": items}


def hotspot(hid, x, z, severity, volume, sr, stopped, length, kind="local", qualifies=True, remedy="controls: try lights / roundabout", tried=()):
    return {"id": hid, "kind": kind, "at": {"x": x, "z": z}, "radius": 160, "impact": round(volume * (1 - sr) * length / 1000), "qualifies": qualifies,
            "why": [f"{volume} vehicles/h through it", f"{length} m queue, {stopped} cars stopped, speed {sr:.0%} of the limit"],
            "volumePerHour": volume, "severity": severity, "chirperComplaints": 0, "vehicles": stopped * 2, "stopped": stopped, "speedRatio": sr, "lengthM": length,
            "suggestedRemedy": remedy, "alreadyTried": list(tried)}


def review(service, building, x, z, verdict, cap, need, use):
    return {"key": f"service-{verdict}:{service}:{building}", "text": f"Building ({service}) is {verdict}: capacity {cap}, area need ~{need}, in use {use}.",
            "count": 1, "where": {"x": x, "z": z}, "building": building, "service": service, "verdict": verdict, "capacity": cap, "need": need, "inUse": use,
            "proposal": "upgrade it first, then add another building nearby" if verdict == "outgrown" else "move it where more people live"}


def city(pop, happiness, money, balance, date):
    return {"name": "Grantley Labor", "population": pop, "movingIn": 1000, "happiness": happiness, "money": money, "balancePerMonth": balance, "unemploymentPercent": 0, "date": date}


def money_hist(money, per_day):
    return {"type": "Money", "samples": 64, "points": [{"daysAgo": round(d / 8, 3), "value": round(money - per_day * d / 8)} for d in range(16, -1, -1)]}


def write(name, desc, goal, frames):
    with open(os.path.join(HERE, name + ".json"), "w", encoding="utf-8") as f:
        json.dump({"description": desc, "goal": goal, "frames": frames}, f, indent=1)
        f.write("\n")


# ---------------------------------------------------------------------------------------------------------------------------
# Grantley Labor: 197 814 people, happiness 70, unemployment 27.3 %, +13.6 M/month
# ---------------------------------------------------------------------------------------------------------------------------
def grantley(happiness):
    notif = notifications(
        icons("Hearse Notification", 120, -4393, -523, 450),          # F1: west quarter, 4-5 km from the crematoria
        icons("Hearse Notification", 131, 600, -2600, 900),           # F1: rest of the city
        icons("Garbage Notification", 65, 300, -3400, 600),           # F2: the south
        icons("No Inputs", 40, 1600, -400, 350, prefab="Industrial"), # F6
        icons("Noise Pollution", 14, 1465, -1049, 120),               # F10
        icons("Traffic Bottleneck Notification", 8, -835, 24, 60, prefab="Road"),
        icons("Track Not Connected", 4, -2200, 900, 100, prefab="Track"),
        icons("Fire Notification", 3, 2400, 300, 50, prio="MajorProblem"),
    )
    srcs = {
        "/city": city(197814, happiness, 113_000_000, 13_600_000, "2028-01-10 12:00"),
        "/city/budget": {"money": 113_000_000, "totalIncome": 41_000_000, "totalExpenses": 27_400_000, "balance": 13_600_000,
                         "income": {"Residential taxes": 22_000_000, "Commercial taxes": 9_000_000}, "expenses": {"Service upkeep": 19_000_000, "Import": 3_100_000},
                         "loan": {"amount": 0, "dailyPayment": 0, "creditworthiness": 40_000_000}},
        "/city/statistics/history?type=Money": money_hist(113_000_000, 13_600_000),
        "/city/happiness": {"averageHappiness": happiness, "factors": {"Unemployment": -4, "DeathPenalty": -3, "Garbage": -2, "TrafficPenalty": -2, "NoisePollution": -1, "Healthcare": 3, "Education": 2}},
        "/city/demand": {"residential": {"low": 0, "medium": 4, "high": 9, "householdDemand": 10,
                                          "lowFactors": {"Unemployment": -40, "Taxes": -10}, "mediumFactors": {"Unemployment": -35}, "highFactors": {"Unemployment": -30, "BuildingDemand": 20}},
                         "commercial": {"demand": 20, "factors": {"LocalDemand": 30}}, "industrial": {"demand": 45, "factors": {"LocalInputs": -20}}, "office": {"demand": 30, "factors": {}}},
        "/city/labor": {"unemploymentPercent": 27.3, "workers": 52342, "workable": 72036, "homeless": 120,
                        "jobs": {"total": 52354, "uneducated": 9000, "poorlyEducated": 15000, "educated": 16000, "wellEducated": 9000, "highlyEducated": 3354},
                        "freeJobs": {"total": 12, "uneducated": 3, "poorlyEducated": 4, "educated": 3, "wellEducated": 1, "highlyEducated": 1},
                        "ages": {"children": 30000, "teens": 20000, "adults": 120000, "seniors": 27814}},
        "/city/services": {"electricity": {"production": 900000, "consumption": 820000, "fulfilled": 820000, "ok": True, "imported": 0},
                           "water": {"capacity": 1500000, "consumption": 1200000, "fulfilled": 1200000, "ok": True},
                           "sewage": {"capacity": 1400000, "consumption": 1150000, "fulfilled": 1150000, "ok": True}},
        "/city/notifications": notif,
        "/traffic/hotspots": {"hotspots": [
            hotspot("hs-607416", -835, 24, 421.5, 2400, 0.12, 90, 1400, remedy="every applicable step was tried here recently; bypass: OverlapExisting", tried=["entry-capacity", "entry-lights"]),
            hotspot("hs-748531", -101, -5, 308.5, 1900, 0.18, 70, 900, remedy="every applicable step was tried here recently; consider a structural change by hand", tried=["controls", "trial", "upgrade"]),
            hotspot("hs-2839", -2839, -167, 160, 1600, 0.2, 60, 1785, kind="highway-approach", remedy="lanes at the entry, lights behind the exit"),
            hotspot("hs-748561", 904, -1922, 95, 1100, 0.3, 30, 420),
            hotspot("hs-574118", 1019, -2077, 80, 1000, 0.35, 25, 380),
        ], "severeAbove": 40.0},
        "/plan/service/review": [
            review("deathcare", "41210:1", 240, -2138, "outgrown", 15, 30, 15),
            review("deathcare", "88123:1", 251, -4304, "outgrown", 15, 22, 15),
            review("garbage", "30111:2", 80, -1128, "outgrown", 20, 31, 20),
            review("elementary", "51000:1", -600, -900, "outgrown", 300, 520, 300),
            review("police", "61000:1", 1800, 1200, "oversized", 20, 3, 2),
        ],
        "/audit": [
            {"key": "noise-homes:industry", "text": "7 homes suffer noise from industry nearby (noise up to 61): put an office or commercial buffer between the homes and the industry",
             "count": 7, "where": [{"x": 1465, "z": -1049, "homes": 7, "noise": 61, "source": "Industrial Manufacturing", "sourceAt": {"x": 1510, "z": -1100}}]},
            {"key": "chirper:pollution", "text": "14 chirps complain about pollution in the last 2 days, most around (626,-564). Fix: polluters downwind and away from homes",
             "count": 14, "where": [{"x": 626, "z": -564, "chirps": 9}]},
            {"key": "stops-unused", "text": "8 transit stops are not on any line", "count": 8, "where": []},
            {"key": "undistricted", "text": "719 zoned cells are not in any district", "count": 719, "where": [{"x": -4300, "z": -600, "cells": 400}]},
            {"key": "overzoned:NA Residential High", "text": "752 'NA Residential High' cells are zoned but empty while high-density residential demand is 9/100", "count": 752},
            {"key": "icon:Hearse Notification", "text": "251 buildings/roads show 'Hearse Notification'", "count": 251, "where": [{"x": -4393, "z": -523}]},
        ],
        "/economy/resources": {"units": "per month (1 in-game day)", "resources": [
            {"name": "Petrochemicals", "produced": 0, "consumedByCompanies": 5200, "consumedByCitizens": 0, "consumedByServices": 0, "importExport": -4100, "stored": 0, "capacity": 0, "balance": -5200},
            {"name": "Wood", "produced": 9000, "consumedByCompanies": 4000, "consumedByCitizens": 0, "consumedByServices": 0, "importExport": 5000, "stored": 3000, "capacity": 9000, "balance": 5000},
        ]},
    }
    return srcs


def frames_of(srcs, hours, mutate=None):
    out = []
    for i, h in enumerate(hours):
        s = json.loads(json.dumps(srcs))
        if mutate:
            mutate(i, s)
        out.append({"hour": h, "gameTime": f"2028-01-10 {int(h) % 24:02d}:{int(h * 60) % 60:02d}", "sources": s})
    return out


GOAL_250K = {"text": "250k residents as fast as possible, stable income, happiness at least 4/5", "population": 250000, "speed": "asap", "bounds": {"minHappiness": 4, "moneyStable": True, "minMoney": 0}}
GOAL_10K = {"text": "bau eine Stadt mit 10 000 Einwohnern", "population": 10000, "bounds": {"minHappiness": 4, "moneyStable": True, "minMoney": 0}}

# F1: hearse icons explode 5 -> 18 -> 78 -> 178 -> 259 (real audit counts of 18.10.), deathcare outgrown far away
def f1(i, s):
    n = [5, 18, 78, 178, 259][i]
    s["/city/notifications"] = notifications(icons("Hearse Notification", n, -4393, -523, 300 + 2 * n))
    s["/traffic/hotspots"] = {"hotspots": [hotspot("hs-748531", -101, -5, 120, 1500, 0.3, 40, 600)], "severeAbove": 40.0}
    s["/audit"] = []
write("f1-hearse-rising", "F1: hearse backlog grows 50-fold within hours (real counts 18.10. 19:29-20:51); capacity, not traffic, is the cause.",
      GOAL_250K, frames_of(grantley(70), [20, 24, 28, 32, 36], f1))


# F3: new west quarter without water, power, sewage (57 buildings, 18.10. 20:19)
def f3(i, s):
    s["/city/notifications"] = notifications(
        icons("Water Notification", 57, -4350, -600, 250), icons("Electricity Notification", 57, -4350, -600, 250), icons("Sewage Notification", 57, -4350, -600, 250),
        icons("Ambulance Notification", 28, -4350, -600, 250))
    s["/audit"] = []
write("f3-unserviced-area", "F3: three supply icons on the same 57 buildings, the city itself produces enough: one unconnected area, not three problems.",
      GOAL_250K, frames_of(grantley(70), [20, 20.5, 21], f3))


# F5: the jam wanders along one corridor near (900,-2000)
def f5(i, s):
    hs = [[hotspot("hs-584069", 1019, -2077, 110, 1300, 0.25, 35, 500)],
          [hotspot("hs-584069", 1019, -2077, 110, 1300, 0.25, 35, 500)],
          [hotspot("hs-574154", 904, -1922, 120, 1200, 0.25, 38, 520)],
          [hotspot("hs-574154", 904, -1922, 120, 1200, 0.25, 38, 520)],
          [hotspot("hs-574154", 904, -1922, 120, 1200, 0.25, 38, 520), hotspot("hs-574185", 960, -2000, 90, 1100, 0.3, 30, 400)]][i]
    s["/traffic/hotspots"] = {"hotspots": hs, "severeAbove": 40.0}
    s["/city/notifications"] = notifications(icons("Traffic Bottleneck Notification", 3, hs[-1]["at"]["x"], hs[-1]["at"]["z"], 40))
    s["/audit"] = []
    s["/plan/service/review"] = []
write("f5-wandering-jam", "F5: hotspots appear one after another within 250 m along one road; the board must keep one corridor problem.",
      GOAL_250K, frames_of(grantley(70), [15.5, 16, 16.5, 17, 17.5], f5))


# F2 with senses data (synthetic): garbage trucks stuck in a southern jam -> traffic is the cause, not capacity
def f2(i, s):
    s["/city/notifications"] = notifications(icons("Garbage Notification", 65, 300, -3400, 500))
    s["/traffic/hotspots"] = {"hotspots": [hotspot("hs-3200", 200, -2600, 140, 1400, 0.15, 50, 800)], "severeAbove": 40.0}
    s["/audit"] = []
    s["/geist/senses/services"] = {"gameTime": "2028-01-10 18:00", "trackedMinutes": 240, "services": [
        {"service": "garbage", "backlog": 70, "waitingNotDispatched": 6, "failingRequests": 0, "responseMinutes": 190, "oldestWaitMinutes": 260, "responseSamples": 40,
         "vehiclesActive": 24, "vehiclesStuck": 15, "stuck": [{"id": f"9{k}:1", "kind": "truck", "service": "garbage", "at": {"x": 200 + k * 10, "z": -2600 + k * 8}, "blockedBy": "Continuing", "stoppedMinutes": 30} for k in range(5)],
         "backlogHotspots": [{"place": {"key": "cell:0:-4", "label": "south", "kind": "cell", "at": {"x": 300, "z": -3400}}, "count": 60, "share": 0.86}], "extra": {}}]}
write("f2-garbage-trucks-stuck", "F2 with senses data (synthetic): 15 of 24 garbage trucks stand in the jam on the southern access road; the jam is the cause.",
      GOAL_250K, frames_of(grantley(70), [18, 18.5, 19], f2))


# Definition of Done start: fresh map, 10 000 goal, money falling fast
def dod(i, s):
    s["/city"] = city(3200, 62, 180_000 - 60_000 * i, -45_000, "2026-03-01 10:00")
    s["/city/budget"] = {"money": 180_000 - 60_000 * i, "totalIncome": 30_000, "totalExpenses": 75_000, "balance": -45_000, "income": {"Residential taxes": 30_000},
                         "expenses": {"Service upkeep": 52_000, "Loan": 15_000, "Import": 8_000}, "loan": {"amount": 500_000, "dailyPayment": 15_000, "creditworthiness": 600_000}}
    s["/city/statistics/history?type=Money"] = money_hist(180_000 - 60_000 * i, -60_000)
    s["/city/happiness"] = {"averageHappiness": 62, "factors": {"Tax": -2}}
    s["/city/demand"] = {"residential": {"low": 60, "medium": 30, "high": 0, "lowFactors": {}, "mediumFactors": {}, "highFactors": {}}}
    s["/city/labor"] = {"unemploymentPercent": 3, "workers": 1500, "workable": 1550, "homeless": 0, "jobs": {"total": 1700}, "freeJobs": {"total": 200}}
    s["/city/services"] = {"electricity": {"production": 8000, "consumption": 9500, "imported": 1500}, "water": {"capacity": 20000, "consumption": 9000}, "sewage": {"capacity": 20000, "consumption": 8000}}
    s["/city/notifications"] = notifications()
    s["/traffic/hotspots"] = {"hotspots": []}
    s["/plan/service/review"] = [review("police", "100:1", 0, 0, "oversized", 20, 2, 1)]
    s["/audit"] = []
    s.pop("/economy/resources", None)
write("dod-money-falling", "Fresh 10 000 goal city losing 60 000 per day with 180 000 left: the money bound breaks and leads the board.",
      GOAL_10K, frames_of(grantley(70), [10, 10.5, 11], dod))
print("fixtures written")
