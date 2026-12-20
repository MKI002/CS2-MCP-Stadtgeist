using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using ClaudeCity.Geist.Contracts;

namespace ClaudeCity.Geist.Plan
{
    /// <summary>The master plan as one self-contained HTML page (inline SVG, legend, phases), so you can look at it in a browser.</summary>
    public static class PlanExport
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        static string Fill(string role)
        {
            switch (role)
            {
                case "core": return "#d0563b"; case "residential-high": return "#e8865a"; case "residential-medium": return "#f2b46d";
                case "residential-low": return "#f7dc9b"; case "industry": return "#8f7fbf"; case "agriculture": return "#c9dc7a";
                case "forestry": return "#6fa86a"; case "ore": return "#9c8f7d"; case "oil": return "#5d5d5d"; default: return "#bbbbbb";
            }
        }

        /// <param name="map">optional: the map the plan was made from, to draw water and the playable edge</param>
        public static string Html(MasterPlan p, MapInput map = null)
        {
            var b = p.basis; double minX = b.bounds.min.x, minZ = b.bounds.min.z, W = b.bounds.max.x - minX, H = b.bounds.max.z - minZ;
            // SVG y grows downwards, world z grows north: flip z so north is up
            string Pt(GeoPoint g) => string.Format(Inv, "{0:0},{1:0}", g.x - minX, H - (g.z - minZ));
            string Esc(string s) => WebUtility.HtmlEncode(s ?? "");
            var svg = new StringBuilder();
            svg.Append(string.Format(Inv, "<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 {0:0} {1:0}' class='map'>", W, H));
            svg.Append(string.Format(Inv, "<rect width='{0:0}' height='{1:0}' class='bg'/>", W, H));
            if (map != null)
                for (int j = 0; j < map.h; j++)
                    for (int i = 0; i < map.w; i++)
                    {
                        int k = map.Index(i, j); string cls = map.water[k] >= 0.5f ? "w" : map.Has(k, CellFlag.Edge) ? "e" : null;
                        if (cls == null) continue;
                        int i0 = i; while (i + 1 < map.w && (map.water[map.Index(i + 1, j)] >= 0.5f ? "w" : map.Has(map.Index(i + 1, j), CellFlag.Edge) ? "e" : null) == cls) i++;
                        var lo = map.Center(i0, j) - new P2(map.cell / 2, map.cell / 2);
                        svg.Append(string.Format(Inv, "<rect x='{0:0}' y='{1:0}' width='{2:0}' height='{3:0}' class='{4}'/>", lo.x - minX, H - (lo.z + map.cell - minZ), (i - i0 + 1) * map.cell + 1, map.cell + 1, cls));
                    }
            foreach (var d in p.districts)
                svg.Append($"<polygon points='{string.Join(" ", d.polygon.Select(Pt))}' fill='{Fill(d.role)}' class='d'><title>{Esc(d.name)} ({Esc(d.role)}, {d.phase}, {d.capacity:N0}): {Esc(d.why)}</title></polygon>");
            foreach (var c in p.corridors.OrderBy(c => c.kind == "highway" ? 2 : c.kind == "rail" ? 1 : 0))
            {
                string cls = c.kind == "highway" ? "hw" : c.kind == "rail" ? "rail" : "art";
                svg.Append(string.Format(Inv, "<polyline points='{0}' class='res' stroke-width='{1:0}'/>", string.Join(" ", c.points.Select(Pt)), c.reserve));
                svg.Append($"<polyline points='{string.Join(" ", c.points.Select(Pt))}' class='{cls}{(c.phase == "P0" ? " built" : "")}'><title>{c.id} {Esc(c.kind)} ({c.phase}, keep {c.reserve:0} m free): {Esc(c.why)}</title></polyline>");
            }
            foreach (var l in p.transit.Where(l => l.mode == "tram"))
                svg.Append($"<polyline points='{string.Join(" ", l.stops.Select(Pt))}' class='tram'><title>{l.id} {l.mode} ({l.phase})</title></polyline>");
            foreach (var s in p.sites)
                svg.Append(string.Format(Inv, "<circle cx='{0:0}' cy='{1:0}' r='{2:0}' class='site {3}{7}'><title>{4} {3} ({5}): {6}</title></circle>",
                    s.at.x - minX, H - (s.at.z - minZ), Math.Max(s.radius, 40), s.kind, s.id, s.phase, Esc(s.why), s.order.HasValue ? " major" : ""));
            foreach (var s in p.sites.Where(x => x.order.HasValue))
                svg.Append(string.Format(Inv, "<text x='{0:0}' y='{1:0}' class='lbl'>{2}</text>", s.at.x - minX + s.radius + 40, H - (s.at.z - minZ) + 60, s.order));
            svg.Append(string.Format(Inv, "<circle cx='{0:0}' cy='{1:0}' r='60' class='center'/>", b.center.x - minX, H - (b.center.z - minZ)));
            // wind arrow from the center
            var w = P2.Of(b.wind).Norm * 900; var c0 = P2.Of(b.center);
            svg.Append(string.Format(Inv, "<line x1='{0:0}' y1='{1:0}' x2='{2:0}' y2='{3:0}' class='wind' marker-end='url(#arr)'/>",
                c0.x - minX, H - (c0.z - minZ), c0.x + w.x - minX, H - (c0.z + w.z - minZ)));
            svg.Append("<defs><marker id='arr' viewBox='0 0 10 10' refX='8' refY='5' markerWidth='5' markerHeight='5' orient='auto'><path d='M0,0 L10,5 L0,10 z' fill='#2a6fdb'/></marker></defs></svg>");

            var html = new StringBuilder();
            html.Append("<!doctype html><html lang='en'><head><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'>");
            html.Append($"<title>Master plan {Esc(p.city)}</title><style>");
            html.Append(":root{--bg:#f6f4ef;--fg:#222;--muted:#666;--card:#fff}@media(prefers-color-scheme:dark){:root{--bg:#1d1d1f;--fg:#eee;--muted:#aaa;--card:#2a2a2d}}");
            html.Append("body{margin:0;padding:16px;background:var(--bg);color:var(--fg);font:14px/1.45 system-ui,sans-serif}h1{font-size:20px;margin:0 0 4px}.sub{color:var(--muted);margin-bottom:12px}");
            html.Append(".wrap{display:flex;gap:16px;flex-wrap:wrap;align-items:flex-start}.map{width:min(100%,900px);height:auto;border-radius:8px;background:#dfe9f3}.bg{fill:#e9efe4}.w{fill:#9cc3e6}.e{fill:#c9c9c9}");
            html.Append(".d{stroke:#fff;stroke-width:8;opacity:.9}.res{fill:none;stroke:#000;opacity:.08;stroke-linecap:round}.art{fill:none;stroke:#555;stroke-width:24}.hw{fill:none;stroke:#e2a400;stroke-width:60}");
            html.Append(".rail{fill:none;stroke:#333;stroke-width:24;stroke-dasharray:80 40}.built{stroke-dasharray:none;opacity:.6}.tram{fill:none;stroke:#18a999;stroke-width:44;stroke-dasharray:90 50;opacity:.9}");
            html.Append(".site{fill:none;stroke:#c0392b;stroke-width:24}.site.roundabout{stroke:#7f8c8d;stroke-width:12}.site.station,.site.hub{stroke:#2bb3a3}.site.major{stroke:#8e44ad;stroke-width:48}.lbl{font:bold 260px system-ui;fill:#8e44ad}.center{fill:#c0392b}.wind{stroke:#2a6fdb;stroke-width:16}");
            html.Append(".side{flex:1;min-width:260px}table{border-collapse:collapse;width:100%;background:var(--card);border-radius:8px}td,th{padding:4px 8px;text-align:left;border-bottom:1px solid #8883}");
            html.Append(".sw{display:inline-block;width:12px;height:12px;border-radius:3px;margin-right:6px;vertical-align:-1px}</style></head><body>");
            html.Append($"<h1>Master plan {Esc(p.city)} · Revision {p.revision}</h1>");
            html.Append($"<div class='sub'>Goal: {Esc(p.goal?.text ?? $"{p.goal?.population:N0} residents")} · room for {p.goal?.reserveFor:N0} · population when drawn {b.population:N0} · wind towards {Geo.Compass(P2.Of(b.wind))} · created {Esc(p.created)}</div>");
            html.Append("<div class='wrap'>").Append(svg).Append("<div class='side'><table><tr><th>Phase</th><th>Residents</th><th>Radius</th></tr>");
            foreach (var ph in p.phases) html.Append($"<tr><td>{ph.id}</td><td>{ph.population:N0}</td><td>{(ph.radius.HasValue ? ph.radius.Value.ToString("0", Inv) + " m" : "")}</td></tr>");
            var majors = p.sites.Where(x => x.order.HasValue).OrderBy(x => x.order).ToList();
            if (majors.Count > 0)
            {
                html.Append("</table><p></p><table><tr><th>#</th><th>Major interchange</th><th>Stages</th><th>Cost (rough)</th></tr>");
                foreach (var s in majors)
                    html.Append($"<tr><td>{s.order}</td><td>{s.id}: {Esc(s.why.Split(';')[0].Replace("major interchange " + s.order + ": ", ""))}</td><td>{string.Join(" → ", (s.stages ?? new System.Collections.Generic.List<SiteStage>()).Select(x => $"{x.design} ({x.phase})"))}</td><td>{(s.stages ?? new System.Collections.Generic.List<SiteStage>()).Sum(x => x.cost):N0}</td></tr>");
            }
            html.Append("</table><p></p><table><tr><th>District</th><th>Role</th><th>Phase</th><th>Capacity</th></tr>");
            foreach (var d in p.districts.OrderBy(d => d.phase).ThenBy(d => d.name))
                html.Append($"<tr><td><span class='sw' style='background:{Fill(d.role)}'></span>{Esc(d.name)}</td><td>{Esc(d.role)}</td><td>{d.phase}</td><td>{d.capacity:N0}</td></tr>");
            html.Append("</table><p>Yellow: highway · grey: arterial · dashed: rail · teal: tram backbone · red circles: interchanges · grey circles: roundabout sites · blue arrow: wind. Light grey margin = width kept free. Hover an element to see why it is there.</p>");
            if (p.revisions.Count > 0)
            {
                html.Append("<table><tr><th>Rev.</th><th>Residents</th><th>Trigger and changes</th></tr>");
                foreach (var r in p.revisions) html.Append($"<tr><td>{r.revision}</td><td>{r.population:N0}</td><td>{Esc(r.trigger)}: {Esc(string.Join("; ", r.changes))}</td></tr>");
                html.Append("</table>");
            }
            html.Append("</div></div></body></html>");
            return html.ToString();
        }
    }
}
