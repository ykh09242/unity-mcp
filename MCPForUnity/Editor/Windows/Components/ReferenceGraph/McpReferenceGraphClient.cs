using System;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Windows.Components.ReferenceGraph
{
    internal sealed class McpDiagnosticGraph
    {
        internal readonly Func<string> Identity;
        private string observedIdentity;
        private JObject observation;

        internal McpDiagnosticGraph(Func<string> identity) => Identity = identity;

        internal JObject Capture()
        {
            if (observation != null)
            {
                try
                {
                    if (observedIdentity != Identity())
                        observation = null;
                }
                catch (Exception)
                {
                    observation = null;
                }
            }
            return (JObject)observation?.DeepClone();
        }

        internal void Record(string owner, JObject status)
        {
            if (owner == null || owner != Identity() || status == null)
                return;
            observedIdentity = owner;
            observation = McpDiagnosticBundle.GraphSummary(status);
            observation["observed_at_unix_seconds"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }
    }

    internal static class McpReferenceGraphClient
    {
        internal const string ObserveStatus = "observe_status";

        internal sealed class GraphChangedException : InvalidOperationException
        {
            internal GraphChangedException()
                : base("The graph, Editor scope or destination version changed. Refresh status and reload before retrying.") { }
        }

        internal static HttpEndpointUtility.ConnectionSettings CaptureSettings(string action) =>
            HttpEndpointUtility.CaptureConnectionSettings(HttpEndpointUtility.IsRemoteScope(), migrateCredentials: action != ObserveStatus);

        internal static string Identity() => ConnectionIdentity(CaptureSettings(ObserveStatus));

        private static string ConnectionIdentity(HttpEndpointUtility.ConnectionSettings settings)
        {
            using var sha = SHA256.Create();
            string material =
                settings.BaseUrl
                + "\n"
                + settings.Remote
                + "\n"
                + EditorConfigurationCache.Instance.UseHttpTransport
                + "\n"
                + ReferenceGraphJournal.InstanceId
                + "\n"
                + ProjectIdentityUtility.GetProjectHash()
                + "\n"
                + string.Join("\n", settings.GetAuthHeaders().OrderBy(p => p.Key).Select(p => p.Key + ":" + p.Value));
            return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(material)));
        }

        internal static string DiagnosticIdentity()
        {
            if (!EditorConfigurationCache.Instance.UseHttpTransport)
                return null;
            var client = MCPServiceLocator.ExistingTransportManager?.GetClient(TransportMode.Http);
            var status = ToolSettingsStatus.ForSession(client as IToolSettingsStatusSource, client?.State?.SessionId);
            return status?.RegistrationGeneration == null ? null : Identity() + "/" + status.RegistrationGeneration;
        }

        internal static UnauthorizedAccessException AuthorizationFailure(int statusCode) =>
            new UnauthorizedAccessException(
                statusCode == 401
                    ? "Authentication is required. Check the account or local server connection in Connect."
                    : "This account cannot perform the action or read that source. Check account permissions and the server's external-folder grant."
            );

        internal static Exception RequestFailure(int statusCode)
        {
            if (statusCode == 401 || statusCode == 403)
                return AuthorizationFailure(statusCode);
            if (statusCode == 409)
                return new GraphChangedException();
            string message = "The graph service is unavailable (HTTP " + statusCode + "). Check the server and Editor connection, then refresh.";
            if (statusCode == 408 || statusCode == 429 || statusCode == 500 || statusCode == 502 || statusCode == 503 || statusCode == 504)
                return new HttpRequestException(message);
            return new InvalidOperationException(
                statusCode == 400 ? "Check the graph request and destination version. External sources require explicit read-access approval." : message
            );
        }

        internal static async Task<JObject> Send(string action, JObject options, CancellationToken cancellation)
        {
            if (!EditorConfigurationCache.Instance.UseHttpTransport)
                throw new InvalidOperationException("Use an HTTP connection in Connect to open the server-owned graph panel.");
            string endpoint = HttpEndpointUtility.GetBaseUrl();
            bool remote = HttpEndpointUtility.IsRemoteScope();
            string error;
            bool allowed = remote
                ? HttpEndpointUtility.IsRemoteUrlAllowed(endpoint, out error)
                : HttpEndpointUtility.IsHttpLocalUrlAllowedForLaunch(endpoint, out error);
            if (!allowed)
                throw new InvalidOperationException("The configured server endpoint is not allowed. Check Connect settings.");
            var uri = new Uri(endpoint.TrimEnd('/') + "/api/reference-graph");
            if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
                throw new InvalidOperationException("The graph endpoint must not contain credentials, query parameters or fragments.");
            var settings = CaptureSettings(action);
            string identity = ConnectionIdentity(settings);
            var body = new JObject
            {
                ["action"] = action,
                ["options"] = options,
                ["instance"] = ProjectIdentityUtility.GetProjectHash(),
                ["editor_id"] = ReferenceGraphJournal.InstanceId,
                ["project_id"] = ProjectIdentityUtility.GetProjectHash(),
            };
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = remote };
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            using var request = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json"),
            };
            foreach (var header in settings.GetAuthHeaders())
                request.Headers.Add(header.Key, header.Value);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellation);
            return await ReadResponse(response, identity, Identity, cancellation);
        }

        // Preserve only the server handle when a buffered reply outlives its view.
        // The section knows whether this call actually created the handle.
        internal sealed class DetachedReply : OperationCanceledException
        {
            internal readonly string Owner;
            internal readonly string Scope;
            internal readonly string QueryId;

            internal DetachedReply(string owner, JObject result)
            {
                Owner = owner;
                if (result?.Value<bool?>("success") == true && result["data"] is JObject data)
                {
                    Scope = data.Value<string>("scope");
                    QueryId = data.Value<string>("query_id");
                }
            }
        }

        internal static async Task<JObject> ReadResponse(
            HttpResponseMessage response,
            string owner,
            Func<string> currentIdentity,
            CancellationToken cancellation
        )
        {
            if (!response.IsSuccessStatusCode && (cancellation.IsCancellationRequested || currentIdentity() != owner))
                throw new OperationCanceledException();
            if (!response.IsSuccessStatusCode)
                throw RequestFailure((int)response.StatusCode);
            JObject result = JObject.Parse(await response.Content.ReadAsStringAsync());
            if (cancellation.IsCancellationRequested || currentIdentity() != owner)
                throw new DetachedReply(owner, result);
            if (result.Value<bool?>("success") != true)
                throw new InvalidOperationException("The reference graph is unavailable. Check the server connection and retry.");
            return (JObject)result["data"];
        }
    }
}
