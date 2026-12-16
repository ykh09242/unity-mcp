using System;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools.Input;
using MCPForUnity.Runtime.PlayScenarios;
using MCPForUnity.Runtime.PlayScenarios.UIToolkit;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnity.Editor.Services.PlayScenarios
{
    /// <summary>One-step Unity adapter. Scene objects are borrowed only during an evaluation.</summary>
    public sealed class UnityPlayScenarioHost : IPlayScenarioInputHost, IPlayScenarioHost, IPlayScenarioMetricsHost, IPlayScenarioQueryHost
    {
        private readonly PlayScenarioInputSession inputSession = new PlayScenarioInputSession();

        public void MaintainInput()
        {
            inputSession.Maintain();
            targetQuery.Maintain();
        }

        public void ReleaseInput() => inputSession.Release();

        private readonly PlayScenarioLogPolicy _logPolicy;
        private readonly bool sceneSemantics;
        private readonly PlayScenarioSceneOperation sceneOperation;
        private readonly PlayScenarioSceneScope sceneScope = new PlayScenarioSceneScope();
        private readonly PlayScenarioHierarchyQuery targetQuery = new();
        private const string SceneUnknownKey = "MCPForUnity.PlayScenario.SceneOperationUnknown";

        static UnityPlayScenarioHost()
        {
            PlayScenarioSceneOperation.RestoreReloadUnknown(SessionState.GetBool(SceneUnknownKey, false));
            // This observer deliberately outlives Service.Detach and host Release while a native lease is pending.
            AssemblyReloadEvents.beforeAssemblyReload += RetainSceneUncertainty;
        }

        private static void RetainSceneUncertainty() => SessionState.SetBool(SceneUnknownKey, PlayScenarioSceneOperation.CaptureReloadUnknown());

        internal static bool ObservePendingSceneOperation(out bool requiresRecovery)
        {
            // Generic admission can be the first observer after reload, before any host is constructed.
            PlayScenarioSceneOperation.RestoreReloadUnknown(SessionState.GetBool(SceneUnknownKey, false));
            return PlayScenarioSceneOperation.ObservePendingOperation(out requiresRecovery);
        }

        private PlayScenarioQueryCounts _queryCounts;

        public PlayScenarioQueryCounts CaptureQueryCounts() => _queryCounts;

        private string _loadPath;
        private string _targetPath;
        private string _targetId;
        private string[] _targetSegments;

        public UnityPlayScenarioHost(PlayScenarioLogPolicy logPolicy = null, bool sceneSemantics = false)
            : this(
                logPolicy,
                sceneSemantics,
                new PlayScenarioSceneOperation(sceneSemantics, (path, mode) =>
                    EditorSceneManager.LoadSceneAsyncInPlayMode(RequireSceneAsset(path), new LoadSceneParameters(mode))
                )
            ) { }

        internal UnityPlayScenarioHost(PlayScenarioLogPolicy logPolicy, bool sceneSemantics, PlayScenarioSceneOperation operation)
        {
            _logPolicy = logPolicy ?? new PlayScenarioLogPolicy();
            this.sceneSemantics = sceneSemantics;
            sceneOperation = operation ?? throw new ArgumentNullException(nameof(operation));
        }

        public PlayScenarioMetricsSnapshot CaptureMetrics(int iteration, long now) =>
            UnityPlayScenarioDiagnostics.CaptureMetrics(iteration, now, sceneOperation.HandleCount);

        public static JObject Preflight(PlayScenarioDefinition definition) => PlayScenarioPreflight.Check(definition);

        public static string DescribeTarget(PlayScenarioStep step)
        {
            if (step == null || (step.Target == null && step.TargetId == null))
                return "This step has no object target.";
            try
            {
                PlayScenarioObjectCondition.ValidateSelector(step);
                Scene scene = step.Scene == null ? SceneManager.GetActiveScene() : PlayScenarioSceneScope.Find(step.Scene);
                var matches =
                    step.TargetId != null
                        ? PlayScenarioObjectCondition.ResolveId(scene, step.TargetId)
                        : PlayScenarioObjectCondition.Resolve(scene, PlayScenarioObjectCondition.ParseTarget(step.Target));
                string summary =
                    (step.TargetId == null ? "Exact path matches: " : "Exact ID matches: ") + matches.Count + "; active matches: " + matches.ActiveCount + ".";
                Type componentType = PlayScenarioObjectCondition.ValidateCondition(step);
                if (componentType != null && matches.Count == 1)
                    summary += " " + PlayScenarioObjectCondition.Observe(step, matches, componentType).Detail;
                return PlayScenarioEngine.Bounded(summary, 2048);
            }
            catch (Exception exception)
            {
                return PlayScenarioEngine.Bounded("Target observation failed: " + exception.Message, 2048);
            }
        }

        public PlayScenarioObservation Evaluate(PlayScenarioStep step, bool firstPoll)
        {
            if (step == null)
                throw new ArgumentNullException(nameof(step));
            if (
                sceneSemantics
                && (step.Action == "load_scene" || step.Action == "wait_scene" || step.Action == "unload_scene" || step.Action == "set_active_scene")
            )
                return sceneOperation.Evaluate(step, firstPoll);
            switch (step.Action)
            {
                case "input":
                    return inputSession.Evaluate(step, firstPoll);
                case "load_scene":
                    return LoadScene(step.Scene, firstPoll);
                case "wait_scene":
                    return ObserveScene(step.Scene);
                case "wait_object":
                case "click_ui":
                case "wait_ui_focus":
                    PrepareTarget(step, firstPoll);
                    bool toolkit =
                        step.Action == "click_ui"
                        && UIToolkitScenarioInputAdapter.ValidateRequest(step.UiBackend, step.ElementName, step.ElementPath, step.ClickMode);
                    IUguiInputSimulationBackend backend = step.Action == "click_ui" && !toolkit ? ManageInput.UguiBackend : null;
                    if (step.Action == "click_ui" && !toolkit && backend == null)
                        throw CapabilityFailure(
                            step,
                            "uGUI scenario UI clicks require the optional uGUI input backend; select ui_backend=uitoolkit explicitly for a UIDocument Button."
                        );
                    if (step.Action == "click_ui" && !toolkit)
                    {
                        if (step.ClickMode != null && step.ClickMode != "direct" && step.ClickMode != "raycast")
                            throw new ArgumentException("click_mode must be direct or raycast.");
                        if (step.ClickMode == "raycast" && !(backend is IUguiScenarioRaycastClickBackend))
                            throw CapabilityFailure(step, "The optional uGUI backend does not support raycast-verified clicks.");
                    }
                    Type componentType = PlayScenarioObjectCondition.ValidateCondition(step);
                    Scene scene = step.Scene == null ? SceneManager.GetActiveScene() : sceneScope.Resolve(step.Scene, firstPoll);
                    if (!scene.IsValid() || !scene.isLoaded)
                        return new PlayScenarioObservation(false, "Waiting for a loaded active scene.");
                    var matches =
                        _targetId != null
                            ? PlayScenarioObjectCondition.ResolveId(scene, _targetId, ref _queryCounts, targetQuery)
                            : PlayScenarioObjectCondition.Resolve(scene, _targetSegments, ref _queryCounts, targetQuery);
                    PlayScenarioObservation observation = PlayScenarioObjectCondition.Observe(step, matches, componentType);
                    if (!observation.Ready || step.Action == "wait_object")
                        return observation;
                    if (step.Action == "wait_ui_focus")
                        return PlayScenarioPlayerInput.ObserveFocus(step, matches.Target, ManageInput.UguiBackend);
                    if (toolkit)
                        return UIToolkitScenarioInputAdapter.EvaluateForScenario(
                            matches.Target,
                            step.ElementName,
                            step.ElementPath,
                            step.ClickMode,
                            _logPolicy,
                            ref _queryCounts
                        );
                    return Click(step, matches.Target, backend);
                default:
                    throw new ArgumentException("Unsupported play scenario action.");
            }
        }

        private PlayScenarioObservation LoadScene(string scenePath, bool firstPoll)
        {
            if (firstPoll)
            {
                ReleaseBorrowedState();
                _loadPath = RequireSceneAsset(scenePath);
                sceneOperation.PollLegacyLoad(_loadPath, true);
                return new PlayScenarioObservation(false, "Scene reload requested; waiting for its operation to finish.");
            }
            if (_loadPath == null)
                throw new InvalidOperationException("The scenario scene load has not been started.");
            if (!sceneOperation.PollLegacyLoad(_loadPath, false))
                return new PlayScenarioObservation(false, "Waiting for the scene load operation.");
            return ObserveScene(_loadPath);
        }

        private static PlayScenarioObservation ObserveScene(string expectedPath)
        {
            Scene scene = SceneManager.GetActiveScene();
            bool ready = scene.IsValid() && scene.isLoaded && string.Equals(scene.path, expectedPath, StringComparison.Ordinal);
            string detail = ready ? "Expected scene is loaded and active." : "Waiting for the expected active scene.";
            return new PlayScenarioObservation(
                ready,
                detail,
                ready
                    ? null
                    : new PlayScenarioFailure
                    {
                        Code = ScenarioFailureCode.ConditionUnmet,
                        Expected = expectedPath + "; loaded=true; active=true",
                        Actual = scene.IsValid() ? scene.path + "; loaded=" + (scene.isLoaded ? "true" : "false") + "; active=true" : "no valid active scene",
                        Message = detail,
                    }
            );
        }

        internal static string RequireSceneAsset(string scenePath)
        {
            if (scenePath == null || !scenePath.StartsWith("Assets/", StringComparison.Ordinal) || !scenePath.EndsWith(".unity", StringComparison.Ordinal))
                throw new ArgumentException("Scene must be a permitted Assets/*.unity path.");
            string containedPath = AssetPathUtility.GetContainedAssetPath(scenePath);
            if (containedPath != scenePath)
                throw new ArgumentException("Scene must be a canonical Assets/*.unity path.");
            SceneAsset asset = AssetDatabase.LoadAssetAtPath<SceneAsset>(containedPath);
            if (asset == null)
                throw new InvalidOperationException("The scenario scene asset was not found.");
            if (!string.Equals(AssetDatabase.GetAssetPath(asset), containedPath, StringComparison.Ordinal))
                throw new ArgumentException("Scene must use its exact canonical asset path.");
            return containedPath;
        }

        private void PrepareTarget(PlayScenarioStep step, bool firstPoll)
        {
            PlayScenarioObjectCondition.ValidateSelector(step);
            if (!firstPoll && step.Target == _targetPath && step.TargetId == _targetId && (_targetSegments != null || _targetId != null))
                return;
            _targetSegments = step.TargetId == null ? PlayScenarioObjectCondition.ParseTarget(step.Target) : null;
            _targetPath = step.Target;
            _targetId = step.TargetId;
        }

        internal static PlayScenarioException CapabilityFailure(PlayScenarioStep step, string message) =>
            new PlayScenarioException(
                new PlayScenarioFailure
                {
                    Code = ScenarioFailureCode.CapabilityUnavailable,
                    Target = step.TargetId ?? step.Target,
                    Expected = (step.ClickMode ?? "direct") + " uGUI click backend",
                    Actual = "unavailable",
                    Message = message,
                }
            );

        private PlayScenarioObservation Click(PlayScenarioStep step, GameObject target, IUguiInputSimulationBackend backend)
        {
            object result;
            bool ready = true;
            string detail = null;
            string loggedError = null;
            void CaptureError(string message, string stackTrace, LogType type)
            {
                if (loggedError == null && _logPolicy.IsUnexpected(type.ToString(), message))
                    loggedError = type + ": " + PlayScenarioEngine.Bounded(message, 1024);
            }

            // ExecuteEvents logs listener exceptions instead of propagating them. Only
            // observe this synchronous dispatch; unrelated and later logs are not click failures.
            Application.logMessageReceived += CaptureError;
            try
            {
                if (step.ClickMode == "raycast")
                    ready = ((IUguiScenarioRaycastClickBackend)backend).TryRaycastClick(target, out result, out detail);
                else if (backend is IUguiScenarioClickBackend scenarioBackend)
                    ready = scenarioBackend.TryClick(target, out result, out detail);
                else
                    result = backend.Click(target);
            }
            finally
            {
                Application.logMessageReceived -= CaptureError;
            }
            if (loggedError != null)
                throw new InvalidOperationException("UI click logged an error: " + loggedError);
            if (!ready)
                return new PlayScenarioObservation(
                    false,
                    detail,
                    new PlayScenarioFailure
                    {
                        Code = ScenarioFailureCode.InputBlocked,
                        Target = step.TargetId ?? step.Target,
                        Expected = step.ClickMode == "raycast" ? "eligible first uGUI raycast hit at target center" : "ready direct uGUI click handler",
                        Actual = detail,
                        Message = detail,
                    }
                );
            if (!(result is IMcpResponse response) || !response.Success)
                throw new InvalidOperationException(result is ErrorResponse error ? error.Error : "The UI backend did not confirm a successful click.");
            return new PlayScenarioObservation(
                true,
                step.ClickMode == "raycast" ? "Raycast-verified UI click dispatched successfully." : "UI click dispatched successfully."
            );
        }

        public void Release()
        {
            try
            {
                ReleaseBorrowedState();
            }
            finally
            {
                sceneOperation.Release();
            }
        }

        private void ReleaseBorrowedState()
        {
            targetQuery.Release();
            try
            {
                ReleaseInput();
            }
            finally
            {
                sceneScope.Release();
                // Releasing a reference does not cancel Unity's scene load or destroy scene objects.
                _loadPath = null;
                _targetPath = null;
                _targetId = null;
                _targetSegments = null;
            }
        }
    }
}
