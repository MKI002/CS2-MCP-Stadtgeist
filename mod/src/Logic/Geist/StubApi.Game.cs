using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ClaudeCity.Core;
using ClaudeCity.Geist.Contracts;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Geist
{
    /// <summary>
    /// Thread-0 stubs for the /geist/* endpoints: they answer with Contracts.Samples (marked stub:true) so every thread can
    /// develop against the contract before the real one exists. The thread that implements an endpoint DELETES its stub
    /// method here in the same commit (a second route with the same key is ignored with a "duplicate route" warning).
    /// Stubs never touch the city.
    /// </summary>
    public sealed class StubApi
    {
        static string Now => DateTime.Now.ToString("s");


    }
}
