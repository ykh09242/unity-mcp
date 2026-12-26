using System.Globalization;
using System.IO;
using Newtonsoft.Json;

namespace MCPForUnity.Editor.Services
{
    // Package-owned checkpoints, hashes and byte limits must not depend on the
    // host project's JsonConvert.DefaultSettings or share a mutable serializer.
    internal static class PersistedJson
    {
        internal static string Serialize(object value)
        {
            using var buffer = new StringWriter(CultureInfo.InvariantCulture);
            using (var writer = new JsonTextWriter(buffer))
                JsonSerializer.Create().Serialize(writer, value);
            return buffer.ToString();
        }

        internal static T Deserialize<T>(string json, JsonSerializerSettings settings = null)
        {
            using var buffer = new StringReader(json);
            using var reader = new JsonTextReader(buffer);
            var serializer = JsonSerializer.Create(settings);
            serializer.CheckAdditionalContent = true;
            return serializer.Deserialize<T>(reader);
        }
    }
}
