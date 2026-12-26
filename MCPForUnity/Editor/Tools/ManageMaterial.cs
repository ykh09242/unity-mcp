using System;
using System.Collections.Generic;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Tools.GameObjects;
using MCPForUnity.Editor.Tools.Graphics;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Tools
{
    [McpForUnityTool("manage_material", AutoRegister = false)]
    public static class ManageMaterial
    {
        public static object HandleCommand(JObject @params)
        {
            string action = @params["action"]?.ToString()?.ToLowerInvariant();
            if (string.IsNullOrEmpty(action))
            {
                return new ErrorResponse("Action is required");
            }

            if (
                action is "assign_material_to_renderer" or "set_renderer_color" or "get_render_state" or "set_render_state"
                && @params["search_method"] is JToken alias
            )
            {
                if (@params["searchMethod"] is JToken method && !JToken.DeepEquals(method, alias))
                    return new ErrorResponse("Provide one unambiguous search method.");
                @params = (JObject)@params.DeepClone();
                @params["searchMethod"] = alias;
                @params.Remove("search_method");
            }
            try
            {
                switch (action)
                {
                    case "ping":
                        return new SuccessResponse("pong", new { tool = "manage_material" });

                    case "create":
                        return CreateMaterial(@params);

                    case "set_material_shader_property":
                        return SetMaterialShaderProperty(@params);

                    case "set_material_color":
                        return SetMaterialColor(@params);

                    case "assign_material_to_renderer":
                        return AssignMaterialToRenderer(@params);

                    case "set_renderer_color":
                        return new ToolParams(@params).RefuseIgnored("set_renderer_color", "property") ?? SetRendererColor(@params);

                    case "get_material_info":
                        return GetMaterialInfo(@params);

                    case "get_render_state":
                        return MaterialRenderState.Handle(@params, false);

                    case "set_render_state":
                        return MaterialRenderState.Handle(@params, true);

                    default:
                        return new ErrorResponse($"Unknown action: {action}");
                }
            }
            catch (Exception ex)
            {
                return new ErrorResponse(ex.Message, new { stackTrace = ex.StackTrace });
            }
        }

        private static string NormalizePath(JToken pathToken)
        {
            if (pathToken != null && pathToken.Type != JTokenType.Null && pathToken.Type != JTokenType.String)
                throw new ArgumentException("'materialPath' must be a string or null.");
            string path = pathToken?.ToString();
            if (string.IsNullOrEmpty(path))
                return path;

            // Normalize separators and ensure Assets/ root
            path = AssetPathUtility.SanitizeAssetPath(path);

            // Ensure .mat extension
            if (!path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
            {
                path += ".mat";
            }

            return path;
        }

        private static void RequireCleanMaterialFile(Material material)
        {
            if (material == null || !AssetDatabase.Contains(material))
                return;
            string path = AssetDatabase.GetAssetPath(material);
            if (!AssetDatabase.IsNativeAsset(material))
                throw new InvalidOperationException("Importer-owned materials cannot be saved directly. Extract the material or use create_unique for color.");
            AssetPathUtility.GetFullAssetPath(path);
            // SaveAssetIfDirty writes the asset file, including any sub-assets sharing it.
            foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(path))
                if (asset != null && EditorUtility.IsDirty(asset))
                    throw new InvalidOperationException($"Material file has pending unsaved edits. Resolve them before editing: {path}");
        }

        private static object SetMaterialShaderProperty(JObject @params)
        {
            string materialPath = NormalizePath(@params["materialPath"]);
            string property = @params["property"]?.ToString();
            JToken value = @params["value"];

            if (string.IsNullOrEmpty(materialPath) || string.IsNullOrEmpty(property) || value == null)
            {
                return new ErrorResponse("materialPath, property, and value are required");
            }

            materialPath = AssetPathUtility.GetContainedAssetPath(materialPath);

            // Find material
            var findInstruction = new JObject { ["find"] = materialPath };
            Material mat = ObjectResolver.Resolve(findInstruction, typeof(Material)) as Material;

            if (mat == null)
            {
                return new ErrorResponse($"Could not find material at path: {materialPath}");
            }

            // Normalize alias/casing once for all code paths
            RequireCleanMaterialFile(mat);
            property = MaterialOps.ResolvePropertyName(mat, property);

            // 1. Try handling Texture instruction explicitly (ManageMaterial special feature)
            if (value.Type == JTokenType.Object)
            {
                // Check if it looks like an instruction
                if (value is JObject obj && (obj.ContainsKey("find") || obj.ContainsKey("method")))
                {
                    Texture tex = ObjectResolver.Resolve(obj, typeof(Texture)) as Texture;
                    int propertyIndex = mat.shader != null ? mat.shader.FindPropertyIndex(property) : -1;
                    if (tex != null && propertyIndex >= 0 && mat.shader.GetPropertyType(propertyIndex) == UnityEngine.Rendering.ShaderPropertyType.Texture)
                    {
                        Undo.RecordObject(mat, "Set Material Property");
                        mat.SetTexture(property, tex);
                        EditorUtility.SetDirty(mat);
                        AssetDatabase.SaveAssetIfDirty(mat);
                        return new SuccessResponse(
                            $"Set texture property {property} on {mat.name}",
                            new { verification = RenderingObservation.Material(mat, new[] { property }, expected: new JValue(tex.GetInstanceIDCompat())) }
                        );
                    }
                }
            }

            // 2. Fallback to standard logic via MaterialOps (handles Colors, Floats, Strings->Path)
            bool success = MaterialOps.TryPrepareShaderProperty(mat, property, value, UnityJsonSerializer.Instance, out var apply);

            if (success)
            {
                Undo.RecordObject(mat, "Set Material Property");
                apply();
                EditorUtility.SetDirty(mat);
                AssetDatabase.SaveAssetIfDirty(mat);
                return new SuccessResponse(
                    $"Set property {property} on {mat.name}",
                    new { verification = RenderingObservation.Material(mat, new[] { property }, expected: value) }
                );
            }
            else
            {
                return new ErrorResponse($"Failed to set property {property}. Value format might be unsupported or texture not found.");
            }
        }

        // The server sends normalized floats and omits color_range. Direct
        // and batch requests can still carry explicit byte components.
        private static Color RequestColor(JObject request, JToken token)
        {
            var range = request["color_range"] ?? request["colorRange"];
            if (request["color_range"] != null && request["colorRange"] != null && !JToken.DeepEquals(request["color_range"], request["colorRange"]))
                throw new ArgumentException("Conflicting color ranges.");
            if (range == null)
                return MaterialOps.ParseColor(token, UnityJsonSerializer.Instance);
            if (range.Type != JTokenType.String || (range.Value<string>() != "float" && range.Value<string>() != "byte"))
                throw new ArgumentException("color_range must be float or byte.");
            if (token.Type == JTokenType.String)
            {
                string text = token.Value<string>().Trim();
                if (text.StartsWith("#", StringComparison.Ordinal))
                {
                    if ((text.Length == 4 || text.Length == 7 || text.Length == 9) && ColorUtility.TryParseHtmlString(text, out Color parsed))
                        return parsed;
                    throw new ArgumentException("Invalid hex color.");
                }
                if (text.StartsWith("(", StringComparison.Ordinal) && text.EndsWith(")", StringComparison.Ordinal))
                    text = text.Substring(1, text.Length - 2);
                if (!text.StartsWith("[", StringComparison.Ordinal) && !text.StartsWith("{", StringComparison.Ordinal))
                    text = "[" + text + "]";
                token = JToken.Parse(text);
            }
            bool bytes = range.Value<string>() == "byte";
            float Channel(JToken value)
            {
                if (value == null || (value.Type != JTokenType.Integer && value.Type != JTokenType.Float && value.Type != JTokenType.String))
                    throw new ArgumentException("Color components must be numbers.");
                if (!bytes)
                    return value.ReadScalar<float>();
                // Check bounds before narrowing. A value just outside the byte
                // range can round to exactly zero or 255 as a float.
                double component = value.ReadScalar<double>();
                if (component < 0 || component > 255)
                    throw new ArgumentException("Byte color components must be in 0-255.");
                return (float)(component / 255d);
            }
            if (token is JObject channels)
                return new Color(Channel(channels["r"]), Channel(channels["g"]), Channel(channels["b"]), channels["a"] == null ? 1f : Channel(channels["a"]));
            if (token is JArray array && (array.Count == 3 || array.Count == 4))
                return new Color(Channel(array[0]), Channel(array[1]), Channel(array[2]), array.Count == 3 ? 1f : Channel(array[3]));
            throw new ArgumentException("Color requires RGB or RGBA components.");
        }

        private static object SetMaterialColor(JObject @params)
        {
            string materialPath = NormalizePath(@params["materialPath"]);
            JToken colorToken = @params["color"];
            string property = @params["property"]?.ToString();

            if (string.IsNullOrEmpty(materialPath) || colorToken == null)
            {
                return new ErrorResponse("materialPath and color are required");
            }

            materialPath = AssetPathUtility.GetContainedAssetPath(materialPath);

            var findInstruction = new JObject { ["find"] = materialPath };
            Material mat = ObjectResolver.Resolve(findInstruction, typeof(Material)) as Material;

            if (mat == null)
            {
                return new ErrorResponse($"Could not find material at path: {materialPath}");
            }

            RequireCleanMaterialFile(mat);
            Color color;
            try
            {
                color = RequestColor(@params, colorToken);
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Invalid color format: {e.Message}");
            }

            if (string.IsNullOrEmpty(property))
            {
                // Fallback logic: _BaseColor (URP/HDRP) then _Color (Built-in)
                if (mat.HasProperty("_BaseColor"))
                {
                    property = "_BaseColor";
                }
                else if (mat.HasProperty("_Color"))
                {
                    property = "_Color";
                }
            }

            if (!string.IsNullOrEmpty(property) && mat.HasProperty(property))
            {
                if (
                    !MaterialOps.TryPrepareShaderProperty(
                        mat,
                        property,
                        new JArray(color.r, color.g, color.b, color.a),
                        UnityJsonSerializer.Instance,
                        out var apply
                    )
                )
                    return new ErrorResponse($"Property '{property}' does not support a color value.");
                Undo.RecordObject(mat, "Set Material Color");
                apply();
                EditorUtility.SetDirty(mat);
                AssetDatabase.SaveAssetIfDirty(mat);
                return new SuccessResponse(
                    $"Set color on {property}",
                    new { verification = RenderingObservation.Material(mat, new[] { property }, expected: new JArray(color.r, color.g, color.b, color.a)) }
                );
            }
            else
            {
                return new ErrorResponse("Could not find suitable color property (_BaseColor or _Color) or specified property does not exist.");
            }
        }

        internal static ErrorResponse ResolveRendererMutationTarget(string target, string searchMethod, out GameObject go, bool edit = true)
        {
            // Only implicit lookup addresses a prefab asset. Explicit methods describe scene objects.
            if (AssetPathUtility.NormalizeSeparators(target).StartsWith("Assets/", StringComparison.Ordinal))
            {
                if (!string.IsNullOrEmpty(searchMethod) && !string.Equals(searchMethod, "by_id_or_name_or_path", StringComparison.OrdinalIgnoreCase))
                {
                    go = null;
                    return new ErrorResponse("Omit searchMethod to address a prefab asset. Use a scene object ID for scene lookup.");
                }
                go = ObjectResolver.Resolve<GameObject>(new JObject { ["find"] = target });
                if (edit && go != null && EditorUtility.IsPersistent(go) && Prefabs.ManagePrefabs.IsDirtyStageForAsset(AssetDatabase.GetAssetPath(go)))
                    return new ErrorResponse("Save or discard changes in the open Prefab Stage before changing this asset.");
                if (edit && go != null && EditorUtility.IsPersistent(go) && PrefabUtility.IsPartOfModelPrefab(go))
                    return new ErrorResponse("Importer-owned renderers cannot be changed directly. Use a scene instance or a native prefab.");
                return go != null ? null : new ErrorResponse($"Could not find target GameObject: {target}");
            }
            if (string.Equals(searchMethod, "by_id_or_name_or_path", StringComparison.OrdinalIgnoreCase))
                searchMethod = null;
            return ManageGameObjectCommon.ResolveMutationTarget(target, searchMethod?.ToLowerInvariant(), out go);
        }

        private static object AssignMaterialToRenderer(JObject @params)
        {
            string target = @params["target"]?.ToString();
            string searchMethod = @params["searchMethod"]?.ToString();
            string materialPath = NormalizePath(@params["materialPath"]);
            int slot = @params["slot"]?.ReadScalar<int?>() ?? 0;
            string mode = @params["mode"]?.ToString() ?? "shared";

            if (mode != "shared" && mode != "instance")
                return new ErrorResponse($"Unsupported assignment mode: {mode}. Use shared or instance.");

            if (string.IsNullOrEmpty(target) || string.IsNullOrEmpty(materialPath))
            {
                return new ErrorResponse("target and materialPath are required");
            }

            var selectionError = ResolveRendererMutationTarget(target, searchMethod, out GameObject go);
            if (selectionError != null)
                return selectionError;

            if (!go.TryGetComponent(out Renderer renderer))
            {
                return new ErrorResponse($"GameObject {go.name} has no Renderer component");
            }

            if (mode == "instance")
                RendererHelpers.RequireInstanceTarget(renderer);
            var matInstruction = new JObject { ["find"] = materialPath };
            Material mat = ObjectResolver.Resolve(matInstruction, typeof(Material)) as Material;
            if (mat == null)
            {
                return new ErrorResponse($"Could not find material: {materialPath}");
            }

            Material[] sharedMats = renderer.sharedMaterials;
            if (slot < 0 || slot >= sharedMats.Length)
            {
                return new ErrorResponse($"Slot {slot} out of bounds (count: {sharedMats.Length})");
            }

            Material assigned = mat;
            if (mode == "instance")
            {
                Undo.IncrementCurrentGroup();
                int group = Undo.GetCurrentGroup();
                try
                {
                    assigned = MaterialLifetimeStore.instance.PrepareInstance(renderer, slot, mat, "Assign Material Instance");
                    EditorUtility.SetDirty(assigned);
                    Undo.CollapseUndoOperations(group);
                }
                catch
                {
                    Undo.RevertAllDownToGroup(group);
                    throw;
                }
            }
            else
            {
                Undo.RecordObject(renderer, "Assign Material");
                sharedMats[slot] = mat;
                renderer.sharedMaterials = sharedMats;
                PrefabUtility.RecordPrefabInstancePropertyModifications(renderer);
            }

            EditorUtility.SetDirty(renderer);
            return new SuccessResponse(
                $"Assigned material {mat.name} to {go.name} slot {slot}",
                new { verification = RenderingObservation.Material(assigned, Array.Empty<string>(), renderer, slot, mode) }
            );
        }

        private static object SetRendererColor(JObject @params)
        {
            var p = new ToolParams(@params);

            var targetResult = p.GetRequired("target");
            var targetError = targetResult.GetOrError(out string target);
            if (targetError != null)
                return targetError;

            string searchMethod = p.Get("searchMethod");
            JToken colorToken = p.GetRaw("color");
            if (colorToken == null)
            {
                return new ErrorResponse("'color' parameter is required.");
            }

            int slot = p.GetInt("slot") ?? 0;
            string mode = p.Get("mode", "property_block");
            if (mode != "property_block" && mode != "shared" && mode != "instance" && mode != "create_unique")
                return new ErrorResponse($"Unknown mode: {mode}");

            Color color;
            try
            {
                color = RequestColor(@params, colorToken);
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Invalid color format: {e.Message}");
            }

            var selectionError = ResolveRendererMutationTarget(target, searchMethod, out GameObject go);
            if (selectionError != null)
                return selectionError;

            if (!go.TryGetComponent(out Renderer renderer))
            {
                return new ErrorResponse($"GameObject {go.name} has no Renderer component");
            }

            if (mode == "instance")
                RendererHelpers.RequireInstanceTarget(renderer);
            if (mode == "property_block" && RendererHelpers.RequiresSavedMaterial(renderer))
                return new ErrorResponse("Prefab assets cannot save property blocks. Use create_unique or a shared material.");
            var sharedMaterials = renderer.sharedMaterials;
            if (slot < 0 || slot >= Math.Max(1, sharedMaterials.Length))
                return new ErrorResponse($"Slot {slot} out of bounds (count: {sharedMaterials.Length})");

            // Shared edits must preserve the exact material supplied by the renderer.
            if (mode == "shared")
            {
                if (slot >= sharedMaterials.Length || sharedMaterials[slot] == null)
                    return new ErrorResponse($"No material in slot {slot}. Assign one before editing a shared material.");
                if (DefaultMaterialStore.instance.Owns(sharedMaterials[slot]))
                    return new ErrorResponse("The cached default material is shared by unrelated renderers. Assign a material or use create_unique.");
                RequireCleanMaterialFile(sharedMaterials[slot]);
            }
            if (mode == "instance")
            {
                Undo.IncrementCurrentGroup();
                int group = Undo.GetCurrentGroup();
                try
                {
                    if (slot == 0)
                    {
                        RendererHelpers.EnsureMaterial(renderer);
                        sharedMaterials = renderer.sharedMaterials;
                    }
                    if (slot >= sharedMaterials.Length || sharedMaterials[slot] == null)
                    {
                        Undo.RevertAllDownToGroup(group);
                        return new ErrorResponse($"No material in slot {slot}");
                    }
                    Material mat = MaterialLifetimeStore.instance.PrepareInstance(renderer, slot, sharedMaterials[slot], "Set Instance Material Color");
                    SetColorProperties(mat, color);
                    EditorUtility.SetDirty(mat);
                    var response = new SuccessResponse(
                        "Set instance material color",
                        new { verification = RenderingObservation.Material(mat, ColorProperties(mat, requireColor: true), renderer, slot, "instance") }
                    );
                    Undo.CollapseUndoOperations(group);
                    return response;
                }
                catch
                {
                    Undo.RevertAllDownToGroup(group);
                    throw;
                }
            }
            if (slot == 0 && mode == "property_block")
            {
                RendererHelpers.EnsureMaterial(renderer);
                sharedMaterials = renderer.sharedMaterials;
            }

            if (mode == "property_block")
            {
                if (slot >= sharedMaterials.Length)
                {
                    return new ErrorResponse($"Slot {slot} out of bounds (count: {sharedMaterials.Length})");
                }

                MaterialPropertyBlock block = new MaterialPropertyBlock();
                renderer.GetPropertyBlock(block, slot);
                if (block.isEmpty)
                    renderer.GetPropertyBlock(block);

                if (sharedMaterials[slot] != null)
                {
                    Material mat = sharedMaterials[slot];
                    bool wroteAnyProperty = false;
                    if (mat.HasProperty("_BaseColor"))
                    {
                        block.SetColor("_BaseColor", color);
                        wroteAnyProperty = true;
                    }
                    if (mat.HasProperty("_Color"))
                    {
                        block.SetColor("_Color", color);
                        wroteAnyProperty = true;
                    }
                    if (!wroteAnyProperty)
                    {
                        block.SetColor("_BaseColor", color);
                        block.SetColor("_Color", color);
                    }
                }
                else
                {
                    block.SetColor("_BaseColor", color);
                    block.SetColor("_Color", color);
                }

                renderer.SetPropertyBlock(block, slot);
                return new SuccessResponse(
                    $"Set renderer color on slot {slot}. This property block lasts only while the renderer is loaded.",
                    new { persistence = "loaded_only", verification = ObservePropertyBlock(renderer, slot, sharedMaterials[slot]) }
                );
            }
            else if (mode == "shared")
            {
                if (slot < sharedMaterials.Length)
                {
                    Material mat = sharedMaterials[slot];
                    if (mat == null)
                    {
                        return new ErrorResponse($"No material in slot {slot}");
                    }
                    bool assetPathValidated = AssetDatabase.Contains(mat);
                    Undo.RecordObject(mat, "Set Material Color");
                    SetColorProperties(mat, color, assetPathValidated);
                    EditorUtility.SetDirty(mat);
                    if (assetPathValidated)
                        AssetDatabase.SaveAssetIfDirty(mat);
                    return new SuccessResponse(
                        "Set shared material color",
                        new { verification = RenderingObservation.Material(mat, ColorProperties(mat, requireColor: true), renderer, slot) }
                    );
                }
                return new ErrorResponse("Invalid slot");
            }
            else if (mode == "create_unique")
            {
                return CreateUniqueAndAssign(renderer, go, color, slot);
            }

            return new ErrorResponse($"Unknown mode: {mode}");
        }

        private static IEnumerable<string> ColorProperties(Material material, bool requireColor = false)
        {
            bool found = false;
            foreach (string property in new[] { "_BaseColor", "_Color" })
                if (material.HasProperty(property))
                {
                    found = true;
                    yield return property;
                }
            if (requireColor && !found)
                yield return "_Color";
        }

        private static JObject ObservePropertyBlock(Renderer renderer, int slot, Material material)
        {
            try
            {
                var block = new MaterialPropertyBlock();
                renderer.GetPropertyBlock(block, slot);
                var values = new JObject { ["renderer_instance_id"] = renderer.GetInstanceIDCompat(), ["slot"] = slot };
                foreach (string property in new[] { "_BaseColor", "_Color" })
                {
                    Color color = block.GetColor(property);
                    values[property] = new JArray(color.r, color.g, color.b, color.a);
                }
                var report = PostEditVerification.Summary("exact_renderer_property_block", values);
                report["ownership"] = "property_block";
                report["persistence"] = "loaded_only";
                return report;
            }
            catch
            {
                return PostEditVerification.Unavailable("exact_renderer_property_block", "observation_unavailable");
            }
        }

        private static void SetColorProperties(Material mat, Color color, bool assetPathValidated = false)
        {
            if (!assetPathValidated && AssetDatabase.Contains(mat))
                AssetPathUtility.GetFullAssetPath(AssetDatabase.GetAssetPath(mat));
            bool wrote = false;
            if (mat.HasProperty("_BaseColor"))
            {
                mat.SetColor("_BaseColor", color);
                wrote = true;
            }
            if (mat.HasProperty("_Color"))
            {
                mat.SetColor("_Color", color);
                wrote = true;
            }
            if (!wrote)
            {
                mat.SetColor("_BaseColor", color);
                mat.SetColor("_Color", color);
            }
        }

        private static bool IsGeneratedAlternative(string path, string basePath)
        {
            string stem = basePath.Substring(0, basePath.Length - ".mat".Length) + " ";
            if (string.IsNullOrEmpty(path) || !path.StartsWith(stem, StringComparison.Ordinal) || !path.EndsWith(".mat", StringComparison.Ordinal))
                return false;
            string suffix = path.Substring(stem.Length, path.Length - stem.Length - ".mat".Length);
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            return int.TryParse(suffix, System.Globalization.NumberStyles.None, culture, out int index) && index > 0 && suffix == index.ToString(culture);
        }

        private static bool CanReuseUniqueMaterial(Material candidate, Color color, List<string> colorProperties, Material[] slots, int slot)
        {
            if (EditorUtility.IsDirty(candidate))
                return false;
            for (int i = 0; i < slots.Length; i++)
                if (i != slot && slots[i] == candidate)
                    return false;
            using var copy = new MaterialInspectionCopy(candidate);
            foreach (string property in colorProperties)
                if (!copy.Value.GetColor(property).Equals(color))
                    return false;
            return true;
        }

        private static object CreateUniqueAndAssign(Renderer renderer, GameObject go, Color color, int slot)
        {
            Material[] sharedMats = renderer.sharedMaterials;
            if (slot < 0 || slot >= Math.Max(1, sharedMats.Length))
                return new ErrorResponse($"Slot {slot} out of bounds (count: {sharedMats.Length})");

            string safeName = go.name.Replace(" ", "_");

            // Derive material folder from the scene context so generated materials
            // live next to the scene/generation folder instead of a global dump.
            string materialFolder = "Assets/Materials";
            var scene = go.scene;
            if (scene.IsValid() && !string.IsNullOrEmpty(scene.path) && scene.path.StartsWith("Assets/"))
            {
                string sceneDir = System.IO.Path.GetDirectoryName(scene.path).Replace("\\", "/");
                materialFolder = $"{sceneDir}/Materials";
            }

            string slotSuffix = slot == 0 ? string.Empty : $"_slot{slot}";
            string matPath = $"{materialFolder}/{safeName}_{go.GetInstanceIDCompat()}{slotSuffix}_mat.mat";
            matPath = AssetPathUtility.GetContainedAssetPath(matPath);
            if (matPath == null)
            {
                return new ErrorResponse($"Invalid GameObject name '{go.name}' — cannot build a safe material path.");
            }

            var existingAsset = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(matPath);
            Material existing = existingAsset as Material;
            if (existingAsset != null && existing == null)
                return new ErrorResponse($"An asset already exists at {matPath}");
            Material selected = slot < sharedMats.Length ? sharedMats[slot] : null;
            int? selectedId = selected != null ? selected.GetInstanceIDCompat() : null;
            if (selected != null && IsGeneratedAlternative(AssetDatabase.GetAssetPath(selected), matPath))
                existing = selected;
            Shader shader = existing != null ? existing.shader : RenderPipelineUtility.ResolveShader("Standard");
            if (shader == null)
                return new ErrorResponse("Could not resolve a suitable shader for the generated material.");
            var colorProperties = new List<string>(2);
            foreach (string property in new[] { "_BaseColor", "_Color" })
            {
                int index = shader.FindPropertyIndex(property);
                if (index >= 0 && shader.GetPropertyType(index) == UnityEngine.Rendering.ShaderPropertyType.Color)
                    colorProperties.Add(property);
            }
            if (colorProperties.Count == 0)
                return new ErrorResponse($"Shader '{shader.name}' requires a declared _BaseColor or _Color color property for create_unique.");
            // Even a single loaded renderer can share its generated asset with an unloaded scene or prefab.
            // Existing generated materials are read-only; a color change forks the material for this slot.
            bool reuse = existing != null && CanReuseUniqueMaterial(existing, color, colorProperties, sharedMats, slot);
            if (reuse)
                matPath = AssetDatabase.GetAssetPath(existing);
            else if (existing != null)
                matPath = AssetDatabase.GenerateUniqueAssetPath(matPath);

            using var folders = new AssetFolderScope();
            Material created = null;
            try
            {
                matPath = AssetPathUtility.GetContainedAssetPath(matPath);
                if (!reuse)
                {
                    created = existing != null ? new Material(existing) : new Material(shader);
                    existing = created;
                    foreach (string property in colorProperties)
                        existing.SetColor(property, color);
                    folders.EnsureParentDirectory(matPath);
                    if (AssetPathUtility.IsAssetDestinationOccupied(matPath))
                        return new ErrorResponse($"An asset already exists at {matPath}");
                    AssetDatabase.CreateAsset(existing, matPath);
                    if (!AssetDatabase.Contains(existing) || AssetDatabase.GetAssetPath(existing) != matPath)
                        return new ErrorResponse($"Failed to create material asset at {matPath}");
                    AssetDatabase.SaveAssetIfDirty(existing);
                }

                // Asset import invokes project callbacks. Publish against the latest binding,
                // retaining other slots and any durable asset a callback may already use.
                var current = renderer != null ? renderer.sharedMaterials : null;
                if (
                    current == null
                    || (slot < sharedMats.Length) != (slot < current.Length)
                    || (slot < current.Length && (current[slot] != null ? (int?)current[slot].GetInstanceIDCompat() : null) != selectedId)
                    || (slot >= current.Length && current.Length != 0)
                    || existing == null
                    || AssetDatabase.GetAssetPath(existing) != matPath
                )
                    return new ErrorResponse($"Renderer or material changed during creation. Check the asset at {matPath} before retrying.");
                sharedMats = current;

                if (selected != existing)
                {
                    Undo.RecordObject(renderer, "Assign unique material");
                    if (sharedMats.Length == 0)
                        sharedMats = new Material[1];
                    sharedMats[slot] = existing;
                    renderer.sharedMaterials = sharedMats;
                    EditorUtility.SetDirty(renderer);
                    PrefabUtility.RecordPrefabInstancePropertyModifications(renderer);
                }

                folders.Complete();
                return new SuccessResponse(
                    $"Assigned unique material at {matPath} to {go.name}",
                    new { materialPath = matPath, verification = RenderingObservation.Material(existing, colorProperties, renderer, slot, "create_unique") }
                );
            }
            finally
            {
                if (created != null && !AssetDatabase.Contains(created))
                    UnityEngine.Object.DestroyImmediate(created);
            }
        }

        private static object GetMaterialInfo(JObject @params)
        {
            string materialPath = NormalizePath(@params["materialPath"]);
            if (string.IsNullOrEmpty(materialPath))
            {
                return new ErrorResponse("materialPath is required");
            }

            var findInstruction = new JObject { ["find"] = materialPath };
            Material mat = ObjectResolver.Resolve(findInstruction, typeof(Material)) as Material;

            if (mat == null)
            {
                return new ErrorResponse($"Could not find material at path: {materialPath}");
            }

            string materialName = mat.name;
            using var inspection = new MaterialInspectionCopy(mat);
            mat = inspection.Value;
            Shader shader = mat.shader;
            var properties = new List<object>();

#if UNITY_6000_0_OR_NEWER
            int propertyCount = shader.GetPropertyCount();
            for (int i = 0; i < propertyCount; i++)
            {
                string name = shader.GetPropertyName(i);
                var type = shader.GetPropertyType(i);
                string description = shader.GetPropertyDescription(i);

                object currentValue = null;
                try
                {
                    if (mat.HasProperty(name))
                    {
                        switch (type)
                        {
                            case UnityEngine.Rendering.ShaderPropertyType.Color:
                                var c = mat.GetColor(name);
                                currentValue = new
                                {
                                    r = c.r,
                                    g = c.g,
                                    b = c.b,
                                    a = c.a,
                                };
                                break;
                            case UnityEngine.Rendering.ShaderPropertyType.Vector:
                                var v = mat.GetVector(name);
                                currentValue = new
                                {
                                    x = v.x,
                                    y = v.y,
                                    z = v.z,
                                    w = v.w,
                                };
                                break;
                            case UnityEngine.Rendering.ShaderPropertyType.Float:
                            case UnityEngine.Rendering.ShaderPropertyType.Range:
                                currentValue = mat.GetFloat(name);
                                break;
                            case UnityEngine.Rendering.ShaderPropertyType.Int:
                                currentValue = mat.GetInteger(name);
                                break;
                            case UnityEngine.Rendering.ShaderPropertyType.Texture:
                                var texture = mat.GetTexture(name);
                                currentValue = (texture != null ? texture.name : null) ?? "null";
                                break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    currentValue = $"<error: {ex.Message}>";
                }

                properties.Add(
                    new
                    {
                        name = name,
                        type = type.ToString(),
                        description = description,
                        value = currentValue,
                    }
                );
            }
#else
            int propertyCount = ShaderUtil.GetPropertyCount(shader);
            for (int i = 0; i < propertyCount; i++)
            {
                string name = ShaderUtil.GetPropertyName(shader, i);
                ShaderUtil.ShaderPropertyType type = ShaderUtil.GetPropertyType(shader, i);
                string description = ShaderUtil.GetPropertyDescription(shader, i);

                object currentValue = null;
                try
                {
                    if (mat.HasProperty(name))
                    {
                        int propertyIndex = shader.FindPropertyIndex(name);
                        if (propertyIndex >= 0 && shader.GetPropertyType(propertyIndex) == UnityEngine.Rendering.ShaderPropertyType.Int)
                            currentValue = mat.GetInteger(name);
                        else
                            switch (type)
                            {
                                case ShaderUtil.ShaderPropertyType.Color:
                                    var c = mat.GetColor(name);
                                    currentValue = new
                                    {
                                        r = c.r,
                                        g = c.g,
                                        b = c.b,
                                        a = c.a,
                                    };
                                    break;
                                case ShaderUtil.ShaderPropertyType.Vector:
                                    var v = mat.GetVector(name);
                                    currentValue = new
                                    {
                                        x = v.x,
                                        y = v.y,
                                        z = v.z,
                                        w = v.w,
                                    };
                                    break;
                                case ShaderUtil.ShaderPropertyType.Float:
                                    currentValue = mat.GetFloat(name);
                                    break;
                                case ShaderUtil.ShaderPropertyType.Range:
                                    currentValue = mat.GetFloat(name);
                                    break;
                                case ShaderUtil.ShaderPropertyType.TexEnv:
                                    var texture = mat.GetTexture(name);
                                    currentValue = (texture != null ? texture.name : null) ?? "null";
                                    break;
                            }
                    }
                }
                catch (Exception ex)
                {
                    currentValue = $"<error: {ex.Message}>";
                }

                properties.Add(
                    new
                    {
                        name = name,
                        type = type.ToString(),
                        description = description,
                        value = currentValue,
                    }
                );
            }
#endif

            return new SuccessResponse(
                $"Retrieved material info for {materialName}",
                new
                {
                    material = materialName,
                    shader = shader.name,
                    properties = properties,
                }
            );
        }

        private static object CreateMaterial(JObject @params)
        {
            string materialPath = NormalizePath(@params["materialPath"]);
            JToken shaderToken = @params["shader"];
            string shaderName = shaderToken?.ToString();
            JToken colorToken = @params["color"];
            string colorProperty = @params["property"]?.ToString();

            JObject properties = null;
            JToken propsToken = @params["properties"];
            if (propsToken != null)
            {
                if (propsToken.Type == JTokenType.String)
                {
                    try
                    {
                        properties = TransportJson.ParseObject(propsToken.ToString());
                    }
                    catch (Exception ex)
                    {
                        return new ErrorResponse($"Invalid JSON in properties: {ex.Message}");
                    }
                }
                else if (propsToken is JObject obj)
                {
                    properties = obj;
                }
                else
                {
                    return new ErrorResponse("properties must be a JSON object or a JSON object string.");
                }
            }

            if (string.IsNullOrEmpty(materialPath))
            {
                return new ErrorResponse("materialPath is required");
            }

            materialPath = AssetPathUtility.GetContainedAssetPath(materialPath);
            if (shaderToken != null && shaderToken.Type != JTokenType.Null && shaderToken.Type != JTokenType.String)
                return new ErrorResponse("'shader' must be a string or null.");

            if (shaderToken?.Type == JTokenType.String && string.IsNullOrWhiteSpace(shaderName))
                return new ErrorResponse("A requested shader name cannot be blank.");
            var nestedShader = properties?.GetValue("shader", StringComparison.OrdinalIgnoreCase);
            if (nestedShader != null)
            {
                if (nestedShader.Type != JTokenType.String || string.IsNullOrWhiteSpace(nestedShader.ToString()))
                    return new ErrorResponse("properties.shader must name a shader.");
                if (!string.IsNullOrEmpty(shaderName) && shaderName != nestedShader.ToString())
                    return new ErrorResponse("shader and properties.shader must agree.");
                shaderName = nestedShader.ToString();
            }
            Shader shader = string.IsNullOrWhiteSpace(shaderName)
                ? RenderPipelineUtility.ResolveShader(null)
                : RenderPipelineUtility.ResolveRequestedShader(shaderName);
            if (shader == null)
            {
                return new ErrorResponse($"Could not find shader: {shaderName}");
            }

            Material material = null;
            try
            {
                // Apply color param during creation (keeps Python tool signature and C# implementation consistent).
                // If "properties" already contains a color property, let properties win.
                bool shouldApplyColor = false;
                if (colorToken != null)
                {
                    if (properties == null)
                    {
                        shouldApplyColor = true;
                    }
                    else if (!string.IsNullOrEmpty(colorProperty))
                    {
                        // If colorProperty is specified, only check that specific property.
                        shouldApplyColor = !properties.ContainsKey(colorProperty);
                    }
                    else
                    {
                        // If colorProperty is not specified, check fallback properties.
                        shouldApplyColor = !properties.ContainsKey("_BaseColor") && !properties.ContainsKey("_Color");
                    }
                }

                Color color = default;
                if (shouldApplyColor)
                {
                    try
                    {
                        color = RequestColor(@params, colorToken);
                    }
                    catch (Exception e)
                    {
                        return new ErrorResponse($"Invalid color format: {e.Message}");
                    }
                }

                MaterialOps.ValidateReferences(properties, UnityJsonSerializer.Instance);
                material = new Material(shader);

                if (shouldApplyColor)
                {
                    if (!string.IsNullOrEmpty(colorProperty))
                    {
                        if (!material.HasProperty(colorProperty))
                            return new ErrorResponse($"Specified color property '{colorProperty}' does not exist on this material.");
                    }
                    else if (material.HasProperty("_BaseColor"))
                    {
                        colorProperty = "_BaseColor";
                    }
                    else if (material.HasProperty("_Color"))
                    {
                        colorProperty = "_Color";
                    }
                    else
                    {
                        return new ErrorResponse("Could not find suitable color property (_BaseColor or _Color) on this material's shader.");
                    }
                    if (
                        !MaterialOps.TryPrepareShaderProperty(
                            material,
                            colorProperty,
                            new JArray(color.r, color.g, color.b, color.a),
                            UnityJsonSerializer.Instance,
                            out var applyColor
                        )
                    )
                        return new ErrorResponse($"Property '{colorProperty}' does not support a color value.");
                    applyColor();
                }

                if (properties != null)
                {
                    MaterialOps.ApplyModification(material, properties, UnityJsonSerializer.Instance);
                }

                if (AssetPathUtility.IsAssetDestinationOccupied(materialPath))
                    return new ErrorResponse($"An asset already exists at {materialPath}");
                AssetDatabase.CreateAsset(material, materialPath);
                if (!AssetDatabase.Contains(material) || AssetDatabase.GetAssetPath(material) != materialPath)
                    return new ErrorResponse($"Failed to create material asset at {materialPath}");

                EditorUtility.SetDirty(material);
                AssetDatabase.SaveAssetIfDirty(material);

                return new SuccessResponse(
                    $"Created material at {materialPath} with shader {material.shader.name}",
                    new { shader = material.shader.name, verification = RenderingObservation.Material(material, ColorProperties(material)) }
                );
            }
            finally
            {
                if (material != null && !AssetDatabase.Contains(material))
                {
                    UnityEngine.Object.DestroyImmediate(material);
                }
            }
        }
    }
}
