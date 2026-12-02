using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Helpers
{
    // Json.NET validates and decodes the document. Its token positions let us edit the
    // original text without serializing unrelated properties, comments or numeric literals.
    internal sealed class JsonConfigSource
    {
        private readonly string source;
        internal JObject Root { get; }

        internal JsonConfigSource(string text, bool allowBlank = false)
        {
            source = text ?? "";
            if (text == null || (allowBlank && string.IsNullOrWhiteSpace(text)))
            {
                Root = new JObject();
                return;
            }
            using var reader = Reader(source);
            Root = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            while (reader.Read())
                if (reader.TokenType != JsonToken.Comment)
                    throw new JsonReaderException("Unexpected content after the configuration object.");
        }

        private static JsonTextReader Reader(string text) => new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None };

        internal string Edit(Action<JObject> change)
        {
            var desired = (JObject)Root.DeepClone();
            change(desired);
            if (JToken.DeepEquals(Root, desired))
                return source;
            if (string.IsNullOrWhiteSpace(source))
                return source + desired.ToString(Formatting.Indented);
            using var reader = Reader(source);
            var cursor = new Cursor(source, reader);
            cursor.Next(out _, out _);
            var edits = new List<(int Start, int Length, string Text)>();
            PatchObject(cursor, Root, desired, edits);
            return ApplyEdits(edits);
        }

        private string ApplyEdits(List<(int Start, int Length, string Text)> edits)
        {
            var output = new StringBuilder(source.Length);
            int position = 0;
            foreach (var edit in edits.OrderBy(edit => edit.Start).ThenBy(edit => edit.Length))
            {
                output.Append(source, position, edit.Start - position);
                output.Append(edit.Text);
                position = edit.Start + edit.Length;
            }
            return output.Append(source, position, source.Length - position).ToString();
        }

        private static void PatchObject(Cursor cursor, JObject original, JObject desired, List<(int Start, int Length, string Text)> edits)
        {
            int afterOpen = cursor.End;
            bool keptMember = false;
            while (true)
            {
                cursor.Next(out int nameStart, out int comma);
                if (cursor.Reader.TokenType == JsonToken.EndObject)
                {
                    if (!keptMember && comma >= 0)
                        edits.Add((comma, 1, ""));
                    break;
                }
                string name = (string)cursor.Reader.Value;
                JToken before = original[name];
                JToken after = desired[name];
                cursor.Next(out int valueStart, out _);
                if (comma >= 0 && (!keptMember || after == null))
                    edits.Add((comma, 1, ""));
                bool unchanged = JToken.DeepEquals(before, after);
                if (!unchanged && before is JObject oldObject && after is JObject newObject)
                    PatchObject(cursor, oldObject, newObject, edits);
                else
                {
                    cursor.Reader.Skip();
                    if (after == null)
                        edits.Add((nameStart, cursor.End - nameStart, ""));
                    else if (!unchanged)
                        edits.Add((valueStart, cursor.End - valueStart, after.ToString(Formatting.None)));
                }
                keptMember |= after != null;
            }
            var additions = desired
                .Properties()
                .Where(property => original.Property(property.Name) == null)
                .Select(property => property.ToString(Formatting.None));
            string members = string.Join(",", additions);
            if (members.Length > 0)
                edits.Add((afterOpen, 0, members + (keptMember ? "," : "")));
        }

        internal string ObjectText(JObject value)
        {
            var (start, length) = ContainerRange(value);
            return source.Substring(start, length);
        }

        internal string ReplaceObject(JObject value, string replacement)
        {
            var (start, length) = ContainerRange(value);
            return source.Remove(start, length).Insert(start, replacement);
        }

        // OpenClaw upgrades a legacy array to a map. Add property names around the
        // existing objects so later edits to the Unity entry leave other servers intact.
        internal string KeyObjectsByName(JArray array)
        {
            var (start, length) = ContainerRange(array);
            var edits = new List<(int Start, int Length, string Text)> { (start, 1, "{"), (start + length - 1, 1, "}") };
            var names = new HashSet<string>(StringComparer.Ordinal);
            var lines = LineStarts(source);
            foreach (var item in array)
            {
                if (item is not JObject server || server["name"]?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)server["name"]))
                    throw new FormatException("Each legacy server must have a name before it can be migrated.");
                string name = (string)server["name"];
                if (!names.Add(name))
                    throw new FormatException("Legacy server names must be unique before migration.");
                edits.Add((ContainerStart(server, lines), 0, JsonConvert.ToString(name) + ":"));
            }
            return ApplyEdits(edits);
        }

        private static int ContainerStart(IJsonLineInfo location, List<int> lines) => lines[location.LineNumber - 1] + location.LinePosition - 1;

        private (int Start, int Length) ContainerRange(JContainer value)
        {
            // Container line info points just after the opening delimiter. Skip the value with
            // the same reader, including braces inside strings and comments.
            int start = ContainerStart(value, LineStarts(source));
            string tail = source.Substring(start);
            using var reader = Reader(tail);
            var cursor = new Cursor(tail, reader);
            cursor.Next(out _, out _);
            reader.Skip();
            return (start, cursor.End);
        }

        private static List<int> LineStarts(string text)
        {
            var lines = new List<int> { 0 };
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    ++i;
                else if (text[i] != '\r' && text[i] != '\n')
                    continue;
                lines.Add(i + 1);
            }
            return lines;
        }

        private sealed class Cursor
        {
            private readonly string text;
            private readonly List<int> lines;
            internal readonly JsonTextReader Reader;
            internal int End => Reader.LineNumber == 0 ? 0 : lines[Reader.LineNumber - 1] + Reader.LinePosition;

            internal Cursor(string text, JsonTextReader reader)
            {
                this.text = text;
                lines = LineStarts(text);
                Reader = reader;
            }

            internal void Next(out int start, out int comma)
            {
                comma = -1;
                do
                {
                    start = End;
                    if (!Reader.Read())
                        throw new JsonReaderException("Unexpected end of configuration.");
                    while (start < End && (char.IsWhiteSpace(text[start]) || text[start] == ','))
                    {
                        if (text[start] == ',')
                            comma = start;
                        ++start;
                    }
                } while (Reader.TokenType == JsonToken.Comment);
            }
        }
    }
}
