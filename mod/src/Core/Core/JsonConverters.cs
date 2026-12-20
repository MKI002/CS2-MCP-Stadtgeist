using System;
using Newtonsoft.Json;
using Unity.Entities;
using Unity.Mathematics;

namespace ClaudeCity.Core
{
    static class R { public static double F(float v) => Math.Round(v, 2); }
    // Converters are non-generic so they also match Nullable<T> (JsonConverter<T>.CanConvert does not,
    // and an unmatched float2? fell back to reflecting its swizzle properties forever -> stack overflow
    // -> the whole game process died).
    public sealed class Float3Converter : JsonConverter
    {
        public override bool CanConvert(Type t) => t == typeof(float3) || t == typeof(float3?);
        public override void WriteJson(JsonWriter w, object o, JsonSerializer s)
        {
            if (o == null) { w.WriteNull(); return; }
            var v = (float3)o; w.WriteStartObject(); w.WritePropertyName("x"); w.WriteValue(R.F(v.x)); w.WritePropertyName("y"); w.WriteValue(R.F(v.y)); w.WritePropertyName("z"); w.WriteValue(R.F(v.z)); w.WriteEndObject();
        }
        public override object ReadJson(JsonReader r, Type t, object e, JsonSerializer s)
        {
            if (r.TokenType == JsonToken.Null) return null;
            var o = Newtonsoft.Json.Linq.JObject.Load(r); return new float3((float)o["x"], (float?)o["y"] ?? 0, (float)o["z"]);
        }
    }
    public sealed class Float2Converter : JsonConverter
    {
        public override bool CanConvert(Type t) => t == typeof(float2) || t == typeof(float2?);
        public override void WriteJson(JsonWriter w, object o, JsonSerializer s)
        {
            if (o == null) { w.WriteNull(); return; }
            var v = (float2)o; w.WriteStartObject(); w.WritePropertyName("x"); w.WriteValue(R.F(v.x)); w.WritePropertyName("z"); w.WriteValue(R.F(v.y)); w.WriteEndObject();
        }
        public override object ReadJson(JsonReader r, Type t, object e, JsonSerializer s)
        {
            if (r.TokenType == JsonToken.Null) return null;
            var o = Newtonsoft.Json.Linq.JObject.Load(r); return new float2((float)o["x"], (float)(o["z"] ?? o["y"]));
        }
    }
    /// <summary>Entities are serialized as "index:version" ids that every endpoint accepts back.</summary>
    public sealed class EntityConverter : JsonConverter
    {
        public override bool CanConvert(Type t) => t == typeof(Entity) || t == typeof(Entity?);
        public override void WriteJson(JsonWriter w, object o, JsonSerializer s) { if (o == null || (Entity)o == Entity.Null) w.WriteNull(); else { var v = (Entity)o; w.WriteValue($"{v.Index}:{v.Version}"); } }
        public override object ReadJson(JsonReader r, Type t, object e, JsonSerializer s) => Ids.Parse(r.Value?.ToString());
    }
    /// <summary>Safety net: any struct (Unity.Mathematics, game components, ...) is written with its public
    /// FIELDS only. Properties on math types are swizzles/derived values that recurse endlessly.</summary>
    public sealed class SafeContractResolver : Newtonsoft.Json.Serialization.DefaultContractResolver
    {
        protected override System.Collections.Generic.IList<Newtonsoft.Json.Serialization.JsonProperty> CreateProperties(Type type, MemberSerialization ms)
        {
            if (!type.IsValueType || type.IsPrimitive || type.IsEnum) return base.CreateProperties(type, ms);
            var list = new System.Collections.Generic.List<Newtonsoft.Json.Serialization.JsonProperty>();
            foreach (var f in type.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                var p = CreateProperty(f, ms); p.Readable = true; p.Writable = true; list.Add(p);
            }
            return list;
        }
    }
    public static class Ids
    {
        public static string Of(Entity e) => e == Entity.Null ? null : $"{e.Index}:{e.Version}";
        public static Entity Parse(string s)
        {
            if (string.IsNullOrEmpty(s)) return Entity.Null;
            var p = s.Split(':');
            if (p.Length != 2 || !int.TryParse(p[0], out int i) || !int.TryParse(p[1], out int v)) throw new ApiException(400, $"invalid entity id '{s}' (expected 'index:version')");
            return new Entity { Index = i, Version = v };
        }
    }
}
