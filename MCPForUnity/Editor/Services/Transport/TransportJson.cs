using System;
using System.Collections.Generic;
using System.IO;
using MCPForUnity.Editor.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Services.Transport
{
    /// <summary>Read transport JSON without interpreting string contents as dates.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class TransportJson
    {
        // Keep in sync with services.animator_actions.GUARDED_COMMANDS. Other tools
        // retain their own property policies, including inside a mixed batch.
        private static readonly HashSet<string> GuardedCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "apply_physics_force",
            "apply_text_edits",
            "asset_edit",
            "asset_labels",
            "capture_camera",
            "execute_code",
            "gameobject_create",
            "gameobject_duplicate",
            "gameobject_edit",
            "manage_animation",
            "manage_asset",
            "manage_audio",
            "manage_build",
            "manage_camera",
            "manage_cameras",
            "manage_cinemachine",
            "manage_components",
            "manage_components_selected",
            "manage_editor",
            "manage_gameobject",
            "manage_graphics",
            "manage_input_actions",
            "manage_light_baking",
            "manage_material",
            "manage_navigation",
            "manage_packages",
            "manage_physics",
            "manage_physics_joints",
            "manage_physics_materials",
            "manage_play_scenario",
            "manage_prefabs",
            "manage_probuilder",
            "manage_render_volumes",
            "manage_renderer_features",
            "manage_scene",
            "manage_scene_edits",
            "manage_script",
            "manage_shader",
            "manage_simulation_profiles",
            "manage_sprite",
            "manage_sprite_atlas",
            "manage_texture",
            "manage_timeline",
            "manage_ui",
            "manage_vfx",
            "prefab_contents",
            "prefab_create",
            "prefab_overrides",
            "query_physics",
            "read_console",
            "run_tests",
            "scene_inspect",
            "scene_lifecycle",
            "script_apply_edits",
            "ui_document",
            "ui_source",
        };

        internal static Command DeserializeCommand(string json)
        {
            var command = JsonConvert.DeserializeObject<Command>(json, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None });
            ValidateCommandParameters(json, command?.type);
            return command;
        }

        internal static JObject ParseWebSocketMessage(string json)
        {
            JObject payload = ParseObject(json);
            if ((string)payload["type"] == "execute")
                ValidateCommandParameters(json, (string)payload["name"]);
            return payload;
        }

        private static bool ReadContent(JsonTextReader reader)
        {
            while (reader.Read())
                if (reader.TokenType != JsonToken.Comment)
                    return true;
            return false;
        }

        private static void ValidateCommandParameters(string json, string command)
        {
            bool guarded = GuardedCommands.Contains(command);
            if (!guarded && command?.ToLowerInvariant() is not ("batch_execute" or "batch_validate" or "batch_apply_preview"))
                return;
            using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
            int parameterCount = 0;
            int listCount = 0;
            while (reader.Read())
            {
                if (
                    reader.TokenType != JsonToken.PropertyName
                    || reader.Depth != 1
                    || !string.Equals((string)reader.Value, "params", StringComparison.OrdinalIgnoreCase)
                )
                    continue;
                parameterCount++;
                if (!ReadContent(reader) || reader.TokenType != JsonToken.StartObject)
                    continue;
                if (guarded)
                {
                    InspectMember(reader, true);
                    continue;
                }
                while (reader.Read() && !(reader.TokenType == JsonToken.EndObject && reader.Depth == 1))
                {
                    if (reader.TokenType != JsonToken.PropertyName || reader.Depth != 2 || (string)reader.Value != "commands")
                        continue;
                    listCount++;
                    if (!ReadContent(reader) || reader.TokenType != JsonToken.StartArray)
                        continue;
                    while (reader.Read() && !(reader.TokenType == JsonToken.EndArray && reader.Depth == 2))
                    {
                        if (reader.TokenType == JsonToken.StartObject && reader.Depth == 3)
                            InspectMember(reader, false);
                    }
                }
            }
            if (parameterCount > 1 || listCount > 1)
                throw new JsonException("Duplicate parameters or commands in a guarded request.");
        }

        // Streaming inspection retains duplicate evidence before JObject keeps the last value.
        // The tool can appear after its parameters, and unrelated batch members keep their own contract.
        private static void InspectMember(JsonTextReader reader, bool guarded)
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
                else if (toolValue && reader.TokenType == JsonToken.String && GuardedCommands.Contains((string)reader.Value))
                    guarded = true;
                toolValue = false;
            } while (keys.Count > 0 && ReadContent(reader));
            if (guarded && duplicate)
                throw new JsonException("Duplicate field in a guarded command.");
        }

        internal static JObject ParseObject(string json, JsonLoadSettings settings = null)
        {
            using (var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None })
            {
                var value = JObject.Load(reader, settings);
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
