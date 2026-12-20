"""Freeze the current city as a fixture: the JSON answers of the mod's read-only endpoints.

    python fixtures/capture.py <name>      -> fixtures/<name>/*.json + meta.json

Only GETs that change nothing in the city (no camera, no tools). Problem zones = the top hotspots plus the biggest
icon clusters from /city/notifications; for each, /traffic (hotspots only) and /world/scan around it.
"""
import json, os, sys, time, urllib.request, urllib.parse

API = os.environ.get("API", "http://127.0.0.1:8650")
OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), sys.argv[1])


def get(path, **args):
    url = API + path + ("?" + urllib.parse.urlencode(args) if args else "")
    with urllib.request.urlopen(url, timeout=120) as r:
        return json.loads(r.read().decode("utf-8"))


def save(name, data):
    with open(os.path.join(OUT, name + ".json"), "w", encoding="utf-8", newline="\n") as f:
        json.dump(data, f, indent=1, ensure_ascii=False)
        f.write("\n")


os.makedirs(OUT, exist_ok=True)
files = {}
for name, path, args in [("city", "/city", {}), ("audit", "/audit", {}), ("traffic_hotspots", "/traffic/hotspots", {}),
                         ("plan_service_review", "/plan/service/review", {}), ("city_notifications", "/city/notifications", {"limit": 200}),
                         ("city_happiness", "/city/happiness", {}), ("city_budget", "/city/budget", {}), ("city_demand", "/city/demand", {}),
                         ("city_labor", "/city/labor", {})]:
    t = time.time(); save(name, get(path, **args)); files[name] = f"GET {path}" + (f" {args}" if args else "")
    print(f"{name}: {time.time() - t:.1f} s")

hs = json.load(open(os.path.join(OUT, "traffic_hotspots.json"), encoding="utf-8")).get("hotspots", [])[:5]
zones = [("hotspot " + h["id"], h["at"]["x"], h["at"]["z"]) for h in hs]
for i, h in enumerate(hs):
    a = {"x": h["at"]["x"], "z": h["at"]["z"], "radius": min(800, max(300, h.get("radius", 300)))}
    save(f"traffic_{i + 1}", get("/traffic", **a)); files[f"traffic_{i + 1}"] = f"GET /traffic {a} at hotspot {h['id']}"

# the biggest icon clusters (garbage, hearse, no inputs ...) besides traffic
audit = json.load(open(os.path.join(OUT, "audit.json"), encoding="utf-8"))
findings = audit if isinstance(audit, list) else audit.get("findings", [])
for f in sorted((f for f in findings if str(f.get("key", "")).startswith("icon:") and f.get("where")), key=lambda f: -f.get("count", 0))[:3]:
    w = f["where"][0]; zones.append((f["key"], w["x"], w["z"]))

for i, (why, x, z) in enumerate(zones[:8]):
    a = {"x": x, "z": z, "radius": 400}
    save(f"world_scan_{i + 1}", get("/world/scan", **a)); files[f"world_scan_{i + 1}"] = f"GET /world/scan {a} ({why})"

city = json.load(open(os.path.join(OUT, "city.json"), encoding="utf-8"))
save("meta", {"captured": time.strftime("%Y-%m-%dT%H:%M:%S"), "city": city.get("name"), "gameTime": city.get("date"),
              "population": city.get("population"), "files": files})
print("done:", OUT)
