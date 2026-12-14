using System;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Tools.Addressables
{
    [McpForUnityTool("manage_addressables", Group = "core")]
    public static class ManageAddressables
    {
        public static object HandleCommand(JObject request) => Dispatch(request, false, CancellationToken.None).GetAwaiter().GetResult();

        public static Task<object> HandleCommand(JObject request, CancellationToken cancellation) => Dispatch(request, true, cancellation);

        private static async Task<object> Dispatch(JObject request, bool background, CancellationToken cancellation)
        {
            try
            {
                cancellation.ThrowIfCancellationRequested();
                if (request == null)
                    return new ErrorResponse("invalid_addressables_request");
                string action = AddressablesState.Text(request["action"], "action", 32).ToLowerInvariant();
                request = (JObject)request.DeepClone();
                request["action"] = action;
                if (action == "capabilities")
                    return AddressablesCapabilities.Report(request);
                if (AddressablePrefabWorkflow.IsAction(action))
                    return AddressablePrefabWorkflow.Handle(request, action);
                AddressablesState.Validate(request, action);
                if (AddressablesSnapshots.IsAction(action))
                    return await AddressablesSnapshots.HandleAsync(request, action, background, cancellation).ConfigureAwait(false);
                if (action == "analyze_layout")
                    return AddressablesLayout.Read(request);
                AddressablesState state = AddressablesState.Capture(request);
                if (AddressablesRegistration.IsAction(action))
                    return AddressablesRegistration.Handle(state, request);
                if (action == "inspect")
                    return state.Page(request, state.Rows(request));
                if (action == "preflight")
                    return state.Page(request, AddressablesPreflight.Read(state));
                if (action == "set_address" || action == "move_entry" || action == "set_profile_value")
                    return AddressablesEdit.Apply(state, request);
                return new ErrorResponse("invalid_addressables_action");
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (AddressablesException ex)
            {
                return new ErrorResponse(ex.Code, new { message = ex.Message });
            }
            catch (Exception)
            {
                return new ErrorResponse(
                    "addressables_operation_failed",
                    new { message = "Optional Addressables operation failed; no content build or retry was started." }
                );
            }
        }
    }
}
