using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MCPForUnity.Editor.Tools
{
    /// <summary>Targeted scene uGUI edits. Optional UI/TMP packages are resolved at runtime.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [McpForUnityTool("manage_ugui", Group = "ui")]
    public static class ManageUGUI
    {
        private const string Ui = "UnityEngine.UI.";
        private const string Tmp = "TMPro.TextMeshProUGUI";
        private static readonly HashSet<string> RectKeys = Keys(
            "anchorMin anchorMax pivot anchoredPosition sizeDelta offsetMin offsetMax localScale localEulerAngles"
        );
        private static readonly HashSet<string> TextKeys = Keys("text fontSize color alignment enableAutoSizing fontSizeMin fontSizeMax raycastTarget");
        private static readonly HashSet<string> CanvasKeys = Keys(
            "renderMode sortingOrder overrideSorting pixelPerfect worldCamera planeDistance scaleFactor referencePixelsPerUnit uiScaleMode referenceResolution screenMatchMode matchWidthOrHeight"
        );
        private static readonly HashSet<string> LinearKeys = Keys(
            "padding spacing childAlignment childControlWidth childControlHeight childForceExpandWidth childForceExpandHeight childScaleWidth childScaleHeight reverseArrangement"
        );
        private static readonly HashSet<string> GridKeys = Keys("padding childAlignment cellSize spacing startCorner startAxis constraint constraintCount");
        private static readonly HashSet<string> ElementKeys = Keys(
            "ignoreLayout minWidth minHeight preferredWidth preferredHeight flexibleWidth flexibleHeight layoutPriority"
        );
        private static readonly HashSet<string> FitterKeys = Keys("horizontalFit verticalFit");
        private static readonly HashSet<string> ImageKeys = Keys(
            "sprite type fillMethod fillOrigin fillAmount fillClockwise preserveAspect fillCenter color raycastTarget"
        );

        internal static JObject NormalizeParameterAliases(JObject source)
        {
            // Keep exact diagnostic keys while retaining legacy alias conflict refusal.
            var aliases = new Dictionary<string, JToken>(StringComparer.Ordinal);
            foreach (var property in source.Properties())
            {
                string alias = StringCaseUtility.ToCamelCase(property.Name);
                if (aliases.TryGetValue(alias, out JToken value) && !JToken.DeepEquals(value, property.Value))
                    throw new ArgumentException($"Conflicting aliases for '{alias}'. Provide one value.");
                aliases[alias] = property.Value;
            }
            return (JObject)source.DeepClone();
        }

        public static object HandleCommand(JObject @params)
        {
            if (@params == null)
                return new ErrorResponse("Parameters are required.");
            try
            {
                @params = NormalizeParameterAliases(@params);
                var p = new ToolParams(@params);
                string action = p.Get("action")?.ToLowerInvariant();
                if (action == "create_control")
                    return UguiCompoundCreation.Run(@params);
                if (action == "create_cli")
                    return Mutate("Create CLI uGUI", UguiCliCreation.Prepare(@params));
                if (action == "diagnose_device_profiles")
                    return UguiDeviceProfileDiagnostics.Diagnose(@params);
                if (action == "diagnose_projection")
                    return UguiProjectionDiagnostics.Diagnose(@params);
                if (action == "diagnose_text")
                    return UguiTmpLayoutDiagnostics.Diagnose(@params);
                if (action == "diagnose_raycast")
                    return DiagnoseRaycast(@params);
                bool includeInactive = ReadBool(p.GetRaw("include_inactive"), false, "include_inactive");
                int maxNodes = ReadInt(p.GetRaw("max_nodes"), 200, 1, 1000, "max_nodes");
                if (action == "ping")
                    return new SuccessResponse(
                        "pong",
                        new
                        {
                            tool = "manage_ugui",
                            ugui = TypeOf(Ui + "Image") != null,
                            tmp = TypeOf(Tmp) != null,
                        }
                    );
                if (action == "create")
                    return Create(p, includeInactive);
                if (!new[] { "get_hierarchy", "set_rect", "set_layout", "set_text", "set_canvas", "set_image", "diagnose" }.Contains(action))
                    return new ErrorResponse(
                        "Valid actions: ping, get_hierarchy, create, create_cli, create_control, set_rect, set_layout, set_text, set_canvas, set_image, diagnose, diagnose_projection, diagnose_text, diagnose_raycast, diagnose_device_profiles."
                    );
                var go = Resolve(p.GetRaw("target"), includeInactive);
                if (action == "get_hierarchy")
                    return Hierarchy(go, includeInactive, maxNodes);
                if (action == "diagnose")
                {
                    JToken resolutions = p.GetRaw("resolutions");
                    ValidateResolutions(resolutions);
                    return UguiDiagnostics.Diagnose(go, resolutions as JArray, includeInactive, maxNodes);
                }

                var properties = p.GetRaw("properties") as JObject;
                if (properties == null || properties.Count == 0)
                    throw new ArgumentException("properties must be a non-empty object.");
                switch (action)
                {
                    case "set_rect":
                        return SetRect(go, properties);

                    case "set_layout":
                        return SetLayout(go, properties);

                    case "set_text":
                        return SetText(go, properties);

                    case "set_canvas":
                        return SetCanvas(go, properties);

                    case "set_image":
                        return SetImage(go, properties);

                    default:
                        throw new ArgumentException("Unknown action.");
                }
            }
            catch (Exception e)
            {
                if (
                    @params["action"]?.Type == JTokenType.String
                    && string.Equals((string)@params["action"], "diagnose_raycast", StringComparison.OrdinalIgnoreCase)
                )
                    return new ErrorResponse("raycast_unavailable");
                return new ErrorResponse(e is TargetInvocationException && e.InnerException != null ? e.InnerException.Message : e.Message);
            }
        }

        private static JObject InvalidRaycastRequest() =>
            new JObject
            {
                ["success"] = false,
                ["message"] = "invalid_raycast_request",
                ["data"] = null,
            };

        private static object DiagnoseRaycast(JObject raw)
        {
            GameObject target;
            int maximum,
                spent = 0;
            try
            {
                CheckKeys(raw, Keys("action target screen_position allow_custom_filters strict_read max_nodes max_depth max_evaluations max_characters"));
                if (
                    raw["strict_read"] != null
                    && (raw["strict_read"].Type != JTokenType.Boolean || (raw.Value<bool>("strict_read") && raw.Value<bool>("allow_custom_filters")))
                )
                    throw new ArgumentException();
                var point = raw["screen_position"] as JArray;
                if (point == null || point.Count != 2 || (raw["allow_custom_filters"] != null && raw["allow_custom_filters"].Type != JTokenType.Boolean))
                    throw new ArgumentException();
                foreach (var coordinate in point)
                {
                    if (coordinate.Type != JTokenType.Integer && coordinate.Type != JTokenType.Float)
                        throw new ArgumentException();
                    double number = coordinate.Value<double>();
                    if (double.IsNaN(number) || double.IsInfinity(number) || Math.Abs(number) > float.MaxValue)
                        throw new ArgumentException();
                }
                maximum = ReadInt(raw["max_evaluations"], 20000, 1, 200000, "max_evaluations");
                ReadInt(raw["max_nodes"], 200, 1, 1000, "max_nodes");
                ReadInt(raw["max_depth"], 10, 0, 24, "max_depth");
                ReadInt(raw["max_characters"], 65536, 1, 262144, "max_characters");
                target = ResolveRaycastTarget(raw["target"], raw.Value<bool>("strict_read"), maximum, ref spent);
            }
            catch (ArgumentException)
            {
                return InvalidRaycastRequest();
            }
            catch (OverflowException)
            {
                return InvalidRaycastRequest();
            }
            // The helper's existing metadata budget is the remainder, not a second full budget.
            var request = (JObject)raw.DeepClone();
            request["action"] = "diagnose_raycast";
            request["target"] = target.GetInstanceIDCompat();
            request["max_evaluations"] = maximum - spent;
            var reply = UguiRaycastDiagnostics.Diagnose(target, request);
            if (reply["data"] is JObject data && data["budget"] is JObject budget)
            {
                budget["max_evaluations"] = maximum;
                budget["evaluations"] = budget.Value<int>("evaluations") + spent;
            }
            return reply;
        }

        private static void ChargeRaycastSelector(ref int spent, int maximum, int amount)
        {
            // Reserve one unit for the unchanged helper to report its own budget refusal.
            if (amount < 0 || amount > maximum - spent - 1)
                throw new ArgumentException();
            spent += amount;
        }

        private sealed class RaycastSelectorFrame
        {
            internal Transform Transform;
            internal string ParentPath,
                Path;
            internal bool Entered;
            internal int NextChild;
        }

        private static GameObject ResolveRaycastTarget(JToken token, bool strictRead, int maximum, ref int spent)
        {
            if (token == null || (token.Type != JTokenType.Integer && token.Type != JTokenType.String))
                throw new ArgumentException();
            string selector = token is JValue scalar ? scalar.ToString(CultureInfo.InvariantCulture) : null;
            if (string.IsNullOrWhiteSpace(selector) || selector.Length > 4096)
                throw new ArgumentException();
            new UTF8Encoding(false, true).GetByteCount(selector);
            bool byId = int.TryParse(selector, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id);
            // Reverse ID resolution can load assets and run their OnEnable. Strict IDs
            // share the bounded loaded-scene traversal used by name and path selectors.
            if (byId && !strictRead)
            {
                ChargeRaycastSelector(ref spent, maximum, 1);
                var direct = GameObjectLookup.FindById(id);
                ChargeRaycastSelector(ref spent, maximum, 8);
                RequireSceneObject(direct, false);
                return direct;
            }
            if (!byId && token.Type == JTokenType.Integer)
                throw new ArgumentException();
            bool pathSelector = selector.Contains("/");
            selector = selector.TrimStart('/');
            int visited = 0;
            GameObject found = null;
            ChargeRaycastSelector(ref spent, maximum, 2);
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            int scenes = stage == null ? SceneManager.sceneCount : 1;
            for (int sceneIndex = 0; sceneIndex < scenes; sceneIndex++)
            {
                GameObject[] roots;
                ChargeRaycastSelector(ref spent, maximum, 4);
                if (stage != null)
                    roots = new[] { stage.prefabContentsRoot };
                else
                {
                    var scene = SceneManager.GetSceneAt(sceneIndex);
                    if (!scene.IsValid() || !scene.isLoaded || EditorSceneManager.IsPreviewScene(scene))
                        continue;
                    if (scene.rootCount > 1000 - visited)
                        throw new ArgumentException();
                    ChargeRaycastSelector(ref spent, maximum, scene.rootCount + 1);
                    roots = scene.GetRootGameObjects();
                }
                foreach (var root in roots)
                {
                    var stack = new Stack<RaycastSelectorFrame>();
                    stack.Push(new RaycastSelectorFrame { Transform = root.transform, ParentPath = "" });
                    while (stack.Count > 0)
                    {
                        ChargeRaycastSelector(ref spent, maximum, 1);
                        if (stack.Count > 64)
                            throw new ArgumentException();
                        var frame = stack.Peek();
                        if (!frame.Entered)
                        {
                            if (visited++ >= 1000)
                                throw new ArgumentException();
                            ChargeRaycastSelector(ref spent, maximum, 4);
                            var go = frame.Transform.gameObject;
                            if (!go.activeInHierarchy)
                            {
                                stack.Pop();
                                continue;
                            }
                            bool matches;
                            if (byId)
                                matches = go.GetInstanceIDCompat() == id;
                            else
                            {
                                string name = go.name;
                                if (name.Length > 4096 || (frame.ParentPath.Length == 0 ? name.Length : frame.ParentPath.Length + name.Length + 1) > 4096)
                                    throw new ArgumentException();
                                frame.Path = frame.ParentPath.Length == 0 ? name : frame.ParentPath + "/" + name;
                                matches = pathSelector ? frame.Path == selector && GameObjectLookup.MatchesPath(go, "/" + selector) : name == selector;
                            }
                            frame.Entered = true;
                            if (matches)
                            {
                                if (found != null)
                                    throw new ArgumentException();
                                found = go;
                            }
                        }
                        ChargeRaycastSelector(ref spent, maximum, 2);
                        if (frame.NextChild >= frame.Transform.childCount)
                        {
                            stack.Pop();
                            continue;
                        }
                        var child = frame.Transform.GetChild(frame.NextChild++);
                        stack.Push(new RaycastSelectorFrame { Transform = child, ParentPath = frame.Path });
                    }
                }
            }
            ChargeRaycastSelector(ref spent, maximum, 8);
            RequireSceneObject(found, false);
            return found;
        }

        internal static void ValidateCreationName(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(new[] { '/', '\\', '\0', '\r', '\n' }) >= 0)
                throw new ArgumentException("name must be a non-empty single hierarchy name.");
        }

        private static object Create(ToolParams p, bool includeInactive)
        {
            string kind = (p.Get("element_type") ?? "").ToLowerInvariant();
            if (!new[] { "canvas", "panel", "image", "button", "text" }.Contains(kind))
                throw new ArgumentException("element_type must be canvas, panel, image, button or text.");
            JToken nameToken = p.GetRaw("name");
            // The default Command JSON parser can represent ISO string names as Date tokens.
            if (nameToken != null && nameToken.Type != JTokenType.Null && nameToken.Type != JTokenType.String && nameToken.Type != JTokenType.Date)
                throw new ArgumentException("name must be a string.");
            string name = p.Get("name", kind == "canvas" ? "Canvas" : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(kind));
            ValidateCreationName(name);
            GameObject parent = p.Has("parent") ? Resolve(p.GetRaw("parent"), includeInactive) : null;
            if (kind != "canvas" && (parent == null || !(parent.transform is RectTransform) || parent.GetComponentInParent<Canvas>(true) == null))
                throw new ArgumentException("A non-canvas element requires a RectTransform parent beneath a Canvas.");
            Type image = kind == "panel" || kind == "image" || kind == "button" ? RequireType(Ui + "Image") : null;
            Type button = kind == "button" ? RequireType(Ui + "Button") : null;
            Type text = kind == "text" ? RequireType(Tmp) : null;
            Type scaler = kind == "canvas" ? RequireType(Ui + "CanvasScaler") : null;
            Type raycaster = kind == "canvas" ? RequireType(Ui + "GraphicRaycaster") : null;
            UnityEngine.Object font = text == null ? null : DefaultFont();
            JObject props = p.GetRaw("properties") as JObject;
            if (p.Has("properties") && props == null)
                throw new ArgumentException("properties must be an object.");
            props = props ?? new JObject();
            var allowed = new HashSet<string>(RectKeys);
            if (text != null)
                allowed.UnionWith(TextKeys);
            if (image != null)
                allowed.Add("color");
            CheckKeys(props, allowed);
            JObject rectProps = Select(props, RectKeys);
            ValidateRect(null, rectProps, kind == "panel");
            if (rectProps.Count > 0 && parent != null && Enabled(Find(parent, Ui + "LayoutGroup")))
                throw new ArgumentException(
                    "The requested parent has an active LayoutGroup. Create the child with default rect settings, then configure its LayoutElement."
                );
            var rectValues = Prepare(typeof(RectTransform), rectProps, RectKeys);
            var componentValues =
                text != null ? Prepare(text, Select(props, TextKeys), TextKeys)
                : image != null ? Prepare(image, Select(props, Keys("color")), Keys("color"))
                : new List<Assignment>();
            if (text != null)
                ValidateTextRange(null, props);
            return Mutate("Create uGUI " + kind, () =>
            {
                var go = new GameObject(name, typeof(RectTransform));
                if (parent == null)
                    MCPForUnity.Editor.Helpers.SceneEditing.ParentInCurrentStage(go);
                else
                    MCPForUnity.Editor.Helpers.SceneEditing.MoveToStage(go, parent);
                Undo.RegisterCreatedObjectUndo(go, "Create uGUI " + kind);
                if (parent != null)
                    Undo.SetTransformParent(go.transform, parent.transform, "Parent uGUI element");

                var rt = (RectTransform)go.transform;
                rt.localScale = Vector3.one;
                rt.localRotation = Quaternion.identity;
                rt.localPosition = Vector3.zero;
                rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(.5f, .5f);
                rt.sizeDelta = new Vector2(kind == "text" ? 300 : 160, kind == "text" ? 60 : 80);
                if (kind == "panel")
                {
                    rt.anchorMin = Vector2.zero;
                    rt.anchorMax = Vector2.one;
                    rt.offsetMin = rt.offsetMax = Vector2.zero;
                }

                if (kind == "canvas")
                {
                    var canvas = Undo.AddComponent<Canvas>(go);
                    canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                    var cs = Undo.AddComponent(go, scaler);
                    cs.GetType()
                        .GetProperty("uiScaleMode")
                        .SetValue(cs, Enum.Parse(cs.GetType().GetProperty("uiScaleMode").PropertyType, "ScaleWithScreenSize"));
                    cs.GetType().GetProperty("referenceResolution").SetValue(cs, new Vector2(1920, 1080));
                    cs.GetType().GetProperty("matchWidthOrHeight").SetValue(cs, .5f);
                    Undo.AddComponent(go, raycaster);
                }

                Component visual = null;
                if (image != null)
                {
                    visual = Undo.AddComponent(go, image);
                    image.GetProperty("color").SetValue(visual, kind == "panel" ? new Color(.12f, .12f, .12f, 1) : Color.white);
                    image.GetProperty("raycastTarget").SetValue(visual, button != null);
                }

                if (button != null)
                {
                    var b = Undo.AddComponent(go, button);
                    button.GetProperty("targetGraphic").SetValue(b, visual);
                }

                if (text != null)
                {
                    visual = Undo.AddComponent(go, text);
                    text.GetProperty("font").SetValue(visual, font);
                    text.GetProperty("text").SetValue(visual, name);
                    text.GetProperty("fontSize").SetValue(visual, 24f);
                    text.GetProperty("fontSizeMin").SetValue(visual, 8f);
                    text.GetProperty("fontSizeMax").SetValue(visual, 72f);
                    text.GetProperty("color").SetValue(visual, Color.white);
                    text.GetProperty("raycastTarget").SetValue(visual, false);
                }

                Apply(rt, rectValues);
                if (visual != null)
                    Apply(visual, componentValues);
                Dirty(rt);
                if (visual != null)
                    Dirty(visual);
                return new SuccessResponse(
                    "Created uGUI element.",
                    new
                    {
                        instance_id = go.GetInstanceIDCompat(),
                        path = PathOf(go),
                        element_type = kind,
                        verification = ObserveAfterEdit(go, (rt, rectValues), (visual, componentValues)),
                        warnings = kind == "button"
                            ? new[] { "Button requires an EventSystem and input module in the scene to receive input." }
                            : Array.Empty<string>(),
                    }
                );
            });
        }

        private static object SetRect(GameObject go, JObject props)
        {
            var rt = go.transform as RectTransform;
            if (rt == null)
                throw new ArgumentException("Target has no RectTransform.");
            if (IsDriven(rt))
                throw new ArgumentException("RectTransform is layout-driven. Edit the parent layout or this object's LayoutElement/ContentSizeFitter instead.");
            ValidateRect(rt, props);
            return Edit(rt, Prepare(typeof(RectTransform), props, RectKeys), go, "Set uGUI rect");
        }

        private static object SetText(GameObject go, JObject props)
        {
            var c = Find(go, Tmp);
            if (c == null)
                c = Find(go, Ui + "Text");
            if (c == null)
                throw new ArgumentException("Target has no TMP or legacy Text component. Create text with element_type=text after configuring TMP essentials.");
            ValidateTextRange(c, props);
            return Edit(c, Prepare(c.GetType(), props, TextKeys), go, "Set uGUI text");
        }

        private static object SetImage(GameObject go, JObject props)
        {
            CheckKeys(props, ImageKeys);
            Type type = RequireType(Ui + "Image");
            var image = go.GetComponent(type);
            if (image == null)
                throw new ArgumentException("Target has no UnityEngine.UI.Image; set_image does not add components.");
            // Use the known Image API rather than properties hidden by a user subclass.
            var ordinary = (JObject)props.DeepClone();
            ordinary.Remove("sprite");
            var values = Prepare(type, ordinary, ImageKeys);
            if (props.TryGetValue("sprite", out JToken selector))
            {
                var property = type.GetProperty("sprite");
                if (property == null || !property.CanWrite || property.PropertyType != typeof(Sprite))
                    throw new ArgumentException("Image.sprite is unavailable in this uGUI version.");
                Sprite sprite = ResolveImageSprite(selector);
                ImageSpriteInfo(sprite); // Bound identity metadata before opening the Undo group.
                values.Add(new Assignment { Property = property, Value = sprite });
            }
            object Projected(string key)
            {
                var assigned = values.FirstOrDefault(value => value.Property.Name == key);
                if (assigned != null)
                    return assigned.Value;
                var property = type.GetProperty(key);
                if (property == null || !property.CanRead)
                    throw new ArgumentException("Image." + key + " is unavailable in this uGUI version.");
                return property.GetValue(image);
            }
            string imageType = Projected("type").ToString();
            if (!new[] { "Simple", "Sliced", "Tiled", "Filled" }.Contains(imageType))
                throw new ArgumentException("Unsupported Image.type in this uGUI version.");
            string method = Projected("fillMethod").ToString();
            int origin = (int)Projected("fillOrigin");
            float amount = (float)Projected("fillAmount");
            if (amount < 0 || amount > 1)
                throw new ArgumentException("fillAmount must be 0..1; values are not silently clamped.");
            int maxOrigin;
            switch (method)
            {
                case "Horizontal":
                case "Vertical":
                    maxOrigin = 1;
                    break;
                case "Radial90":
                case "Radial180":
                case "Radial360":
                    maxOrigin = 3;
                    break;
                default:
                    throw new ArgumentException("Unsupported Image.fillMethod in this uGUI version.");
            }
            if (origin < 0 || origin > maxOrigin)
                throw new ArgumentException("fillOrigin is incompatible with the final fillMethod; supply a valid explicit origin.");
            if (props.Properties().Any(p => p.Name.StartsWith("fill", StringComparison.Ordinal) && p.Name != "fillCenter") && imageType != "Filled")
                throw new ArgumentException("Fill properties require final type=Filled.");
            if (props["fillCenter"] != null && imageType != "Sliced" && imageType != "Tiled")
                throw new ArgumentException("fillCenter requires final type=Sliced or Tiled.");
            if (props["preserveAspect"] != null && imageType != "Simple" && imageType != "Filled")
                throw new ArgumentException("preserveAspect requires final type=Simple or Filled.");
            if (imageType == "Sliced")
            {
                var sprite = (Sprite)Projected("sprite");
                if (sprite == null || sprite.border == Vector4.zero)
                    throw new ArgumentException("Sliced editing requires a base sprite with a nonzero border.");
            }
            if (props["fillMethod"] != null && props["fillOrigin"] == null)
            {
                // Unity's fillMethod setter resets origin. Preserve the unrequested valid value.
                values.Add(new Assignment { Property = type.GetProperty("fillOrigin"), Value = origin });
            }
            ImageState(image, type); // Verify readback API/metadata availability before mutation.
            values = values.OrderBy(value => ImageOrder(value.Property.Name)).ToList();
            return Mutate("Set uGUI Image", () =>
            {
                Apply(image, values);
                return new SuccessResponse(
                    "Updated uGUI Image.",
                    new
                    {
                        instance_id = go.GetInstanceIDCompat(),
                        path = PathOf(go),
                        applied = new JArray(props.Properties().Select(p => p.Name)),
                        image = ImageState(image, type),
                        verification = ObserveAfterEdit(go, (image, values)),
                    }
                );
            });
        }

        private static int ImageOrder(string key)
        {
            switch (key)
            {
                case "sprite":
                    return 0;
                case "type":
                    return 1;
                case "fillMethod":
                    return 2;
                case "fillOrigin":
                    return 3;
                default:
                    return 4;
            }
        }

        internal static Sprite ResolveImageSprite(JToken selector)
        {
            if (selector.Type == JTokenType.Null)
                return null;
            string path,
                name = null;
            if (selector.Type == JTokenType.String)
                path = selector.Value<string>();
            else if (selector is JObject selected)
            {
                CheckKeys(selected, Keys("path name"));
                if (selected["path"]?.Type != JTokenType.String || (selected["name"] != null && selected["name"].Type != JTokenType.String))
                    throw new ArgumentException("sprite requires path and optional exact name strings.");
                path = selected.Value<string>("path");
                name = selected.Value<string>("name");
                if (name != null && (name.Length == 0 || name.Length > 256 || name.IndexOf('\0') >= 0))
                    throw new ArgumentException("sprite.name must contain 1..256 characters without NUL.");
                if (name != null)
                    new UTF8Encoding(false, true).GetByteCount(name);
            }
            else
                throw new ArgumentException("sprite must be null, an asset path, or {path,name}.");
            if (
                string.IsNullOrEmpty(path)
                || path.Length > 1024
                || path.IndexOfAny(new[] { '\\', ':', '\0' }) >= 0
                || !(path.StartsWith("Assets/", StringComparison.Ordinal) || path.StartsWith("Packages/", StringComparison.Ordinal))
                || path.Split('/').Any(part => part.Length == 0 || part == "." || part == "..")
            )
                throw new ArgumentException("sprite.path must be a bounded canonical Assets/ or Packages/ asset path.");
            new UTF8Encoding(false, true).GetByteCount(path);
            var assets = AssetDatabase.LoadAllAssetsAtPath(path);
            if (assets.Length > 4096)
                throw new ArgumentException("Sprite asset contains too many sub-assets for this selector.");
            var sprites = assets.OfType<Sprite>().Where(sprite => name == null || string.Equals(sprite.name, name, StringComparison.Ordinal)).ToArray();
            if (sprites.Length != 1)
                throw new ArgumentException("Sprite selector must identify exactly one Sprite; use {path,name} for a multi-sprite asset.");
            return sprites[0];
        }

        private static JToken ImageSpriteInfo(Sprite sprite)
        {
            if (sprite == null)
                return JValue.CreateNull();
            string path = AssetDatabase.GetAssetPath(sprite),
                name = sprite.name;
            if (path.Length > 1024 || name.Length > 256)
                throw new ArgumentException("Sprite identity metadata is too large for Image readback.");
            new UTF8Encoding(false, true).GetByteCount(path);
            new UTF8Encoding(false, true).GetByteCount(name);
            bool persistent = EditorUtility.IsPersistent(sprite);
            string guid = null;
            long localId = 0;
            if (persistent && !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out guid, out localId))
                throw new ArgumentException("Sprite persistent identity is unavailable.");
            return new JObject
            {
                ["path"] = path,
                ["name"] = name,
                ["persistent"] = persistent,
                ["guid"] = guid == null ? JValue.CreateNull() : new JValue(guid),
                ["local_id"] = persistent ? new JValue(localId.ToString(CultureInfo.InvariantCulture)) : JValue.CreateNull(),
            };
        }

        private static JObject ImageState(Component image, Type type)
        {
            var state = new JObject();
            foreach (string key in ImageKeys.Concat(new[] { "overrideSprite" }).OrderBy(key => key, StringComparer.Ordinal))
            {
                var property = type.GetProperty(key);
                if (property == null || !property.CanRead || property.GetIndexParameters().Length != 0)
                    throw new ArgumentException("Image." + key + " readback is unavailable in this uGUI version.");
                object value = property.GetValue(image);
                if (property.PropertyType == typeof(Sprite))
                    state[key] = ImageSpriteInfo((Sprite)value);
                else if (value is Color color)
                {
                    if (new[] { color.r, color.g, color.b, color.a }.Any(number => float.IsNaN(number) || float.IsInfinity(number)))
                        throw new ArgumentException("Image color readback is nonfinite.");
                    state[key] = new JArray(color.r, color.g, color.b, color.a);
                }
                else
                {
                    if (value is float number && (float.IsNaN(number) || float.IsInfinity(number)))
                        throw new ArgumentException("Image numeric readback is nonfinite.");
                    state[key] = property.PropertyType.IsEnum ? new JValue(value.ToString()) : JToken.FromObject(value);
                }
            }
            return state;
        }

        private static object SetCanvas(GameObject go, JObject props)
        {
            if (!go.TryGetComponent(out Canvas canvas))
                throw new ArgumentException("Target has no Canvas.");
            CheckKeys(props, CanvasKeys);
            var canvasKeys = Keys("renderMode sortingOrder overrideSorting pixelPerfect worldCamera planeDistance scaleFactor referencePixelsPerUnit");
            var scalerKeys = Keys("uiScaleMode referenceResolution screenMatchMode matchWidthOrHeight");
            var scaler = Find(go, Ui + "CanvasScaler");
            var controlledKeys = Keys("scaleFactor referencePixelsPerUnit");
            bool ownsScaling = canvas.isRootCanvas && scaler is Behaviour scalerBehaviour && scalerBehaviour.enabled;
            if (controlledKeys.Any(key => props[key] != null) && !ownsScaling)
                throw new ArgumentException(
                    "scaleFactor and referencePixelsPerUnit require an enabled CanvasScaler on the root Canvas for persistent, undoable edits. Target the root Canvas and enable its CanvasScaler."
                );
            if (ownsScaling)
            {
                canvasKeys.ExceptWith(controlledKeys);
                scalerKeys.UnionWith(controlledKeys);
            }

            JObject scalerProps = Select(props, scalerKeys);
            if (scalerProps.Count > 0 && scaler == null)
                throw new ArgumentException("Target has no CanvasScaler.");
            var cv = Prepare(typeof(Canvas), Select(props, canvasKeys), canvasKeys);
            var sv = scalerProps.Count == 0 ? new List<Assignment>() : Prepare(scaler.GetType(), scalerProps, scalerKeys);
            return Mutate("Set uGUI canvas", () =>
            {
                // Native mode changes can resize and reposition the Canvas rectangle.
                if (cv.Any(value => value.Property.Name == "renderMode" && (RenderMode)value.Value != canvas.renderMode))
                    Undo.RegisterCompleteObjectUndo(canvas.transform, "Set uGUI canvas");
                Apply(canvas, cv);
                if (scaler != null && sv.Count > 0)
                    Apply(scaler, sv);
                return Changed(go, (canvas, cv), (scaler, sv));
            });
        }

        private static object SetLayout(GameObject go, JObject props)
        {
            if (!(go.transform is RectTransform))
                throw new ArgumentException("Target has no RectTransform.");
            string kind = props["type"]?.Type == JTokenType.String ? props["type"].ToString().ToLowerInvariant() : null;
            string typeName;
            HashSet<string> allowed;
            switch (kind)
            {
                case "vertical":
                    typeName = "VerticalLayoutGroup";
                    allowed = LinearKeys;
                    break;

                case "horizontal":
                    typeName = "HorizontalLayoutGroup";
                    allowed = LinearKeys;
                    break;

                case "grid":
                    typeName = "GridLayoutGroup";
                    allowed = GridKeys;
                    break;

                case "layout_element":
                    typeName = "LayoutElement";
                    allowed = ElementKeys;
                    break;

                case "content_size_fitter":
                    typeName = "ContentSizeFitter";
                    allowed = FitterKeys;
                    break;

                default:
                    throw new ArgumentException("properties.type must be vertical, horizontal, grid, layout_element or content_size_fitter.");
            }

            Type type = RequireType(Ui + typeName);
            var c = go.GetComponent(type);
            if (kind == "vertical" || kind == "horizontal" || kind == "grid")
            {
                var existing = Find(go, Ui + "LayoutGroup");
                if (existing != null && !type.IsInstanceOfType(existing))
                    throw new ArgumentException("Target already has a different LayoutGroup; edit it instead.");
            }

            var values = new JObject(props);
            values.Remove("type");
            var assignments = Prepare(type, values, allowed);
            return Mutate("Set uGUI layout", () =>
            {
                var component = c != null ? c : Undo.AddComponent(go, type);
                Apply(component, assignments);
                return Changed(go, (component, assignments));
            });
        }

        private static object Edit(Component component, List<Assignment> values, GameObject go, string label)
        {
            return Mutate(label, () =>
            {
                Apply(component, values);
                return Changed(go, (component, values));
            });
        }

        private static object Changed(GameObject go, params (Component component, List<Assignment> values)[] edits) =>
            new SuccessResponse(
                "Updated uGUI element.",
                new
                {
                    instance_id = go.GetInstanceIDCompat(),
                    path = PathOf(go),
                    verification = ObserveAfterEdit(go, edits),
                }
            );

        internal static JObject ObserveCreated(GameObject go) => ObserveAfterEdit(go);

        private static JObject ObserveAfterEdit(GameObject go, params (Component component, List<Assignment> values)[] edits)
        {
            try
            {
                var batch = new PostEditVerification.Batch();
                foreach (var edit in edits.Take(16))
                {
                    if (edit.component == null)
                        continue;
                    batch.CaptureProperties(
                        edit.component,
                        edit.values.Take(PostEditVerification.MaxProperties)
                            .Select(value => new KeyValuePair<string, JToken>(value.Property.Name, ExpectedValue(value.Value)))
                    );
                }
                if (edits.Length == 0)
                {
                    foreach (Component component in PostEditVerification.Components(go, out _))
                        batch.Capture(component);
                }
                JObject report = batch.Observe();
                report["scope"] = "exact_ugui_target; retained_fields_and_current_ui; max16_components";
                report["target_instance_id"] = go.GetInstanceIDCompat();
                report["complete"] = false;
                if ((string)report["status"] != "issues_found")
                {
                    report["status"] = go.activeInHierarchy ? "pending" : "incomplete";
                    report["further_fixes_required"] = JValue.CreateNull();
                }
                report["reason"] = go.activeInHierarchy ? "normal_layout_update_pending" : "inactive_target";
                report["projection"] = JObject.FromObject(UguiProjectionDiagnostics.ObserveExact(go));
                var text = edits.Select(edit => edit.component).FirstOrDefault(component => component != null && component.GetType().FullName == Tmp);
                if (text != null)
                    report["text_layout"] = UguiTmpLayoutDiagnostics.ObserveDirtyState(text);
                return report;
            }
            catch
            {
                return PostEditVerification.Unavailable("exact_ugui_target", "post_edit_observation_unavailable");
            }
        }

        private static JToken ExpectedValue(object value)
        {
            if (value is UnityEngine.Object target)
                return new JObject { ["instanceID"] = target != null ? target.GetInstanceIDCompat() : 0 };
            if (value == null)
                return JValue.CreateNull();
            if (value is Enum)
                return new JValue(value.ToString());
            if (value is Vector2 v2)
                return new JArray(v2.x, v2.y);
            if (value is Vector3 v3)
                return new JArray(v3.x, v3.y, v3.z);
            if (value is Color color)
                return new JArray(color.r, color.g, color.b, color.a);
            return JToken.FromObject(value);
        }

        private static object Mutate(string label, Func<object> change)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                throw new ArgumentException("uGUI editing is supported in Edit Mode only.");
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName(label);
            try
            {
                object result = change();
                Undo.FlushUndoRecordObjects();
                Undo.CollapseUndoOperations(group);
                return result;
            }
            catch
            {
                Undo.FlushUndoRecordObjects();
                Undo.RevertAllDownToGroup(group);
                throw;
            }
            finally
            {
                Undo.IncrementCurrentGroup();
            }
        }

        private sealed class Assignment
        {
            public PropertyInfo Property;
            public object Value;
        }

        private static List<Assignment> Prepare(Type type, JObject props, HashSet<string> allowed)
        {
            CheckKeys(props, allowed);
            var values = new List<Assignment>();
            foreach (var entry in props.Properties())
            {
                var property = type.GetProperty(entry.Name, BindingFlags.Instance | BindingFlags.Public);
                if (property == null || !property.CanWrite || property.GetIndexParameters().Length != 0)
                    throw new ArgumentException($"Property '{entry.Name}' is unavailable on {type.Name} in this Unity version.");
                object value = ConvertValue(entry.Value, property.PropertyType, entry.Name);
                ValidateDomain(entry.Name, value);
                values.Add(new Assignment { Property = property, Value = value });
            }

            // Offsets depend on anchors and pivot, irrespective of JSON property order.
            // Set TMP fontSize while auto-sizing is disabled so its setter updates the authored base.
            return values
                .OrderBy(v =>
                    v.Property.Name == "enableAutoSizing" && v.Value is bool autoSize
                        ? autoSize
                            ? 3
                            : 1
                        : RectOrder(v.Property.Name)
                )
                .ToList();
        }

        private static int RectOrder(string key)
        {
            if (key == "anchorMin" || key == "anchorMax")
                return 0;
            if (key == "pivot")
                return 1;
            if (key == "offsetMin" || key == "offsetMax")
                return 3;
            return 2;
        }

        private static void Apply(Component component, List<Assignment> values)
        {
            if (values.Count == 0)
                return;
            Undo.RecordObject(component, "Edit uGUI properties");
            foreach (var value in values)
            {
                value.Property.SetValue(component, value.Value);
                if (
                    value.Property.Name == "fontSize"
                    && value.Property.DeclaringType?.FullName == "TMPro.TMP_Text"
                    && !(bool)component.GetType().GetProperty("enableAutoSizing").GetValue(component)
                )
                {
                    // TMP skips its authored base update when the requested size equals the computed size.
                    using var serialized = new SerializedObject(component);
                    using var authoredSize = serialized.FindProperty("m_fontSizeBase")
                        ?? throw new ArgumentException("TMP authored font size is unavailable in this Unity version.");
                    if (authoredSize.floatValue != (float)value.Value)
                    {
                        authoredSize.floatValue = (float)value.Value;
                        serialized.ApplyModifiedPropertiesWithoutUndo();
                    }
                }
            }
            Dirty(component);
        }

        private static void Dirty(Component c)
        {
            PrefabUtility.RecordPrefabInstancePropertyModifications(c);
            EditorUtility.SetDirty(c);
            if (c.gameObject.scene.IsValid())
                MCPForUnity.Editor.Helpers.SceneEditing.MarkDirty(c.gameObject.scene);
        }

        private static object ConvertValue(JToken token, Type type, string key)
        {
            if (type == typeof(float))
                return Number(token, key);
            if (type == typeof(int))
                return ReadInt(token, null, int.MinValue, int.MaxValue, key);
            if (type == typeof(bool))
                return ReadBool(token, null, key);
            if (type == typeof(string))
            {
                if (token.Type != JTokenType.String)
                    throw new ArgumentException(key + " must be a string.");
                return token.ToString();
            }

            if (type == typeof(Vector2))
            {
                float[] v = Vector(token, 2, key);
                return new Vector2(v[0], v[1]);
            }

            if (type == typeof(Vector3))
            {
                float[] v = Vector(token, 3, key);
                return new Vector3(v[0], v[1], v[2]);
            }

            if (type == typeof(Color))
            {
                float[] v = Vector(token, 4, key, true);
                if (v.Any(n => n < 0 || n > 1))
                    throw new ArgumentException("color channels must be 0..1.");
                return new Color(v[0], v[1], v[2], v[3]);
            }

            if (type == typeof(RectOffset))
            {
                if (!(token is JObject o) || o.Count != 4 || new[] { "left", "right", "top", "bottom" }.Any(k => o[k] == null))
                    throw new ArgumentException("padding must contain left, right, top and bottom integers.");
                return new RectOffset(
                    ReadInt(o["left"], null, 0, 100000, key),
                    ReadInt(o["right"], null, 0, 100000, key),
                    ReadInt(o["top"], null, 0, 100000, key),
                    ReadInt(o["bottom"], null, 0, 100000, key)
                );
            }

            if (type == typeof(Camera))
            {
                if (token.Type == JTokenType.Null)
                    return null;
                if (!Resolve(token, true).TryGetComponent(out Camera camera))
                    throw new ArgumentException("worldCamera target has no Camera.");
                return camera;
            }

            if (type.IsEnum)
            {
                if (
                    token.Type != JTokenType.String
                    || !Enum.GetNames(type).Any(n => string.Equals(n, token.ToString(), StringComparison.OrdinalIgnoreCase))
                    || !Enum.TryParse(type, token.ToString(), true, out object value)
                    || !Enum.IsDefined(type, value)
                )
                    throw new ArgumentException(key + " must be one of: " + string.Join(", ", Enum.GetNames(type)));
                return value;
            }

            throw new ArgumentException("Unsupported property type for " + key);
        }

        private static void ValidateDomain(string key, object value)
        {
            if (value is float f)
            {
                if (new[] { "fontSize", "fontSizeMin", "fontSizeMax", "scaleFactor", "referencePixelsPerUnit", "planeDistance" }.Contains(key) && f <= 0)
                    throw new ArgumentException(key + " must be positive.");
                if (key == "matchWidthOrHeight" && (f < 0 || f > 1))
                    throw new ArgumentException(key + " must be 0..1.");
                if (ElementKeys.Contains(key) && key != "layoutPriority" && f < -1)
                    throw new ArgumentException(key + " must be at least -1.");
            }

            if (value is int n && (key == "constraintCount" || key == "fontSize") && n < 1)
                throw new ArgumentException(key + " must be positive.");
            if (value is int order && key == "sortingOrder" && (order < short.MinValue || order > short.MaxValue))
                throw new ArgumentException("sortingOrder must be between -32768 and 32767.");
            if (value is Vector2 v && (key == "referenceResolution" || key == "cellSize") && (v.x <= 0 || v.y <= 0))
                throw new ArgumentException(key + " dimensions must be positive.");
        }

        private static void ValidateRect(RectTransform rt, JObject props, bool stretchDefaults = false)
        {
            CheckKeys(props, RectKeys);
            Vector2 min =
                props["anchorMin"] != null ? (Vector2)ConvertValue(props["anchorMin"], typeof(Vector2), "anchorMin")
                : rt != null ? rt.anchorMin
                : stretchDefaults ? Vector2.zero
                : new Vector2(.5f, .5f);
            Vector2 max =
                props["anchorMax"] != null ? (Vector2)ConvertValue(props["anchorMax"], typeof(Vector2), "anchorMax")
                : rt != null ? rt.anchorMax
                : stretchDefaults ? Vector2.one
                : new Vector2(.5f, .5f);
            if (min.x > max.x || min.y > max.y)
                throw new ArgumentException("anchorMin must not exceed anchorMax.");
            if (props["pivot"] != null)
            {
                var pivot = (Vector2)ConvertValue(props["pivot"], typeof(Vector2), "pivot");
                if (pivot.x < 0 || pivot.x > 1 || pivot.y < 0 || pivot.y > 1)
                    throw new ArgumentException("pivot must be 0..1 on each axis.");
            }

            if ((props["offsetMin"] != null || props["offsetMax"] != null) && (props["sizeDelta"] != null || props["anchoredPosition"] != null))
                throw new ArgumentException("Use offsets or sizeDelta/anchoredPosition in one request, since these properties overlap.");
            // Offset setters derive position and size using float arithmetic. Individually
            // finite endpoints can still overflow those serialized fields.
            Vector2 size =
                rt != null ? rt.sizeDelta
                : stretchDefaults ? Vector2.zero
                : new Vector2(160, 80);
            Vector2 position = rt != null ? rt.anchoredPosition : Vector2.zero;
            Vector2 projectedPivot =
                props["pivot"] != null ? (Vector2)ConvertValue(props["pivot"], typeof(Vector2), "pivot")
                : rt != null ? rt.pivot
                : new Vector2(.5f, .5f);
            foreach (var entry in props.Properties().Where(p => p.Name == "offsetMin" || p.Name == "offsetMax"))
            {
                Vector2 value = (Vector2)ConvertValue(entry.Value, typeof(Vector2), entry.Name);
                bool isMin = entry.Name == "offsetMin";
                Vector2 offset =
                    value - (isMin ? position - Vector2.Scale(size, projectedPivot) : position + Vector2.Scale(size, Vector2.one - projectedPivot));
                size += isMin ? -offset : offset;
                position += Vector2.Scale(offset, isMin ? Vector2.one - projectedPivot : projectedPivot);
                if (!Finite(size) || !Finite(position))
                    throw new ArgumentException("Offsets would overflow RectTransform position or size. Use smaller finite offsets.");
            }
        }

        private static bool Finite(Vector2 value) => !float.IsNaN(value.x) && !float.IsInfinity(value.x) && !float.IsNaN(value.y) && !float.IsInfinity(value.y);

        private static void ValidateTextRange(Component c, JObject props)
        {
            float? min =
                props["fontSizeMin"] == null
                    ? c == null
                        ? 8f
                        : ReadFloatProperty(c, "fontSizeMin")
                    : Number(props["fontSizeMin"], "fontSizeMin");
            float? max =
                props["fontSizeMax"] == null
                    ? c == null
                        ? 72f
                        : ReadFloatProperty(c, "fontSizeMax")
                    : Number(props["fontSizeMax"], "fontSizeMax");
            if (min.HasValue && max.HasValue && min > max)
                throw new ArgumentException("fontSizeMin must not exceed fontSizeMax.");
        }

        private static float? ReadFloatProperty(Component c, string key) => c == null ? null : c.GetType().GetProperty(key)?.GetValue(c) as float?;

        private static bool IsDriven(RectTransform rt, Dictionary<string, Type> types = null)
        {
            Type fitterType = TypeOf(Ui + "ContentSizeFitter", types);
            var driven = typeof(RectTransform).GetProperty("drivenByObject");
            if (driven?.GetValue(rt) is UnityEngine.Object owner && owner != null)
            {
                if (owner.GetType() != fitterType)
                    return true;
                // An unconstrained built-in fitter can retain ownership without driving any property.
                // Stale flags still require a normal layout pass before edits can preserve Undo.
                var flags = typeof(RectTransform).GetProperty("drivenProperties", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (!(flags?.GetValue(rt) is DrivenTransformProperties properties) || properties != DrivenTransformProperties.None)
                    return true;
            }
            if (fitterType != null)
            {
                foreach (var fitter in rt.GetComponents(fitterType))
                {
                    if (
                        Enabled(fitter)
                        && (
                            Convert.ToInt32(fitter.GetType().GetProperty("horizontalFit").GetValue(fitter)) != 0
                            || Convert.ToInt32(fitter.GetType().GetProperty("verticalFit").GetValue(fitter)) != 0
                        )
                    )
                        return true;
                }
            }

            // Another fitter can replace the native tracker owner without stopping aspect callbacks.
            Type aspectType = TypeOf(Ui + "AspectRatioFitter", types);
            var aspect = aspectType == null ? null : rt.GetComponent(aspectType);
            if (Enabled(aspect))
            {
                int mode = Convert.ToInt32(aspect.GetType().GetProperty("aspectMode").GetValue(aspect));
                bool controlsSize = mode == 1 || mode == 2 || ((mode == 3 || mode == 4) && rt.parent != null);
                var valid = aspectType.GetMethod("IsComponentValidOnObject", BindingFlags.Public | BindingFlags.Instance);
                if (controlsSize && (aspect.GetType() != aspectType || valid == null || (bool)valid.Invoke(aspect, null)))
                    return true;
            }

            if (rt.parent == null || !rt.gameObject.activeInHierarchy)
                return false;
            Type ignorer = TypeOf(Ui + "ILayoutIgnorer", types, false);
            if (ignorer != null)
            {
                var components = rt.GetComponents(ignorer);
                // Match LayoutGroup.CalculateLayoutInputHorizontal: disabled ignorers
                // still participate, and any false value includes the child in layout.
                if (components.Length > 0 && components.All(c => (bool)ignorer.GetProperty("ignoreLayout").GetValue(c)))
                    return false;
            }

            return Enabled(Find(rt.parent.gameObject, Ui + "LayoutGroup", types));
        }

        private static bool Enabled(Component c) => c != null && (!(c is Behaviour b) || b.isActiveAndEnabled);

        internal static UnityEngine.Object DefaultFont()
        {
            Type settings = UnityTypeResolver.ResolveAny("TMPro.TMP_Settings");
            UnityEngine.Object font;
            try
            {
                font = settings?.GetProperty("defaultFontAsset", BindingFlags.Static | BindingFlags.Public)?.GetValue(null) as UnityEngine.Object;
            }
            catch (TargetInvocationException e) when (e.InnerException is NullReferenceException)
            {
                throw new ArgumentException(
                    "TMP settings/default font are missing. Configure TMP essentials before creating text. No import dialog was opened."
                );
            }

            if (font == null)
                throw new ArgumentException(
                    "TMP default font is missing. Configure TMP essentials/defaultFontAsset before creating text. No import dialog was opened."
                );
            return font;
        }

        private static Component Find(GameObject go, string name, Dictionary<string, Type> types = null)
        {
            Type type = TypeOf(name, types);
            return type == null ? null : go.GetComponent(type);
        }

        private static Type TypeOf(string name, Dictionary<string, Type> types = null, bool component = true)
        {
            if (types != null && types.TryGetValue(name, out Type cached))
                return cached;
            Type type = component ? UnityTypeResolver.ResolveComponent(name) : UnityTypeResolver.ResolveAny(name);
            if (types != null)
                types[name] = type;
            return type;
        }

        internal static Type RequireType(string name) =>
            TypeOf(name)
            ?? throw new ArgumentException("Required optional component is unavailable: " + name + ". Install/enable the corresponding uGUI or TMP package.");

        internal static GameObject Resolve(JToken target, bool includeInactive)
        {
            if (target == null || (target.Type != JTokenType.String && target.Type != JTokenType.Integer) || string.IsNullOrWhiteSpace(target.ToString()))
                throw new ArgumentException("target/parent must be a scene GameObject name, hierarchy path or instance ID.");
            string name = target is JValue scalar ? scalar.ToString(CultureInfo.InvariantCulture) : target.ToString();
            if (target.Type == JTokenType.Integer && !int.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                throw new ArgumentException("Numeric target/parent instance ID must fit a signed 32-bit integer.");
            if (int.TryParse(name, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
            {
                var go = GameObjectLookup.FindById(id);
                RequireSceneObject(go, includeInactive);
                return go;
            }

            var matches = SceneObjects(includeInactive)
                .Where(go => name.Contains("/") ? GameObjectLookup.MatchesPath(go, "/" + name.TrimStart('/')) : go.name == name)
                .Take(2)
                .ToArray();
            if (matches.Length == 0)
                throw new ArgumentException("Target was not found in loaded scenes/current prefab stage: " + name);
            if (matches.Length > 1)
                throw new ArgumentException("Target is ambiguous. Use a unique full hierarchy path or instance ID: " + name);
            return matches[0];
        }

        private static void RequireSceneObject(GameObject go, bool includeInactive)
        {
            if (go == null || EditorUtility.IsPersistent(go) || !go.scene.IsValid() || !go.scene.isLoaded)
                throw new ArgumentException("Target must be a loaded scene object; prefab/asset edits by asset ID are unsupported.");
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && go.scene != stage.scene)
                throw new ArgumentException("Target is outside the current prefab stage.");
            if (stage == null && EditorSceneManager.IsPreviewScene(go.scene))
                throw new ArgumentException("Preview scene targets are unsupported.");
            if (!includeInactive && !go.activeInHierarchy)
                throw new ArgumentException("Target is inactive; set include_inactive=true.");
        }

        internal static IEnumerable<GameObject> SceneObjects(bool includeInactive)
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null)
            {
                if (stage.prefabContentsRoot != null)
                    foreach (var go in Descendants(stage.prefabContentsRoot, includeInactive))
                        yield return go;
                yield break;
            }

            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (!scene.IsValid() || !scene.isLoaded || EditorSceneManager.IsPreviewScene(scene))
                    continue;
                foreach (var root in scene.GetRootGameObjects())
                foreach (var go in Descendants(root, includeInactive))
                    yield return go;
            }
        }

        internal static IEnumerable<GameObject> Descendants(GameObject root, bool includeInactive)
        {
            if (!includeInactive && !root.activeInHierarchy)
                yield break;
            yield return root;
            // Keep one frame per depth; a wide hierarchy must not enqueue all children
            // before a capped reader can stop at max_nodes.
            var pending = new Stack<TraversalFrame>();
            pending.Push(new TraversalFrame { Transform = root.transform });
            while (pending.Count > 0)
            {
                var frame = pending.Peek();
                if (frame.NextChild >= frame.Transform.childCount)
                {
                    pending.Pop();
                    continue;
                }

                var child = frame.Transform.GetChild(frame.NextChild++);
                if (!includeInactive && !child.gameObject.activeInHierarchy)
                    continue;
                yield return child.gameObject;
                pending.Push(new TraversalFrame { Transform = child });
            }
        }

        private sealed class TraversalFrame
        {
            public Transform Transform;
            public int NextChild;
        }

        private static object Hierarchy(GameObject root, bool includeInactive, int maxNodes)
        {
            var nodes = new JArray();
            // Missing optional types are cached only for this read; the shared resolver
            // deliberately retains successful lookups only.
            var types = new Dictionary<string, Type>(StringComparer.Ordinal);
            bool truncated = false;
            foreach (var go in Descendants(root, includeInactive))
            {
                if (nodes.Count == maxNodes)
                {
                    truncated = true;
                    break;
                }

                var rt = go.transform as RectTransform;
                var c = Find(go, Tmp, types);
                if (c == null)
                    c = Find(go, Ui + "Text", types);
                var node = new JObject
                {
                    ["instance_id"] = go.GetInstanceIDCompat(),
                    ["name"] = go.name,
                    ["path"] = PathOf(go),
                    ["active"] = go.activeInHierarchy,
                    ["parent_id"] = go.transform.parent == null ? 0 : go.transform.parent.gameObject.GetInstanceIDCompat(),
                    ["components"] = new JArray(go.GetComponents<Component>().Where(x => x != null).Select(x => x.GetType().FullName)),
                };
                if (rt != null)
                    node["rect"] = new JObject
                    {
                        ["anchorMin"] = Vec(rt.anchorMin),
                        ["anchorMax"] = Vec(rt.anchorMax),
                        ["pivot"] = Vec(rt.pivot),
                        ["anchoredPosition"] = Vec(rt.anchoredPosition),
                        ["sizeDelta"] = Vec(rt.sizeDelta),
                        ["width"] = rt.rect.width,
                        ["height"] = rt.rect.height,
                        ["layout_driven"] = IsDriven(rt, types),
                    };
                if (c != null)
                    node["text"] = c.GetType().GetProperty("text")?.GetValue(c)?.ToString();
                nodes.Add(node);
            }

            return new SuccessResponse(
                "Read uGUI hierarchy.",
                new
                {
                    nodes,
                    count = nodes.Count,
                    truncated,
                    max_nodes = maxNodes,
                }
            );
        }

        private static JArray Vec(Vector2 v) => new JArray(v.x, v.y);

        private static string PathOf(GameObject go)
        {
            var names = new Stack<string>();
            for (Transform t = go.transform; t != null; t = t.parent)
                names.Push(t.name);
            return string.Join("/", names);
        }

        private static void ValidateResolutions(JToken token)
        {
            if (token == null)
                return;
            if (!(token is JArray a) || a.Count < 1 || a.Count > 8)
                throw new ArgumentException("resolutions must contain 1..8 resolution objects.");
            foreach (var item in a)
            {
                if (!(item is JObject o) || o.Count != 2 || o["width"] == null || o["height"] == null)
                    throw new ArgumentException("Each resolution must contain width and height.");
                ReadInt(o["width"], null, 64, 8192, "width");
                ReadInt(o["height"], null, 64, 8192, "height");
            }
        }

        private static HashSet<string> Keys(string keys) => new HashSet<string>(keys.Split(' '), StringComparer.Ordinal);

        private static JObject Select(JObject props, HashSet<string> keys) =>
            new JObject(props.Properties().Where(p => keys.Contains(p.Name)).Select(p => new JProperty(p.Name, p.Value.DeepClone())));

        private static void CheckKeys(JObject props, HashSet<string> allowed)
        {
            foreach (var p in props.Properties())
                if (!allowed.Contains(p.Name))
                    throw new ArgumentException("Unsupported property: " + p.Name + ". Supported: " + string.Join(", ", allowed.OrderBy(k => k)));
        }

        private static float Number(JToken token, string key)
        {
            if (token == null || (token.Type != JTokenType.Integer && token.Type != JTokenType.Float))
                throw new ArgumentException(key + " must be a finite number.");
            double n = token.Value<double>();
            if (double.IsNaN(n) || double.IsInfinity(n) || n > float.MaxValue || n < -float.MaxValue)
                throw new ArgumentException(key + " must be a finite float.");
            return (float)n;
        }

        private static float[] Vector(JToken token, int count, string key, bool color = false)
        {
            JToken[] items;
            if (token is JArray a && a.Count == count)
                items = a.ToArray();
            else if (token is JObject o && o.Count == count)
            {
                string[] names = color ? new[] { "r", "g", "b", "a" } : new[] { "x", "y", "z" };
                items = names.Take(count).Select(n => o[n]).ToArray();
            }
            else
                throw new ArgumentException(key + " must be a " + count + "-number array or vector object.");
            return items.Select(t => Number(t, key)).ToArray();
        }

        private static int ReadInt(JToken token, int? fallback, int min, int max, string key)
        {
            if (token == null && fallback.HasValue)
                return fallback.Value;
            string value = token is JValue scalar ? scalar.ToString(CultureInfo.InvariantCulture) : token?.ToString();
            if (
                token == null
                || token.Type != JTokenType.Integer
                || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n)
                || n < min
                || n > max
            )
                throw new ArgumentException(key + " must be an integer in " + min + ".." + max + ".");
            return n;
        }

        private static bool ReadBool(JToken token, bool? fallback, string key)
        {
            if (token == null && fallback.HasValue)
                return fallback.Value;
            if (token == null || token.Type != JTokenType.Boolean)
                throw new ArgumentException(key + " must be a boolean.");
            return token.Value<bool>();
        }
    }
}
