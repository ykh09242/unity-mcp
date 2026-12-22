using System;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Services.Transport
{
    internal sealed class ResponseLimitException : JsonSerializationException
    {
        internal ResponseLimitException()
            : base("Command result exceeds the transport size or complexity limit") { }
    }

    internal sealed class InvalidResponseJsonException : JsonSerializationException
    {
        internal InvalidResponseJsonException()
            : base("Command produced an invalid JSON value. Inspect the target state before repeating the command.") { }
    }

    /// <summary>Admit response graphs before freezing, and stop JSON writes before oversize copies.</summary>
    internal static class BoundedResponseJson
    {
        internal const int MaxDepth = 64;
        internal const int MaxNodes = 1000000;

        internal static JToken Freeze(object payload, JsonSerializer serializer = null, Budget budget = null)
        {
            budget ??= new Budget();
            budget.Check();
            if (payload is JToken token && !budget.ProtectDecimalPrecision)
            {
                using var reader = token.CreateReader();
                reader.MaxDepth = null; // Validate below returns the bounded transport error.
                Validate(reader, budget);
                return token;
            }
            using var writer = new TokenWriter(budget: budget);
            (serializer ?? JsonSerializer.CreateDefault()).Serialize(writer, payload);
            budget.Check(); // User OnError callbacks cannot turn a limit refusal into partial success.
            return writer.Token ?? JValue.CreateNull();
        }

        internal static object ToPlain(object payload, JsonSerializer serializer, Budget budget)
        {
            using var output = new PlainObjectJsonWriter();
            using var writer = new TokenWriter(output, budget);
            serializer.Serialize(writer, payload);
            budget.Check();
            return output.Result;
        }

        internal static JToken Parse(string json)
        {
            CheckText(json);
            using var input = new ResponseReader(json);
            using var output = new TokenWriter();
            output.WriteToken(input);
            if (input.Read())
                throw new InvalidResponseJsonException();
            return output.Token ?? throw new JsonReaderException("Invalid response payload");
        }

        // JsonWriter.WriteToken special-cases new Date(...) before the writer
        // sees the constructor. Reject it at the reader like every other one.
        private sealed class ResponseReader : JsonTextReader
        {
            internal ResponseReader(string json)
                : base(new StringReader(json))
            {
                DateParseHandling = DateParseHandling.None;
                MaxDepth = BoundedResponseJson.MaxDepth;
            }

            public override bool Read()
            {
                if (!base.Read())
                    return false;
                if (TokenType == JsonToken.StartConstructor)
                    throw new InvalidResponseJsonException();
                return true;
            }
        }

        internal static string Serialize(object payload)
        {
            using var output = new LimitedTextWriter();
            using var writer = new DepthLimitedTextWriter(output) { AutoCompleteOnClose = false };
            JsonSerializer.CreateDefault().Serialize(writer, payload);
            writer.Flush();
            return output.Finish();
        }

        internal static string Serialize(JToken token, int maxBytes)
        {
            using var output = new LimitedTextWriter(maxBytes);
            using var writer = new DepthLimitedTextWriter(output) { AutoCompleteOnClose = false };
            token.WriteTo(writer);
            writer.Flush();
            return output.Finish();
        }

        // Keep the async JSON compatibility contract, but admit the original producer while
        // writing. Physical UTF-8 admission also bounds every decoded scalar's storage.
        internal static string SerializeAdmitted(object payload)
        {
            var budget = new Budget();
            using var output = new AdmittedTextOutput();
            using var writer = new AdmittedTextWriter(output, budget) { AutoCompleteOnClose = false };
            JsonSerializer.CreateDefault().Serialize(writer, payload);
            budget.Check();
            writer.Flush();
            writer.CompleteRawValue();
            return output.Finish();
        }

        // Frozen execute_code values contain admitted tokens, never live
        // application getters. Count their wire bytes without materializing
        // each JSON string or invoking the project's converters again.
        internal sealed class FrozenBatchBudget
        {
            private readonly Budget budget = new();
            private readonly LimitedTextWriter sink;
            private readonly JsonSerializer serializer = new();
            private readonly bool admitted;

            internal FrozenBatchBudget(int limit, JArray outcomes)
            {
                // Count the actual bounded names once. Leave room for result delimiters,
                // state/reason changes, the omitted-row marker, counts and transport proofs.
                // The public JSON completion honors project writer settings. Copy
                // only wire formatting, never custom converters or resolvers.
                var settings = JsonConvert.DefaultSettings?.Invoke();
                if (settings != null)
                {
                    serializer.StringEscapeHandling = settings.StringEscapeHandling;
                    serializer.Formatting = settings.Formatting;
                    serializer.DateFormatString = settings.DateFormatString;
                    serializer.DateFormatHandling = settings.DateFormatHandling;
                    serializer.DateTimeZoneHandling = settings.DateTimeZoneHandling;
                    serializer.FloatFormatHandling = settings.FloatFormatHandling;
                    serializer.Culture = settings.Culture;
                }
                int envelopeBytes = serializer.Formatting == Formatting.Indented ? 2048 : 1024;
                sink = new LimitedTextWriter(Math.Max(0, limit - envelopeBytes - 48 * outcomes.Count), countOnly: true);
                admitted = Measure(outcomes);
                for (int i = 0; i < 96; i++)
                    budget.Node();
            }

            internal bool TryInclude(object row) => admitted && Measure(row);

            private bool Measure(object row)
            {
                try
                {
                    // Indentation grows on every line at the final row depth
                    // including WebSocket, arbitration and command-resume wrappers.
                    int levels = serializer.Formatting == Formatting.Indented ? 7 : 0;
                    using var writer = new AdmittedTextWriter(sink, budget)
                    {
                        AutoCompleteOnClose = false,
                        CloseOutput = false,
                        Formatting = serializer.Formatting,
                        DepthOffset = 7 - levels,
                    };
                    for (int level = 0; level < levels; level++)
                        writer.WriteStartArray();
                    serializer.Serialize(writer, row);
                    for (int level = 0; level < levels; level++)
                        writer.WriteEndArray();
                    writer.Flush();
                    budget.Check();
                    return true;
                }
                catch (ResponseLimitException)
                {
                    return false;
                }
            }
        }

        private static void CheckText(string value)
        {
            if (value != null && (value.Length > LargeResultWriter.MaxResultBytes || Encoding.UTF8.GetByteCount(value) > LargeResultWriter.MaxResultBytes))
                throw new ResponseLimitException();
        }

        private static void Validate(JsonReader reader, Budget budget = null, int depthOffset = 0)
        {
            budget = budget ?? new Budget();
            bool complete = false;
            while (reader.Read())
            {
                if (reader.Depth == 0 && reader.TokenType != JsonToken.Comment)
                    complete =
                        reader.TokenType != JsonToken.StartArray && reader.TokenType != JsonToken.StartObject && reader.TokenType != JsonToken.StartConstructor;
                int depth = reader.Depth + depthOffset;
                // Reader depth is zero-based for containers. An empty object or
                // array still consumes its own level even without a child token.
                if (depth > MaxDepth || depth == MaxDepth && reader.TokenType is JsonToken.StartArray or JsonToken.StartObject)
                    budget.Fail();
                switch (reader.TokenType)
                {
                    case JsonToken.Comment:
                    case JsonToken.StartConstructor:
                    case JsonToken.Undefined:
                        budget.Invalid();
                        break;
                    case JsonToken.EndObject:
                    case JsonToken.EndArray:
                    case JsonToken.EndConstructor:
                    case JsonToken.None:
                        continue;
                }
                if (reader.TokenType == JsonToken.Raw)
                    ValidateRaw(Convert.ToString(reader.Value, CultureInfo.InvariantCulture), budget, reader.Depth + depthOffset);
                else
                    budget.Value(reader.Value);
            }
            if (!complete)
                throw new JsonReaderException("Incomplete JSON value");
        }

        private static void ValidateRaw(string json, Budget budget, int depthOffset)
        {
            budget = budget ?? new Budget();
            try
            {
                CheckText(json);
            }
            catch (ResponseLimitException)
            {
                budget.Fail();
            }
            using var reader = new JsonTextReader(new StringReader(json ?? "null")) { MaxDepth = null, DateParseHandling = DateParseHandling.None };
            try
            {
                Validate(reader, budget, depthOffset);
            }
            catch (JsonReaderException)
            {
                budget.Invalid();
            }
        }

        internal sealed class Budget
        {
            private int nodes;
            private long scalarBytes;
            internal bool Exceeded { get; private set; }
            internal bool ProtectDecimalPrecision { get; set; }
            private bool invalid;

            internal void Invalid()
            {
                // Keep the refusal even if a converter handles the exception.
                invalid = true;
                throw new InvalidResponseJsonException();
            }

            internal void Check()
            {
                if (invalid)
                    throw new InvalidResponseJsonException();
                if (Exceeded)
                    throw new ResponseLimitException();
            }

            internal void Fail()
            {
                Exceeded = true;
                throw new ResponseLimitException();
            }

            internal void Node()
            {
                if (invalid)
                    throw new InvalidResponseJsonException();
                if (Exceeded || ++nodes > MaxNodes)
                    Fail();
            }

            internal void Value(object value)
            {
                Node();
                if (value is string text)
                {
                    if (text.Length > LargeResultWriter.MaxResultBytes)
                        Fail();
                    scalarBytes += Encoding.UTF8.GetByteCount(text);
                }
                else if (value is byte[] bytes)
                    scalarBytes += ((long)bytes.Length + 2) / 3 * 4;
                if (scalarBytes > LargeResultWriter.MaxResultBytes)
                    Fail();
            }
        }

        // Compose a JTokenWriter instead of inheriting its JTokenReader DeepClone fast path:
        // converters that call WriteToken must pass every node through admission too.
        private sealed class TokenWriter : JsonWriter
        {
            private readonly JsonWriter target;
            private readonly Budget budget;
            internal JToken Token => ((JTokenWriter)target).Token;

            internal TokenWriter(JsonWriter output = null, Budget budget = null)
            {
                target = output ?? new JTokenWriter { AutoCompleteOnClose = false };
                this.budget = budget ?? new Budget();
                this.budget.Check();
                AutoCompleteOnClose = false;
            }

            public override void Flush() => target.Flush();

            public override void Close()
            {
                target.Close();
                base.Close();
            }

            private void Enter()
            {
                if (Top >= MaxDepth)
                    budget.Fail();
                budget.Value(null);
            }

            public override void WriteStartObject()
            {
                Enter();
                base.WriteStartObject();
                target.WriteStartObject();
            }

            public override void WriteStartArray()
            {
                Enter();
                base.WriteStartArray();
                target.WriteStartArray();
            }

            public override void WriteStartConstructor(string name) => budget.Invalid();

            protected override void WriteEnd(JsonToken token) => target.WriteEnd();

            public override void WritePropertyName(string name)
            {
                budget.Value(name);
                base.WritePropertyName(name);
                target.WritePropertyName(name);
            }

            public override void WritePropertyName(string name, bool escape) => WritePropertyName(name);

            public override void WriteNull()
            {
                budget.Value(null);
                base.WriteNull();
                target.WriteNull();
            }

            public override void WriteUndefined() => budget.Invalid();

            public override void WriteComment(string text) => budget.Invalid();

            public override void WriteRaw(string json) => WriteRawValue(json);

            public override void WriteRawValue(string json)
            {
                ValidateRaw(json, budget, Top);
                base.WriteValue(0); // Update this writer's value state; only target owns the token.
                if (target is JTokenWriter)
                {
                    // JsonTextReader accepts extensions such as trailing commas.
                    // Normalize raw handler fragments before putting them on the wire.
                    using var reader = new JsonTextReader(new StringReader(json ?? "null")) { DateParseHandling = DateParseHandling.None, MaxDepth = MaxDepth };
                    target.WriteToken(reader);
                }
                else
                    target.WriteRawValue(json);
            }

            public override void WriteValue(object value)
            {
                if (value is BigInteger integer)
                {
                    budget.Value(integer.ToString(CultureInfo.InvariantCulture));
                    base.WriteValue(0);
                    target.WriteValue(value);
                }
                else
                    base.WriteValue(value);
            }

            public override void WriteValue(string value)
            {
                if (value == null)
                {
                    WriteNull();
                    return;
                }
                budget.Value(value);
                base.WriteValue(value);
                target.WriteValue(value);
            }

            public override void WriteValue(int value)
            {
                budget.Node();
                base.WriteValue(value);
                target.WriteValue(value);
            }

            public override void WriteValue(uint value)
            {
                budget.Node();
                base.WriteValue(value);
                target.WriteValue(value);
            }

            public override void WriteValue(long value)
            {
                budget.Node();
                base.WriteValue(value);
                target.WriteValue(value);
            }

            public override void WriteValue(ulong value)
            {
                budget.Node();
                base.WriteValue(value);
                target.WriteValue(value);
            }

            public override void WriteValue(float value)
            {
                budget.Node();
                base.WriteValue(value);
                target.WriteValue(value);
            }

            public override void WriteValue(double value)
            {
                budget.Node();
                base.WriteValue(value);
                target.WriteValue(value);
            }

            public override void WriteValue(bool value)
            {
                budget.Node();
                base.WriteValue(value);
                target.WriteValue(value);
            }

            public override void WriteValue(short value)
            {
                budget.Node();
                base.WriteValue(value);
                target.WriteValue(value);
            }

            public override void WriteValue(ushort value)
            {
                budget.Node();
                base.WriteValue(value);
                target.WriteValue(value);
            }

            public override void WriteValue(char value)
            {
                budget.Node();
                base.WriteValue(value);
                target.WriteValue(value);
            }

            public override void WriteValue(byte value)
            {
                budget.Node();
                base.WriteValue(value);
                target.WriteValue(value);
            }

            public override void WriteValue(sbyte value)
            {
                budget.Node();
                base.WriteValue(value);
                target.WriteValue(value);
            }

            public override void WriteValue(decimal value)
            {
                // ExecuteCode has no result schema. Preserve exact CLR decimal digits
                // before either server decoder can round them to a binary64 value.
                // The range check also avoids an overflowing conversion at decimal.MaxValue.
                if (budget.ProtectDecimalPrecision && (value <= -1e15m || value >= 1e15m || (decimal)(double)value != value))
                {
                    WriteValue(value.ToString(CultureInfo.InvariantCulture));
                    return;
                }
                budget.Node();
                base.WriteValue(value);
                target.WriteValue(value);
            }

            public override void WriteValue(DateTime value)
            {
                budget.Node();
                base.WriteValue(value);
                target.WriteValue(value);
            }

            public override void WriteValue(DateTimeOffset value)
            {
                budget.Node();
                base.WriteValue(value);
                target.WriteValue(value);
            }

            public override void WriteValue(byte[] value)
            {
                if (value == null)
                {
                    WriteNull();
                    return;
                }
                budget.Value(value);
                base.WriteValue(value);
                target.WriteValue(target is JTokenWriter ? (byte[])value.Clone() : value);
            }

            public override void WriteValue(TimeSpan value)
            {
                budget.Node();
                base.WriteValue(value);
                target.WriteValue(value);
            }

            public override void WriteValue(Guid value)
            {
                budget.Node();
                base.WriteValue(value);
                target.WriteValue(value);
            }

            public override void WriteValue(Uri value)
            {
                if (value == null)
                {
                    WriteNull();
                    return;
                }
                budget.Value(value.OriginalString);
                base.WriteValue(value);
                target.WriteValue(value);
            }
        }

        private sealed class AdmittedTextWriter : JsonTextWriter
        {
            private readonly Budget budget;

            private readonly AdmittedTextOutput output;
            private int rawStart = -1,
                rawEnd,
                rawDepth;
            private bool writingValue;
            private string rawValue;

            // A converter may split one raw value across multiple calls. Validate
            // that slice, not the enclosing document where a second field might fit.
            internal void CompleteRawValue()
            {
                if (rawStart < 0)
                    return;
                string raw = rawValue ?? output.Slice(rawStart, rawEnd - rawStart);
                rawValue = null;
                rawStart = -1;
                ValidateRaw(raw, budget, rawDepth);
                if (!StrictJson.IsSingleValue(raw))
                    budget.Invalid();
            }

            public override void WriteRaw(string json)
            {
                if (!writingValue && (rawStart < 0 || output.Length != rawEnd))
                    budget.Invalid();
                base.WriteRaw(json);
                if (!writingValue)
                {
                    rawEnd = output.Length;
                    rawValue = null;
                }
            }

            public override void WriteRawValue(string json)
            {
                CompleteRawValue();
                if (output == null || string.IsNullOrEmpty(json))
                    budget.Invalid();
                rawDepth = Top;
                writingValue = true;
                try
                {
                    base.WriteRawValue(json);
                }
                finally
                {
                    writingValue = false;
                }
                rawEnd = output.Length;
                rawStart = rawEnd - json.Length;
                rawValue = json;
            }

            public override void WritePropertyName(string name)
            {
                budget.Node();
                base.WritePropertyName(name);
            }

            public override void WritePropertyName(string name, bool escape)
            {
                budget.Node();
                base.WritePropertyName(name, escape);
            }

            public override void WriteNull()
            {
                budget.Node();
                base.WriteNull();
            }

            public override void WriteUndefined() => budget.Invalid();

            public override void WriteComment(string text) => budget.Invalid();

            public override void WriteValue(object value)
            {
                // JsonWriter dispatches other boxed values through the typed virtual methods.
                if (value is BigInteger)
                    budget.Node();
                base.WriteValue(value);
            }

            internal AdmittedTextWriter(TextWriter output, Budget budget)
                : base(output)
            {
                this.budget = budget;
                this.output = output as AdmittedTextOutput;
            }

            internal int DepthOffset { get; set; }

            private void Enter()
            {
                if (Top + DepthOffset >= MaxDepth)
                {
                    budget.Fail();
                    throw new ResponseLimitException();
                }
                budget.Node();
            }

            public override void WriteStartObject()
            {
                Enter();
                base.WriteStartObject();
            }

            public override void WriteStartArray()
            {
                Enter();
                base.WriteStartArray();
            }

            public override void WriteStartConstructor(string name) => budget.Invalid();

            public override void WriteValue(string value)
            {
                budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(int value)
            {
                budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(uint value)
            {
                budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(long value)
            {
                budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(ulong value)
            {
                budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(float value)
            {
                budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(double value)
            {
                budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(float? value)
            {
                // JsonTextWriter handles non-null nullable floats without the typed virtual call.
                if (value.HasValue)
                    budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(double? value)
            {
                // JsonTextWriter handles non-null nullable floats without the typed virtual call.
                if (value.HasValue)
                    budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(bool value)
            {
                budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(short value)
            {
                budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(ushort value)
            {
                budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(char value)
            {
                budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(byte value)
            {
                budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(sbyte value)
            {
                budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(decimal value)
            {
                budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(DateTime value)
            {
                budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(DateTimeOffset value)
            {
                budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(byte[] value)
            {
                if (value != null)
                    budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(TimeSpan value)
            {
                budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(Guid value)
            {
                budget.Node();
                base.WriteValue(value);
            }

            public override void WriteValue(Uri value)
            {
                if (value != null)
                    budget.Node();
                base.WriteValue(value);
            }
        }

        private sealed class DepthLimitedTextWriter : JsonTextWriter
        {
            public override void WriteRawValue(string json)
            {
                ValidateRaw(json, null, Top);
                // JToken roots bypass TokenWriter. Normalize Json.NET's loose
                // syntax here as well rather than emitting a non-JSON fragment.
                using var reader = new ResponseReader(json ?? "null");
                WriteToken(reader);
            }

            internal DepthLimitedTextWriter(TextWriter output)
                : base(output) { }

            private void Enter()
            {
                if (Top >= MaxDepth)
                    throw new ResponseLimitException();
            }

            public override void WriteStartObject()
            {
                Enter();
                base.WriteStartObject();
            }

            public override void WriteStartArray()
            {
                Enter();
                base.WriteStartArray();
            }

            public override void WriteStartConstructor(string name) => throw new InvalidResponseJsonException();

            public override void WriteUndefined() => throw new InvalidResponseJsonException();

            public override void WriteComment(string text) => throw new InvalidResponseJsonException();
        }

        private sealed class AdmittedTextOutput : LimitedTextWriter
        {
            private bool exactCounting;
            internal int Length => text.Length;

            internal string Slice(int offset, int count) => text.ToString(offset, count);

            private bool CanAppendWithoutCounting(int count)
            {
                if (exactCounting)
                    return false;
                // UTF-8 uses at most three bytes per UTF-16 code unit, including an unmatched
                // surrogate. This is only a fast-path bound, never a lower admission limit.
                if (count <= LargeResultWriter.MaxResultBytes / 3 - text.Length)
                    return true;

                if (text.Length != 0)
                {
                    var buffer = new char[Math.Min(8192, text.Length)];
                    for (int offset = 0; offset < text.Length; )
                    {
                        int length = Math.Min(buffer.Length, text.Length - offset);
                        text.CopyTo(offset, buffer, 0, length);
                        CountChunk(Encoding.UTF8.GetByteCount(buffer, 0, length), buffer[0], buffer[length - 1]);
                        offset += length;
                    }
                }
                exactCounting = true;
                // CountChunk retains a trailing high surrogate for the next incoming fragment.
                return false;
            }

            public override void Write(char value)
            {
                if (CanAppendWithoutCounting(1))
                    text.Append(value);
                else
                    base.Write(value);
            }

            public override void Write(string value)
            {
                if (value == null)
                    return;
                if (CanAppendWithoutCounting(value.Length))
                    text.Append(value);
                else
                    base.Write(value);
            }

            public override void Write(char[] buffer, int index, int count)
            {
                if (CanAppendWithoutCounting(count))
                    text.Append(buffer, index, count);
                else
                    base.Write(buffer, index, count);
            }
        }

        private class LimitedTextWriter : TextWriter
        {
            protected readonly StringBuilder text = new();
            private readonly int maxBytes;
            private long bytes;
            private bool highSurrogate;
            public override Encoding Encoding => Encoding.UTF8;

            private readonly bool countOnly;

            internal LimitedTextWriter(int maxBytes = LargeResultWriter.MaxResultBytes, bool countOnly = false) =>
                (this.maxBytes, this.countOnly) = (maxBytes, countOnly);

            private void Count(char value)
            {
                if (highSurrogate)
                {
                    highSurrogate = false;
                    if (char.IsLowSurrogate(value))
                    {
                        Add(4);
                        return;
                    }
                    Add(3);
                }
                if (char.IsHighSurrogate(value))
                    highSurrogate = true;
                else
                    Add(
                        value < 0x80 ? 1
                        : value < 0x800 ? 2
                        : 3
                    );
            }

            private void Add(int count)
            {
                bytes += count;
                if (bytes > maxBytes)
                    throw new ResponseLimitException();
            }

            public override void Write(char value)
            {
                Count(value);
                if (!countOnly)
                    text.Append(value);
            }

            public override void Write(string value)
            {
                if (value == null)
                    return;
                if (value.Length > 0)
                    CountChunk(Encoding.UTF8.GetByteCount(value), value[0], value[value.Length - 1]);
                if (!countOnly)
                    text.Append(value);
            }

            public override void Write(char[] buffer, int index, int count)
            {
                if (count > 0)
                    CountChunk(Encoding.UTF8.GetByteCount(buffer, index, count), buffer[index], buffer[index + count - 1]);
                if (!countOnly)
                    text.Append(buffer, index, count);
            }

            protected void CountChunk(int count, char first, char last)
            {
                // UTF8 counts isolated surrogates as three-byte replacements. Carry a
                // trailing high surrogate across writer calls so a split pair counts four.
                if (highSurrogate)
                    count += char.IsLowSurrogate(first) ? 1 : 3;
                highSurrogate = char.IsHighSurrogate(last);
                if (highSurrogate)
                    count -= 3;
                Add(count);
            }

            internal string Finish()
            {
                if (bytes > maxBytes)
                    throw new ResponseLimitException();
                if (highSurrogate)
                {
                    highSurrogate = false;
                    Add(3);
                }
                return text.ToString();
            }
        }
    }
}
