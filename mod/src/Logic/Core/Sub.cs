using System;
using System.Collections;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace ClaudeCity.Core
{
    /// <summary>
    /// Run another API action (e.g. POST /build/net) as a step inside a bigger action, with its own exception handling,
    /// so a composite action (intersection, district plan...) can react to a failed step instead of dying.
    /// </summary>
    public static class Sub
    {
        public sealed class Outcome { public bool Ok; public object Result; public Exception Error; public string Message => Error?.Message; public object Details => (Error as ApiException)?.Details; }

        public static IEnumerator Run(string path, object args, JobContext parent, Outcome outcome)
        {
            var route = Router.Find("POST", path);
            if (route == null) { outcome.Error = new ApiException(404, "unknown step " + path); yield break; }
            // steps of a composite action carry _sub:true, so playbook rules meant for Claude's own calls (e.g. the street shape
            // rule of /build/net) leave the composites' own geometry alone
            var tok = Newtonsoft.Json.Linq.JToken.Parse(JsonConvert.SerializeObject(args));
            if (tok is Newtonsoft.Json.Linq.JObject jo && jo["_sub"] == null) jo["_sub"] = true;
            var req = new ApiRequest("POST", path, "", tok.ToString(Formatting.None));
            var ctx = new JobContext { AllowDemolish = parent.AllowDemolish || req.Bool("allowDemolish", false) };
            if (!route.IsJob)
            {
                try { outcome.Result = route.Method.Invoke(route.Target, new object[] { req }); outcome.Ok = true; }
                catch (System.Reflection.TargetInvocationException tie) { outcome.Error = tie.InnerException ?? tie; }
                catch (Exception e) { outcome.Error = e; }
                yield break;
            }
            IEnumerator root;
            try { root = (IEnumerator)route.Method.Invoke(route.Target, new object[] { req, ctx }); }
            catch (System.Reflection.TargetInvocationException tie) { outcome.Error = tie.InnerException ?? tie; yield break; }
            var stack = new Stack<IEnumerator>(); stack.Push(root);
            while (stack.Count > 0)
            {
                var top = stack.Peek(); object cur;
                try { if (!top.MoveNext()) { stack.Pop(); continue; } cur = top.Current; }
                catch (Exception e) { outcome.Error = e; break; }
                if (cur is Wait || cur == null) { yield return cur; continue; }
                if (cur is IEnumerator nested) { stack.Push(nested); continue; }
                outcome.Result = cur;
            }
            foreach (var n in ctx.Log) parent.Note($"{path}: {n}");
            if (outcome.Result == null) outcome.Result = ctx.Result;   // jobs that set ctx.Result instead of yielding it
            outcome.Ok = outcome.Error == null;
        }
    }
}
