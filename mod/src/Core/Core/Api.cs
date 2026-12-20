using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace ClaudeCity.Core
{
    /// <summary>
    /// Marks an API endpoint. Method signatures:
    ///   object M(ApiRequest r)                         -> immediate (runs on main thread)
    ///   IEnumerator M(ApiRequest r, JobContext ctx)     -> long-running action (coroutine over frames)
    /// </summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class ApiAttribute : Attribute
    {
        public readonly string Method, Path, Description;
        /// <summary>Exclusive actions use the virtual mouse / tools / camera and are run one at a time.</summary>
        public bool Exclusive { get; set; }
        public string Args { get; set; }
        public ApiAttribute(string route, string description)
        {
            var sp = route.Split(new[] { ' ' }, 2);
            Method = sp[0].ToUpperInvariant(); Path = sp[1]; Description = description;
        }
    }

    public sealed class Route
    {
        public ApiAttribute Info; public MethodInfo Method; public object Target; public bool IsJob;
    }

    public static class Router
    {
        static readonly Dictionary<string, Route> s_Routes = new Dictionary<string, Route>(StringComparer.OrdinalIgnoreCase);
        public static IEnumerable<Route> All => s_Routes.Values.OrderBy(r => r.Info.Path);

        public static void Discover(System.Reflection.Assembly asm, Func<Type, object> factory)
        {
            foreach (var t in asm.GetTypes())
            {
                var methods = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                               .Where(m => m.GetCustomAttribute<ApiAttribute>() != null).ToList();
                if (methods.Count == 0) continue;
                object inst = methods.Any(m => !m.IsStatic) ? factory(t) : null;
                foreach (var m in methods)
                {
                    var a = m.GetCustomAttribute<ApiAttribute>();
                    var key = a.Method + " " + a.Path;
                    if (s_Routes.ContainsKey(key) && s_Routes[key].Method.DeclaringType.Assembly == typeof(Router).Assembly && asm != typeof(Router).Assembly) continue;   // core wins
                    if (s_Routes.ContainsKey(key) && asm == s_Routes[key].Method.DeclaringType.Assembly) { Mod.Log.Warn($"duplicate route {key}"); continue; }
                    s_Routes[key] = new Route { Info = a, Method = m, Target = m.IsStatic ? null : inst, IsJob = typeof(IEnumerator).IsAssignableFrom(m.ReturnType) };
                }
            }
            Mod.Log.Info($"registered {s_Routes.Count} API routes");
        }

        /// <summary>Drop every route that doesn't belong to the core assembly, then register the new logic assembly.</summary>
        public static void ReplaceLogicRoutes(System.Reflection.Assembly asm, Func<Type, object> factory)
        {
            var core = typeof(Router).Assembly;
            foreach (var k in s_Routes.Where(kv => kv.Value.Method.DeclaringType.Assembly != core).Select(kv => kv.Key).ToList()) s_Routes.Remove(k);
            Discover(asm, factory);
        }

        public static Route Find(string method, string path)
        {
            if (s_Routes.TryGetValue(method + " " + path, out var r)) return r;
            if (method == "POST" && s_Routes.TryGetValue("GET " + path, out r)) return r;   // lenient: POST to a GET route
            if (method == "GET" && s_Routes.TryGetValue("POST " + path, out r)) return r;   // lenient: query-string args
            return null;
        }
    }
}
