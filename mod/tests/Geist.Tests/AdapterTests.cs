using System;
using ClaudeCity.Geist.Adapters;

namespace ClaudeCity.Geist.Tests
{
    public static class AdapterTests
    {
        static readonly string[] Tested = { "0.2.13" };

        [Test] public static void AdapterStates()
        {
            Assert.Equal("disabled", AdapterRules.Decide("Traffic", null, Tested, null).state, "no mod");
            Assert.Equal("disabled", AdapterRules.Decide("Traffic", null, Tested, "type missing").state, "no mod wins over self test");
            Assert.Equal("failed", AdapterRules.Decide("Traffic", "0.2.13", Tested, "type X missing").state, "self test");
            Assert.Equal("untested-version", AdapterRules.Decide("Traffic", "0.2.14", Tested, null).state, "untested");
            Assert.Equal("active", AdapterRules.Decide("Traffic", "0.2.13", Tested, null).state, "tested");
        }

        [Test] public static void AdapterVersionString()
        {
            Assert.Equal("0.2.13", AdapterRules.VersionString(new Version(0, 2, 13, 0)), "no revision");
            Assert.Equal("0.2.12.1", AdapterRules.VersionString(new Version(0, 2, 12, 1)), "revision");
        }
    }
}

