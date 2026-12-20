using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Game;
using Game.SceneFlow;
using Unity.Entities;
using UnityEngine.Scripting;

namespace ClaudeCity.Core
{
    /// <summary>
    /// Main-thread hub: receives HTTP requests, runs immediate handlers, and steps
    /// long-running action coroutines once per frame. Runs in the UI update phase so it
    /// keeps working while the simulation is paused.
    /// </summary>
    public sealed partial class ApiSystem : GameSystemBase
    {
        public const int Port = 8650;
        public static ApiSystem Instance { get; private set; }

        HttpServer m_Server;
        readonly ConcurrentQueue<ApiRequest> m_Incoming = new ConcurrentQueue<ApiRequest>();
        readonly List<Job> m_Parallel = new List<Job>();
        readonly Queue<Job> m_ExclusiveQueue = new Queue<Job>();
        Job m_Exclusive;
        readonly Dictionary<Type, object> m_Handlers = new Dictionary<Type, object>();

        public bool ActionRunning => m_Exclusive != null;
        public string CurrentAction => m_Exclusive?.Request.Path;

        [Preserve]
        protected override void OnCreate()
        {
            base.OnCreate();
            Instance = this;
            Router.Discover(typeof(Router).Assembly, t => Activator.CreateInstance(t, true));
            LogicLoader.Load(t => Activator.CreateInstance(t, true));
            int port = Port;
            if (int.TryParse(Environment.GetEnvironmentVariable("CLAUDECITY_PORT"), out int p) && p > 0) port = p;
            m_Server = new HttpServer(port, m_Incoming.Enqueue);
            try { m_Server.Start(); Mod.Log.Info($"ClaudeCity API listening on http://127.0.0.1:{port}"); }
            catch (Exception e) { Mod.Log.Error(e, $"could not start API server on port {port}"); m_Server = null; }
        }

        [Preserve]
        protected override void OnUpdate()
        {
            while (m_Incoming.TryDequeue(out var req)) Dispatch(req);

            for (int i = m_Parallel.Count - 1; i >= 0; i--)
                if (m_Parallel[i].Request.IsDone || m_Parallel[i].Step()) m_Parallel.RemoveAt(i);

            if (m_Exclusive == null && m_ExclusiveQueue.Count > 0) m_Exclusive = m_ExclusiveQueue.Dequeue();
            if (m_Exclusive != null && m_Exclusive.Step())
            {
                m_Exclusive = null;
                CleanupAfterAction();
            }
            try { Hooks.OnUpdate?.Invoke(m_Exclusive != null || m_ExclusiveQueue.Count > 0); } catch (Exception e) { Mod.Log.Warn("logic update: " + e.Message); }
            // hot reload of the logic assembly (only between actions)
            if (UnityEngine.Time.frameCount % 60 == 0 && m_Exclusive == null && m_ExclusiveQueue.Count == 0 && m_Parallel.Count == 0 && LogicLoader.Changed())
                LogicLoader.Load(t => Activator.CreateInstance(t, true));
        }

        /// <summary>Whatever happened (success, error, cancel): release the virtual mouse and leave tools like a player.</summary>
        void CleanupAfterAction()
        {
            Input.Patch_ObjectToolRotation.PendingYawDeg = null;
            bool wasActive = Input.VirtualInput.Active;
            Input.VirtualInput.Deactivate();
            // close the build menu (asset panel) like a player would when done
            try { World.GetExistingSystemManaged<Game.UI.InGame.ToolbarUISystem>()?.ClearAssetSelection(); }
            catch (Exception e) { Mod.Log.Warn("close menu: " + e.Message); }
            if (!wasActive) return;
            try
            {
                var tools = World.GetExistingSystemManaged<Game.Tools.ToolSystem>();
                var def = World.GetExistingSystemManaged<Game.Tools.DefaultToolSystem>();
                if (tools != null && def != null && tools.activeTool != def) tools.activeTool = def;
            }
            catch (Exception e) { Mod.Log.Warn("cleanup: " + e.Message); }
        }

        void Dispatch(ApiRequest req)
        {
            try
            {
                var route = Router.Find(req.Method, req.Path);
                if (req.Path != "/ping" && req.Path != "/status") Mod.Log.Info($"-> {req.Method} {req.Path} {req.Query}");
                if (route == null) { req.Complete(ApiResponse.Fail(404, $"unknown endpoint {req.Method} {req.Path}. GET /help lists all endpoints.")); return; }
                var refusal = Player.Refusal(req.Method, req.Path, req.Bool("dryRun"), req.Bool("autoFix"));
                if (refusal != null) { Mod.Log.Info($"refused {req.Path}: {refusal}"); req.Complete(ApiResponse.Fail(403, refusal)); return; }
                if (!route.IsJob)
                {
                    var result = route.Method.Invoke(route.Target, new object[] { req });
                    var resp = result as ApiResponse ?? ApiResponse.Ok(result);
                    if (req.Path != "/ping" && req.Path != "/status") Mod.Log.Info($"<- {resp.Status} {req.Path} {resp.Body?.Length ?? 0} bytes");
                    req.Complete(resp);
                    return;
                }
                var job = new Job(req, null, route.Info.Exclusive);
                job.Ctx.AllowDemolish = req.Bool("allowDemolish", false) && Player.AllowDemolition;
                var e = (IEnumerator)route.Method.Invoke(route.Target, new object[] { req, job.Ctx });
                job = new Job(req, e, route.Info.Exclusive) { Ctx = job.Ctx };
                if (route.Info.Exclusive) m_ExclusiveQueue.Enqueue(job); else m_Parallel.Add(job);
            }
            catch (System.Reflection.TargetInvocationException tie) when (tie.InnerException != null) { Fail(req, tie.InnerException); }
            catch (Exception e) { Fail(req, e); }
        }

        static void Fail(ApiRequest req, Exception e)
        {
            if (e is ApiException ae) req.Complete(ApiResponse.Fail(ae.Status, ae.Message, ae.Details));
            else { Mod.Log.Warn($"{req.Method} {req.Path} failed: {e}"); req.Complete(ApiResponse.Fail(500, $"{e.GetType().Name}: {e.Message}")); }
        }

        /// <summary>Cancel the running and queued actions (e.g. the player wants control back).</summary>
        public int CancelActions()
        {
            int n = m_ExclusiveQueue.Count + (m_Exclusive != null ? 1 : 0);
            foreach (var j in m_ExclusiveQueue) j.Request.Complete(ApiResponse.Fail(409, "cancelled"));
            m_ExclusiveQueue.Clear();
            m_Exclusive?.Request.Complete(ApiResponse.Fail(409, "cancelled"));
            m_Exclusive = null;
            try { Hooks.OnCancel?.Invoke(); } catch { }
            CleanupAfterAction();
            return n;
        }

        /// <summary>Run a coroutine forever-ish in the background (no HTTP request attached).</summary>
        public void Background(IEnumerator e) { m_Parallel.Add(new Job(new ApiRequest("BG", "/background", "", ""), e, false)); }

        public void Shutdown() { m_Server?.Stop(); m_Server = null; }

        [Preserve]
        protected override void OnDestroy() { Shutdown(); if (Instance == this) Instance = null; base.OnDestroy(); }

        public T Handler<T>() where T : class => m_Handlers.TryGetValue(typeof(T), out var o) ? (T)o : null;
    }
}
