using System;
using System.Collections.Generic;
using MCPForUnity.Editor.Services.PlayScenarios;
using MCPForUnity.Editor.Tools.Input;
using MCPForUnity.Runtime.PlayScenarios.UIToolkit;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.SceneManagement;

namespace MCPForUnity.Runtime.PlayScenarios
{
    /// <summary>A scene-only Player adapter. Unity objects are borrowed during each evaluation.</summary>
    public sealed class PlayScenarioPlayerHost
        : IPlayScenarioInputHost,
            IPlayScenarioHost,
            IPlayScenarioQueryHost,
            IPlayScenarioResourceHost,
            IPlayScenarioMetricsHost
    {
        private readonly PlayScenarioInputSession inputSession = new PlayScenarioInputSession();

        public void MaintainInput()
        {
            inputSession.Maintain();
            targetQuery.Maintain();
        }

        public void ReleaseInput() => inputSession.Release();

        private readonly HashSet<string> scenes;
        private readonly bool sceneSemantics;
        private readonly PlayScenarioLogPolicy logPolicy;
        private readonly PlayScenarioSceneOperation sceneOperation;
        private readonly PlayScenarioSceneScope sceneScope = new PlayScenarioSceneScope();
        private PlayScenarioQueryCounts counts;
        private readonly PlayScenarioHierarchyQuery targetQuery = new();
        private string preparedTarget;
        private string preparedTargetId;
        private string preparedComponent;
        private string[] targetSegments;
        private Type componentType;
        private Func<int> subscriptionCount;

        public PlayScenarioPlayerHost(IEnumerable<string> scenePaths, Func<int> subscriptionCount = null, bool sceneSemantics = false)
            : this(scenePaths, subscriptionCount, sceneSemantics, null) { }

        public PlayScenarioPlayerHost(IEnumerable<string> scenePaths, Func<int> subscriptionCount, bool sceneSemantics, PlayScenarioLogPolicy logPolicy)
        {
            scenes = new HashSet<string>(scenePaths, StringComparer.Ordinal);
            this.subscriptionCount = subscriptionCount;
            this.sceneSemantics = sceneSemantics;
            this.logPolicy = new PlayScenarioLogPolicy { Mode = logPolicy?.Mode ?? "strict" };
            if (logPolicy != null)
                this.logPolicy.AllowedMessages.AddRange(logPolicy.AllowedMessages);
            sceneOperation = new PlayScenarioSceneOperation(sceneSemantics, (path, mode) => SceneManager.LoadSceneAsync(path, mode));
        }

        public PlayScenarioQueryCounts CaptureQueryCounts() => counts;

        public PlayScenarioRegisteredResources CaptureResources() => PlayScenarioResourceTracker.Capture();

        /// <summary>Sample diagnostic scalars at an iteration boundary without collecting garbage or retaining scene objects.</summary>
        /// <remarks>ObjectCount includes active and inactive GameObjects in loaded SceneManager scenes, excluding the separate DontDestroyOnLoad scene.</remarks>
        public PlayScenarioMetricsSnapshot CaptureMetrics(int iteration, long now)
        {
            var snapshot = new PlayScenarioMetricsSnapshot
            {
                Iteration = iteration,
                TimestampUnixMs = now,
                RunnerHandleCount = sceneOperation.HandleCount,
            };
            try
            {
                int subscriptions = subscriptionCount?.Invoke() ?? 0;
                if (subscriptions < 0)
                    throw new InvalidOperationException("Runner subscription count must be nonnegative.");
                snapshot.RunnerSubscriptionCount = subscriptions;
                snapshot.ManagedBytes = GC.GetTotalMemory(false);
                long allocated = Profiler.GetTotalAllocatedMemoryLong();
                if (allocated > 0)
                    snapshot.AllocatedBytes = allocated;
                else
                    snapshot.Error = "Unity allocated-memory statistics are unavailable.";
                snapshot.ObjectCount = CountLoadedSceneObjects();
            }
            catch (Exception error)
            {
                snapshot.Error = error.GetType().Name + ": " + error.Message;
            }
            return snapshot;
        }

        private static int CountLoadedSceneObjects()
        {
            const int limit = PlayScenarioHierarchyQuery.MaximumInspectedObjects;
            int count = 0;
            var roots = new List<GameObject>();
            var pending = new Stack<Transform>();
            for (int index = 0; index < SceneManager.sceneCount; index++)
            {
                Scene scene = SceneManager.GetSceneAt(index);
                if (!scene.IsValid() || !scene.isLoaded)
                    continue;
                if (scene.rootCount > limit - count)
                    throw new InvalidOperationException("Loaded-scene object sampling exceeds the 250000-entry inspection limit.");
                roots.Clear();
                scene.GetRootGameObjects(roots);
                foreach (GameObject root in roots)
                    if (root != null)
                        pending.Push(root.transform);
                while (pending.Count > 0)
                {
                    Transform current = pending.Pop();
                    if (current == null)
                        continue;
                    if (++count > limit || current.childCount > limit - count - pending.Count)
                        throw new InvalidOperationException("Loaded-scene object sampling exceeds the 250000-entry inspection limit.");
                    for (int child = 0; child < current.childCount; child++)
                        pending.Push(current.GetChild(child));
                }
            }
            return count;
        }

        public PlayScenarioObservation Evaluate(PlayScenarioStep step, bool firstPoll)
        {
            if (step.Scene != null && !scenes.Contains(step.Scene))
                throw new ArgumentException("Scene is absent from the frozen Player bundle: " + step.Scene);
            if (
                sceneSemantics
                && (step.Action == "load_scene" || step.Action == "wait_scene" || step.Action == "unload_scene" || step.Action == "set_active_scene")
            )
                return sceneOperation.Evaluate(step, firstPoll);
            if (step.Action == "input")
                return inputSession.Evaluate(step, firstPoll);
            if (step.Action == "load_scene" || step.Action == "wait_scene")
            {
                if (!scenes.Contains(step.Scene))
                    throw new ArgumentException("Scene is absent from the frozen Player bundle: " + step.Scene);
                bool loaded = step.Action != "load_scene" || sceneOperation.PollLegacyLoad(step.Scene, firstPoll);
                Scene scene = SceneManager.GetActiveScene();
                return new PlayScenarioObservation(
                    scene.IsValid() && scene.isLoaded && scene.path == step.Scene && loaded,
                    "Active Player scene: " + scene.path + "; expected: " + step.Scene + "."
                );
            }
            if (step.Action != "wait_object" && step.Action != "click_ui" && step.Action != "wait_ui_focus")
                throw new ArgumentException("Unsupported Player host action.");
            if (step.Property != null)
                throw new InvalidOperationException("Player property capability must be rejected before execution.");
            bool toolkit =
                step.Action == "click_ui" && UIToolkitScenarioInputAdapter.ValidateRequest(step.UiBackend, step.ElementName, step.ElementPath, step.ClickMode);
            counts.TargetSearches++;
            PrepareCondition(step);
            Scene active = step.Scene == null ? SceneManager.GetActiveScene() : sceneScope.Resolve(step.Scene, firstPoll);
            if (step.Scene != null && (!active.IsValid() || !active.isLoaded))
                return Pending(step, "Waiting for the selected scene to be loaded.", ScenarioFailureCode.ConditionUnmet);
            int inspected = 0;
            int matched = 0,
                activeCount = 0;
            GameObject target = null;
            string[] parts = targetSegments;
            try
            {
                if (step.TargetId != null)
                {
                    var matches = PlayScenarioTargetLookup.Resolve(active, step.TargetId, ref counts);
                    target = matches.Target;
                    matched = matches.Count;
                    activeCount = matches.ActiveCount;
                }
                else if (active.IsValid() && active.isLoaded)
                {
                    targetQuery.Begin(active);
                    foreach (GameObject root in targetQuery.Roots)
                    {
                        Inspect(ref inspected);
                        if (parts == null || root.name == parts[0])
                            targetQuery.Push(root.transform, 1);
                    }
                }
                while (targetQuery.Count > 0)
                {
                    var entry = targetQuery.Pop();
                    Transform current = entry.Node;
                    bool match;
                    if (parts == null)
                    {
                        string id = current.TryGetComponent(out PlayScenarioTarget marker) ? marker.TargetId : null;
                        match = id == step.TargetId;
                    }
                    else
                        match = entry.Segment == parts.Length;
                    if (match)
                    {
                        matched++;
                        if (current.gameObject.activeInHierarchy)
                            activeCount++;
                        if (target == null)
                            target = current.gameObject;
                        if ((step.TargetId != null || !step.Count.HasValue) && matched > 1)
                            throw new PlayScenarioException(
                                new PlayScenarioFailure
                                {
                                    Code = ScenarioFailureCode.TargetAmbiguous,
                                    Target = step.TargetId ?? step.Target,
                                    Message = "Target is ambiguous in the active Player scene, including inactive objects.",
                                }
                            );
                    }
                    if (parts != null && entry.Segment == parts.Length)
                        continue;
                    for (int index = 0; index < current.childCount; index++)
                    {
                        Inspect(ref inspected);
                        Transform child = current.GetChild(index);
                        if (parts == null || child.name == parts[entry.Segment])
                            targetQuery.Push(child, entry.Segment + 1);
                    }
                }
            }
            finally
            {
                targetQuery.Clear();
            }
            int expected = step.Count ?? 1;
            string detail = "Exact Player matches: " + matched + "; expected: " + expected + "; active matches: " + activeCount + ".";
            if (matched != expected)
                return Pending(step, detail, matched == 0 ? ScenarioFailureCode.TargetMissing : ScenarioFailureCode.ConditionUnmet);
            if (expected == 0)
                return new PlayScenarioObservation(true, detail);
            bool expectedActive = step.Active ?? true;
            if (expectedActive ? activeCount != matched : activeCount != 0)
                return Pending(step, detail + " Waiting for active state.", ScenarioFailureCode.ConditionUnmet);
            if (step.Component != null && target.GetComponent(componentType) == null)
                return Pending(step, detail + " Waiting for component " + step.Component + ".", ScenarioFailureCode.ConditionUnmet);
            if (step.Action == "wait_object")
                return new PlayScenarioObservation(true, detail);
            if (step.Action == "wait_ui_focus")
                return PlayScenarioPlayerInput.ObserveFocus(step, target, PlayScenarioPlayerInput.Backend);
            if (toolkit)
                return UIToolkitScenarioInputAdapter.EvaluateForScenario(target, step.ElementName, step.ElementPath, step.ClickMode, logPolicy, ref counts);
            if (step.ClickMode == "raycast")
            {
                if (!(PlayScenarioPlayerInput.Backend is IUguiScenarioRaycastClickBackend raycast))
                    throw new InvalidOperationException("Runtime raycast backend is unavailable.");
                if (!raycast.TryRaycastClick(target, out _, out string clickDetail))
                    return Pending(step, clickDetail, ScenarioFailureCode.InputBlocked, "eligible first uGUI raycast hit at target center");
                return new PlayScenarioObservation(true, clickDetail);
            }
            if (!(PlayScenarioPlayerInput.Backend is IUguiScenarioClickBackend click))
                throw new InvalidOperationException("Runtime click backend is unavailable.");
            return new PlayScenarioObservation(click.TryClick(target, out _, out string directDetail), directDetail);
        }

        private void PrepareCondition(PlayScenarioStep step)
        {
            if (preparedTarget == step.Target && preparedTargetId == step.TargetId && preparedComponent == step.Component)
                return;
            string[] segments = step.Target?.Split('/');
            Type type = step.Component == null ? null : PlayScenarioPlayerCapabilities.ResolveComponent(step.Component);
            preparedTarget = step.Target;
            preparedTargetId = step.TargetId;
            preparedComponent = step.Component;
            targetSegments = segments;
            componentType = type;
        }

        private void Inspect(ref int inspected)
        {
            counts.HierarchyVisits++;
            if (++inspected > PlayScenarioHierarchyQuery.MaximumInspectedObjects)
                throw new InvalidOperationException("Target inspection exceeds the bounded hierarchy budget.");
        }

        private static PlayScenarioObservation Pending(PlayScenarioStep step, string detail, string code, string expected = null) =>
            new PlayScenarioObservation(
                false,
                detail,
                new PlayScenarioFailure
                {
                    Code = code,
                    Message = detail,
                    Target = step.TargetId ?? step.Target,
                    Expected = expected,
                    Actual = expected == null ? null : detail,
                }
            );

        public void Release()
        {
            targetQuery.Release();
            try
            {
                ReleaseInput();
            }
            finally
            {
                sceneOperation.Release();
                sceneScope.Release();
                preparedTarget = null;
                preparedTargetId = null;
                preparedComponent = null;
                targetSegments = null;
                componentType = null;
                subscriptionCount = null;
            }
        }
    }
}
