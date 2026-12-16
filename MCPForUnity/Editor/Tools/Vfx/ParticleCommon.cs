using System;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.Vfx
{
    internal static class ParticleCommon
    {
        public static ParticleSystem FindParticleSystem(JObject @params) => ManageVfxCommon.FindComponent<ParticleSystem>(@params);

        public static ParticleSystem FindParticleSystem(JObject @params, out string error) => ManageVfxCommon.FindComponent<ParticleSystem>(@params, out error);

        public static string FindParticleSystemError(JObject @params) => ManageVfxCommon.FindComponentError<ParticleSystem>(@params);

        public static ParticleSystemRenderer FindParticleSystemRenderer(ParticleSystem ps) => ps != null ? ps.GetComponent<ParticleSystemRenderer>() : null;

        private const string CurveError =
            "Expected a number, [min,max], {min,max}, Constant (value), TwoConstants, Curve (keys) or TwoCurves (curveMin,curveMax).";
        private const string ColorError = "Expected RGB(A) as a list or object, hex #RGB(A) or #RRGGBB(AA), Color, TwoColors or Gradient.";

        private static string Mode(JObject obj) => obj["mode"]?.ToString().Replace("_", "").ToLowerInvariant();

        private static AnimationCurve Curve(JToken token)
        {
            if (!(token is JObject obj))
                throw new ArgumentException(CurveError);
            if (obj["keys"] is JArray keys)
            {
                if (keys.Count == 0 || keys.Count > 256)
                    throw new ArgumentException(CurveError);
                foreach (var key in keys)
                    if (!(key is JObject row) || row["time"] == null || row["value"] == null)
                        throw new ArgumentException(CurveError);
            }
            else if (obj["keys"] != null || (obj["start"] ?? obj["startValue"] ?? obj["end"] ?? obj["endValue"]) == null)
                throw new ArgumentException(CurveError);
            return VectorParsing.ParseAnimationCurve(obj) ?? throw new ArgumentException(CurveError);
        }

        private static void RejectNullValues(JToken value, string message)
        {
            if (
                value == null
                || value.Type == JTokenType.Null
                || (value is JContainer parent && parent.Descendants().Any(item => item.Type == JTokenType.Null))
            )
                throw new ArgumentException(message);
        }

        public static ParticleSystem.MinMaxCurve ParseMinMaxCurve(JToken token)
        {
            RejectNullValues(token, CurveError);
            if (token?.Type == JTokenType.Float || token?.Type == JTokenType.Integer)
                return new ParticleSystem.MinMaxCurve(token.ReadScalar<float>());
            if (token is JArray range && range.Count == 2)
                return new ParticleSystem.MinMaxCurve(range[0].ReadScalar<float>(), range[1].ReadScalar<float>());
            if (token is JObject obj)
            {
                string mode = Mode(obj) ?? (obj["min"] != null || obj["max"] != null ? "twoconstants" : "constant");
                switch (mode)
                {
                    case "constant" when obj["value"] != null:
                        return new ParticleSystem.MinMaxCurve(obj["value"].ReadScalar<float>());
                    case "randombetweenconstants":
                    case "twoconstants":
                        if (obj["min"] == null || obj["max"] == null)
                            break;
                        return new ParticleSystem.MinMaxCurve(obj["min"].ReadScalar<float>(), obj["max"].ReadScalar<float>());
                    case "twocurves":
                    case "curve" when obj["originalMode"]?.ToString() == "two_curves":
                        return new ParticleSystem.MinMaxCurve(obj["multiplier"]?.ReadScalar<float>() ?? 1f, Curve(obj["curveMin"]), Curve(obj["curveMax"]));
                    case "curve":
                        return new ParticleSystem.MinMaxCurve(obj["multiplier"]?.ReadScalar<float>() ?? 1f, Curve(obj));
                }
            }
            throw new ArgumentException(CurveError);
        }

        private static Color ColorValue(JToken token)
        {
            if (
                token?.Type == JTokenType.String
                && token.ToString().StartsWith("#", StringComparison.Ordinal)
                && ColorUtility.TryParseHtmlString(token.ToString(), out var color)
            )
                return color;
            if (token is JArray list && list.Count > 4)
                throw new ArgumentException(ColorError);
            return VectorParsing.ParseColor(token) ?? throw new ArgumentException(ColorError);
        }

        public static ParticleSystem.MinMaxGradient ParseMinMaxGradient(JToken token)
        {
            RejectNullValues(token, ColorError);
            if (token is JObject obj)
            {
                switch (Mode(obj) ?? "color")
                {
                    case "color":
                        return new ParticleSystem.MinMaxGradient(ColorValue(obj["color"] ?? obj));
                    case "twocolors":
                        return new ParticleSystem.MinMaxGradient(ColorValue(obj["colorMin"]), ColorValue(obj["colorMax"]));
                    case "gradient":
                        if (obj["startColor"] == null && !(obj["colorKeys"] is JArray { Count: > 0 }) && !(obj["alphaKeys"] is JArray { Count: > 0 }))
                            throw new ArgumentException(ColorError);
                        if (obj["startColor"] != null)
                        {
                            var start = ColorValue(obj["startColor"]);
                            var end = ColorValue(obj["endColor"] ?? obj["startColor"]);
                            var gradient = new Gradient();
                            gradient.SetKeys(
                                new[] { new GradientColorKey(start, 0), new GradientColorKey(end, 1) },
                                new[]
                                {
                                    new GradientAlphaKey(obj["startAlpha"]?.ReadScalar<float>() ?? start.a, 0),
                                    new GradientAlphaKey(obj["endAlpha"]?.ReadScalar<float>() ?? end.a, 1),
                                }
                            );
                            return new ParticleSystem.MinMaxGradient(gradient);
                        }
                        if (obj["colorKeys"] is JArray keys)
                            foreach (var key in keys)
                                if (!(key is JObject entry) || !VectorParsing.ParseColor(entry["color"]).HasValue)
                                    throw new ArgumentException(ColorError);
                        return new ParticleSystem.MinMaxGradient(ManageVfxCommon.ParseGradient(obj));
                    default:
                        throw new ArgumentException(ColorError);
                }
            }
            return new ParticleSystem.MinMaxGradient(ColorValue(token));
        }
    }
}
