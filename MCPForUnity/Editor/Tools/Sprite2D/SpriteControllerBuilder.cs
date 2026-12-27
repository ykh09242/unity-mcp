using System.Collections.Generic;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.Sprite2D
{
    internal static class SpriteControllerBuilder
    {
        internal static bool RefuseOccupied(string path, bool overwrite, SpriteDiagnosticBuilder diagnostics)
        {
            if (!DestinationOccupied(path, overwrite))
                return false;
            if (
                overwrite
                && AssetDatabase.LoadMainAssetAtPath(path) is AnimatorController controller
                && (
                    AssetPathUtility.PendingAssetEdits(controller) != null
                    || AssetDatabase.LoadAllAssetsAtPath(path).Any(item => item != null && EditorUtility.IsDirty(item))
                )
            )
                diagnostics.AddError("CONTROLLER_DIRTY", $"Controller '{path}' has unsaved edits.", "Save or discard the edits before rebuilding.");
            else
                diagnostics.AddError(
                    "CONTROLLER_EXISTS",
                    $"An asset already exists at '{path}'.",
                    overwrite ? "Choose another path or an editable controller." : "Set overwrite=true to replace it."
                );
            return true;
        }

        internal static bool DestinationOccupied(string controllerPath, bool overwrite)
        {
            string full = AssetPathUtility.GetFullAssetPath(controllerPath);
            if (Directory.Exists(full) || Directory.Exists(full + ".meta") || (!File.Exists(full) && File.Exists(full + ".meta")))
                return true;
            if (overwrite && File.Exists(full))
                return AssetDatabase.LoadMainAssetAtPath(controllerPath) is not AnimatorController controller
                    || AssetPathUtility.PendingAssetEdits(controller) != null
                    || AssetDatabase.LoadAllAssetsAtPath(controllerPath).Any(asset => asset != null && EditorUtility.IsDirty(asset));
            return (
                AssetPathUtility.IsAssetDestinationOccupied(controllerPath)
                || !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(controllerPath, AssetPathToGUIDOptions.OnlyExistingAssets))
            );
        }

        /// <summary>
        /// params:
        ///   clips            - [{name, path}] where path is an .anim asset path
        ///   controller_path  - output .controller path (required)
        ///   overwrite        - bool (default false)
        /// </summary>
        public static object Build(JObject @params, SpriteDiagnosticBuilder diagnostics)
        {
            var clipsToken = @params["clips"] as JArray;
            if (clipsToken == null || clipsToken.Count == 0)
                return diagnostics.Fail("BAD_PARAM", "'clips' array is required.");

            if (!SpriteParams.TryReadString(@params, "controller_path", null, out string controllerPath, out string pathError))
                return diagnostics.Fail("BAD_PARAM", pathError);
            if (string.IsNullOrEmpty(controllerPath))
                return diagnostics.Fail("BAD_PARAM", "'controller_path' is required.");

            if (!SpriteParams.TryReadBool(@params, "overwrite", false, out bool overwrite, out string overwriteError))
                return diagnostics.Fail("BAD_PARAM", overwriteError);

            var clips = new List<(string name, string path, bool? loop)>();
            foreach (JToken clipToken in clipsToken)
            {
                // Measured: a non-object clips entry threw InvalidCastException on a typed cast.
                if (!(clipToken is JObject cd))
                {
                    diagnostics.AddWarning("CLIP_NOT_AN_OBJECT", "A clips entry is not an object - skipped.", "Each clip must be an object with a 'name'.");
                    continue;
                }
                if (!SpriteParams.TryReadString(cd, "name", null, out string name, out string nameError))
                {
                    diagnostics.AddWarning("CLIP_BAD_NAME", $"{nameError} - skipped.", "Give the clip a string name.");
                    continue;
                }
                if (string.IsNullOrEmpty(name))
                {
                    diagnostics.AddWarning("CLIP_NO_NAME", "A clips entry has no name - skipped.", "Each clip must be an object with a 'name'.");
                    continue;
                }
                if (!SpriteParams.TryReadString(cd, "path", "", out string clipPath, out pathError))
                {
                    diagnostics.AddWarning("CLIP_BAD_PATH", $"Clip '{name}': {pathError} - skipped.");
                    continue;
                }
                clips.Add((name, clipPath, null));
            }

            var built = BuildController(clips, controllerPath, overwrite, diagnostics);
            if (diagnostics.HasErrors)
                return diagnostics.Fail();

            return new
            {
                success = true,
                controller_path = built.path,
                state_count = built.stateCount,
                diagnostics = diagnostics.Build(),
            };
        }

        internal static bool TryResolveControllerPath(string controllerPath, out string resolvedPath, out string error)
        {
            if (!SpriteParams.TryReadAssetPath(new JObject { ["controller_path"] = controllerPath?.Trim() }, "controller_path", out resolvedPath, out error))
                return false;
            if (AssetDatabase.IsValidFolder(resolvedPath))
            {
                error = $"'controller_path' names the folder '{resolvedPath}'; give the controller a file name inside it.";
                return false;
            }
            if (!resolvedPath.EndsWith(".controller", System.StringComparison.OrdinalIgnoreCase))
                resolvedPath += ".controller";

            // The suffix can select a different filesystem entry, including a link or junction.
            if (!SpriteParams.TryReadAssetPath(new JObject { ["controller_path"] = resolvedPath }, "controller_path", out resolvedPath, out error))
                return false;
            if (
                Path.GetFileName(resolvedPath).Equals(".controller", System.StringComparison.OrdinalIgnoreCase)
                || Directory.Exists(AssetPathUtility.GetFullAssetPath(resolvedPath))
            )
            {
                error = "'controller_path' must name a file under Assets/, not a folder or an empty file name.";
                return false;
            }
            return true;
        }

        /// <summary>Returns default when refused; the diagnostics say why. A non-null loop overrides the name guess.</summary>
        internal static (string path, int stateCount) BuildController(
            IEnumerable<(string name, string path, bool? loop)> clips,
            string controllerPath,
            bool overwrite,
            SpriteDiagnosticBuilder diagnostics
        )
        {
            if (!TryResolveControllerPath(controllerPath, out controllerPath, out string pathError))
            {
                diagnostics.AddError("BAD_PARAM", pathError);
                return default;
            }

            var entries = new List<(SpriteAnimEntry entry, AnimationClip clip)>();
            foreach (var (clipName, clipPath, loop) in clips)
            {
                if (!SpriteParams.TryReadAssetPath(new JObject { ["path"] = clipPath }, "path", out string safeClipPath, out _))
                {
                    diagnostics.AddWarning("CLIP_BAD_PATH", $"Clip '{clipName}': path '{clipPath}' must stay under Assets/ and cannot contain '..' - skipped.");
                    continue;
                }
                var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(safeClipPath);
                if (clip == null)
                {
                    diagnostics.AddWarning("CLIP_NOT_FOUND", $"Clip '{clipName}' not found at '{clipPath}' — skipped.");
                    continue;
                }
                var entry = SpriteNamingDetector.Detect(clipName);
                if (loop.HasValue)
                    entry.Loop = loop.Value;
                entries.Add((entry, clip));
            }

            if (entries.Count == 0)
            {
                diagnostics.AddError("NO_CLIPS", "No valid clips loaded.");
                return default;
            }

            var original = AssetDatabase.LoadMainAssetAtPath(controllerPath);
            string file = AssetPathUtility.GetFullAssetPath(controllerPath);
            string Version(string path) => File.Exists(path) ? AtomicAssetFile.DigestFile(path) : null;
            var expected = (Version(file), Version(file + ".meta"));
            if (RefuseOccupied(controllerPath, overwrite, diagnostics))
                return default;

            using var folders = new AssetFolderScope();
            folders.EnsureParentDirectory(controllerPath);

            if (
                RefuseOccupied(controllerPath, overwrite, diagnostics)
                || original != AssetDatabase.LoadMainAssetAtPath(controllerPath)
                || expected != (Version(file), Version(file + ".meta"))
            )
            {
                diagnostics.AddError("CONTROLLER_EXISTS", $"Destination '{controllerPath}' became occupied.");
                return default;
            }
            var controller = original as AnimatorController;
            if (controller == null)
                controller = AnimatorController.CreateAnimatorControllerAtPath(controllerPath);
            if (controller == null || AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath) != controller)
            {
                diagnostics.AddError(
                    "CONTROLLER_WRITE_FAILED",
                    $"Unity did not write '{controllerPath}'.",
                    "Check the Unity console for the AssetDatabase error."
                );
                return default;
            }
            var priorLayers = controller.layers;
            var priorParameters = controller.parameters;
            var retained = original == null ? null : new HashSet<Object>(AssetDatabase.LoadAllAssetsAtPath(controllerPath));
            var oldGraph = original == null ? null : OwnedGraph(controller);
            try
            {
                if (original != null)
                {
                    controller.parameters = System.Array.Empty<AnimatorControllerParameter>();
                    controller.layers = System.Array.Empty<AnimatorControllerLayer>();
                    controller.AddLayer("Base Layer");
                }
                PopulateGraph();
                EditorUtility.SetDirty(controller);
                AssetDatabase.SaveAssetIfDirty(controller);
            }
            catch
            {
                if (original != null)
                {
                    var added = OwnedGraph(controller);
                    added.ExceptWith(retained);
                    controller.layers = priorLayers;
                    controller.parameters = priorParameters;
                    Animation.ControllerBlendTrees.KeepSharedSubAssets(controller, added);
                    RemoveGraph(controller, added);
                }
                throw;
            }
            // Old layers stay recoverable until the replacement has been saved.
            // Unity's AddLayer/AddState APIs create incomplete intermediate Undo
            // records. Retire only the generated graph after its save succeeded.
            var replacement = OwnedGraph(controller);
            Undo.ClearUndo(controller);
            foreach (var item in replacement)
                Undo.ClearUndo(item);
            if (oldGraph != null)
            {
                oldGraph.ExceptWith(replacement);
                Animation.ControllerBlendTrees.KeepSharedSubAssets(controller, oldGraph);
                RemoveGraph(controller, oldGraph);
            }
            folders.Complete();
            return (controllerPath, controller.layers[0].stateMachine.states.Length);

            void PopulateGraph()
            {
                var rootSM = controller.layers[0].stateMachine;
                // Every transition below gets duration 0: sprite keys are object references, which
                // cannot blend, so a blend time would only delay the visible sprite change.

                // ── Parameters ──────────────────────────────────────────────────

                var locomotionPairs = entries.Where(e => e.entry.Category == SpriteAnimCategory.Locomotion).ToList();
                if (locomotionPairs.Count > 0)
                    controller.AddParameter("Speed", AnimatorControllerParameterType.Float);

                var triggerNames = entries
                    .Where(e =>
                        !string.IsNullOrEmpty(e.entry.TriggerName)
                        && (
                            e.entry.Category == SpriteAnimCategory.Combat
                            || e.entry.Category == SpriteAnimCategory.Jump
                            || e.entry.Category == SpriteAnimCategory.Object
                        )
                    )
                    .Select(e => e.entry.TriggerName)
                    .Distinct();
                foreach (var t in triggerNames)
                    controller.AddParameter(t, AnimatorControllerParameterType.Trigger);

                // ── Idle state ────────────────────────────────────────────────────

                var idlePairs = entries.Where(e => e.entry.Category == SpriteAnimCategory.Idle).ToList();
                AnimatorState idleState = null;
                if (idlePairs.Count > 0)
                {
                    idleState = rootSM.AddState("Idle");
                    idleState.motion = idlePairs[0].clip;
                    rootSM.defaultState = idleState;
                }
                // There is one Idle state, so a second idle clip is left out of the controller.
                foreach (var extra in idlePairs.Skip(1))
                    diagnostics.AddWarning(
                        "IDLE_CLIP_UNUSED",
                        $"Clip '{extra.entry.ClipName}' is also an idle clip, and the one Idle state plays '{idlePairs[0].entry.ClipName}', so '{extra.entry.ClipName}' got no state.",
                        "Rename it to include an action word such as attack, jump or hurt, and neither idle nor stand, then rebuild with overwrite=true.",
                        "Put it in its own controller."
                    );

                // ── Locomotion ────────────────────────────────────────────────────

                AnimatorState locomotionState = null;
                if (locomotionPairs.Count > 0)
                {
                    if (locomotionPairs.Count == 1)
                    {
                        var locoState = rootSM.AddState(locomotionPairs[0].entry.ClipName);
                        locoState.motion = locomotionPairs[0].clip;
                        locomotionState = locoState;
                        if (rootSM.defaultState == null)
                            rootSM.defaultState = locoState;
                        if (idleState != null)
                        {
                            var t1 = idleState.AddTransition(locoState);
                            t1.AddCondition(AnimatorConditionMode.Greater, 0.1f, "Speed");
                            t1.hasExitTime = false;
                            t1.duration = 0f;
                            var t2 = locoState.AddTransition(idleState);
                            t2.AddCondition(AnimatorConditionMode.Less, 0.1f, "Speed");
                            t2.hasExitTime = false;
                            t2.duration = 0f;
                        }
                    }
                    else
                    {
                        var blendState = rootSM.AddState("Locomotion");
                        var blendTree = new BlendTree
                        {
                            name = "LocomotionTree",
                            blendType = BlendTreeType.Simple1D,
                            blendParameter = "Speed",
                        };
                        // Off, or Unity silently redistributes the thresholds and the BlendValues
                        // below never reach the asset - measured live: walk/run wrote 1/2, read back 0/1.
                        blendTree.useAutomaticThresholds = false;
                        AssetDatabase.AddObjectToAsset(blendTree, controllerPath);

                        foreach (var pair in locomotionPairs.OrderBy(p => p.entry.BlendValue))
                            blendTree.AddChild(pair.clip, pair.entry.BlendValue);

                        blendState.motion = blendTree;
                        locomotionState = blendState;
                        if (rootSM.defaultState == null)
                            rootSM.defaultState = blendState;

                        if (idleState != null)
                        {
                            var t1 = idleState.AddTransition(blendState);
                            t1.AddCondition(AnimatorConditionMode.Greater, 0.1f, "Speed");
                            t1.hasExitTime = false;
                            t1.duration = 0f;
                            var t2 = blendState.AddTransition(idleState);
                            t2.AddCondition(AnimatorConditionMode.Less, 0.1f, "Speed");
                            t2.hasExitTime = false;
                            t2.duration = 0f;
                        }
                    }
                }

                // ── Trigger states (combat, jump, object) ─────────────────────────

                var triggerPairs = entries
                    .Where(e =>
                        e.entry.Category == SpriteAnimCategory.Combat
                        || e.entry.Category == SpriteAnimCategory.Jump
                        || e.entry.Category == SpriteAnimCategory.Object
                    )
                    .ToList();

                // Trigger -> the clip whose state it enters. Two Any State transitions on one trigger
                // always resolve to the same one, so the second could never fire and is not built;
                // its clip keeps a state, with its exit, for a script to play.
                var triggerOwners = new Dictionary<string, string>();
                foreach (var pair in triggerPairs)
                {
                    var state = rootSM.AddState(pair.entry.ClipName);
                    state.motion = pair.clip;

                    string trigger = pair.entry.TriggerName ?? pair.entry.ClipName;

                    if (triggerOwners.TryGetValue(trigger, out string owner))
                    {
                        diagnostics.AddWarning(
                            "TRIGGER_SHARED",
                            $"Clips '{owner}' and '{pair.entry.ClipName}' share the trigger '{trigger}', which plays '{owner}': no transition leads to '{pair.entry.ClipName}', so it plays only from a script.",
                            "Give each clip its own action word (attack, slash and punch are three different triggers), then rebuild with overwrite=true."
                        );
                    }
                    else
                    {
                        triggerOwners.Add(trigger, pair.entry.ClipName);
                        var tr = rootSM.AddAnyStateTransition(state);
                        tr.AddCondition(AnimatorConditionMode.If, 0, trigger);
                        tr.hasExitTime = false;
                        tr.duration = 0f;
                        // On, a repeated trigger restarts the clip. Off, Unity would leave that trigger
                        // set, and it would replay the state as soon as the Animator left it.
                        tr.canTransitionToSelf = true;
                    }

                    // A one-shot state hands control back to idle, else locomotion. With
                    // neither, the default is another one-shot, and exiting into it would
                    // just chain one stuck state into the next. A death gets no exit and holds
                    // its last frame; a trigger the game fires still leaves it, from Any State.
                    var exitTarget = idleState != null ? idleState : locomotionState;
                    if (exitTarget != null && !pair.entry.Loop && !pair.entry.Terminal)
                    {
                        var exitTr = state.AddTransition(exitTarget);
                        exitTr.hasExitTime = true;
                        exitTr.exitTime = 1f;
                        exitTr.hasFixedDuration = false;
                        exitTr.duration = 0f;
                    }
                }

                // ── Generic / single animation ───────────────────────────────────────

                foreach (var pair in entries.Where(e => e.entry.Category == SpriteAnimCategory.Generic))
                {
                    var state = rootSM.AddState(pair.entry.ClipName);
                    state.motion = pair.clip;
                    if (rootSM.defaultState == null)
                        rootSM.defaultState = state;
                    if (rootSM.defaultState != state)
                        diagnostics.AddWarning(
                            "STATE_UNREACHABLE",
                            $"Clip '{pair.entry.ClipName}' matches no action word, so no transition leads to its state: it plays only from a script, or after you rename the clip to an action word.",
                            "Rename the clip to include an action word such as attack, jump or hurt, then rebuild with overwrite=true."
                        );
                }
            }
        }

        private static HashSet<Object> OwnedGraph(AnimatorController controller)
        {
            var graph = new HashSet<Object>();
            string owner = AssetDatabase.GetAssetPath(controller);
            void Visit(Object item)
            {
                if (item == null || AssetDatabase.GetAssetPath(item) != owner || !graph.Add(item))
                    return;
                if (item is AnimatorStateMachine machine)
                {
                    foreach (var behaviour in machine.behaviours)
                        Visit(behaviour);
                    foreach (var child in machine.states)
                        Visit(child.state);
                    foreach (var child in machine.stateMachines)
                    {
                        Visit(child.stateMachine);
                        foreach (var transition in machine.GetStateMachineTransitions(child.stateMachine))
                            Visit(transition);
                    }
                    foreach (var transition in machine.anyStateTransitions)
                        Visit(transition);
                    foreach (var transition in machine.entryTransitions)
                        Visit(transition);
                }
                else if (item is AnimatorState state)
                {
                    foreach (var behaviour in state.behaviours)
                        Visit(behaviour);
                    foreach (var transition in state.transitions)
                        Visit(transition);
                    if (state.motion is BlendTree tree)
                        Visit(tree);
                }
                else if (item is BlendTree blend)
                    foreach (var child in blend.children)
                        if (child.motion is BlendTree nested)
                            Visit(nested);
            }
            foreach (var layer in controller.layers)
                Visit(layer.stateMachine);
            var states = graph.OfType<AnimatorState>().ToArray();
            foreach (var layer in controller.layers)
            {
                if (layer.syncedLayerIndex < 0)
                    continue;
                foreach (var state in states)
                {
                    if (layer.GetOverrideMotion(state) is BlendTree motion)
                        Visit(motion);
                    foreach (var behaviour in layer.GetOverrideBehaviours(state) ?? System.Array.Empty<StateMachineBehaviour>())
                        Visit(behaviour);
                }
            }
            return graph;
        }

        private static void RemoveGraph(AnimatorController controller, IEnumerable<Object> graph)
        {
            foreach (Object item in graph)
                if (item != null)
                {
                    Undo.ClearUndo(item);
                    Object.DestroyImmediate(item, true);
                }
            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssetIfDirty(controller);
        }
    }
}
