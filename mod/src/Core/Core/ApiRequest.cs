using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ClaudeCity.Core
{
    public sealed class ApiRequest
    {
        public readonly string Method, Path, Query, RawBody;
        public readonly JObject Args;
        readonly ManualResetEventSlim m_Done = new ManualResetEventSlim(false);
        public ApiResponse Response { get; private set; }

        public ApiRequest(string method, string path, string query, string body)
        {
            Method = method; Path = path.TrimEnd('/'); if (Path == "") Path = "/";
            Query = query; RawBody = body;
            Args = new JObject();
            if (!string.IsNullOrEmpty(query))
                foreach (var kv in query.Split('&'))
                {
                    if (kv.Length == 0) continue;
                    int e = kv.IndexOf('=');
                    string k = Uri.UnescapeDataString(e < 0 ? kv : kv.Substring(0, e));
                    string v = e < 0 ? "true" : Uri.UnescapeDataString(kv.Substring(e + 1).Replace('+', ' '));
                    Args[k] = v;
                }
            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    var tok = JToken.Parse(body);
                    if (tok is JObject o) foreach (var p in o.Properties()) Args[p.Name] = p.Value;
                    else Args["body"] = tok;
                }
                catch (JsonException) { Args["body"] = body; }
            }
        }

        /// <summary>How long the HTTP thread waits for the main thread (actions can take a while when animated).</summary>
        public int TimeoutMs => Args.TryGetValue("timeoutMs", out var t) ? (int)Math.Max(1000, Math.Min(900000, t.Value<double>())) : 300000;

        public void Complete(ApiResponse r) { if (Response != null) return; Response = r; m_Done.Set(); }
        public bool Wait(int ms) => m_Done.Wait(ms);
        public bool IsDone => Response != null;

        // ---- typed argument helpers -------------------------------------------------
        public bool Has(string k) => Args.TryGetValue(k, out var v) && v.Type != JTokenType.Null && !(v.Type == JTokenType.String && (string)v == "");
        public string Str(string k, string def = null) => Has(k) ? Args[k].Type == JTokenType.String ? (string)Args[k] : Args[k].ToString(Formatting.None) : def;
        public float Float(string k, float def = 0) => Has(k) ? Convert.ToSingle(Args[k].Type == JTokenType.String ? double.Parse((string)Args[k], CultureInfo.InvariantCulture) : Args[k].Value<double>()) : def;
        public int Int(string k, int def = 0) => Has(k) ? (int)Math.Round(Float(k, def)) : def;
        public bool Bool(string k, bool def = false)
        {
            if (!Has(k)) return def;
            var v = Args[k];
            if (v.Type == JTokenType.Boolean) return (bool)v;
            var s = v.ToString().ToLowerInvariant();
            return s == "true" || s == "1" || s == "yes" || s == "on";
        }
        public float? OptFloat(string k) => Has(k) ? Float(k) : (float?)null;
        public JToken Token(string k) => Has(k) ? Args[k] : null;
        public T Get<T>(string k, T def = default) => Has(k) ? Args[k].ToObject<T>() : def;
        public string Require(string k) { if (!Has(k)) throw new ApiException(400, $"missing required argument '{k}'"); return Str(k); }
        public float RequireFloat(string k) { if (!Has(k)) throw new ApiException(400, $"missing required argument '{k}'"); return Float(k); }
    }

    public sealed class ApiResponse
    {
        public int Status; public string Body;
        public static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
        {
            NullValueHandling = NullValueHandling.Ignore,
            ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
            Converters = { new Float3Converter(), new Float2Converter(), new EntityConverter() },
            FloatFormatHandling = FloatFormatHandling.Symbol,
            ContractResolver = new SafeContractResolver(),
        };
        sealed class DepthLimitedWriter : JsonTextWriter
        {
            public DepthLimitedWriter(System.IO.TextWriter w) : base(w) { }
            public override void WriteStartObject() { if (Top > 48) throw new JsonSerializationException("response nested too deeply"); base.WriteStartObject(); }
            public override void WriteStartArray() { if (Top > 48) throw new JsonSerializationException("response nested too deeply"); base.WriteStartArray(); }
        }
        static string Serialize(object o)
        {
            // a runaway object graph must never be able to stack-overflow (= kill) the game
            try
            {
                var sw = new System.IO.StringWriter(System.Globalization.CultureInfo.InvariantCulture);
                using (var w = new DepthLimitedWriter(sw)) JsonSerializer.Create(Settings).Serialize(w, o);
                return sw.ToString();
            }
            catch (Exception e)
            {
                Mod.Log.Error(e, "serialize");
                return JsonConvert.SerializeObject(new { error = "response could not be serialized: " + e.Message }, Settings);
            }
        }
        public static ApiResponse Ok(object o) => new ApiResponse { Status = 200, Body = Serialize(o) };
        public static ApiResponse Fail(int status, string msg, object details = null) => new ApiResponse { Status = status, Body = Serialize(new { error = msg, details }) };
    }

    public sealed class ApiException : Exception
    {
        public readonly int Status; public readonly object Details;
        public ApiException(int status, string msg, object details = null) : base(msg) { Status = status; Details = details; }
    }
}
