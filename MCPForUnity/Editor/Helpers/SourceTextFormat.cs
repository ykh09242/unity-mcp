using System;
using System.Globalization;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Helpers
{
    internal static class SourceTextFormat
    {
        internal static string NewLine(string original)
        {
            if (original == null)
                return "\n";
            int index = original.IndexOfAny(new[] { '\r', '\n' });
            if (index < 0 || original[index] == '\n')
                return "\n";
            return index + 1 < original.Length && original[index + 1] == '\n' ? "\r\n" : "\r";
        }

        // A missing source is a newly authored file. Existing files retain
        // their trailing-newline policy even if they were originally compact.
        internal static string Indent(JObject value, string original)
        {
            using var text = new StringWriter(CultureInfo.InvariantCulture) { NewLine = NewLine(original) };
            using (var writer = new JsonTextWriter(text) { Formatting = Formatting.Indented, CloseOutput = false })
                value.WriteTo(writer);
            if (original == null || original.EndsWith("\n", StringComparison.Ordinal) || original.EndsWith("\r", StringComparison.Ordinal))
                text.WriteLine();
            return text.ToString();
        }
    }
}
