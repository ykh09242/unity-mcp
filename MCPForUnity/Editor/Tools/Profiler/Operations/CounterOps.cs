using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;
using Unity.Profiling;
using Unity.Profiling.LowLevel.Unsafe;
using UnityEditor;

namespace MCPForUnity.Editor.Tools.Profiler
{
    internal static class CounterOps
    {
        internal const int MaxRecordersPerCapture = 256;

        // Unity 2021.3 exposes this same built-in category as an internal property.
        private static readonly ProfilerCategory? Physics2DCategory =
            typeof(ProfilerCategory).GetProperty("Physics2D", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null)
            as ProfilerCategory?;

        internal static async Task<object> GetCountersAsync(JObject @params, CancellationToken cancellationToken = default)
        {
            var p = new ToolParams(@params);
            var categoryResult = p.GetRequired("category");
            if (!categoryResult.IsSuccess)
                return new ErrorResponse(categoryResult.ErrorMessage);

            string categoryName = categoryResult.Value;
            var resolved = ResolveCategory(categoryName, out string categoryError);
            if (resolved == null)
                return new ErrorResponse(categoryError);
            ProfilerCategory category = resolved.Value;

            // Get counter names: explicit list or discover all in category
            var counterNames = GetRequestedCounters(p, category);
            if (counterNames.Count > MaxRecordersPerCapture)
                return new ErrorResponse(
                    $"A capture supports at most {MaxRecordersPerCapture} counters. Request a smaller explicit counter selection.",
                    new
                    {
                        reason = "counter_limit",
                        requested = counterNames.Count,
                        maximum = MaxRecordersPerCapture,
                    }
                );
            if (counterNames.Count == 0)
                return new SuccessResponse(
                    $"No counters found in category '{categoryName}'.",
                    new { category = categoryName, counters = new Dictionary<string, object>() }
                );

            string collision = GetCounterKeyCollision(counterNames);
            if (collision != null)
                return new ErrorResponse(
                    $"Counter name '{collision}' conflicts with another counter's '_valid' or '_unit' metadata key. Query these counters separately."
                );

            // Start recorders
            var recorders = new List<ProfilerRecorder>();
            var data = new Dictionary<string, object>();
            var sampled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int remaining = 2;
            void Tick()
            {
                if (--remaining == 0)
                    sampled.TrySetResult(true);
            }
            void DisposeRecorders()
            {
                EditorApplication.update -= Tick;
                AssemblyReloadEvents.beforeAssemblyReload -= Abort;
                EditorApplication.quitting -= Abort;
                foreach (var recorder in recorders)
                    recorder.Dispose();
                recorders.Clear();
            }
            void Abort()
            {
                DisposeRecorders();
                sampled.TrySetCanceled();
            }
            using var stop = cancellationToken.Register(() => sampled.TrySetCanceled());
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                AssemblyReloadEvents.beforeAssemblyReload += Abort;
                EditorApplication.quitting += Abort;
                foreach (string name in counterNames)
                    recorders.Add(ProfilerRecorder.StartNew(category, name));

                EditorApplication.update += Tick;
                try
                {
                    EditorApplication.QueuePlayerLoopUpdate();
                }
                catch { /* throttled editor */ }
                await sampled.Task;
                cancellationToken.ThrowIfCancellationRequested();
                if (recorders.Count == 0)
                    throw new OperationCanceledException();

                // Read values — use GetSample(0) for last completed frame data;
                // CurrentValue is always 0 for per-frame render counters.
                for (int i = 0; i < recorders.Count; i++)
                {
                    var recorder = recorders[i];
                    string name = counterNames[i];
                    long value = 0;
                    bool valid = recorder.Valid;
                    if (valid && recorder.Count > 0)
                        value = recorder.GetSample(0).Value;
                    else if (valid)
                        value = recorder.CurrentValue;
                    data[name] = value;
                    data[name + "_valid"] = valid;
                    data[name + "_unit"] = valid ? recorder.UnitType.ToString() : "Unknown";
                }
            }
            finally
            {
                DisposeRecorders();
            }

            return new SuccessResponse($"Captured {counterNames.Count} counter(s) from '{categoryName}'.", new { category = categoryName, counters = data });
        }

        private static List<string> GetRequestedCounters(ToolParams p, ProfilerCategory category)
        {
            var explicitCounters = p.GetStringArray("counters", strict: true);
            if (explicitCounters != null && explicitCounters.Length > 0)
                return explicitCounters.Distinct(StringComparer.Ordinal).ToList();

            var allHandles = new List<ProfilerRecorderHandle>();
            ProfilerRecorderHandle.GetAvailable(allHandles);
            string requestedCategoryName = null;
            return allHandles
                .Select(h => ProfilerRecorderHandle.GetDescription(h))
                .Where(d => string.Equals(d.Category.Name, requestedCategoryName ??= category.Name, StringComparison.OrdinalIgnoreCase))
                .Select(d => d.Name)
                .OrderBy(n => n)
                .ToList();
        }

        private static string GetCounterKeyCollision(List<string> counterNames)
        {
            var names = new HashSet<string>(counterNames, StringComparer.Ordinal);
            foreach (string name in counterNames)
            {
                if (names.Contains(name + "_valid"))
                    return name + "_valid";
                if (names.Contains(name + "_unit"))
                    return name + "_unit";
            }
            return null;
        }

        private static readonly string[] ValidCategories = new[]
        {
            "Render",
            "Scripts",
            "Memory",
            "Physics",
            "Animation",
            "Audio",
            "Lighting",
            "Network",
            "Gui",
            "UI",
            "Ai",
            "Video",
            "Loading",
            "Input",
            "Vr",
            "Internal",
            "Particles",
            "FileIO",
            "VirtualTexturing",
        };

        internal static ProfilerCategory? ResolveCategory(string name, out string error)
        {
            error = null;
            switch (name.ToLowerInvariant())
            {
                case "render":
                    return ProfilerCategory.Render;
                case "scripts":
                    return ProfilerCategory.Scripts;
                case "memory":
                    return ProfilerCategory.Memory;
                case "physics":
                    return ProfilerCategory.Physics;
                case "physics2d":
                    if (!Physics2DCategory.HasValue)
                        error = "The installed Unity profiler does not expose the Physics2D category.";
                    return Physics2DCategory;
                case "animation":
                    return ProfilerCategory.Animation;
                case "audio":
                    return ProfilerCategory.Audio;
                case "lighting":
                    return ProfilerCategory.Lighting;
                case "network":
                    return ProfilerCategory.Network;
                case "gui":
                case "ui":
                    return ProfilerCategory.Gui;
                case "ai":
                    return ProfilerCategory.Ai;
                case "video":
                    return ProfilerCategory.Video;
                case "loading":
                    return ProfilerCategory.Loading;
                case "input":
                    return ProfilerCategory.Input;
                case "vr":
                    return ProfilerCategory.Vr;
                case "internal":
                    return ProfilerCategory.Internal;
                case "particles":
                    return ProfilerCategory.Particles;
                case "fileio":
                    return ProfilerCategory.FileIO;
                case "virtualtexturing":
                    return ProfilerCategory.VirtualTexturing;
                default:
                    string categories = string.Join(", ", ValidCategories);
                    error = $"Unknown category '{name}'. Valid: {categories}{(Physics2DCategory.HasValue ? ", Physics2D" : "")}";
                    return null;
            }
        }
    }
}
