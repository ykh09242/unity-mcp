using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using MCPForUnity.Editor.Services.PlayScenarios;
using MCPForUnity.Editor.Services.Transport;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace MCPForUnity.Editor.Windows.PlayScenarios
{
    /// <summary>Builds step fields. Selection is copied to a string selector and never retained.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class PlayScenarioStepEditor
    {
        private static readonly List<string> Actions = new List<string>
        {
            "load_scene",
            "click_ui",
            "wait_scene",
            "set_active_scene",
            "unload_scene",
            "wait_object",
            "wait_ui_focus",
            "reset_state",
            "wait_state",
            "mark_events",
            "wait_events",
            "input",
        };

        private static string ActionLabel(string action) =>
            action == "load_scene" ? "Load a scene"
            : action == "click_ui" ? "Click a UI element"
            : action == "wait_scene" ? "Wait for a scene"
            : action == "set_active_scene" ? "Set the active scene"
            : action == "unload_scene" ? "Unload a scene"
            : action == "wait_object" ? "Wait for an object"
            : action == "wait_ui_focus" ? "Wait for uGUI focus"
            : action == "reset_state" ? "Reset registered state"
            : action == "wait_state" ? "Wait for a state value"
            : action == "mark_events" ? "Mark an event stream"
            : action == "wait_events" ? "Wait for events"
            : action == "input" ? "Send input"
            : "Choose an action";

        private static string ActionHelp(string action) =>
            action == "load_scene" ? "Open a scene in Single or Additive mode."
            : action == "click_ui" ? "Choose the exact UI target to click."
            : action == "wait_scene" ? "Continue when the scene is active, loaded or unloaded."
            : action == "set_active_scene" ? "Select a loaded scene as active for unscoped targets."
            : action == "unload_scene" ? "Unload an inactive scene. Select another active scene first if needed."
            : action == "wait_object" ? "Continue when the target is present and matches any optional conditions."
            : action == "wait_ui_focus" ? "Continue when the exact object holds EventSystem focus."
            : action == "reset_state" ? "Ask registered reset handlers to prepare the next repeat."
            : action == "wait_state" ? "Continue when a registered state value matches the expected value."
            : action == "mark_events" ? "Record the current position in a registered event stream."
            : action == "wait_events" ? "Wait for a count or ordered sequence of events after a mark in this stage."
            : "Send a keyboard, pointer or gamepad command.";

        private sealed class StateValueDraft
        {
            internal string Type;
            internal string Text;
        }

        private static readonly ConditionalWeakTable<PlayScenarioStep, StateValueDraft> StateValueDrafts =
            new ConditionalWeakTable<PlayScenarioStep, StateValueDraft>();

        internal static void Render(VisualElement stepList, PlayScenarioDefinition draft, Action<Action> edit, Action<string, bool> setMessage) =>
            Render(stepList, draft.Steps, "", edit, setMessage, bindings: draft.ParameterBindings);

        internal static void Render(
            VisualElement stepList,
            List<PlayScenarioStep> steps,
            string prefix,
            Action<Action> edit,
            Action<string, bool> setMessage,
            int limit = PlayScenarioDefinition.MaximumSteps,
            JArray bindings = null
        )
        {
            stepList.Clear();
            for (int index = 0; index < steps.Count; index++)
            {
                int position = index;
                PlayScenarioStep step = steps[index];
                string suffix = prefix + index;
                var card = new VisualElement { name = "step" + suffix };
                card.AddToClassList("scenario-step");
                var toolbar = Row();
                var number = new Label("Step " + (index + 1));
                number.AddToClassList("scenario-step-number");
                toolbar.Add(number);
                var up = ActionButton("Up", "moveStepUp" + suffix, () => MoveStep(stepList, steps, prefix, position, -1, edit, setMessage, limit, bindings));
                up.SetEnabled(index > 0);
                var down = ActionButton("Down", "moveStepDown" + suffix, () =>
                    MoveStep(stepList, steps, prefix, position, 1, edit, setMessage, limit, bindings)
                );
                down.SetEnabled(index < steps.Count - 1);
                toolbar.Add(up);
                toolbar.Add(down);
                var duplicate = ActionButton("Copy", "duplicateStep" + suffix, () =>
                    DuplicateStep(stepList, steps, prefix, position, edit, setMessage, limit, bindings)
                );
                duplicate.SetEnabled(steps.Count < limit);
                toolbar.Add(duplicate);
                toolbar.Add(
                    ActionButton("Remove", "deleteStep" + suffix, () => DeleteStep(stepList, steps, prefix, position, edit, setMessage, limit, bindings))
                );
                card.Add(toolbar);
                var stepName = new TextField("Step name") { name = "stepName" + suffix, value = step.Name };
                stepName.tooltip = "A short description of this step. This does not rename the saved scenario.";
                stepName.RegisterValueChangedCallback(evt => edit(() => step.Name = evt.newValue));
                card.Add(stepName);
                var action = new PopupField<string>("Action", Actions, Actions.IndexOf(step.Action), ActionLabel, ActionLabel) { name = "stepAction" + suffix };
                action.tooltip = ActionHelp(step.Action);
                action.RegisterValueChangedCallback(evt =>
                {
                    StateValueDrafts.Remove(step);
                    edit(() => steps[position] = ConvertAction(step, evt.newValue));
                    Render(stepList, steps, prefix, edit, setMessage, limit, bindings);
                });
                card.Add(action);
                if (step.Action == "input")
                    BuildInputFields(card, step, suffix, edit, setMessage);
                else if (step.Action == "reset_state")
                    BuildResetFields(card, step, suffix, edit);
                else if (step.Action == "wait_state")
                    BuildStateFields(card, step, suffix, edit);
                else if (step.Action == "mark_events" || step.Action == "wait_events")
                    BuildEventFields(card, step, suffix, edit);
                else if (IsSceneAction(step.Action))
                    BuildSceneFields(card, step, suffix, edit);
                else
                    BuildTargetFields(card, step, suffix, edit, setMessage);
                if (step.Action == "wait_ui_focus")
                    BuildSceneFields(card, step, suffix, edit, optional: true);
                if (step.Action == "click_ui")
                    BuildClickFields(card, step, suffix, edit);
                var timeout = new IntegerField("Timeout (s)") { name = "stepTimeout" + suffix, value = step.TimeoutSeconds };
                timeout.RegisterValueChangedCallback(evt => edit(() => step.TimeoutSeconds = evt.newValue));
                card.Add(timeout);
                if (step.Action == "wait_scene" || step.Action == "wait_object" || step.Action == "wait_state" || step.Action == "wait_ui_focus")
                    OptionalInteger(card, "Stable duration (ms)", "stepStable" + suffix, step.StableForMs, value => edit(() => step.StableForMs = value));
                if (step.Action == "wait_object")
                    BuildConditionFields(card, step, suffix, edit);
                bool observed = step.Performance != null || step.Screenshot != null;
                var evidence = new Foldout
                {
                    text = observed ? "Evidence · Configured" : "Evidence",
                    name = "stepEvidence" + suffix,
                    value = false,
                };
                BuildObservationFields(evidence, step, suffix, edit);
                evidence.RegisterValueChangedCallback(_ =>
                    evidence.text = step.Performance != null || step.Screenshot != null ? "Evidence · Configured" : "Evidence"
                );
                card.Add(evidence);
                CollapseHelp(card);
                stepList.Add(card);
            }
        }

        private static PlayScenarioStep ConvertAction(PlayScenarioStep step, string action) =>
            // Only these fields are shared by every action. Rebuild the variant so hidden
            // scene, selector, state and event fields cannot survive an action change.
            new PlayScenarioStep
            {
                Name = step.Name,
                Action = action,
                TimeoutSeconds = step.TimeoutSeconds,
                Performance = step.Performance,
                Screenshot = step.Screenshot,
                Scene = IsSceneAction(action) ? "" : null,
                Target = action == "click_ui" || action == "wait_object" || action == "wait_ui_focus" ? "" : null,
                ResetIds = action == "reset_state" ? new List<string>() : null,
                StateId = action == "wait_state" ? "" : null,
                StateEquals = action == "wait_state" ? new JValue("") : null,
                EventId = action == "mark_events" ? "" : null,
                EventMark = action == "mark_events" ? "" : null,
                EventSince = action == "wait_events" ? "" : null,
                EventName = action == "wait_events" ? "" : null,
                EventCount = action == "wait_events" ? 1 : (int?)null,
                Input =
                    action == "input"
                        ? new JObject
                        {
                            ["action"] = "key",
                            ["key"] = "Space",
                            ["frames"] = 1,
                        }
                        : null,
                ClickMode = action == "click_ui" ? "direct" : null,
            };

        private static void BuildEventFields(VisualElement card, PlayScenarioStep step, string index, Action<Action> edit)
        {
            if (step.Action == "mark_events")
            {
                AddEventTextField(card, "Event stream ID", "stepEventId" + index, step.EventId, value => edit(() => step.EventId = value));
                AddEventTextField(card, "Mark name", "stepEventMark" + index, step.EventMark, value => edit(() => step.EventMark = value));
                return;
            }

            AddEventTextField(card, "Since mark", "stepEventSince" + index, step.EventSince, value => edit(() => step.EventSince = value));
            const string byCount = "Event count";
            const string byOrder = "Ordered events";
            var mode = new PopupField<string>("Match", new List<string> { byCount, byOrder }, step.EventOrder == null ? 0 : 1)
            {
                name = "stepEventMode" + index,
            };
            var fields = new VisualElement();
            void RenderMatch()
            {
                fields.Clear();
                if (step.EventOrder != null)
                {
                    var order = new TextField("Event names (one per line)")
                    {
                        name = "stepEventOrder" + index,
                        multiline = true,
                        value = string.Join("\n", step.EventOrder),
                    };
                    order.RegisterValueChangedCallback(evt =>
                        edit(() => step.EventOrder = new List<string>(evt.newValue.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)))
                    );
                    fields.Add(order);
                    return;
                }

                AddEventTextField(fields, "Event name", "stepEventName" + index, step.EventName, value => edit(() => step.EventName = value));
                var count = new IntegerField("Occurrences") { name = "stepEventCount" + index, value = step.EventCount ?? 1 };
                count.RegisterValueChangedCallback(evt => edit(() => step.EventCount = evt.newValue));
                fields.Add(count);
            }
            mode.RegisterValueChangedCallback(evt =>
            {
                bool ordered = evt.newValue == byOrder;
                edit(() =>
                {
                    step.EventName = ordered ? null : "";
                    step.EventCount = ordered ? (int?)null : 1;
                    step.EventOrder = ordered ? new List<string>() : null;
                });
                RenderMatch();
            });
            card.Add(mode);
            card.Add(fields);
            RenderMatch();
        }

        private static void AddEventTextField(VisualElement container, string label, string name, string value, Action<string> change)
        {
            var field = new TextField(label) { name = name, value = value ?? "" };
            field.RegisterValueChangedCallback(evt => change(evt.newValue));
            container.Add(field);
        }

        private static void BuildInputFields(VisualElement card, PlayScenarioStep step, string index, Action<Action> edit, Action<string, bool> setMessage)
        {
            var payload = new TextField("Input command JSON")
            {
                name = "stepInput" + index,
                multiline = true,
                value = step.Input?.ToString(Formatting.Indented) ?? "{}",
            };
            payload.RegisterValueChangedCallback(evt =>
            {
                try
                {
                    JObject command = TransportJson.ParseObject(evt.newValue);
                    MCPForUnity.Editor.Tools.Input.InputSimulationRequest.ParseScenario(command);
                    edit(() => step.Input = command);
                }
                catch (Exception exception)
                {
                    edit(() => step.Input = null);
                    setMessage("Invalid input command: " + exception.Message, true);
                }
            });
            card.Add(payload);
            OptionalInteger(card, "Wait for input updates", "stepWaitFrames" + index, step.WaitFrames, value => edit(() => step.WaitFrames = value));
            card.Add(
                new Label(
                    "Commands include key, mouse, touch, wheel, gamepad and release_all. Press frames (1-36000) bound the hold. In recorded-draft scenarios, paired presses last until their release. Waits count game input updates on every host tick, independent of the poll interval. Devices release on failure, cancellation and iteration completion."
                )
            );
        }

        private static void BuildObservationFields(VisualElement card, PlayScenarioStep step, string index, Action<Action> edit)
        {
            var performance = new Toggle("Measure step performance") { name = "stepPerformanceEnabled" + index, value = step.Performance != null };
            var performanceFields = new VisualElement();
            Action renderPerformance = () =>
            {
                performanceFields.Clear();
                if (step.Performance == null)
                    return;
                PlayScenarioPerformanceOptions options = step.Performance;
                OptionalInteger(performanceFields, "Maximum duration (ms)", "stepMaxDuration" + index, options.MaxDurationMs, value =>
                    edit(() => options.MaxDurationMs = value)
                );
                OptionalInteger(performanceFields, "Maximum GC allocation per frame (bytes)", "stepMaxGc" + index, options.MaxGcAllocatedBytesPerFrame, value =>
                    edit(() => options.MaxGcAllocatedBytesPerFrame = value)
                );
                var frameEnabled = new Toggle("Maximum frame time p95 (ms)")
                {
                    name = "stepMaxFrameEnabled" + index,
                    value = options.MaxFrameTimeP95Ms.HasValue,
                };
                var frame = new DoubleField { name = "stepMaxFrame" + index, value = options.MaxFrameTimeP95Ms ?? 16.67 };
                frame.SetEnabled(frameEnabled.value);
                frameEnabled.RegisterValueChangedCallback(evt =>
                {
                    frame.SetEnabled(evt.newValue);
                    edit(() => options.MaxFrameTimeP95Ms = evt.newValue ? frame.value : (double?)null);
                });
                frame.RegisterValueChangedCallback(evt => edit(() => options.MaxFrameTimeP95Ms = evt.newValue));
                performanceFields.Add(frameEnabled);
                performanceFields.Add(frame);
                var limit = new IntegerField("Maximum frame samples") { name = "stepSampleLimit" + index, value = options.SampleLimit };
                limit.RegisterValueChangedCallback(evt => edit(() => options.SampleLimit = evt.newValue));
                performanceFields.Add(limit);
                performanceFields.Add(
                    new Label(
                        "Measures real complete frames while this step runs. Frame p95 uses nearest rank; GC uses GC Allocated In Frame. Missing counters, no complete frames or sample overflow fail selected frame budgets. Duration excludes screenshot capture."
                    )
                );
                CollapseHelp(performanceFields);
            };
            performance.RegisterValueChangedCallback(evt =>
            {
                edit(() => step.Performance = evt.newValue ? new PlayScenarioPerformanceOptions() : null);
                renderPerformance();
            });
            renderPerformance();
            card.Add(performance);
            card.Add(performanceFields);
            var screenshot = new Toggle("Capture screenshot after this step") { name = "stepScreenshotEnabled" + index, value = step.Screenshot != null };
            var screenshotFields = new VisualElement();
            Action renderScreenshot = () =>
            {
                screenshotFields.Clear();
                if (step.Screenshot == null)
                    return;
                PlayScenarioScreenshotOptions options = step.Screenshot;
                var name = new TextField("Checkpoint name") { name = "stepScreenshotName" + index, value = options.Name };
                name.RegisterValueChangedCallback(evt => edit(() => options.Name = evt.newValue));
                var width = new IntegerField("Expected rendered width") { name = "stepScreenshotWidth" + index, value = options.Width };
                width.RegisterValueChangedCallback(evt => edit(() => options.Width = evt.newValue));
                var height = new IntegerField("Expected rendered height") { name = "stepScreenshotHeight" + index, value = options.Height };
                height.RegisterValueChangedCallback(evt => edit(() => options.Height = evt.newValue));
                screenshotFields.Add(name);
                screenshotFields.Add(width);
                screenshotFields.Add(height);
                screenshotFields.Add(
                    new Label(
                        "Captures the composited frame after rendering. Configure Game View or Player resolution to match these dimensions. Capture is unavailable in batch/headless mode; mismatched dimensions or PNGs over 4 MiB fail the checkpoint."
                    )
                );
                CollapseHelp(screenshotFields);
            };
            screenshot.RegisterValueChangedCallback(evt =>
            {
                edit(() =>
                    step.Screenshot = evt.newValue
                        ? new PlayScenarioScreenshotOptions
                        {
                            Name = "checkpoint",
                            Width = 1280,
                            Height = 720,
                        }
                        : null
                );
                renderScreenshot();
            });
            renderScreenshot();
            card.Add(screenshot);
            card.Add(screenshotFields);
        }

        private static void BuildStateFields(VisualElement card, PlayScenarioStep step, string index, Action<Action> edit)
        {
            var id = new TextField("State ID") { name = "stepStateId" + index, value = step.StateId ?? "" };
            id.RegisterValueChangedCallback(evt => edit(() => step.StateId = evt.newValue));
            card.Add(id);
            if (step.StateCompare != null)
            {
                card.Add(new Label("Comparison: " + JObject.FromObject(step.StateCompare).ToString(Formatting.None)) { name = "stepStateComparison" + index });
                return;
            }
            var raw = StateValueDrafts.GetValue(step, value =>
            {
                JToken expected = value.StateEquals;
                return new StateValueDraft
                {
                    Type =
                        expected?.Type == JTokenType.Boolean ? "Boolean"
                        : expected?.Type == JTokenType.Integer ? "Integer"
                        : expected?.Type == JTokenType.Float ? "Number"
                        : "String",
                    Text = expected?.Type == JTokenType.String ? (string)expected : expected?.ToString(Formatting.None) ?? "",
                };
            });
            var types = new List<string> { "String", "Boolean", "Integer", "Number" };
            var type = new PopupField<string>("Value type", types, types.IndexOf(raw.Type)) { name = "stepStateType" + index };
            var valueField = new TextField("Expected value") { name = "stepStateValue" + index, value = raw.Text };
            var error = new Label { name = "stepStateError" + index };
            error.AddToClassList("scenario-error");
            error.text = TryStateScalar(raw.Type, raw.Text, out _) ? "" : StateScalarError(raw.Type);
            Action update = () =>
            {
                raw.Type = type.value;
                raw.Text = valueField.value;
                bool valid = TryStateScalar(raw.Type, raw.Text, out JToken token);
                error.text = valid ? "" : StateScalarError(raw.Type);
                edit(() => step.StateEquals = token);
            };
            type.RegisterValueChangedCallback(_ => update());
            valueField.RegisterValueChangedCallback(_ => update());
            card.Add(type);
            card.Add(valueField);
            card.Add(error);
            card.Add(
                new Label(
                    "Waits for an explicitly registered scalar state probe. IDs are case-sensitive stable IDs, as with reset_state. This action does not query scenes, hierarchy objects or reflected properties. Boolean: true/false; Integer: signed 64-bit; Number: finite invariant decimal; String: up to 1024 characters. Stable duration requires a continuous match."
                )
            );
        }

        private static string StateScalarError(string type) =>
            type == "String" ? "Enter a string of at most 1024 characters."
            : type == "Boolean" ? "Enter true or false."
            : type == "Integer" ? "Enter a signed 64-bit integer."
            : "Enter a finite number using invariant decimal or exponent notation.";

        private static bool TryStateScalar(string type, string text, out JToken token)
        {
            token = null;
            if (text == null)
                return false;
            if (type == "Boolean")
            {
                if (!bool.TryParse(text, out bool parsed))
                    return false;
                token = new JValue(parsed);
            }
            else if (type == "Integer")
            {
                if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                    return false;
                token = new JValue(parsed);
            }
            else if (type == "Number")
            {
                if (
                    !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed)
                    || double.IsNaN(parsed)
                    || double.IsInfinity(parsed)
                )
                    return false;
                token = new JValue(parsed);
            }
            else
            {
                if (text.Length > 1024)
                    return false;
                token = new JValue(text);
            }
            return true;
        }

        private static void BuildResetFields(VisualElement card, PlayScenarioStep step, string index, Action<Action> edit)
        {
            var ids = new TextField("Reset IDs (one per line)")
            {
                name = "stepResetIds" + index,
                multiline = true,
                value = string.Join("\n", step.ResetIds ?? new List<string>()),
            };
            ids.RegisterValueChangedCallback(evt =>
                edit(() => step.ResetIds = new List<string>(evt.newValue.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries)))
            );
            card.Add(ids);
            card.Add(
                new Label(
                    "Use 1–16 unique, case-sensitive stable IDs registered by reset participants. Place after load_scene in Setup to reset before each repeat. BeginReset runs once; completion is polled until this step's timeout."
                )
            );
        }

        private static bool IsSceneAction(string action) =>
            action == "load_scene" || action == "wait_scene" || action == "set_active_scene" || action == "unload_scene";

        private static void BuildSceneFields(VisualElement card, PlayScenarioStep step, string index, Action<Action> edit, bool optional = false)
        {
            var scene = new ObjectField(optional ? "Scene scope (optional)" : "Scene asset")
            {
                name = "stepSceneAsset" + index,
                objectType = typeof(SceneAsset),
                allowSceneObjects = false,
            };
            if (!string.IsNullOrEmpty(step.Scene))
                scene.SetValueWithoutNotify(AssetDatabase.LoadAssetAtPath<SceneAsset>(step.Scene));
            var path = new TextField("Scene path")
            {
                name = "stepScene" + index,
                value = step.Scene ?? "",
                isDelayed = true,
            };
            path.tooltip = "Choose a SceneAsset or enter its canonical Assets/.../*.unity path.";
            scene.RegisterValueChangedCallback(evt =>
            {
                string value = evt.newValue == null ? "" : AssetDatabase.GetAssetPath(evt.newValue);
                edit(() => step.Scene = optional && value.Length == 0 ? null : value);
                path.SetValueWithoutNotify(value);
            });
            path.RegisterValueChangedCallback(evt =>
            {
                edit(() => step.Scene = optional && string.IsNullOrEmpty(evt.newValue) ? null : evt.newValue);
                // Clear an old picker value when the manually entered path changes.
                scene.SetValueWithoutNotify(null);
            });
            scene.tooltip = path.tooltip;
            card.Add(scene);
            var manual = new Foldout
            {
                text = "Scene path",
                name = "stepScenePath" + index,
                value = false,
            };
            manual.Add(path);
            card.Add(manual);
            if (step.Action == "load_scene")
                AddSceneOption(card, "Load mode", "stepLoadMode" + index, step.LoadMode, new List<string> { "default", "single", "additive" }, value =>
                    edit(() => step.LoadMode = value)
                );
            else if (step.Action == "wait_scene")
                AddSceneOption(
                    card,
                    "Scene state",
                    "stepSceneState" + index,
                    step.SceneState,
                    new List<string> { "default", "active", "loaded", "unloaded" },
                    value => edit(() => step.SceneState = value)
                );
        }

        private static void AddSceneOption(VisualElement card, string label, string name, string value, List<string> choices, Action<string> change)
        {
            string Title(string choice) => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(choice ?? "");
            string Format(string choice) => choice == "default" ? Title(choices[1]) + " (default)" : Title(choice);
            var field = new PopupField<string>(label, choices, choices.IndexOf(value ?? "default"), Format, Format) { name = name };
            field.RegisterValueChangedCallback(evt => change(evt.newValue == "default" ? null : evt.newValue));
            card.Add(field);
        }

        private static void BuildTargetFields(VisualElement card, PlayScenarioStep step, string index, Action<Action> edit, Action<string, bool> setMessage)
        {
            var selector = new PopupField<string>("Target selector", new List<string> { "Hierarchy path", "Test ID" }, step.TargetId != null ? 1 : 0)
            {
                name = "stepTargetSelector" + index,
            };
            var fields = new VisualElement();
            Action renderTarget = () =>
            {
                fields.Clear();
                bool useId = step.TargetId != null;
                var target = new TextField(useId ? "Stable test ID" : "Exact hierarchy path")
                {
                    name = (useId ? "stepTargetId" : "stepTarget") + index,
                    value = (useId ? step.TargetId : step.Target) ?? "",
                };
                target.tooltip = useId
                    ? "Unique PlayScenarioTarget marker ID in the active scene, including inactive objects."
                    : "Exact active-scene hierarchy path, for example Canvas/StartButton or World/Player.";
                target.RegisterValueChangedCallback(evt =>
                    edit(() =>
                    {
                        if (useId)
                            step.TargetId = evt.newValue;
                        else
                            step.Target = evt.newValue;
                    })
                );
                fields.Add(target);
                fields.Add(ActionButton("Use Current Selection", "useSelection" + index, () =>
                    {
                        var selected = Selection.activeGameObject;
                        if (selected == null || !selected.scene.IsValid())
                        {
                            setMessage("Select a scene GameObject first.", true);
                            return;
                        }
                        if (
                            !useId
                            && (
                                string.IsNullOrEmpty(step.Scene)
                                    ? selected.scene != UnityEngine.SceneManagement.SceneManager.GetActiveScene()
                                    : !string.Equals(selected.scene.path, step.Scene, StringComparison.Ordinal)
                            )
                        )
                        {
                            setMessage("Choose an object in the step's scene, or the active scene when no scene is specified.", true);
                            return;
                        }
                        string value;
                        if (useId)
                        {
                            var marker = selected.GetComponent<MCPForUnity.Runtime.PlayScenarios.PlayScenarioTarget>();
                            if (marker == null || string.IsNullOrEmpty(marker.TargetId))
                            {
                                setMessage(
                                    "Selection needs a PlayScenarioTarget marker with a nonempty ID. Author the marker explicitly in the Inspector.",
                                    true
                                );
                                return;
                            }
                            value = marker.TargetId;
                        }
                        else
                        {
                            var names = new List<string>();
                            for (Transform current = selected.transform; current != null; current = current.parent)
                            {
                                if (string.IsNullOrWhiteSpace(current.name) || current.name.Contains("/"))
                                {
                                    setMessage("This hierarchy cannot be represented as a path. Use a target ID.", true);
                                    return;
                                }
                                names.Add(current.name);
                            }
                            names.Reverse();
                            value = string.Join("/", names);
                        }
                        edit(() =>
                        {
                            if (useId)
                                step.TargetId = value;
                            else
                                step.Target = value;
                        });
                        target.SetValueWithoutNotify(value);
                    }));
            };
            selector.RegisterValueChangedCallback(evt =>
            {
                edit(() =>
                {
                    step.TargetId = evt.newValue == "Test ID" ? "" : null;
                    step.Target = evt.newValue == "Hierarchy path" ? "" : null;
                });
                renderTarget();
            });
            card.Add(selector);
            card.Add(fields);
            renderTarget();
        }

        private static void BuildClickFields(VisualElement card, PlayScenarioStep step, string index, Action<Action> edit)
        {
            var click = new PopupField<string>(
                "uGUI click mode",
                new List<string> { "Direct handler", "Raycast + pointer events" },
                step.ClickMode == "raycast" ? 1 : 0
            )
            {
                name = "stepClickMode" + index,
            };
            click.RegisterValueChangedCallback(evt => edit(() => step.ClickMode = evt.newValue == "Raycast + pointer events" ? "raycast" : "direct"));
            card.Add(click);
            card.Add(
                new Label("Direct invokes the handler. Raycast checks the target at its center before dispatching pointer events. Neither mode sends OS input.")
            );
        }

        private static void OptionalInteger(VisualElement card, string label, string name, int? value, Action<int?> change)
        {
            var enabled = new Toggle(label) { name = name + "Enabled", value = value.HasValue };
            var field = new IntegerField { name = name, value = value ?? 0 };
            field.SetEnabled(value.HasValue);
            enabled.RegisterValueChangedCallback(evt =>
            {
                field.SetEnabled(evt.newValue);
                change(evt.newValue ? field.value : (int?)null);
            });
            field.RegisterValueChangedCallback(evt => change(evt.newValue));
            card.Add(enabled);
            card.Add(field);
        }

        private static void BuildConditionFields(VisualElement card, PlayScenarioStep step, string index, Action<Action> edit)
        {
            bool configured = step.Count.HasValue || step.Active.HasValue || step.Component != null || step.Property != null;
            var conditions = new Foldout
            {
                text = configured ? "Conditions · Configured" : "Conditions",
                name = "stepConditions" + index,
                value = false,
            };
            Action refreshCaption = () =>
                conditions.text =
                    step.Count.HasValue || step.Active.HasValue || step.Component != null || step.Property != null ? "Conditions · Configured" : "Conditions";
            conditions.RegisterCallback<ChangeEvent<bool>>(_ => refreshCaption());
            conditions.RegisterCallback<ChangeEvent<string>>(_ => refreshCaption());
            conditions.RegisterCallback<ChangeEvent<int>>(_ => refreshCaption());
            OptionalInteger(conditions, "Require exact count", "stepCount" + index, step.Count, value => edit(() => step.Count = value));
            var active = new PopupField<string>(
                "Active state",
                new List<string> { "Default (active)", "Active", "Inactive" },
                step.Active.HasValue ? (step.Active.Value ? 1 : 2) : 0
            )
            {
                name = "stepActive" + index,
            };
            active.RegisterValueChangedCallback(evt => edit(() => step.Active = evt.newValue == "Default (active)" ? (bool?)null : evt.newValue == "Active"));
            conditions.Add(active);
            var component = new TextField("Component full name")
            {
                name = "stepComponent" + index,
                value = step.Component ?? "",
                isDelayed = true,
            };
            component.RegisterValueChangedCallback(evt => edit(() => step.Component = string.IsNullOrEmpty(evt.newValue) ? null : evt.newValue));
            conditions.Add(component);
            var property = new Toggle("Require serialized property") { name = "stepPropertyEnabled" + index, value = step.Property != null };
            var fields = new VisualElement();
            var path = new TextField("Property path")
            {
                name = "stepPropertyPath" + index,
                value = step.Property?.Path ?? "",
                isDelayed = true,
            };
            JToken expected = step.Property?.Equals;
            var types = new List<string> { "String", "Boolean", "Integer", "Number" };
            int selected =
                expected?.Type == JTokenType.Boolean ? 1
                : expected?.Type == JTokenType.Integer ? 2
                : expected?.Type == JTokenType.Float ? 3
                : 0;
            var type = new PopupField<string>("Value type", types, selected) { name = "stepPropertyType" + index };
            var value = new TextField("Expected value")
            {
                name = "stepPropertyValue" + index,
                value = expected is JValue scalar ? Convert.ToString(scalar.Value, CultureInfo.InvariantCulture) : "",
                isDelayed = true,
            };
            var error = new Label { name = "stepPropertyError" + index };
            error.AddToClassList("scenario-error");
            var comparison = step.Property?.Compare;
            Action update = () =>
            {
                if (comparison != null)
                {
                    edit(() => step.Property = property.value ? new PlayScenarioPropertyCondition { Path = path.value, Compare = comparison } : null);
                    return;
                }
                JToken token = null;
                bool valid = true;
                if (type.value == "Boolean")
                {
                    valid = bool.TryParse(value.value, out bool parsed);
                    if (valid)
                        token = new JValue(parsed);
                }
                else if (type.value == "Integer")
                {
                    valid = long.TryParse(
                        value.value,
                        System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out long parsed
                    );
                    if (valid)
                        token = new JValue(parsed);
                }
                else if (type.value == "Number")
                {
                    valid =
                        double.TryParse(
                            value.value,
                            System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out double parsed
                        )
                        && !double.IsNaN(parsed)
                        && !double.IsInfinity(parsed);
                    if (valid)
                        token = new JValue(parsed);
                }
                else
                    token = new JValue(value.value);
                error.text = valid ? "" : "Enter a valid " + type.value.ToLowerInvariant() + " value.";
                edit(() => step.Property = property.value ? new PlayScenarioPropertyCondition { Path = path.value, Equals = token } : null);
            };
            property.RegisterValueChangedCallback(evt =>
            {
                fields.SetEnabled(evt.newValue);
                update();
            });
            path.RegisterValueChangedCallback(_ => update());
            type.RegisterValueChangedCallback(_ => update());
            value.RegisterValueChangedCallback(_ => update());
            fields.Add(path);
            if (step.Property?.Compare != null)
            {
                fields.Add(new Label("Comparison: " + JObject.FromObject(step.Property.Compare).ToString(Formatting.None)) { name = "stepComparison" + index });
            }
            else
            {
                fields.Add(type);
                fields.Add(value);
            }
            fields.Add(error);
            fields.SetEnabled(property.value);
            conditions.Add(property);
            conditions.Add(fields);
            conditions.Add(new Label("Component/property checks require one match. Count 0 forbids active/component/property checks."));
            CollapseHelp(conditions);
            card.Add(conditions);
        }

        private static IEnumerable<(JObject Binding, int Index, string Suffix)> BoundSteps(JArray bindings, string prefix)
        {
            if (bindings == null)
                yield break;
            string section = prefix.Length == 0 ? "steps" : prefix + "_steps";
            foreach (var binding in bindings.OfType<JObject>())
            {
                string[] parts = ((string)binding["path"] ?? "").Split(new[] { '/' }, 4);
                if (parts.Length == 4 && parts[1] == section && int.TryParse(parts[2], out int position))
                    yield return (binding, position, parts[3]);
            }
        }

        internal static void RemapBindings(JArray bindings, string prefix, int index, int? destination, bool duplicate)
        {
            string root = prefix.Length == 0 ? "/steps/" : "/" + prefix + "_steps/";
            foreach (var item in BoundSteps(bindings, prefix).ToArray())
            {
                int next = item.Index;
                if (duplicate && next == index)
                {
                    var copy = (JObject)item.Binding.DeepClone();
                    copy["path"] = root + (index + 1) + "/" + item.Suffix;
                    bindings.Add(copy);
                    continue;
                }
                if (!destination.HasValue)
                {
                    if (next > index)
                        next += duplicate ? 1 : -1;
                }
                else if (next == index)
                    next = destination.Value;
                else if (next == destination.Value)
                    next = index;
                if (next != item.Index)
                    item.Binding["path"] = root + next + "/" + item.Suffix;
            }
        }

        private static void DuplicateStep(
            VisualElement stepList,
            List<PlayScenarioStep> steps,
            string prefix,
            int index,
            Action<Action> edit,
            Action<string, bool> setMessage,
            int limit,
            JArray bindings
        )
        {
            if (steps.Count >= limit)
                return;
            var copy = JObject.FromObject(steps[index], JsonSerializer.Create()).ToObject<PlayScenarioStep>(JsonSerializer.Create());
            if ((bindings?.Count ?? 0) + BoundSteps(bindings, prefix).Count(item => item.Index == index) > 256)
            {
                setMessage("Copy would exceed the limit of 256 parameter bindings.", true);
                return;
            }
            edit(() =>
            {
                RemapBindings(bindings, prefix, index, null, true);
                steps.Insert(index + 1, copy);
            });
            Render(stepList, steps, prefix, edit, setMessage, limit, bindings);
        }

        private static void DeleteStep(
            VisualElement stepList,
            List<PlayScenarioStep> steps,
            string prefix,
            int index,
            Action<Action> edit,
            Action<string, bool> setMessage,
            int limit,
            JArray bindings
        )
        {
            if (BoundSteps(bindings, prefix).Any(item => item.Index == index))
            {
                setMessage("Remove this step's parameter bindings before deleting it.", true);
                return;
            }
            edit(() =>
            {
                RemapBindings(bindings, prefix, index, null, false);
                steps.RemoveAt(index);
            });
            Render(stepList, steps, prefix, edit, setMessage, limit, bindings);
        }

        private static void MoveStep(
            VisualElement stepList,
            List<PlayScenarioStep> steps,
            string prefix,
            int index,
            int offset,
            Action<Action> edit,
            Action<string, bool> setMessage,
            int limit,
            JArray bindings
        )
        {
            int destination = index + offset;
            if (destination < 0 || destination >= steps.Count)
                return;
            edit(() =>
            {
                RemapBindings(bindings, prefix, index, destination, false);
                var step = steps[index];
                steps.RemoveAt(index);
                steps.Insert(destination, step);
            });
            Render(stepList, steps, prefix, edit, setMessage, limit, bindings);
        }

        private static VisualElement Row()
        {
            var row = new VisualElement();
            row.AddToClassList("scenario-row");
            return row;
        }

        private static void CollapseHelp(VisualElement parent)
        {
            var notes = parent.Children().OfType<Label>().Where(label => string.IsNullOrEmpty(label.name) && label.text?.Length > 80).ToList();
            if (notes.Count == 0)
                return;
            var help = new Foldout { text = "Help", value = false };
            foreach (Label note in notes)
            {
                note.RemoveFromHierarchy();
                note.AddToClassList("scenario-note");
                help.Add(note);
            }
            parent.Add(help);
        }

        private static Button ActionButton(string text, string name, Action action) => new Button(action) { text = text, name = name };
    }
}
