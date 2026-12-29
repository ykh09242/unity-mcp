using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
#if UNITY_6000_3_OR_NEWER
using SearchSceneHandle = UnityEngine.SceneManagement.SceneHandle;
#else
using SearchSceneHandle = System.Int32;
#endif

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>
    /// Opt-in, bounded scene search. Cursors share immutable root identities and retain a scalar traversal spine.
    /// Exact concatenation requires an unchanged source; Editor events are not a mutation lock.
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class GameObjectSearch
    {
        internal const int WorkLimit = 4096;
        internal const int RootLimit = 250000;
        internal const int SceneLimit = 256;
        internal const int OutputLimit = 16384;
        private const int CacheLimit = 32;
        private const double Lifetime = 300;
        private static readonly Dictionary<string, State> States = new Dictionary<string, State>();
        private static int _epoch;
        private static double _nextExpiry = double.PositiveInfinity;

        // Native tests observe real operations; these never replace traversal or Unity calls.
        private static Action BeforeRootEnumerationForTests = null;
        private static Action RootSortedForTests = null;
        private static Action<int> TraversalStepForTests = null;

        static GameObjectSearch()
        {
            EditorApplication.hierarchyChanged += Changed;
            ObjectChangeEvents.changesPublished += ObjectsChanged;
            EditorApplication.playModeStateChanged += _ => Changed();
            AssemblyReloadEvents.beforeAssemblyReload += Changed;
        }

        private static void Changed()
        {
            unchecked
            {
                _epoch++;
            }
            States.Clear();
            StopExpiryTimer();
        }

        private static void ObjectsChanged(ref ObjectChangeEventStream stream) => Changed();

        private sealed class Failure : Exception
        {
            internal readonly string Code;

            internal Failure(string code, string message)
                : base(message)
            {
                Code = code;
            }
        }

        private sealed class Predicate
        {
            internal string Method;
            internal string Term;
            internal Type Component;
            internal int Number;
        }

        private sealed class Query
        {
            internal string Scope;
            internal string ScenePath;
            internal string Cursor;
            internal string Signature;
            internal int PageSize;
            internal int Depth;
            internal bool Inactive;
            internal readonly List<Predicate> Predicates = new List<Predicate>();
        }

        private struct SceneInfo
        {
            internal SearchSceneHandle Handle;
            internal int ManagerIndex;
            internal int Roots;
        }

        private struct Observation : IEquatable<Observation>
        {
            internal int Id;
            internal int Dirty;
            internal int Children;
            internal int First;
            internal int Last;
            internal int Next;

            public bool Equals(Observation other) =>
                Id == other.Id && Dirty == other.Dirty && Children == other.Children && First == other.First && Last == other.Last && Next == other.Next;
        }

        private sealed class State
        {
            internal string Signature;
            internal SceneInfo[] Scenes;
            internal int Epoch;
            internal int SceneIndex;
            internal int RootIndex;
            internal RootOrder Roots;
            internal int[] Path = Array.Empty<int>();
            internal Observation[] Observations = Array.Empty<Observation>();
            internal long Matched;
            internal bool DepthLimited;
            internal double Expires;

            internal State Copy() =>
                new State
                {
                    Signature = Signature,
                    Scenes = (SceneInfo[])Scenes.Clone(),
                    Epoch = Epoch,
                    SceneIndex = SceneIndex,
                    RootIndex = RootIndex,
                    Roots = Roots,
                    Path = (int[])Path.Clone(),
                    Observations = (Observation[])Observations.Clone(),
                    Matched = Matched,
                    DepthLimited = DepthLimited,
                    Expires = Expires,
                };
        }

        private sealed class RootOrder
        {
            // Immutable native order and ranks only. Other searches may borrow them
            // after revalidating every ID. No Unity objects survive the page.
            private readonly ulong[] nativeIds;
            private readonly int[] sortedIndices;

            private RootOrder(ulong[] nativeIds, int[] sortedIndices)
            {
                this.nativeIds = nativeIds;
                this.sortedIndices = sortedIndices;
            }

            internal Transform At(List<GameObject> roots, int rank) => roots[sortedIndices[rank]].transform;

            internal static RootOrder Prepare(List<GameObject> roots, State state, CancellationToken token)
            {
                RootOrder previous = state.Roots;
                if (previous != null && previous.nativeIds.Length != roots.Count)
                    throw Stale();
                var baseline = previous ?? RecentOrder(state.Scenes[state.SceneIndex].Handle, roots.Count);
                ulong[] ids = baseline == null ? new ulong[roots.Count] : null;
                for (int i = 0; i < roots.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    GameObject root = roots[i];
                    if (root == null || EditorUtility.IsPersistent(root))
                        throw Stale();
#if UNITY_6000_5_OR_NEWER
                    ulong id = EntityId.ToULong(root.GetEntityId());
#else
                    ulong id = unchecked((uint)root.GetInstanceIDCompat());
#endif
                    if (ids == null && id != baseline.nativeIds[i])
                    {
                        ids = new ulong[roots.Count];
                        Array.Copy(baseline.nativeIds, ids, i);
                    }
                    if (ids != null)
                        ids[i] = id;
                }
                if (ids == null)
                    return baseline;

                var indices = new int[roots.Count];
                if (previous == null)
                {
                    for (int i = 0; i < indices.Length; i++)
                        indices[i] = i;
                    token.ThrowIfCancellationRequested();
                    Array.Sort(indices, (left, right) =>
                    {
                        int order = unchecked((int)ids[left]).CompareTo(unchecked((int)ids[right]));
                        return order != 0 ? order : ids[left].CompareTo(ids[right]);
                    });
                    RootSortedForTests?.Invoke();
                }
                else
                {
                    // Unity can enumerate the same roots in a different sibling order. Remap the old
                    // ranks and reject an actual membership change, even before an Editor notification.
                    var positions = new Dictionary<ulong, int>(roots.Count);
                    for (int i = 0; i < ids.Length; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        positions.Add(ids[i], i);
                    }
                    for (int i = 0; i < indices.Length; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!positions.TryGetValue(previous.nativeIds[previous.sortedIndices[i]], out indices[i]))
                            throw Stale();
                    }
                }
                token.ThrowIfCancellationRequested();
                return new RootOrder(ids, indices);
            }

            // Consult only live cursors. A mismatch on a new query requires a
            // fresh sort, whereas a continuation must prove old membership.
            private static RootOrder RecentOrder(SearchSceneHandle handle, int count)
            {
                State latest = null;
                double now = EditorApplication.timeSinceStartup;
                foreach (State cached in States.Values)
                {
                    if (
                        cached.Epoch == _epoch
                        && cached.Expires > now
                        && cached.Roots != null
                        && cached.Roots.nativeIds.Length == count
                        && cached.Scenes[cached.SceneIndex].Handle == handle
                        && (latest == null || cached.Expires >= latest.Expires)
                    )
                        latest = cached;
                }
                return latest?.Roots;
            }
        }

        private sealed class Budget
        {
            internal int Used;
            internal readonly CancellationToken Token;

            internal Budget(CancellationToken token)
            {
                Token = token;
            }

            internal void Spend()
            {
                Token.ThrowIfCancellationRequested();
                if (++Used > WorkLimit)
                    throw new InvalidOperationException("Search work reservation was exceeded.");
                TraversalStepForTests?.Invoke(Used);
                Token.ThrowIfCancellationRequested();
            }
        }

        internal static object Handle(JObject parameters, CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                Query query = Parse(parameters, token);
                SceneInfo[] scenes = SelectScenes(query, token);
                State state = Resume(query, scenes);
                var budget = new Budget(token);
                var ids = new List<int>(query.PageSize);
                int prepared = 0;
                int enumerations = 0;
                string stop = "complete";
                var spine = new List<Transform>();
                var path = new List<int>(state.Path);

                if (state.SceneIndex < scenes.Length)
                {
                    Scene scene = ResolveScene(query.Scope, scenes[state.SceneIndex]);
                    // Unity obtains all roots in one synchronous native operation. Admit BEFORE that call.
                    int count = scene.rootCount;
                    if (count > RootLimit)
                        throw Limit("Selected scene exceeds the 250000-root admission limit.");
                    var roots = new List<GameObject>(count);
                    token.ThrowIfCancellationRequested();
                    BeforeRootEnumerationForTests?.Invoke();
                    scene.GetRootGameObjects(roots);
                    enumerations++;
                    if (roots.Count != count || roots.Count > RootLimit)
                        throw Stale();
                    state.Roots = RootOrder.Prepare(roots, state, token);
                    prepared = roots.Count;
                    if (state.RootIndex < roots.Count)
                    {
                        spine.Add(state.Roots.At(roots, state.RootIndex));
                        foreach (int child in path)
                        {
                            budget.Spend();
                            Transform parent = spine[spine.Count - 1];
                            if (child < 0 || child >= parent.childCount)
                                throw Stale();
                            spine.Add(parent.GetChild(child));
                        }
                        if (state.Observations.Length != 0 && !Observe(spine, path, budget).SequenceEqual(state.Observations))
                            throw Stale();
                    }
                    else if (state.Observations.Length != 0 || path.Count != 0)
                        throw Stale();

                    // Reserve predicate evaluation, worst-depth advancement, and the final bounded spine observation.
                    int reserve = 17 * (query.Depth + 1) + 20;
                    while (spine.Count != 0)
                    {
                        if (ids.Count == query.PageSize)
                        {
                            stop = "page_size";
                            break;
                        }
                        if (WorkLimit - budget.Used < reserve)
                        {
                            stop = "work_budget";
                            break;
                        }
                        budget.Spend();
                        GameObject go = spine[spine.Count - 1].gameObject;
                        bool eligible = query.Inactive || go.activeInHierarchy;
                        bool match = eligible;
                        if (match)
                            foreach (Predicate predicate in query.Predicates)
                                if (!Matches(predicate, go, spine, budget))
                                {
                                    match = false;
                                    break;
                                }
                        // IDs need at most 12 compact bytes each. 4096 bytes reserves all bounded metadata.
                        if (match && 4096 + (ids.Count + 1) * 12 > OutputLimit)
                        {
                            stop = "output_budget";
                            break;
                        }
                        if (match)
                        {
                            ids.Add(go.GetInstanceIDCompat());
                            state.Matched++;
                        }
                        Advance(state, spine, path, roots, query.Depth, eligible, budget);
                    }
                    if (spine.Count != 0)
                    {
                        state.Path = path.ToArray();
                        state.Observations = Observe(spine, path, budget);
                    }
                    else
                    {
                        state.SceneIndex++;
                        state.RootIndex = 0;
                        state.Roots = null;
                        state.Path = Array.Empty<int>();
                        state.Observations = Array.Empty<Observation>();
                        if (state.SceneIndex < scenes.Length)
                            stop = "root_enumeration_budget";
                    }
                }

                token.ThrowIfCancellationRequested();
                if (_epoch != state.Epoch || !SameScenes(scenes, SelectScenes(query, token)))
                    throw Stale();
                bool complete = state.SceneIndex >= scenes.Length;
                // Build and measure before publishing state, so failures never advance or consume input cursors.
                var data = new JObject
                {
                    ["instanceIDs"] = new JArray(ids),
                    ["pageSize"] = query.PageSize,
                    ["cursor"] = query.Cursor,
                    ["nextCursor"] = complete ? null : new string('0', 32),
                    ["totalCount"] = complete ? new JValue(state.Matched) : JValue.CreateNull(),
                    ["hasMore"] = !complete,
                    ["totalKnown"] = complete,
                    ["scanComplete"] = complete,
                    ["matchedSoFar"] = state.Matched,
                    ["sceneScope"] = query.Scope,
                    ["sceneHandles"] = new JArray(scenes.Select(item => DescribeSceneHandle(item.Handle))),
                    ["maxDepth"] = query.Depth,
                    ["depthLimited"] = state.DepthLimited,
                    ["consistency"] = "stable_source_required",
                    ["restartAdvice"] = "Restart after scene edits, cursor expiry or Editor reload. Empty continuation pages are valid.",
                    ["traversalWorkUsed"] = budget.Used,
                    ["traversalWorkLimit"] = WorkLimit,
                    ["rootPreparationCount"] = prepared,
                    ["rootPreparationLimit"] = RootLimit,
                    ["rootEnumerationCalls"] = enumerations,
                    ["outputLimitBytes"] = OutputLimit,
                    ["stopReason"] = complete ? "complete" : stop,
                };
                if (query.ScenePath != null)
                    data["resultScene"] = new JObject { ["path"] = query.ScenePath, ["handle"] = DescribeSceneHandle(scenes[0].Handle) };
                var response = new SuccessResponse("Found GameObjects", data);
                if (Encoding.UTF8.GetByteCount(JsonConvert.SerializeObject(response)) > OutputLimit)
                    throw new InvalidOperationException("Search output reservation was exceeded.");
                if (!complete)
                    data["nextCursor"] = Save(state);
                return response;
            }
            catch (ArgumentException failure)
            {
                return new ErrorResponse("invalid_parameters", new { message = failure.Message });
            }
            catch (Failure failure)
            {
                return new ErrorResponse(failure.Code, new { message = failure.Message, restart = failure.Code == "stale_cursor" });
            }
        }

        private static void Advance(State state, List<Transform> spine, List<int> path, List<GameObject> roots, int depth, bool eligible, Budget budget)
        {
            budget.Spend();
            Transform current = spine[spine.Count - 1];
            int children = current.childCount;
            if (eligible && children > 0)
            {
                if (path.Count < depth)
                {
                    budget.Spend();
                    spine.Add(current.GetChild(0));
                    path.Add(0);
                    return;
                }
                state.DepthLimited = true;
            }
            while (path.Count != 0)
            {
                spine.RemoveAt(spine.Count - 1);
                int next = path[path.Count - 1] + 1;
                path.RemoveAt(path.Count - 1);
                budget.Spend();
                Transform parent = spine[spine.Count - 1];
                if (next < parent.childCount)
                {
                    budget.Spend();
                    spine.Add(parent.GetChild(next));
                    path.Add(next);
                    return;
                }
            }
            spine.Clear();
            state.RootIndex++;
            if (state.RootIndex < roots.Count)
                spine.Add(state.Roots.At(roots, state.RootIndex));
        }

        private static Observation[] Observe(List<Transform> spine, List<int> path, Budget budget)
        {
            var result = new Observation[spine.Count];
            for (int i = 0; i < spine.Count; i++)
            {
                budget.Spend();
                Transform transform = spine[i];
                if (transform == null)
                    throw Stale();
                budget.Spend();
                int count = transform.childCount;
                budget.Spend();
                int dirty = EditorUtility.GetDirtyCount(transform.gameObject);
                int first = 0,
                    last = 0,
                    next = 0;
                if (count > 0)
                {
                    budget.Spend();
                    first = transform.GetChild(0).gameObject.GetInstanceIDCompat();
                    budget.Spend();
                    last = transform.GetChild(count - 1).gameObject.GetInstanceIDCompat();
                }
                if (i < path.Count && path[i] + 1 < count)
                {
                    budget.Spend();
                    next = transform.GetChild(path[i] + 1).gameObject.GetInstanceIDCompat();
                }
                result[i] = new Observation
                {
                    Id = transform.gameObject.GetInstanceIDCompat(),
                    Dirty = dirty,
                    Children = count,
                    First = first,
                    Last = last,
                    Next = next,
                };
            }
            return result;
        }

        private static bool Matches(Predicate predicate, GameObject go, List<Transform> spine, Budget budget)
        {
            budget.Spend();
            switch (predicate.Method)
            {
                case "by_name":
                    return string.Equals(go.name, predicate.Term, StringComparison.Ordinal);
                case "by_tag":
                    // CompareTag logs for undeclared query strings even when its exception is caught.
                    // Read the assigned tag instead: exact matching stays local to this candidate.
                    return string.Equals(go.tag, predicate.Term, StringComparison.Ordinal);
                case "by_layer":
                    return predicate.Number >= 0 && go.layer == predicate.Number;
                case "by_component":
                    return predicate.Component != null && go.GetComponent(predicate.Component) != null;
                case "by_id":
                    return go.GetInstanceIDCompat() == predicate.Number;
                case "by_path":
                    return MatchesPath(predicate.Term, spine, budget);
                default:
                    return false;
            }
        }

        private static bool MatchesPath(string query, List<Transform> spine, Budget budget)
        {
            // Compare backwards against the virtual joined path. This also preserves slash-in-name semantics
            // without allocating a full path or walking beyond the admitted hierarchy depth.
            bool rooted = query[0] == '/';
            int start = rooted ? 1 : 0;
            int position = query.Length - 1;
            for (int level = spine.Count - 1; level >= 0; level--)
            {
                budget.Spend();
                string name = spine[level].name;
                for (int index = name.Length - 1; index >= 0; index--)
                {
                    if (position < start)
                        return !rooted && name[index] == '/';
                    if (name[index] != query[position--])
                        return false;
                }
                if (level > 0)
                {
                    if (position < start)
                        return !rooted;
                    if (query[position--] != '/')
                        return false;
                }
            }
            return position < start;
        }

        internal static string SceneScope(JObject parameters)
        {
            JToken token = Alias(parameters, "scene_scope", "sceneScope");
            string scope =
                token == null || token.Type == JTokenType.Null ? "legacy"
                : token.Type == JTokenType.String ? token.Value<string>()
                : null;
            if (scope != "legacy" && scope != "active" && scope != "all_loaded" && scope != "exact")
                throw new ArgumentException("scene_scope must be legacy, active, all_loaded or exact.");
            if (scope != "exact" && Alias(parameters, "scene_path", "scenePath") != null)
                throw new ArgumentException("scene_path requires scene_scope exact.");
            if (scope == "legacy" && (parameters["conditions"] != null || parameters["max_depth"] != null || parameters["maxDepth"] != null))
                throw new ArgumentException("conditions and max_depth require a non-legacy scene_scope.");
            return scope;
        }

        private static Query Parse(JObject parameters, CancellationToken token)
        {
            var query = new Query
            {
                Scope = SceneScope(parameters),
                PageSize = Integer(Alias(parameters, "page_size", "pageSize"), 50, 1, 500, "page_size"),
                Depth = Integer(Alias(parameters, "max_depth", "maxDepth"), 64, 0, 128, "max_depth"),
            };
            if (query.Scope == "exact")
            {
                JToken pathToken = Alias(parameters, "scene_path", "scenePath");
                string path = pathToken?.Type == JTokenType.String ? pathToken.Value<string>() : null;
                if (
                    string.IsNullOrEmpty(path)
                    || path.Length > 512
                    || path.Any(char.IsControl)
                    || path.IndexOf('\\') >= 0
                    || !(path.StartsWith("Assets/", StringComparison.Ordinal) || path.StartsWith("Packages/", StringComparison.Ordinal))
                    || !path.EndsWith(".unity", StringComparison.Ordinal)
                    || path.Split('/').Any(part => part.Length == 0 || part == "." || part == "..")
                )
                    throw Invalid("scene_path must be a canonical Assets/ or Packages/ .unity path of at most 512 UTF-16 units.");
                query.ScenePath = path;
            }
            if (parameters["page_number"] != null || parameters["pageNumber"] != null)
                throw Invalid("Scoped searches require opaque cursors, not page_number.");
            JToken cursor = parameters["cursor"];
            if (cursor != null && cursor.Type != JTokenType.Null)
            {
                if (
                    cursor.Type != JTokenType.String
                    || cursor.Value<string>() == null
                    || cursor.Value<string>().Length != 32
                    || !cursor.Value<string>().All(IsHex)
                )
                    throw Stale();
                query.Cursor = cursor.Value<string>();
            }
            Alias(parameters, "include_inactive", "includeInactive");
            Alias(parameters, "search_inactive", "searchInactive");
            var toolParams = new ToolParams(parameters);
            query.Inactive = toolParams.GetBool("includeInactive", false) || toolParams.GetBool("searchInactive", false);
            JToken term = Alias(parameters, "search_term", "searchTerm");
            JToken target = parameters["target"];
            if (
                target != null
                && target.Type != JTokenType.Null
                && (term == null || term.Type == JTokenType.Null || term.Type == JTokenType.String && term.Value<string>() == "")
            )
                term = target;
            JToken method = Alias(parameters, "search_method", "searchMethod");
            if (term != null && term.Type != JTokenType.Null && !(term.Type == JTokenType.String && string.IsNullOrEmpty(term.Value<string>())))
                Add(query, method ?? new JValue("by_name"), term);
            else if (term?.Type == JTokenType.String || method != null && !JToken.DeepEquals(method, new JValue("by_name")))
                throw Invalid("Supply a nonempty search_term for the selected search_method.");
            JToken conditions = parameters["conditions"];
            if (conditions != null && conditions.Type != JTokenType.Null)
            {
                if (!(conditions is JArray array) || array.Count > 8)
                    throw Invalid("conditions must be an array with at most eight predicates.");
                foreach (JToken entry in array)
                {
                    if (
                        !(entry is JObject item)
                        || item.Count != 2
                        || item.Properties().Any(property => property.Name != "search_method" && property.Name != "search_term")
                    )
                        throw Invalid("Each condition must contain exactly search_method and search_term.");
                    Add(query, item["search_method"], item["search_term"]);
                }
            }
            if (query.Predicates.Count > 8)
                throw Invalid("Scoped searches allow at most eight predicates including the top-level search.");
            var types = new Dictionary<string, Type>(StringComparer.Ordinal);
            foreach (Predicate predicate in query.Predicates)
            {
                token.ThrowIfCancellationRequested();
                if (predicate.Method == "by_component")
                {
                    if (!types.TryGetValue(predicate.Term, out Type type))
                    {
                        type = GameObjectLookup.FindComponentType(predicate.Term);
                        types[predicate.Term] = type;
                    }
                    predicate.Component = type;
                }
            }
            query.Signature = new JArray(
                query.Scope,
                query.ScenePath,
                query.PageSize,
                query.Depth,
                query.Inactive,
                new JArray(query.Predicates.Select(item => new JArray(item.Method, item.Term)))
            ).ToString(Formatting.None);
            return query;
        }

        private static void Add(Query query, JToken method, JToken term)
        {
            if (
                method?.Type != JTokenType.String
                || term?.Type != JTokenType.String
                || string.IsNullOrEmpty(term.Value<string>())
                || term.Value<string>().Length > 512
            )
                throw Invalid("Every predicate needs a method and a nonempty term of at most 512 UTF-16 units.");
            string name = method.Value<string>();
            if (name != "by_name" && name != "by_tag" && name != "by_layer" && name != "by_component" && name != "by_path" && name != "by_id")
                throw Invalid("Unknown scoped search_method.");
            var predicate = new Predicate
            {
                Method = name,
                Term = term.Value<string>(),
                Number = 0,
            };
            if (name == "by_layer")
            {
                if (!int.TryParse(predicate.Term, NumberStyles.Integer, CultureInfo.InvariantCulture, out predicate.Number))
                    predicate.Number = LayerMask.NameToLayer(predicate.Term);
                if (predicate.Number < 0 || predicate.Number > 31)
                    predicate.Number = -1;
            }
            if (name == "by_id")
                int.TryParse(predicate.Term, NumberStyles.Integer, CultureInfo.InvariantCulture, out predicate.Number);
            query.Predicates.Add(predicate);
        }

        private static SceneInfo[] SelectScenes(Query query, CancellationToken token)
        {
            var result = new List<SceneInfo>();
            if (query.Scope == "active")
            {
                Scene active = SceneManager.GetActiveScene();
                if (!Supported(active))
                    throw new Failure(
                        "invalid_scene_scope",
                        "The reported active scene is invalid, unloaded or an unsupported preview/stage context. Handle: " + active.handle
                    );
                AddScene(active, result, -1);
            }
            else
            {
                int count = SceneManager.sceneCount;
                if (count > SceneLimit)
                    throw Limit("Scene search supports at most 256 SceneManager entries.");
                for (int i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    Scene scene = SceneManager.GetSceneAt(i);
                    if (!Supported(scene) || (query.ScenePath != null && !string.Equals(scene.path, query.ScenePath, StringComparison.Ordinal)))
                        continue;
                    if (query.ScenePath != null && result.Count != 0)
                        throw new Failure("scene_ambiguous", "More than one loaded scene has the exact scene_path.");
                    AddScene(scene, result, i);
                }
                if (query.ScenePath != null && result.Count == 0)
                    throw query.Cursor == null ? new Failure("scene_not_loaded", "No loaded ordinary scene has the exact scene_path.") : Stale();
            }
            return result.ToArray();
        }

        private static Scene ResolveScene(string scope, SceneInfo selected)
        {
            Scene scene;
            if (scope == "active")
                scene = SceneManager.GetActiveScene();
            else
            {
                int count = SceneManager.sceneCount;
                if (count > SceneLimit)
                    throw Limit("all_loaded supports at most 256 SceneManager entries.");
                if (selected.ManagerIndex < 0 || selected.ManagerIndex >= count)
                    throw Stale();
                scene = SceneManager.GetSceneAt(selected.ManagerIndex);
            }
            if (!Supported(scene) || scene.handle != selected.Handle)
                throw Stale();
            return scene;
        }

        private static bool Supported(Scene scene)
        {
            if (!scene.IsValid() || !scene.isLoaded || EditorSceneManager.IsPreviewScene(scene))
                return false;
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            return stage == null || stage.scene.handle != scene.handle;
        }

        private static void AddScene(Scene scene, List<SceneInfo> result, int managerIndex)
        {
            int roots = scene.rootCount;
            if (roots > RootLimit)
                throw Limit("Selected scene exceeds the 250000-root admission limit. Handle: " + scene.handle);
            result.Add(
                new SceneInfo
                {
                    Handle = scene.handle,
                    ManagerIndex = managerIndex,
                    Roots = roots,
                }
            );
        }

        private static JValue DescribeSceneHandle(SearchSceneHandle handle)
        {
#if UNITY_6000_4_OR_NEWER
            return new JValue(handle.GetRawData());
#else
            // 6000.3 has the opaque native type but only the legacy integer wire API.
            return new JValue((int)handle);
#endif
        }

        private static bool SameScenes(SceneInfo[] left, SceneInfo[] right)
        {
            if (left.Length != right.Length)
                return false;
            for (int i = 0; i < left.Length; i++)
                if (left[i].Handle != right[i].Handle || left[i].ManagerIndex != right[i].ManagerIndex || left[i].Roots != right[i].Roots)
                    return false;
            return true;
        }

        private static State Resume(Query query, SceneInfo[] scenes)
        {
            Prune();
            if (query.Cursor == null)
                return new State
                {
                    Signature = query.Signature,
                    Scenes = scenes,
                    Epoch = _epoch,
                };
            if (
                !States.TryGetValue(query.Cursor, out State state)
                || state.Expires <= EditorApplication.timeSinceStartup
                || state.Signature != query.Signature
                || state.Epoch != _epoch
                || !SameScenes(state.Scenes, scenes)
            )
                throw Stale();
            return state.Copy();
        }

        private static string Save(State state)
        {
            Prune();
            if (States.Count >= CacheLimit)
                States.Remove(States.OrderBy(item => item.Value.Expires).First().Key);
            string key = Guid.NewGuid().ToString("N");
            state.Expires = EditorApplication.timeSinceStartup + Lifetime;
            if (States.Count == 0)
            {
                _nextExpiry = state.Expires;
                EditorApplication.update += Prune;
            }
            States.Add(key, state);
            return key;
        }

        private static void Prune()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < _nextExpiry)
                return;
            foreach (string key in States.Where(item => item.Value.Expires <= now).Select(item => item.Key).ToArray())
                States.Remove(key);
            if (States.Count == 0)
                StopExpiryTimer();
            else
                _nextExpiry = States.Values.Min(state => state.Expires);
        }

        private static void StopExpiryTimer()
        {
            if (_nextExpiry != double.PositiveInfinity)
                EditorApplication.update -= Prune;
            _nextExpiry = double.PositiveInfinity;
        }

        private static JToken Alias(JObject parameters, string snake, string camel)
        {
            JToken left = parameters[snake],
                right = parameters[camel];
            if (left != null && right != null && !JToken.DeepEquals(left, right))
                throw new ArgumentException("Conflicting aliases: " + snake + " and " + camel + ".");
            return left ?? right;
        }

        private static int Integer(JToken token, int fallback, int minimum, int maximum, string name)
        {
            if (token == null || token.Type == JTokenType.Null)
                return fallback;
            if (token.Type != JTokenType.Integer || !long.TryParse(token.ToString(), out long value) || value < minimum || value > maximum)
                throw Invalid(name + " must be an integer between " + minimum + " and " + maximum + ".");
            return (int)value;
        }

        private static bool IsHex(char value) => value >= '0' && value <= '9' || value >= 'a' && value <= 'f' || value >= 'A' && value <= 'F';

        private static Failure Invalid(string message) => new Failure("invalid_parameters", message);

        private static Failure Stale() => new Failure("stale_cursor", "Source, options or Editor session changed, or cursor expired. Restart the search.");

        private static Failure Limit(string message) => new Failure("source_limit_exceeded", message);
    }
}
