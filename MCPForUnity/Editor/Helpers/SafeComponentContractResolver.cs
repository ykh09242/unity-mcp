using System;
using System.Collections.Generic;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using UnityEngine;

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>Field inspection must not enter user getters, converters or serialization callbacks.</summary>
    internal sealed class SafeComponentContractResolver : DefaultContractResolver
    {
        private readonly bool includePrivate;

        private readonly IList<JsonConverter> frameworkConverters;

        internal SafeComponentContractResolver(bool includePrivate, IList<JsonConverter> frameworkConverters)
        {
            this.includePrivate = includePrivate;
            this.frameworkConverters = frameworkConverters;
        }

#if UNITY_7000_0_OR_NEWER
        [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
        private sealed class SafeTokenConverter : JsonConverter
        {
            internal static readonly SafeTokenConverter Instance = new SafeTokenConverter();

            internal static bool IsFrameworkToken(Type type) =>
                type == typeof(JObject)
                || type == typeof(JArray)
                || type == typeof(JValue)
                || type == typeof(JRaw)
                || type == typeof(JProperty)
                || type == typeof(JConstructor);

            public override bool CanConvert(Type type) => IsFrameworkToken(type);

            public override bool CanRead => false;

            public override object ReadJson(JsonReader reader, Type type, object existing, JsonSerializer serializer) => throw new NotSupportedException();

            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            {
                // Resolve every child independently. A framework container may contain
                // a user token whose virtual Type/WriteTo must never be dispatched.
                if (value is JObject obj)
                {
                    writer.WriteStartObject();
                    foreach (JProperty property in obj.Properties())
                    {
                        writer.WritePropertyName(property.Name);
                        serializer.Serialize(writer, property.GetType() == typeof(JProperty) ? property.Value : property);
                    }
                    writer.WriteEndObject();
                }
                else if (value is JArray array)
                {
                    writer.WriteStartArray();
                    foreach (JToken item in array)
                        serializer.Serialize(writer, item);
                    writer.WriteEndArray();
                }
                else if (value is JConstructor constructor)
                {
                    writer.WriteStartConstructor(constructor.Name);
                    foreach (JToken item in constructor)
                        serializer.Serialize(writer, item);
                    writer.WriteEndConstructor();
                }
                else if (value is JProperty property)
                {
                    writer.WritePropertyName(property.Name);
                    serializer.Serialize(writer, property.Value);
                }
                else if (value is JRaw raw && raw.Value is string text)
                    writer.WriteRawValue(text);
                else
                    // This also avoids custom ToString on an object stored inside JRaw.
                    serializer.Serialize(writer, ((JValue)value).Value);
            }
        }

        // These exact Unity types store data behind native handles or private
        // fields. The ordinary field contract cannot expose their values.
#if UNITY_7000_0_OR_NEWER
        [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
        private sealed class UnityValueConverter : JsonConverter
        {
            internal static readonly UnityValueConverter Instance = new UnityValueConverter();
            public override bool CanRead => false;

            public override object ReadJson(JsonReader reader, Type type, object existing, JsonSerializer serializer) => throw new NotSupportedException();

            public override bool CanConvert(Type type) =>
                type == typeof(AnimationCurve)
                || type == typeof(Gradient)
                || type == typeof(LayerMask)
                || type == typeof(RectOffset)
                || type == typeof(Vector2Int)
                || type == typeof(Vector3Int)
                || type == typeof(RectInt)
                || type == typeof(BoundsInt);

            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
            {
                void Field(string key, object item)
                {
                    writer.WritePropertyName(key);
                    serializer.Serialize(writer, item);
                }

                writer.WriteStartObject();
                switch (value)
                {
                    case Vector2Int pair:
                        Field("x", pair.x);
                        Field("y", pair.y);
                        break;
                    case Vector3Int vector:
                        Field("x", vector.x);
                        Field("y", vector.y);
                        Field("z", vector.z);
                        break;
                    case LayerMask mask:
                        Field("value", mask.value);
                        break;
                    case RectInt rect:
                        Field("x", rect.x);
                        Field("y", rect.y);
                        Field("width", rect.width);
                        Field("height", rect.height);
                        break;
                    case BoundsInt bounds:
                        Field("position", bounds.position);
                        Field("size", bounds.size);
                        break;
                    case RectOffset offset:
                        Field("left", offset.left);
                        Field("right", offset.right);
                        Field("top", offset.top);
                        Field("bottom", offset.bottom);
                        break;
                    case AnimationCurve curve:
                        Field("preWrapMode", curve.preWrapMode);
                        Field("postWrapMode", curve.postWrapMode);
                        writer.WritePropertyName("keys");
                        writer.WriteStartArray();
                        // Stay inside the bounded writer without cloning every key.
                        for (int index = 0; index < curve.length; index++)
                        {
                            var key = curve[index];
                            writer.WriteStartObject();
                            Field("time", key.time);
                            Field("value", key.value);
                            Field("inTangent", key.inTangent);
                            Field("outTangent", key.outTangent);
                            Field("inWeight", key.inWeight);
                            Field("outWeight", key.outWeight);
                            Field("weightedMode", key.weightedMode);
                            writer.WriteEndObject();
                        }
                        writer.WriteEndArray();
                        break;
                    case Gradient gradient:
                        Field("mode", gradient.mode);
                        var colorSpace = typeof(Gradient).GetProperty("colorSpace");
                        if (colorSpace?.CanRead == true)
                            Field("colorSpace", colorSpace.GetValue(gradient));
                        writer.WritePropertyName("colorKeys");
                        writer.WriteStartArray();
                        foreach (var key in gradient.colorKeys)
                        {
                            writer.WriteStartObject();
                            Field("color", key.color);
                            Field("time", key.time);
                            writer.WriteEndObject();
                        }
                        writer.WriteEndArray();
                        writer.WritePropertyName("alphaKeys");
                        writer.WriteStartArray();
                        foreach (var key in gradient.alphaKeys)
                        {
                            writer.WriteStartObject();
                            Field("alpha", key.alpha);
                            Field("time", key.time);
                            writer.WriteEndObject();
                        }
                        writer.WriteEndArray();
                        break;
                }
                writer.WriteEndObject();
            }
        }

        protected override JsonContract CreateContract(Type type)
        {
            // These exact runtime shapes have framework-owned serialization/enumeration.
            // User collection subclasses use the field contract below instead of their enumerator.
            // The field contract deliberately uses object as its underlying type.
            // Select our trusted Unity converters here so their reference/value output
            // remains intact without constructing a contract from a user-derived type.
            if (UnityValueConverter.Instance.CanConvert(type))
                return new JsonObjectContract(typeof(object)) { Converter = UnityValueConverter.Instance };
            foreach (JsonConverter converter in frameworkConverters)
                if (converter.CanConvert(type))
                    return new JsonObjectContract(typeof(object)) { Converter = converter };
            Type scalar = Nullable.GetUnderlyingType(type) ?? type;
            // Enum attributes may name user converters. Even contract initialization
            // can invoke their constructors, so do not use the default resolver here.
            if (scalar.IsEnum)
                return new JsonPrimitiveContract(type);
            if (
                scalar.IsPrimitive
                || type == typeof(byte[])
                || scalar == typeof(string)
                || scalar == typeof(decimal)
                || scalar == typeof(DateTime)
                || scalar == typeof(DateTimeOffset)
                || scalar == typeof(Guid)
                || scalar == typeof(TimeSpan)
                || scalar == typeof(Uri)
                || scalar == typeof(System.Numerics.BigInteger)
            )
                return base.CreateContract(type);
            if (SafeTokenConverter.IsFrameworkToken(type))
                return new JsonLinqContract(type) { Converter = SafeTokenConverter.Instance };
            if (type.IsArray || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>)))
                return base.CreateArrayContract(type);
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>))
            {
                Type key = type.GetGenericArguments()[0];
                if (key == typeof(string) || key.IsEnum || key.IsPrimitive || key == typeof(Guid))
                    return base.CreateDictionaryContract(type);
            }

            // Construct directly: DefaultContractResolver would discover user callbacks,
            // ShouldSerialize methods, custom converters, ISerializable and extension data.
            // JsonContainerContract inspects attributes in its constructor. Use an
            // attribute-free framework shape, then attach only our field value providers.
            var contract = new JsonObjectContract(typeof(object)) { MemberSerialization = MemberSerialization.Fields };
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (Type current = type; current != null && current != typeof(object); current = current.BaseType)
            {
                foreach (FieldInfo field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    bool serialized = field.IsDefined(typeof(SerializeField), true) || field.IsDefined(typeof(SerializeReference), true);
                    if (
                        field.IsStatic
                        || field.IsDefined(typeof(NonSerializedAttribute), false)
                        || (!field.IsPublic && !(includePrivate && serialized))
                        || (field.Name.EndsWith("k__BackingField", StringComparison.Ordinal) && !serialized)
                        || GameObjectSerializer.IsUnsafeInspectionType(field.FieldType)
                        || !names.Add(field.Name)
                    )
                        continue;
                    contract.Properties.Add(
                        new JsonProperty
                        {
                            PropertyName = field.Name,
                            UnderlyingName = field.Name,
                            PropertyType = field.FieldType,
                            DeclaringType = field.DeclaringType,
                            Readable = true,
                            Writable = false,
                            ValueProvider = new ReflectionValueProvider(field),
                        }
                    );
                }
            }
            return contract;
        }
    }
}
