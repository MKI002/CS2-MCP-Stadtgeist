namespace ClaudeCity.Core
{
    /// <summary>Endpoints that live in the core so they work even when the logic assembly failed to load.</summary>
    public sealed class CoreApi
    {
        [Api("GET /core", "Core status: logic assembly version / last load error.")]
        object Status(ApiRequest r) => new { core = Mod.Version, logic = LogicLoader.Version, logicFile = LogicLoader.FilePath, error = LogicLoader.LastError };

        [Api("GET /job", "Status/result of an action started with async=true. Waits up to waitMs (default 20000, max 50000) for it to finish.", Args = "id; waitMs")]
        object Job(ApiRequest r) => AsyncJobs.Status(r.Str("id"), 0);   // normally answered on the HTTP thread (see HttpServer)

        [Api("POST /dev/reload", "Reload the logic assembly from Mods/ClaudeCity/ClaudeCity.Logic.bin now.")]
        object Reload(ApiRequest r)
        {
            bool ok = LogicLoader.Load(t => System.Activator.CreateInstance(t, true));
            return new { ok, logic = LogicLoader.Version, error = LogicLoader.LastError };
        }
    }
}
