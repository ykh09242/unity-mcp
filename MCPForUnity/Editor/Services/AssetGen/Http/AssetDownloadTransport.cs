using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Runtime.Helpers;

namespace MCPForUnity.Editor.Services.AssetGen.Http
{
    /// <summary>
    /// Downloads artifacts using validated IP literals, with the original Host for TLS/SNI.
    /// UnityWebRequest cannot pin DNS resolution, so it must not handle provider result URLs.
    /// </summary>
    internal sealed class AssetDownloadTransport
    {
        internal const int MaxRedirects = 5;
        internal const long MaxDownloadBytes = 8L * 1024 * 1024 * 1024;
        internal static readonly TimeSpan DownloadTimeout = TimeSpan.FromHours(1);
        private readonly string _projectRoot;
        private readonly AssetOperationProgress _progress;
        private readonly Func<string, Task<IPAddress[]>> _resolve;
        private readonly Func<Uri, IPAddress, CancellationToken, Task<HttpResult>> _send;
        private readonly TimeSpan _timeout;

        internal AssetDownloadTransport(
            Func<string, Task<IPAddress[]>> resolve = null,
            Func<Uri, IPAddress, CancellationToken, Task<HttpResult>> send = null,
            string projectRoot = null,
            AssetOperationProgress progress = null,
            TimeSpan? timeout = null
        )
        {
            _timeout = timeout ?? DownloadTimeout;
            _projectRoot = projectRoot;
            _progress = progress;
            _resolve = resolve ?? Dns.GetHostAddressesAsync;
            _send = send ?? SendPinnedAsync;
        }

        internal async Task<HttpResult> DownloadAsync(string provider, string url, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_timeout);
            try
            {
                return await DownloadCoreAsync(provider, url, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                throw new TimeoutException("Provider download timed out.");
            }
        }

        private async Task<HttpResult> DownloadCoreAsync(string provider, string url, CancellationToken token)
        {
            Uri uri = AssetDownloadPolicy.RequireAllowedUrl(provider, url);
            for (int redirects = 0; ; redirects++)
            {
                token.ThrowIfCancellationRequested();
                IPAddress[] addresses = await ResolveAsync(uri.IdnHost, token).ConfigureAwait(false);
                AssetDownloadPolicy.RequirePublicAddresses(addresses);
                HttpResult result = null;
                for (int i = 0; i < addresses.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        result = await _send(uri, addresses[i], token).ConfigureAwait(false);
                        break;
                    }
                    catch (Exception e) when (!token.IsCancellationRequested && i + 1 < addresses.Length && IsConnectionFailure(e))
                    {
                        // Retry only the already validated DNS snapshot, never resolve again here.
                    }
                }
                if (result == null)
                    throw new EndOfStreamException("Provider download returned no response.");
                bool transferred = false;
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (!IsRedirect(result.Status))
                    {
                        transferred = true;
                        return result;
                    }
                    if (redirects >= MaxRedirects)
                        throw new InvalidOperationException("Provider download exceeded the redirect limit.");
                    if (string.IsNullOrWhiteSpace(result.RedirectLocation) || !Uri.TryCreate(uri, result.RedirectLocation, out Uri target))
                        throw new InvalidOperationException("Provider download returned an invalid redirect.");
                    uri = AssetDownloadPolicy.RequireAllowedUrl(provider, target.AbsoluteUri);
                }
                finally
                {
                    if (!transferred)
                        result.Dispose();
                }
            }
        }

        private async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (ct.Register(() => canceled.TrySetCanceled()))
            {
                Task<IPAddress[]> lookup = _resolve(host);
                await Task.WhenAny(lookup, canceled.Task).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    // System DNS is not cancellable on this profile. Drain a late fault
                    // without keeping the job, token or transport alive.
                    _ = lookup.ContinueWith(
                        t =>
                        {
                            _ = t.Exception;
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default
                    );
                    ct.ThrowIfCancellationRequested();
                }
                return await lookup.ConfigureAwait(false);
            }
        }

        private static bool IsRedirect(int status) => status == 301 || status == 302 || status == 303 || status == 307 || status == 308;

        private static bool IsConnectionFailure(Exception error) =>
            error is WebException web && (web.Status == WebExceptionStatus.ConnectFailure || web.Status == WebExceptionStatus.Timeout)
            || error is HttpRequestException { InnerException: SocketException };

        private static string PinnedUrl(Uri uri, IPAddress address)
        {
            AssetDownloadPolicy.RequirePublicAddresses(new[] { address });
            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();
            // Preserve the escaped path/query of signed CDN URLs. No second hostname lookup.
            string host = address.AddressFamily == AddressFamily.InterNetworkV6 ? "[" + address + "]" : address.ToString();
            return "https://" + host + uri.PathAndQuery;
        }

#if UNITY_7000_0_OR_NEWER || NET6_0_OR_GREATER
        internal static HttpRequestMessage CreatePinnedRequest(Uri uri, IPAddress address)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, PinnedUrl(uri, address));
            // CoreCLR uses the explicit Host for TLS/SNI and the URI literal for the socket.
            request.Headers.Host = uri.IdnHost;
            request.Headers.ConnectionClose = true;
            return request;
        }

        internal static HttpClientHandler CreatePinnedHandler() =>
            new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                UseCookies = false,
                ServerCertificateCustomValidationCallback = (_, __, ___, errors) => errors == SslPolicyErrors.None,
            };

        private async Task<HttpResult> SendPinnedAsync(Uri uri, IPAddress address, CancellationToken ct)
        {
            using var request = CreatePinnedRequest(uri, address);
            // Isolate each validated hop's connection pool. The outer deadline also covers the streamed body.
            using var client = new HttpClient(CreatePinnedHandler()) { Timeout = Timeout.InfiniteTimeSpan };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            return await ReadResponseAsync(response, ct).ConfigureAwait(false);
        }

        internal async Task<HttpResult> ReadResponseAsync(HttpResponseMessage response, CancellationToken ct)
        {
            var result = new HttpResult
            {
                Status = (int)response.StatusCode,
                RetryAfterSeconds = HttpResult.ParseRetryAfter(response.Headers.RetryAfter?.ToString()),
                RedirectLocation = response.Headers.Location?.OriginalString,
                IsSuccess = response.IsSuccessStatusCode,
            };
            if (!result.IsSuccess)
                return result;
            using var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            result.DownloadedFile = await DownloadedArtifact
                .ReadAsync(body, response.Content.Headers.ContentLength ?? -1, MaxDownloadBytes, _projectRoot, ct, _progress)
                .ConfigureAwait(false);
            return result;
        }
#else
        internal static HttpWebRequest CreatePinnedRequest(Uri uri, IPAddress address)
        {
            var request = (HttpWebRequest)WebRequest.Create(PinnedUrl(uri, address));
            request.Host = uri.IdnHost;
            request.Method = "GET";
            request.AllowAutoRedirect = false;
            request.Proxy = null;
            request.KeepAlive = false;
            // KeepAlive=false closes this connection after use, but can still borrow a pooled one.
            // Isolate the connection so a different TLS hostname on the same IP cannot be reused.
            request.ConnectionGroupName = Guid.NewGuid().ToString("N");
            request.UseDefaultCredentials = false;
            request.Credentials = null;
            request.CookieContainer = null;
            // Mono's TLS implementation authenticates request.Host, not the pinned IP literal.
            // Require normal hostname/chain checks even if an application set a global callback.
            request.ServerCertificateValidationCallback = (_, __, ___, errors) => errors == SslPolicyErrors.None;
            return request;
        }

        private async Task<HttpResult> SendPinnedAsync(Uri uri, IPAddress address, CancellationToken ct)
        {
            HttpWebRequest request = CreatePinnedRequest(uri, address);
            using (ct.Register(request.Abort))
            {
                try
                {
                    HttpWebResponse response;
                    try
                    {
                        response = (HttpWebResponse)await request.GetResponseAsync().ConfigureAwait(false);
                    }
                    catch (WebException e) when (e.Response is HttpWebResponse)
                    {
                        response = (HttpWebResponse)e.Response;
                    }
                    using (response)
                    {
                        var result = new HttpResult
                        {
                            Status = (int)response.StatusCode,
                            RetryAfterSeconds = HttpResult.ParseRetryAfter(response.Headers[HttpResponseHeader.RetryAfter]),
                            RedirectLocation = response.Headers[HttpResponseHeader.Location],
                            IsSuccess = (int)response.StatusCode >= 200 && (int)response.StatusCode < 300,
                        };
                        // Redirect/error bodies are unnecessary and must not be staged as assets.
                        if (!result.IsSuccess)
                            return result;
                        using Stream body = response.GetResponseStream();
                        result.DownloadedFile = await DownloadedArtifact
                            .ReadAsync(body, response.ContentLength, MaxDownloadBytes, _projectRoot, ct, _progress)
                            .ConfigureAwait(false);
                        return result;
                    }
                }
                catch (Exception) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
                finally
                {
                    request.ServicePoint.CloseConnectionGroup(request.ConnectionGroupName);
                }
            }
        }
#endif
    }

    // Own the file handle, not just its name: cancellation/reload releases it and deletes the
    // staging file. No Unity APIs run here; the main-thread transport captures the project root.
    internal sealed class DownloadedArtifact : IDisposable
    {
        private FileStream stream;
        private AssetDiskBudget.Lease lease;
        private readonly Stream reader;
        internal string Path { get; }
        internal long Length { get; }
        internal string Sha256 { get; }

        private DownloadedArtifact(FileStream stream, string path, string hash, AssetDiskBudget.Lease lease)
        {
            this.stream = stream;
            this.lease = lease;
            reader = new ReadOnlyDownload(stream);
            Path = path;
            Length = stream.Length;
            Sha256 = hash;
        }

        internal Stream Rewind()
        {
            FileStream current = stream ?? throw new ObjectDisposedException(nameof(DownloadedArtifact));
            current.Position = 0;
            return reader;
        }

        // A borrowed view cannot alter bytes covered by Sha256 or close their owner.
        private sealed class ReadOnlyDownload : Stream
        {
            private readonly Stream source;

            internal ReadOnlyDownload(Stream source) => this.source = source;

            public override bool CanRead => source.CanRead;
            public override bool CanSeek => source.CanSeek;
            public override bool CanWrite => false;
            public override long Length => source.Length;
            public override long Position
            {
                get => source.Position;
                set => source.Position = value;
            }

            public override int Read(byte[] buffer, int offset, int count) => source.Read(buffer, offset, count);

            public override int ReadByte() => source.ReadByte();

            public override long Seek(long offset, SeekOrigin origin) => source.Seek(offset, origin);

            public override void Flush() { }

            public override void SetLength(long value) => throw new NotSupportedException("Downloaded bytes are immutable.");

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("Downloaded bytes are immutable.");

            protected override void Dispose(bool disposing) { }
        }

        public void Dispose()
        {
            try
            {
                Interlocked.Exchange(ref stream, null)?.Dispose();
            }
            finally
            {
                // DeleteOnClose normally removes the staging file. If deletion fails, its
                // reservation remains held rather than making remaining bytes invisible.
                if (lease?.StageRemoved(Path) == true)
                    Interlocked.Exchange(ref lease, null)?.Dispose();
                else
                    lease?.RetainUntilFileRemoved(Path);
            }
        }

        internal static async Task<DownloadedArtifact> ReadAsync(
            Stream body,
            long contentLength,
            long maxBytes,
            string projectRoot,
            CancellationToken ct,
            AssetOperationProgress progress = null
        )
        {
            ct.ThrowIfCancellationRequested();
            if (body == null || maxBytes <= 0 || contentLength > maxBytes || contentLength < -1)
                throw new IOException("Provider download exceeds the byte limit or has an invalid body length.");
            if (string.IsNullOrWhiteSpace(projectRoot) || !System.IO.Path.IsPathRooted(projectRoot))
                throw new InvalidOperationException("A project root is required for artifact staging.");
            AssetDiskBudget.Lease lease = await AssetDiskBudget.ReserveDownloadAsync(projectRoot, contentLength, ct).ConfigureAwait(false);
            FileStream output = null;
            string path = null;
            try
            {
                string directory = SafePathUtility.ResolveWithinRoot(projectRoot, "Temp/McpAssetDownloads");
                Directory.CreateDirectory(directory);
                path = SafePathUtility.ResolveWithinRoot(projectRoot, System.IO.Path.Combine(directory, Guid.NewGuid().ToString("N") + ".part"));
                output = new FileStream(
                    path,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    64 * 1024,
                    FileOptions.Asynchronous | FileOptions.DeleteOnClose
                );
                lease.BindStage(path, deleteOnClose: true);
                SafePathUtility.ResolveWithinRoot(projectRoot, path);
                using var sha = new ArtifactDigest();
                var buffer = new byte[64 * 1024];
                long length = 0;
                long reserved = Math.Max(0, contentLength);
                int read;
                progress?.BeginTransfer();
                progress?.ReportBytes(0, contentLength);
                while ((read = await body.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) != 0)
                {
                    ct.ThrowIfCancellationRequested();
                    if (read > maxBytes - length || (contentLength >= 0 && read > contentLength - length))
                        throw new IOException("Provider download exceeds its declared length or byte limit.");
                    if (contentLength < 0 && read > reserved - length)
                    {
                        // Unknown-length bodies claim in 1 MiB blocks instead of probing
                        // disk free space for every 64 KiB read. The final unused tail is released.
                        long growth = Math.Min(maxBytes - reserved, Math.Max(1024L * 1024, read - (reserved - length)));
                        lease.Increase(growth);
                        reserved += growth;
                    }
                    await output.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                    lease.RecordWritten(read);
                    sha.Append(buffer, read);
                    length += read;
                    progress?.ReportBytes(length, contentLength);
                }
                if (contentLength >= 0 && length != contentLength)
                    throw new EndOfStreamException("Provider download ended before its declared length.");
                await output.FlushAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                lease.TrimToWritten();
                var artifact = new DownloadedArtifact(output, path, sha.FinishHex(), lease);
                output = null;
                lease.CompleteTransfer();
                lease = null;
                return artifact;
            }
            finally
            {
                try
                {
                    output?.Dispose();
                }
                finally
                {
                    if (lease != null)
                    {
                        lease.CompleteTransfer();
                        if (output == null || lease.StageRemoved(path))
                            lease.Dispose();
                        else
                            lease.RetainUntilFileRemoved(path);
                    }
                }
            }
        }
    }
}
