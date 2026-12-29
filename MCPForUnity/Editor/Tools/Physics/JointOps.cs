#if MCP_FOR_UNITY_PHYSICS && MCP_FOR_UNITY_PHYSICS2D
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.Physics
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class JointOps
    {
        private static readonly Dictionary<string, Type> JointTypes3D = new Dictionary<string, Type>
        {
            { "fixed", typeof(FixedJoint) },
            { "hinge", typeof(HingeJoint) },
            { "spring", typeof(SpringJoint) },
            { "character", typeof(CharacterJoint) },
            { "configurable", typeof(ConfigurableJoint) },
        };

        private static readonly Dictionary<string, Type> JointTypes2D = new Dictionary<string, Type>
        {
            { "distance", typeof(DistanceJoint2D) },
            { "fixed", typeof(FixedJoint2D) },
            { "friction", typeof(FrictionJoint2D) },
            { "hinge", typeof(HingeJoint2D) },
            { "relative", typeof(RelativeJoint2D) },
            { "slider", typeof(SliderJoint2D) },
            { "spring", typeof(SpringJoint2D) },
            { "target", typeof(TargetJoint2D) },
            { "wheel", typeof(WheelJoint2D) },
        };

        public static object AddJoint(JObject @params)
        {
            var p = new ToolParams(@params);

            var targetResult = p.GetRequired("target");
            var errorObj = targetResult.GetOrError(out _);
            if (errorObj != null)
                return errorObj;

            var jointTypeResult = p.GetRequired("joint_type");
            errorObj = jointTypeResult.GetOrError(out string jointTypeStr);
            if (errorObj != null)
                return errorObj;

            string searchMethod = p.Get("search_method");

            var selectionError = GameObjectLookup.ResolveMutationTarget(@params["target"], searchMethod, includeInactive: true, out var go);
            if (selectionError != null)
                return selectionError;

            string dimensionParam = p.Get("dimension")?.ToLowerInvariant();
            bool is3D = go.GetComponent<Rigidbody>() != null;
            bool has2DRb = go.GetComponent<Rigidbody2D>() != null;
            bool is2D;

            if (dimensionParam == "2d")
            {
                if (!has2DRb)
                    return new ErrorResponse($"Target '{go.name}' has no Rigidbody2D.");
                is2D = true;
            }
            else if (dimensionParam == "3d")
            {
                if (!is3D)
                    return new ErrorResponse($"Target '{go.name}' has no Rigidbody.");
                is2D = false;
            }
            else if (!string.IsNullOrEmpty(dimensionParam))
            {
                return new ErrorResponse($"Invalid dimension: '{dimensionParam}'. Use '3d' or '2d'.");
            }
            else
            {
                // Auto-detect; if both, prefer 3D (3D is the default physics)
                is2D = has2DRb && !is3D;
            }

            if (!is2D && !is3D)
                return new ErrorResponse($"Target '{go.name}' has no Rigidbody or Rigidbody2D. Add one before adding a joint.");

            string key = jointTypeStr.ToLowerInvariant();
            var typeMap = is2D ? JointTypes2D : JointTypes3D;

            if (!typeMap.TryGetValue(key, out Type jointComponentType))
            {
                string validTypes = string.Join(", ", typeMap.Keys);
                string dimension = is2D ? "2D" : "3D";
                return new ErrorResponse($"Unknown {dimension} joint type: '{jointTypeStr}'. Valid types: {validTypes}.");
            }

            // Validate connected body before mutating the scene
            JToken connectedBodyTarget = p.GetRaw("connected_body");
            GameObject connectedGo = null;
            if (connectedBodyTarget != null && connectedBodyTarget.Type != JTokenType.Null && !string.IsNullOrEmpty(connectedBodyTarget.ToString()))
            {
                var connectedError = GameObjectLookup.ResolveMutationTarget(
                    connectedBodyTarget,
                    searchMethod,
                    includeInactive: true,
                    out connectedGo,
                    "connected_body"
                );
                if (connectedError != null)
                    return connectedError;

                if (is2D)
                {
                    if (connectedGo.GetComponent<Rigidbody2D>() == null)
                        return new ErrorResponse($"Connected body '{connectedGo.name}' has no Rigidbody2D.");
                }
                else
                {
                    if (connectedGo.GetComponent<Rigidbody>() == null)
                        return new ErrorResponse($"Connected body '{connectedGo.name}' has no Rigidbody.");
                }
            }

            foreach (var field in new[] { "motor", "limits", "spring", "drive" })
            {
                var option = p.GetRaw(field);
                if (option != null && option.Type != JTokenType.Null)
                    return new ErrorResponse($"'{field}' requires configure_joint after add_joint.");
            }
            if (p.GetRaw("properties") is JToken input && input.Type != JTokenType.Null && input is not JObject)
                return new ErrorResponse("'properties' must be an object.");
            var properties = p.GetRaw("properties") as JObject;
            if (connectedGo != null && properties?["connectedBody"] != null)
                return new ErrorResponse("'connected_body' conflicts with 'properties.connectedBody'.");
            var propertyChanges = PrepareProperties(jointComponentType, properties);

            var joint = Undo.AddComponent(go, jointComponentType);
            if (joint == null)
                return new ErrorResponse($"Failed to add {jointComponentType.Name} to '{go.name}'.");

            // Set connected body now that the joint is created
            if (connectedGo != null)
            {
                if (is2D)
                    ((Joint2D)joint).connectedBody = connectedGo.GetComponent<Rigidbody2D>();
                else
                    ((Joint)joint).connectedBody = connectedGo.GetComponent<Rigidbody>();
            }

            // Set properties via reflection if provided
            foreach (var change in propertyChanges)
                change(joint);

            EditorUtility.SetDirty(go);

            return new
            {
                success = true,
                message = $"{jointComponentType.Name} added to '{go.name}'.",
                data = new
                {
                    jointType = jointComponentType.Name,
                    instanceID = joint.GetInstanceIDCompat(),
                    gameObjectInstanceID = go.GetInstanceIDCompat(),
                    verification = PhysicsValidationOps.Observe(joint, p.GetRaw("properties") as JObject),
                },
            };
        }

        public static object ConfigureJoint(JObject @params)
        {
            var p = new ToolParams(@params);

            var targetResult = p.GetRequired("target");
            var errorObj = targetResult.GetOrError(out _);
            if (errorObj != null)
                return errorObj;

            string searchMethod = p.Get("search_method");

            var selectionError = GameObjectLookup.ResolveMutationTarget(@params["target"], searchMethod, includeInactive: true, out var go);
            if (selectionError != null)
                return selectionError;

            string jointTypeStr = p.Get("joint_type");
            int? componentIndex = ParamCoercion.CoerceIntNullable(@params["componentIndex"] ?? @params["component_index"]);

            if (componentIndex.HasValue && string.IsNullOrEmpty(jointTypeStr))
                return new ErrorResponse("component_index requires joint_type to be specified.");

            Component joint = ResolveJoint(go, jointTypeStr, componentIndex, out int foundCount);
            if (joint == null)
            {
                if (componentIndex.HasValue && foundCount >= 0)
                    return new ErrorResponse($"component_index {componentIndex.Value} out of range. Found {foundCount} joint(s) on '{go.name}'.");

                if (!string.IsNullOrEmpty(jointTypeStr))
                    return new ErrorResponse($"No joint of type '{jointTypeStr}' found on '{go.name}'.");

                // Check if multiple joints exist to give a better error
                var joints3D = go.GetComponents<Joint>();
                var joints2D = go.GetComponents<Joint2D>();
                int total = joints3D.Length + joints2D.Length;
                if (total > 1)
                    return new ErrorResponse($"Multiple joints found on '{go.name}' ({total} total). Specify 'joint_type' to target a specific joint.");

                return new ErrorResponse($"No joint found on '{go.name}'.");
            }
            // Validate structured sections before any direct setters or Undo capture.
            foreach (var section in new[] { "motor", "limits", "spring", "drive", "properties" })
            {
                var token = p.GetRaw(section);
                if (token != null && token.Type != JTokenType.Null && token is not JObject)
                    return new ErrorResponse($"'{section}' must be an object.");
                if (section != "properties" && token is JObject fields && PhysicsValidationOps.RejectNullValues(fields) is ErrorResponse error)
                    return error;
            }

            var properties = p.GetRaw("properties") as JObject;
            if (properties != null && CheckSectionWrites(p, joint, properties) is ErrorResponse conflict)
                return conflict;
            var changes = new List<Action>();

            var configured = new List<string>();

            // Motor configuration (HingeJoint)
            var motorToken = p.GetRaw("motor") as JObject;
            if (motorToken != null)
            {
                if (!Only(motorToken, "targetVelocity", "force", "freeSpin"))
                    return new ErrorResponse("Expected targetVelocity, force or freeSpin in motor.");
                if (joint is HingeJoint hingeForMotor)
                {
                    var motor = hingeForMotor.motor;
                    if (motorToken["targetVelocity"] != null)
                        motor.targetVelocity = motorToken["targetVelocity"].ReadScalar<float>();
                    if (motorToken["force"] != null)
                        motor.force = motorToken["force"].ReadScalar<float>();
                    if (motorToken["freeSpin"] != null)
                        motor.freeSpin = motorToken["freeSpin"].ReadScalar<bool>();
                    changes.Add(() => hingeForMotor.motor = motor);
                    changes.Add(() => hingeForMotor.useMotor = true);
                    configured.Add("motor");
                }
                else
                {
                    return new ErrorResponse($"Motor configuration is only supported on HingeJoint, not {joint.GetType().Name}.");
                }
            }

            // Limits configuration (HingeJoint)
            var limitsToken = p.GetRaw("limits") as JObject;
            if (limitsToken != null)
            {
                if (!Only(limitsToken, "min", "max", "bounciness"))
                    return new ErrorResponse("Expected min, max or bounciness in limits.");
                if (joint is HingeJoint hingeForLimits)
                {
                    var limits = hingeForLimits.limits;
                    if (limitsToken["min"] != null)
                        limits.min = limitsToken["min"].ReadScalar<float>();
                    if (limitsToken["max"] != null)
                        limits.max = limitsToken["max"].ReadScalar<float>();
                    if (limitsToken["bounciness"] != null)
                        limits.bounciness = limitsToken["bounciness"].ReadScalar<float>();
                    changes.Add(() => hingeForLimits.limits = limits);
                    changes.Add(() => hingeForLimits.useLimits = true);
                    configured.Add("limits");
                }
                else
                {
                    return new ErrorResponse($"Limits configuration is only supported on HingeJoint, not {joint.GetType().Name}.");
                }
            }

            // Spring configuration (HingeJoint / SpringJoint)
            var springToken = p.GetRaw("spring") as JObject;
            if (springToken != null)
            {
                if (!Only(springToken, "spring", "damper", "targetPosition"))
                    return new ErrorResponse("Expected spring, damper or targetPosition in spring.");
                if (joint is HingeJoint hingeForSpring)
                {
                    var spring = hingeForSpring.spring;
                    if (springToken["spring"] != null)
                        spring.spring = springToken["spring"].ReadScalar<float>();
                    if (springToken["damper"] != null)
                        spring.damper = springToken["damper"].ReadScalar<float>();
                    if (springToken["targetPosition"] != null)
                        spring.targetPosition = springToken["targetPosition"].ReadScalar<float>();
                    changes.Add(() => hingeForSpring.spring = spring);
                    changes.Add(() => hingeForSpring.useSpring = true);
                    configured.Add("spring");
                }
                else if (joint is SpringJoint springJoint)
                {
                    if (springToken["spring"] != null)
                    {
                        var newSpring = springToken["spring"].ReadScalar<float>();
                        changes.Add(() => springJoint.spring = newSpring);
                    }
                    if (springToken["damper"] != null)
                    {
                        var newDamper = springToken["damper"].ReadScalar<float>();
                        changes.Add(() => springJoint.damper = newDamper);
                    }
                    if (springToken["targetPosition"] != null)
                    {
                        var newMinDistance = springToken["targetPosition"].ReadScalar<float>();
                        changes.Add(() => springJoint.minDistance = newMinDistance);
                    }
                    configured.Add("spring");
                }
                else
                {
                    return new ErrorResponse($"Spring configuration is only supported on HingeJoint/SpringJoint, not {joint.GetType().Name}.");
                }
            }

            // Drive configuration (ConfigurableJoint)
            var driveToken = p.GetRaw("drive") as JObject;
            if (driveToken != null)
            {
                if (joint is ConfigurableJoint)
                {
                    if (
                        !Only(
                            driveToken,
                            nameof(ConfigurableJoint.xDrive),
                            nameof(ConfigurableJoint.yDrive),
                            nameof(ConfigurableJoint.zDrive),
                            nameof(ConfigurableJoint.angularXDrive),
                            nameof(ConfigurableJoint.angularYZDrive),
                            nameof(ConfigurableJoint.slerpDrive)
                        )
                    )
                        return new ErrorResponse("Expected one or more ConfigurableJoint drive names.");
                    foreach (var section in driveToken.Properties())
                        if (section.Value is not JObject settings || settings.Count == 0)
                            return new ErrorResponse($"'{section.Name}' requires a nonempty drive object.");
                    foreach (var change in PrepareProperties(joint.GetType(), driveToken))
                        changes.Add(() => change(joint));
                    configured.Add("drive");
                }
                else
                {
                    return new ErrorResponse($"Drive configuration is only supported on ConfigurableJoint, not {joint.GetType().Name}.");
                }
            }

            // Direct property setting
            if (properties != null)
            {
                foreach (var change in PrepareProperties(joint.GetType(), properties))
                    changes.Add(() => change(joint));
                configured.Add("properties");
            }

            Undo.RecordObject(joint, $"Configure {joint.GetType().Name}");
            foreach (var change in changes)
                change();
            if (PrefabUtility.IsPartOfPrefabInstance(joint))
                PrefabUtility.RecordPrefabInstancePropertyModifications(joint);
            EditorUtility.SetDirty(joint);

            return new
            {
                success = true,
                message = $"Configured {joint.GetType().Name} on '{go.name}': {string.Join(", ", configured)}.",
                data = new
                {
                    jointType = joint.GetType().Name,
                    configured,
                    instanceID = joint.GetInstanceIDCompat(),
                    verification = PhysicsValidationOps.Observe(joint, properties),
                },
            };
        }

        public static object RemoveJoint(JObject @params)
        {
            var p = new ToolParams(@params);

            var targetResult = p.GetRequired("target");
            var errorObj = targetResult.GetOrError(out _);
            if (errorObj != null)
                return errorObj;

            string searchMethod = p.Get("search_method");

            var selectionError = GameObjectLookup.ResolveMutationTarget(@params["target"], searchMethod, includeInactive: true, out var go);
            if (selectionError != null)
                return selectionError;

            string jointTypeStr = p.Get("joint_type");
            int? componentIndex = ParamCoercion.CoerceIntNullable(@params["componentIndex"] ?? @params["component_index"]);

            if (componentIndex.HasValue && string.IsNullOrEmpty(jointTypeStr))
                return new ErrorResponse("component_index requires joint_type to be specified.");

            var jointsToRemove = new List<Component>();

            if (!string.IsNullOrEmpty(jointTypeStr))
            {
                // Remove specific joint type
                bool is2D = go.GetComponent<Rigidbody2D>() != null;
                var typeMap = is2D ? JointTypes2D : JointTypes3D;
                string key = jointTypeStr.ToLowerInvariant();

                if (!typeMap.TryGetValue(key, out Type jointComponentType))
                {
                    string validTypes = string.Join(", ", typeMap.Keys);
                    string dimension = is2D ? "2D" : "3D";
                    return new ErrorResponse($"Unknown {dimension} joint type: '{jointTypeStr}'. Valid types: {validTypes}.");
                }

                var components = go.GetComponents(jointComponentType);
                if (components.Length == 0 && !componentIndex.HasValue)
                    return new ErrorResponse($"No joints of type '{jointTypeStr}' found on '{go.name}'.");
                int index = componentIndex ?? 0;
                if (index < 0 || index >= components.Length)
                    return new ErrorResponse(
                        $"component_index {index} out of range. Found {components.Length} '{jointComponentType.Name}' joint(s) on '{go.name}'."
                    );
                jointsToRemove.Add(components[index]);
            }
            else
            {
                // Remove ALL joints (both 3D and 2D)
                var joints3D = go.GetComponents<Joint>();
                var joints2D = go.GetComponents<Joint2D>();
                jointsToRemove.AddRange(joints3D);
                jointsToRemove.AddRange(joints2D);
            }

            if (jointsToRemove.Count == 0)
                return new ErrorResponse($"No joints found on '{go.name}'.");

            int removedCount = 0;
            var verification = new PostEditVerification.Batch();
            foreach (var joint in jointsToRemove)
            {
                verification.Capture(joint, removed: true);
                Undo.DestroyObjectImmediate(joint);
                removedCount++;
            }

            EditorUtility.SetDirty(go);

            return new
            {
                success = true,
                message = $"Removed {removedCount} joint(s) from '{go.name}'.",
                data = new
                {
                    removedCount,
                    gameObjectInstanceID = go.GetInstanceIDCompat(),
                    verification = verification.Observe(),
                },
            };
        }

        private static Component ResolveJoint(GameObject go, string jointTypeStr, int? index, out int foundCount)
        {
            foundCount = -1;
            if (!string.IsNullOrEmpty(jointTypeStr))
            {
                bool is2D = go.GetComponent<Rigidbody2D>() != null;
                var typeMap = is2D ? JointTypes2D : JointTypes3D;
                string key = jointTypeStr.ToLowerInvariant();

                if (typeMap.TryGetValue(key, out Type jointType))
                {
                    if (index.HasValue)
                    {
                        var components = go.GetComponents(jointType);
                        foundCount = components.Length;
                        if (index.Value < 0 || index.Value >= components.Length)
                            return null;
                        return components[index.Value];
                    }
                    return go.GetComponent(jointType);
                }

                return null;
            }

            // Auto-detect: find the single joint on the GO
            var joints3D = go.GetComponents<Joint>();
            var joints2D = go.GetComponents<Joint2D>();

            int totalCount = joints3D.Length + joints2D.Length;
            if (totalCount == 1)
                return joints3D.Length == 1 ? (Component)joints3D[0] : joints2D[0];

            return null;
        }

        // A direct patch can extend a structured section. Only overlapping members conflict.
        private static ErrorResponse CheckSectionWrites(ToolParams request, Component joint, JObject properties)
        {
            ErrorResponse CheckPatch(string name, JObject section)
            {
                if (properties[name] is not JObject direct)
                    return null;
                foreach (var field in section.Properties())
                    if (direct.GetValue(field.Name, StringComparison.OrdinalIgnoreCase) != null)
                        return new ErrorResponse($"'{field.Path}' conflicts with 'properties.{name}.{field.Name}'.");
                return null;
            }

            if (joint is HingeJoint)
            {
                foreach (var (section, flag) in new[] { ("motor", "useMotor"), ("limits", "useLimits"), ("spring", "useSpring") })
                {
                    if (request.GetRaw(section) is not JObject values)
                        continue;
                    if (properties[flag] != null)
                        return new ErrorResponse($"'{section}' enables '{flag}' and conflicts with 'properties.{flag}'.");
                    if (CheckPatch(section, values) is ErrorResponse duplicate)
                        return duplicate;
                }
            }
            if (joint is SpringJoint && request.GetRaw("spring") is JObject spring)
                foreach (var field in spring.Properties())
                {
                    string key = field.Name == "targetPosition" ? "minDistance" : field.Name;
                    if (properties[key] != null)
                        return new ErrorResponse($"'{field.Path}' conflicts with 'properties.{key}'.");
                }
            if (joint is ConfigurableJoint && request.GetRaw("drive") is JObject drive)
                foreach (var field in drive.Properties())
                    if (field.Value is JObject values && CheckPatch(field.Name, values) is ErrorResponse duplicate)
                        return duplicate;
            return null;
        }

        private static bool Only(JObject section, params string[] allowed)
        {
            foreach (var field in section.Properties())
                if (Array.IndexOf(allowed, field.Name) < 0)
                    return false;
            return section.Count > 0;
        }

        private static List<Action<Component>> PrepareProperties(Type type, JObject properties)
        {
            var changes = new List<Action<Component>>();
            if (properties == null)
                return changes;

            foreach (var prop in properties.Properties())
            {
                const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
                var property = type.GetProperty(prop.Name, flags);
                MemberInfo member = property != null && property.CanWrite ? (MemberInfo)property : type.GetField(prop.Name, flags);
                // Unknown top-level direct keys have historically been ignored.
                if (member == null)
                    continue;
                Type valueType = member is PropertyInfo writable ? writable.PropertyType : ((FieldInfo)member).FieldType;
                JToken input = prop.Value;
                if (valueType.IsValueType && (input.Type == JTokenType.Null || input is JArray array && array.Any(item => item.Type == JTokenType.Null)))
                    throw new ArgumentException($"'{prop.Path}' cannot contain null.");
                bool patch = PropertyConversion.IsPatch(input, valueType);
                // Validate every field, including nested keys, before AddComponent or the
                // first setter. Overlay patches on Unity defaults and preceding sections.
                object prepared = patch ? PropertyConversion.PrepareValue(input, valueType) : ConvertValue(input, valueType);
                changes.Add(component =>
                {
                    object value = patch ? PropertyConversion.MemberValue(component, member, input, prepared, component) : prepared;
                    if (member is PropertyInfo propertyInfo)
                        propertyInfo.SetValue(component, value);
                    else
                        ((FieldInfo)member).SetValue(component, value);
                });
            }
            return changes;
        }

        private static object ConvertValue(JToken token, Type targetType)
        {
            if (targetType == typeof(float))
                return token.ReadScalar<float>();
            if (targetType == typeof(int))
                return token.ReadScalar<int>();
            if (targetType == typeof(bool))
                return token.ReadScalar<bool>();
            if (targetType == typeof(string))
                return token.Value<string>();
            if (targetType == typeof(Vector3))
            {
                var arr = token as JArray;
                if (arr != null && arr.Count >= 3)
                    return new Vector3(arr[0].ReadScalar<float>(), arr[1].ReadScalar<float>(), arr[2].ReadScalar<float>());
            }
            if (targetType == typeof(Vector2))
            {
                var arr = token as JArray;
                if (arr != null && arr.Count >= 2)
                    return new Vector2(arr[0].ReadScalar<float>(), arr[1].ReadScalar<float>());
            }

            return PropertyConversion.ConvertToType(token, targetType);
        }
    }
}

#endif
