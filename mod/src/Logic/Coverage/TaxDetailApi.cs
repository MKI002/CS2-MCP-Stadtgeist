using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ClaudeCity.Core;
using Game.Economy;
using Game.Prefabs;
using Game.Simulation;
using Game.UI.InGame;

namespace ClaudeCity.Query
{
    /// <summary>The Taxation panel's detail rows: residential tax per education level, and commercial/industrial/office tax per product.</summary>
    public sealed class TaxDetailApi
    {
        static readonly string[] s_Edu = { "Uneducated", "PoorlyEducated", "Educated", "WellEducated", "HighlyEducated" };
        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;
        static object Call(string m, params object[] a) => typeof(TaxationUISystem).GetMethod(m, F).Invoke(G.Sys<TaxationUISystem>(), a);

        // (index the UI uses, display name) of every row of an area
        static IEnumerable<(int idx, string name)> Rows(TaxAreaType area)
        {
            if (area == TaxAreaType.Residential) return s_Edu.Select((n, i) => (i, n));
            return ((IEnumerable<ResourcePrefab>)Call("GetResources", (int)area)).Select(p => ((int)(p.m_Resource - 1), EconomyUtils.GetResource((int)(p.m_Resource - 1)).ToString())).ToList();
        }

        static object Area(TaxAreaType area)
        {
            var t = G.Sys<TaxSystem>(); t.Readers.Complete();
            var lim = t.GetTaxParameterData();
            var rg = area == TaxAreaType.Residential ? lim.m_JobLevelTaxLimits : lim.m_ResourceTaxLimits;
            return new
            {
                area = area.ToString(), rate = t.GetTaxRate(area), maxOffsetFromArea = new { min = rg.x, max = rg.y },
                rows = Rows(area).Select(x => new { x.name, rate = (int)Call("GetResourceTaxRate", area, x.idx), estIncome = (int)Call("GetEstimatedResourceTaxIncome", area, x.idx) }).ToList(),
            };
        }

        [Api("GET /economy/taxes/detail", "The Taxation panel's detail rows: residential tax per education level (Uneducated..HighlyEducated) and commercial / industrial / office tax per product, each with its effective rate (%) and estimated monthly income. A row can differ from its area rate by maxOffsetFromArea.", Args = "area (optional: Residential|Commercial|Industrial|Office)")]
        object Get(ApiRequest r)
        {
            G.RequireCity();
            var areas = r.Has("area") ? new[] { ParseArea(r.Str("area")) } : new[] { TaxAreaType.Residential, TaxAreaType.Commercial, TaxAreaType.Industrial, TaxAreaType.Office };
            return areas.Select(Area).ToList();
        }

        [Api("POST /economy/taxes/detail", "Set one detail tax row (like the Taxation panel's per-product / per-education sliders): e.g. area=Industrial row=Chemicals rate=12 taxes that product at 12% while the area stays at its rate. rate is the effective %, clamped by the game. Opens the Taxation panel briefly.",
            Args = "area; row (education level or product name from GET); rate; showPanel (default true)")]
        IEnumerator Set(ApiRequest r, JobContext ctx)
        {
            G.RequireCity();
            var area = ParseArea(r.Require("area"));
            string row = r.Require("row");
            var hit = Rows(area).Where(x => string.Equals(x.name, row, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hit.Count == 0) throw new ApiException(400, $"unknown row '{row}' for {area}; rows: {string.Join(", ", Rows(area).Select(x => x.name))}");
            bool show = r.Bool("showPanel", true);
            if (show) { UI.ShowPanel("Game.UI.InGame.EconomyPanel", 2); yield return new WaitSeconds(0.8f); }
            Call("SetResourceTaxRate", hit[0].idx, (int)area, r.Int("rate"));   // TaxSystem clamps to its limits
            if (show) { yield return new WaitSeconds(1.2f); UI.ClosePanel("Game.UI.InGame.EconomyPanel"); }
            yield return Area(area);
        }

        static TaxAreaType ParseArea(string s)
        {
            if (!Enum.TryParse<TaxAreaType>(s, true, out var a) || a == TaxAreaType.None) throw new ApiException(400, "area must be Residential, Commercial, Industrial or Office");
            return a;
        }
    }
}
