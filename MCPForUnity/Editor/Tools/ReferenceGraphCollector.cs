using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Tools
{
    /// <summary>Read-only, paged native evidence. Persistent user state belongs to the server.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class ReferenceGraphCollector
    {
        internal sealed class InvalidInventorySnapshotException : InvalidOperationException
        {
            internal InvalidInventorySnapshotException(string message)
                : base(message) { }
        }

        private static ReferenceGraphInventories inventories = new();
        private static string dependencyGuid;
        private static string dependencyToken;
        private static string[] dependencies;
        internal static Func<string, Hash128> DependencyPageHash = AssetDatabase.GetAssetDependencyHash;
        private static string dependencyEpoch;
        private static long dependencyRevision;
        private static double dependencyUsed;
        private static UnityEngine.Object addressableSettings;
        private static string addressableEpoch;
        private static long addressableRevision = -1;
        private static double addressableUsed;
        private static double nextSweep;
        private static bool cleanupScheduled;
        private static EventInfo addressableEvent;
        private static Delegate addressableObserver;
        private static int addressableCatalogChanged;
        private static readonly HashSet<string> pendingAddressableEntries = new(StringComparer.Ordinal);
        private static string addressableObservationError;
        private static ReferenceGraphIgnoreRules ignoreRules;
        private const string IgnoreRevisionKey = "MCP.ReferenceGraph.IgnoreRevision.v1";
        private static long ignoreLastRevision;
        private static Dictionary<string, string> ignoreCandidates;
        private static string ignoreCandidateEpoch;
        private static readonly HashSet<string> pendingIgnorePaths = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> SerializedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".asset",
            ".prefab",
            ".unity",
            ".mat",
            ".controller",
            ".overrideController",
            ".playable",
            ".anim",
        };

        internal static bool Admitted(string path)
        {
            if (
                string.IsNullOrEmpty(path)
                || path.Contains('\\')
                || path.Contains(':')
                || path.Any(char.IsControl)
                || !(path.StartsWith("Assets/", StringComparison.Ordinal) || path.StartsWith("Packages/", StringComparison.Ordinal))
            )
                return false;
            string[] segments = path.Split('/');
            if (segments.Any(part => string.IsNullOrEmpty(part) || part.StartsWith(".", StringComparison.Ordinal) || part == ".."))
                return false;
            return true;
        }

        internal static JObject Handle(JObject request) => HandleCore(request, null);

        internal static JObject HandleWithStatus(JObject request, JObject priorStatus) => HandleCore(request, priorStatus);

        internal static async Task<JObject> HandleWithStatusAsync(JObject request, JObject priorStatus, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!ToolConsentThread.IsMainThread)
                throw new InvalidOperationException("Reference collection requires the Editor thread.");
            JObject before = priorStatus ?? Handle(new JObject { ["action"] = "status" });
            string verified = null;
            try
            {
                if (!EditorApplication.isCompiling && !EditorApplication.isUpdating)
                {
                    string epoch = ReferenceGraphJournal.Epoch;
                    long revision = ReferenceGraphJournal.Revision;
                    ReferenceGraphIgnoreRules rules = IgnoreRules(true);
                    bool Current()
                    {
                        FlushPendingChanges();
                        return ReferenceEquals(ignoreRules, rules)
                            && epoch == ReferenceGraphJournal.Epoch
                            && revision == ReferenceGraphJournal.Revision
                            && !EditorApplication.isCompiling
                            && !EditorApplication.isUpdating;
                    }
                    verified = await rules.ValidateCurrentAsync(epoch, revision, Current, token);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Failed or stale proof cannot authorize cached evidence.
            }
            token.ThrowIfCancellationRequested();
            JObject checkedStatus = Handle(new JObject { ["action"] = "status" });
            bool valid =
                verified != null
                && checkedStatus.Value<string>("ignore_state") == "available"
                && JToken.DeepEquals(before["epoch"], checkedStatus["epoch"])
                && JToken.DeepEquals(before["revision"], checkedStatus["revision"])
                && JToken.DeepEquals(before["ignore_revision"], checkedStatus["ignore_revision"]);
            checkedStatus["ignore_current_verified"] = valid;
            if (valid)
                checkedStatus["ignore_snapshot_digest"] = verified;
            return checkedStatus;
        }

        internal static async Task<JObject> HandleAsync(JObject request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!ToolConsentThread.IsMainThread)
                throw new InvalidOperationException("Reference collection requires the Editor thread.");
            string action = request.Value<string>("action");
            if (action == "status" && request.Value<bool?>("validate_ignore_current") == true)
                return await HandleWithStatusAsync(request, null, token);
            var guard = request["asset_guard"] as JObject;
            if (action != "inventory" && action != "dependencies" && action != "ignore_rules" && !(action == "source" && guard != null))
                return Handle(request);
            // Establish ordinary observation/idle fences before any native census is queued.
            Handle(new JObject { ["action"] = "status" });
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
                throw new InvalidOperationException("The Editor is importing or compiling; retry collection when idle.");
            if (guard != null && (action == "dependencies" || action == "source"))
            {
                Func<bool> guardCurrent = await ValidateAssetGuardAsync(guard, ValidateGuid(request), token);
                if (guardCurrent == null || !guardCurrent())
                    return new JObject { ["asset_guard_current"] = false };
                if (action == "source")
                {
                    JObject result = Source(request);
                    token.ThrowIfCancellationRequested();
                    result["asset_guard_current"] = true;
                    return result;
                }
            }
            int pageSize = Integer(request, "page_size", 128, 1, 1000);
            int offset = Integer(request, "offset", 0, 0, int.MaxValue);
            string epoch = ReferenceGraphJournal.Epoch;
            long revision = ReferenceGraphJournal.Revision;
            bool Current()
            {
                FlushPendingChanges();
                return epoch == ReferenceGraphJournal.Epoch
                    && revision == ReferenceGraphJournal.Revision
                    && !EditorApplication.isCompiling
                    && !EditorApplication.isUpdating;
            }
            async Task<JObject> ReadIgnoreRules()
            {
                ReferenceGraphIgnoreRules rules = IgnoreRules(true);
                bool IgnoreCurrent() => Current() && ReferenceEquals(ignoreRules, rules) && ignoreCandidateEpoch == epoch;
                return await rules.RulesAsync(
                    request,
                    Integer(request, "page_size", 128, 1, 1000),
                    epoch,
                    revision,
                    DiscoverIgnoreCandidates,
                    IgnoreCurrent,
                    token
                );
            }
            if (action == "inventory" || action == "ignore_rules")
            {
                if (request["snapshot"] != null || offset != 0)
                    return action == "ignore_rules" ? await ReadIgnoreRules() : Handle(request);
                if (action == "ignore_rules" && ignoreCandidates != null && ignoreCandidateEpoch == epoch)
                    return await ReadIgnoreRules();
                inventories.ReleaseExpired(epoch, EditorApplication.timeSinceStartup);
                if (inventories.Current == null || inventories.Current.Revision != revision)
                {
                    ReferenceGraphPreparation.Snapshot snapshot = await ReferenceGraphPreparation.Acquire(
                        "inventory:" + epoch + ":" + revision,
                        () => new ReferenceGraphPreparation("inventory", () => AssetDatabase.FindAssets(""), value => value, Current),
                        token
                    );
                    token.ThrowIfCancellationRequested();
                    if (!Current())
                        throw new InvalidInventorySnapshotException("Inventory source changed during preparation; restart the census.");
                    inventories.Publish(snapshot.Items, snapshot.Token, epoch, revision, EditorApplication.timeSinceStartup);
                }
                inventories.Current.LastUsed = EditorApplication.timeSinceStartup;
                if (action == "ignore_rules")
                {
                    ReferenceGraphIgnoreRules rules = IgnoreRules();
                    string[] source = inventories.Current.Items;
                    bool IgnoreCurrent() => Current() && ReferenceEquals(ignoreRules, rules) && ignoreCandidateEpoch == epoch;
                    await ReferenceGraphPreparation.Acquire(
                        "ignore_rules:" + epoch + ":" + revision,
                        () =>
                        {
                            Dictionary<string, string> discovered = BaseIgnoreCandidates();
                            return new ReferenceGraphPreparation(
                                "ignore_rules",
                                () => (string[])source.Clone(),
                                guid =>
                                {
                                    AddIgnoreParents(discovered, AssetDatabase.GUIDToAssetPath(guid));
                                    return null;
                                },
                                IgnoreCurrent
                            )
                            {
                                Publish = () => ignoreCandidates = discovered,
                            };
                        },
                        token
                    );
                    token.ThrowIfCancellationRequested();
                    if (!IgnoreCurrent())
                        throw new InvalidOperationException("Ignore source changed during preparation; restart collection.");
                    return await ReadIgnoreRules();
                }
                var page = (JObject)request.DeepClone();
                page["snapshot"] = inventories.Current.Token;
                return Handle(page);
            }
            string guid = ValidateGuid(request);
            await PrepareDependenciesAsync(request, guid, offset, epoch, revision, Current, token);
            if (guard == null)
                return Handle(request);
            // Preparation can span Editor frames. Revalidate path, revision and ignore proof before building a page.
            Func<bool> pageCurrent = await ValidateAssetGuardAsync(guard, guid, token);
            if (pageCurrent == null || !pageCurrent())
                return new JObject { ["asset_guard_current"] = false };
            JObject pageResult = Dependencies(request, pageSize);
            token.ThrowIfCancellationRequested();
            pageResult["asset_guard_current"] = true;
            return pageResult;
        }

        private static async Task PrepareDependenciesAsync(
            JObject request,
            string guid,
            int offset,
            string epoch,
            long revision,
            Func<bool> current,
            CancellationToken token
        )
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            string currentToken = guid + ":" + epoch + ":" + revision;
            if (
                !Admitted(path)
                || AssetDatabase.IsValidFolder(path)
                || (request["snapshot"] != null && request.Value<string>("snapshot") != currentToken)
                || (request["snapshot"] == null && offset != 0)
                || (dependencies != null && dependencyGuid == guid && dependencyToken == currentToken)
            )
                return;
            ReferenceGraphPreparation.Snapshot prepared = await ReferenceGraphPreparation.Acquire(
                "dependencies:" + currentToken,
                () =>
                    new ReferenceGraphPreparation(
                        "dependencies",
                        () => AssetDatabase.GetDependencies(path, false),
                        target => target != path && Admitted(target) ? AssetDatabase.AssetPathToGUID(target) : null,
                        current
                    ),
                token
            );
            token.ThrowIfCancellationRequested();
            if (!current())
                throw new InvalidOperationException("Dependency source changed during preparation; restart this asset.");
            dependencies = prepared.Items;
            dependencyGuid = guid;
            dependencyEpoch = epoch;
            dependencyRevision = revision;
            dependencyToken = currentToken;
            dependencyUsed = EditorApplication.timeSinceStartup;
        }

        private static async Task<Func<bool>> ValidateAssetGuardAsync(JObject guard, string guid, CancellationToken token)
        {
            string epoch = guard.Value<string>("epoch");
            long revision = guard.Value<long>("revision");
            ReferenceGraphIgnoreRules observedRules = null;
            long generation = 0;
            bool Current()
            {
                FlushPendingChanges();
                bool current =
                    epoch == ReferenceGraphJournal.Epoch
                    && revision == ReferenceGraphJournal.Revision
                    && !EditorApplication.isCompiling
                    && !EditorApplication.isUpdating
                    && string.Equals(AssetDatabase.GUIDToAssetPath(guid), guard.Value<string>("path"), StringComparison.Ordinal);
                if (!current || observedRules == null)
                    return current;
                if (!ReferenceEquals(ignoreRules, observedRules))
                    return false;
                observedRules.Status(epoch, revision);
                return observedRules.Revision == generation;
            }
            if (!Current())
                return null;
            string digest = guard.Value<string>("ignore_digest");
            if (digest != null)
            {
                try
                {
                    observedRules = IgnoreRules(true);
                    generation = observedRules.Revision;
                    if (await observedRules.ValidateCurrentAsync(epoch, revision, Current, token) != digest)
                        return null;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    return null;
                }
            }
            token.ThrowIfCancellationRequested();
            return Current() ? Current : null;
        }

        private static JObject HandleCore(JObject request, JObject priorStatus)
        {
            if (!ToolConsentThread.IsMainThread)
                throw new InvalidOperationException("Reference collection requires the Editor thread.");
            ReferenceGraphJournal.Activate();
            FlushPendingChanges();
            Type addressables = Type.GetType("UnityEditor.AddressableAssets.Settings.AddressableAssetSettings, Unity.Addressables.Editor");
            if (addressables != null && addressableObserver == null && addressableObservationError == null)
            {
                try
                {
                    // Cover edits made while this domain had no active observer.
                    ObserveAddressables(addressables.Assembly);
                    ReferenceGraphJournal.RecordCatalogChange();
                }
                catch (Exception error)
                {
                    addressableObservationError = error.GetBaseException().GetType().Name;
                }
            }
            ReleaseExpired();
            ScheduleCleanup();
            string action = request.Value<string>("action") ?? "status";
            int count = Integer(request, "page_size", 128, 1, 1000);
            if (action == "status")
            {
                if (request.Value<bool?>("validate_ignore_current") == true)
                {
                    JObject before = priorStatus ?? Status();
                    string verified = null;
                    try
                    {
                        if (!EditorApplication.isCompiling && !EditorApplication.isUpdating)
                            verified = IgnoreRules(true).ValidateCurrent(ReferenceGraphJournal.Epoch, ReferenceGraphJournal.Revision);
                    }
                    catch (Exception)
                    {
                        // A failed proof is never authorization to serve cached results.
                    }
                    JObject checkedStatus = Status();
                    bool valid =
                        verified != null
                        && checkedStatus.Value<string>("ignore_state") == "available"
                        && JToken.DeepEquals(before["epoch"], checkedStatus["epoch"])
                        && JToken.DeepEquals(before["revision"], checkedStatus["revision"])
                        && JToken.DeepEquals(before["ignore_revision"], checkedStatus["ignore_revision"]);
                    checkedStatus["ignore_current_verified"] = valid;
                    if (valid)
                        checkedStatus["ignore_snapshot_digest"] = verified;
                    return checkedStatus;
                }
                return Status();
            }
            if (action == "changes")
                return ReferenceGraphJournal.Read(request.Value<string>("epoch"), request.Value<long?>("after") ?? 0, count);
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
                throw new InvalidOperationException("The Editor is importing or compiling; retry collection when idle.");
            if (request["asset_guard"] is JObject guard && (action == "dependencies" || action == "source"))
            {
                bool current = AssetGuardCurrent(guard, ValidateGuid(request));
                JObject result =
                    !current ? new JObject()
                    : action == "dependencies" ? Dependencies(request, count)
                    : Source(request);
                result["asset_guard_current"] = current;
                return result;
            }
            switch (action)
            {
                case "inventory":
                    return Inventory(request, count, refresh: true);
                case "ignore_rules":
                    return IgnoreRules(true).Rules(request, count, ReferenceGraphJournal.Epoch, ReferenceGraphJournal.Revision, DiscoverIgnoreCandidates);
                case "ignore_source":
                    return IgnoreRules(true).Source(request, ReferenceGraphJournal.Epoch, ReferenceGraphJournal.Revision);
                case "asset":
                    string path = request.Value<string>("path");
                    if (path != null && !Admitted(path))
                        throw new ArgumentException("Asset resolution requires an admitted project path.");
                    return Describe(path == null ? ValidateGuid(request) : AssetDatabase.AssetPathToGUID(path));
                case "assets":
                    return DescribePaths(request);
                case "dependencies":
                    return Dependencies(request, count);
                case "source":
                    return Source(request);
                case "compilation":
                    return CompilationBindings(request);
                case "probe":
                    return Probe(request);
                case "copy_destination":
                    string source = request.Value<string>("path");
                    if (!Admitted(source) || !source.StartsWith("Assets/", StringComparison.Ordinal))
                        throw new ArgumentException("Copy preparation requires an admitted asset path.");
                    AssetPathUtility.GetFullAssetPath(source);
                    string destination = AssetDatabase.GenerateUniqueAssetPath(source);
                    AssetPathUtility.GetFullAssetPath(destination);
                    return new JObject
                    {
                        ["path"] = destination,
                        ["epoch"] = ReferenceGraphJournal.Epoch,
                        ["revision"] = ReferenceGraphJournal.Revision,
                    };
                default:
                    throw new ArgumentException("Unknown reference collection action.");
            }
        }

        internal static JObject ObserveStatus()
        {
            if (!ToolConsentThread.IsMainThread)
                throw new InvalidOperationException("Reference collection requires the Editor thread.");
            JObject compilation = ReferenceGraphCompilation.PeekStatus();
            bool ignoreCurrent =
                ignoreRules?.HasCurrentObservation == true && ignoreCandidateEpoch == ReferenceGraphJournal.Epoch && pendingIgnorePaths.Count == 0;
            return new JObject
            {
                ["observe_only"] = true,
                ["instance_id"] = ReferenceGraphJournal.InstanceId,
                ["project_id"] = ProjectIdentityUtility.GetProjectHash(),
                ["epoch"] = ReferenceGraphJournal.Epoch,
                ["revision"] = ReferenceGraphJournal.Revision,
                ["compiling"] = EditorApplication.isCompiling,
                ["importing"] = EditorApplication.isUpdating,
                ["compilation_failed"] = EditorUtility.scriptCompilationFailed,
                ["compilation_context"] = compilation,
                ["native_inputs_observed"] =
                    ReferenceGraphJournal.Active
                    && compilation.Value<string>("state") == "available"
                    && Volatile.Read(ref addressableCatalogChanged) == 0
                    && pendingAddressableEntries.Count == 0
                    && addressableObservationError == null
                    && (
                        addressableObserver != null
                        || Type.GetType("UnityEditor.AddressableAssets.Settings.AddressableAssetSettings, Unity.Addressables.Editor") == null
                    ),
                ["ignore_state"] = ignoreCurrent ? "available" : "not_observed",
                ["ignore_revision"] = ignoreRules?.Revision,
            };
        }

        private static JObject Status()
        {
            JObject result = new JObject
            {
                ["ignore_current_validation"] = 1,
                ["asset_guard_version"] = 1,
                ["asset_batch_version"] = 1,
                ["preparation_version"] = 1,
                ["preparation"] = ReferenceGraphPreparation.Status(),
                ["instance_id"] = ReferenceGraphJournal.InstanceId,
                ["project_id"] = ProjectIdentityUtility.GetProjectHash(),
                ["epoch"] = ReferenceGraphJournal.Epoch,
                ["revision"] = ReferenceGraphJournal.Revision,
                ["compiling"] = EditorApplication.isCompiling,
                ["importing"] = EditorApplication.isUpdating,
                ["compilation_failed"] = EditorUtility.scriptCompilationFailed,
                ["compilation_context"] = ReferenceGraphCompilation.Status(),
                ["unity_version"] = Application.unityVersion,
                ["addressables_event_error"] = addressableObservationError,
                ["scope"] = "Assets and Packages; collection exclusions belong to the requesting user's graph policy",
            };
            try
            {
                result.Merge(IgnoreRules().Status(ReferenceGraphJournal.Epoch, ReferenceGraphJournal.Revision));
            }
            catch (Exception error)
            {
                result["ignore_revision"] = ignoreRules?.Revision ?? ignoreLastRevision;
                result["ignore_state"] = "unavailable";
                result["ignore_watchers"] = false;
                result["ignore_error"] = error.GetType().Name;
            }
            return result;
        }

        private static ReferenceGraphIgnoreRules IgnoreRules(bool validatePackages = false)
        {
            if (ignoreRules == null)
            {
                long.TryParse(SessionState.GetString(IgnoreRevisionKey, "0"), out long previous);
                ignoreLastRevision = Math.Max(ignoreLastRevision, Math.Max(0, previous)) + 1;
                ignoreRules = new ReferenceGraphIgnoreRules(Path.GetDirectoryName(Application.dataPath), ignoreLastRevision);
                AssemblyReloadEvents.beforeAssemblyReload += ReleaseIgnoreRules;
                EditorApplication.quitting += ReleaseIgnoreRules;
            }
            if (ignoreCandidateEpoch != ReferenceGraphJournal.Epoch)
            {
                ignoreCandidates = null;
                ignoreCandidateEpoch = ReferenceGraphJournal.Epoch;
                ignoreRules.Invalidate();
            }
            if (ignoreCandidates != null && pendingIgnorePaths.Count != 0)
            {
                int before = ignoreCandidates.Count;
                foreach (string path in pendingIgnorePaths)
                    AddIgnoreParents(ignoreCandidates, path);
                pendingIgnorePaths.Clear();
                if (before != ignoreCandidates.Count)
                    ignoreRules.Invalidate();
            }
            if (validatePackages && ignoreCandidates != null)
                RefreshIgnorePackages();
            return ignoreRules;
        }

        private static void RefreshIgnorePackages()
        {
            string[] packages = ignoreCandidates
                .Keys.Where(path => path.StartsWith("Packages/", StringComparison.Ordinal) && path.Count(value => value == '/') == 2)
                .ToArray();
            foreach (string candidate in packages)
            {
                string assetRoot = candidate.Substring(0, candidate.Length - "/.gitignore".Length);
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(assetRoot);
                string current =
                    package == null
                        ? null
                        : SafePathUtility.ResolveWithinRoot(ResolveRegisteredPackagePath(assetRoot, package.assetPath, package.resolvedPath), ".gitignore");
                if (current == ignoreCandidates[candidate])
                    continue;
                ignoreRules.Invalidate();
                foreach (string path in ignoreCandidates.Keys.Where(path => path.StartsWith(assetRoot + "/", StringComparison.Ordinal)).ToArray())
                {
                    if (current == null)
                        ignoreCandidates.Remove(path);
                    else
                        ignoreCandidates[path] = SafePathUtility.ResolveWithinRoot(Path.GetDirectoryName(current), path.Substring(assetRoot.Length + 1));
                }
            }
        }

        internal static void ObserveIgnorePaths(IEnumerable<string> paths)
        {
            if (ignoreRules != null)
                foreach (string path in paths)
                    pendingIgnorePaths.Add(path);
        }

        private static Dictionary<string, string> DiscoverIgnoreCandidates()
        {
            if (ignoreCandidates == null)
            {
                // Use the same GUID census as inventory; never walk the filesystem
                // or perform another whole-project query on ordinary status/imports.
                inventories.ReleaseExpired(ReferenceGraphJournal.Epoch, EditorApplication.timeSinceStartup);
                if (inventories.Current == null)
                    Inventory(new JObject(), 1);
                Dictionary<string, string> discovered = BaseIgnoreCandidates();
                foreach (string guid in inventories.Current.Items)
                    AddIgnoreParents(discovered, AssetDatabase.GUIDToAssetPath(guid));
                ignoreCandidates = discovered;
            }
            foreach (string path in pendingIgnorePaths)
                AddIgnoreParents(ignoreCandidates, path);
            pendingIgnorePaths.Clear();
            return new Dictionary<string, string>(ignoreCandidates, StringComparer.Ordinal);
        }

        private static Dictionary<string, string> BaseIgnoreCandidates()
        {
            string projectRoot = Path.GetDirectoryName(Application.dataPath);
            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [".gitignore"] = SafePathUtility.ResolveWithinRoot(projectRoot, ".gitignore"),
                ["Assets/.gitignore"] = SafePathUtility.ResolveWithinRoot(Application.dataPath, ".gitignore"),
                ["Packages/.gitignore"] = SafePathUtility.ResolveWithinRoot(projectRoot, "Packages/.gitignore"),
            };
        }

        private static void AddIgnoreParents(Dictionary<string, string> candidates, string path)
        {
            if (!Admitted(path))
                return;
            string parent = AssetDatabase.IsValidFolder(path) ? path : path.Substring(0, path.LastIndexOf('/'));
            while (parent.Length != 0)
            {
                string logical = parent + "/.gitignore";
                if (!candidates.ContainsKey(logical))
                {
                    string physical;
                    if (parent.StartsWith("Packages/", StringComparison.Ordinal))
                    {
                        var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(parent);
                        if (package == null)
                            throw new InvalidOperationException("Ignore package root cannot be resolved.");
                        string root = ResolveRegisteredPackagePath(package.assetPath, package.assetPath, package.resolvedPath);
                        physical = SafePathUtility.ResolveWithinRoot(root, logical.Substring(package.assetPath.Length + 1));
                    }
                    else
                        physical = SafePathUtility.ResolveWithinRoot(Path.GetDirectoryName(Application.dataPath), logical);
                    candidates.Add(logical, physical);
                }
                int separator = parent.LastIndexOf('/');
                parent = separator < 0 ? "" : parent.Substring(0, separator);
            }
        }

        private static void ReleaseIgnoreRules()
        {
            if (ignoreRules != null)
            {
                ignoreLastRevision = ignoreRules.Revision;
                SessionState.SetString(IgnoreRevisionKey, ignoreRules.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            ignoreRules?.Dispose();
            ignoreRules = null;
            ignoreCandidates = null;
            ignoreCandidateEpoch = null;
            pendingIgnorePaths.Clear();
            AssemblyReloadEvents.beforeAssemblyReload -= ReleaseIgnoreRules;
            EditorApplication.quitting -= ReleaseIgnoreRules;
        }

        private static int Integer(JObject request, string key, int fallback, int min, int max)
        {
            JToken token = request[key];
            if (token == null)
                return fallback;
            if (token.Type != JTokenType.Integer || !int.TryParse(token.ToString(), out int result) || result < min || result > max)
                throw new ArgumentException(key + " is outside the supported page range.");
            return result;
        }

        private static string ValidateGuid(JObject request)
        {
            string guid = request.Value<string>("guid");
            if (!IsAssetGuid(guid))
                throw new ArgumentException("A lowercase Unity asset GUID is required.");
            return guid;
        }

        private static bool IsAssetGuid(string guid) => guid != null && guid.Length == 32 && guid.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));

        private static JObject Inventory(JObject request, int count, bool refresh = false)
        {
            int offset = Integer(request, "offset", 0, 0, int.MaxValue);
            string token = request.Value<string>("snapshot");
            string epoch = ReferenceGraphJournal.Epoch;
            long revision = ReferenceGraphJournal.Revision;
            double now = EditorApplication.timeSinceStartup;
            ReferenceGraphInventories.Version inventory;
            if (token == null)
            {
                if (offset != 0)
                    throw new InvalidInventorySnapshotException("Inventory continuation requires its snapshot.");
                inventories.ReleaseExpired(epoch, now);
                inventory = inventories.Current;
                if (inventory == null || (refresh && inventory.Revision != revision))
                {
                    string[] items = AssetDatabase.FindAssets("");
                    Array.Sort(items, StringComparer.Ordinal);
                    inventories.Publish(items, Guid.NewGuid().ToString("N"), epoch, revision, now);
                    inventory = inventories.Current;
                }
            }
            else
            {
                inventory = inventories.Find(token, epoch, now);
                if (inventory == null)
                    throw new InvalidInventorySnapshotException("Inventory snapshot expired; restart the census.");
            }
            if (offset > inventory.Items.Length)
                throw new InvalidInventorySnapshotException("Inventory offset is past the snapshot.");
            var rows = new JArray();
            int end = offset + Math.Min(count, inventory.Items.Length - offset);
            for (int i = offset; i < end; i++)
            {
                JObject row = Describe(inventory.Items[i]);
                if (row.Value<bool>("present"))
                    rows.Add(row);
            }
            inventory.LastUsed = EditorApplication.timeSinceStartup;
            ScheduleCleanup();
            return new JObject
            {
                ["snapshot"] = inventory.Token,
                ["epoch"] = inventory.Epoch,
                ["revision"] = inventory.Revision,
                ["assets"] = rows,
                ["next_offset"] = end < inventory.Items.Length ? (JToken)end : JValue.CreateNull(),
            };
        }

        private static JObject DescribePaths(JObject request)
        {
            if (
                !(request["paths"] is JArray paths)
                || paths.Count < 1
                || paths.Count > 32
                || paths.Any(path => path.Type != JTokenType.String || !Admitted((string)path))
            )
                throw new ArgumentException("Asset descriptions require 1 to 32 admitted project paths.");
            var assets = new JArray();
            foreach (string path in paths.Values<string>())
                assets.Add(new JObject { ["path"] = path, ["asset"] = Describe(AssetDatabase.AssetPathToGUID(path)) });
            return new JObject { ["assets"] = assets };
        }

        private static JObject Describe(string guid)
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            bool present = Admitted(path) && !AssetDatabase.IsValidFolder(path);
            var row = new JObject { ["guid"] = guid, ["present"] = present };
            if (!present)
                return row;
            row["path"] = path;
            row["kind"] = path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ? "script" : "asset";
            row["identity_coverage"] = "main_type_only";
            try
            {
                row["main_type"] = AssetDatabase.GetMainAssetTypeAtPath(path)?.FullName;
            }
            catch (Exception error)
            {
                row["identity_error"] = error.GetBaseException().GetType().Name;
            }
            row["source_format"] =
                row.Value<string>("kind") == "script" ? "csharp"
                : SerializedExtensions.Contains(Path.GetExtension(path)) ? "unity_yaml"
                : "none";
            var keys = new JArray();
            int resources = path.LastIndexOf("/Resources/", StringComparison.Ordinal);
            if (resources >= 0)
            {
                string key = path.Substring(resources + "/Resources/".Length);
                string extension = Path.GetExtension(key);
                keys.Add(new JObject { ["scheme"] = "resources", ["value"] = key.Substring(0, key.Length - extension.Length) });
            }
            row["keys"] = keys;
            AddAddressableKeys(row, guid, keys);
            return row;
        }

        private static void AddAddressableKeys(JObject row, string guid, JArray keys)
        {
            Type defaults = Type.GetType("UnityEditor.AddressableAssets.AddressableAssetSettingsDefaultObject, Unity.Addressables.Editor");
            if (defaults == null)
            {
                row["addressables"] = "not_installed";
                return;
            }
            row["addressables_version"] = defaults.Assembly.GetName().Version.ToString();
            try
            {
                object settings = ReadAddressableSettings(defaults);
                row["addressables"] = settings == null ? "not_configured" : "available";
                if (settings == null)
                    return;
                MethodInfo find = settings.GetType().GetMethod("FindAssetEntry", new[] { typeof(string), typeof(bool) });
                if (find == null)
                    throw new MissingMethodException("FindAssetEntry(guid, includeImplicit)");
                object entry = find.Invoke(settings, new object[] { guid, true });
                if (entry == null)
                    return;
                string address = (string)entry.GetType().GetProperty("address").GetValue(entry);
                keys.Add(new JObject { ["scheme"] = "addressables", ["value"] = address });
                keys.Add(new JObject { ["scheme"] = "addressables", ["value"] = guid });
                foreach (object label in (IEnumerable)entry.GetType().GetProperty("labels").GetValue(entry))
                    keys.Add(new JObject { ["scheme"] = "addressables_label", ["value"] = (string)label });
            }
            catch (Exception error)
            {
                row["addressables"] = "unavailable";
                row["addressables_error"] = error.GetBaseException().GetType().Name;
            }
        }

        private static UnityEngine.Object ReadAddressableSettings(Type defaults)
        {
            ObserveAddressables(defaults.Assembly);
            addressableUsed = EditorApplication.timeSinceStartup;
            ScheduleCleanup();
            if (addressableEpoch == ReferenceGraphJournal.Epoch && addressableRevision == ReferenceGraphJournal.Revision)
                return addressableSettings;
            // GetSettings(false) still migrates legacy defaults. Read the stored
            // config object instead, so inspection cannot create or save assets.
            string key = (string)defaults.GetField("kDefaultConfigObjectName").GetValue(null);
            UnityEngine.Object settings = null;
            if (EditorBuildSettings.TryGetConfigObject<UnityEngine.Object>(key, out var config))
            {
                FieldInfo field = defaults.GetField("m_AddressableAssetSettingsGuid", BindingFlags.Instance | BindingFlags.NonPublic);
                if (field == null)
                    throw new MissingFieldException("m_AddressableAssetSettingsGuid");
                string path = AssetDatabase.GUIDToAssetPath((string)field.GetValue(config));
                if (Admitted(path))
                    settings = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(path);
            }
            else
            {
                string legacyKey = (string)defaults.GetField("kDefaultConfigAssetName").GetValue(null);
                EditorBuildSettings.TryGetConfigObject(legacyKey, out settings);
                if (settings != null && !Admitted(AssetDatabase.GetAssetPath(settings)))
                    settings = null;
            }
            addressableSettings = settings;
            addressableEpoch = ReferenceGraphJournal.Epoch;
            addressableRevision = ReferenceGraphJournal.Revision;
            return settings;
        }

        private static void ObserveAddressables(Assembly assembly)
        {
            if (addressableObserver != null)
                return;
            Type settings = assembly.GetType("UnityEditor.AddressableAssets.Settings.AddressableAssetSettings", true);
            EventInfo changed = settings.GetEvent("OnModificationGlobal", BindingFlags.Public | BindingFlags.Static);
            if (changed == null)
                throw new MissingMemberException("OnModificationGlobal");
            ParameterExpression[] parameters = changed
                .EventHandlerType.GetMethod("Invoke")
                .GetParameters()
                .Select(parameter => Expression.Parameter(parameter.ParameterType))
                .ToArray();
            MethodInfo mark = typeof(ReferenceGraphCollector).GetMethod(nameof(MarkAddressablesChanged), BindingFlags.Static | BindingFlags.NonPublic);
            bool knownSignature =
                parameters.Length == 3
                && parameters[0].Type == settings
                && parameters[1].Type == settings.GetNestedType("ModificationEvent")
                && parameters[2].Type == typeof(object);
            Expression unknown = Expression.Constant(null, typeof(object));
            var call = Expression.Call(
                mark,
                knownSignature ? Expression.Convert(parameters[1], typeof(object)) : unknown,
                knownSignature ? parameters[2] : unknown
            );
            Delegate observer = Expression.Lambda(changed.EventHandlerType, call, parameters).Compile();
            changed.AddEventHandler(null, observer);
            addressableEvent = changed;
            addressableObserver = observer;
            AssemblyReloadEvents.beforeAssemblyReload += ReleaseAddressablesObserver;
            EditorApplication.quitting += ReleaseAddressablesObserver;
        }

        private static void MarkAddressablesChanged(object modification, object data)
        {
            if (Volatile.Read(ref addressableCatalogChanged) != 0)
                return;
            string guid = ChangedAddressableEntryGuid(modification, data);
            if (guid != null && pendingAddressableEntries.Count < ReferenceGraphJournal.RetainedEvents)
                pendingAddressableEntries.Add(guid);
            else
                Interlocked.Exchange(ref addressableCatalogChanged, 1);
        }

        private static string ChangedAddressableEntryGuid(object modification, object data)
        {
            if (
                !ToolConsentThread.IsMainThread
                || data?.GetType().FullName != "UnityEditor.AddressableAssets.Settings.AddressableAssetEntry"
                || modification?.ToString() is not ("EntryCreated" or "EntryAdded" or "EntryModified" or "EntryMoved" or "EntryRemoved")
            )
                return null;
            try
            {
                string guid = data.GetType().GetProperty("guid")?.GetValue(data) as string;
                if (!IsAssetGuid(guid))
                    return null;
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (!Admitted(path) || AssetDatabase.IsValidFolder(path))
                    return null;
                // AddressableAssetEntryCollection can supply implicit keys for other GUIDs.
                Type assetType = AssetDatabase.GetMainAssetTypeAtPath(path);
                return assetType == null || assetType.FullName == "UnityEditor.AddressableAssets.Settings.AddressableAssetEntryCollection" ? null : guid;
            }
            catch (Exception)
            {
                // Incomplete metadata during an import requires a full catalog refresh.
                return null;
            }
        }

        internal static void FlushPendingChanges()
        {
            if (Interlocked.Exchange(ref addressableCatalogChanged, 0) != 0)
                ReferenceGraphJournal.RecordCatalogChange();
            else
                foreach (string guid in pendingAddressableEntries)
                    ReferenceGraphJournal.RecordCatalogChange(guid);
            pendingAddressableEntries.Clear();
        }

        private static void ReleaseAddressablesObserver()
        {
            if (addressableObserver != null)
                addressableEvent.RemoveEventHandler(null, addressableObserver);
            addressableObserver = null;
            addressableEvent = null;
            AssemblyReloadEvents.beforeAssemblyReload -= ReleaseAddressablesObserver;
            EditorApplication.quitting -= ReleaseAddressablesObserver;
        }

        private static bool AssetGuardCurrent(JObject guard, string guid)
        {
            string epoch = guard.Value<string>("epoch");
            long revision = guard.Value<long>("revision");
            if (epoch != ReferenceGraphJournal.Epoch || revision != ReferenceGraphJournal.Revision)
                return false;
            string digest = guard.Value<string>("ignore_digest");
            if (digest != null)
            {
                try
                {
                    if (IgnoreRules(true).ValidateCurrent(epoch, revision) != digest)
                        return false;
                }
                catch (Exception)
                {
                    // An unavailable proof leaves this asset to ordinary collection.
                    return false;
                }
            }
            return epoch == ReferenceGraphJournal.Epoch
                && revision == ReferenceGraphJournal.Revision
                && string.Equals(AssetDatabase.GUIDToAssetPath(guid), guard.Value<string>("path"), StringComparison.Ordinal);
        }

        private static JObject Dependencies(JObject request, int count)
        {
            string guid = ValidateGuid(request);
            JObject asset = Describe(guid);
            if (!asset.Value<bool>("present"))
                return asset;
            string path = asset.Value<string>("path");
            int offset = Integer(request, "offset", 0, 0, int.MaxValue);
            string token = request.Value<string>("snapshot");
            string currentToken = guid + ":" + ReferenceGraphJournal.Epoch + ":" + ReferenceGraphJournal.Revision;
            if (token != null && token != currentToken)
                throw new InvalidOperationException("Dependency snapshot changed; restart this asset.");
            if (token == null && offset != 0)
                throw new ArgumentException("Dependency continuation requires its snapshot.");
            if (dependencies == null || dependencyGuid != guid || dependencyToken != currentToken)
            {
                dependencies = DirectDependencyGuids(path).OrderBy(target => target, StringComparer.Ordinal).ToArray();
                dependencyGuid = guid;
                dependencyEpoch = ReferenceGraphJournal.Epoch;
                dependencyRevision = ReferenceGraphJournal.Revision;
                dependencyToken = currentToken;
            }
            if (offset > dependencies.Length)
                throw new ArgumentException("Dependency offset is past the snapshot.");
            int end = offset + Math.Min(count, dependencies.Length - offset);
            dependencyUsed = EditorApplication.timeSinceStartup;
            ScheduleCleanup();
            asset["snapshot"] = dependencyToken;
            asset["epoch"] = dependencyEpoch;
            asset["revision"] = dependencyRevision;
            asset["fingerprint"] = DependencyPageHash(path).ToString();
            asset["file_stamp"] = FileStamp(path);
            if (ReferenceGraphImportWitness.Read(path) is JObject witness)
            {
                asset["meta_stamp"] = ImportedFileStamp(path + ".meta");
                asset["import_witness"] = witness;
            }
            asset["targets"] = new JArray(dependencies.Skip(offset).Take(end - offset));
            asset["next_offset"] = end < dependencies.Length ? (JToken)end : JValue.CreateNull();
            return asset;
        }

        private static IEnumerable<string> DirectDependencyGuids(string path) =>
            AssetDatabase
                .GetDependencies(path, false)
                .Where(target => target != path && Admitted(target))
                .Select(AssetDatabase.AssetPathToGUID)
                .Where(target => !string.IsNullOrEmpty(target))
                .Distinct(StringComparer.Ordinal);

        private static JObject Source(JObject request)
        {
            string guid = ValidateGuid(request);
            string path = AssetDatabase.GUIDToAssetPath(guid);
            string format =
                path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ? "csharp"
                : SerializedExtensions.Contains(Path.GetExtension(path)) ? "unity_yaml"
                : "none";
            if (!Admitted(path) || AssetDatabase.IsValidFolder(path) || format == "none")
                throw new ArgumentException("Source collection requires admitted C# or Unity serialized text.");
            string resolved = ResolveSourcePath(path);
            long offset = request.Value<long?>("offset") ?? 0;
            // Continuations need the build revision fence, not another copy of
            // the assembly's defines/references or unused Addressables keys.
            JObject context =
                format == "csharp" ? (offset == 0 ? ReferenceGraphCompilation.ForSource(path, resolved) : ReferenceGraphCompilation.Status()) : null;
            var info = new FileInfo(resolved);
            string stamp = info.Length + ":" + info.LastWriteTimeUtc.Ticks;
            string fingerprint = stamp + (context == null ? "" : ":" + context.Value<string>("revision"));
            string expected = request.Value<string>("fingerprint");
            if (offset < 0 || offset > info.Length || (offset != 0 && expected == null) || (expected != null && expected != fingerprint))
                throw new InvalidOperationException("Source changed or continuation is invalid; restart reading it.");
            int wanted = (int)Math.Min(65536, info.Length - offset);
            byte[] bytes = ArrayPool<byte>.Shared.Rent(Math.Max(1, wanted));
            int length = 0;
            try
            {
                using (var stream = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    if (format == "unity_yaml" && !HasUnityYamlHeader(stream))
                        return new JObject
                        {
                            ["guid"] = guid,
                            ["source_format"] = "binary",
                            ["coverage"] = "serialized_string_references_unavailable",
                        };
                    stream.Position = offset;
                    while (length < wanted)
                    {
                        int read = stream.Read(bytes, length, wanted - length);
                        if (read == 0)
                            throw new IOException("Source changed while reading.");
                        length += read;
                    }
                }
                info.Refresh();
                if (stamp != info.Length + ":" + info.LastWriteTimeUtc.Ticks)
                    throw new IOException("Source changed while reading.");
                return new JObject
                {
                    ["guid"] = guid,
                    ["source_format"] = format,
                    ["fingerprint"] = fingerprint,
                    ["compilation_context"] = offset == 0 ? context : null,
                    ["bytes_base64"] = Convert.ToBase64String(bytes, 0, length),
                    ["next_offset"] = offset + length < info.Length ? (JToken)(offset + length) : JValue.CreateNull(),
                };
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
            }
        }

        private static bool HasUnityYamlHeader(Stream stream)
        {
            int first = stream.ReadByte();
            if (first == 0xEF)
            {
                if (stream.ReadByte() != 0xBB || stream.ReadByte() != 0xBF)
                    return false;
                first = stream.ReadByte();
            }
            return first == '%' && stream.ReadByte() == 'Y' && stream.ReadByte() == 'A' && stream.ReadByte() == 'M' && stream.ReadByte() == 'L';
        }

        private static string ResolveSourcePath(string path)
        {
            if (!Admitted(path))
                throw new ArgumentException("Source path must belong to the admitted project.");
            if (path.StartsWith("Packages/", StringComparison.Ordinal))
            {
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(path);
                if (package == null)
                    throw new ArgumentException("Package source cannot be resolved.");
                return ResolveRegisteredPackagePath(path, package.assetPath, package.resolvedPath);
            }
            return AssetPathUtility.GetFullAssetPath(path);
        }

        internal static string ResolveRegisteredPackagePath(string path, string assetRoot, string physicalRoot)
        {
            if (
                !Admitted(path)
                || string.IsNullOrEmpty(assetRoot)
                || !assetRoot.StartsWith("Packages/", StringComparison.Ordinal)
                || assetRoot.Split('/').Length != 2
                || string.IsNullOrEmpty(physicalRoot)
                || (!path.Equals(assetRoot, StringComparison.Ordinal) && !path.StartsWith(assetRoot + "/", StringComparison.Ordinal))
            )
                throw new ArgumentException("A path inside the exact registered package is required.");
            string root = GuardedFileSystem.CheckPath(physicalRoot);
            string remainder = path.Length == assetRoot.Length ? "." : path.Substring(assetRoot.Length + 1);
            if (Path.IsPathRooted(remainder))
                throw new ArgumentException("Package sources require a relative path.");
            return SafePathUtility.ResolveWithinRoot(root, remainder);
        }

        private static string FileStamp(string path)
        {
            var info = new FileInfo(ResolveSourcePath(path));
            return info.Exists ? info.Length + ":" + info.LastWriteTimeUtc.Ticks : null;
        }

        internal static string ImportedFileStamp(string path)
        {
            try
            {
                return FileStamp(path);
            }
            catch (Exception)
            {
                // Unavailable import proof must not abort another user's import.
                // Receipts remain pending when a current stamp cannot be matched.
                return null;
            }
        }

        private static JObject Probe(JObject request)
        {
            if (!(request["paths"] is JArray paths) || paths.Count < 1 || paths.Count > 1000)
                throw new ArgumentException("Probe requires 1-1000 paths per page.");
            var rows = new JArray();
            foreach (string path in paths.Values<string>())
            {
                if (!Admitted(path))
                    throw new ArgumentException("Probe requires admitted project paths.");
                string resolved = ResolveSourcePath(path);
                bool folder = Directory.Exists(resolved);
                string stamp = folder ? null : FileStamp(path);
                string guid = AssetDatabase.AssetPathToGUID(path);
                bool asset = !folder && stamp != null && !string.IsNullOrEmpty(guid);
                var row = new JObject
                {
                    ["path"] = path,
                    ["guid"] = guid,
                    ["present"] = folder || stamp != null,
                    ["folder"] = folder,
                    ["stamp"] = stamp,
                    ["dependency"] = asset ? AssetDatabase.GetAssetDependencyHash(path).ToString() : null,
                };
                if (asset && request.Value<bool>("static_proof"))
                {
                    // Older graphs stored only policy-filtered edges. Prove that
                    // the retained set was complete before transferring it.
                    row["dependency_count"] = DirectDependencyGuids(path).Count();
                    if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && ReferenceGraphCompilation.Status().Value<string>("state") == "available")
                        row["binding"] = ReferenceGraphCompilation.Binding(path, resolved);
                }
                rows.Add(row);
            }
            return new JObject
            {
                ["targets"] = rows,
                ["epoch"] = ReferenceGraphJournal.Epoch,
                ["revision"] = ReferenceGraphJournal.Revision,
            };
        }

        private static JObject CompilationBindings(JObject request)
        {
            if (!(request["paths"] is JArray paths) || paths.Count > 1000 || paths.Any(path => path.Type != JTokenType.String))
                throw new ArgumentException("Compilation metadata requires a page of at most 1000 source paths.");
            JObject status = ReferenceGraphCompilation.Status();
            if (status.Value<string>("state") != "available" || request.Value<string>("revision") != status.Value<string>("revision"))
                throw new InvalidOperationException("Compilation metadata changed; restart the page.");
            var rows = new JArray();
            foreach (string path in paths.Values<string>())
            {
                if (!Admitted(path) || !path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Compilation metadata requires C# source paths.");
                try
                {
                    string signature = ReferenceGraphCompilation.Binding(path, ResolveSourcePath(path));
                    rows.Add(new JObject { ["path"] = path, ["signature"] = signature });
                }
                catch (Exception error)
                {
                    rows.Add(new JObject { ["path"] = path, ["error"] = error.GetType().Name });
                }
            }
            return new JObject { ["revision"] = status["revision"], ["bindings"] = rows };
        }

        private static void ScheduleCleanup()
        {
            if (cleanupScheduled)
                return;
            cleanupScheduled = true;
            nextSweep = EditorApplication.timeSinceStartup + 60;
            EditorApplication.update += ReleaseExpired;
        }

        private static void ReleaseExpired()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < nextSweep)
                return;
            nextSweep = now + 60;
            ReferenceGraphCompilation.ReleaseExpired(now);
            inventories.ReleaseExpired(ReferenceGraphJournal.Epoch, now);
            if (dependencies != null && now - dependencyUsed > 600)
                dependencies = null;
            if (now - addressableUsed > 600)
            {
                addressableSettings = null;
                addressableRevision = -1;
            }
            if (
                inventories.Current == null
                && inventories.Previous == null
                && dependencies == null
                && addressableSettings == null
                && !ReferenceGraphCompilation.Retained
                && cleanupScheduled
            )
            {
                EditorApplication.update -= ReleaseExpired;
                cleanupScheduled = false;
            }
        }
    }
}
