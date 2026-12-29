using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.Transport;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.InputActions
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class InputActionDocument
    {
        internal const int MaxBytes = 16 * 1024 * 1024;
        internal const int MaxMaps = 256;
        internal const int MaxActions = 8192;
        internal const int MaxBindings = 32768;
        internal const int MaxControlSchemes = 256;

        // Each projected row, including each device requirement, needs its own JSON object (at least two bytes).
        internal const int MaxCursor = MaxBytes / 2;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal static byte[] ReadBytes(string path)
        {
            using var stream = File.Open(AssetPathUtility.GetFullAssetPath(path), FileMode.Open, FileAccess.Read, FileShare.Read);
            return ReadStream(stream);
        }

        internal static byte[] ReadStream(Stream stream)
        {
            if (stream.Length > MaxBytes)
                throw new InvalidOperationException("InputAction source exceeds 16 MiB.");
            var bytes = new byte[(int)stream.Length];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int count = stream.Read(bytes, offset, bytes.Length - offset);
                if (count == 0)
                    throw new IOException("InputAction source changed during read.");
                offset += count;
            }
            if (stream.ReadByte() != -1)
                throw new IOException("InputAction source grew during read.");
            return bytes;
        }

        internal static string Digest(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        internal static JObject Parse(byte[] bytes)
        {
            using var reader = new JsonTextReader(new StringReader(Utf8.GetString(bytes).TrimStart('\uFEFF')))
            {
                MaxDepth = 16,
                DateParseHandling = DateParseHandling.None,
            };
            var document = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (reader.Read())
                throw new ArgumentException("Only one JSON document is supported.");
            return document;
        }

        internal static byte[] Encode(JObject document, byte[] before)
        {
            Validate(document);
            byte[] body = Utf8.GetBytes(SourceTextFormat.Indent(document, before.Length == 0 ? null : Utf8.GetString(before)));
            bool bom = before.Length >= 3 && before[0] == 239 && before[1] == 187 && before[2] == 191;
            byte[] bytes = bom
                ? new byte[] { 239, 187, 191 }
                    .Concat(body)
                    .ToArray()
                : body;
            if (bytes.Length > MaxBytes)
                throw new InvalidOperationException("The candidate InputAction source exceeds 16 MiB.");
            return bytes;
        }

        internal static void ValidateNative(byte[] bytes)
        {
            UnityEngine.Object asset = null;
            try
            {
                var arguments = new object[] { Utf8.GetString(bytes).TrimStart('\uFEFF') };
                if (ManageInputActions.FromJson != null)
                    asset = (UnityEngine.Object)ManageInputActions.FromJson.Invoke(null, arguments);
                else
                {
                    asset = ScriptableObject.CreateInstance(ManageInputActions.AssetType);
                    ManageInputActions.LoadFromJson.Invoke(asset, arguments);
                }
                asset.hideFlags = HideFlags.HideAndDontSave;
                var normalized = TransportJson.ParseObject((string)ManageInputActions.ToJson.Invoke(asset, null));
                if (!Identities(Parse(bytes)).SequenceEqual(Identities(normalized)))
                    throw new InvalidOperationException("Native JSON loading would regenerate or reorder existing identities.");
            }
            finally
            {
                if (asset != null)
                    UnityEngine.Object.DestroyImmediate(asset);
            }
        }

        internal static void Validate(JObject document)
        {
            var ids = new HashSet<Guid>();
            var mapNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            JArray maps = Array(document, "maps");
            if (maps.Count > MaxMaps || Array(document, "controlSchemes").Count > MaxControlSchemes)
                throw new InvalidOperationException($"InputAction exceeds {MaxMaps} maps or {MaxControlSchemes} control schemes.");
            int actions = 0,
                bindings = 0;
            foreach (JObject map in Objects(maps))
            {
                Id(map, ids);
                if (!mapNames.Add(Name(map)))
                    throw new ArgumentException("Duplicate map names are not supported.");
                foreach (JObject action in Objects(Array(map, "actions")))
                {
                    Id(action, ids);
                    actions++;
                }
                var actionIds = new ActionIdentities(map);
                foreach (var (binding, reference) in Bindings(map))
                {
                    if (ManageInputActions.BindingIds || binding["id"] != null)
                        Id(binding, ids);
                    foreach (string flag in new[] { "isComposite", "isPartOfComposite" })
                        if (binding[flag] != null && binding[flag].Type != JTokenType.Boolean)
                            throw new ArgumentException("Binding flags must be JSON booleans.");
                    actionIds.Resolve(reference);
                    bindings++;
                }
            }
            if (
                actions > MaxActions
                || bindings > MaxBindings
                || document.Descendants().OfType<JValue>().Any(value => value.Type == JTokenType.String && value.ToString().Length > 1024)
            )
                throw new InvalidOperationException("InputAction document exceeds action/binding/string bounds.");
        }

        internal static string Edit(JObject document, string operation, JObject request)
        {
            if (operation == "add_map")
            {
                string name = RequestName(request);
                JArray maps = Array(document, "maps");
                if (Objects(maps).Any(map => string.Equals((string)map["name"], name, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("A map with this name already exists.");
                string id = Guid.NewGuid().ToString("D");
                maps.Add(
                    new JObject
                    {
                        ["name"] = name,
                        ["id"] = id,
                        ["actions"] = new JArray(),
                        ["bindings"] = new JArray(),
                    }
                );
                return id;
            }
            JObject selectedMap = Select(Array(document, "maps"), ManageInputActions.Text(request, "map_id", true, 36));
            if (operation == "add_action")
            {
                string name = RequestName(request);
                JArray actions = Array(selectedMap, "actions");
                if (Objects(actions).Any(action => string.Equals((string)action["name"], name, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("An action with this name already exists.");
                string type = ManageInputActions.Text(request, "action_type", true, 16);
                if (type != "Button" && type != "Value" && type != "PassThrough")
                    throw new ArgumentException("action_type must be Button, Value or PassThrough.");
                if (!ManageInputActions.ActionTypes.Contains(type))
                    throw new InvalidOperationException("The installed Input System cannot represent this action_type. Inspect capabilities.action_types.");
                string id = Guid.NewGuid().ToString("D");
                var action = new JObject
                {
                    ["name"] = name,
                    ["id"] = id,
                    ["initialStateCheck"] = type == "Value",
                };
                if (ManageInputActions.HasActionType)
                    action["type"] = type;
                else
                    action["passThrough"] = type == "PassThrough";
                Copy(request, action, "expected_control_type", ManageInputActions.HasActionType ? "expectedControlType" : "expectedControlLayout");
                foreach (string field in new[] { "processors", "interactions" })
                    if (request[field] != null && !ManageInputActions.ActionHasProperty(field, typeof(string)))
                        throw new InvalidOperationException("The installed Input System does not support action-level " + field + ".");
                Copy(request, action, "processors", "processors");
                Copy(request, action, "interactions", "interactions");
                actions.Add(action);
                return id;
            }
            if (!ManageInputActions.BindingIds)
                throw new InvalidOperationException("The installed Input System does not preserve binding GUIDs required for exact binding edits.");
            var bindings = Bindings(selectedMap).ToList();
            JObject selected;
            JObject original = null;
            string selectedAction;
            if (operation == "add_binding")
            {
                JObject action = Select(Array(selectedMap, "actions"), ManageInputActions.Text(request, "action_id", true, 36));
                selectedAction = (string)action["name"];
                selected = new JObject
                {
                    ["name"] = "",
                    ["id"] = Guid.NewGuid().ToString("D"),
                    ["action"] = selectedAction,
                    ["isComposite"] = false,
                    ["isPartOfComposite"] = false,
                };
            }
            else if (operation == "set_binding" || operation == "remove_binding")
            {
                selected = Select(bindings.Select(binding => binding.Row), ManageInputActions.Text(request, "binding_id", true, 36));
                if ((bool?)selected["isComposite"] == true || (bool?)selected["isPartOfComposite"] == true)
                    throw new ArgumentException("Composite bindings are preserved but cannot be edited or removed by this tool.");
                if (operation == "remove_binding")
                {
                    selected.Remove();
                    return null;
                }
                original = selected;
                selectedAction = bindings.First(binding => ReferenceEquals(binding.Row, original)).Action;
                selected = (JObject)original.DeepClone();
            }
            else
                throw new ArgumentException("Unknown InputAction authoring operation.");
            Copy(request, selected, "binding_path", "path", true);
            Copy(request, selected, "groups", "groups");
            Copy(request, selected, "processors", "processors");
            Copy(request, selected, "interactions", "interactions");
            var actionIds = new ActionIdentities(selectedMap);
            if (
                bindings.Any(binding =>
                    !ReferenceEquals(binding.Row, original) && SameBinding(actionIds, binding.Row, binding.Action, selected, selectedAction)
                )
            )
                throw new ArgumentException("An equivalent action/path/group binding already exists.");
            if (operation == "add_binding")
            {
                if (selectedMap["bindings"] == null || selectedMap["bindings"].Type == JTokenType.Null)
                    selectedMap["bindings"] = new JArray();
                Array(selectedMap, "bindings").Add(selected);
            }
            else
                original.Replace(selected);
            return operation == "add_binding" ? (string)selected["id"] : null;
        }

        internal static JArray EditCommands(JObject document, JArray commands)
        {
            if (commands == null || commands.Count < 1 || commands.Count > 64)
                throw new ArgumentException("commands must contain 1..64 ordered objects.");
            var references = new Dictionary<string, (string operation, string id)>(StringComparer.Ordinal);
            var created = new JArray();
            for (int index = 0; index < commands.Count; index++)
            {
                if (!(commands[index] is JObject source))
                    throw new ArgumentException("Every command must be an object.");
                var request = (JObject)source.DeepClone();
                string operation = ManageInputActions.Text(request, "action", true, 32);
                string reference = ManageInputActions.Text(request, "ref", false, 64);
                request.Remove("ref");
                ManageInputActions.CommandKeys(request, operation);
                if (
                    reference != null
                    && (
                        reference.Length == 0
                        || reference.Any(c => !(c >= 'A' && c <= 'Z') && !(c >= 'a' && c <= 'z') && !(c >= '0' && c <= '9') && c != '_')
                        || references.ContainsKey(reference)
                    )
                )
                    throw new ArgumentException("ref must be a unique nonempty ASCII identifier.");
                foreach (string key in new[] { "map_id", "action_id", "binding_id" })
                {
                    string selector = ManageInputActions.Text(request, key, false, 65);
                    if (selector == null || !selector.StartsWith("$", StringComparison.Ordinal))
                        continue;
                    string expected =
                        key == "map_id" ? "add_map"
                        : key == "action_id" ? "add_action"
                        : "add_binding";
                    if (!references.TryGetValue(selector.Substring(1), out var resolved) || resolved.operation != expected)
                        throw new ArgumentException("Local selectors must name an earlier created identity of the correct kind.");
                    request[key] = resolved.id;
                }
                if (operation == "create_asset")
                {
                    if (index != 0 || reference != null)
                        throw new ArgumentException("create_asset is allowed only as the first command and has no ref.");
                    continue;
                }
                string id = Edit(document, operation, request);
                if (reference != null && id == null)
                    throw new ArgumentException("Only commands that create identities accept ref.");
                if (id != null)
                {
                    if (reference != null)
                        references.Add(reference, (operation, id));
                    created.Add(
                        new JObject
                        {
                            ["command_index"] = index,
                            ["action"] = operation,
                            ["ref"] = reference,
                            ["id"] = id,
                        }
                    );
                }
            }
            return created;
        }

        internal static List<JObject> ReadPage(JObject document, int cursor, int size, out int total)
        {
            var rows = new List<JObject>(size);
            int index = 0;
            bool IncludeRow()
            {
                int rowIndex = index++;
                return rowIndex >= cursor && rowIndex - cursor < size;
            }

            foreach (JObject map in Objects(Array(document, "maps")))
            {
                if (IncludeRow())
                    rows.Add(
                        new JObject
                        {
                            ["kind"] = "map",
                            ["id"] = map["id"],
                            ["name"] = map["name"],
                        }
                    );
                foreach (JObject action in Objects(Array(map, "actions")))
                {
                    if (!IncludeRow())
                        continue;
                    rows.Add(
                        new JObject
                        {
                            ["kind"] = "action",
                            ["map_id"] = map["id"],
                            ["id"] = action["id"],
                            ["name"] = action["name"],
                            ["type"] = action["type"]
                                ?? (
                                    action["passThrough"] is JValue { Value: true } ? "PassThrough"
                                    : action["initialStateCheck"] is JValue { Value: true } ? "Value"
                                    : null
                                ),
                            ["expected_control_type"] = StringValue(action["expectedControlType"]) ?? StringValue(action["expectedControlLayout"]),
                            ["interactions"] = StringValue(action["interactions"]),
                            ["processors"] = StringValue(action["processors"]),
                        }
                    );
                }
                foreach (var (binding, reference) in Bindings(map))
                {
                    if (!IncludeRow())
                        continue;
                    var row = (JObject)binding.DeepClone();
                    row["kind"] = "binding";
                    row["map_id"] = map["id"];
                    row["action"] = reference;
                    rows.Add(row);
                }
            }
            int schemeIndex = 0;
            foreach (JObject scheme in Array(document, "controlSchemes").OfType<JObject>())
            {
                int currentScheme = schemeIndex++;
                if (IncludeRow())
                    rows.Add(
                        new JObject
                        {
                            ["kind"] = "control_scheme",
                            ["scheme_index"] = currentScheme,
                            ["name"] = StringValue(scheme["name"]),
                            ["binding_group"] = StringValue(scheme["bindingGroup"]),
                        }
                    );
                if (!(scheme["devices"] is JArray devices))
                    continue;
                foreach (JObject device in devices.OfType<JObject>())
                {
                    if (!IncludeRow())
                        continue;
                    rows.Add(
                        new JObject
                        {
                            ["kind"] = "device_requirement",
                            ["scheme_index"] = currentScheme,
                            ["device_path"] = StringValue(device["devicePath"]),
                            ["is_optional"] = device["isOptional"] is JValue { Value: true },
                            ["is_or"] = device["isOR"] is JValue { Value: true },
                        }
                    );
                }
            }
            total = index;
            return rows;
        }

        private static JToken StringValue(JToken value) => value?.Type == JTokenType.String ? value : null;

        private static IEnumerable<string> Identities(JObject document)
        {
            // Input System omits empty arrays in its normalized JSON. Source validation remains strict.
            foreach (JObject map in OptionalObjects(document, "maps"))
            {
                yield return Guid.Parse((string)map["id"]).ToString("D");
                foreach (JObject action in OptionalObjects(map, "actions"))
                    yield return Guid.Parse((string)action["id"]).ToString("D");
                foreach (var (binding, reference) in Bindings(map))
                {
                    if (ManageInputActions.BindingIds || binding["id"] != null)
                        yield return Guid.Parse((string)binding["id"]).ToString("D");
                    else
                        // Before binding GUIDs, only the ordered native binding contents identify a row.
                        yield return new JArray(
                            (string)binding["name"] ?? "",
                            (string)binding["path"] ?? "",
                            reference,
                            (string)binding["groups"] ?? "",
                            (string)binding["processors"] ?? "",
                            string.IsNullOrEmpty((string)binding["interactions"]) ? (string)binding["modifiers"] ?? "" : (string)binding["interactions"],
                            (bool?)binding["chainWithPrevious"] ?? false,
                            (bool?)binding["isComposite"] ?? false,
                            (bool?)binding["isPartOfComposite"] ?? false
                        ).ToString(Formatting.None);
                }
            }
        }

        private static IEnumerable<JObject> OptionalObjects(JObject value, string key) =>
            value[key] == null || value[key].Type == JTokenType.Null ? Enumerable.Empty<JObject>() : Objects(Array(value, key));

        // Native JSON imports action-local bindings first, with the parent action's name,
        // and exports them at map level. Keep the source node so edits stay in place.
        private static IEnumerable<(JObject Row, string Action)> Bindings(JObject map)
        {
            foreach (JObject action in OptionalObjects(map, "actions"))
            foreach (JObject binding in OptionalObjects(action, "bindings"))
                yield return (binding, Name(action));
            foreach (JObject binding in OptionalObjects(map, "bindings"))
                yield return (binding, ManageInputActions.Text(binding, "action", true, 128));
        }

        private static JArray Array(JObject value, string key) => value[key] as JArray ?? throw new ArgumentException(key + " must be an array.");

        private static IEnumerable<JObject> Objects(JArray values) =>
            values.Select(value => value as JObject ?? throw new ArgumentException("Expected a JSON object."));

        private static JObject Select(JArray values, string id) => Select(Objects(values), id);

        private static JObject Select(IEnumerable<JObject> values, string id)
        {
            if (!Guid.TryParse(id, out Guid parsed))
                throw new ArgumentException("Selectors must be exact GUIDs returned by read.");
            return values.SingleOrDefault(value => Guid.Parse((string)value["id"]) == parsed)
                ?? throw new ArgumentException("The requested GUID was not found.");
        }

        private static void Id(JObject value, HashSet<Guid> ids)
        {
            if (value["id"]?.Type != JTokenType.String || !Guid.TryParse((string)value["id"], out Guid id) || id == Guid.Empty || !ids.Add(id))
                throw new ArgumentException("Every map, action and binding needs a unique nonempty GUID; implicit identity repair is refused.");
        }

        private static string Name(JObject value) => RequestName(value);

        private static string RequestName(JObject value)
        {
            string name = ManageInputActions.Text(value, "name", true, 128);
            if (name.Contains("/"))
                throw new ArgumentException("Map/action names cannot contain '/'.");
            return name;
        }

        private static void Copy(JObject source, JObject target, string key, string destination, bool required = false)
        {
            string value = ManageInputActions.Text(source, key, required, 512);
            if (value != null)
                target[destination] = value;
        }

        private sealed class ActionIdentities
        {
            private readonly Dictionary<string, Guid> names = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<Guid> ids = new HashSet<Guid>();

            internal ActionIdentities(JObject map)
            {
                foreach (JObject action in Objects(Array(map, "actions")))
                {
                    Guid id = Guid.Parse((string)action["id"]);
                    if (!names.TryAdd(Name(action), id))
                        throw new ArgumentException("Duplicate action names are not supported.");
                    ids.Add(id);
                }
            }

            internal Guid Resolve(string reference)
            {
                bool named = reference != null && names.TryGetValue(reference, out _);
                bool identified = Guid.TryParse(reference, out Guid id) && ids.Contains(id);
                if (named && identified && names[reference] != id)
                    throw new ArgumentException("A binding reference is ambiguous between an action name and GUID.");
                if (named)
                    return names[reference];
                if (identified)
                    return id;
                throw new ArgumentException("A binding references an unavailable action in its map.");
            }
        }

        private static bool SameBinding(ActionIdentities actions, JObject first, string firstAction, JObject second, string secondAction) =>
            actions.Resolve(firstAction) == actions.Resolve(secondAction)
            && string.Equals((string)first["path"], (string)second["path"], StringComparison.OrdinalIgnoreCase)
            && string.Equals((string)first["groups"] ?? "", (string)second["groups"] ?? "", StringComparison.OrdinalIgnoreCase);
    }
}
