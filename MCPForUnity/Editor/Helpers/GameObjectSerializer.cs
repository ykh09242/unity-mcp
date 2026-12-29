using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Runtime.Helpers;
using MCPForUnity.Runtime.Serialization; // For Converters
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>
    /// Handles serialization of GameObjects and Components for MCP responses.
    /// Includes reflection helpers and caching for performance.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public static class GameObjectSerializer
    {
        // --- Data Serialization ---

        /// <summary>
        /// Creates a serializable representation of a GameObject.
        /// </summary>
        public static object GetGameObjectData(GameObject go)
        {
            if (go == null)
                return null;
            var transform = go.transform;
            var parent = transform.parent;
            var position = transform.position;
            var localPosition = transform.localPosition;
            var rotation = transform.rotation.eulerAngles;
            var localRotation = transform.localRotation.eulerAngles;
            var scale = transform.localScale;
            var forward = transform.forward;
            var up = transform.up;
            var right = transform.right;
            return new
            {
                name = go.name,
                instanceID = go.GetInstanceIDCompat(),
                tag = go.tag,
                layer = go.layer,
                activeSelf = go.activeSelf,
                activeInHierarchy = go.activeInHierarchy,
                isStatic = GameObjectUtility.GetStaticEditorFlags(go) != 0,
                scenePath = go.scene.path, // Identify which scene it belongs to
                transform = new // Serialize transform components carefully to avoid JSON issues
                {
                    // Serialize Vector3 components individually to prevent self-referencing loops.
                    // The default serializer can struggle with properties like Vector3.normalized.
                    position = new
                    {
                        x = position.x,
                        y = position.y,
                        z = position.z,
                    },
                    localPosition = new
                    {
                        x = localPosition.x,
                        y = localPosition.y,
                        z = localPosition.z,
                    },
                    rotation = new
                    {
                        x = rotation.x,
                        y = rotation.y,
                        z = rotation.z,
                    },
                    localRotation = new
                    {
                        x = localRotation.x,
                        y = localRotation.y,
                        z = localRotation.z,
                    },
                    scale = new
                    {
                        x = scale.x,
                        y = scale.y,
                        z = scale.z,
                    },
                    forward = new
                    {
                        x = forward.x,
                        y = forward.y,
                        z = forward.z,
                    },
                    up = new
                    {
                        x = up.x,
                        y = up.y,
                        z = up.z,
                    },
                    right = new
                    {
                        x = right.x,
                        y = right.y,
                        z = right.z,
                    },
                },
                parentInstanceID = parent != null ? parent.gameObject.GetInstanceIDCompat() : 0,
                // Optionally include components, but can be large
                // components = go.GetComponents<Component>().Select(c => GetComponentData(c)).ToList()
                // Or just component names:
                componentNames = go.GetComponents<Component>().Where(c => c != null).Select(c => c.GetType().FullName).ToList(),
            };
        }

        // --- Metadata Caching for Reflection ---
        private class CachedMetadata
        {
            public readonly List<PropertyInfo> SerializableProperties;
            public readonly List<FieldInfo> SerializableFields;
            public readonly List<PropertyInfo> SafeProperties;
            public readonly string[] SkippedProperties;

            public CachedMetadata(List<PropertyInfo> properties, List<FieldInfo> fields)
            {
                SerializableProperties = properties;
                SerializableFields = fields;
                SafeProperties = properties.Where(IsSafeNativeProperty).ToList();
                SkippedProperties = properties.Except(SafeProperties).Select(property => property.Name).ToArray();
            }
        }

        // Key becomes Tuple<Type, bool>
        private static readonly Dictionary<Tuple<Type, bool>, CachedMetadata> _metadataCache = new Dictionary<Tuple<Type, bool>, CachedMetadata>();

        // --- End Metadata Caching ---

        /// <summary>
        /// Checks if a type is or derives from a type with the specified full name.
        /// Used to detect special-case components including their subclasses.
        /// </summary>
        private static bool IsOrDerivedFrom(Type type, string baseTypeFullName)
        {
            Type current = type;
            while (current != null)
            {
                if (current.FullName == baseTypeFullName)
                    return true;
                current = current.BaseType;
            }
            return false;
        }

        // Type full names that are known to crash the Editor when accessed via reflection.
        // Photon Fusion uses IL weaving to inject fields with these types into NetworkBehaviour
        // subclasses. They contain native/unmanaged memory and cannot be safely serialized.
        private static readonly HashSet<string> _crashingTypeNames = new HashSet<string>
        {
            "Fusion.NetworkBehaviourBuffer",
            "Fusion.NetworkBehaviourCallbackBuffer",
            "Fusion.Networked+Internals",
            "Fusion.Changed`1",
        };
        private static readonly PropertyInfo _isByRefLikeProperty = typeof(Type).GetProperty("IsByRefLike");

        /// <summary>
        /// Checks if a type is unsafe to access via reflection or serialize.
        /// Returns true for ref structs (Span, ReadOnlySpan), pointer types,
        /// by-ref types, and known IL-weaved types that crash the Editor.
        /// </summary>
        internal static bool IsUnsafeInspectionType(Type type) => IsUnsafeType(type);

        private static bool IsSafeNativeProperty(PropertyInfo property)
        {
            MethodInfo getter = property.GetGetMethod();
            if (getter == null || getter.IsVirtual)
                return false;
            string assembly = property.DeclaringType.Assembly.GetName().Name;
            return assembly == "UnityEngine" || assembly.StartsWith("UnityEngine.", StringComparison.Ordinal);
        }

        private static bool IsUnsafeType(Type type)
        {
            return IsUnsafeType(type, new HashSet<Type>());
        }

        private static bool IsUnsafeType(Type type, HashSet<Type> visitedTypes)
        {
            if (type == null)
                return false;
            if (!visitedTypes.Add(type))
                return false;

            // Pointer and by-ref types cannot be serialized
            if (type.IsPointer || type.IsByRef)
                return true;

            // Ref structs (Span<>, ReadOnlySpan<>, etc.) cannot be boxed. Use reflection
            // so Unity versions without Type.IsByRefLike still compile.
            if (type.IsValueType && _isByRefLikeProperty != null && (bool)_isByRefLikeProperty.GetValue(type, null))
                return true;

            // Check the type and its generic definition against the blacklist
            string fullName = type.FullName;
            if (fullName != null && _crashingTypeNames.Contains(fullName))
                return true;

            if (type.IsGenericType)
            {
                string genericFullName = type.GetGenericTypeDefinition()?.FullName;
                if (genericFullName != null && _crashingTypeNames.Contains(genericFullName))
                    return true;
            }

            // Catch-all for Fusion buffer types injected by IL weaving
            if (fullName != null && fullName.StartsWith("Fusion.") && fullName.Contains("Buffer"))
                return true;

            // Arrays and generic containers can wrap unsafe Fusion/ref-like types.
            // Newtonsoft.Json would still recurse into those values during serialization.
            Type elementType = type.GetElementType();
            if (elementType != null && IsUnsafeType(elementType, visitedTypes))
                return true;

            foreach (Type genericArgument in type.GetGenericArguments())
            {
                if (IsUnsafeType(genericArgument, visitedTypes))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Serializes a UnityEngine.Object reference to a dictionary with name, instanceID, and assetPath.
        /// Used for consistent serialization of asset references in special-case component handlers.
        /// </summary>
        /// <param name="obj">The Unity object to serialize</param>
        /// <param name="includeAssetPath">Whether to include the asset path (default true)</param>
        /// <returns>A dictionary with the object's reference info, or null if obj is null</returns>
        private static Dictionary<string, object> SerializeAssetReference(UnityEngine.Object obj, bool includeAssetPath = true)
        {
            if (obj == null)
                return null;

            var result = new Dictionary<string, object> { { "name", obj.name }, { "instanceID", obj.GetInstanceIDCompat() } };

            if (includeAssetPath)
            {
                var assetPath = AssetDatabase.GetAssetPath(obj);
                result["assetPath"] = string.IsNullOrEmpty(assetPath) ? null : assetPath;
            }

            return result;
        }

        /// <summary>
        /// Creates a serializable representation of a Component, attempting to serialize
        /// public properties and fields using reflection, with caching and control over non-public fields.
        /// </summary>
        // Add the flag parameter here
        [ThreadStatic]
        private static BoundedResponseJson.Budget _serializationBudget;

        [ThreadStatic]
        private static bool _evaluateGetters;

        [ThreadStatic]
        private static bool _includePrivateFields;

        private static bool RequiresReadyComponent(Component component, string name)
        {
            if (component is Animator animator)
            {
                switch (name)
                {
                    case "bodyPosition":
                    case "bodyRotation":
                        return !animator.isInitialized || !animator.isHuman;
                    case "layerCount":
                    case "parameters":
                    case "parameterCount":
                        return animator.runtimeAnimatorController == null || !animator.isInitialized;
                    case "playbackTime":
                        return animator.recorderMode != AnimatorRecorderMode.Playback;
                }
            }
#if MCP_FOR_UNITY_AI_MODULE
            if (component is UnityEngine.AI.NavMeshAgent agent && (name == "remainingDistance" || name == "isStopped"))
                return !agent.isActiveAndEnabled || !agent.isOnNavMesh;
#endif
            return false;
        }

        public static object GetComponentData(Component c, bool includeNonPublicSerializedFields = true) =>
            GetComponentData(c, includeNonPublicSerializedFields, false);

        public static object GetComponentData(Component c, bool includeNonPublicSerializedFields, bool evaluateGetters) =>
            GetComponentDataBounded(c, new BoundedResponseJson.Budget(), includeNonPublicSerializedFields, evaluateGetters);

        internal static object GetComponentDataBounded(Component c, BoundedResponseJson.Budget budget, bool includeNonPublicSerializedFields = true) =>
            GetComponentDataBounded(c, budget, includeNonPublicSerializedFields, false);

        internal static object GetComponentDataBounded(
            Component c,
            BoundedResponseJson.Budget budget,
            bool includeNonPublicSerializedFields,
            bool evaluateGetters
        )
        {
            if (c == null)
                return null;
            var previous = _serializationBudget;
            bool previousEvaluation = _evaluateGetters;
            bool previousPrivateFields = _includePrivateFields;
            _serializationBudget = budget;
            _evaluateGetters = evaluateGetters;
            _includePrivateFields = includeNonPublicSerializedFields;
            try
            {
                budget.Check();
                var result = GetComponentDataCore(c, includeNonPublicSerializedFields);
                budget.Check();
                return result;
            }
            catch (Exception) when (budget.Exceeded)
            {
                return new Dictionary<string, object>
                {
                    ["typeName"] = c.GetType().FullName,
                    ["instanceID"] = c.GetInstanceIDCompat(),
                    ["serializationError"] = "component_serialization_limit",
                };
            }
            finally
            {
                _serializationBudget = previous;
                _evaluateGetters = previousEvaluation;
                _includePrivateFields = previousPrivateFields;
            }
        }

        private static object GetComponentDataCore(Component c, bool includeNonPublicSerializedFields)
        {
            // --- Add Early Logging ---
            // McpLog.Info($"[GetComponentData] Starting for component: {c?.GetType()?.FullName ?? "null"} (ID: {c?.GetInstanceIDCompat() ?? 0})");
            // --- End Early Logging ---

            if (c == null)
                return null;
            Type componentType = c.GetType();

            // --- Special handling for Transform to avoid reflection crashes and problematic properties ---
            if (componentType == typeof(Transform))
            {
                Transform tr = c as Transform;
                Transform parent = tr.parent;
                Transform root = tr.root;
                // McpLog.Info($"[GetComponentData] Manually serializing Transform (ID: {tr.GetInstanceIDCompat()})");
                return new Dictionary<string, object>
                {
                    { "typeName", componentType.FullName },
                    { "instanceID", tr.GetInstanceIDCompat() },
                    // Manually extract known-safe properties. Avoid Quaternion 'rotation' and 'lossyScale'.
                    { "position", CreateTokenFromValue(tr.position, typeof(Vector3))?.ToObject<object>() ?? new JObject() },
                    { "localPosition", CreateTokenFromValue(tr.localPosition, typeof(Vector3))?.ToObject<object>() ?? new JObject() },
                    { "eulerAngles", CreateTokenFromValue(tr.eulerAngles, typeof(Vector3))?.ToObject<object>() ?? new JObject() }, // Use Euler angles
                    { "localEulerAngles", CreateTokenFromValue(tr.localEulerAngles, typeof(Vector3))?.ToObject<object>() ?? new JObject() },
                    { "localScale", CreateTokenFromValue(tr.localScale, typeof(Vector3))?.ToObject<object>() ?? new JObject() },
                    { "right", CreateTokenFromValue(tr.right, typeof(Vector3))?.ToObject<object>() ?? new JObject() },
                    { "up", CreateTokenFromValue(tr.up, typeof(Vector3))?.ToObject<object>() ?? new JObject() },
                    { "forward", CreateTokenFromValue(tr.forward, typeof(Vector3))?.ToObject<object>() ?? new JObject() },
                    { "parentInstanceID", parent != null ? parent.gameObject.GetInstanceIDCompat() : 0 },
                    { "rootInstanceID", root != null ? root.gameObject.GetInstanceIDCompat() : 0 },
                    { "childCount", tr.childCount },
                    // Include standard Object/Component properties
                    { "name", tr.name },
                    { "tag", tr.tag },
                    { "gameObjectInstanceID", tr.gameObject.GetInstanceIDCompat() },
                };
            }
            // --- End Special handling for Transform ---

            // --- Special handling for Camera to avoid matrix-related crashes ---
            if (componentType == typeof(Camera))
            {
                Camera cam = c as Camera;
                var cameraProperties = new Dictionary<string, object>();

                // List of safe properties to serialize
                var safeProperties = new Dictionary<string, Func<object>>
                {
                    { "nearClipPlane", () => cam.nearClipPlane },
                    { "farClipPlane", () => cam.farClipPlane },
                    { "fieldOfView", () => cam.fieldOfView },
#if !UNITY_7000_0_OR_NEWER
                    // These describe the Built-In Render Pipeline only. SRP selects its path on the renderer asset.
                    { "renderingPath", () => (int)cam.renderingPath },
                    { "actualRenderingPath", () => (int)cam.actualRenderingPath },
#endif
                    { "allowHDR", () => cam.allowHDR },
                    { "allowMSAA", () => cam.allowMSAA },
                    { "allowDynamicResolution", () => cam.allowDynamicResolution },
                    { "forceIntoRenderTexture", () => cam.forceIntoRenderTexture },
                    { "orthographicSize", () => cam.orthographicSize },
                    { "orthographic", () => cam.orthographic },
                    { "opaqueSortMode", () => (int)cam.opaqueSortMode },
                    { "transparencySortMode", () => (int)cam.transparencySortMode },
                    { "depth", () => cam.depth },
                    { "aspect", () => cam.aspect },
                    { "cullingMask", () => cam.cullingMask },
                    { "eventMask", () => cam.eventMask },
                    { "backgroundColor", () => cam.backgroundColor },
                    { "clearFlags", () => (int)cam.clearFlags },
                    { "stereoEnabled", () => cam.stereoEnabled },
                    { "stereoSeparation", () => cam.stereoSeparation },
                    { "stereoConvergence", () => cam.stereoConvergence },
                    { "enabled", () => cam.enabled },
                    { "name", () => cam.name },
                    { "tag", () => cam.tag },
                    {
                        "gameObject",
                        () =>
                            new Dictionary<string, object> { ["name"] = cam.gameObject.name, ["instanceID"] = cam.gameObject.GetInstanceIDCompat() }
                    },
                };

                foreach (var prop in safeProperties)
                {
                    try
                    {
                        var value = prop.Value();
                        if (value != null)
                        {
                            AddSerializableValue(cameraProperties, prop.Key, value.GetType(), value);
                        }
                    }
                    catch (Exception) when (_serializationBudget?.Exceeded != true)
                    {
                        // Silently skip any property that fails
                        continue;
                    }
                }

                return new Dictionary<string, object>
                {
                    { "typeName", componentType.FullName },
                    { "instanceID", cam.GetInstanceIDCompat() },
                    { "properties", cameraProperties },
                };
            }
            // --- End Special handling for Camera ---

            // --- Special handling for UIDocument to avoid infinite loops from VisualElement hierarchy (Issue #585) ---
            // UIDocument.rootVisualElement contains circular parent/child references that cause infinite serialization loops.
            // Use IsOrDerivedFrom to also catch subclasses of UIDocument.
            if (IsOrDerivedFrom(componentType, "UnityEngine.UIElements.UIDocument"))
            {
                var uiDocProperties = new Dictionary<string, object>();
                Type uiDocumentType = componentType;
                while (uiDocumentType.FullName != "UnityEngine.UIElements.UIDocument")
                    uiDocumentType = uiDocumentType.BaseType;

                try
                {
                    // Get panelSettings reference safely
                    var panelSettingsProp = uiDocumentType.GetProperty("panelSettings");
                    if (panelSettingsProp != null)
                    {
                        var panelSettings = panelSettingsProp.GetValue(c) as UnityEngine.Object;
                        uiDocProperties["panelSettings"] = SerializeAssetReference(panelSettings);
                    }

                    // Get visualTreeAsset reference safely (the UXML file)
                    var visualTreeAssetProp = uiDocumentType.GetProperty("visualTreeAsset");
                    if (visualTreeAssetProp != null)
                    {
                        var visualTreeAsset = visualTreeAssetProp.GetValue(c) as UnityEngine.Object;
                        uiDocProperties["visualTreeAsset"] = SerializeAssetReference(visualTreeAsset);
                    }

                    // Get sortingOrder safely
                    var sortingOrderProp = uiDocumentType.GetProperty("sortingOrder");
                    if (sortingOrderProp != null)
                    {
                        uiDocProperties["sortingOrder"] = sortingOrderProp.GetValue(c);
                    }

                    // Get enabled state (from Behaviour base class)
                    var enabledProp = uiDocumentType.GetProperty("enabled");
                    if (enabledProp != null)
                    {
                        uiDocProperties["enabled"] = enabledProp.GetValue(c);
                    }

                    // Get parentUI reference safely (no asset path needed - it's a scene reference)
                    var parentUIProp = uiDocumentType.GetProperty("parentUI");
                    if (parentUIProp != null)
                    {
                        var parentUI = parentUIProp.GetValue(c) as UnityEngine.Object;
                        uiDocProperties["parentUI"] = SerializeAssetReference(parentUI, includeAssetPath: false);
                    }

                    // NOTE: rootVisualElement is intentionally skipped - it contains circular
                    // parent/child references that cause infinite serialization loops
                    uiDocProperties["_note"] = "rootVisualElement skipped to prevent circular reference loops";
                }
                catch (Exception e) when (_serializationBudget?.Exceeded != true)
                {
                    McpLog.Warn($"[GetComponentData] Error reading UIDocument properties: {e.Message}");
                }

                // Return structure matches Camera special handling (typeName, instanceID, properties)
                return new Dictionary<string, object>
                {
                    { "typeName", componentType.FullName },
                    { "instanceID", c.GetInstanceIDCompat() },
                    { "properties", uiDocProperties },
                };
            }
            // --- End Special handling for UIDocument ---

            var data = new Dictionary<string, object> { { "typeName", componentType.FullName }, { "instanceID", c.GetInstanceIDCompat() } };

            // --- Get Cached or Generate Metadata (using new cache key) ---
            Tuple<Type, bool> cacheKey = new Tuple<Type, bool>(componentType, includeNonPublicSerializedFields);
            if (!_metadataCache.TryGetValue(cacheKey, out CachedMetadata cachedData))
            {
                var propertiesToCache = new List<PropertyInfo>();
                var fieldsToCache = new List<FieldInfo>();

                // Traverse the hierarchy from the component type up to MonoBehaviour
                Type currentType = componentType;
                while (currentType != null && currentType != typeof(MonoBehaviour) && currentType != typeof(object))
                {
                    // Get properties declared only at the current type level
                    BindingFlags propFlags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
                    foreach (var propInfo in currentType.GetProperties(propFlags))
                    {
                        // Basic filtering (readable, not indexer, not transform which is handled elsewhere)
                        if (!propInfo.CanRead || propInfo.GetIndexParameters().Length > 0 || propInfo.Name == "transform")
                            continue;
                        // Skip properties whose return type would crash when accessed via reflection
                        // (e.g. Fusion IL-weaved types, Span<>, ReadOnlySpan<>, pointers)
                        if (IsUnsafeType(propInfo.PropertyType))
                            continue;
                        // Add if not already added (handles overrides - keep the most derived version)
                        if (!propertiesToCache.Any(p => p.Name == propInfo.Name))
                        {
                            propertiesToCache.Add(propInfo);
                        }
                    }

                    // Get fields declared only at the current type level (both public and non-public)
                    BindingFlags fieldFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
                    var declaredFields = currentType.GetFields(fieldFlags);

                    // Process the declared Fields for caching
                    foreach (var fieldInfo in declaredFields)
                    {
                        if (fieldInfo.Name.EndsWith("k__BackingField"))
                            continue; // Skip backing fields
                        // Skip fields whose type would crash when accessed via reflection
                        // (e.g. Fusion IL-weaved types, Span<>, ReadOnlySpan<>, pointers)
                        if (IsUnsafeType(fieldInfo.FieldType))
                            continue;

                        // Add if not already added (handles hiding - keep the most derived version)
                        if (fieldsToCache.Any(f => f.Name == fieldInfo.Name))
                            continue;

                        bool shouldInclude = false;
                        if (includeNonPublicSerializedFields)
                        {
                            // If TRUE, include Public OR any NonPublic with [SerializeField] (private/protected/internal)
                            var hasSerializeField = fieldInfo.IsDefined(typeof(SerializeField), inherit: true);
                            shouldInclude = fieldInfo.IsPublic || (!fieldInfo.IsPublic && hasSerializeField);
                        }
                        else // includeNonPublicSerializedFields is FALSE
                        {
                            // If FALSE, include ONLY if it is explicitly Public.
                            shouldInclude = fieldInfo.IsPublic;
                        }

                        if (shouldInclude)
                        {
                            fieldsToCache.Add(fieldInfo);
                        }
                    }

                    // Move to the base type
                    currentType = currentType.BaseType;
                }
                // --- End Hierarchy Traversal ---

                cachedData = new CachedMetadata(propertiesToCache, fieldsToCache);
                _metadataCache[cacheKey] = cachedData; // Add to cache with combined key
            }
            // --- End Get Cached or Generate Metadata ---

            // --- Use cached metadata ---
            var serializablePropertiesOutput = new Dictionary<string, object>();
            Material[] sharedMaterials = null;
            bool sharedMaterialsRead = false;

            Material[] ReadSharedMaterials(Renderer renderer)
            {
                if (!sharedMaterialsRead)
                {
                    sharedMaterials = renderer.sharedMaterials;
                    sharedMaterialsRead = true;
                }
                return sharedMaterials;
            }

            // --- Add Logging Before Property Loop ---
            // McpLog.Info($"[GetComponentData] Starting property loop for {componentType.Name}...");
            // --- End Logging Before Property Loop ---

            // Use cached properties
            data["inspectionMode"] = _evaluateGetters ? "evaluate_getters" : "fields_and_safe_properties";
            if (!_evaluateGetters && cachedData.SkippedProperties.Length > 0)
                data["skippedProperties"] = cachedData.SkippedProperties;
            List<string> unavailable = null;
            foreach (var propInfo in _evaluateGetters ? cachedData.SerializableProperties : cachedData.SafeProperties)
            {
                string propName = propInfo.Name;

                // --- Skip known obsolete/problematic Component shortcut properties ---
                bool skipProperty = false;
                if (
                    propName == "rigidbody"
                    || propName == "rigidbody2D"
                    || propName == "camera"
                    || propName == "light"
                    || propName == "animation"
                    || propName == "constantForce"
                    || propName == "renderer"
                    || propName == "audio"
                    || propName == "networkView"
                    || propName == "collider"
                    || propName == "collider2D"
                    || propName == "hingeJoint"
                    || propName == "particleSystem"
                    ||
                    // Also skip potentially problematic Matrix properties prone to cycles/errors
                    propName == "worldToLocalMatrix"
                    || propName == "localToWorldMatrix"
                )
                {
                    // McpLog.Info($"[GetComponentData] Explicitly skipping generic property: {propName}"); // Optional log
                    skipProperty = true;
                }
                // --- End Skip Generic Properties ---

                // --- Skip specific potentially problematic Camera properties ---
                if (
                    componentType == typeof(Camera)
                    && (
                        propName == "pixelRect"
                        || propName == "rect"
                        || propName == "cullingMatrix"
                        || propName == "useOcclusionCulling"
                        || propName == "worldToCameraMatrix"
                        || propName == "projectionMatrix"
                        || propName == "nonJitteredProjectionMatrix"
                        || propName == "previousViewProjectionMatrix"
                        || propName == "cameraToWorldMatrix"
                    )
                )
                {
                    // McpLog.Info($"[GetComponentData] Explicitly skipping Camera property: {propName}");
                    skipProperty = true;
                }
                // --- End Skip Camera Properties ---

                // --- Skip specific potentially problematic Transform properties ---
                if (
                    componentType == typeof(Transform)
                    && (propName == "lossyScale" || propName == "rotation" || propName == "worldToLocalMatrix" || propName == "localToWorldMatrix")
                )
                {
                    skipProperty = true;
                }
                // --- End Skip Transform Properties ---

                // These legacy AudioSource getters log native errors instead of returning supported values.
                if (componentType == typeof(AudioSource) && (propName == "minVolume" || propName == "maxVolume" || propName == "rolloffFactor"))
                {
                    skipProperty = true;
                }

                // --- Skip Collider properties that cause native crashes via PhysX ---
#if MCP_FOR_UNITY_PHYSICS
                if (typeof(Collider).IsAssignableFrom(componentType) && propName == "GeometryHolder")
                {
                    skipProperty = true;
                }
#endif
                // --- End Skip Collider Properties ---

                // These native getters emit warnings or errors without throwing.
                // Availability belongs to this instance, never the cached type.
                if (!_evaluateGetters && RequiresReadyComponent(c, propName))
                {
                    if (unavailable == null)
                    {
                        unavailable = new List<string>(cachedData.SkippedProperties);
                        data["skippedProperties"] = unavailable;
                    }
                    unavailable.Add(propName);
                    continue;
                }

                // Skip if flagged
                if (skipProperty)
                {
                    continue;
                }

                try
                {
                    // --- Add detailed logging ---
                    // McpLog.Info($"[GetComponentData] Accessing: {componentType.Name}.{propName}");
                    // --- End detailed logging ---

                    // Read shared references in every mode to avoid instantiating materials or meshes.
                    object value;
                    if (propName == "sharedMaterials" && propInfo.DeclaringType == typeof(Renderer) && c is Renderer sharedRenderer)
                    {
                        value = ReadSharedMaterials(sharedRenderer);
                    }
                    else if (propName == "material" || propName == "materials" || propName == "mesh")
                    {
                        if ((propName == "material" || propName == "materials") && c is Renderer renderer)
                        {
                            if (propName == "material")
                                value = renderer.sharedMaterial;
                            else // materials
                                value = propInfo.DeclaringType == typeof(Renderer) ? ReadSharedMaterials(renderer) : renderer.sharedMaterials;
                        }
#if MCP_FOR_UNITY_PHYSICS
                        else if (propName == nameof(Collider.material) && propInfo.DeclaringType == typeof(Collider) && c is Collider collider)
                        {
                            value = collider.sharedMaterial;
                        }
#endif
                        else if (propName == "mesh" && c is MeshFilter meshFilter)
                        {
                            value = meshFilter.sharedMesh;
                        }
                        else
                        {
                            // Fallback to normal property access if type doesn't match
                            value = propInfo.GetValue(c);
                        }
                    }
                    else
                    {
                        value = propInfo.GetValue(c);
                    }
                    // --- End special handling ---

                    Type propType = propInfo.PropertyType;
                    AddSerializableValue(serializablePropertiesOutput, propName, propType, value);
                }
                catch (Exception) when (_serializationBudget?.Exceeded != true)
                {
                    // McpLog.Warn($"Could not read property {propName} on {componentType.Name}");
                }
            }

            // --- Add Logging Before Field Loop ---
            // McpLog.Info($"[GetComponentData] Starting field loop for {componentType.Name}...");
            // --- End Logging Before Field Loop ---

            // Use cached fields
            foreach (var fieldInfo in cachedData.SerializableFields)
            {
                try
                {
                    // --- Add detailed logging for fields ---
                    // McpLog.Info($"[GetComponentData] Accessing Field: {componentType.Name}.{fieldInfo.Name}");
                    // --- End detailed logging for fields ---
                    object value = fieldInfo.GetValue(c);
                    string fieldName = fieldInfo.Name;
                    Type fieldType = fieldInfo.FieldType;
                    AddSerializableValue(serializablePropertiesOutput, fieldName, fieldType, value);
                }
                catch (Exception) when (_serializationBudget?.Exceeded != true)
                {
                    // McpLog.Warn($"Could not read field {fieldInfo.Name} on {componentType.Name}");
                }
            }
            // --- End Use cached metadata ---

            if (serializablePropertiesOutput.Count > 0)
            {
                data["properties"] = serializablePropertiesOutput;
            }

            return data;
        }

        // Helper function to decide how to serialize different types
        private static void AddSerializableValue(Dictionary<string, object> dict, string name, Type type, object value)
        {
            var budget = _serializationBudget ?? new BoundedResponseJson.Budget();
            budget.Value(name);
            try
            {
                dict[name] =
                    _evaluateGetters && value is JToken token
                        ? ConvertJTokenToPlainObject(BoundedResponseJson.Freeze(token, InspectionSerializer, budget))
                        : BoundedResponseJson.ToPlain(value, InspectionSerializer, budget);
            }
            catch (Exception e) when (!budget.Exceeded)
            {
                McpLog.Warn($"[AddSerializableValue] Error processing value for '{name}' (Type: {type.FullName}): {e.Message}. Skipping.");
            }
        }

        private static object ConvertJTokenToPlainObject(JToken token)
        {
            if (token == null)
                return null;

            switch (token.Type)
            {
                case JTokenType.Object:
                    var objDict = new Dictionary<string, object>();
                    foreach (var prop in ((JObject)token).Properties())
                    {
                        objDict[prop.Name] = ConvertJTokenToPlainObject(prop.Value);
                    }
                    return objDict;

                case JTokenType.Array:
                    var list = new List<object>();
                    foreach (var item in (JArray)token)
                    {
                        list.Add(ConvertJTokenToPlainObject(item));
                    }
                    return list;

                case JTokenType.Integer:
                case JTokenType.Float:
                    // Preserve the numeric CLR payload: Integer/Float also represent
                    // UInt64, BigInteger and Decimal, which can overflow or lose precision
                    // when narrowed to Int64/Double.
                    return ((JValue)token).Value;
                case JTokenType.String:
                    return token.ToObject<string>();
                case JTokenType.Boolean:
                    return token.ToObject<bool>();
                case JTokenType.Date:
                    // Date tokens also carry DateTimeOffset; narrowing drops its offset.
                    return ((JValue)token).Value;
                case JTokenType.Guid:
                    return token.ToObject<Guid>();
                case JTokenType.Uri:
                    return token.ToObject<Uri>();
                case JTokenType.TimeSpan:
                    return token.ToObject<TimeSpan>();
                case JTokenType.Bytes:
                    return token.ToObject<byte[]>();
                case JTokenType.Null:
                    return null;
                case JTokenType.Undefined:
                    return null; // Treat undefined as null

                default:
                    // Fallback for simple value types not explicitly listed
                    if (token is JValue jValue && jValue.Value != null)
                    {
                        return jValue.Value;
                    }
                    // McpLog.Warn($"Unsupported JTokenType encountered: {token.Type}. Returning null.");
                    return null;
            }
        }

        // --- Define custom JsonSerializerSettings for OUTPUT ---
        private static readonly JsonSerializerSettings _outputSerializerSettings = new JsonSerializerSettings
        {
            Converters = new List<JsonConverter>
            {
                new Vector3Converter(),
                new Vector2Converter(),
                new QuaternionConverter(),
                new ColorConverter(),
                new RectConverter(),
                new BoundsConverter(),
                new Matrix4x4Converter(), // Fix #478: Safe Matrix4x4 serialization for Cinemachine
                new UnityMathematicsConverter(), // Fix #1415: float3/quaternion swizzle properties made the default walk never finish
                new UnityEngineObjectConverter(), // Handles serialization of references
            },
            ReferenceLoopHandling = ReferenceLoopHandling.Ignore,
            // ContractResolver = new DefaultContractResolver { NamingStrategy = new CamelCaseNamingStrategy() } // Example if needed
        };
        private static readonly JsonSerializer _outputSerializer = JsonSerializer.Create(_outputSerializerSettings);

        private sealed class InspectionReferenceEquality : System.Collections.IEqualityComparer
        {
            public new bool Equals(object first, object second) => ReferenceEquals(first, second);

            public int GetHashCode(object value) => value == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }

        private static JsonSerializer SafeSerializer(bool includePrivate)
        {
            var serializer = JsonSerializer.Create(_outputSerializerSettings);
            serializer.ContractResolver = new SafeComponentContractResolver(includePrivate, _outputSerializerSettings.Converters);
            serializer.EqualityComparer = new InspectionReferenceEquality();
            return serializer;
        }

        private static readonly JsonSerializer _safePrivateSerializer = SafeSerializer(true);
        private static readonly JsonSerializer _safePublicSerializer = SafeSerializer(false);
        private static JsonSerializer InspectionSerializer =>
            _evaluateGetters ? _outputSerializer : (_includePrivateFields ? _safePrivateSerializer : _safePublicSerializer);

        // --- End Define custom JsonSerializerSettings ---

        // Helper to create JToken using the output serializer
        private static JToken CreateTokenFromValue(object value, Type type)
        {
            if (value == null)
                return JValue.CreateNull();

            try
            {
                // Use the pre-configured OUTPUT serializer instance
                return BoundedResponseJson.Freeze(value, InspectionSerializer, _serializationBudget);
            }
            catch (JsonSerializationException e) when (_serializationBudget?.Exceeded != true)
            {
                McpLog.Warn($"[GameObjectSerializer] Newtonsoft.Json Error serializing value of type {type.FullName}: {e.Message}. Skipping property/field.");
                return null; // Indicate serialization failure
            }
            catch (Exception e) when (_serializationBudget?.Exceeded != true) // Catch other unexpected errors
            {
                McpLog.Warn($"[GameObjectSerializer] Unexpected error serializing value of type {type.FullName}: {e}. Skipping property/field.");
                return null; // Indicate serialization failure
            }
        }
    }
}
