using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace MCPForUnity.Editor.Tools.Sprite2D
{
    internal class SpriteClipInfo
    {
        public string name;
        public string path;
        public int frame_count;
        public float fps;
        public bool loop;
        public float duration;
    }

    internal static class SpriteClipBuilder
    {
        /// <summary>
        /// Builds AnimationClips out of sliced sprites and saves them as .anim assets.
        /// params:
        ///   path         - sprite texture asset path
        ///   clips        - [{name, start_frame, end_frame, fps (opt, def=12), loop (opt)}]
        ///   output_dir   - where the clips are written (default: the sprite's own folder)
        ///   overwrite    - bool (default false); an existing clip is kept unless this is true
        /// </summary>
        public static object SetupClips(JObject @params, SpriteDiagnosticBuilder diagnostics)
        {
            if (!SpriteParams.TryReadAssetPath(@params, "path", out string path, out string pathError))
                return diagnostics.Fail("BAD_PARAM", pathError);

            var clipsToken = @params["clips"] as JArray;
            if (clipsToken == null || clipsToken.Count == 0)
                return diagnostics.Fail("BAD_PARAM", "'clips' array is required.");

            if (!SpriteParams.TryReadBool(@params, "overwrite", false, out bool overwrite, out string overwriteError))
                return diagnostics.Fail("BAD_PARAM", overwriteError);

            if (!SpriteParams.TryReadString(@params, "output_dir", null, out string outputDir, out string dirError))
                return diagnostics.Fail("BAD_PARAM", dirError);

            var clips = CreateClips(path, clipsToken, outputDir, overwrite, diagnostics);
            if (diagnostics.HasErrors)
                return diagnostics.Fail();

            return new
            {
                success = true,
                sprite_path = path,
                clip_count = clips.Count,
                clips,
                diagnostics = diagnostics.Build(),
            };
        }

        /// <summary>`path` is already sanitized; `outputDir` null means the sprite's own folder.</summary>
        internal static List<SpriteClipInfo> CreateClips(string path, JArray clipsToken, string outputDir, bool overwrite, SpriteDiagnosticBuilder diagnostics)
        {
            var created = new List<SpriteClipInfo>();

            var frames = LoadFrames(path);

            if (frames.Length == 0)
            {
                diagnostics.AddError("NOT_FOUND", $"No sprites found at '{path}'. Run slice_sheet first.");
                return created;
            }

            outputDir = outputDir ?? Path.GetDirectoryName(path)?.Replace('\\', '/') ?? "Assets";

            if (!SpriteParams.TryReadAssetPath(new JObject { ["output_dir"] = outputDir }, "output_dir", out outputDir, out string dirError))
            {
                diagnostics.AddError("BAD_PARAM", dirError);
                return created;
            }
            var definitions = SpriteClipDefinition.ReadWritable(clipsToken, frames.Length, outputDir, overwrite, diagnostics);
            if (diagnostics.HasErrors)
                return created;

            foreach (var (clipName, clipPath, startFrame, frameCount, fps, loop, duration) in definitions)
            {
                using var folders = new AssetFolderScope();
                folders.EnsureFolder(outputDir);
                // Project import callbacks can change a destination after the batch preflight.
                if (!SpriteClipDefinition.IsWritable(clipName, clipPath, overwrite, diagnostics))
                    continue;

                var existing = AssetDatabase.LoadMainAssetAtPath(clipPath);
                string destination = AssetPathUtility.GetFullAssetPath(clipPath);
                string Version(string file) => File.Exists(file) ? AtomicAssetFile.DigestFile(file) : null;
                var version = (Version(destination), Version(destination + ".meta"));
                var clip = new AnimationClip { name = clipName };
                try
                {
                    clip.frameRate = fps;

                    var binding = new EditorCurveBinding
                    {
                        type = typeof(SpriteRenderer),
                        path = "",
                        propertyName = "m_Sprite",
                    };

                    var keyframes = new ObjectReferenceKeyframe[frameCount];
                    for (int i = 0; i < frameCount; i++)
                    {
                        keyframes[i] = new ObjectReferenceKeyframe { time = i / fps, value = frames[startFrame + i].Sprite };
                    }

                    AnimationUtility.SetObjectReferenceCurve(clip, binding, keyframes);

                    var settings = AnimationUtility.GetAnimationClipSettings(clip);
                    settings.loopTime = loop;
                    AnimationUtility.SetAnimationClipSettings(clip, settings);

                    // Curve and settings callbacks may have changed the destination since preflight.
                    if (
                        version != (Version(destination), Version(destination + ".meta"))
                        || existing != AssetDatabase.LoadMainAssetAtPath(clipPath)
                        || (existing != null && AssetPathUtility.PendingAssetEdits(existing) != null)
                    )
                    {
                        diagnostics.AddWarning(
                            "CLIP_DESTINATION_CONFLICT",
                            $"Clip '{clipName}': changed or unsaved destination - skipped.",
                            "Review the destination before retrying."
                        );
                        continue;
                    }
                    if (!SpriteClipDefinition.IsWritable(clipName, clipPath, overwrite, diagnostics))
                        continue;
                    if (existing is AnimationClip current)
                    {
                        // CreateAsset would detach every live motion referring to this clip.
                        var backup = Object.Instantiate(current);
                        backup.name = current.name;
                        try
                        {
                            EditorUtility.CopySerialized(clip, current);
                            EditorUtility.SetDirty(current);
                            AssetDatabase.SaveAssetIfDirty(current);
                        }
                        catch
                        {
                            EditorUtility.CopySerialized(backup, current);
                            throw;
                        }
                        finally
                        {
                            Object.DestroyImmediate(backup);
                        }
                    }
                    else
                        AssetDatabase.CreateAsset(clip, clipPath);
                    if (AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath) != (existing != null ? existing : clip))
                    {
                        diagnostics.AddWarning(
                            "CLIP_WRITE_FAILED",
                            $"Clip '{clipName}': Unity did not write '{clipPath}' - skipped.",
                            "Check the Unity console for the AssetDatabase error."
                        );
                        continue;
                    }

                    created.Add(
                        new SpriteClipInfo
                        {
                            name = clipName,
                            path = clipPath,
                            frame_count = frameCount,
                            fps = fps,
                            loop = loop,
                            duration = duration,
                        }
                    );
                    folders.Complete();
                }
                finally
                {
                    if (clip != null && !AssetDatabase.Contains(clip))
                        Object.DestroyImmediate(clip);
                }
            }

            // CreateAsset serialized each owned clip before it entered the result list.
            return created;
        }

        // Both actions use the legacy culture-sensitive natural order. Leading zeros can
        // produce identical keys, and multiple subassets can share an exact name.
        internal static (Sprite Sprite, long? FileId)[] LoadFrames(string path) =>
            AssetDatabase
                .LoadAllAssetsAtPath(path)
                .OfType<Sprite>()
                .Select(sprite => (Sprite: sprite, FileId: AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out _, out long id) ? (long?)id : null))
                .OrderBy(frame => NaturalSortKey(frame.Sprite.name))
                .ThenBy(frame => frame.Sprite.name, StringComparer.Ordinal)
                .ThenBy(frame => frame.FileId)
                .ToArray();

        // Plain string sort puts hero_10 before hero_2, which reorders the animation.
        private static string NaturalSortKey(string name)
        {
            var sb = new System.Text.StringBuilder();
            int i = 0;
            while (i < name.Length)
            {
                if (char.IsDigit(name[i]))
                {
                    int start = i;
                    while (i < name.Length && char.IsDigit(name[i]))
                        i++;
                    // Left-pad the run of digits so a lexicographic sort compares them numerically.
                    sb.Append(name.Substring(start, i - start).PadLeft(10, '0'));
                }
                else
                {
                    sb.Append(name[i++]);
                }
            }
            return sb.ToString();
        }
    }
}
