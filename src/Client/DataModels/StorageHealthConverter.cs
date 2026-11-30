using Newtonsoft.Json;
using System;

namespace dotMorten.Unifi.Protect.DataModels
{
    internal sealed class StorageHealthConverter : JsonConverter<bool?>
    {
        public override bool? ReadJson(JsonReader reader, Type objectType, bool? existingValue, bool hasExistingValue, JsonSerializer serializer)
        {
            if (reader.TokenType == JsonToken.Null) return null;
            if (reader.TokenType == JsonToken.Boolean) return (bool)reader.Value!;
            if (reader.TokenType == JsonToken.String)
            {
                switch (((string)reader.Value!).ToLowerInvariant())
                {
                    case "good": case "true": return true;
                    case "bad": case "false": return false;
                    case "unknown": return null;
                }
            }
            throw new JsonSerializationException("Unsupported UniFi storage health value at " + reader.Path);
        }

        public override void WriteJson(JsonWriter writer, bool? value, JsonSerializer serializer)
        {
            if (value.HasValue) writer.WriteValue(value.Value);
            else writer.WriteNull();
        }
    }
}
