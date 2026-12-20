using ClaudeCity.Core;

namespace ClaudeCity.Geist.Tests
{
    public static class PlayerTests
    {
        [Test] public static void SwitchesRefuseOnlyWhatTheyCover()
        {
            try
            {
                Assert.True(Player.Refusal("POST", "/build/net") == null && Player.Refusal("POST", "/camera/shot") == null, "all allowed by default");
                Player.CinematicShots = false;
                Assert.True(Player.Refusal("POST", "/camera/showcase") != null && Player.Refusal("POST", "/camera/look") == null, "shots off: showcase refused, a plain look is not");
                Player.AllowDemolition = false;
                Assert.True(Player.Refusal("POST", "/build/bulldoze") != null && Player.Refusal("POST", "/build/net") == null, "no demolition: bulldoze refused, building is fine");
                Player.AllowChanges = false;
                Assert.True(Player.Refusal("POST", "/build/net") != null && Player.Refusal("POST", "/build/zone") != null, "look-only: building refused");
                Assert.True(Player.Refusal("GET", "/city") == null && Player.Refusal("POST", "/geist/journal") == null && Player.Refusal("POST", "/camera/screenshot") == null, "look-only: reading, journaling and screenshots stay");
                Assert.True(Player.Refusal("POST", "/build/net", dryRun: true) == null && Player.Refusal("POST", "/build/interchange/plan") == null, "look-only: planning and dry runs stay");
                Assert.True(Player.Refusal("POST", "/traffic/monitor", autoFix: true) != null && Player.Refusal("POST", "/traffic/monitor") == null, "look-only: monitoring yes, auto-fixing no");
                Player.AllowChanges = true; Player.AllowSaving = false;
                Assert.True(Player.Refusal("POST", "/game/save") != null && Player.Refusal("POST", "/geist/lab/load") != null, "saving off: save and lab load refused");
                Player.AllowTimeAndWeather = false; Player.AllowEconomy = false;
                Assert.True(Player.Refusal("POST", "/world/weather") != null && Player.Refusal("POST", "/simulation") != null && Player.Refusal("POST", "/economy/taxes") != null, "time and economy switches");
                Assert.True(Player.Refusal("POST", "/geist/experiment/cancel") == null, "cancelling an experiment is always allowed");
                Assert.True(Player.Refusal("POST", "/build/bulldoze").Contains(Player.Where), "the refusal says where to switch it back on");
            }
            finally { Player.CinematicShots = Player.AllowDemolition = Player.AllowChanges = Player.AllowSaving = Player.AllowTimeAndWeather = Player.AllowEconomy = true; }
        }
    }
}
