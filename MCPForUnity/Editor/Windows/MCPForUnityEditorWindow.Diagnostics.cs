using System;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Windows.Components.ReferenceGraph;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace MCPForUnity.Editor.Windows
{
    public partial class MCPForUnityEditorWindow
    {
        private readonly McpDiagnosticGraph diagnosticGraph = new(McpReferenceGraphClient.DiagnosticIdentity);

        private void ShowDiagnostics()
        {
            var owner = new WeakReference<MCPForUnityEditorWindow>(this);
            McpDiagnosticWindow.Open(
                categories => owner.TryGetTarget(out var window) && window != null ? window.CaptureDiagnosticInput(categories) : null,
                action => owner.TryGetTarget(out var window) && window != null && window.guiCreated && window.OpenDiagnosticObservation(action),
                () => owner.TryGetTarget(out var window) && window != null && window.guiCreated ? window.diagnosticGraph.Identity() : null,
                () => (MCPServiceLocator.ToolDiscovery as ToolDiscoveryService)?.DiagnosticEnablement("manage_reference_graph"),
                (identity, observeOnly, token) =>
                    owner.TryGetTarget(out var window) && window != null && window.guiCreated
                        ? window.CollectDiagnosticGraph(identity, observeOnly, token)
                        : Task.FromResult(false)
            );
        }

        private async Task<bool> CollectDiagnosticGraph(string identity, bool observeOnly, CancellationToken token)
        {
            var response = await McpReferenceGraphClient.Send(observeOnly ? McpReferenceGraphClient.ObserveStatus : "status", new JObject(), token);
            token.ThrowIfCancellationRequested();
            if (this == null || !guiCreated || identity != diagnosticGraph.Identity() || response?["graph_status"] is not JObject graph)
                return false;
            diagnosticGraph.Record(identity, graph);
            return true;
        }

        private bool OpenDiagnosticObservation(string action)
        {
            switch (action)
            {
                case McpDiagnosticBundle.SelectActivityJob:
                    SwitchPanel(ActivePanel.Activity);
                    break;
                case McpDiagnosticBundle.OpenTools:
                    SwitchPanel(ActivePanel.Tools);
                    break;
                case McpDiagnosticBundle.OpenResources:
                    SwitchPanel(ActivePanel.Resources);
                    break;
                default:
                    return false;
            }
            Focus();
            return true;
        }

        private JObject CaptureDiagnosticInput(int categories)
        {
            if (this == null || !guiCreated)
                return null;
            var input = new JObject();
            if ((categories & McpDiagnosticBundle.Versions) != 0)
                input["versions"] = new JObject { ["unity"] = Application.unityVersion, ["package"] = AssetPathUtility.GetPackageVersion() };
            if ((categories & McpDiagnosticBundle.Connection) != 0)
            {
                var configuration = EditorConfigurationCache.Instance;
                var mode = configuration.UseHttpTransport ? TransportMode.Http : TransportMode.Stdio;
                var client = MCPServiceLocator.ExistingTransportManager?.GetClient(mode);
                var state = client?.State;
                var check = connectionSection?.LastCheck(state);
                string scope = mode == TransportMode.Http ? configuration.HttpTransportScope : "unspecified";
                input["connection"] = new JObject
                {
                    ["selected_transport"] = configuration.UseHttpTransport ? "http" : "stdio",
                    ["selected_scope"] = string.IsNullOrEmpty(scope) ? "unspecified" : scope,
                    ["existing_client_connected"] = state?.IsConnected,
                    ["last_check"] = check.HasValue
                        ? new JObject
                        {
                            ["status"] = check.Value.status,
                            ["age_seconds"] = check.Value.ageSeconds,
                            ["current_session"] = check.Value.current,
                        }
                        : null,
                };
            }
            if ((categories & McpDiagnosticBundle.Capabilities) != 0)
            {
                var client = EditorConfigurationCache.Instance.UseHttpTransport
                    ? MCPServiceLocator.ExistingTransportManager?.GetClient(TransportMode.Http)
                    : null;
                var status = ToolSettingsStatus.ForSession(client as IToolSettingsStatusSource, client?.State?.SessionId);
                var tools =
                    status?.KnownTools != null
                        ? new JObject { ["known"] = status.KnownTools, ["enabled"] = status.LocallyEnabledTools }
                        : (MCPServiceLocator.ToolDiscovery as ToolDiscoveryService)?.CaptureDiagnosticCounts()
                            ?? (toolsLoaded ? toolsSection?.CaptureDiagnosticState() : null);
                input["capabilities"] = new JObject
                {
                    ["tools"] = tools,
                    ["tool_application"] =
                        status == null
                            ? null
                            : new JObject
                            {
                                ["stage"] = status.Stage,
                                ["desired_revision"] = status.DesiredRevision,
                                ["confirmed_revision"] = status.ConfirmedRevision,
                                ["server_catalog_revision"] = status.ServerCatalogRevision,
                            },
                    ["resources"] = (MCPServiceLocator.ResourceDiscovery as ResourceDiscoveryService)?.CaptureDiagnosticCounts()
                        ?? (resourcesLoaded ? resourcesSection?.CaptureDiagnosticState() : null),
                };
            }
            if ((categories & McpDiagnosticBundle.Graph) != 0)
            {
                input["graph"] = diagnosticGraph.Capture();
                input["graph_transport"] = EditorConfigurationCache.Instance.UseHttpTransport ? "http" : "stdio";
            }
            if ((categories & McpDiagnosticBundle.Operation) != 0)
            {
                input["operation"] = activitySection?.CaptureDiagnosticSelection();
                input["operation_selected"] = activitySection?.HasDiagnosticSelection == true;
            }
            return input;
        }
    }
}
