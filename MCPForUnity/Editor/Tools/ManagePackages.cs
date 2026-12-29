using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace MCPForUnity.Editor.Tools
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [McpForUnityTool("manage_packages", AutoRegister = false, RequiresExplicitConsent = true, Group = "core", RequiresPolling = true, PollAction = "status")]
    public static class ManagePackages
    {
        // Pending async requests keyed by job ID
        private static readonly Dictionary<string, Request> PendingRequests = new();

        // Pending list/search requests keyed by job ID
        private static readonly Dictionary<string, ListRequest> PendingListRequests = new();
        private static readonly Dictionary<string, SearchRequest> PendingSearchRequests = new();
        private static readonly Dictionary<string, object> CompletedQueryResults = new();
        private static readonly Queue<string> CompletedQueryOrder = new();
        private const int MaxCompletedQueries = 10;
        private const string MutationOwnerKey = "MCPForUnity.Packages.NativeMutationV1";
        private const string QueryOwnerKey = "MCPForUnity.Packages.NativeQueryV1";
        private static bool LostMutationOwner = SessionState.GetBool(MutationOwnerKey, false);
        private static bool LostQueryOwner = SessionState.GetBool(QueryOwnerKey, false);
        private static string activeResolveId;
        internal static bool HasNativeMutation => PendingRequests.Count != 0 || activeResolveId != null;
        internal static bool HasNativeQuery => PendingListRequests.Count != 0 || PendingSearchRequests.Count != 0;
        internal static bool MutationRecoveryRequired => !HasNativeMutation && SessionState.GetBool(MutationOwnerKey, false);
        internal static bool QueryRecoveryRequired => !HasNativeQuery && SessionState.GetBool(QueryOwnerKey, false);

        private static void PersistNativeRequests()
        {
            SessionState.SetBool(MutationOwnerKey, LostMutationOwner || PendingRequests.Count != 0);
            SessionState.SetBool(QueryOwnerKey, LostQueryOwner || HasNativeQuery);
        }

        private static void CaptureNativeReloadState()
        {
            bool Unfinished(Request request)
            {
                try
                {
                    return request == null || !request.IsCompleted;
                }
                catch
                {
                    return true;
                }
            }
            // Preserve results already proved by a live native handle before handles disappear.
            foreach (var pair in PendingRequests.ToArray())
                if (!Unfinished(pair.Value))
                    FinalizeRequest(pair.Key, pair.Value);
            foreach (var pair in PendingListRequests.ToArray())
                if (!Unfinished(pair.Value))
                    CheckListRequest(pair.Key, pair.Value);
            foreach (var pair in PendingSearchRequests.ToArray())
                if (!Unfinished(pair.Value))
                    CheckSearchRequest(pair.Key, pair.Value);
            PackageQueryJobStore.Persist();
            // IsCompleted proves native request quiescence on both success and failure. A
            // lost handle, desired package state, or void Resolve acknowledgement cannot.
            SessionState.SetBool(MutationOwnerKey, MutationRecoveryRequired || PendingRequests.Values.Any(Unfinished));
            SessionState.SetBool(
                QueryOwnerKey,
                QueryRecoveryRequired || PendingListRequests.Values.Any(Unfinished) || PendingSearchRequests.Values.Any(Unfinished)
            );
        }

        internal static Action ResolveInvoker = () => Client.Resolve();
        internal static Func<ListRequest> ListInvoker = () => Client.List();
        internal static Func<string, SearchRequest> SearchInvoker = query => Client.Search(query);
        internal static Func<string, string, Request> MutationInvoker = (operation, package) =>
            operation switch
            {
                "add" => Client.Add(package),
                "remove" => Client.Remove(package),
                "embed" => Client.Embed(package),
                _ => throw new ArgumentException("Unknown package mutation."),
            };
        private static Func<string> _registryDataPathForTests = null;
        private static Action _beforeRegistryPublicationForTests = null;
        internal static Func<JArray> ResolveSnapshotReader = ReadRegisteredResolveSnapshot;
        internal static Func<JObject> ResolveReadinessReader = () =>
            new JObject { ["is_compiling"] = EditorApplication.isCompiling, ["is_updating"] = EditorApplication.isUpdating };
        internal static Func<long> ResolveClock = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        internal static Func<bool> ResolveHasPendingRequests = () =>
            PendingRequests.Count != 0 || PendingListRequests.Count != 0 || PendingSearchRequests.Count != 0 || PackageJobManager.HasRunningJobs();

        [InitializeOnLoadMethod]
        private static void SubscribePackageObservations()
        {
            AssemblyReloadEvents.beforeAssemblyReload -= CaptureNativeReloadState;
            AssemblyReloadEvents.beforeAssemblyReload += CaptureNativeReloadState;
            Events.registeringPackages -= OnPackagesRegistering;
            Events.registeringPackages += OnPackagesRegistering;
            Events.registeredPackages -= OnPackagesRegistered;
            Events.registeredPackages += OnPackagesRegistered;
        }

        private static void OnPackagesRegistering(PackageRegistrationEventArgs _) => RecordPackageRegistration("registering");

        private static void OnPackagesRegistered(PackageRegistrationEventArgs _) => RecordPackageRegistration("registered");

        internal static void RecordPackageRegistration(string phase)
        {
            // These events are global metadata, never a per-Resolve completion callback.
            try
            {
                PackageJobManager.RecordResolveRegistration(phase, ResolveClock());
            }
            catch
            {
                McpLog.Warn("[ManagePackages] Package registration observation unavailable.");
            }
        }

        public static object HandleCommand(JObject @params)
        {
            // Includes old jobs, registries and native exceptions that predate input validation.
            return PackageSourceSecurity.RedactResponse(HandleCommandCore(@params));
        }

        private static object HandleCommandCore(JObject @params)
        {
            if (@params == null)
                return new ErrorResponse("Parameters cannot be null.");

            var p = new ToolParams(@params);
            foreach (string key in new[] { "package", "url", "query" })
            {
                var value = p.GetRaw(key);
                if (key != "url" && value != null && value.Type is not (JTokenType.String or JTokenType.Date or JTokenType.Null))
                    return new ErrorResponse($"'{key}' must be a string.");
                if (PackageSourceSecurity.HasCredentials(p.Get(key)))
                    return new ErrorResponse("Package sources must not contain credentials or unsupported URL queries. Use external Git/UPM authentication.");
            }

            var actionResult = p.GetRequired("action");
            if (!actionResult.IsSuccess)
                return new ErrorResponse(actionResult.ErrorMessage);

            string action = actionResult.Value.ToLowerInvariant();
            if (action == "status" && ToolParams.StatusJobIdError(@params) is string invalid)
                return new ErrorResponse(invalid);

            try
            {
                if (action is "add_package" or "remove_package" or "embed_package" or "resolve_packages" && p.GetRaw("mutation_id") != null)
                {
                    var rawId = p.GetRaw("mutation_id");
                    if (rawId.Type != JTokenType.String || !Regex.IsMatch((string)rawId, @"\Apackage-[0-9a-f]{32}\z"))
                        return new ErrorResponse("Invalid package mutation_id.");
                    string id = (string)rawId;
                    string operation = action.Substring(0, action.IndexOf('_'));
                    string package = operation == "resolve" ? null : p.Get("package");
                    string normalized = PackageRecoveryIdentity.Parse(package).Normalized ?? package;
                    bool force = operation == "remove" && p.GetBool("force");
                    var existing = PackageJobManager.GetJob(id);
                    if (existing != null)
                    {
                        if (existing.Operation != operation || existing.Package != normalized || existing.Force != force)
                            return MutationRejection(id, "job_id_conflict");
                        return GetStatus(new ToolParams(new JObject { ["job_id"] = id }));
                    }
                    string rejection = PackageJobManager.MutationRejection(id, operation, normalized, force);
                    if (rejection != null)
                        return MutationRejection(id, rejection);
                }
                if (action is "list_packages" or "search_packages" && p.GetRaw("query_id") != null)
                {
                    var rawId = p.GetRaw("query_id");
                    if (rawId.Type != JTokenType.String || !Regex.IsMatch((string)rawId, @"\Aquery-[0-9a-f]{32}\z"))
                        return new ErrorResponse("Invalid package query_id.");
                    string id = (string)rawId;
                    if (PackageQueryJobStore.Has(id))
                    {
                        if (!PackageQueryJobStore.Matches(id, action, p.Get("query")))
                            return new ErrorResponse("The package query_id belongs to a different request.");
                        return GetStatus(new ToolParams(new JObject { ["job_id"] = id }));
                    }
                }
                if (
                    action
                    is "add_package"
                        or "remove_package"
                        or "embed_package"
                        or "list_packages"
                        or "search_packages"
                        or "add_registry"
                        or "remove_registry"
                )
                {
                    if (MutationRecoveryRequired || QueryRecoveryRequired)
                        return new ErrorResponse("Package request completion is unknown.", new { reason = "recovery_required" });
                    if (HasNativeMutation || HasNativeQuery)
                        return new ErrorResponse("Another owned package Client request has not retired.", new { reason = "known_client_operation_pending" });
                }
                switch (action)
                {
                    case "add_package":
                        return AddPackage(p);
                    case "remove_package":
                        return RemovePackage(p);
                    case "status":
                        return GetStatus(p);
                    case "list_packages":
                        return ListPackages(p);
                    case "search_packages":
                        return SearchPackages(p);
                    case "get_package_info":
                        return GetPackageInfo(p);
                    case "list_registries":
                        return ListRegistries();
                    case "add_registry":
                        return AddRegistry(p);
                    case "remove_registry":
                        return RemoveRegistry(p);
                    case "embed_package":
                        return EmbedPackage(p);
                    case "resolve_packages":
                        return ResolvePackages(p.Get("mutation_id"));
                    case "ping":
                        return Ping();
                    default:
                        return new ErrorResponse(
                            $"Unknown action: '{action}'. Supported actions: add_package, remove_package, status, list_packages, search_packages, get_package_info, list_registries, add_registry, remove_registry, embed_package, resolve_packages, ping."
                        );
                }
            }
            catch (Exception ex)
            {
                return new ErrorResponse(ex.Message, new { stackTrace = ex.StackTrace });
            }
        }

        private static ErrorResponse MutationRejection(string id, string reason)
        {
            string message = reason switch
            {
                "job_id_conflict" => "This mutation ID belongs to a different package request.",
                "job_result_evicted" => "This package request was already admitted. Its detailed result has expired.",
                "mutation_id_expired" => "This package mutation ID is outside the 24-hour retry horizon.",
                "mutation_id_future" => "This package mutation ID exceeds the permitted clock skew.",
                _ => "The package mutation receipt store is full. No native request was started.",
            };
            return new ErrorResponse(
                message,
                new
                {
                    reason,
                    job_id = id,
                    retry_horizon_seconds = PackageJobManager.MutationHorizonSeconds,
                    persistence_scope = "editor_session",
                }
            );
        }

        // === add_package ===
        private static object AddPackage(ToolParams p)
        {
            var packageResult = p.GetRequired("package", "'package' parameter is required for add_package.");
            if (!packageResult.IsSuccess)
                return new ErrorResponse(packageResult.ErrorMessage);

            var (isValid, warning, package) = ValidatePackageIdentifier(packageResult.Value);
            if (!isValid)
                return new ErrorResponse(warning);

            try
            {
                if (!TryStartMutation("add", package, p.Get("mutation_id"), false, out string jobId, out object error))
                    return error;

                string message = $"Package installation started for '{package}'. Use status action to check progress.";
                if (warning != null)
                    message = $"WARNING: {warning}\n{message}";

                return new PendingResponse(
                    message,
                    pollIntervalSeconds: 3.0,
                    data: new
                    {
                        job_id = jobId,
                        operation = "add",
                        package_ = package,
                        warning,
                    }
                );
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Failed to start package installation: {e.Message}");
            }
        }

        // === remove_package ===
        private static object RemovePackage(ToolParams p)
        {
            var packageResult = p.GetRequired("package", "'package' parameter is required for remove_package.");
            if (!packageResult.IsSuccess)
                return new ErrorResponse(packageResult.ErrorMessage);

            string package = PackageRecoveryIdentity.Parse(packageResult.Value).Normalized ?? packageResult.Value;
            bool force = p.GetBool("force");

            // Check for dependents before removing
            if (!force)
            {
                var dependents = GetDependentPackages(package);
                if (dependents == null)
                {
                    return new ErrorResponse($"Cannot remove '{package}': failed to look up dependent packages. " + "Set force=true to remove anyway.");
                }
                if (dependents.Length > 0)
                {
                    string depList = string.Join(", ", dependents);
                    return new ErrorResponse(
                        $"Cannot remove '{package}': {dependents.Length} installed package(s) depend on it: {depList}. " + "Set force=true to remove anyway."
                    );
                }
            }

            try
            {
                if (!TryStartMutation("remove", package, p.Get("mutation_id"), force, out string jobId, out object error))
                    return error;

                return new PendingResponse(
                    $"Package removal started for '{package}'. Use status action to check progress.",
                    pollIntervalSeconds: 3.0,
                    data: new
                    {
                        job_id = jobId,
                        operation = "remove",
                        package_ = package,
                    }
                );
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Failed to start package removal: {e.Message}");
            }
        }

        // === status ===
        private static object GetStatus(ToolParams p)
        {
            string jobId = p.Get("job_id");

            // Check pending list/search requests first
            if (!string.IsNullOrEmpty(jobId))
            {
                if (CompletedQueryResults.TryGetValue(jobId, out var completedQuery))
                    return completedQuery;

                if (PendingListRequests.TryGetValue(jobId, out var listReq))
                    return CheckListRequest(jobId, listReq);

                if (PendingSearchRequests.TryGetValue(jobId, out var searchReq))
                    return CheckSearchRequest(jobId, searchReq);
                var receipt = PackageQueryJobStore.Get(jobId);
                if (receipt != null)
                    return receipt;
            }

            PackageJob job;
            if (string.IsNullOrEmpty(jobId))
            {
                job = PackageJobManager.GetLatestJob();
                if (job == null)
                    return new SuccessResponse("No package jobs found.");
            }
            else
            {
                job = PackageJobManager.GetJob(jobId);
                if (job == null)
                {
                    string rejection = PackageJobManager.MutationRejection(jobId);
                    if (rejection != null)
                        return MutationRejection(jobId, rejection);
                    return new ErrorResponse($"No job found with ID '{jobId}'.");
                }
            }

            // Unknown mutations may acquire new registration evidence without replaying a request.
            if (job.JobId != activeResolveId && PackageJobManager.CanReconcile(job))
            {
                if (PendingRequests.TryGetValue(job.JobId, out var req))
                {
                    if (req != null && req.IsCompleted)
                    {
                        FinalizeRequest(job.JobId, req);
                        // Completed-only history pruning may evict this job immediately.
                        job = PackageJobManager.GetJob(job.JobId) ?? job;
                    }
                }
                else
                {
                    // No in-memory request (lost after domain reload) — re-run recovery
                    long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    var previousStatus = job.Status;
                    string previousReason = job.RecoveryReason;
                    var previousObservation = job.PackageObservation?.DeepClone();
                    PackageJobManager.TryRecoverJob(job, nowMs);
                    if (job.Status != previousStatus || job.RecoveryReason != previousReason || !JToken.DeepEquals(previousObservation, job.PackageObservation))
                        PackageJobManager.PersistToSessionState();
                }
            }

            var serialized = job.Operation == "resolve" ? ResolveJobData(job) : PackageJobManager.ToSerializable(job);
            string message = job.Status switch
            {
                PackageJobStatus.Running => $"Job {job.JobId} is still running ({job.Operation} '{job.Package}').",
                PackageJobStatus.Succeeded => $"Job {job.JobId} succeeded ({job.Operation} '{job.Package}').",
                PackageJobStatus.Failed when job.Operation == "resolve" =>
                    $"Job {job.JobId}: Resolve invocation did not acknowledge; native completion remains unknown.",
                PackageJobStatus.Failed => $"Job {job.JobId} failed ({job.Operation} '{job.Package}'): {job.Error}",
                PackageJobStatus.Unknown when job.Operation == "resolve" =>
                    $"Job {job.JobId}: resolve completion is unknown. This does not establish idleness or safe retry.",
                PackageJobStatus.Unknown =>
                    $"Job {job.JobId}: package completion is unknown after losing the native request. Query status for new registration evidence; this does not establish idleness or safe retry.",
                _ => $"Job {job.JobId}: {job.Status}",
            };

            if (job.Status == PackageJobStatus.Running)
            {
                return new PendingResponse(message, pollIntervalSeconds: 3.0, data: serialized);
            }

            return new SuccessResponse(message, serialized);
        }

        // === list_packages ===
        private static object ListPackages(ToolParams p)
        {
            try
            {
                string jobId = PackageQueryJobStore.Begin("list_packages", p.Get("query_id"));
                if (jobId == null)
                    return new ErrorResponse("Cannot retain another package query receipt; no native query was started.");
                if (!TryInvokeRequest(jobId, PendingListRequests, ListInvoker, false, out ListRequest request, out object error))
                    return error;
                RegisterCompletionCallback(jobId, request);

                // Try immediate completion for fast responses
                if (request.IsCompleted)
                    return CheckListRequest(jobId, request);

                return new PendingResponse(
                    "Listing installed packages...",
                    pollIntervalSeconds: 1.0,
                    data: new
                    {
                        job_id = jobId,
                        operation = "list_packages",
                        status = "running",
                    }
                );
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Failed to list packages: {e.Message}");
            }
        }

        private static object CheckListRequest(string jobId, ListRequest request)
        {
            if (request == null || !request.IsCompleted)
            {
                return new PendingResponse(
                    "Listing installed packages...",
                    pollIntervalSeconds: 1.0,
                    data: new
                    {
                        job_id = jobId,
                        operation = "list_packages",
                        status = "running",
                    }
                );
            }

            try
            {
                if (request.Status == StatusCode.Failure)
                    return CacheQueryResult(jobId, new ErrorResponse($"Failed to list packages: {request.Error?.message ?? "Unknown error"}"));

                var packages = request
                    .Result.Select(pkg => new
                    {
                        name = pkg.name,
                        version = pkg.version,
                        display_name = pkg.displayName,
                        source = pkg.source.ToString(),
                    })
                    .ToArray();

                return CacheQueryResult(
                    jobId,
                    new SuccessResponse($"Found {packages.Length} installed package(s).", new { packages, count = packages.Length })
                );
            }
            catch (Exception ex)
            {
                return CacheQueryResult(jobId, new ErrorResponse($"Failed to read package list result: {ex.Message}"));
            }
        }

        // === search_packages ===
        private static object SearchPackages(ToolParams p)
        {
            var queryResult = p.GetRequired("query", "'query' parameter is required for search_packages.");
            if (!queryResult.IsSuccess)
                return new ErrorResponse(queryResult.ErrorMessage);

            try
            {
                string jobId = PackageQueryJobStore.Begin("search_packages", p.Get("query_id"), queryResult.Value);
                if (jobId == null)
                    return new ErrorResponse("Cannot retain another package query receipt; no native query was started.");
                if (!TryInvokeRequest(jobId, PendingSearchRequests, () => SearchInvoker(queryResult.Value), false, out SearchRequest request, out object error))
                    return error;
                RegisterCompletionCallback(jobId, request);

                if (request.IsCompleted)
                    return CheckSearchRequest(jobId, request);

                return new PendingResponse(
                    $"Searching packages for '{queryResult.Value}'...",
                    pollIntervalSeconds: 1.0,
                    data: new
                    {
                        job_id = jobId,
                        operation = "search_packages",
                        status = "running",
                        query = queryResult.Value,
                    }
                );
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Failed to search packages: {e.Message}");
            }
        }

        private static object CheckSearchRequest(string jobId, SearchRequest request)
        {
            if (request == null || !request.IsCompleted)
            {
                return new PendingResponse(
                    "Searching packages...",
                    pollIntervalSeconds: 1.0,
                    data: new
                    {
                        job_id = jobId,
                        operation = "search_packages",
                        status = "running",
                    }
                );
            }

            try
            {
                if (request.Status == StatusCode.Failure)
                    return CacheQueryResult(jobId, new ErrorResponse($"Package search failed: {request.Error?.message ?? "Unknown error"}"));

                var packages = request
                    .Result.Select(pkg => new
                    {
                        name = pkg.name,
                        version = pkg.version,
                        display_name = pkg.displayName,
                        description = TruncateDescription(pkg.description),
                    })
                    .ToArray();

                return CacheQueryResult(jobId, new SuccessResponse($"Found {packages.Length} matching package(s).", new { packages, count = packages.Length }));
            }
            catch (Exception ex)
            {
                return CacheQueryResult(jobId, new ErrorResponse($"Failed to read package search result: {ex.Message}"));
            }
        }

        // === get_package_info ===
        private static object GetPackageInfo(ToolParams p)
        {
            var packageResult = p.GetRequired("package", "'package' parameter is required for get_package_info.");
            if (!packageResult.IsSuccess)
                return new ErrorResponse(packageResult.ErrorMessage);

            string package = packageResult.Value;

            try
            {
                var allPackages = PackageInfo.GetAllRegisteredPackages();
                var info = allPackages.FirstOrDefault(pkg => string.Equals(pkg.name, package, StringComparison.OrdinalIgnoreCase));

                if (info == null)
                    return new ErrorResponse($"Package '{package}' is not installed.");

                var dependencies = info.dependencies.Select(d => new { name = d.name, version = d.version }).ToArray();

                return new SuccessResponse(
                    $"Package '{info.displayName}' ({info.name}@{info.version}).",
                    new
                    {
                        name = info.name,
                        version = info.version,
                        display_name = info.displayName,
                        description = info.description,
                        source = info.source.ToString(),
                        registry = PackageSourceSecurity.RegistryMetadata(info.source, info.registry),
                        resolved_path = info.resolvedPath,
                        author = info.author?.name,
                        dependencies,
                        dependency_count = dependencies.Length,
                    }
                );
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Failed to get package info: {e.Message}");
            }
        }

        // === list_registries ===
        private static object ListRegistries()
        {
            try
            {
                string manifestPath = GetManifestPath();
                if (!File.Exists(manifestPath))
                    return new ErrorResponse("Packages/manifest.json not found.");

                var manifest = ReadRegistryManifest(manifestPath, out _, out _);
                var registries = manifest["scopedRegistries"] as JArray ?? new JArray();

                var result = registries
                    .Select(r => new
                    {
                        name = r["name"]?.ToString(),
                        url = r["url"]?.ToString(),
                        scopes = (r["scopes"] as JArray)?.Select(s => s.ToString()).ToArray() ?? Array.Empty<string>(),
                    })
                    .ToArray();

                return new SuccessResponse(
                    $"Found {result.Length} scoped {(result.Length == 1 ? "registry" : "registries")}.",
                    new { registries = result, count = result.Length }
                );
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Failed to read registries: {e.Message}");
            }
        }

        private static bool SameRegistryUrl(string left, string right)
        {
            if (!Uri.TryCreate(left, UriKind.Absolute, out var a) || !Uri.TryCreate(right, UriKind.Absolute, out var b))
                return false;
            return string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.IdnHost, b.IdnHost, StringComparison.OrdinalIgnoreCase)
                && a.Port == b.Port
                && a.UserInfo == b.UserInfo
                && left.EndsWith("/", StringComparison.Ordinal) == right.EndsWith("/", StringComparison.Ordinal)
                && a.PathAndQuery == b.PathAndQuery
                && a.Fragment == b.Fragment;
        }

        // === add_registry ===
        private static object AddRegistry(ToolParams p)
        {
            CheckRegistryStringToken(p, "name");
            var nameResult = p.GetRequired("name", "'name' parameter is required for add_registry.");
            if (!nameResult.IsSuccess)
                return new ErrorResponse(nameResult.ErrorMessage);

            var urlResult = p.GetRequired("url", "'url' parameter is required for add_registry.");
            if (!urlResult.IsSuccess)
                return new ErrorResponse(urlResult.ErrorMessage);
            if (!PackageSourceSecurity.IsValidRegistryUrl(urlResult.Value))
                return new ErrorResponse("'url' must be an absolute HTTP or HTTPS registry URL with a valid host and port.");

            string[] scopes = p.GetStringArray("scopes", strict: true);
            if (scopes == null || scopes.Length == 0)
                return new ErrorResponse("'scopes' parameter is required (array of scope strings).");

            try
            {
                string manifestPath = GetManifestPath();
                if (!File.Exists(manifestPath))
                    return new ErrorResponse("Packages/manifest.json not found.");

                var manifest = ReadRegistryManifest(manifestPath, out Encoding manifestEncoding, out var snapshot);
                var registries = manifest["scopedRegistries"] as JArray;
                if (registries == null)
                {
                    registries = new JArray();
                    manifest["scopedRegistries"] = registries;
                }

                // Check for duplicate
                foreach (var reg in registries)
                {
                    if (
                        string.Equals(reg["name"]?.ToString(), nameResult.Value, StringComparison.OrdinalIgnoreCase)
                        || SameRegistryUrl(reg["url"]?.ToString(), urlResult.Value)
                    )
                    {
                        return new ErrorResponse($"A registry with name '{nameResult.Value}' or URL '{urlResult.Value}' already exists.");
                    }
                }

                var newRegistry = new JObject
                {
                    ["name"] = nameResult.Value,
                    ["url"] = urlResult.Value,
                    ["scopes"] = new JArray(scopes),
                };
                registries.Add(newRegistry);

                McpConfigurationHelper.WriteGuardedConfiguration(
                    manifestPath,
                    SourceTextFormat.Indent(manifest, manifestEncoding.GetString(snapshot)),
                    snapshot,
                    _beforeRegistryPublicationForTests,
                    manifestEncoding
                );
                return RegistryPublicationResult(
                    $"Added scoped registry '{nameResult.Value}'.",
                    new JObject
                    {
                        ["name"] = nameResult.Value,
                        ["url"] = urlResult.Value,
                        ["scopes"] = new JArray(scopes),
                    }
                );
            }
            catch (McpConfigurationHelper.ConfigurationConflictException)
            {
                return new ErrorResponse("Manifest changed before publication. Read it again before retrying.");
            }
            catch (McpConfigurationHelper.ConfigurationRecoveryException e)
            {
                return new ErrorResponse("manifest_recovery_required", new { message = e.Message, recovery_required = true });
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Failed to add registry: {e.Message}");
            }
        }

        // === remove_registry ===
        private static object RemoveRegistry(ToolParams p)
        {
            CheckRegistryStringToken(p, "name");
            CheckRegistryStringToken(p, "url");
            // A null CLR string becomes a String-typed JValue with a null payload.
            string name = (p.GetRaw("name") as JValue)?.Value?.ToString();
            string url = (p.GetRaw("url") as JValue)?.Value?.ToString();

            if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(url))
                return new ErrorResponse("Either 'name' or 'url' parameter is required for remove_registry.");

            try
            {
                string manifestPath = GetManifestPath();
                if (!File.Exists(manifestPath))
                    return new ErrorResponse("Packages/manifest.json not found.");

                var manifest = ReadRegistryManifest(manifestPath, out Encoding manifestEncoding, out var snapshot);
                var registries = manifest["scopedRegistries"] as JArray;
                if (registries == null || registries.Count == 0)
                    return new ErrorResponse("No scoped registries configured.");

                JToken toRemove = null;
                foreach (var reg in registries)
                {
                    bool nameMatch = name != null && string.Equals(reg["name"]?.ToString(), name, StringComparison.OrdinalIgnoreCase);
                    bool urlMatch = url != null && SameRegistryUrl(reg["url"]?.ToString(), url);
                    if (!nameMatch && !urlMatch)
                        continue;
                    if (toRemove != null || (name != null && !nameMatch) || (url != null && !urlMatch))
                        return new ErrorResponse("The supplied registry selectors must identify the same unique registry.");
                    toRemove = reg;
                }

                if (toRemove == null)
                {
                    string identifier = !string.IsNullOrEmpty(name) ? $"name '{name}'" : $"URL '{url}'";
                    return new ErrorResponse($"No registry found matching {identifier}.");
                }

                string removedName = toRemove["name"]?.ToString();
                registries.Remove(toRemove);

                if (registries.Count == 0)
                    manifest.Remove("scopedRegistries");

                McpConfigurationHelper.WriteGuardedConfiguration(
                    manifestPath,
                    SourceTextFormat.Indent(manifest, manifestEncoding.GetString(snapshot)),
                    snapshot,
                    _beforeRegistryPublicationForTests,
                    manifestEncoding
                );
                return RegistryPublicationResult($"Removed scoped registry '{removedName}'.", new JObject { ["name"] = removedName });
            }
            catch (McpConfigurationHelper.ConfigurationConflictException)
            {
                return new ErrorResponse("Manifest changed before publication. Read it again before retrying.");
            }
            catch (McpConfigurationHelper.ConfigurationRecoveryException e)
            {
                return new ErrorResponse("manifest_recovery_required", new { message = e.Message, recovery_required = true });
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Failed to remove registry: {e.Message}");
            }
        }

        private static object RegistryPublicationResult(string message, JObject data)
        {
            data["manifest_saved"] = true;
            data["manifest_path"] = "Packages/manifest.json";
            JObject resolution;
            try
            {
                resolution = JObject.FromObject(ResolvePackages());
            }
            catch
            {
                // Publication already completed. An unexpected receipt/observation failure
                // cannot turn it into a failed manifest mutation or authorize replay.
                resolution = JObject.FromObject(
                    new ErrorResponse("Resolution observation failed; native completion is unknown.", new { reason = "resolution_observation_failed" })
                );
            }
            data["resolution"] = resolution;
            string jobId = resolution["data"]?.Value<string>("job_id");
            data["recovery"] = new JObject
            {
                ["action"] = jobId == null ? "resolve_packages" : "status",
                ["job_id"] = jobId,
                ["guidance"] =
                    jobId == null
                        ? "Do not replay the registry mutation. Inspect native package activity and resolve receipts before explicitly requesting resolution only."
                        : "Do not replay the registry mutation or blindly repeat resolution. Query this resolve receipt and inspect native package activity; completion remains unknown.",
            };
            return new SuccessResponse(message + " Manifest saved; inspect the independent resolution result.", data);
        }

        // === embed_package ===
        private static object EmbedPackage(ToolParams p)
        {
            var packageResult = p.GetRequired("package", "'package' parameter is required for embed_package.");
            if (!packageResult.IsSuccess)
                return new ErrorResponse(packageResult.ErrorMessage);

            try
            {
                string package = PackageRecoveryIdentity.Parse(packageResult.Value).Normalized ?? packageResult.Value;
                if (!TryStartMutation("embed", package, p.Get("mutation_id"), false, out string jobId, out object error))
                    return error;

                return new PendingResponse(
                    $"Embedding package '{package}'. Use status action to check progress.",
                    pollIntervalSeconds: 3.0,
                    data: new
                    {
                        job_id = jobId,
                        operation = "embed",
                        package_ = package,
                    }
                );
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Failed to embed package: {e.Message}");
            }
        }

        // === resolve_packages ===
        private static object ResolvePackages(string id = null)
        {
            if (MutationRecoveryRequired || QueryRecoveryRequired)
                return new ErrorResponse("Package request completion is unknown.", new { reason = "recovery_required" });
            if (activeResolveId != null || ResolveHasPendingRequests())
                return new ErrorResponse("Another owned package Client request has not retired.", new { reason = "known_client_operation_pending" });
            if (!PackageJobManager.TryStartResolveJob(ResolveClock(), out var job, id))
                return new ErrorResponse(
                    "Could not store resolve intent in this Editor session; Resolve was not invoked.",
                    new { reason = "persistence_failed" }
                );
            activeResolveId = job.JobId;
            try
            {
                ResolveInvoker();
            }
            catch
            {
                PackageJobManager.FinishResolveInvocation(job, false, ResolveClock());
                return new ErrorResponse("Resolve invocation did not return normally; native completion remains unknown.", ResolveJobData(job));
            }
            finally
            {
                activeResolveId = null;
            }
            PackageJobManager.FinishResolveInvocation(job, true, ResolveClock());
            return new SuccessResponse(
                "Package resolution triggered; completion is unknown. This does not establish idleness or safe retry.",
                ResolveJobData(job)
            );
        }

        private static JObject ResolveJobData(PackageJob job)
        {
            var data = JObject.FromObject(PackageJobManager.ToSerializable(job));
            data["observations"] = CaptureResolveObservations();
            return data;
        }

        private sealed class ResolveSnapshotLimitException : Exception { }

        private static JArray ReadRegisteredResolveSnapshot()
        {
            var packages = PackageInfo.GetAllRegisteredPackages();
            if (packages == null)
                return null;
            if (packages.Length > 4096)
                throw new ResolveSnapshotLimitException();
            var rows = new JArray();
            foreach (var package in packages)
                rows.Add(
                    package == null
                        ? null
                        : new JObject
                        {
                            ["name"] = package.name,
                            ["version"] = package.version,
                            ["source"] = package.source.ToString(),
                        }
                );
            return rows;
        }

        private static JObject CaptureResolveSnapshot(long now)
        {
            var result = new JObject
            {
                ["status"] = "unavailable",
                ["reason"] = "snapshot_unavailable",
                ["observed_unix_ms"] = now,
            };
            try
            {
                var raw = ResolveSnapshotReader();
                if (raw == null)
                    return result;
                if (raw.Count > 4096)
                    throw new ResolveSnapshotLimitException();
                var names = new HashSet<string>(StringComparer.Ordinal);
                var rows = new List<(string Name, string Version, string Source)>();
                foreach (var token in raw)
                {
                    if (token is not JObject row)
                        return result;
                    string name = row["name"]?.Type == JTokenType.String ? (string)row["name"] : null;
                    string version = row["version"]?.Type == JTokenType.String ? (string)row["version"] : null;
                    string source = row["source"]?.Type == JTokenType.String ? (string)row["source"] : null;
                    if (
                        name == null
                        || name.Length > 214
                        || !Regex.IsMatch(name, @"\A[a-z0-9][a-z0-9._-]*\z")
                        || version == null
                        || version.Length > 80
                        || !Regex.IsMatch(version, @"\A[0-9][0-9A-Za-z+_.-]*\z")
                        || source is not ("Unknown" or "Registry" or "BuiltIn" or "Embedded" or "Local" or "LocalTarball" or "Git")
                        || !names.Add(name)
                    )
                        return result;
                    rows.Add((name, version, source));
                }
                var canonical = new StringBuilder();
                foreach (var row in rows.OrderBy(row => row.Name, StringComparer.Ordinal))
                {
                    canonical.Append(row.Name).Append('\n').Append(row.Version).Append('\n').Append(row.Source).Append('\n');
                    if (canonical.Length > 256 * 1024)
                        throw new ResolveSnapshotLimitException();
                }
                byte[] bytes = Encoding.UTF8.GetBytes(canonical.ToString());
                if (bytes.Length > 256 * 1024)
                    throw new ResolveSnapshotLimitException();
                using var sha = SHA256.Create();
                result["status"] = "observed";
                result["reason"] = "registered_metadata_only";
                result["count"] = rows.Count;
                result["digest"] = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            }
            catch (ResolveSnapshotLimitException)
            {
                result["reason"] = "snapshot_limit";
            }
            catch { /* Do not expose package paths, URLs or native exception bodies. */ }
            return result;
        }

        private static JObject CaptureResolveObservations()
        {
            long now = ResolveClock();
            var readiness = new JObject { ["status"] = "unknown", ["observed_unix_ms"] = now };
            try
            {
                var raw = ResolveReadinessReader();
                bool? compiling = raw?["is_compiling"]?.Type == JTokenType.Boolean ? (bool?)raw["is_compiling"] : null;
                bool? updating = raw?["is_updating"]?.Type == JTokenType.Boolean ? (bool?)raw["is_updating"] : null;
                readiness["is_compiling"] = compiling;
                readiness["is_updating"] = updating;
                readiness["status"] =
                    compiling == true || updating == true ? "blocked"
                    : compiling == false && updating == false ? "idle"
                    : "unknown";
            }
            catch { /* A failed global readiness observation cannot prove Resolve failed. */ }
            return new JObject
            {
                ["scope"] = "editor_global",
                ["completion_effect"] = "none",
                ["installed_snapshot"] = CaptureResolveSnapshot(now),
                ["readiness"] = readiness,
                ["registration"] = PackageJobManager.ResolveRegistration?.DeepClone(),
            };
        }

        // === ping ===
        private static object Ping()
        {
            var observations = CaptureResolveObservations();
            return new SuccessResponse(
                "Package manager observations captured; this does not establish resolve completion or idleness.",
                new
                {
                    unity_version = Application.unityVersion,
                    installed_package_count = observations["installed_snapshot"]?["count"],
                    is_compiling = observations["readiness"]?["is_compiling"],
                    is_updating = observations["readiness"]?["is_updating"],
                    native_coordination = new
                    {
                        tracked_mutation_active = HasNativeMutation,
                        tracked_query_active = HasNativeQuery,
                        recovery_required = MutationRecoveryRequired || QueryRecoveryRequired,
                        recovery_scope = MutationRecoveryRequired ? "editor"
                        : QueryRecoveryRequired ? "upm_client"
                        : "none",
                        recovery_action = MutationRecoveryRequired || QueryRecoveryRequired ? "inspect_native_work_then_restart_editor" : null,
                        resolve_lifetime = "trigger_only",
                        resolve_native_lifetime_supported = false,
                    },
                    observations,
                }
            );
        }

        // --- Helpers ---

        private static object CacheQueryResult(string jobId, object result)
        {
            // Query jobs share the same immutable identity/status contract as mutations.
            // Retain it after the native request is released and on every status retry.
            string operation = PendingSearchRequests.ContainsKey(jobId)
                ? "search_packages"
                : (string)PackageQueryJobStore.Get(jobId)?["data"]?["operation"] ?? "list_packages";
            var response = JObject.FromObject(result);
            var data = response["data"] as JObject ?? new JObject();
            data["job_id"] = jobId;
            data["operation"] = operation;
            data["status"] = (bool?)response["success"] == true ? "succeeded" : "failed";
            response["data"] = data;
            PendingListRequests.Remove(jobId);
            PendingSearchRequests.Remove(jobId);
            PersistNativeRequests();
            response = PackageQueryJobStore.Complete(jobId, operation, response);
            CompletedQueryResults[jobId] = response;
            CompletedQueryOrder.Enqueue(jobId);
            while (CompletedQueryOrder.Count > MaxCompletedQueries)
                CompletedQueryResults.Remove(CompletedQueryOrder.Dequeue());
            return response;
        }

        private static JObject ReadRegistryManifest(string path, out Encoding encoding, out byte[] bytes)
        {
            bytes = File.ReadAllBytes(path);
            var text = McpConfigurationHelper.DecodeConfiguration(bytes, out bool bom);
            encoding = new UTF8Encoding(bom, true);
            var manifest = TransportJson.ParseObject(text, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            var registries = manifest["scopedRegistries"];
            if (registries != null && registries.Type != JTokenType.Null && registries is not JArray)
                throw new FormatException("'scopedRegistries' must be an array; the manifest was not changed.");
            return manifest;
        }

        private static bool TryStartMutation(string operation, string package, string requestedId, bool force, out string id, out object error)
        {
            id = PackageJobManager.StartJob(operation, package, requestedId, force);
            if (id == null)
            {
                error = new ErrorResponse("Cannot retain the package mutation receipt; no native request was started.", new { reason = "persistence_failed" });
                return false;
            }
            if (!TryInvokeRequest(id, PendingRequests, () => MutationInvoker(operation, package), true, out Request request, out error))
                return false;
            RegisterCompletionCallback(id, request);
            return true;
        }

        private static bool TryInvokeRequest<T>(string id, Dictionary<string, T> pending, Func<T> invoke, bool mutation, out T request, out object error)
            where T : Request
        {
            request = null;
            error = null;
            pending.Add(id, null);
            string key = mutation ? MutationOwnerKey : QueryOwnerKey;
            try
            {
                SessionState.SetBool(key, true);
                if (!SessionState.GetBool(key, false))
                    throw new IOException("Package request ownership could not be stored.");
            }
            catch
            {
                pending.Remove(id);
                const string message = "Cannot retain package request ownership; no native request was started.";
                if (mutation)
                {
                    PackageJobManager.CompleteJob(id, false, message);
                    error = new ErrorResponse(message, PackageJobManager.ToSerializable(PackageJobManager.GetJob(id)));
                }
                else
                    error = CacheQueryResult(id, new ErrorResponse(message));
                return false;
            }
            try
            {
                request = invoke() ?? throw new InvalidOperationException("Package Client returned no request.");
                pending[id] = request;
                return true;
            }
            catch
            {
                // Entering Client without obtaining a handle gives no completion proof.
                pending.Remove(id);
                if (mutation)
                {
                    LostMutationOwner = true;
                    error = new ErrorResponse("Package request completion is unknown. Inspect its receipt before retrying.", PackageJobManager.LoseRequest(id));
                }
                else
                {
                    LostQueryOwner = true;
                    error = PackageQueryJobStore.LoseRequest(id);
                }
                return false;
            }
        }

        private static void RegisterCompletionCallback(string jobId, Request request)
        {
            void CheckCompletion()
            {
                if (!PendingRequests.ContainsKey(jobId) && !PendingListRequests.ContainsKey(jobId) && !PendingSearchRequests.ContainsKey(jobId))
                {
                    EditorApplication.update -= CheckCompletion;
                    return;
                }

                if (!request.IsCompleted)
                    return;

                EditorApplication.update -= CheckCompletion;
                if (request is ListRequest listRequest)
                    CheckListRequest(jobId, listRequest);
                else if (request is SearchRequest searchRequest)
                    CheckSearchRequest(jobId, searchRequest);
                else
                    FinalizeRequest(jobId, request);
            }

            EditorApplication.update += CheckCompletion;
        }

        private static void FinalizeRequest(string jobId, Request request)
        {
            PendingRequests.Remove(jobId);
            PersistNativeRequests();

            if (request.Status == StatusCode.Failure)
            {
                PackageJobManager.CompleteJob(jobId, false, error: request.Error?.message ?? "Unknown package manager error");
                return;
            }

            string version = null;
            string name = null;

            if (request is AddRequest addReq && addReq.Result != null)
            {
                version = addReq.Result.version;
                name = addReq.Result.name;
            }
            else if (request is EmbedRequest embedReq && embedReq.Result != null)
            {
                version = embedReq.Result.version;
                name = embedReq.Result.name;
            }

            PackageJobManager.CompleteJob(jobId, true, version: version, name: name);
        }

        private static void CheckRegistryStringToken(ToolParams p, string key)
        {
            JToken token = p.GetRaw(key);
            // The default Command JSON parser represents ISO string names/selectors as Date tokens.
            if (token != null && token.Type != JTokenType.Null && token.Type != JTokenType.String && token.Type != JTokenType.Date)
                throw new ArgumentException($"'{key}' must be a string.");
        }

        private static string GetManifestPath()
        {
            return GetContainedManifestPath(_registryDataPathForTests?.Invoke() ?? Application.dataPath);
        }

        private static string GetContainedManifestPath(string dataPath)
        {
            string projectRoot = Path.GetFullPath(Path.Combine(dataPath, ".."));
            return SafePathUtility.ResolveWithinRoot(projectRoot, Path.Combine("Packages", "manifest.json"));
        }

        private static string TruncateDescription(string description, int maxLength = 200)
        {
            if (string.IsNullOrEmpty(description) || description.Length <= maxLength)
                return description;

            return description.Substring(0, maxLength) + "...";
        }

        internal static (bool isValid, string warning, string normalized) ValidatePackageIdentifier(string package)
        {
            if (string.IsNullOrWhiteSpace(package))
                return (false, "Package identifier cannot be empty.", null);
            if (PackageSourceSecurity.HasCredentials(package))
                return (false, "Package sources must not contain credentials or unsupported URL queries.", null);

            var parsed = PackageRecoveryIdentity.Parse(package);
            return parsed.Kind switch
            {
                PackageIdentifierKind.Git => (
                    true,
                    "Installing from git URL. Ensure this is a trusted source — git packages execute code on import.",
                    parsed.Normalized
                ),
                PackageIdentifierKind.File => (true, "Installing from local path. Ensure this path contains trusted package code.", parsed.Normalized),
                PackageIdentifierKind.Registry => (true, null, parsed.Normalized),
                _ => (false, $"'{package}' is not a valid package identifier. Expected format: com.company.package or com.company.package@version.", null),
            };
        }

        private static string[] GetDependentPackages(string packageName)
        {
            try
            {
                string name = PackageJobManager.ExtractPackageName(packageName);

                var allPackages = PackageInfo.GetAllRegisteredPackages();
                return allPackages
                    .Where(pkg => pkg.dependencies.Any(d => string.Equals(d.name, name, StringComparison.OrdinalIgnoreCase)))
                    .Select(pkg => pkg.name)
                    .ToArray();
            }
            catch
            {
                return null;
            }
        }
    }
}
