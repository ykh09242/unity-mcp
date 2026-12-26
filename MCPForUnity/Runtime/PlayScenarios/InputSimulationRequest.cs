using System;
using System.Globalization;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.Input
{
    /// <summary>Validated input command shared with optional package adapters.</summary>
    public sealed partial class InputSimulationRequest
    {
        public const int MaxFrames = 36000;
        public const double MaximumActiveSeconds = 3600;
        public const double DeviceTimeoutSeconds = 30;
        public string Action { get; private set; }
        public string State { get; private set; }
        public string Key { get; private set; }
        public string Button { get; private set; }
        public int Frames { get; private set; }
        public int TouchId { get; private set; }
        public Vector2? Position { get; private set; }
        public JToken Target { get; private set; }

        // Execution metadata, never accepted from a raw input command.
        public bool HoldUntilRelease { get; internal set; }
        public int ScenarioWaitFrames { get; internal set; }
        internal string ScenarioControl =>
            Action == "key" ? "key:" + Key
            : Action == "mouse" ? "mouse:" + Button
            : Action == "touch" ? "touch:" + TouchId.ToString(CultureInfo.InvariantCulture)
            : null;

        public static InputSimulationRequest ParseScenario(JObject parameters)
        {
            if (parameters == null)
                throw new ArgumentException("input must be an object.");
            var request = Parse(parameters);
            string[] allowed;
            switch (request.Action)
            {
                case "key":
                    allowed = new[] { "action", "state", "key", "frames" };
                    break;
                case "mouse":
                    allowed = new[] { "action", "state", "button", "position", "frames" };
                    break;
                case "touch":
                    allowed = new[] { "action", "state", "touch_id", "position", "frames" };
                    break;
                case "gamepad":
                    allowed = new[] { "action", "control", "value", "state", "frames" };
                    break;
                case "wheel":
                    allowed = new[] { "action", "delta" };
                    break;
                case "release_all":
                    allowed = new[] { "action" };
                    break;
                default:
                    throw new ArgumentException("Scenario input action must be key, mouse, touch, gamepad, wheel or release_all.");
            }
            foreach (JProperty property in parameters.Properties())
            {
                if (Array.IndexOf(allowed, property.Name) < 0 || property.Value.Type == JTokenType.Null)
                    throw new ArgumentException("Unsupported or null scenario input field: " + property.Name);
            }
            if (request.Key != null && request.Key.Length > 128)
                throw new ArgumentException("key must contain at most 128 characters.");
            if (request.State != "press" && parameters.Property("frames") != null)
                throw new ArgumentException("frames is permitted only on press input.");
            return request;
        }

        public static InputSimulationRequest Parse(JObject parameters)
        {
            if (parameters == null)
                throw new ArgumentException("Parameters cannot be null.");
            var request = new InputSimulationRequest
            {
                Action = Text(parameters, "action", null),
                State = Text(parameters, "state", "press"),
                Key = Text(parameters, "key", null),
                Button = Text(parameters, "button", "left"),
                Frames = Integer(parameters, "frames", 1, 1, MaxFrames),
                TouchId = Integer(parameters, "touch_id", 1, 1, 10),
                Target = parameters["target"],
            };
            switch (request.Action)
            {
                case "status":
                case "player_status":
                case "pair_player":
                case "release_player":
                case "gamepad":
                case "wheel":
                case "release_all":
                case "ui_click":
                case "key":
                case "mouse":
                case "touch":
                    break;
                default:
                    throw new ArgumentException(
                        "action must be status, player_status, pair_player, release_player, ui_click, key, mouse, touch, gamepad, wheel or release_all."
                    );
            }
            if (request.State != "press" && request.State != "release" && request.State != "move")
                throw new ArgumentException("state must be press, release or move.");
            if (request.Button != "left" && request.Button != "right" && request.Button != "middle")
                throw new ArgumentException("button must be left, right or middle.");
            JToken position = parameters["position"];
            if (position != null && position.Type != JTokenType.Null)
            {
                if (!(position is JArray coordinates) || coordinates.Count != 2)
                    throw new ArgumentException("position must contain exactly two finite numbers in screen pixels.");
                request.Position = new Vector2(Coordinate(coordinates[0]), Coordinate(coordinates[1]));
            }
            if (request.Action == "key" && (string.IsNullOrWhiteSpace(request.Key) || request.State == "move"))
                throw new ArgumentException("key requires a Key enum name and state press or release.");
            if (request.Action == "mouse" && request.State == "move" && !request.Position.HasValue)
                throw new ArgumentException("mouse move requires position.");
            if (request.Action == "touch" && request.State != "release" && !request.Position.HasValue)
                throw new ArgumentException("touch press/move requires position.");
            request.ParseExtended(parameters);
            return request;
        }

        private static string Text(JObject parameters, string name, string fallback)
        {
            JToken token = parameters[name];
            if (token == null || token.Type == JTokenType.Null)
                return fallback;
            if (token.Type != JTokenType.String)
                throw new ArgumentException(name + " must be a string.");
            return token.Value<string>();
        }

        private static int Integer(JObject parameters, string name, int fallback, int minimum, int maximum)
        {
            JToken token = parameters[name];
            if (token == null || token.Type == JTokenType.Null)
                return fallback;
            if (
                token.Type != JTokenType.Integer
                || !int.TryParse(token.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
                || value < minimum
                || value > maximum
            )
                throw new ArgumentException($"{name} must be an integer from {minimum} to {maximum}.");
            return value;
        }

        private static float Coordinate(JToken token)
        {
            if (
                (token.Type != JTokenType.Integer && token.Type != JTokenType.Float)
                || !float.TryParse(token.ToString(Newtonsoft.Json.Formatting.None), NumberStyles.Float, CultureInfo.InvariantCulture, out float value)
                || float.IsNaN(value)
                || float.IsInfinity(value)
                || value < 0
                || value > 1000000
            )
                throw new ArgumentException("position coordinates must be finite numbers from 0 to 1000000.");
            return value;
        }
    }
}
