using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Security;
using MCPForUnity.Editor.Services.AssetGen.Http;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Services.AssetGen.Providers
{
    /// <summary>
    /// Shared HTTP-response helpers for provider adapters: read the response text (falling back to
    /// a UTF-8 decode of the raw body) and truncate long bodies for inclusion in error messages.
    /// </summary>
    internal static class ProviderHttp
    {
        internal sealed class TemporaryReadFailure : IOException
        {
            internal int? RetryAfterSeconds { get; }

            internal TemporaryReadFailure(int? seconds = null, int? status = null)
                : base(status > 0 ? $"Provider read temporarily unavailable (HTTP {status})." : "Provider read temporarily unavailable.") =>
                RetryAfterSeconds = seconds;
        }

        internal static bool Temporary(Exception error) =>
            error is System.Net.WebException
            || error is System.Net.Sockets.SocketException
            || error is TimeoutException
            || error is System.Net.Http.HttpRequestException
            || error is IOException && (error.InnerException is System.Net.Sockets.SocketException || error is EndOfStreamException);

        internal static bool Temporary(HttpResult response) =>
            response == null
            || response.ConnectionError
            || (!response.Ok && (response.Status <= 0 || response.Status == 408 || response.Status == 429 || response.Status >= 500 && response.Status <= 599));

        internal static async Task<HttpResult> ReadAsync(IHttpTransport http, HttpRequestSpec request, CancellationToken token)
        {
            HttpResult response;
            try
            {
                response = await http.SendAsync(request, token).ConfigureAwait(false);
            }
            catch (Exception error) when (Temporary(error))
            {
                token.ThrowIfCancellationRequested();
                throw new TemporaryReadFailure();
            }
            if (Temporary(response))
            {
                response?.Dispose();
                token.ThrowIfCancellationRequested();
                throw new TemporaryReadFailure(response?.RetryAfterSeconds, response?.Status);
            }
            return response;
        }

        internal static int ReadDelay(int retry, int? requested) => Math.Max(1, requested ?? (2 << retry));

        internal const int MaxRequestBytes = 48 * 1024 * 1024;

        /// <summary>Count compact JSON UTF-8 bytes before allocating its string or request body.</summary>
        public static byte[] SerializeRequest(JObject body)
        {
            // Json.NET may create an escape buffer for an individual string. Bound those inputs
            // before writing, then measure escaped text, Unicode and the complete JSON envelope.
            foreach (JToken token in body.Descendants())
                if (token.Type == JTokenType.String && ((string)token).Length > MaxRequestBytes)
                    throw new IOException("Provider request exceeds the 48 MiB input limit.");
            long byteCount;
            using (var counter = new RequestByteCounter())
            {
                WriteJson(body, counter);
                byteCount = counter.Length;
            }
            byte[] bytes = new byte[(int)byteCount]; // The counter bounds the conversion and allocation.
            using (var stream = new MemoryStream(bytes, 0, bytes.Length, true, false))
            {
                WriteJson(body, stream);
                if (stream.Position != byteCount)
                    throw new IOException("Provider request changed during serialization.");
            }
            return bytes;
        }

        private static void WriteJson(JObject body, Stream stream)
        {
            using var text = new StreamWriter(stream, new UTF8Encoding(false), 1024, true);
            using var json = new JsonTextWriter(text) { Formatting = Formatting.None };
            body.WriteTo(json);
            json.Flush();
            text.Flush();
        }

        private sealed class RequestByteCounter : Stream
        {
            private long _length;
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => _length;
            public override long Position
            {
                get => _length;
                set => throw new NotSupportedException();
            }

            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (count > MaxRequestBytes - _length)
                    throw new IOException("Provider request exceeds the 48 MiB input limit.");
                _length += count;
            }

            public override void WriteByte(byte value)
            {
                if (_length == MaxRequestBytes)
                    throw new IOException("Provider request exceeds the 48 MiB input limit.");
                _length++;
            }
        }

        /// <summary>
        /// Throw unless <paramref name="url"/> is an absolute https URL whose host is exactly
        /// <paramref name="allowedHost"/>. Adapters route every auth-bearing request URL through
        /// this so a malicious/MITM'd provider response (e.g. a rogue response_url) can't redirect
        /// the API key to an attacker host. The error is scrubbed of the key.
        /// </summary>
        public static void RequireHost(string url, string allowedHost, string apiKey, string context)
        {
            if (
                !Uri.TryCreate(url, UriKind.Absolute, out Uri u)
                || u.Scheme != Uri.UriSchemeHttps
                || !string.Equals(u.Host, allowedHost, StringComparison.OrdinalIgnoreCase)
            )
            {
                throw new Exception(
                    SecretRedactor.Scrub(
                        $"{context}: refusing to send credentials to an unexpected host in URL '{url}' (expected https://{allowedHost}).",
                        apiKey
                    )
                );
            }
        }

        /// <summary>Response text, falling back to a UTF-8 decode of the raw body when Text is empty.</summary>
        public static string BodyText(HttpResult res)
        {
            string text = res?.Text;
            if (string.IsNullOrEmpty(text) && res?.Body != null)
                text = Encoding.UTF8.GetString(res.Body);
            return text;
        }

        internal static JObject ErrorObject(string text)
        {
            try
            {
                return string.IsNullOrEmpty(text) ? null : BoundedJson.ParseObject(text);
            }
            catch (Exception error) when (error is JsonException || error is InvalidDataException)
            {
                // Error documents are optional. A malformed one must not hide the HTTP status.
                return null;
            }
        }

        internal static JObject ParseOk(HttpResult response, string apiKey, string operation)
        {
            string text = BodyText(response);
            if (response?.Ok == true)
                return string.IsNullOrEmpty(text) ? new JObject() : BoundedJson.ParseObject(text);
            JObject json = ErrorObject(text);
            JToken error = json?["error"];
            string detail = (json?["detail"] ?? json?["message"] ?? (error as JObject)?["message"] ?? error)?.ToString() ?? text;
            throw new Exception($"{operation} failed (status={response?.Status}): {Truncate(SecretRedactor.Scrub(detail ?? "", apiKey))}");
        }

        /// <summary>Cap a (possibly null) string at 500 chars for inclusion in an error message.</summary>
        public static string Truncate(string s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;
            return s.Length <= 500 ? s : s.Substring(0, 500) + "…";
        }
    }
}
