using System;
using System.Collections.Generic;
using MCPForUnity.Editor.Tools.Input;
using MCPForUnity.Runtime.PlayScenarios.UIToolkit;
using Newtonsoft.Json.Linq;
using UnityEngine.SceneManagement;

namespace MCPForUnity.Editor.Services.PlayScenarios
{
    /// <summary>A one-shot editor snapshot; it never loads a scene or dispatches input.</summary>
    internal static class PlayScenarioPreflight
    {
        internal static JObject Check(PlayScenarioDefinition definition)
        {
            var checks = new JArray();
            bool valid = true;
            void Add(string stage, int index, string name, string status, string detail)
            {
                valid &= status != "failed";
                checks.Add(
                    new JObject
                    {
                        ["stage"] = stage,
                        ["index"] = index,
                        ["name"] = name,
                        ["status"] = status,
                        ["detail"] = PlayScenarioEngine.Bounded(detail, 2048),
                    }
                );
            }
            JObject Result() =>
                new JObject
                {
                    ["success"] = true,
                    ["data"] = new JObject { ["valid"] = valid, ["checks"] = checks },
                };
            try
            {
                if (definition == null)
                    throw new ArgumentException("A scenario definition is required.");
                definition = PlayScenarioParameters.Materialize(definition);
            }
            catch (Exception exception)
            {
                Add("definition", -1, "definition", "failed", exception.Message);
                return Result();
            }

            if (definition.Draft == true)
                Add("definition", -1, "draft", "failed", "Recorded drafts require review and draft=false before execution.");

            Scene activeScene = SceneManager.GetActiveScene();
            string expectedActiveScene = null;
            void CheckStage(string stage, List<PlayScenarioStep> steps)
            {
                for (int index = 0; index < steps.Count; index++)
                {
                    PlayScenarioStep step = steps[index];
                    if (step.Performance != null)
                        Add(
                            stage,
                            index,
                            step.Name + " performance",
                            "deferred",
                            "Duration and selected complete-frame counters are evaluated only at runtime. Counter availability and sample completeness cannot be certified by preflight."
                        );
                    if (step.Screenshot != null)
                        Add(
                            stage,
                            index,
                            step.Name + " screenshot",
                            "deferred",
                            "Composited end-of-frame capture and expected resolution are validated at runtime on a running graphical host; batch/headless capture is unavailable."
                        );
                    try
                    {
                        if (step.Action == "load_scene" || step.Action == "wait_scene" || step.Action == "unload_scene" || step.Action == "set_active_scene")
                        {
                            UnityPlayScenarioHost.RequireSceneAsset(step.Scene);
                            expectedActiveScene = ExpectedActiveSceneAfter(step, expectedActiveScene);
                            string detail =
                                "The permitted scene asset exists. Runtime " + (step.Action == "load_scene" ? "reload" : "readiness") + " is deferred.";
                            Add(stage, index, step.Name, "passed", detail);
                            continue;
                        }
                        if (step.Action == "input")
                        {
                            var backend = MCPForUnity.Runtime.PlayScenarios.PlayScenarioPlayerInput.CreateInputBackend?.Invoke();
                            try
                            {
                                if (step.Input["action"].Value<string>() != "release_all" && (backend == null || !backend.Available))
                                    throw new InvalidOperationException(
                                        backend?.UnavailableReason ?? "Scenario input requires the optional Input System backend."
                                    );
                                Add(
                                    stage,
                                    index,
                                    step.Name,
                                    "deferred",
                                    "Bounded virtual device input and actual input update completion are deferred; no input was dispatched."
                                );
                            }
                            finally
                            {
                                backend?.ReleaseAll();
                            }
                            continue;
                        }
                        if (step.Action == "mark_events" || step.Action == "wait_events")
                        {
                            Add(
                                stage,
                                index,
                                step.Name,
                                "deferred",
                                "Event stream ownership, fences and bounded occurrence evidence are evaluated only at runtime; no journal was accessed."
                            );
                            continue;
                        }
                        if (step.Action == "wait_state")
                        {
                            Add(
                                stage,
                                index,
                                step.Name,
                                "deferred",
                                "Explicit state provider resolution and scalar reads are deferred until runtime; no provider was read."
                            );
                            continue;
                        }
                        if (step.Action == "reset_state")
                        {
                            Add(
                                stage,
                                index,
                                step.Name,
                                "deferred",
                                "Explicit reset participant resolution and reset execution are deferred until runtime; no participant was invoked."
                            );
                            continue;
                        }
                        PlayScenarioObjectCondition.ValidateSelector(step);
                        string[] segments = step.TargetId == null ? PlayScenarioObjectCondition.ParseTarget(step.Target) : null;
                        Type componentType = PlayScenarioObjectCondition.ValidateCondition(step);
                        bool toolkit =
                            step.Action == "click_ui"
                            && UIToolkitScenarioInputAdapter.ValidateRequest(step.UiBackend, step.ElementName, step.ElementPath, step.ClickMode);
                        if (step.Action == "click_ui" && !toolkit && ManageInput.UguiBackend == null)
                            throw new InvalidOperationException("uGUI scenario UI clicks require the optional uGUI input backend.");
                        if (!toolkit && step.ClickMode == "raycast" && !(ManageInput.UguiBackend is IUguiScenarioRaycastClickBackend))
                            throw UnityPlayScenarioHost.CapabilityFailure(step, "The optional uGUI backend does not support raycast-verified clicks.");
                        if (step.Action == "wait_ui_focus" && !(ManageInput.UguiBackend is IUguiScenarioFocusBackend))
                            throw new InvalidOperationException("wait_ui_focus requires the optional uGUI focus backend.");
                        if (step.Scene != null)
                        {
                            UnityPlayScenarioHost.RequireSceneAsset(step.Scene);
                            Add(
                                stage,
                                index,
                                step.Name,
                                "deferred",
                                "Exact scene-scoped target identity and runtime loaded state are deferred; no scene effect or target callback was dispatched."
                            );
                            continue;
                        }
                        if (!activeScene.IsValid() || !activeScene.isLoaded || !string.Equals(activeScene.path, expectedActiveScene, StringComparison.Ordinal))
                        {
                            Add(stage, index, step.Name, "deferred", "Target inspection is deferred until its expected scene is active; no scene was loaded.");
                            continue;
                        }
                        var matches =
                            step.TargetId != null
                                ? PlayScenarioObjectCondition.ResolveId(activeScene, step.TargetId)
                                : PlayScenarioObjectCondition.Resolve(activeScene, segments);
                        if (step.Property != null && matches.Count == 1)
                        {
                            var component = matches.Target.GetComponent(componentType);
                            if (component != null)
                                PlayScenarioObjectCondition.ReadScalar(component, step.Property, out _);
                        }
                        PlayScenarioObservation observation = PlayScenarioObjectCondition.Observe(step, matches, componentType);
                        if (step.Action == "click_ui")
                            Add(
                                stage,
                                index,
                                step.Name,
                                "deferred",
                                observation.Detail
                                    + (
                                        toolkit
                                            ? " UI Toolkit document/panel/element readiness and direct Button submit activation are deferred; no input was sent."
                                            : " Click dispatch is deferred; no input was sent."
                                    )
                            );
                        else if (step.Action == "wait_ui_focus")
                            Add(stage, index, step.Name, "deferred", "EventSystem focus is evaluated at runtime; no input was sent.");
                        else if (!observation.Ready || step.StableForMs.GetValueOrDefault() > 0)
                            Add(
                                stage,
                                index,
                                step.Name,
                                "deferred",
                                observation.Detail + " Runtime readiness and uninterrupted stability require scenario execution."
                            );
                        else
                            Add(stage, index, step.Name, "passed", "Current scene snapshot: " + observation.Detail);
                    }
                    catch (Exception exception)
                    {
                        Add(stage, index, step.Name, "failed", exception.Message);
                    }
                }
            }
            CheckStage("setup", definition.SetupSteps);
            CheckStage("main", definition.Steps);
            // Cleanup can begin after a failure anywhere in setup or main.
            expectedActiveScene = null;
            CheckStage("cleanup", definition.CleanupSteps);
            return Result();
        }

        private static string ExpectedActiveSceneAfter(PlayScenarioStep step, string current)
        {
            if (
                (step.Action == "load_scene" && step.LoadMode != "additive")
                || (step.Action == "wait_scene" && (step.SceneState == null || step.SceneState == "active"))
                || step.Action == "set_active_scene"
            )
                return step.Scene;
            if ((step.Action == "unload_scene" || step.SceneState == "unloaded") && string.Equals(step.Scene, current, StringComparison.Ordinal))
                return null;
            return current;
        }
    }
}
