#if MCP_FOR_UNITY_AI_MODULE
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.SceneManagement;

namespace MCPForUnity.Editor.Tools.Navigation
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class NavigationObjects
    {
        private static readonly Dictionary<string, string[]> Fields = new Dictionary<string, string[]>
        {
            ["surface"] = new[]
            {
                "enabled",
                "agentTypeID",
                "collectObjects",
                "useGeometry",
                "layerMask",
                "defaultArea",
                "center",
                "size",
                "overrideTileSize",
                "tileSize",
                "overrideVoxelSize",
                "voxelSize",
                "buildHeightMesh",
            },
            ["agent"] = new[]
            {
                "enabled",
                "agentTypeID",
                "areaMask",
                "speed",
                "angularSpeed",
                "acceleration",
                "stoppingDistance",
                "radius",
                "height",
                "baseOffset",
                "autoBraking",
                "autoRepath",
                "autoTraverseOffMeshLink",
                "avoidancePriority",
                "obstacleAvoidanceType",
                "updatePosition",
                "updateRotation",
                "updateUpAxis",
            },
            ["obstacle"] = new[]
            {
                "enabled",
                "shape",
                "center",
                "size",
                "radius",
                "height",
                "carving",
                "carveOnlyStationary",
                "carvingMoveThreshold",
                "carvingTimeToStationary",
            },
            ["link"] = new[] { "enabled", "agentTypeID", "area", "startPoint", "endPoint", "width", "bidirectional", "costModifier", "autoUpdate" },
        };

        internal static JObject SupportedProperties()
        {
            JObject result = new JObject();
            foreach (string kind in Fields.Keys)
            {
                Type type =
                    kind == "surface" ? NavigationAccess.OptionalType("NavMeshSurface")
                    : kind == "link" ? NavigationAccess.OptionalType("NavMeshLink")
                    : NavigationAccess.Kind(kind);
                result[kind] = new JArray(Fields[kind].Where(name => ConfigurableProperty(type?.GetProperty(name))));
            }
            return result;
        }

        private static bool ConfigurableProperty(PropertyInfo property)
        {
            if (property?.GetSetMethod() == null || property.GetIndexParameters().Length != 0)
                return false;
            Type type = property.PropertyType;
            return type == typeof(bool) || type == typeof(Vector3) || type.IsEnum || type == typeof(int) || type == typeof(LayerMask) || type == typeof(float);
        }

        internal static Component[] InScene(Scene scene, Type type) =>
            scene.GetRootGameObjects().SelectMany(g => g.GetComponentsInChildren(type, true)).OrderBy(c => c.GetInstanceIDCompat()).ToArray();

        internal static object List(JObject p)
        {
            Scene scene = NavigationAccess.Scene(p);
            Type type = NavigationAccess.Kind((string)p["kind"]);
            int offset = NavigationAccess.Integer(p, "offset", 0);
            int limit = NavigationAccess.Integer(p, "limit", 50);
            if (offset < 0 || limit < 1 || limit > 100)
                throw new ArgumentException("offset must be nonnegative and limit must be 1..100.");
            Component[] all = InScene(scene, type);
            return new SuccessResponse(
                "Navigation components in selected scene.",
                new
                {
                    scene_handle = NavigationAccess.SceneHandle(scene),
                    scene_path = scene.path,
                    total = all.Length,
                    items = all.Skip(offset).Take(limit).Select(Read).ToArray(),
                    next_offset = (long)offset + limit < all.Length ? (int?)(offset + limit) : null,
                }
            );
        }

        internal static JObject Read(Component component)
        {
            string kind =
                component is NavMeshAgent ? "agent"
                : component is NavMeshObstacle ? "obstacle"
                : component.GetType().Name == "NavMeshSurface" ? "surface"
                : "link";
            JObject properties = new JObject();
            foreach (string field in Fields[kind])
            {
                object value = ReadProperty(component, field);
                if (value == null)
                    continue;
                properties[field] =
                    value is Vector3 vector ? NavigationAccess.Vector(vector)
                    : value is LayerMask mask ? new JValue(mask.value)
                    : value.GetType().IsEnum ? new JValue(value.ToString())
                    : JToken.FromObject(value);
            }
            JObject result = new JObject
            {
                ["component_id"] = component.GetInstanceIDCompat(),
                ["game_object_id"] = component.gameObject.GetInstanceIDCompat(),
                ["name"] = component.name,
                ["kind"] = kind,
                ["scene_handle"] = NavigationAccess.SceneHandle(component.gameObject.scene),
                ["scene_path"] = component.gameObject.scene.path,
                ["scene_dirty"] = component.gameObject.scene.isDirty,
                ["active_in_hierarchy"] = component.gameObject.activeInHierarchy,
                ["properties"] = properties,
            };
            if (component is NavMeshObstacle obstacle && obstacle.shape == NavMeshObstacleShape.Capsule)
                result["height_readback"] = new JObject
                {
                    ["basis"] = "size.y",
                    ["native_getter"] = obstacle.height,
                    ["native_getter_differs"] = obstacle.height != obstacle.size.y,
                };
            if (kind == "surface")
            {
                NavMeshData data = NavigationAccess.Get(component, "navMeshData") as NavMeshData;
                result["has_baked_data"] = data != null;
                result["data_asset_path"] = data == null ? null : AssetDatabase.GetAssetPath(data);
                // NavMeshData exposes no public baked agent-type getter in supported Unity versions.
                result["data_agent_type_id"] = null;
                result["data_agent_type_available"] = false;
                result["data_agent_type_limitation"] =
                    "Surface properties.agentTypeID is current authoring configuration, not verified provenance of existing baked data.";
            }
            if (component is NavMeshAgent agent)
            {
                result["is_on_nav_mesh"] = agent.isOnNavMesh;
                result["path_pending"] = agent.isActiveAndEnabled && agent.isOnNavMesh ? new JValue(agent.pathPending) : null;
                result["path_status"] = agent.isActiveAndEnabled && agent.isOnNavMesh ? new JValue(agent.pathStatus.ToString()) : null;
            }
            return result;
        }

        private static object ReadProperty(Component component, string field)
        {
            // Unity's capsule inspector displays full height (m_Extents.y * 2). Some
            // native height getters return the half extent although the setter stores
            // the full authored size. Observe geometry without compensating the setter.
            if (field == "height" && component is NavMeshObstacle obstacle && obstacle.shape == NavMeshObstacleShape.Capsule)
                return obstacle.size.y;
            return NavigationAccess.Get(component, field);
        }

        internal static object Add(JObject p)
        {
            RequireEditMode();
            Scene scene = NavigationAccess.Scene(p);
            Type type = NavigationAccess.Kind((string)p["kind"]);
            GameObject go = UnityObjectIdCompat.InstanceIDToObjectCompat(NavigationAccess.Integer(p, "target")) as GameObject;
            if (go == null || go.scene != scene || EditorUtility.IsPersistent(go))
                throw new ArgumentException("add requires a GameObject instance ID in the selected scene.");
            if (go.GetComponents(type).Length != 0)
                throw new ArgumentException("The target already has this navigation component.");
            string kind = (string)p["kind"];
            var updates = ValidateUpdates(type, kind, p["properties"], true);
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("Add Navigation " + kind);
            Component component = null;
            try
            {
                component = Undo.AddComponent(go, type);
                if (component == null)
                    throw new InvalidOperationException("Unity did not create the requested navigation component.");
                Undo.RecordObject(component, "Configure Navigation " + kind);
                foreach (var update in updates)
                    update.Key.SetValue(component, update.Value);
                if (kind == "link")
                    component.GetType().GetMethod("UpdateLink", Type.EmptyTypes)?.Invoke(component, null);
                Undo.FlushUndoRecordObjects();
                PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                EditorUtility.SetDirty(component);
            }
            catch
            {
                // Only the exact component returned by our AddComponent call is owned here.
                // Do not rewind the Undo stack: user callbacks can register unrelated work.
                if (component != null)
                    Undo.DestroyObjectImmediate(component);
                Undo.CollapseUndoOperations(group);
                throw;
            }
            MCPForUnity.Editor.Helpers.SceneEditing.MarkDirty(scene);
            Undo.CollapseUndoOperations(group);
            return AuthoredResult(component, updates, "Navigation component added and configured; save scene explicitly.");
        }

        internal static object Configure(JObject p)
        {
            RequireEditMode();
            Component component = NavigationAccess.Component(p);
            if (NavigationBakeJobs.Busy(component))
                throw new InvalidOperationException("A bake is pending for this surface; configuration is refused until it finishes or is cancelled.");
            string kind = (string)p["kind"];
            var updates = ValidateUpdates(component.GetType(), kind, p["properties"], false);
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("Configure Navigation " + kind);
            Undo.RecordObject(component, "Configure Navigation " + kind);
            try
            {
                foreach (var update in updates)
                    update.Key.SetValue(component, update.Value);
                if (kind == "link")
                    component.GetType().GetMethod("UpdateLink", Type.EmptyTypes)?.Invoke(component, null);
                Undo.FlushUndoRecordObjects();
                PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                EditorUtility.SetDirty(component);
                MCPForUnity.Editor.Helpers.SceneEditing.MarkDirty(component.gameObject.scene);
                Undo.CollapseUndoOperations(group);
            }
            catch
            {
                Undo.FlushUndoRecordObjects();
                Undo.RevertAllDownToGroup(group);
                if (kind == "link")
                    component.GetType().GetMethod("UpdateLink", Type.EmptyTypes)?.Invoke(component, null);
                throw;
            }
            return AuthoredResult(component, updates, "Navigation configuration applied; save scene explicitly.");
        }

        private static List<KeyValuePair<PropertyInfo, object>> ValidateUpdates(Type type, string kind, JToken properties, bool optional)
        {
            var updates = new List<KeyValuePair<PropertyInfo, object>>();
            if (optional && properties == null)
                return updates;
            if (!(properties is JObject patch) || patch.Count == 0 || patch.Count > 24)
                throw new ArgumentException("properties must contain 1..24 explicit supported settings.");
            foreach (JProperty item in patch.Properties())
            {
                if (!Fields[kind].Contains(item.Name))
                    throw new ArgumentException("Unsupported " + kind + " setting: " + item.Name);
                PropertyInfo field = type.GetProperty(item.Name);
                if (!ConfigurableProperty(field))
                    throw new ArgumentException("Setting is unavailable in this installed version: " + item.Name);
                updates.Add(new KeyValuePair<PropertyInfo, object>(field, ConvertValue(field, item.Value)));
            }
            return updates;
        }

        private static object AuthoredResult(Component component, List<KeyValuePair<PropertyInfo, object>> updates, string message)
        {
            JObject result = new JObject { ["component_id"] = component.GetInstanceIDCompat(), ["changed"] = true };
            var findings = new JArray();
            var warnings = new JArray();
            var observed = new JObject();
            bool complete = true;
            try
            {
                result.Merge(Read(component));
                foreach (var update in updates)
                {
                    object actual = ReadProperty(component, update.Key.Name);
                    observed[update.Key.Name] = result["properties"]?[update.Key.Name]?.DeepClone();
                    if (!Equals(actual, update.Value))
                        findings.Add("Configured property was not retained: " + update.Key.Name);
                }
                if (component is Behaviour behaviour && !behaviour.enabled)
                    warnings.Add("component_disabled");
                if ((string)result["kind"] == "surface" && !(bool)result["has_baked_data"])
                    warnings.Add("surface_has_no_baked_data; bake explicitly when ready");
                if (component is NavMeshAgent && !(bool)result["is_on_nav_mesh"])
                    warnings.Add("agent_not_on_nav_mesh; no bake or path query was performed");
                if (component.GetComponent<NavMeshAgent>() != null && component.GetComponent<NavMeshObstacle>() != null)
                    warnings.Add("agent_and_obstacle_share_game_object");
            }
            catch (Exception ex)
            {
                complete = false;
                findings.Add("Authoring succeeded but readback was unavailable: " + ex.GetBaseException().Message);
            }
            result["warnings"] = warnings;
            result["verification"] = new JObject
            {
                ["status"] =
                    !complete ? "incomplete"
                    : findings.Count > 0 ? "issues_found"
                    : "passed",
                ["scope"] = "configured_component_property_readback_and_static_warnings; no bake or path execution",
                ["complete"] = complete,
                ["observed_values"] = observed,
                ["findings"] = findings,
                ["further_fixes_required"] = complete ? new JValue(findings.Count > 0) : JValue.CreateNull(),
            };
            return new SuccessResponse(message, result);
        }

        private static object ConvertValue(PropertyInfo property, JToken token)
        {
            string name = property.Name;
            Type type = property.PropertyType;
            if (type == typeof(bool))
            {
                if (token.Type != JTokenType.Boolean)
                    throw new ArgumentException(name + " must be boolean.");
                return token.Value<bool>();
            }
            if (type == typeof(Vector3))
            {
                Vector3 value = NavigationAccess.Vector(token, name);
                if (name == "size" && (value.x <= 0 || value.y <= 0 || value.z <= 0))
                    throw new ArgumentException("size components must be positive.");
                return value;
            }
            if (type.IsEnum)
            {
                if (token.Type != JTokenType.String || !Enum.IsDefined(type, token.ToString()))
                    throw new ArgumentException(name + " must be a supported named enum value.");
                return Enum.Parse(type, token.ToString());
            }
            if (type == typeof(int) || type == typeof(LayerMask))
            {
                int value = NavigationAccess.Integer(new JObject { [name] = token }, name);
                if (name == "agentTypeID")
                    NavigationAccess.AgentType(value);
                if (name == "area" || name == "defaultArea")
                    NavigationAccess.Area(value);
                if (name == "avoidancePriority" && (value < 0 || value > 99))
                    throw new ArgumentException("avoidancePriority must be 0..99.");
                if (name == "tileSize" && (value < 16 || value > 1024))
                    throw new ArgumentException("tileSize must be 16..1024.");
                if (type == typeof(LayerMask))
                    return (LayerMask)value;
                return value;
            }
            if (type == typeof(float))
            {
                float value = NavigationAccess.Number(token, name);
                if (name != "baseOffset" && name != "costModifier" && value < 0)
                    throw new ArgumentException(name + " must be nonnegative.");
                if ((name == "height" || name == "radius" || name == "voxelSize") && value <= 0)
                    throw new ArgumentException(name + " must be positive.");
                if (name == "costModifier" && value < 0 && value != -1)
                    throw new ArgumentException("costModifier must be -1 (area default) or nonnegative.");
                return value;
            }
            throw new ArgumentException("Unsupported installed property type: " + name);
        }

        internal static void RequireEditMode()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("Navigation authoring requires stable Edit mode.");
        }
    }
}
#endif
