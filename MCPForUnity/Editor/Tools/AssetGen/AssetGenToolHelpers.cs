using System.Collections.Generic;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.AssetGen;
using MCPForUnity.Editor.Services.AssetGen.Import;
using MCPForUnity.Editor.Services.AssetGen.Providers;
using MCPForUnity.Editor.Services.Transport;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Tools.AssetGen
{
    /// <summary>
    /// Shared action handlers for the generate_* asset tools (audio / image / model). The three tools
    /// differ only in their generate step and a kind label; <c>status</c>, <c>cancel</c>, and
    /// <c>list_providers</c> are identical modulo that label, so they live here once.
    /// </summary>
    internal static class AssetGenToolHelpers
    {
        // Only trusted registry dispatch supplies the writer. Pass it explicitly so
        // a callback from an importer or a custom child cannot inherit this capability.
        internal static bool TryInvokeComposedStatus(string commandName, JObject parameters, NativeCommandArbitrator.Lease parent, out object result)
        {
            switch (commandName)
            {
                case "generate_audio":
                    result = GenerateAudio.HandleWithParent(parameters, parent);
                    return true;
                case "generate_image":
                    result = GenerateImage.HandleWithParent(parameters, parent);
                    return true;
                case "generate_model":
                    result = GenerateModel.HandleWithParent(parameters, parent);
                    return true;
                case "import_model":
                    result = Status(new ToolParams(parameters), "marketplace", 3.0, parent);
                    return true;
                default:
                    result = null;
                    return false;
            }
        }

        /// <summary>
        /// Poll a job of the selected kind and map its state to a client response.
        /// </summary>
        public static object Status(ToolParams p, string kind, double pollIntervalSeconds, NativeCommandArbitrator.Lease parent = null)
        {
            string jobId = p.Get("job_id");
            if (string.IsNullOrEmpty(jobId))
                return new ErrorResponse("'job_id' is required for status.");
            AssetGenJob job = AssetGenJobManager.GetJobForStatus(jobId, kind);
            if (job == null)
                return new ErrorResponse($"No job found with ID '{jobId}'.");
            bool import = kind == "marketplace";
            string kindLabel =
                import ? "Import"
                : kind == "audio" ? "Audio"
                : kind == "image" ? "Image"
                : "3D model";

            switch (job.State)
            {
                case AssetGenJobState.Done:
                    return new SuccessResponse(
                        import ? $"Import complete: {job.AssetPath}" : $"{kindLabel} generated: {job.AssetPath}",
                        new
                        {
                            state = "done",
                            job_id = job.JobId,
                            recovery_state = job.RecoveryState,
                            recovery_code = job.RecoveryCode,
                            provider_task_id = job.ProviderTaskId,
                            provider_phase = job.ProviderPhase,
                            progress_detail = job.ProgressEvidence?.Read(),
                            asset_path = job.AssetPath,
                            asset_guid = job.AssetGuid,
                            model_import_stage = job.ModelImportStage,
                            archive_selection = job.ArchiveSelection,
                            verification = ObserveCompletedImport(job, kind, parent),
                            progress = 1f,
                        }
                    );
                case AssetGenJobState.Failed:
                    return new ErrorResponse(
                        job.Error ?? (import ? "Import failed." : "Generation failed."),
                        new
                        {
                            state = "failed",
                            recovery_state = job.RecoveryState,
                            recovery_code = job.RecoveryCode,
                            provider_task_id = job.ProviderTaskId,
                            provider_phase = job.ProviderPhase,
                            progress_detail = job.ProgressEvidence?.Read(),
                            asset_path = job.AssetPath,
                            asset_guid = job.AssetGuid,
                            model_import_stage = job.ModelImportStage,
                            archive_selection = job.ArchiveSelection,
                            model_import_error_code = job.ModelImportErrorCode,
                        }
                    );
                case AssetGenJobState.Canceled:
                    if (job.RecoveryCode == "checkpoint_write_failed")
                        return CancellationCheckpointFailure(job);
                    return new SuccessResponse(
                        import ? "Import canceled." : "Generation canceled.",
                        new
                        {
                            state = "canceled",
                            recovery_state = job.RecoveryState,
                            recovery_code = job.RecoveryCode,
                            provider_task_id = job.ProviderTaskId,
                            provider_phase = job.ProviderPhase,
                            progress_detail = job.ProgressEvidence?.Read(),
                            asset_path = job.AssetPath,
                            asset_guid = job.AssetGuid,
                            model_import_stage = job.ModelImportStage,
                            archive_selection = job.ArchiveSelection,
                        }
                    );
                default:
                    return new PendingResponse(
                        $"{kindLabel} {job.State.ToString().ToLowerInvariant()}.",
                        pollIntervalSeconds: pollIntervalSeconds,
                        data: new
                        {
                            job_id = job.JobId,
                            recovery_state = job.RecoveryState,
                            recovery_code = job.RecoveryCode,
                            provider_task_id = job.ProviderTaskId,
                            provider_phase = job.ProviderPhase,
                            progress_detail = job.ProgressEvidence?.Read(),
                            state = job.State.ToString().ToLowerInvariant(),
                            progress = job.Progress,
                        }
                    );
            }
        }

        private static JObject ObserveCompletedImport(AssetGenJob job, string requestedKind, NativeCommandArbitrator.Lease parent)
        {
            // Ledger status is a control. Loading the completed asset can enter importer
            // or project code, so it needs ordinary native admission even inside status.
            if (!NativeCommandArbitrator.Shared.TryAcquire(ToolOperationMode.Exclusive, null, null, parent, out var lease, out var blocker))
            {
                var unavailable = PostEditVerification.Unavailable(
                    "imported_asset_metadata_and_bounded_model_references",
                    "Editor admission blocked the asset read. Query status again after the Editor becomes available."
                );
                unavailable["admission_reason"] = blocker.Reason;
                return unavailable;
            }
            using (lease)
            {
                lease.Describe(requestedKind == "marketplace" ? "import_model" : "generate_" + requestedKind, true, default);
                return ImportObservation.Read(job.AssetPath, job.AssetGuid, job.Kind);
            }
        }

        /// <summary>Request cancellation of a job belonging to the selected tool.</summary>
        public static object Cancel(ToolParams p, string kind)
        {
            string jobId = p.Get("job_id");
            if (string.IsNullOrEmpty(jobId))
                return new ErrorResponse("'job_id' is required for cancel.");
            AssetGenJob job = AssetGenJobManager.GetJob(jobId, kind);
            if (job != null && AssetGenJobManager.Cancel(jobId))
                return new SuccessResponse($"Cancel requested for job '{jobId}'.");
            return job?.State == AssetGenJobState.Canceled && job.RecoveryCode == "checkpoint_write_failed"
                ? CancellationCheckpointFailure(job)
                : new ErrorResponse($"No cancelable job found with ID '{jobId}'.");
        }

        private static object CancellationCheckpointFailure(AssetGenJob job) =>
            new ErrorResponse(
                "Local cancellation was requested, but its durable checkpoint could not be confirmed. Retry cancel with the same job_id before restarting the Editor.",
                new
                {
                    job_id = job.JobId,
                    state = "canceled",
                    recovery_state = job.RecoveryState,
                    recovery_code = job.RecoveryCode,
                    retryable = true,
                    cancellation_durability = "unknown",
                    provider_task_id = job.ProviderTaskId,
                    provider_phase = job.ProviderPhase,
                    progress_detail = job.ProgressEvidence?.Read(),
                    asset_path = job.AssetPath,
                    asset_guid = job.AssetGuid,
                    model_import_stage = job.ModelImportStage,
                    archive_selection = job.ArchiveSelection,
                }
            );

        /// <summary>List the configured providers for a given kind (audio / image / model).</summary>
        public static object ListProviders(string kind)
        {
            var list = new List<object>();
            foreach (ProviderInfo info in AssetGenProviders.List())
            {
                if (info.Kind != kind)
                    continue;
                list.Add(
                    new
                    {
                        id = info.Id,
                        kind = info.Kind,
                        configured = info.Configured,
                        capabilities = info.Capabilities,
                    }
                );
            }
            return new SuccessResponse($"{list.Count} {kind} provider(s).", new { providers = list });
        }

        /// <summary>Return the same model snapshot as the panel; refreshes run without blocking.</summary>
        public static object ListModels(ToolParams p, string kind, bool forceRefresh = false)
        {
            string provider = p.Get("provider")?.ToLowerInvariant();
            var providers = AssetGenProviders.List().Where(info => info.Kind == kind && (string.IsNullOrEmpty(provider) || info.Id == provider)).ToList();
            if (providers.Count == 0)
                return new ErrorResponse($"Unknown {kind} provider '{provider}'.");
            if (forceRefresh && !providers.Any(info => info.Id == "fal" || info.Id == "openrouter" && kind == "image"))
                return new ErrorResponse("Live refresh supports fal and OpenRouter images. Tripo and Meshy use bundled models.");
            string search = p.Get("search") ?? "";
            string mode = p.Get("mode")?.ToLowerInvariant();
            if (!string.IsNullOrEmpty(mode) && mode != "text" && mode != "image")
                return new ErrorResponse("'mode' must be 'text' or 'image'.");
            int limit = p.GetInt("limit", 50) ?? 50,
                offset = p.GetInt("offset", 0) ?? 0;
            if (limit < 1 || limit > 200 || offset < 0)
                return new ErrorResponse("Use limit=1..200 and offset>=0.");
            var models = new List<object>();
            var catalogs = new List<object>();
            foreach (var info in providers)
            {
                bool fal = info.Id == "fal",
                    router = info.Id == "openrouter" && kind == "image";
                if (fal)
                    _ = FalModelCatalog.RefreshAsync(kind, forceRefresh);
                if (router)
                    _ = OpenRouterModelCatalog.RefreshAsync(forceRefresh);
                foreach (var model in AssetGenModelCatalog.ForProvider(info.Id, kind))
                {
                    var modes = model.Modes ?? (kind == "audio" ? new[] { "text" } : new[] { "text", "image" });
                    if (!string.IsNullOrEmpty(mode) && !modes.Contains(mode))
                        continue;
                    if ((model.Id + " " + model.Label + " " + model.UseCase).IndexOf(search, System.StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    models.Add(
                        new
                        {
                            id = model.Id,
                            label = model.Label,
                            provider = model.Provider,
                            kind = model.Kind,
                            use_case = model.UseCase,
                            verified_at = model.VerifiedAt,
                            status = model.VerifiedAt != null ? "verified"
                            : model.FromRefresh ? "discovered"
                            : "unverified",
                            capabilities = modes,
                            max_duration_seconds = model.MaxDurationSeconds,
                            license_type = model.LicenseType,
                        }
                    );
                }
                catalogs.Add(
                    new
                    {
                        provider = info.Id,
                        source = fal ? FalModelCatalog.Source(kind)
                        : router ? OpenRouterModelCatalog.Source
                        : "bundled",
                        last_checked = fal ? FalModelCatalog.VerifiedAt(kind)
                        : router ? OpenRouterModelCatalog.CheckedAt
                        : null,
                        stale = fal ? FalModelCatalog.IsStale(kind) : !router || OpenRouterModelCatalog.IsStale,
                        refreshing = fal ? FalModelCatalog.IsRefreshing(kind) : router && OpenRouterModelCatalog.IsRefreshing,
                        refresh_error = fal ? FalModelCatalog.LastError(kind)
                        : router ? OpenRouterModelCatalog.LastError
                        : null,
                    }
                );
            }
            return new SuccessResponse(
                "Model catalog. Repeat list_models while refreshing. Discovered models require compatibility verification; live endpoints are rechecked before generation.",
                new
                {
                    models = models.Skip(offset).Take(limit).ToList(),
                    total = models.Count,
                    offset,
                    limit,
                    has_more = offset < models.Count - limit,
                    catalogs,
                }
            );
        }
    }
}
