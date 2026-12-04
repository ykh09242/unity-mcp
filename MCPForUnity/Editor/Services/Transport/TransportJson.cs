using System;
using System.Collections.Generic;
using System.IO;
using MCPForUnity.Editor.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Services.Transport
{
    /// <summary>Read transport JSON without interpreting string contents as dates.</summary>
    internal static class TransportJson
    {
        internal static Command DeserializeCommand(string json)
        {
            var command = JsonConvert.DeserializeObject<Command>(json, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None });
            ValidateAnimationParameters(json, command?.type);
            return command;
        }

        internal static void ValidateAnimationParameters(string json, string command)
        {
            bool animation = string.Equals(command, "manage_animation", StringComparison.OrdinalIgnoreCase);
            if (!animation && command != "batch_execute" && command != "batch_validate" && command != "batch_apply_preview")
                return;
            using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
            int parameterCount = 0;
            int listCount = 0;
            bool containsAnimation = animation;
            while (reader.Read())
            {
                if (reader.TokenType != JsonToken.PropertyName || reader.Depth != 1 || (string)reader.Value != "params")
                    continue;
                parameterCount++;
                if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
                    continue;
                if (animation)
                {
                    InspectMember(reader, true);
                    continue;
                }
                while (reader.Read() && !(reader.TokenType == JsonToken.EndObject && reader.Depth == 1))
                {
                    if (reader.TokenType != JsonToken.PropertyName || reader.Depth != 2 || (string)reader.Value != "commands")
                        continue;
                    listCount++;
                    if (!reader.Read() || reader.TokenType != JsonToken.StartArray)
                        continue;
                    while (reader.Read() && !(reader.TokenType == JsonToken.EndArray && reader.Depth == 2))
                    {
                        if (reader.TokenType == JsonToken.StartObject && reader.Depth == 3)
                            containsAnimation |= InspectMember(reader, false);
                    }
                }
            }
            if (containsAnimation && (parameterCount > 1 || listCount > 1))
                throw new JsonException("Duplicate parameters or commands in an animation request.");
        }

        // Streaming inspection retains duplicate evidence before JObject keeps the last value.
        // The tool can appear after its parameters, and unrelated batch members keep their own contract.
        private static bool InspectMember(JsonTextReader reader, bool animation)
        {
            int depth = reader.Depth;
            var keys = new Stack<HashSet<string>>();
            bool duplicate = false;
            bool toolValue = false;
            do
            {
                if (reader.TokenType == JsonToken.StartObject)
                    keys.Push(new HashSet<string>(StringComparer.Ordinal));
                else if (reader.TokenType == JsonToken.EndObject)
                    keys.Pop();
                else if (reader.TokenType == JsonToken.PropertyName)
                {
                    string name = (string)reader.Value;
                    duplicate |= !keys.Peek().Add(name);
                    toolValue = reader.Depth == depth + 1 && name == "tool";
                    continue;
                }
                else if (
                    toolValue
                    && reader.TokenType == JsonToken.String
                    && string.Equals((string)reader.Value, "manage_animation", StringComparison.OrdinalIgnoreCase)
                )
                    animation = true;
                toolValue = false;
            } while (keys.Count > 0 && reader.Read());
            if (animation && duplicate)
                throw new JsonException("Duplicate field in an animation command.");
            return animation;
        }

        internal static JObject ParseObject(string json)
        {
            using (var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None })
            {
                var value = JObject.Load(reader);
                // Match JObject.Parse: consume the rest so trailing non-comment content still fails.
                while (reader.Read()) { }
                return value;
            }
        }

        internal static JToken ParseToken(string json)
        {
            using (var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None })
            {
                var value = JToken.Load(reader);
                // Match JToken.Parse completion, not just its first value.
                while (reader.Read()) { }
                return value;
            }
        }
    }
}
