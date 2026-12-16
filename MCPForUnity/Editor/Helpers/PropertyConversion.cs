using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>
    /// Unified property conversion from JSON to Unity types.
    /// Uses UnityJsonSerializer for consistent type handling.
    /// </summary>
    public static class PropertyConversion
    {
        internal static bool IsPatch(JToken token, Type type)
        {
            if (token is not JObject || type == typeof(object) || typeof(JToken).IsAssignableFrom(type))
                return false;
            var serializer = UnityJsonSerializer.Instance;
            if (serializer.ContractResolver.ResolveContract(type) is not JsonObjectContract contract || contract.Converter != null)
                return false;
            foreach (var converter in serializer.Converters)
                if (converter.CanConvert(type))
                    return false;
            return true;
        }

        // Resolve only the supplied branches. Copy reference types before invoking any setter,
        // including nested objects, so a failed sibling cannot mutate the original graph.
        private static object Patch(JObject input, Type declared, object previous)
        {
            Type type = previous?.GetType() ?? Nullable.GetUnderlyingType(declared) ?? declared;
            object result;
            if (previous == null)
                result = Activator.CreateInstance(type, nonPublic: true);
            else if (previous is RectOffset offset)
                result = new RectOffset(offset.left, offset.right, offset.top, offset.bottom);
            else
                result = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(previous, null);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase;
            foreach (var entry in input.Properties())
            {
                string name = entry.Name;
                PropertyInfo prop = type.GetProperty(name, flags);
                if (prop != null && prop.Name != name && prop.GetSetMethod() == null)
                    prop = null;
                FieldInfo field = prop == null ? type.GetField(name, flags) ?? ComponentOps.FindSerializedFieldInHierarchy(type, name) : null;
                if (
                    !seen.Add(name)
                    || (prop == null && (field == null || field.IsInitOnly))
                    || (prop != null && (prop.GetSetMethod() == null || prop.GetIndexParameters().Length != 0))
                )
                    throw new ArgumentException($"Unknown, repeated or unwritable member '{name}' on '{type.Name}'.");
                Type child = prop?.PropertyType ?? field.FieldType;
                object item;
                if (IsPatch(entry.Value, child))
                {
                    if (prop != null && !prop.CanRead)
                        throw new ArgumentException($"Cannot preserve '{name}' on '{type.Name}'.");
                    item = Patch((JObject)entry.Value, child, prop != null ? prop.GetValue(result) : field.GetValue(result));
                }
                else
                {
                    if (entry.Value.Type == JTokenType.Null && child.IsValueType && Nullable.GetUnderlyingType(child) == null)
                        throw new ArgumentException($"Cannot assign null to '{name}'.");
                    item = PrepareValue(entry.Value, child);
                    if (item == null && entry.Value.Type != JTokenType.Null)
                        throw new ArgumentException($"Invalid value for '{name}'.");
                }
                if (prop != null)
                    prop.SetValue(result, item);
                else
                    field.SetValue(result, item);
            }
            return result;
        }

        internal static object PrepareValue(JToken token, Type type)
        {
            if (IsPatch(token, type))
                return Patch((JObject)token, type, null);
            if (token is JArray array && (type.IsArray && type.GetArrayRank() == 1 || type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)))
            {
                var element = type.IsArray ? type.GetElementType() : type.GetGenericArguments()[0];
                if (array.Any(item => IsPatch(item, element)))
                {
                    var values = type.IsArray ? Array.CreateInstance(element, array.Count) : (System.Collections.IList)Activator.CreateInstance(type);
                    for (int i = 0; i < array.Count; i++)
                    {
                        if (array[i].Type == JTokenType.Null && element.IsValueType && Nullable.GetUnderlyingType(element) == null)
                            throw new ArgumentException("Cannot assign null to a value-type element.");
                        var item = PrepareValue(array[i], element);
                        if (type.IsArray)
                            values[i] = item;
                        else
                            values.Add(item);
                    }
                    return values;
                }
            }
            return ConvertToType(token, type);
        }

        internal static object MemberValue(object receiver, MemberInfo member, JToken input, object prepared, UnityEngine.Object owner)
        {
            var property = member as PropertyInfo;
            var field = member as FieldInfo;
            var type = property?.PropertyType ?? field.FieldType;
            if (IsPatch(input, type))
            {
                if (property != null && !property.CanRead)
                    throw new ArgumentException($"Cannot preserve '{member.Name}' without reading it.");
                object prior = property != null ? property.GetValue(receiver) : field.GetValue(receiver);
                prepared = Patch((JObject)input, type, prior);
            }
            CheckReferences(owner, prepared);
            return prepared;
        }

        internal static bool RequiresSavedReferences(UnityEngine.Object owner)
        {
            if (owner == null)
                return false;
            if (EditorUtility.IsPersistent(owner))
                return true;
            var go = owner is Component component ? component.gameObject : owner as GameObject;
            return go != null
                && (
                    UnityEditor.SceneManagement.PrefabStageUtility.GetPrefabStage(go) != null
                    || UnityEditor.SceneManagement.EditorSceneManager.IsPreviewSceneObject(go)
                );
        }

        internal static void CheckReferences(UnityEngine.Object owner, object value)
        {
            if (!RequiresSavedReferences(owner))
                return;
            var visited = new HashSet<object>(new ReferenceComparer());
            var source = owner is Component component ? component.gameObject : owner as GameObject;
            void Inspect(object item)
            {
                if (item == null || item is string)
                    return;
                if (item is UnityEngine.Object reference)
                {
                    if (reference == null || EditorUtility.IsPersistent(reference))
                        return;
                    var target = reference is Component c ? c.gameObject : reference as GameObject;
                    if (target != null && source != null && source.scene.IsValid() && source.scene == target.scene)
                        return;
                    throw new ArgumentException("A saved object can reference only assets or objects inside the same prefab.");
                }
                Type type = item.GetType();
                if (type.IsPrimitive || type.IsEnum || item is decimal || !visited.Add(item))
                    return;
                if (item is System.Collections.IDictionary dictionary)
                {
                    foreach (System.Collections.DictionaryEntry pair in dictionary)
                    {
                        Inspect(pair.Key);
                        Inspect(pair.Value);
                    }
                    return;
                }
                if (item is System.Collections.IList list)
                {
                    foreach (object child in list)
                        Inspect(child);
                    return;
                }
                for (Type current = type; current != null; current = current.BaseType)
                    foreach (var field in current.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                        if (!field.FieldType.IsPointer && !typeof(Delegate).IsAssignableFrom(field.FieldType))
                            Inspect(field.GetValue(item));
            }
            Inspect(value);
        }

        private sealed class ReferenceComparer : IEqualityComparer<object>
        {
            public new bool Equals(object a, object b) => ReferenceEquals(a, b);

            public int GetHashCode(object value) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }

        /// <summary>
        /// Converts a JToken to the specified target type using Unity type converters.
        /// </summary>
        /// <param name="token">The JSON token to convert</param>
        /// <param name="targetType">The target type to convert to</param>
        /// <returns>The converted object, or null if conversion fails</returns>
        public static object ConvertToType(JToken token, Type targetType)
        {
            if (token == null || token.Type == JTokenType.Null)
            {
                if (targetType.IsValueType && Nullable.GetUnderlyingType(targetType) == null)
                {
                    McpLog.Warn("[PropertyConversion] Cannot assign null to a non-nullable value type. Returning default value.");
                    return Activator.CreateInstance(targetType);
                }
                return null;
            }

            try
            {
                // Keep the original field path in scalar diagnostics. The Json.NET
                // converter reads detached tokens when deserializing a root value.
                if (JsonScalarConversion.Supports(targetType))
                    return JsonScalarConversion.Read(token, targetType);
                // Use the shared Unity serializer with custom converters
                JToken input = token is JArray && HasNullableUnityArrayTarget(targetType, null) ? NormalizeNullableUnityArrays(token, targetType) : token;
                return input.ToObject(targetType, UnityJsonSerializer.Instance);
            }
            catch (InvalidUnityObjectReferenceException)
            {
                // Expected input rejection is returned by the tool as an error.
                // Do not report it as an unexpected Unity execution failure.
                throw;
            }
            catch (Exception)
            {
                McpLog.Error("[PropertyConversion] Property value conversion failed.");
                throw;
            }
        }

        private static bool IsNullableUnityArrayType(Type type)
        {
            Type underlying = Nullable.GetUnderlyingType(type);
            return underlying == typeof(Vector2) || underlying == typeof(Vector3) || underlying == typeof(Vector4) || underlying == typeof(Quaternion);
        }

        private static bool HasNullableUnityArrayTarget(Type type, HashSet<Type> visited)
        {
            if (IsNullableUnityArrayType(type))
                return true;
            // Multidimensional arrays retain their existing Json.NET handling.
            if (type.IsArray && type.GetArrayRank() != 1)
                return false;
            var contract = UnityJsonSerializer.Instance.ContractResolver.ResolveContract(type) as JsonArrayContract;
            if (contract?.CollectionItemType == null)
                return false;
            visited ??= new HashSet<Type>();
            return visited.Add(type) && HasNullableUnityArrayTarget(contract.CollectionItemType, visited);
        }

        private static JToken NormalizeNullableUnityArrays(JToken token, Type targetType)
        {
            if (token is not JArray array)
                return token;
            if (IsNullableUnityArrayType(targetType))
            {
                // Reuse the existing converter's length/numeric rules, then leave
                // nullable object/null/reference metadata handling to Json.NET.
                object value = token.ToObject(Nullable.GetUnderlyingType(targetType), UnityJsonSerializer.Instance);
                return JToken.FromObject(value, UnityJsonSerializer.Instance);
            }

            var contract = (JsonArrayContract)UnityJsonSerializer.Instance.ContractResolver.ResolveContract(targetType);
            JArray normalized = null;
            for (int i = 0; i < array.Count; i++)
            {
                JToken item = NormalizeNullableUnityArrays(array[i], contract.CollectionItemType);
                if (ReferenceEquals(item, array[i]))
                    continue;
                normalized ??= (JArray)array.DeepClone();
                normalized[i] = item;
            }
            return normalized ?? token;
        }

        /// <summary>
        /// Tries to convert a JToken to the specified target type.
        /// Returns null and logs warning on failure (does not throw).
        /// </summary>
        public static object TryConvertToType(JToken token, Type targetType)
        {
            try
            {
                return ConvertToType(token, targetType);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Generic version of ConvertToType.
        /// </summary>
        public static T ConvertTo<T>(JToken token)
        {
            return (T)ConvertToType(token, typeof(T));
        }

        /// <summary>
        /// Converts a JToken to a Unity asset by loading from path.
        /// </summary>
        /// <param name="token">JToken containing asset path</param>
        /// <param name="targetType">Expected asset type</param>
        /// <returns>The loaded asset, or null if not found</returns>
        public static UnityEngine.Object LoadAssetFromToken(JToken token, Type targetType)
        {
            if (token == null || token.Type != JTokenType.String)
                return null;

            string assetPath = AssetPathUtility.GetAssetReferencePath(token.ToString(), allowPackages: true, allowBuiltIn: true);
            UnityEngine.Object loadedAsset = AssetDatabase.LoadAssetAtPath(assetPath, targetType);

            if (loadedAsset == null)
            {
                McpLog.Warn("[PropertyConversion] Could not load the requested asset.");
            }

            return loadedAsset;
        }
    }
}
