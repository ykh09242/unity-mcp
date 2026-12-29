using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Security;
using MCPForUnity.Editor.Services;
using UnityEditor;

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>
    /// Helper methods for managing HTTP endpoint URLs used by the MCP bridge.
    /// Ensures the stored value is always the base URL (without trailing path),
    /// and provides convenience accessors for specific endpoints.
    ///
    /// HTTP Local and HTTP Remote use separate EditorPrefs keys so that switching
    /// between scopes does not overwrite the other scope's URL.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public static class HttpEndpointUtility
    {
        private const string LocalPrefKey = EditorPrefKeys.HttpBaseUrl;
        private const string RemotePrefKey = EditorPrefKeys.HttpRemoteBaseUrl;
        private const string DefaultLocalBaseUrl = "http://127.0.0.1:8080";
        private const string DefaultRemoteBaseUrl = "";
        private static readonly Regex DiagnosticUrl = new Regex(
            // Quotes and angle brackets can be URL data, including in credentials. Stopping
            // at punctuation can expose the remainder of a query or user-info component.
            @"\b(?:https?|wss?)://\S+",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100)
        );

        private static int unreadableTokenWarned;

        /// <summary>
        /// Reads the current launch token on every connection, including reconnects.
        /// This method is safe on background threads and never reads EditorPrefs.
        /// </summary>
        public static string ReadLocalAuthToken(Uri endpoint)
        {
            string token = Environment.GetEnvironmentVariable("UNITY_MCP_LOCAL_AUTH_TOKEN");
            if (!string.IsNullOrWhiteSpace(token))
            {
                return token.Trim();
            }

            string path = GetLocalAuthTokenPath(endpoint);
            if (path == null)
                return string.Empty;

            try
            {
                return File.ReadAllText(path).Trim();
            }
            catch (FileNotFoundException)
            {
                return string.Empty;
            }
            catch (DirectoryNotFoundException)
            {
                return string.Empty;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException)
            {
                // For example a token owned by another account (a root container), a locked file or a directory.
                // Callers read the token on every connection attempt, so warn once per domain load.
                if (System.Threading.Interlocked.Exchange(ref unreadableTokenWarned, 1) == 0)
                    McpLog.Warn($"Cannot read the local MCP auth token at {path} ({ex.GetType().Name}); set UNITY_MCP_LOCAL_AUTH_TOKEN or check the file.");
                return string.Empty;
            }
        }

        internal static string GetLocalAuthTokenPath(Uri endpoint)
        {
            string path = Environment.GetEnvironmentVariable("UNITY_MCP_LOCAL_AUTH_TOKEN_FILE");
            if (string.IsNullOrWhiteSpace(path))
            {
                // Do not disclose a local credential to an arbitrary configured host.
                if (!endpoint.IsLoopback && !IsBindAllInterfacesHost(endpoint.Host))
                {
                    return null;
                }
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                path = Path.Combine(home, ".unity-mcp", "auth", $"token-{endpoint.Port}");
            }
            else if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
            {
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.Substring(2));
            }

            return Path.GetFullPath(path);
        }

        /// <summary>An approved endpoint and its credential, captured together before asynchronous work.</summary>
        internal sealed class ConnectionSettings
        {
            internal readonly string BaseUrl;
            internal readonly bool Remote;
            internal readonly string ApiKey;

            internal ConnectionSettings(string baseUrl, bool remote, string apiKey)
            {
                BaseUrl = baseUrl;
                Remote = remote;
                ApiKey = apiKey;
            }

            internal string McpRpcUrl => AppendPathSegment(BaseUrl, "mcp");

            internal Dictionary<string, string> GetAuthHeaders()
            {
                string token = Remote ? ApiKey : ReadLocalAuthToken(new Uri(BaseUrl));
                var headers = new Dictionary<string, string>();
                if (!string.IsNullOrEmpty(token))
                    headers[Remote ? AuthConstants.ApiKeyHeader : AuthConstants.LocalTokenHeader] = token;
                return headers;
            }
        }

        internal static ConnectionSettings CaptureConnectionSettings() => CaptureConnectionSettings(IsRemoteScope());

        internal static ConnectionSettings CaptureConnectionSettings(bool remote, bool migrateCredentials = true)
        {
            string baseUrl = remote ? ValidateRemoteConfigurationUrl() : GetLocalBaseUrl();
            return new ConnectionSettings(baseUrl, remote, remote ? GetRemoteApiKey(baseUrl, migrateCredentials) : string.Empty);
        }

        /// <summary>Authentication headers for generated native MCP client configurations.</summary>
        public static Dictionary<string, string> GetAuthHeaders() => CaptureConnectionSettings().GetAuthHeaders();

        // The injected storage keeps tests away from real preferences and OS credentials.
        internal static RemoteApiKeyStorage RemoteKeys = new RemoteApiKeyStorage(
            () => SecureKeyStore.Persistent,
            key => EditorPrefs.GetString(key, string.Empty),
            EditorPrefs.DeleteKey
        );

        // A legacy global key has no trustworthy destination. Reading it must never authorize reuse.
        internal static bool HasLegacyApiKey => RemoteKeys.HasLegacyApiKey;

        internal static string GetRemoteOrigin(string baseUrl)
        {
            if (
                !Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || !string.IsNullOrEmpty(uri.UserInfo)
                || !string.IsNullOrEmpty(uri.Fragment)
            )
                return null;
            return $"{uri.Scheme.ToLowerInvariant()}://{uri.IdnHost.ToLowerInvariant()}:{uri.Port}";
        }

        internal sealed class AuthenticationOriginChangedException : InvalidOperationException
        {
            internal const string Guidance = "Review custom HTTP authentication and update the endpoint and its authentication settings manually.";

            internal AuthenticationOriginChangedException()
                : base(Guidance) { }
        }

        internal static void RequireSameAuthenticationOrigin(string previous, string proposed)
        {
            string origin = GetRemoteOrigin(previous);
            if (origin == null || origin != GetRemoteOrigin(proposed))
                throw new AuthenticationOriginChangedException();
        }

        internal static string GetRemoteApiKey(string baseUrl, bool migrate = true)
        {
            string origin = GetRemoteOrigin(baseUrl);
            return origin == null ? string.Empty : RemoteKeys.Get(origin, migrate);
        }

        internal static void SaveRemoteApiKey(string baseUrl, string apiKey)
        {
            if (!IsRemoteUrlAllowed(baseUrl, out string error))
                throw new InvalidOperationException(error);
            RemoteKeys.Save(GetRemoteOrigin(baseUrl), apiKey);
        }

        internal static void ClearRemoteApiKey(string baseUrl)
        {
            // Local deletion does not send credentials and remains available when HTTP
            // policy was tightened after this origin was configured.
            string origin = GetRemoteOrigin(baseUrl);
            if (origin != null)
                RemoteKeys.Save(origin, string.Empty);
            RemoteKeys.ClearLegacyApiKey();
        }

        internal static bool BindLegacyApiKey(string approvedOrigin)
        {
            string baseUrl = GetRemoteBaseUrl();
            if (!IsRemoteScope() || approvedOrigin == null || approvedOrigin != GetRemoteOrigin(baseUrl) || !HasLegacyApiKey)
                return false;
            if (!IsRemoteUrlAllowed(baseUrl, out string error))
                throw new InvalidOperationException(error);
            return RemoteKeys.BindLegacy(approvedOrigin);
        }

        /// <summary>For logs and status only. Invalid input is never echoed.</summary>
        public static string GetDisplayUrl(string value)
        {
            if (
                !Uri.TryCreate(value, UriKind.Absolute, out var uri)
                || (uri.Scheme != "http" && uri.Scheme != "https" && uri.Scheme != "ws" && uri.Scheme != "wss")
            )
                return "[invalid URL]";
            var builder = new UriBuilder(uri)
            {
                UserName = string.Empty,
                Password = string.Empty,
                Query = string.Empty,
                Fragment = string.Empty,
            };
            return builder.Uri.GetLeftPart(UriPartial.Path);
        }

        public static string RedactUrls(string message)
        {
            if (string.IsNullOrEmpty(message))
                return message;
            try
            {
                return DiagnosticUrl.Replace(message, match =>
                {
                    if (
                        Uri.TryCreate(match.Value, UriKind.Absolute, out var uri)
                        && string.IsNullOrEmpty(uri.UserInfo)
                        && string.IsNullOrEmpty(uri.Query)
                        && string.IsNullOrEmpty(uri.Fragment)
                    )
                        return match.Value;
                    return GetDisplayUrl(match.Value);
                });
            }
            catch (RegexMatchTimeoutException)
            {
                return "[Diagnostic omitted: URL redaction exceeded its time limit.]";
            }
        }

        /// <summary>
        /// Returns the normalized base URL for the currently active HTTP scope.
        /// If the scope is "remote", returns the remote URL; otherwise returns the local URL.
        /// </summary>
        internal static string ConnectionIdentity()
        {
            bool remote = IsRemoteScope();
            var url = remote ? GetRemoteBaseUrl() : GetLocalBaseUrl();
            return UnityEngine.Hash128.Compute((remote ? "remote:" : "local:") + url).ToString();
        }

        public static string GetBaseUrl()
        {
            return IsRemoteScope() ? GetRemoteBaseUrl() : GetLocalBaseUrl();
        }

        /// <summary>
        /// Saves a user-provided URL to the currently active HTTP scope's pref.
        /// </summary>
        public static void SaveBaseUrl(string userValue)
        {
            if (IsRemoteScope())
            {
                SaveRemoteBaseUrl(userValue);
            }
            else
            {
                SaveLocalBaseUrl(userValue);
            }
        }

        /// <summary>
        /// Returns the normalized local HTTP base URL (always reads local pref).
        /// </summary>
        public static string GetLocalBaseUrl()
        {
            string stored = EditorPrefs.GetString(LocalPrefKey, DefaultLocalBaseUrl);
            return NormalizeBaseUrl(stored, DefaultLocalBaseUrl, remoteScope: false);
        }

        /// <summary>
        /// Saves a user-provided URL to the local HTTP pref.
        /// </summary>
        public static void SaveLocalBaseUrl(string userValue)
        {
            string normalized = NormalizeBaseUrl(userValue, DefaultLocalBaseUrl, remoteScope: false);
            bool changed = !string.Equals(EditorPrefs.GetString(LocalPrefKey, DefaultLocalBaseUrl), normalized, StringComparison.Ordinal);
            EditorPrefs.SetString(LocalPrefKey, normalized);
            if (changed)
                EditorConfigurationCache.Instance.InvalidateKey(nameof(EditorConfigurationCache.HttpBaseUrl));
        }

        /// <summary>
        /// Returns the normalized remote HTTP base URL (always reads remote pref).
        /// Returns empty string if no remote URL is configured.
        /// </summary>
        public static string GetRemoteBaseUrl()
        {
            string stored = EditorPrefs.GetString(RemotePrefKey, DefaultRemoteBaseUrl);
            if (string.IsNullOrWhiteSpace(stored))
            {
                return DefaultRemoteBaseUrl;
            }
            return NormalizeBaseUrl(stored, DefaultRemoteBaseUrl, remoteScope: true);
        }

        /// <summary>
        /// Saves a user-provided URL to the remote HTTP pref.
        /// </summary>
        public static void SaveRemoteBaseUrl(string userValue)
        {
            string normalized = string.IsNullOrWhiteSpace(userValue)
                ? DefaultRemoteBaseUrl
                : NormalizeBaseUrl(userValue, DefaultRemoteBaseUrl, remoteScope: true);
            bool changed = !string.Equals(EditorPrefs.GetString(RemotePrefKey, DefaultRemoteBaseUrl), normalized, StringComparison.Ordinal);
            EditorPrefs.SetString(RemotePrefKey, normalized);
            if (changed)
                EditorConfigurationCache.Instance.InvalidateKey(nameof(EditorConfigurationCache.HttpRemoteBaseUrl));
        }

        /// <summary>
        /// Builds the JSON-RPC endpoint for the currently active scope (base + /mcp).
        /// </summary>
        public static string GetMcpRpcUrl()
        {
            return IsRemoteScope() ? GetRemoteMcpRpcUrl() : GetLocalMcpRpcUrl();
        }

        /// <summary>
        /// Builds the local JSON-RPC endpoint (local base + /mcp).
        /// </summary>
        public static string GetLocalMcpRpcUrl()
        {
            return AppendPathSegment(GetLocalBaseUrl(), "mcp");
        }

        /// <summary>
        /// Builds the remote JSON-RPC endpoint (remote base + /mcp).
        /// Returns empty string if no remote URL is configured.
        /// </summary>
        internal static string GetStoredRemoteMcpRpcUrl()
        {
            // Passive classification must not validate an unused remote connection.
            string remoteBase = GetRemoteBaseUrl();
            return string.IsNullOrEmpty(remoteBase) ? string.Empty : AppendPathSegment(remoteBase, "mcp");
        }

        /// <summary>Returns the remote endpoint after validating connection policy.</summary>
        public static string GetRemoteMcpRpcUrl()
        {
            string remoteBase = ValidateRemoteConfigurationUrl();
            return string.IsNullOrEmpty(remoteBase) ? string.Empty : AppendPathSegment(remoteBase, "mcp");
        }

        /// <summary>
        /// Builds the endpoint used when POSTing custom-tool registration payloads.
        /// </summary>
        public static string GetRegisterToolsUrl()
        {
            return AppendPathSegment(GetBaseUrl(), "register-tools");
        }

        /// <summary>
        /// Returns true if the active HTTP transport scope is "remote".
        /// </summary>
        public static bool IsRemoteScope()
        {
            string scope = EditorConfigurationCache.Instance.HttpTransportScope;
            return string.Equals(scope, "remote", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Returns the <see cref="ConfiguredTransport"/> that matches the current server-side
        /// transport selection (Stdio, Http, or HttpRemote).
        /// Centralises the 3-way determination so callers avoid duplicated logic.
        /// </summary>
        public static ConfiguredTransport GetCurrentServerTransport()
        {
            bool useHttp = EditorConfigurationCache.Instance.UseHttpTransport;
            if (!useHttp)
                return ConfiguredTransport.Stdio;
            return IsRemoteScope() ? ConfiguredTransport.HttpRemote : ConfiguredTransport.Http;
        }

        /// <summary>
        /// Returns true when advanced settings allow binding HTTP Local to all interfaces
        /// (e.g. 0.0.0.0 / ::). Disabled by default.
        /// </summary>
        public static bool AllowLanHttpBind()
        {
            return EditorPrefs.GetBool(EditorPrefKeys.AllowLanHttpBind, false);
        }

        /// <summary>
        /// Returns true when advanced settings allow insecure HTTP/WS for remote endpoints.
        /// Disabled by default.
        /// </summary>
        public static bool AllowInsecureRemoteHttp()
        {
            return EditorPrefs.GetBool(EditorPrefKeys.AllowInsecureRemoteHttp, false);
        }

        /// <summary>
        /// Returns true if the host is loopback-only.
        /// </summary>
        public static bool IsLoopbackHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                return false;
            }

            string normalized = host.Trim().Trim('[', ']').ToLowerInvariant();
            if (normalized == "localhost")
            {
                return true;
            }

            if (IPAddress.TryParse(normalized, out IPAddress parsedIp))
            {
                return IPAddress.IsLoopback(parsedIp);
            }

            return false;
        }

        /// <summary>
        /// Returns true if the host is a bind-all-interfaces address.
        /// </summary>
        public static bool IsBindAllInterfacesHost(string host)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                return false;
            }

            string normalized = host.Trim().Trim('[', ']').ToLowerInvariant();
            if (IPAddress.TryParse(normalized, out IPAddress parsedIp))
            {
                return parsedIp.Equals(IPAddress.Any) || parsedIp.Equals(IPAddress.IPv6Any);
            }

            return false;
        }

        /// <summary>
        /// Returns true when the URL host is acceptable for HTTP Local launch.
        /// Loopback is always allowed. Bind-all interfaces requires explicit opt-in.
        /// </summary>
        public static bool IsHttpLocalUrlAllowedForLaunch(string url, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(url))
            {
                error = "HTTP Local requires a loopback URL (localhost/127.0.0.1/::1).";
                return false;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                error = "Invalid HTTP Local URL. Check the configured address.";
                return false;
            }

            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            {
                error = $"Unsupported HTTP Local URL scheme '{uri.Scheme}'. Use http:// or https://.";
                return false;
            }

            string host = uri.Host;
            if (IsLoopbackHost(host))
            {
                return true;
            }

            if (IsBindAllInterfacesHost(host))
            {
                if (AllowLanHttpBind())
                {
                    return true;
                }

                error =
                    "Binding to all interfaces (0.0.0.0/::) is disabled by default. "
                    + "Enable \"Allow LAN Bind (HTTP Local)\" under Advanced > Connection behavior to opt in.";
                return false;
            }

            error = "HTTP Local requires a loopback URL (localhost/127.0.0.1/::1).";
            return false;
        }

        /// <summary>
        /// Returns true when remote URL is allowed by current security policy.
        /// HTTPS is required by default; HTTP needs explicit opt-in.
        /// </summary>
        public static bool IsRemoteUrlAllowed(string remoteBaseUrl, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(remoteBaseUrl))
            {
                error = "HTTP Remote requires a configured URL.";
                return false;
            }

            if (!Uri.TryCreate(remoteBaseUrl, UriKind.Absolute, out var uri))
            {
                error = "Invalid HTTP Remote URL. Check the configured address.";
                return false;
            }

            if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
            {
                error = "HTTP Remote URLs must not contain credentials or fragments.";
                return false;
            }

            if (IsBindAllInterfacesHost(uri.Host))
            {
                // These addresses describe listeners, not credential destinations. The local
                // transport may rewrite them to loopback, which would change a remote key's origin.
                error = "HTTP Remote requires a destination host, not a bind-only address (0.0.0.0 or ::).";
                return false;
            }

            if (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
            {
                if (AllowInsecureRemoteHttp())
                {
                    return true;
                }

                error = "HTTP Remote requires HTTPS by default. Enable \"Allow Insecure Remote HTTP\" under Advanced > Connection behavior to opt in.";
                return false;
            }

            error = $"Unsupported URL scheme '{uri.Scheme}'. Use https:// (or http:// only with explicit insecure opt-in).";
            return false;
        }

        /// <summary>
        /// Returns true when the currently configured remote URL satisfies security policy.
        /// </summary>
        public static bool IsCurrentRemoteUrlAllowed(out string error)
        {
            return IsRemoteUrlAllowed(GetRemoteBaseUrl(), out error);
        }

        private static string ValidateRemoteConfigurationUrl()
        {
            string remoteBase = GetRemoteBaseUrl();
            if (!IsRemoteUrlAllowed(remoteBase, out string error))
                throw new InvalidOperationException(error);
            if (new Uri(remoteBase).Scheme == Uri.UriSchemeHttp)
                McpLog.Warn("Insecure remote HTTP is enabled: client credentials will be sent without TLS.");
            return remoteBase;
        }

        /// <summary>
        /// Human-readable host requirement for HTTP Local based on current security settings.
        /// </summary>
        public static string GetHttpLocalHostRequirementText()
        {
            return AllowLanHttpBind() ? "localhost/127.0.0.1/::1/0.0.0.0/::" : "localhost/127.0.0.1/::1";
        }

        /// <summary>
        /// Normalizes the base URL while preserving its path prefix, query, and fragment.
        /// </summary>
        private static string NormalizeBaseUrl(string value, string defaultUrl, bool remoteScope)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return defaultUrl;
            }

            string trimmed = value.Trim();

            // Ensure scheme exists.
            // For HTTP Remote, default to https:// to avoid accidental plaintext transport.
            // For HTTP Local, default to http:// for zero-friction local setup.
            if (!trimmed.Contains("://"))
            {
                string defaultScheme = remoteScope ? "https" : "http";
                trimmed = $"{defaultScheme}://{trimmed}";
            }

            if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri parsed))
            {
                string path = parsed.AbsolutePath.TrimEnd('/');
                if (path.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase))
                    path = path[..^4];
                var builder = new UriBuilder(parsed) { Path = path };

                // Keep the IPv4 localhost workaround without dropping proxy paths or queries.
                if (!remoteScope && string.Equals(parsed.Host, "localhost", StringComparison.OrdinalIgnoreCase))
                    builder.Host = "127.0.0.1";

                Uri normalized = builder.Uri;
                return normalized.GetLeftPart(UriPartial.Path).TrimEnd('/') + normalized.Query + normalized.Fragment;
            }

            // Preserve invalid input for the caller's existing validation and error reporting.
            trimmed = trimmed.TrimEnd('/');

            // Strip trailing "/mcp" (case-insensitive) if provided.
            if (trimmed.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[..^4];
            }

            return trimmed;
        }

        private static string AppendPathSegment(string baseUrl, string segment)
        {
            if (Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri parsed))
            {
                var builder = new UriBuilder(parsed) { Path = parsed.AbsolutePath.TrimEnd('/') + "/" + segment };
                return builder.Uri.AbsoluteUri;
            }
            return $"{baseUrl.TrimEnd('/')}/{segment}";
        }
    }
}
