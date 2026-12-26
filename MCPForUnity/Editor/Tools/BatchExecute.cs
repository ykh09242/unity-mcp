using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Transport;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace MCPForUnity.Editor.Tools
{
    internal readonly struct BatchActionValidation
    {
        internal string Status { get; }
        internal string Reason { get; }

        private BatchActionValidation(string status, string reason)
        {
            Status = status;
            Reason = reason;
        }

        internal static BatchActionValidation Valid => new BatchActionValidation("valid", "ok");
        internal static BatchActionValidation Unavailable => new BatchActionValidation("incomplete", "action_validation_unavailable");

        internal static BatchActionValidation Rejected(string reason) => new BatchActionValidation("rejected", reason);
    }

    /// <summary>
    /// Executes multiple MCP commands within a single Unity-side handler. Commands are executed sequentially
    /// on the main thread to preserve determinism and Unity API safety.
    /// </summary>
    [McpForUnityTool("batch_execute", AutoRegister = false, RequiresExplicitConsent = true)]
    public static class BatchExecute
    {
        /// <summary>Default limit when no EditorPrefs override is set.</summary>
        internal const int DefaultMaxCommandsPerBatch = 100;

        /// <summary>Hard ceiling to prevent extreme editor freezes regardless of user setting.</summary>
        internal const int AbsoluteMaxCommandsPerBatch = 1000;

        /// <summary>
        /// Returns the user-configured max commands per batch, clamped between 1 and <see cref="AbsoluteMaxCommandsPerBatch"/>.
        /// </summary>
        internal static int GetMaxCommandsPerBatch()
        {
            int configured = EditorPrefs.GetInt(EditorPrefKeys.BatchExecuteMaxCommands, DefaultMaxCommandsPerBatch);
            return Math.Clamp(configured, 1, AbsoluteMaxCommandsPerBatch);
        }

        public static Task<object> HandleCommand(JObject @params) => HandleCommand(@params, CancellationToken.None);

        private static bool IsBatchName(string name) =>
            string.Equals(name, "batch_execute", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "batch_validate", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "batch_apply_preview", StringComparison.OrdinalIgnoreCase);

        private static string EchoTool(string name) =>
            name == null || name.Length <= 128 ? name : name.Substring(0, char.IsHighSurrogate(name[127]) ? 127 : 128);

        private static JArray NewOutcomes(JArray commands, string state, string reason)
        {
            var rows = new JArray();
            for (int index = 0; index < commands.Count; index++)
            {
                string tool = (commands[index] as JObject)?["tool"]?.Type == JTokenType.String ? commands[index]["tool"].Value<string>() : null;
                rows.Add(
                    new JObject
                    {
                        ["index"] = index,
                        ["tool"] = EchoTool(tool),
                        ["toolTruncated"] = tool?.Length > 128,
                        ["state"] = state,
                        ["reason"] = reason,
                    }
                );
            }
            return rows;
        }

        private static void SetOutcome(JArray outcomes, int index, string state, string reason)
        {
            outcomes[index]["state"] = state;
            outcomes[index]["reason"] = reason;
        }

        private static bool RejectRevokedBatch(JArray outcomes, int index)
        {
            if (MCPServiceLocator.ToolDiscovery.IsToolEnabled("batch_execute"))
                return false;
            for (int remaining = index; remaining < outcomes.Count; remaining++)
                SetOutcome(outcomes, remaining, "not_run", "batch_disabled");
            return true;
        }

        private static bool IsTargetPreview(JObject parameters) =>
            parameters?["previewScope"]?.Type == JTokenType.String && parameters.Value<string>("previewScope") == "targets";

        private static JObject ValidationData(JArray items, bool complete, bool valid, string scope = "action_names") =>
            new JObject
            {
                ["contractVersion"] = 1,
                ["validateOnly"] = true,
                ["scope"] = scope,
                ["complete"] = complete,
                ["valid"] = valid,
                ["items"] = items,
            };

        private static object InvalidBatch(
            string message,
            JArray commands,
            object legacyData = null,
            string previewScope = null,
            string notRunReason = "invalid_batch"
        )
        {
            if (commands == null || commands.Count > AbsoluteMaxCommandsPerBatch)
                return new ErrorResponse(message, legacyData);
            var data = legacyData == null ? new JObject() : JObject.FromObject(legacyData);
            data["outcomes"] = NewOutcomes(commands, "not_run", notRunReason);
            data["requestedCount"] = commands.Count;
            data["attemptedCount"] = 0;
            data["notRunCount"] = commands.Count;
            data["executionStatus"] = "not_started";
            data["rollbackPerformed"] = false;
            if (previewScope != null)
            {
                var items = NewOutcomes(commands, "not_run", "invalid_batch");
                foreach (JObject row in items)
                {
                    row.Remove("state");
                    row["status"] = "rejected";
                }
                data["validation"] = ValidationData(items, true, false, previewScope);
            }
            return new ErrorResponse(message, data);
        }

        private static object ReadEnvelope(
            JObject @params,
            string previewScope,
            out JArray commandsToken,
            out bool failFast,
            out bool parallelRequested,
            out int? maxParallel
        )
        {
            commandsToken = null;
            failFast = false;
            parallelRequested = false;
            maxParallel = null;
            if (@params == null)
            {
                return InvalidBatch("'commands' payload is required.", commandsToken, previewScope: previewScope);
            }

            commandsToken = @params["commands"] as JArray;
            if (commandsToken == null || commandsToken.Count == 0)
            {
                return InvalidBatch("Provide at least one command entry in 'commands'.", commandsToken, previewScope: previewScope);
            }

            int maxCommands = GetMaxCommandsPerBatch();
            if (commandsToken.Count > maxCommands)
            {
                return InvalidBatch(
                    $"A maximum of {maxCommands} commands are allowed per batch (configurable in MCP Tools window, hard max {AbsoluteMaxCommandsPerBatch}).",
                    commandsToken,
                    previewScope: previewScope
                );
            }

            failFast = @params.ReadScalar<bool?>("failFast") ?? false;
            parallelRequested = @params.ReadScalar<bool?>("parallel") ?? false;
            maxParallel = @params.ReadScalar<int?>("maxParallelism");

            // Validate every command's envelope before dispatching any command. Operational
            // failures from otherwise valid commands retain the best-effort behavior below.
            var validationFailures = new List<object>();
            foreach (var token in commandsToken)
            {
                string toolName = null;
                string error = null;
                if (token is not JObject entry)
                    error = "Command entries must be JSON objects.";
                else
                {
                    var toolToken = entry["tool"];
                    if (toolToken?.Type == JTokenType.String)
                        toolName = toolToken.Value<string>();
                    if (string.IsNullOrWhiteSpace(toolName))
                        error = "Each command must include a non-empty string 'tool' field.";
                    else if (IsBatchName(toolName))
                        return InvalidBatch("Nested batch_execute commands are not allowed.", commandsToken, previewScope: previewScope);
                    else if (HasMemberRouting(entry))
                        error = "Set unity_instance on the outer batch only.";
                    else if (UnsupportedEntryKey(entry) is string key)
                        error = $"Unsupported command key '{key}'. Supported keys: 'tool', 'params'.";
                    else if (entry["params"] is JToken parameters && parameters.Type != JTokenType.Null && parameters is not JObject)
                        error = "Command 'params' must be a JSON object or null when provided.";
                    else if (entry["params"] is JObject inputs && UnsupportedMember(toolName, inputs) is string reason)
                        error = reason;
                    else if (
                        string.Equals(toolName, "manage_addressables", StringComparison.OrdinalIgnoreCase)
                        && entry["params"] is JObject member
                        && member["action"]?.Type == JTokenType.String
                    )
                    {
                        string memberAction = ((string)member["action"]).ToLowerInvariant();
                        if (Addressables.AddressablePrefabWorkflow.IsAction(memberAction))
                            error = "Each prefab workflow step requires its own receipt and project binding.";
                        else if (Addressables.AddressablesSnapshots.IsAction(memberAction))
                            error = "Addressables snapshots require individual owner-scoped requests.";
                    }
                }
                if (error != null)
                    validationFailures.Add(
                        new
                        {
                            tool = toolName,
                            callSucceeded = false,
                            error,
                        }
                    );
            }
            if (validationFailures.Count > 0)
                return InvalidBatch(
                    "One or more commands failed validation.",
                    commandsToken,
                    new
                    {
                        results = validationFailures,
                        callSuccessCount = 0,
                        callFailureCount = validationFailures.Count,
                        parallelRequested,
                        parallelApplied = false,
                        maxParallelism = maxParallel,
                    },
                    previewScope
                );

            return null;
        }

        // Internal registry alias only: no new tool metadata, default or public duplicate.
        public static async Task<object> ValidateCommandAsync(JObject @params, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsTargetPreview(@params))
                return ValidateCommand(@params);
            object rejected = ReadEnvelope(@params, "targets", out var commands, out _, out _, out _);
            if (rejected != null)
                return rejected;
            CommandRegistry.Initialize();
            return await BatchTargetPreview.PrepareAsync(commands, cancellationToken);
        }

        public static object ValidateCommand(JObject @params)
        {
            bool targets = IsTargetPreview(@params);
            object rejected = ReadEnvelope(@params, targets ? "targets" : "action_names", out var commands, out _, out _, out _);
            if (rejected != null)
                return rejected;
            if (targets)
            {
                CommandRegistry.Initialize();
                return BatchTargetPreview.Prepare(commands);
            }
            var items = new JArray();
            bool complete = true,
                valid = true;
            bool batchEnabled = MCPServiceLocator.ToolDiscovery.IsToolEnabled("batch_execute");
            CommandRegistry.Initialize();
            for (int index = 0; index < commands.Count; index++)
            {
                var command = (JObject)commands[index];
                string name = command.Value<string>("tool");
                BatchActionValidation result;
                if (!batchEnabled)
                    result = BatchActionValidation.Rejected("batch_disabled");
                else if (!CommandRegistry.HasHandler(name))
                    result = BatchActionValidation.Rejected("unknown_command");
                else if (MCPServiceLocator.ResourceDiscovery.GetResourceMetadata(name) != null && !MCPServiceLocator.ResourceDiscovery.IsResourceEnabled(name))
                    result = BatchActionValidation.Rejected("resource_disabled");
                else if (MCPServiceLocator.ToolDiscovery.GetToolMetadata(name) != null && !MCPServiceLocator.ToolDiscovery.IsToolEnabled(name))
                    result = BatchActionValidation.Rejected("tool_disabled");
                else
                {
                    try
                    {
                        result = CommandRegistry.ValidateBatchAction(name, NormalizeParameterKeys(command["params"] as JObject ?? new JObject(), name));
                    }
                    catch (Exception)
                    {
                        result = BatchActionValidation.Rejected("invalid_action");
                    }
                }
                complete &= result.Status != "incomplete";
                valid &= result.Status == "valid";
                items.Add(
                    new JObject
                    {
                        ["index"] = index,
                        ["tool"] = EchoTool(name),
                        ["toolTruncated"] = name.Length > 128,
                        ["status"] = result.Status,
                        ["reason"] = result.Reason,
                    }
                );
            }
            var data = new
            {
                validation = ValidationData(items, complete, valid),
                outcomes = NewOutcomes(commands, "not_run", "validation_only"),
                requestedCount = commands.Count,
                attemptedCount = 0,
                notRunCount = commands.Count,
                executionStatus = "not_started",
                rollbackPerformed = false,
            };
            return valid ? new SuccessResponse("Batch action validation completed.", data) : new ErrorResponse("Batch action validation did not pass.", data);
        }

        public static Task<object> ApplyPreviewCommand(JObject @params, CancellationToken cancellationToken, ICommandProgress progress)
        {
            if (@params?["preview"] is not JObject)
                return Task.FromResult<object>(new ErrorResponse("A target preview guard is required; no execution fallback is allowed."));
            return HandleCommand(@params, cancellationToken, progress);
        }

        public static Task<object> HandleCommand(JObject @params, CancellationToken cancellationToken) => HandleCommand(@params, cancellationToken, null);

        public static Task<object> HandleCommand(JObject @params, CancellationToken cancellationToken, ICommandProgress progress) =>
            ExecuteBatchAsync(@params, cancellationToken, progress, LargeResultWriter.MaxResultBytes);

        internal static async Task<object> ExecuteBatchAsync(
            JObject @params,
            CancellationToken cancellationToken,
            ICommandProgress progress,
            int frozenByteLimit
        )
        {
            cancellationToken.ThrowIfCancellationRequested();
            var parentLease = NativeCommandArbitrator.TakeCompositionLease();
            var guard = TransportCommandDispatcher.CurrentGuard;
            object rejected = ReadEnvelope(@params, null, out var commandsToken, out bool failFast, out bool parallelRequested, out int? maxParallel);
            if (rejected != null)
                return rejected;
            JObject preview = @params["preview"] as JObject;
            using var verification = preview == null ? null : await BatchTargetPreview.VerifyAsync(commandsToken, preview, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (@params["preview"] != null && (verification == null || !verification.IsCurrent(commandsToken)))
            {
                string blocker = BatchTargetPreview.BlockerReason();
                return InvalidBatch(
                    blocker == null
                        ? "The target preview is stale, invalid or unavailable. Preview again before applying."
                        : "Native work blocked target preview verification.",
                    commandsToken,
                    new { reason = blocker ?? "stale_or_invalid_preview" },
                    notRunReason: blocker ?? "invalid_batch"
                );
            }
            if (parallelRequested)
            {
                McpLog.Warn("batch_execute parallel mode requested, but commands will run sequentially on the main thread for safety.");
            }

            var outcomes = NewOutcomes(commandsToken, "not_run", "fail_fast");
            var commandResults = new List<object>(commandsToken.Count);
            BoundedResponseJson.FrozenBatchBudget frozenBudget = null;
            bool resultLimit = false;
            int nativeNotStartedCount = 0;
            int invocationSuccessCount = 0;
            int invocationFailureCount = 0;
            bool anyCommandFailed = false;

            // Only measure rows whose producer has finished reading application data.
            // Keep the settled outcome even when its payload has to be omitted.
            bool AppendSettled(int index, string toolName, bool succeeded, object row, bool frozen = true)
            {
                if (!frozen || (frozenBudget ??= new BoundedResponseJson.FrozenBatchBudget(frozenByteLimit, outcomes)).TryInclude(row))
                {
                    commandResults.Add(row);
                    return true;
                }
                resultLimit = true;
                SetOutcome(outcomes, index, succeeded ? "succeeded" : "failed", "result_limit");
                commandResults.Add(
                    new
                    {
                        tool = EchoTool(toolName),
                        toolTruncated = toolName?.Length > 128,
                        callSucceeded = succeeded,
                        resultOmitted = true,
                        reason = "result_limit",
                    }
                );
                for (int remaining = index + 1; remaining < outcomes.Count; remaining++)
                    SetOutcome(outcomes, remaining, "not_run", "result_limit");
                return false;
            }

            long sliceStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            long sliceTicks = Math.Max(1, System.Diagnostics.Stopwatch.Frequency / 250); // Four milliseconds, between settled children only.
            var dispatchHashBudget = preview == null ? null : BatchTargetPreview.SynchronousHashBudget.ForEditor();
            int inputIndex = 0;
            foreach (var token in commandsToken)
            {
                int index = inputIndex++;
                cancellationToken.ThrowIfCancellationRequested();
                if (index > 0 && System.Diagnostics.Stopwatch.GetTimestamp() - sliceStarted >= sliceTicks)
                {
                    await Task.Yield();
                    cancellationToken.ThrowIfCancellationRequested();
                    sliceStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                }
                guard?.ThrowIfInterrupted();
                if (RejectRevokedBatch(outcomes, index))
                {
                    anyCommandFailed = true;
                    break;
                }
                int completedBefore = commandResults.Count;
                try
                {
                    var commandObj = (JObject)token;
                    string toolName = commandObj.Value<string>("tool");

                    using var targetObservation =
                        preview == null ? null : await BatchTargetPreview.MatchAsync(commandObj, preview, index, dispatchHashBudget, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (
                        preview != null
                        && (targetObservation == null || !targetObservation.IsCurrent(commandObj) || (index == 0 && !verification.IsCurrent(commandsToken)))
                    )
                    {
                        string reason = BatchTargetPreview.BlockerReason() ?? "stale_preview";
                        for (int remaining = index; remaining < commandsToken.Count; remaining++)
                            SetOutcome(outcomes, remaining, "not_run", reason);
                        anyCommandFailed = true;
                        break;
                    }
                    // CommandRegistry dispatches resources as well as tools. Apply both policies.
                    var resourceMeta = MCPServiceLocator.ResourceDiscovery.GetResourceMetadata(toolName);
                    if (resourceMeta != null && !MCPServiceLocator.ResourceDiscovery.IsResourceEnabled(toolName))
                    {
                        SetOutcome(outcomes, index, "failed", "resource_disabled");
                        invocationFailureCount++;
                        anyCommandFailed = true;
                        var refusal = new ErrorResponse($"Resource '{toolName}' is disabled in the Unity Editor.");
                        if (
                            !AppendSettled(
                                index,
                                toolName,
                                false,
                                new
                                {
                                    tool = toolName,
                                    callSucceeded = false,
                                    result = refusal,
                                }
                            ) || failFast
                        )
                            break;
                        continue;
                    }

                    // Block disabled tools (mirrors TransportCommandDispatcher check)
                    var toolMeta = MCPServiceLocator.ToolDiscovery.GetToolMetadata(toolName);
                    if (toolMeta != null && !MCPServiceLocator.ToolDiscovery.IsToolEnabled(toolName))
                    {
                        SetOutcome(outcomes, index, "failed", "tool_disabled");
                        invocationFailureCount++;
                        anyCommandFailed = true;
                        var refusal = new ErrorResponse($"Tool '{toolName}' is disabled in the Unity Editor.");
                        if (
                            !AppendSettled(
                                index,
                                toolName,
                                false,
                                new
                                {
                                    tool = toolName,
                                    callSucceeded = false,
                                    result = refusal,
                                }
                            ) || failFast
                        )
                            break;
                        continue;
                    }

                    try
                    {
                        var rawParams = commandObj["params"] as JObject ?? new JObject();
                        var commandParams = NormalizeParameterKeys(rawParams, toolName);
                        // Preview verification and target hashing can yield even before child zero.
                        // Check parent consent after all preparation, with no Editor yield before dispatch.
                        if (RejectRevokedBatch(outcomes, index))
                        {
                            anyCommandFailed = true;
                            break;
                        }
                        // The caller owns leases through every await, including the first child's
                        // rehash. Release just before dispatch so Windows moves can proceed;
                        // there is no Editor yield between release and handler invocation.
                        targetObservation?.Dispose();
                        verification?.Dispose();
                        guard?.ThrowIfInterrupted();
                        var result = await CommandRegistry.InvokeCommandAsync(toolName, commandParams, cancellationToken, parentLease).ConfigureAwait(true);
                        // A settled publication cannot be replaced by a generic cancellation.
                        bool publishedCancellation =
                            cancellationToken.IsCancellationRequested
                            && result switch
                            {
                                ErrorResponse error => error.Code == "model_import_canceled_after_publication",
                                JObject receipt => (string)receipt["code"] == "model_import_canceled_after_publication",
                                _ => false,
                            };
                        if (!publishedCancellation)
                            cancellationToken.ThrowIfCancellationRequested();
                        bool callSucceeded = DetermineCallSucceeded(result);
                        SetOutcome(outcomes, index, callSucceeded ? "succeeded" : "failed", callSucceeded ? "ok" : "handler_failed");
                        if (callSucceeded)
                        {
                            invocationSuccessCount++;
                        }
                        else
                        {
                            invocationFailureCount++;
                            anyCommandFailed = true;
                        }

                        var row = new
                        {
                            tool = toolName,
                            callSucceeded,
                            result,
                        };
                        bool frozen = result switch
                        {
                            SuccessResponse success => success.HasFrozenData || success.Data is null or string,
                            ErrorResponse errorResult => errorResult.HasFrozenData || errorResult.Data is null or string,
                            null or string => true,
                            _ => false,
                        };
                        if (!AppendSettled(index, toolName, callSucceeded, row, frozen && !publishedCancellation))
                            break;

                        if (publishedCancellation)
                        {
                            for (int remaining = index + 1; remaining < outcomes.Count; remaining++)
                                SetOutcome(outcomes, remaining, "not_run", "canceled");
                            break;
                        }
                        if (!callSucceeded && failFast)
                        {
                            break;
                        }
                    }
                    catch (NativeCommandBlockedException ex)
                    {
                        for (int remaining = index; remaining < outcomes.Count; remaining++)
                            SetOutcome(outcomes, remaining, "not_run", ex.Reason);
                        nativeNotStartedCount++;
                        anyCommandFailed = true;
                        commandResults.Add(
                            new
                            {
                                tool = toolName,
                                callSucceeded = false,
                                result = new ErrorResponse(ex.Message),
                                notExecuted = true,
                            }
                        );
                        // Earlier children may have committed changes. Never replay this wrapper.
                        break;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || guard?.Interrupted == true)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        SetOutcome(outcomes, index, "failed", "handler_exception");
                        invocationFailureCount++;
                        anyCommandFailed = true;
                        if (
                            !AppendSettled(
                                index,
                                toolName,
                                false,
                                new
                                {
                                    tool = toolName,
                                    callSucceeded = false,
                                    error = ex.Message,
                                }
                            )
                        )
                            break;
                        if (failFast)
                        {
                            break;
                        }
                    }
                }
                finally
                {
                    if (commandResults.Count > completedBefore)
                    {
                        try
                        {
                            progress?.Report(commandResults.Count, commandsToken.Count, CommandProgressStage.BatchItems);
                        }
                        catch (Exception) { /* An optional observer must not alter the settled batch outcome. */ }
                    }
                }
            }

            bool overallSuccess = !anyCommandFailed;
            var data = new
            {
                results = commandResults,
                outcomes,
                requestedCount = commandsToken.Count,
                attemptedCount = commandResults.Count - nativeNotStartedCount,
                notRunCount = commandsToken.Count - commandResults.Count + nativeNotStartedCount,
                executionStatus = commandResults.Count == nativeNotStartedCount ? "not_started"
                : nativeNotStartedCount == 0 && commandResults.Count == commandsToken.Count ? "completed"
                : "partial",
                rollbackPerformed = false,
                callSuccessCount = invocationSuccessCount,
                callFailureCount = invocationFailureCount,
                parallelRequested,
                parallelApplied = false,
                maxParallelism = maxParallel,
            };

            if (resultLimit)
                return new ErrorResponse("batch_result_limit", data);
            return overallSuccess ? new SuccessResponse("Batch execution completed.", data) : new ErrorResponse("One or more commands failed.", data);
        }

        private static bool DetermineCallSucceeded(object result)
        {
            if (result == null)
            {
                return true;
            }

            if (result is IMcpResponse response)
            {
                return response.Success;
            }

            if (result is JObject obj)
            {
                var successToken = obj["success"];
                if (successToken != null && successToken.Type == JTokenType.Boolean)
                {
                    return successToken.Value<bool>();
                }
            }

            if (result is IDictionary dictionary && dictionary.Contains("success") && dictionary["success"] is bool success)
            {
                return success;
            }

            // Built-in handlers also return anonymous objects. Inspect only their
            // explicit boolean status; serializing the full result can be expensive.
            var status = result.GetType().GetProperty("success", BindingFlags.Public | BindingFlags.Instance);
            if (status?.PropertyType == typeof(bool) && status.GetMethod?.IsPublic == true && status.GetIndexParameters().Length == 0)
                return (bool)status.GetValue(result);

            return true;
        }

        private static bool HasMemberRouting(JObject member)
        {
            foreach (var field in member.Properties())
                if (string.Equals(field.Name.Replace("_", ""), "unityInstance", StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        private static string UnsupportedEntryKey(JObject entry)
        {
            foreach (var field in entry.Properties())
                if (field.Name != "tool" && field.Name != "params")
                    return field.Name;
            return null;
        }

        private static string UnsupportedMember(string tool, JObject parameters)
        {
            if (HasMemberRouting(parameters))
                return "Set unity_instance on the outer batch only.";
            string name = tool.ToLowerInvariant();
            string source = Capabilities.ToolCapabilityCatalog.GetSource(name) ?? name;
            string action = parameters["action"]?.ToString().Trim().ToLowerInvariant();
            if (source is "manage_gameobject" or "manage_prefabs" or "manage_graphics")
            {
                try
                {
                    // Check the same keys dispatch will read, without changing the signed commands.
                    JObject normalized = NormalizeParameterKeys(parameters, name);
                    if (source == "manage_prefabs")
                        Prefabs.ManagePrefabs.NormalizeModificationAliases(normalized);
                    else if (source == "manage_gameobject")
                        GameObjects.ManageGameObjectCommon.ValidateComponentAdditions(normalized);
                }
                catch (ArgumentException error)
                {
                    return error.Message;
                }
            }
            if (source == "manage_audio" && ManageAudio.HasConflictingSearch(parameters))
                return "Provide one unambiguous search_method.";
            if (source == "manage_vfx")
            {
                try
                {
                    Vfx.ManageVFX.NormalizeParams(NormalizeParameterKeys(parameters, name));
                }
                catch (Exception ex) when (ex is ArgumentException || ex is Newtonsoft.Json.JsonException)
                {
                    return ex.Message;
                }
            }
            if (source == "manage_build")
                return ManageBuild.GuardError(parameters, action);
            if (source == "manage_packages" && action == "status")
                return ToolParams.StatusJobIdError(parameters);
            bool token = parameters["preview_token"] != null || parameters["previewToken"] != null;
            if (source == "manage_gameobject" && action != "placement" && (token || parameters["preview"] != null))
                return "preview and preview_token require placement.";
            if (source == "manage_ui" && (token || (action != "patch_source" && parameters["preview"] != null)))
                return "Only patch_source accepts preview. UI does not accept preview_token.";
            if (
                source == "manage_physics"
                && parameters["dimension"] != null
                && (action == "configure_joint" || action == "remove_joint" || action == "assign_physics_material")
            )
                return $"{action} cannot select by dimension.";
            if (
                (source == "manage_camera" || source == "manage_scene")
                && action == "screenshot"
                && (
                    string.Equals(parameters["captureSource"]?.ToString().Trim(), "scene_view", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(parameters["capture_source"]?.ToString().Trim(), "scene_view", StringComparison.OrdinalIgnoreCase)
                )
            )
                return "Scene View screenshots require their own deadline. Call the camera tool directly.";
            return null;
        }

        internal static JObject NormalizeParameterKeys(JObject source, string toolName = null)
        {
            if (source == null)
            {
                return new JObject();
            }

            // Custom tools own their exact declared spelling, including open extra keys.
            // A name prefix alone is not evidence that a tool uses a native reader contract.
            if (MCPServiceLocator.ToolDiscovery.GetToolMetadata(toolName ?? "")?.IsBuiltIn != true)
                return (JObject)source.DeepClone();

            string sourceName = Capabilities.ToolCapabilityCatalog.GetSource(toolName) ?? toolName;
            // Preserve handler-owned fields, but still compare aliases before dispatch.
            bool preserveSpelling =
                sourceName
                is "manage_ui"
                    or "manage_input"
                    or "manage_navigation"
                    or "manage_netcode"
                    or "manage_timeline"
                    or "manage_sprite"
                    or "capture_prefab"
                    or "manage_project_auditor"
                    or "tail_console"
                    or "manage_simulation_profiles"
                    or "manage_verification"
                    or "manage_script_quality";

            // These handlers own exact keys, including snake_case diagnostics and proof keys.
            // Preserve the direct-call contract instead of applying legacy camelCase conversion.
            if (
                toolName == "manage_script"
                || toolName == "manage_input_actions"
                || toolName == "manage_localization"
                || toolName == "manage_addressables"
                || toolName == "manage_play_scenario"
                || toolName == "manage_scenario_recording"
                || toolName == "manage_object_handles_v2"
                || toolName == "manage_reference_graph"
                || toolName == "cancel_test_job"
                || toolName == "export_test_job"
            )
                return (JObject)source.DeepClone();

            if (toolName == "manage_ugui")
                return ManageUGUI.NormalizeParameterAliases(source);

            if (toolName == "manage_terrain")
            {
                var parameters = (JObject)source.DeepClone();
                GameObjects.ManageGameObject.ResolveParameterAlias(parameters, "searchMethod", "search_method");
                return parameters;
            }

            if (toolName == "manage_gameobject" || toolName?.StartsWith("gameobject_", StringComparison.Ordinal) == true)
                return GameObjects.ManageGameObject.NormalizeParameterAliases(source);
            if (toolName == "manage_scene_edits")
            {
                var parameters = (JObject)source.DeepClone();
                GameObjects.ManageGameObject.ResolveParameterAlias(parameters, "preview_id", "previewId");
                GameObjects.ManageGameObject.ResolveParameterAlias(parameters, "undo_name", "undoName");
                return parameters;
            }

            // Preserve historical camelCase reader compatibility for the other legacy built-ins.
            var normalized = new JObject();
            var aliasValues = new Dictionary<string, JToken>(StringComparer.Ordinal);
            bool cameraRefusal =
                (toolName == "manage_camera" || Capabilities.ToolCapabilityCatalog.GetSource(toolName) == "manage_camera")
                && source["action"]?.Type == JTokenType.String
                && !Cameras.ManageCamera.IsCaptureAction((string)source["action"]);
            foreach (var property in source.Properties())
            {
                if (cameraRefusal && Cameras.ManageCamera.IsCaptureField(property.Name))
                {
                    // An inapplicable input is reported to the caller with its literal wire spelling.
                    normalized[property.Name] = property.Value.DeepClone();
                    continue;
                }
                // These otherwise legacy handlers also have exact readers for selected fields.
                bool exactKey =
                    preserveSpelling
                    || sourceName == "execute_code" && property.Name is "history_id" or "safety_checks"
                    || sourceName == "manage_build"
                        && property.Name
                            is "build_id"
                                or "dry_run"
                                or "expected_plan_sha256"
                                or "page_size"
                                or "page_number"
                                or "history_revision"
                                or "report_id"
                                or "report_section"
                                or "report_revision"
                                or "baseline_report_id"
                                or "candidate_report_id"
                                or "baseline_revision"
                                or "candidate_revision"
                    || sourceName is "manage_sprite_atlas" or "manage_vfx"
                    || toolName == "run_tests" && property.Name is "clear_stuck" or "console_window_id" or "source_token"
                    || toolName
                        is "execute_menu_item"
                            or "execute_menu_item_observed"
                            or "inspect_menu_item"
                            or "inspect_menu_item_declaration"
                            or "evaluate_menu_item"
                        && property.Name is "wait_for" or "timeout_ms"
                    || sourceName == "manage_audio" && property.Name is "mixer_path" or "group_id" or "clear_routing" or "clear_override" or "search_method"
                    || sourceName == "manage_profiler"
                        && property.Name
                            is "snapshot_cursor"
                                or "search_path"
                                or "snapshot_path"
                                or "snapshot_a"
                                or "snapshot_b"
                                or "max_objects"
                                or "name_prefix"
                                or "session_id"
                                or "frame_count"
                                or "warmup_frames"
                                or "timeout_seconds"
                                or "include_samples"
                                or "include_objects"
                                or "include_references"
                                or "object_limit"
                                or "window_id"
                                or "snapshot_limit"
                                or "page_size"
                                or "object_path"
                                or "enable_callstacks"
                                or "log_file"
                    || toolName == "get_test_job" && property.Name == "page_size"
                    || string.Equals(toolName, "get_compile_job", StringComparison.OrdinalIgnoreCase)
                        && (property.Name == "compile_id" || property.Name == "observe_source")
                    || string.Equals(toolName, "refresh_unity", StringComparison.OrdinalIgnoreCase)
                        && (property.Name == "compile_id" || property.Name == "force_recompile")
                    || toolName == "capture_ui_snapshot" && (property.Name == "component_type" || property.Name == "identity_map")
                    || toolName == "manage_scene" && property.Name == "timeout_seconds"
                    || toolName == "manage_editor"
                        && (
                            property.Name == "wait_until"
                            || property.Name == "timeout_seconds"
                            || property.Name == "job_id"
                            || property.Name == "restore_token"
                            || property.Name == "aspect_ratio"
                        );
                string legacyName = ToCamelCase(property.Name);
                if (
                    (toolName == "manage_components" || toolName == "inspect_serialized_object")
                    && (legacyName == "componentInstanceId" || legacyName == "componentInstanceID")
                )
                    legacyName = "componentInstanceID";
                if (aliasValues.TryGetValue(legacyName, out JToken previous) && !JToken.DeepEquals(previous, property.Value))
                    throw new ArgumentException($"Conflicting aliases for '{legacyName}'. Provide one value.");
                aliasValues[legacyName] = property.Value;
                string normalizedName = exactKey ? property.Name : legacyName;
                normalized[normalizedName] = property.Value.DeepClone();
            }
            return sourceName == "manage_graphics" ? Graphics.ManageGraphics.NormalizeParameterAliases(normalized) : normalized;
        }

        private static string ToCamelCase(string key) => StringCaseUtility.ToCamelCase(key);
    }
}
