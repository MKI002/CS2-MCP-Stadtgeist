using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace ClaudeCity.Geist.Tests
{
    /// <summary>Marks a public static void method as a test. Add tests in any file of this project; no registration needed.</summary>
    [AttributeUsage(AttributeTargets.Method)] public sealed class TestAttribute : Attribute { }

    public static class Assert
    {
        public static void True(bool cond, string what) { if (!cond) throw new Exception("expected: " + what); }
        public static void Equal<T>(T expected, T actual, string what = "") { if (!Equals(expected, actual)) throw new Exception($"{what}: expected {expected}, got {actual}"); }
    }

    /// <summary>Paths to repo files (fixtures/, docs/) from the test binary.</summary>
    public static class Repo
    {
        public static string Root { get { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d != null && !Directory.Exists(System.IO.Path.Combine(d.FullName, "fixtures"))) d = d.Parent; return d?.FullName ?? throw new Exception("repo root with fixtures/ not found"); } }
        public static string Path(params string[] parts) => System.IO.Path.Combine(new[] { Root }.Concat(parts).ToArray());
        public static string Read(params string[] parts) => File.ReadAllText(Path(parts));
    }

    static class Runner
    {
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--samples") { ContractTests.WriteSamples(); Console.WriteLine("samples written"); return 0; }
            var tests = typeof(Runner).Assembly.GetTypes().SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                .Where(m => m.GetCustomAttribute<TestAttribute>() != null && (args.Length == 0 || args.Any(a => (m.DeclaringType.Name + "." + m.Name).Contains(a)))).ToList();
            int failed = 0;
            foreach (var m in tests)
            {
                try { m.Invoke(null, null); Console.WriteLine($"ok    {m.DeclaringType.Name}.{m.Name}"); }
                catch (TargetInvocationException e) { failed++; Console.WriteLine($"FAIL  {m.DeclaringType.Name}.{m.Name}: {e.InnerException.Message}"); }
            }
            Console.WriteLine($"{tests.Count - failed}/{tests.Count} passed");
            return failed;
        }
    }
}
