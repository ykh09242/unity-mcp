using System;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
#if UNITY_VFX_GRAPH
using UnityEngine.VFX;
#endif

namespace MCPForUnity.Editor.Tools.Vfx
{
    /// <summary>
    /// Parameter setter operations for VFX Graph (VisualEffect component).
    /// Requires com.unity.visualeffectgraph package and UNITY_VFX_GRAPH symbol.
    /// </summary>
    internal static class VfxGraphWrite
    {
#if !UNITY_VFX_GRAPH
        public static object SetParameter<T>(JObject @params, Action<object, string, T> setter)
        {
            return new { success = false, message = "VFX Graph package (com.unity.visualeffectgraph) not installed" };
        }

        public static object SetVector(JObject @params, int dims)
        {
            return new { success = false, message = "VFX Graph package (com.unity.visualeffectgraph) not installed" };
        }

        public static object SetColor(JObject @params)
        {
            return new { success = false, message = "VFX Graph package (com.unity.visualeffectgraph) not installed" };
        }

        public static object SetGradient(JObject @params)
        {
            return new { success = false, message = "VFX Graph package (com.unity.visualeffectgraph) not installed" };
        }

        public static object SetTexture(JObject @params)
        {
            return new { success = false, message = "VFX Graph package (com.unity.visualeffectgraph) not installed" };
        }

        public static object SetMesh(JObject @params)
        {
            return new { success = false, message = "VFX Graph package (com.unity.visualeffectgraph) not installed" };
        }

        public static object SetCurve(JObject @params)
        {
            return new { success = false, message = "VFX Graph package (com.unity.visualeffectgraph) not installed" };
        }

        public static object SendEvent(JObject @params)
        {
            return new { success = false, message = "VFX Graph package (com.unity.visualeffectgraph) not installed" };
        }
#else
        public static object SetParameter<T>(JObject @params, Action<VisualEffect, string, T> setter)
        {
            VisualEffect vfx = VfxGraphCommon.FindVisualEffect(@params);
            if (vfx == null)
            {
                return new { success = false, message = "VisualEffect not found" };
            }

            string param = @params["parameter"]?.ToString();
            if (string.IsNullOrEmpty(param))
            {
                return new { success = false, message = "Parameter name required" };
            }

            JToken valueToken = ToolParams.RequireValue(@params, "value");

            // Safely deserialize the value
            T value;
            try
            {
                value = valueToken.ReadScalar<T>();
            }
            catch (JsonException ex)
            {
                return new { success = false, message = $"Invalid value for {param}: {ex.Message}" };
            }
            catch (Exception ex) when (ex is InvalidCastException || ex is ArgumentException)
            {
                return new { success = false, message = $"Invalid value type for {param}: {ex.Message}" };
            }

            bool hasParameter =
                typeof(T) == typeof(float) ? vfx.HasFloat(param)
                : typeof(T) == typeof(int) ? vfx.HasInt(param)
                : typeof(T) == typeof(bool) && vfx.HasBool(param);
            if (!hasParameter)
                return new { success = false, message = $"Parameter '{param}' not found or is not of type {typeof(T).Name}" };

            ToolParams.CheckKeys(@params, "VFX parameter", "action", "target", "searchMethod", "componentIndex", "parameter", "value");
            Undo.RecordObject(vfx, $"Set VFX {param}");
            setter(vfx, param, value);
            EditorUtility.SetDirty(vfx);

            return new
            {
                success = true,
                message = $"Set {param} = {value}",
                data = new { verification = VfxGraphExposedRead.ObserveExact(vfx, param, typeof(T)) },
            };
        }

        public static object SetVector(JObject @params, int dims)
        {
            VisualEffect vfx = VfxGraphCommon.FindVisualEffect(@params);
            if (vfx == null)
            {
                return new { success = false, message = "VisualEffect not found" };
            }

            string param = @params["parameter"]?.ToString();
            if (string.IsNullOrEmpty(param))
            {
                return new { success = false, message = "Parameter name required" };
            }

            if (dims != 2 && dims != 3 && dims != 4)
            {
                return new { success = false, message = $"Unsupported vector dimension: {dims}. Expected 2, 3, or 4." };
            }

            bool hasParameter =
                dims == 2 ? vfx.HasVector2(param)
                : dims == 3 ? vfx.HasVector3(param)
                : vfx.HasVector4(param);
            if (!hasParameter)
                return new { success = false, message = $"Parameter '{param}' not found or is not a Vector{dims}" };

            JToken token = ToolParams.RequireValue(@params, "value");
            Vector4 vec;
            if (dims == 2)
            {
                Vector2 value = VectorParsing.ParseVector2(token) ?? throw new ArgumentException("'value' must contain two finite numeric components.");
                vec = new Vector4(value.x, value.y, 0, 0);
            }
            else if (dims == 3)
            {
                Vector3 value = ManageVfxCommon.ParseVector3(token);
                vec = new Vector4(value.x, value.y, value.z, 0);
            }
            else
                vec = ManageVfxCommon.ParseVector4(token);
            ToolParams.CheckKeys(@params, "VFX parameter", "action", "target", "searchMethod", "componentIndex", "parameter", "value");
            Undo.RecordObject(vfx, $"Set VFX {param}");

            switch (dims)
            {
                case 2:
                    vfx.SetVector2(param, new Vector2(vec.x, vec.y));
                    break;
                case 3:
                    vfx.SetVector3(param, new Vector3(vec.x, vec.y, vec.z));
                    break;
                case 4:
                    vfx.SetVector4(param, vec);
                    break;
            }

            EditorUtility.SetDirty(vfx);
            return new
            {
                success = true,
                message = $"Set {param}",
                data = new
                {
                    verification = VfxGraphExposedRead.ObserveExact(
                        vfx,
                        param,
                        dims == 2 ? typeof(Vector2)
                            : dims == 3 ? typeof(Vector3)
                            : typeof(Vector4)
                    ),
                },
            };
        }

        public static object SetColor(JObject @params)
        {
            VisualEffect vfx = VfxGraphCommon.FindVisualEffect(@params);
            if (vfx == null)
            {
                return new { success = false, message = "VisualEffect not found" };
            }

            string param = @params["parameter"]?.ToString();
            if (string.IsNullOrEmpty(param))
            {
                return new { success = false, message = "Parameter name required" };
            }

            if (!vfx.HasVector4(param))
                return new { success = false, message = $"Parameter '{param}' not found or is not a Vector4 color" };

            if (@params["color"] != null && @params["value"] != null && !JToken.DeepEquals(@params["color"], @params["value"]))
                throw new ArgumentException("Conflicting 'value' and 'color' inputs.");
            Color color = ManageVfxCommon.ParseColor(ToolParams.RequireValue(@params, @params["color"] == null ? "value" : "color"));
            ToolParams.CheckKeys(@params, "VFX parameter", "action", "target", "searchMethod", "componentIndex", "parameter", "value", "color");
            Undo.RecordObject(vfx, $"Set VFX Color {param}");
            vfx.SetVector4(param, new Vector4(color.r, color.g, color.b, color.a));
            EditorUtility.SetDirty(vfx);

            return new
            {
                success = true,
                message = $"Set color {param}",
                data = new { verification = VfxGraphExposedRead.ObserveExact(vfx, param, typeof(Vector4)) },
            };
        }

        public static object SetGradient(JObject @params)
        {
            VisualEffect vfx = VfxGraphCommon.FindVisualEffect(@params);
            if (vfx == null)
            {
                return new { success = false, message = "VisualEffect not found" };
            }

            string param = @params["parameter"]?.ToString();
            if (string.IsNullOrEmpty(param))
            {
                return new { success = false, message = "Parameter name required" };
            }

            if (!vfx.HasGradient(param))
                return new { success = false, message = $"Parameter '{param}' not found or is not a Gradient" };

            Gradient gradient = ManageVfxCommon.ParseGradient(ToolParams.RequireValue(@params, "gradient"));
            ToolParams.CheckKeys(@params, "VFX parameter", "action", "target", "searchMethod", "componentIndex", "parameter", "gradient");
            Undo.RecordObject(vfx, $"Set VFX Gradient {param}");
            vfx.SetGradient(param, gradient);
            EditorUtility.SetDirty(vfx);

            return new
            {
                success = true,
                message = $"Set gradient {param}",
                data = new { verification = VfxGraphExposedRead.ObserveExact(vfx, param, typeof(Gradient)) },
            };
        }

        public static object SetTexture(JObject @params)
        {
            VisualEffect vfx = VfxGraphCommon.FindVisualEffect(@params);
            if (vfx == null)
            {
                return new { success = false, message = "VisualEffect not found" };
            }

            string param = @params["parameter"]?.ToString();
            string path = @params["texturePath"]?.ToString();
            if (string.IsNullOrEmpty(param) || string.IsNullOrEmpty(path))
            {
                return new { success = false, message = "Parameter and texturePath required" };
            }

            if (!vfx.HasTexture(param))
                return new { success = false, message = $"Parameter '{param}' not found or is not a Texture" };

            Texture tex = ObjectResolver.LoadAssetReference(path, typeof(Texture), out string lookupError) as Texture;
            if (tex == null)
                return new { success = false, message = lookupError };

            ToolParams.CheckKeys(@params, "VFX parameter", "action", "target", "searchMethod", "componentIndex", "parameter", "texturePath");
            Undo.RecordObject(vfx, $"Set VFX Texture {param}");
            vfx.SetTexture(param, tex);
            EditorUtility.SetDirty(vfx);

            return new
            {
                success = true,
                message = $"Set texture {param} = {tex.name}",
                data = new { verification = VfxGraphExposedRead.ObserveExact(vfx, param, typeof(Texture)) },
            };
        }

        public static object SetMesh(JObject @params)
        {
            VisualEffect vfx = VfxGraphCommon.FindVisualEffect(@params);
            if (vfx == null)
            {
                return new { success = false, message = "VisualEffect not found" };
            }

            string param = @params["parameter"]?.ToString();
            string path = @params["meshPath"]?.ToString();
            if (string.IsNullOrEmpty(param) || string.IsNullOrEmpty(path))
            {
                return new { success = false, message = "Parameter and meshPath required" };
            }

            if (!vfx.HasMesh(param))
                return new { success = false, message = $"Parameter '{param}' not found or is not a Mesh" };

            var findInst = new JObject { ["find"] = path };
            Mesh mesh = ObjectResolver.Resolve(findInst, typeof(Mesh)) as Mesh;
            if (mesh == null)
            {
                return new { success = false, message = $"Mesh not found: {path}" };
            }

            ToolParams.CheckKeys(@params, "VFX parameter", "action", "target", "searchMethod", "componentIndex", "parameter", "meshPath");
            Undo.RecordObject(vfx, $"Set VFX Mesh {param}");
            vfx.SetMesh(param, mesh);
            EditorUtility.SetDirty(vfx);

            return new
            {
                success = true,
                message = $"Set mesh {param} = {mesh.name}",
                data = new { verification = VfxGraphExposedRead.ObserveExact(vfx, param, typeof(Mesh)) },
            };
        }

        public static object SetCurve(JObject @params)
        {
            VisualEffect vfx = VfxGraphCommon.FindVisualEffect(@params);
            if (vfx == null)
            {
                return new { success = false, message = "VisualEffect not found" };
            }

            string param = @params["parameter"]?.ToString();
            if (string.IsNullOrEmpty(param))
            {
                return new { success = false, message = "Parameter name required" };
            }

            if (!vfx.HasAnimationCurve(param))
                return new { success = false, message = $"Parameter '{param}' not found or is not an AnimationCurve" };

            AnimationCurve curve = ManageVfxCommon.ParseAnimationCurve(ToolParams.RequireValue(@params, "curve"), 1f);
            ToolParams.CheckKeys(@params, "VFX parameter", "action", "target", "searchMethod", "componentIndex", "parameter", "curve");
            Undo.RecordObject(vfx, $"Set VFX Curve {param}");
            vfx.SetAnimationCurve(param, curve);
            EditorUtility.SetDirty(vfx);

            return new
            {
                success = true,
                message = $"Set curve {param}",
                data = new { verification = VfxGraphExposedRead.ObserveExact(vfx, param, typeof(AnimationCurve)) },
            };
        }

        public static object SendEvent(JObject @params)
        {
            VisualEffect vfx = VfxGraphCommon.FindVisualEffect(@params);
            if (vfx == null)
            {
                return new { success = false, message = "VisualEffect not found" };
            }

            string eventName = @params["eventName"]?.ToString();
            if (string.IsNullOrEmpty(eventName))
            {
                return new { success = false, message = "Event name required" };
            }

            // Reject invalid payloads before allocating or writing native event attributes.
            Vector3? position = @params["position"] != null ? ManageVfxCommon.ParseVector3(@params["position"]) : (Vector3?)null;
            Vector3? velocity = @params["velocity"] != null ? ManageVfxCommon.ParseVector3(@params["velocity"]) : (Vector3?)null;
            Color? color = @params["color"] != null ? ManageVfxCommon.ParseColor(@params["color"]) : (Color?)null;
            float? sizeValue = @params["size"].ReadScalar<float?>();
            float? lifetimeValue = @params["lifetime"].ReadScalar<float?>();

            using VFXEventAttribute attr = vfx.CreateVFXEventAttribute();
            if (position.HasValue)
            {
                attr.SetVector3("position", position.Value);
            }
            if (velocity.HasValue)
            {
                attr.SetVector3("velocity", velocity.Value);
            }
            if (color.HasValue)
            {
                var c = color.Value;
                attr.SetVector3("color", new Vector3(c.r, c.g, c.b));
            }
            if (sizeValue.HasValue)
            {
                attr.SetFloat("size", sizeValue.Value);
            }
            if (lifetimeValue.HasValue)
            {
                attr.SetFloat("lifetime", lifetimeValue.Value);
            }

            vfx.SendEvent(eventName, attr);
            return new { success = true, message = $"Sent event '{eventName}'" };
        }
#endif
    }
}
