using System;
using System.Collections.Generic;
using System.IO;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Tools.Recording;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Tools
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [InitializeOnLoad]
    [McpForUnityTool(
        "manage_recording",
        AutoRegister = false,
        Description = "Start, poll and stop bounded silent MP4 recordings of Game View or Scene View. Poll status explicitly using job_id."
    )]
    public static class ManageRecording
    {
        private const string HistoryKey = "MCPForUnity.Recording.History";
        private const string ExpiredIdPrefix = "MCPForUnity.Recording.Expired.";
        private const int HistoryLimit = 8;
        private const double FrameTimeoutSeconds = 5;
        private static readonly List<JObject> History = new List<JObject>();
        private static RecordingJob _active;
        private static string _rememberedJobId;
        private static SceneView _sceneView;
        private static RecordingFramePump _pump;
        private static RenderTexture _scaledRenderTexture;
        private static Texture2D _scaledTexture;
        private static Material _aspectMaterial;
        private static bool _sceneCaptureQueued;
        private static EditorApplication.CallbackFunction _sceneCapture;
        private static double _lastFrameAt;

        static ManageRecording()
        {
            try
            {
                foreach (var entry in JArray.Parse(SessionState.GetString(HistoryKey, "[]")))
                    if (entry is JObject summary && History.Count < HistoryLimit)
                        History.Add(summary);
            }
            catch (JsonException ex)
            {
                McpLog.Debug("Recording history unavailable: " + ex.Message);
            }
        }

        public static object HandleCommand(JObject parameters)
        {
            try
            {
                var p = new ToolParams(parameters ?? new JObject());
                switch (p.Get("action"))
                {
                    case "capabilities":
                        return new SuccessResponse("Recording capabilities.", Capabilities());
                    case "start":
                        return Start(p);
                    case "status":
                        return Status(p.Get("job_id"), false);
                    case "stop":
                        return Status(p.Get("job_id"), true);
                    default:
                        return new ErrorResponse("action must be 'capabilities', 'start', 'status' or 'stop'.");
                }
            }
            catch (Exception ex)
            {
                return new ErrorResponse("Recording request failed: " + ex.Message);
            }
        }

        private static JObject Capabilities()
        {
            bool platformSupported = Application.platform == RuntimePlatform.WindowsEditor || Application.platform == RuntimePlatform.OSXEditor;
            return new JObject
            {
                ["supported"] = platformSupported && !Application.isBatchMode,
                ["platform"] = Application.platform.ToString(),
                ["reason"] =
                    !platformSupported ? "Unity MediaEncoder MP4 recording is supported here only on Windows and macOS Editors; Linux recording is unsupported."
                    : Application.isBatchMode ? "Recording requires an interactive Editor with a rendered view."
                    : null,
                ["format"] = "mp4",
                ["supports_start_job_id"] = true,
                ["encoder"] = "UnityEditor.Media.MediaEncoder",
                ["codec_support"] = "Encoder creation is checked at start; native codec availability depends on the Editor and operating system.",
                ["capture_sources"] = OptionalUnityModules.ScreenCapture ? new JArray("game_view", "scene_view") : new JArray("scene_view"),
                ["game_view_supported"] = OptionalUnityModules.ScreenCapture,
                ["game_view_unavailable_reason"] = OptionalUnityModules.ScreenCapture ? null : OptionalUnityModules.ScreenCaptureUnavailableReason,
                ["game_view_requires_play_mode"] = true,
                ["game_view_requires_visible_focused_view"] = false,
                ["game_view_requires_rendered_frames"] = true,
                ["game_view_focus_policy"] =
                    "Focus is not checked or changed. Game View capture waits for rendered end-of-frame callbacks; an inactive or hidden Game View may stop delivering frames.",
                ["frame_timeout_seconds"] = FrameTimeoutSeconds,
                ["scene_view_requires_visible_view"] = true,
                ["audio_recorded"] = false,
                ["max_duration_seconds"] = RecordingOptions.MaxDurationSeconds,
                ["max_fps"] = RecordingOptions.MaxFps,
                ["max_dimension"] = RecordingOptions.MaxDimension,
                ["max_pixel_frames"] = RecordingOptions.MaxPixelFrames,
                ["output_root"] = RecordingOptions.DefaultFolder,
                ["aspect_modes"] = new JArray("stretch", "fit", "crop"),
                ["default_aspect_mode"] = "stretch",
                ["resolution_policy"] =
                    "stretch scales to width/height; fit preserves the full frame with black padding; crop fills the output with a centered crop.",
            };
        }

        private static object Start(ToolParams p)
        {
            string id = p.Get("job_id");
            if (p.GetRaw("job_id") != null)
            {
                if (!Guid.TryParseExact(id, "N", out var guid) || id != guid.ToString("N"))
                    return new ErrorResponse("A start job_id must be 32 lowercase hexadecimal characters.");
                var previous = FindJob(id, false);
                if (previous != null)
                    return previous;
                if (SessionState.GetBool(ExpiredIdPrefix + id, false))
                    return new ErrorResponse("The recording's retained result has expired. Use a new job_id for a new recording.");
            }
            else
                id = Guid.NewGuid().ToString("N");
            if (_active != null && _active.IsActive)
                return new ErrorResponse(
                    "A recording is already active. Stop it by job_id before starting another.",
                    _active.Snapshot(EditorApplication.timeSinceStartup)
                );
            var options = new RecordingOptions(
                p.Get("capture_source", "game_view"),
                p.GetInt("width", 1280).Value,
                p.GetInt("height", 720).Value,
                p.GetInt("fps", 15).Value,
                ReadDuration(p),
                p.Get("aspect_mode", "stretch")
            );
            var capabilities = Capabilities();
            if (!capabilities.Value<bool>("supported"))
                return new ErrorResponse(capabilities.Value<string>("reason"), capabilities);
            if (!PlayModeReadiness.IsEditorStable)
                return new ErrorResponse("Wait until the Editor finishes compiling, importing or changing Play Mode before recording.");
            if (options.Source == "game_view" && !OptionalUnityModules.ScreenCapture)
                return new ErrorResponse(OptionalUnityModules.ScreenCaptureUnavailableReason, capabilities);
            if (options.Source == "game_view" && (!EditorApplication.isPlaying || EditorApplication.isPaused))
                return new ErrorResponse(
                    "Game View recording requires running, unpaused Play Mode and rendered end-of-frame callbacks; focus is not checked or changed."
                );
            var sceneView = options.Source == "scene_view" ? SceneView.lastActiveSceneView : null;
            if (options.Source == "scene_view" && (sceneView == null || sceneView.camera == null))
                return new ErrorResponse("Open a visible Scene View before starting scene_view recording.");
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string outputPath = RecordingOptions.ResolveOutputPath(projectRoot, p.Get("output_folder"), p.Get("file_name"), id);
            double now = EditorApplication.timeSinceStartup;
            var job = new RecordingJob(id, options, projectRoot, outputPath, now, (path, config) => new UnityRecordingEncoder(path, config));
            _active = job;
            _sceneView = sceneView;
            _lastFrameAt = now;
            job.SetCleanup(Cleanup);
            try
            {
                EditorApplication.update += Tick;
                EditorApplication.playModeStateChanged += OnPlayModeChanged;
                AssemblyReloadEvents.beforeAssemblyReload += BeforeReload;
                EditorApplication.quitting += BeforeQuit;
                if (options.Source == "game_view")
                {
                    _pump = RecordingFramePump.Begin(CaptureGameFrame, PumpDestroyed);
                    EditorApplication.QueuePlayerLoopUpdate();
                }
                else
                {
                    _sceneCapture = SceneCaptureFor(job);
                    SceneView.duringSceneGui += OnSceneGui;
                    sceneView.Repaint();
                }
            }
            catch (Exception ex)
            {
                job.Finish("failed", "capture_setup_failed", EditorApplication.timeSinceStartup, ex.Message);
                Remember(job);
                return new ErrorResponse("Recording could not start: " + ex.Message, job.Snapshot(EditorApplication.timeSinceStartup));
            }
            return new SuccessResponse("Recording started. Poll status with job_id or stop to finalize the video.", job.Snapshot(now));
        }

        private static double ReadDuration(ToolParams p)
        {
            var token = p.GetRaw("duration_seconds");
            if (token == null)
                return 10;
            if (token.Type != JTokenType.Integer && token.Type != JTokenType.Float)
                throw new ArgumentException("duration_seconds must be a finite JSON number.");
            return token.Value<double>();
        }

        private static object Status(string id, bool stop)
        {
            if (string.IsNullOrWhiteSpace(id))
                return new ErrorResponse("job_id is required for recording status/stop.");
            return FindJob(id, stop)
                ?? new ErrorResponse("Unknown or expired recording job_id (the latest eight terminal jobs are retained in this Editor session).");
        }

        private static object FindJob(string id, bool stop)
        {
            if (_active != null && _active.Id == id)
            {
                if (stop)
                    _active.Finish("stopped", "stop_requested", EditorApplication.timeSinceStartup);
                else
                    _active.Tick(EditorApplication.timeSinceStartup);
                Remember(_active);
                return new SuccessResponse("Recording " + _active.Status + ".", _active.Snapshot(EditorApplication.timeSinceStartup));
            }
            var summary = History.Find(entry => entry.Value<string>("job_id") == id);
            return summary == null ? null : new SuccessResponse("Recording " + summary.Value<string>("status") + ".", summary.DeepClone());
        }

        private static void Tick()
        {
            var job = _active;
            if (job == null || !job.IsActive)
                return;
            double now = EditorApplication.timeSinceStartup;
            job.Tick(now);
            if (job.IsActive && job.Options.Source == "game_view" && (!EditorApplication.isPlaying || EditorApplication.isPaused))
                job.Finish("interrupted", "play_mode_paused_or_stopped", now);
            if (job.IsActive && now - _lastFrameAt > FrameTimeoutSeconds)
                job.Finish(
                    "failed",
                    "frame_timeout",
                    now,
                    "No rendered frame arrived for five seconds. Keep the capture view rendering; for Game View, keep Play Mode unpaused and make Game View visible. Focus is not checked or changed; switching views can suspend end-of-frame callbacks."
                );
            if (_sceneView != null && !_sceneCaptureQueued && job.IsDue(now))
                _sceneView.Repaint();
            Remember(job);
        }

        private static void CaptureGameFrame() => CaptureFrame(false);

        internal static EditorApplication.CallbackFunction SceneCaptureFor(RecordingJob job) =>
            () =>
            {
                // Unity can already have copied a delayCall before cleanup unregisters it.
                if (!ReferenceEquals(job, _active) || !job.IsActive)
                    return;
                _sceneCaptureQueued = false;
                CaptureFrame(true);
            };

        private static void OnSceneGui(SceneView sceneView)
        {
            if (
                _active == null
                || !_active.IsActive
                || sceneView != _sceneView
                || Event.current.type != EventType.Repaint
                || _sceneCaptureQueued
                || !_active.IsDue(EditorApplication.timeSinceStartup)
            )
                return;
            // GrabPixels after the whole Scene View repaint has completed, including overlays.
            _sceneCaptureQueued = true;
            EditorApplication.delayCall += _sceneCapture;
        }

        private static void CaptureFrame(bool scene)
        {
            var job = _active;
            if (job == null || !job.IsDue(EditorApplication.timeSinceStartup))
                return;
            Texture2D frame = null;
            try
            {
                if (scene)
                {
                    if (_sceneView == null)
                        throw new InvalidOperationException("The recorded Scene View was closed.");
                    frame = EditorWindowScreenshotUtility.CaptureSceneViewViewport(_sceneView, job.ValidateSourceBudget);
                }
                else
                {
                    job.ValidateSourceBudget(Screen.width, Screen.height);
                    frame = OptionalUnityModules.CaptureScreenshotAsTexture();
                }
                if (frame == null)
                    throw new InvalidOperationException("Capture returned no rendered frame.");
                var encoded = ScaleFrame(frame, job.Options);
                job.AddFrame(encoded, frame.width, frame.height, EditorApplication.timeSinceStartup);
                _lastFrameAt = EditorApplication.timeSinceStartup;
            }
            catch (Exception ex)
            {
                job.Finish("failed", "capture_failed", EditorApplication.timeSinceStartup, ex.Message);
            }
            finally
            {
                if (frame != null)
                    UnityEngine.Object.DestroyImmediate(frame);
                Remember(job);
            }
        }

        private static Texture2D ScaleFrame(Texture2D frame, RecordingOptions options)
        {
            if (frame.width == options.Width && frame.height == options.Height && frame.format == TextureFormat.RGBA32)
                return frame;
            bool srgb = UnityEngine.Experimental.Rendering.GraphicsFormatUtility.IsSRGBFormat(frame.graphicsFormat);
            if (
                _scaledRenderTexture != null
                && (
                    _scaledTexture == null
                    || _scaledTexture.width != options.Width
                    || _scaledTexture.height != options.Height
                    || UnityEngine.Experimental.Rendering.GraphicsFormatUtility.IsSRGBFormat(_scaledTexture.graphicsFormat) != srgb
                )
            )
                ReleaseResizeTargets();
            if (_scaledRenderTexture == null)
            {
                _scaledRenderTexture = new RenderTexture(
                    options.Width,
                    options.Height,
                    0,
                    RenderTextureFormat.ARGB32,
                    srgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear
                )
                {
                    hideFlags = HideFlags.HideAndDontSave,
                };
                if (!_scaledRenderTexture.Create())
                    throw new InvalidOperationException("Could not create recording resize render target.");
                _scaledTexture = new Texture2D(options.Width, options.Height, TextureFormat.RGBA32, false, !srgb) { hideFlags = HideFlags.HideAndDontSave };
            }
            var previous = RenderTexture.active;
            try
            {
                if (options.AspectMode == "stretch")
                    UnityEngine.Graphics.Blit(frame, _scaledRenderTexture);
                else
                {
                    if (_aspectMaterial == null)
                    {
                        var shader = Shader.Find("Hidden/MCPForUnity/RecordingAspect");
                        if (shader == null || !shader.isSupported)
                            throw new InvalidOperationException("The recording aspect resize shader is unavailable on this graphics device.");
                        _aspectMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                    }
                    float sourceAspect = (float)frame.width / frame.height;
                    float outputAspect = (float)options.Width / options.Height;
                    Vector2 scale = Vector2.one;
                    if (options.AspectMode == "fit")
                    {
                        if (sourceAspect < outputAspect)
                            scale.x = outputAspect / sourceAspect;
                        else
                            scale.y = sourceAspect / outputAspect;
                    }
                    else if (sourceAspect < outputAspect)
                        scale.y = sourceAspect / outputAspect;
                    else
                        scale.x = outputAspect / sourceAspect;
                    _aspectMaterial.SetVector("_AspectScale", new Vector4(scale.x, scale.y, 0, 0));
                    UnityEngine.Graphics.Blit(frame, _scaledRenderTexture, _aspectMaterial);
                }
                RenderTexture.active = _scaledRenderTexture;
                _scaledTexture.ReadPixels(new Rect(0, 0, options.Width, options.Height), 0, 0);
                _scaledTexture.Apply(false, false);
                return _scaledTexture;
            }
            finally
            {
                RenderTexture.active = previous;
            }
        }

        private static void Cleanup()
        {
            EditorApplication.update -= Tick;
            EditorApplication.delayCall -= _sceneCapture;
            _sceneCapture = null;
            EditorApplication.playModeStateChanged -= OnPlayModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload -= BeforeReload;
            EditorApplication.quitting -= BeforeQuit;
            SceneView.duringSceneGui -= OnSceneGui;
            _sceneCaptureQueued = false;
            _sceneView = null;
            try
            {
                if (_pump != null)
                    _pump.Cancel();
            }
            finally
            {
                _pump = null;
                ReleaseResizeTargets();
                if (_aspectMaterial != null)
                    UnityEngine.Object.DestroyImmediate(_aspectMaterial);
                _aspectMaterial = null;
            }
        }

        private static void ReleaseResizeTargets()
        {
            if (_scaledTexture != null)
                UnityEngine.Object.DestroyImmediate(_scaledTexture);
            _scaledTexture = null;
            if (_scaledRenderTexture != null)
            {
                _scaledRenderTexture.Release();
                UnityEngine.Object.DestroyImmediate(_scaledRenderTexture);
            }
            _scaledRenderTexture = null;
        }

        private static void Interrupt(string reason)
        {
            if (_active == null || !_active.IsActive)
                return;
            _active.Finish("interrupted", reason, EditorApplication.timeSinceStartup);
            Remember(_active);
        }

        private static void BeforeReload() => Interrupt("assembly_reload");

        private static void BeforeQuit() => Interrupt("editor_quit");

        private static void PumpDestroyed()
        {
            _pump = null; // OnDestroy is already in progress; cleanup must not destroy the helper twice.
            Interrupt("capture_helper_destroyed");
        }

        private static void OnPlayModeChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingPlayMode || state == PlayModeStateChange.ExitingEditMode)
                Interrupt("play_mode_changed");
        }

        private static void Remember(RecordingJob job)
        {
            if (job.IsActive || _rememberedJobId == job.Id)
                return;
            History.RemoveAll(entry => entry.Value<string>("job_id") == job.Id);
            History.Add(job.Snapshot(EditorApplication.timeSinceStartup));
            if (History.Count > HistoryLimit)
            {
                // Keep a session-only tombstone so replay cannot allocate a new encoder after result eviction.
                SessionState.SetBool(ExpiredIdPrefix + History[0].Value<string>("job_id"), true);
                History.RemoveAt(0);
            }
            SessionState.SetString(HistoryKey, new JArray(History).ToString(Formatting.None));
            _rememberedJobId = job.Id;
        }
    }
}
