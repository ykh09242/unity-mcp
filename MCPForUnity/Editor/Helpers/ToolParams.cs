using System;
using System.Collections.Generic;
using System.Linq;
using MCPForUnity.Editor.Services.Transport;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>
    /// Unified parameter validation and extraction wrapper for MCP tools.
    /// Eliminates repetitive IsNullOrEmpty checks and provides consistent error messages.
    /// </summary>
    public class ToolParams
    {
        private readonly JObject _params;

        internal static string StatusJobIdError(JObject request)
        {
            var first = request["job_id"];
            var second = request["jobId"];
            if (first != null && second != null && !JToken.DeepEquals(first, second))
                return "Conflicting aliases for job_id.";
            var value = first ?? second;
            if (value == null)
                return null;
            return value.Type == JTokenType.String && !string.IsNullOrWhiteSpace(value.Value<string>())
                ? null
                : "job_id must be a nonblank string when supplied.";
        }

        public ToolParams(JObject @params)
        {
            _params = @params ?? throw new ArgumentNullException(nameof(@params));
        }

        /// <summary>
        /// Get required string parameter. Returns ErrorResponse if missing or empty.
        /// </summary>
        public Result<string> GetRequired(string key, string errorMessage = null)
        {
            var value = GetString(key);
            if (string.IsNullOrEmpty(value))
            {
                return Result<string>.Error(errorMessage ?? $"'{key}' parameter is required.");
            }
            return Result<string>.Success(value);
        }

        /// <summary>
        /// Get optional string parameter with default value.
        /// Supports both snake_case and camelCase automatically.
        /// </summary>
        public string Get(string key, string defaultValue = null)
        {
            return GetString(key) ?? defaultValue;
        }

        /// <summary>
        /// Get optional int parameter. Explicit invalid values throw an argument error.
        /// </summary>
        public int? GetInt(string key, int? defaultValue = null)
        {
            var token = GetToken(key);
            return ParamCoercion.CoerceIntNullable(token) ?? defaultValue;
        }

        /// <summary>
        /// Get optional bool parameter. Explicit invalid values throw an argument error.
        /// Supports both snake_case and camelCase automatically.
        /// </summary>
        public bool GetBool(string key, bool defaultValue = false)
        {
            return ParamCoercion.CoerceBool(GetToken(key), defaultValue);
        }

        /// <summary>
        /// Get optional finite float parameter. Explicit invalid values throw an argument error.
        /// </summary>
        public float? GetFloat(string key, float? defaultValue = null)
        {
            return ParamCoercion.CoerceFloatNullable(GetToken(key)) ?? defaultValue;
        }

        /// <summary>
        /// Check if parameter exists (even if null).
        /// Supports both snake_case and camelCase automatically.
        /// </summary>
        public bool Has(string key)
        {
            return GetToken(key) != null;
        }

        /// <summary>
        /// Refuse non-null inputs that the action would not apply. Returns null when none were supplied.
        /// Batch members and raw calls reach the Editor without the server adapters' checks.
        /// </summary>
        public ErrorResponse RefuseIgnored(string action, params string[] keys)
        {
            // A null alias cannot mask an ignored non-null value under the other spelling.
            bool Supplied(string spelling) => _params[spelling] is JToken token && token.Type != JTokenType.Null;
            string[] ignored = keys.Where(key => Supplied(key) || Supplied(ToSnakeCase(key)) || Supplied(ToCamelCase(key))).ToArray();
            return ignored.Length == 0 ? null : new ErrorResponse($"{action} does not apply {string.Join(", ", ignored)}.", new { ignored });
        }

        // Resolve names against the actual writer. Unsupported keys retain each action's existing policy.
        internal static ErrorResponse RejectDuplicateWrites(IEnumerable<JProperty> fields, Func<string, string> resolve)
        {
            var seen = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in fields)
            {
                string destination = resolve(field.Name);
                if (destination == null)
                    continue;
                if (seen.TryGetValue(destination, out string previous))
                    return new ErrorResponse($"Conflicting keys '{previous}' and '{field.Name}' target the same property.");
                seen.Add(destination, field.Name);
            }
            return null;
        }

        internal ErrorResponse RejectConflictingAliases(params string[] keys)
        {
            foreach (var key in keys)
            {
                string alias = ToCamelCase(key);
                if (_params[key] != null && _params[alias] != null && !JToken.DeepEquals(_params[key], _params[alias]))
                    return new ErrorResponse($"Conflicting aliases '{key}' and '{alias}'.");
            }
            return null;
        }

        internal ErrorResponse RejectConflictingValues(params string[] keys)
        {
            string first = null;
            foreach (var key in keys)
            {
                if (!Has(key))
                    continue;
                if (first != null && !JToken.DeepEquals(GetRaw(first), GetRaw(key)))
                    return new ErrorResponse($"Conflicting aliases '{first}' and '{key}'.");
                first = key;
            }
            return null;
        }

        internal static void CheckKeys(JObject values, string context, params string[] allowed)
        {
            if (values == null)
                return;
            var unknown = values.Properties().Select(p => p.Name).Except(allowed, StringComparer.Ordinal).ToArray();
            if (unknown.Length != 0)
                throw new ArgumentException($"Unknown {context} keys: {string.Join(", ", unknown)}. Supported: {string.Join(", ", allowed)}.");
        }

        internal static JToken RequireValue(JObject values, string key)
        {
            var token = values?[key];
            if (token == null || token.Type is JTokenType.Null or JTokenType.Undefined)
                throw new ArgumentException($"'{key}' is required and cannot be null.");
            return token;
        }

        internal static string Choice(JToken token, string key, string fallback, params string[] choices)
        {
            if (token == null || token.Type == JTokenType.Null)
                return fallback;
            string supplied = token.Type == JTokenType.String ? token.Value<string>().Trim() : null;
            return choices.FirstOrDefault(choice => string.Equals(choice, supplied, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Invalid '{key}'. Expected one of: {string.Join(", ", choices)}.");
        }

        /// <summary>
        /// Get raw JToken for complex types.
        /// Supports both snake_case and camelCase automatically.
        /// </summary>
        public JToken GetRaw(string key)
        {
            return GetToken(key);
        }

        /// <summary>
        /// Get optional string array parameter, handling various MCP serialization formats:
        /// plain strings, JSON arrays, stringified JSON arrays, and double-serialized arrays.
        /// Supports both snake_case and camelCase automatically.
        /// </summary>
        public string[] GetStringArray(string key) => GetStringArray(key, strict: false);

        /// <summary>Optionally rejects unsupported tokens and non-string array members after legacy normalization.</summary>
        public string[] GetStringArray(string key, bool strict)
        {
            try
            {
                return CoerceStringArray(GetToken(key), strict);
            }
            catch (ArgumentException error) when (strict)
            {
                throw new ArgumentException($"Invalid parameter '{key}': {error.Message}", key, error);
            }
        }

        /// <summary>
        /// Coerces a JToken to a string array, handling various MCP serialization formats:
        /// plain strings, JSON arrays, stringified JSON arrays, and double-serialized arrays.
        /// </summary>
        internal static string[] CoerceStringArray(JToken token) => CoerceStringArray(token, strict: false);

        internal static string[] CoerceStringArray(JToken token, bool strict)
        {
            if (token == null || token.Type == JTokenType.Null)
                return null;

            if (token.Type == JTokenType.String)
            {
                var value = token.ToString();
                if (string.IsNullOrWhiteSpace(value))
                    return null;
                // Handle stringified JSON arrays (e.g. "[\"name1\", \"name2\"]")
                var trimmed = value.Trim();
                if (trimmed.StartsWith("[") && trimmed.EndsWith("]"))
                {
                    try
                    {
                        if (TransportJson.ParseToken(trimmed) is JArray parsed)
                            return ReadStringArray(parsed, strict);
                    }
                    catch (JsonException) { /* not a valid JSON array, treat as plain string */ }
                }
                return new[] { value };
            }

            if (token.Type == JTokenType.Array)
            {
                var array = token as JArray;
                if (array == null || array.Count == 0)
                    return null;
                // Handle double-serialized arrays: MCP bridge may send ["[\"name1\"]"]
                // where the inner string is a stringified JSON array
                if (array.Count == 1 && array[0].Type == JTokenType.String)
                {
                    var inner = array[0].ToString().Trim();
                    if (inner.StartsWith("[") && inner.EndsWith("]"))
                    {
                        try
                        {
                            array = TransportJson.ParseToken(inner) as JArray ?? array;
                        }
                        catch (JsonException) { /* use original array */ }
                    }
                }
                // Handle single-level nested arrays: [[name1, name2]]
                // Multi-element outer arrays (e.g. [["a"], ["b"]]) are not unwrapped
                // as that format is not produced by known MCP clients.
                else if (array.Count == 1 && array[0].Type == JTokenType.Array)
                {
                    array = array[0] as JArray ?? array;
                }
                return ReadStringArray(array, strict);
            }

            if (strict)
                throw new ArgumentException("Expected a string or an array of strings.");
            return null;
        }

        private static string[] ReadStringArray(JArray array, bool strict)
        {
            if (strict && array.Any(item => item.Type != JTokenType.String))
                throw new ArgumentException("Every array member must be a string.");
            var values = array.Values<string>().Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
            return values.Length > 0 ? values : null;
        }

        /// <summary>
        /// Get raw JToken with snake_case/camelCase fallback.
        /// </summary>
        private JToken GetToken(string key)
        {
            // Try exact match first
            var token = _params[key];
            if (token != null)
                return token;

            // Try snake_case if camelCase was provided
            var snakeKey = ToSnakeCase(key);
            if (snakeKey != key)
            {
                token = _params[snakeKey];
                if (token != null)
                    return token;
            }

            // Try camelCase if snake_case was provided
            var camelKey = ToCamelCase(key);
            if (camelKey != key)
            {
                token = _params[camelKey];
            }

            return token;
        }

        private string GetString(string key)
        {
            // Try exact match first
            var value = _params[key]?.ToString();
            if (value != null)
                return value;

            // Try snake_case if camelCase was provided
            var snakeKey = ToSnakeCase(key);
            if (snakeKey != key)
            {
                value = _params[snakeKey]?.ToString();
                if (value != null)
                    return value;
            }

            // Try camelCase if snake_case was provided
            var camelKey = ToCamelCase(key);
            if (camelKey != key)
            {
                value = _params[camelKey]?.ToString();
            }

            return value;
        }

        private static string ToSnakeCase(string str) => StringCaseUtility.ToSnakeCase(str);

        private static string ToCamelCase(string str) => StringCaseUtility.ToCamelCase(str);
    }

    /// <summary>
    /// Result type for operations that can fail with an error message.
    /// </summary>
    public class Result<T>
    {
        public bool IsSuccess { get; }
        public T Value { get; }
        public string ErrorMessage { get; }

        private Result(bool isSuccess, T value, string errorMessage)
        {
            IsSuccess = isSuccess;
            Value = value;
            ErrorMessage = errorMessage;
        }

        public static Result<T> Success(T value) => new Result<T>(true, value, null);

        public static Result<T> Error(string errorMessage) => new Result<T>(false, default, errorMessage);

        /// <summary>
        /// Get value or return ErrorResponse.
        /// </summary>
        public object GetOrError(out T value)
        {
            if (IsSuccess)
            {
                value = Value;
                return null;
            }
            value = default;
            return new ErrorResponse(ErrorMessage);
        }
    }
}
