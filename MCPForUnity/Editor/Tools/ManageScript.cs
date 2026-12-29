using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
#if USE_ROSLYN
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
#endif

#if UNITY_EDITOR
using UnityEditor.Compilation;
#endif

namespace MCPForUnity.Editor.Tools
{
    /// <summary>
    /// Handles CRUD operations for C# scripts within the Unity project.
    /// </summary>
    /// <remarks>
    /// ROSLYN INSTALLATION GUIDE:
    /// To enable advanced syntax validation with Roslyn compiler services:
    ///
    /// 1. Install Microsoft.CodeAnalysis.CSharp NuGet package:
    ///    - Open Package Manager in Unity
    ///    - Follow the instruction on https://github.com/GlitchEnzo/NuGetForUnity
    ///
    /// 2. Open NuGet Package Manager and Install Microsoft.CodeAnalysis.CSharp:
    ///
    /// 3. Alternative: Manual DLL installation:
    ///    - Download Microsoft.CodeAnalysis.CSharp.dll and dependencies
    ///    - Place in Assets/Plugins/ folder
    ///    - Ensure .NET compatibility settings are correct
    ///
    /// 4. Define USE_ROSLYN symbol:
    ///    - Go to Player Settings > Scripting Define Symbols
    ///    - Add "USE_ROSLYN" to enable Roslyn-based validation
    ///
    /// 5. Restart Unity after installation
    ///
    /// Note: Without Roslyn, the system falls back to basic structural validation.
    /// Roslyn provides full C# compiler diagnostics with line numbers and detailed error messages.
    /// </remarks>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [McpForUnityTool("manage_script", AutoRegister = false, RequiresExplicitConsent = true)]
    public static class ManageScript
    {
        // Private, default-preserving seams; no command payload can set these.
        private static Func<bool> _explicitConsentForTests = null;
        private static Func<bool> _parentEnabledForTests = null;
        private static Action<string, bool> _preparedRefreshForTests = null;
        private static Action<string> _preparedCommitStageForTests = null;
        private static Action<string> _scriptWriteBeforeCommitForTests = null;
        private static Action<string> _createScriptImportForTests = null;
        private static Action<string, bool> _textEditRefreshForTests = null;
        private static Action _deleteScriptRefreshForTests = null;

        internal static ErrorResponse RequireExplicitConsent()
        {
            if (
                !(_explicitConsentForTests?.Invoke() ?? MCPServiceLocator.ToolConsent.GetStatus("manage_script").HasGrant)
                || !(_parentEnabledForTests?.Invoke() ?? MCPServiceLocator.ToolDiscovery.IsToolEnabled("manage_script"))
            )
                return new ErrorResponse(
                    "script_consent_required",
                    "Enable manage_script explicitly in the Unity Editor before using script or compilation-affecting asset operations."
                );
            return null;
        }

        private static readonly System.Text.UTF8Encoding StrictFileUtf8 = new System.Text.UTF8Encoding(false, true);

        /// <summary>
        /// Resolves a directory under Assets/, preventing traversal and escaping.
        /// Returns fullPathDir on disk and canonical 'Assets/...' relative path.
        /// </summary>
        private static string ScriptUri(string path)
        {
            string raw = path.Replace('\\', '/');
            string encoded = string.Join("/", raw.Split('/').Select(Uri.EscapeDataString));
            return (raw == encoded ? "mcpforunity://path/" : "mcpforunity://path-v2/") + encoded;
        }

        private static bool TryResolveUnderAssets(string relDir, out string fullPathDir, out string relPathSafe)
        {
            fullPathDir = null;
            relPathSafe = null;
            try
            {
                string rel = string.IsNullOrEmpty(relDir) ? "Scripts" : relDir;
                if (rel.Replace('\\', '/').Split('/').Any(part => part.Trim() != part))
                    return false;
                // Strip the terminal directory separator without turning a drive or UNC root into a relative path.
                if (!Path.IsPathRooted(rel))
                    rel = rel.TrimEnd('/', '\\');
                if (Path.IsPathRooted(rel))
                {
                    string assetsRoot = Path.GetFullPath(Application.dataPath).TrimEnd('/', '\\');
                    string contained = SafePathUtility.ResolveWithinRoot(assetsRoot, rel);
                    rel = "Assets" + contained.Substring(assetsRoot.Length).Replace('\\', '/');
                }
                relPathSafe = AssetPathUtility.GetContainedAssetPath(rel.TrimEnd('/', '\\'));
                fullPathDir = AssetPathUtility.GetFullAssetPath(relPathSafe);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Main handler for script management actions.
        /// </summary>
        public static object HandleCommand(JObject @params)
        {
            // Handle null parameters
            if (@params == null)
            {
                return new ErrorResponse("invalid_params", "Parameters cannot be null.");
            }

            var consentError = RequireExplicitConsent();
            if (consentError != null)
            {
                string requestedAction = @params["action"]?.Type == JTokenType.String ? @params.Value<string>("action") : null;
                if (
                    string.Equals(requestedAction, "preview_script_buffer", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(requestedAction, "apply_prepared_script", StringComparison.OrdinalIgnoreCase)
                )
                    return OrderedRefusal("script_consent_required", "Enable manage_script and its explicit consent before ordered editing.");
                return consentError;
            }

            var p = new ToolParams(@params);

            // Extract and validate required parameters
            var actionResult = p.GetRequired("action");
            if (!actionResult.IsSuccess)
            {
                return new ErrorResponse(actionResult.ErrorMessage);
            }
            string action = actionResult.Value.ToLowerInvariant();

            if (action == "prepare_change_set" || action == "apply_change_set" || action == "get_change_set" || action == "recover_change_set")
                return ScriptChangeSet.HandleCommand(@params);

            if (
                @params["name"] is JToken nameToken && nameToken.Type != JTokenType.String
                || @params["path"] is JToken pathToken && pathToken.Type != JTokenType.String && pathToken.Type != JTokenType.Null
            )
                return new ErrorResponse("Script name and path must be strings.");
            var nameResult = p.GetRequired("name");
            if (!nameResult.IsSuccess)
            {
                return new ErrorResponse(nameResult.ErrorMessage);
            }
            string name = nameResult.Value;

            // Optional parameters
            string path = p.Get("path");
            if (
                path != null
                && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetFileName(path.Replace('\\', '/')), name + ".cs", StringComparison.OrdinalIgnoreCase)
                && TryResolveUnderAssets(path, out string candidate, out _)
                && !Directory.Exists(candidate)
            )
            {
                // Legacy callers can supply the full matching filename. A real directory owns its children.
                string directory = Path.GetDirectoryName(path);
                path = string.IsNullOrEmpty(directory) ? "Assets" : directory.Replace('\\', '/');
            }
            string contents = null;

            // Check if we have base64 encoded contents
            bool contentsEncoded = p.GetBool("contentsEncoded", false);
            if (contentsEncoded)
            {
                try
                {
                    var encodedContents = p.GetRaw("encodedContents");
                    if (encodedContents == null || encodedContents.Type != JTokenType.String)
                        return new ErrorResponse("invalid_contents", "contentsEncoded requires a string encodedContents payload.");
                    contents = DecodeBase64(encodedContents.Value<string>());
                }
                catch (Exception e)
                {
                    return new ErrorResponse($"Failed to decode script contents: {e.Message}");
                }
            }
            else
            {
                contents = p.Get("contents");
            }

            string scriptType = null;
            string validationLevel = null;
            try
            {
                if (action == "create")
                    scriptType = ToolParams.Choice(
                        p.GetRaw("scriptType"),
                        "script_type",
                        null,
                        "Plain",
                        "C#",
                        "MonoBehaviour",
                        "ScriptableObject",
                        "Editor",
                        "EditorWindow"
                    );
                if (action == "validate")
                    validationLevel = ToolParams.Choice(p.GetRaw("level"), "level", "standard", "basic", "standard", "strict", "comprehensive");
            }
            catch (ArgumentException error)
            {
                return new ErrorResponse(error.Message);
            }
            string namespaceName = p.Get("namespace"); // For organizing code
            // Basic name validation (alphanumeric, underscores, cannot start with number)
            if (!Regex.IsMatch(name, @"^[a-zA-Z_][a-zA-Z0-9_]*$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2)))
            {
                return new ErrorResponse($"Invalid script name: '{name}'. Use only letters, numbers, underscores, and don't start with a number.");
            }

            // Resolve and harden target directory under Assets/
            if (!TryResolveUnderAssets(path, out string fullPathDir, out string relPathSafeDir))
            {
                return new ErrorResponse($"Invalid path. Target directory must be within 'Assets/'. Provided: '{(path ?? "(null)")}'");
            }

            // Construct file paths
            string scriptFileName = $"{name}.cs";
            string relativePath = AssetPathUtility.NormalizeSeparators(Path.Combine(relPathSafeDir, scriptFileName));
            string fullPath;
            try
            {
                fullPath = AssetPathUtility.GetFullAssetPath(relativePath);
            }
            catch (Exception)
            {
                return new ErrorResponse("Unsafe script path: linked or unreadable paths are not permitted.");
            }

            // Route to specific action handlers
            switch (action)
            {
                case "preview_script_buffer":
                    return PreviewScriptBuffer(fullPath, relativePath, name, @params);
                case "apply_prepared_script":
                    return ApplyPreparedScript(fullPath, relativePath, @params);
                case "create":
                    return CreateScript(fullPath, relativePath, name, contents, scriptType, namespaceName);
                case "read":
                    McpLog.Warn("manage_script.read is deprecated; prefer resources/read. Serving read for backward compatibility.");
                    return ReadScript(fullPath, relativePath, @params);
                case "update":
                    McpLog.Warn("manage_script.update is deprecated; prefer apply_text_edits. Serving update for backward compatibility.");
                    return UpdateScript(fullPath, relativePath, name, contents);
                case "delete":
                    return DeleteScript(fullPath, relativePath);
                case "apply_text_edits":
                case "preview_text_edits":
                {
                    var textEdits = p.GetRaw("edits") as JArray;
                    string precondition = p.Get("precondition_sha256");
                    var optionsError = ValidateScriptOptions(p.GetRaw("options"), out var optionsObj);
                    if (optionsError != null)
                        return optionsError;
                    string refreshOpt = optionsObj?["refresh"]?.ToString()?.ToLowerInvariant();
                    string validateOpt = optionsObj?["validate"]?.ToString()?.ToLowerInvariant();
                    bool preview = action == "preview_text_edits" || optionsObj?.ReadScalar<bool?>("preview") == true;
                    return ApplyTextEdits(fullPath, relativePath, name, textEdits, precondition, refreshOpt, validateOpt, preview);
                }
                case "validate":
                {
                    string level = validationLevel;
                    var chosen = level switch
                    {
                        "basic" => ValidationLevel.Basic,
                        "standard" => ValidationLevel.Standard,
                        "strict" => ValidationLevel.Strict,
                        "comprehensive" => ValidationLevel.Comprehensive,
                        _ => ValidationLevel.Standard,
                    };
                    string fileText;
                    try
                    {
                        fileText = ReadScriptContents(fullPath);
                    }
                    catch (Exception ex)
                    {
                        return new ErrorResponse($"Failed to read script: {ex.Message}");
                    }

                    var context = CreateValidationContext(relativePath, chosen, fileText);
                    bool ok = ValidateScriptSyntax(fileText, chosen, out string[] diagsRaw, context);
                    var diags = (diagsRaw ?? Array.Empty<string>()).Select(s => ValidationDiagnostic(s, context)).ToArray();

                    var result = new { diagnostics = diags, validation = ValidationMetadata(level, chosen, context) };
                    return ok ? new SuccessResponse("Validation completed.", result) : new ErrorResponse("Validation failed.", result);
                }
                case "edit":
                case "preview_edit":
                {
                    McpLog.Warn("manage_script.edit is deprecated; prefer apply_text_edits. Serving structured edit for backward compatibility.");
                    var structEdits = @params["edits"] as JArray;
                    var optionsError = ValidateScriptOptions(p.GetRaw("options"), out var options);
                    if (optionsError != null)
                        return optionsError;
                    if (@params["precondition_sha256"] != null)
                    {
                        if (@params["precondition_sha256"].Type != JTokenType.String)
                            return new ErrorResponse("invalid_precondition", "precondition_sha256 must be a SHA256 string.");
                        options = options == null ? new JObject() : (JObject)options.DeepClone();
                        options["precondition_sha256"] = @params["precondition_sha256"].DeepClone();
                    }
                    return EditScript(fullPath, relativePath, name, structEdits, options, action == "preview_edit", defaultNamespace: namespaceName);
                }
                // Internal mixed-edit preflight: inspect input without reading or matching the file.
                case "validate_edit":
                    var editError = ValidateStructuredEdits(@params["edits"] as JArray, relativePath);
                    return (object)editError ?? new SuccessResponse("Structured edit input is valid.");
                case "get_sha":
                {
                    try
                    {
                        if (!File.Exists(fullPath))
                            return new ErrorResponse($"Script not found at '{relativePath}'.");

                        string text = ReadScriptContentsWithDigest(fullPath, out string rawDigest);
                        string sha = ComputeSha256(text);
                        var fi = new FileInfo(fullPath);
                        long lengthBytes;
                        try
                        {
                            lengthBytes = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetByteCount(text);
                        }
                        catch
                        {
                            lengthBytes = fi.Exists ? fi.Length : 0;
                        }
                        var data = new
                        {
                            uri = ScriptUri(relativePath),
                            path = relativePath,
                            sha256 = sha,
                            bytes_sha256 = rawDigest,
                            lengthBytes,
                            lastModifiedUtc = fi.Exists ? fi.LastWriteTimeUtc.ToString("o") : string.Empty,
                        };
                        return new SuccessResponse($"SHA computed for '{relativePath}'.", data);
                    }
                    catch (Exception ex)
                    {
                        return new ErrorResponse($"Failed to compute SHA: {ex.Message}");
                    }
                }
                default:
                    return new ErrorResponse(
                        $"Unknown action: '{action}'. Valid actions are: create, delete, apply_text_edits, validate, read (deprecated), update (deprecated), edit (deprecated)."
                    );
            }
        }

        private static ErrorResponse ValidateScriptOptions(JToken token, out JObject options)
        {
            options = token as JObject;
            if (token == null || token.Type == JTokenType.Null)
                return null;
            if (options == null)
                return new ErrorResponse("invalid_options", "Script options must be an object or null.");
            foreach (string selector in new[] { "refresh", "validate", "applyMode", "apply_mode" })
            {
                var value = options[selector];
                if (value != null && value.Type != JTokenType.Null && value.Type != JTokenType.String)
                    return new ErrorResponse("invalid_options", $"Script option '{selector}' must be a string or null.");
            }
            if (options["applyMode"] != null && options["apply_mode"] != null && !JToken.DeepEquals(options["applyMode"], options["apply_mode"]))
                return new ErrorResponse("invalid_options", "Conflicting applyMode and apply_mode values.");
            try
            {
                _ = options.ReadScalar<bool?>("preview");
            }
            catch (ArgumentException ex)
            {
                return new ErrorResponse("invalid_options", ex.Message);
            }
            return null;
        }

        /// <summary>
        /// Decode base64 string to normal text
        /// </summary>
        private static string DecodeBase64(string encoded)
        {
            byte[] data = Convert.FromBase64String(encoded);
            return StrictFileUtf8.GetString(data);
        }

        /// <summary>
        /// Encode text to base64 string
        /// </summary>
        private static string EncodeBase64(string text)
        {
            byte[] data = StrictFileUtf8.GetBytes(text);
            return Convert.ToBase64String(data);
        }

        private static object CreateScript(string fullPath, string relativePath, string name, string contents, string scriptType, string namespaceName)
        {
            // Check if script already exists
            if (File.Exists(fullPath))
            {
                return new ErrorResponse($"Script already exists at '{relativePath}'. Use 'update' action to modify.");
            }

            // Generate default content if none provided
            if (string.IsNullOrEmpty(contents))
            {
                contents = GenerateDefaultScriptContent(name, scriptType, namespaceName);
            }

            try
            {
                _ = StrictFileUtf8.GetByteCount(contents);
            }
            catch (System.Text.EncoderFallbackException ex)
            {
                return new ErrorResponse("invalid_contents", $"Script contents must contain valid Unicode: {ex.Message}");
            }

            // Validate syntax with detailed error reporting using GUI setting
            ValidationLevel validationLevel = GetValidationLevelFromGUI();
            bool isValid = ValidateScriptSyntax(contents, validationLevel, out string[] validationErrors, ConditionalContext(relativePath, contents));
            if (!isValid)
            {
                return new ErrorResponse("validation_failed", new { status = "validation_failed", diagnostics = validationErrors ?? Array.Empty<string>() });
            }
            else if (validationErrors != null && validationErrors.Length > 0)
            {
                // Log warnings but don't block creation
                McpLog.Warn($"Script validation warnings for {name}:\n" + string.Join("\n", validationErrors));
            }

            bool sourceSaved = false;
            bool refreshAttempted = false;
            try
            {
                using var folders = new AssetFolderScope();
                folders.EnsureParentDirectory(relativePath);
                fullPath = AssetPathUtility.GetFullAssetPath(relativePath);
                WriteScriptFile(fullPath, contents, overwrite: false);
                sourceSaved = true;
                folders.Complete();

                var uri = ScriptUri(relativePath);
                var ok = new SuccessResponse(
                    $"Script '{name}.cs' created successfully at '{relativePath}'.",
                    new
                    {
                        uri,
                        path = relativePath,
                        source_saved = true,
                        sha256 = ComputeSha256(contents),
                        bytes_sha256 = ComputeSha256(contents),
                        scheduledRefresh = false,
                    }
                );

                refreshAttempted = true;
                if (_createScriptImportForTests != null)
                    _createScriptImportForTests(relativePath);
                else
                    ManageScriptRefreshHelpers.ImportAndRequestCompile(relativePath);
                return ok;
            }
            catch (Exception e)
            {
                if (sourceSaved)
                    return new SuccessResponse(
                        "Script source created. The import/compile follow-up needs attention.",
                        new
                        {
                            path = relativePath,
                            uri = ScriptUri(relativePath),
                            source_saved = true,
                            sha256 = ComputeSha256(contents),
                            bytes_sha256 = ComputeSha256(contents),
                            failed_stage = refreshAttempted ? "import_and_compile" : "post_publication",
                            refresh_attempted = refreshAttempted,
                            refresh_status = refreshAttempted ? "failed" : "not_requested",
                            refresh_confirmation = refreshAttempted ? "unknown" : "not_requested",
                            refresh_error = e.Message.Substring(0, Math.Min(512, e.Message.Length)),
                            recovery = "Inspect the saved source and Editor import/compile state. Do not replay creation; request refresh separately if needed.",
                        }
                    );
                return new ErrorResponse($"Failed to create script '{relativePath}': {e.Message}");
            }
        }

        private static void RequireWritableText(string contents, bool bom = false)
        {
            if (!bom && contents?.Length > 0 && contents[0] == '\uFEFF')
                throw new ArgumentException("A leading U+FEFF would be consumed as the UTF-8 signature on the next read.");
            if (contents?.IndexOf('\0') >= 0)
                throw new ArgumentException("Script buffers must be NUL-free UTF-8.");
        }

        private static void WriteScriptFile(string fullPath, string contents, bool overwrite, string expectedDigest = null)
        {
            RequireWritableText(contents);
            byte[] bytes = StrictFileUtf8.GetBytes(contents ?? string.Empty);
            if (overwrite)
            {
                if (expectedDigest == null)
                    throw new ArgumentException("Script replacement requires the prepared source digest.", nameof(expectedDigest));
                AtomicAssetFile.Replace(fullPath, bytes, expectedDigest, () => _scriptWriteBeforeCommitForTests?.Invoke(fullPath));
            }
            else
            {
                if (Directory.Exists(fullPath))
                    throw new IOException("Destination is a directory; creation did not replace it.");
                AtomicAssetFile.Create(fullPath, bytes);
            }
        }

        private static object ReadScript(string fullPath, string relativePath, JObject parameters)
        {
            if (!File.Exists(fullPath))
            {
                return new ErrorResponse($"Script not found at '{relativePath}'.");
            }

            try
            {
                foreach (string key in new[] { "start_line", "line_count" })
                {
                    var token = parameters[key];
                    if (token != null && (token.Type != JTokenType.Integer || (long)token < 1 || (long)token > int.MaxValue))
                        return new ErrorResponse("invalid_params", $"{key} must be a positive integer.");
                }
                bool windowApplied = parameters["start_line"] != null || parameters["line_count"] != null;
                int startLine = (int?)parameters["start_line"] ?? 1;
                int? lineCount = (int?)parameters["line_count"];
                var uri = ScriptUri(relativePath);
                var message = $"Script '{Path.GetFileName(relativePath)}' read successfully.";
                // Leave room for fixed keys, digests and the transport wrapper as well as dynamic metadata.
                int limit = LargeResultWriter.MaxResultBytes - 1024 - EscapedScriptBytes(uri) - EscapedScriptBytes(relativePath) - EscapedScriptBytes(message);
                var (contents, sha256, rawDigest) = ReadScriptWindow(fullPath, startLine, lineCount, limit);
                bool isLarge = contents.Length > 10000;
                var responseData = new
                {
                    uri,
                    path = relativePath,
                    sha256,
                    bytes_sha256 = rawDigest,
                    lineWindowApplied = windowApplied,
                    contents = contents,
                    // For large files, also include base64-encoded version
                    encodedContents = isLarge ? EncodeBase64(contents) : null,
                    contentsEncoded = isLarge,
                };

                return new SuccessResponse(message, responseData);
            }
            catch (ResponseLimitException)
            {
                return new ErrorResponse(
                    "script_read_limit",
                    new { limit_bytes = LargeResultWriter.MaxResultBytes, message = "Use start_line and line_count to request a smaller source window." }
                );
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Failed to read script '{relativePath}': {e.Message}");
            }
        }

        private static int EscapedScriptBytes(string text) => StrictFileUtf8.GetByteCount(JsonConvert.ToString(text)) - 2;

        private static (string Contents, string Sha256, string RawSha256) ReadScriptWindow(string path, int startLine, int? lineCount, int limit)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var rawSha = SHA256.Create();
            using var textSha = SHA256.Create();
            var bytes = new byte[16384];
            int read = 0;
            while (read < 4)
            {
                int more = stream.Read(bytes, read, bytes.Length - read);
                if (more == 0)
                    break;
                read += more;
            }
            var (sourceEncoding, offset) = ScriptEncoding(bytes, read);
            var decoder = sourceEncoding.GetDecoder();
            var chars = new char[sourceEncoding.GetMaxCharCount(bytes.Length)];
            var utf8 = new byte[StrictFileUtf8.GetMaxByteCount(chars.Length)];
            var encoder = StrictFileUtf8.GetEncoder();
            var text = new StringBuilder();
            long line = 1;
            long endLine = lineCount.HasValue ? (long)startLine + lineCount.Value : long.MaxValue;
            long escapedBytes = 0;
            long contentBytes = 0;
            bool previousCr = false;
            while (true)
            {
                rawSha.TransformBlock(bytes, 0, read, null, 0);
                bool end = read == 0;
                int count = decoder.GetChars(bytes, offset, read - offset, chars, 0, end);
                int encoded = encoder.GetBytes(chars, 0, count, utf8, 0, end);
                textSha.TransformBlock(utf8, 0, encoded, null, 0);
                int first = -1;
                int last = -1;
                // Count CR, LF and CRLF like the edit coordinates, including CRLF across read boundaries.
                for (int i = 0; i < count && (line < endLine || previousCr && line == endLine); i++)
                {
                    char value = chars[i];
                    bool crlf = previousCr && value == '\n';
                    long sourceLine = crlf ? line - 1 : line;
                    if (sourceLine >= startLine && sourceLine < endLine)
                    {
                        if (first < 0)
                            first = i;
                        last = i;
                    }
                    if (!crlf && (value is '\n' or '\r'))
                        line++;
                    previousCr = value == '\r';
                }
                if (first >= 0)
                {
                    string selected = new string(chars, first, last - first + 1);
                    escapedBytes += EscapedScriptBytes(selected);
                    contentBytes += StrictFileUtf8.GetByteCount(selected);
                    long encodedBytes = text.Length + selected.Length > 10000 ? (contentBytes + 2) / 3 * 4 : 0;
                    if (escapedBytes + encodedBytes > limit)
                        throw new ResponseLimitException();
                    text.Append(selected);
                }
                if (end)
                    break;
                read = stream.Read(bytes, 0, bytes.Length);
                offset = 0;
            }
            byte[] empty = Array.Empty<byte>();
            textSha.TransformFinalBlock(empty, 0, 0);
            rawSha.TransformFinalBlock(empty, 0, 0);
            return (text.ToString(), ScriptDigestHex(textSha.Hash), ScriptDigestHex(rawSha.Hash));
        }

        private static string ReadScriptContents(string fullPath)
        {
            return ReadScriptContentsWithDigest(fullPath, out _);
        }

        private static string ReadScriptContentsWithDigest(string fullPath, out string rawDigest, bool requireUtf8 = false)
        {
            byte[] bytes = File.ReadAllBytes(fullPath);
            rawDigest = AtomicAssetFile.Digest(bytes);
            var (encoding, offset) = ScriptEncoding(bytes, bytes.Length);
            // Edits write UTF-8; refuse instead of silently converting a UTF-16/32 file.
            if (requireUtf8 && !ReferenceEquals(encoding, StrictFileUtf8))
                throw new NotSupportedException("UTF-16/32 sources are not rewritten by script edits; convert the file to UTF-8 first.");
            string text = encoding.GetString(bytes, offset, bytes.Length - offset);
            if (requireUtf8 && text.IndexOf('\0') >= 0)
                throw new NotSupportedException("Scripts containing NUL characters cannot be rewritten as UTF-8.");
            return text;
        }

        private static string ScriptDigestHex(byte[] hash) => BitConverter.ToString(hash).Replace("-", string.Empty).ToLowerInvariant();

        private static (Encoding Encoding, int Offset) ScriptEncoding(byte[] bytes, int read)
        {
            // Keep ReadAllText's Unicode BOM detection while rejecting malformed bytes.
            // UTF32 LE precedes UTF16 LE because their BOM prefixes overlap.
            if (read >= 4 && bytes[0] == 0xff && bytes[1] == 0xfe && bytes[2] == 0 && bytes[3] == 0)
                return (new UTF32Encoding(false, false, true), 4);
            if (read >= 4 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0xfe && bytes[3] == 0xff)
                return (new UTF32Encoding(true, false, true), 4);
            if (read >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf)
                return (StrictFileUtf8, 3);
            if (read >= 2 && bytes[0] == 0xff && bytes[1] == 0xfe)
                return (new UnicodeEncoding(false, false, true), 2);
            if (read >= 2 && bytes[0] == 0xfe && bytes[1] == 0xff)
                return (new UnicodeEncoding(true, false, true), 2);
            return (StrictFileUtf8, 0);
        }

        private static object UpdateScript(string fullPath, string relativePath, string name, string contents)
        {
            if (!File.Exists(fullPath))
            {
                return new ErrorResponse($"Script not found at '{relativePath}'. Use 'create' action to add a new script.");
            }
            if (string.IsNullOrEmpty(contents))
            {
                return new ErrorResponse("Content is required for the 'update' action.");
            }

            string originalDigest;
            try
            {
                _ = ReadScriptContentsWithDigest(fullPath, out originalDigest, requireUtf8: true);
            }
            catch (Exception ex)
            {
                return new ErrorResponse($"Failed to read script: {ex.Message}");
            }

            // Validate syntax with detailed error reporting using GUI setting
            ValidationLevel validationLevel = GetValidationLevelFromGUI();
            bool isValid = ValidateScriptSyntax(contents, validationLevel, out string[] validationErrors, ConditionalContext(relativePath, contents));
            if (!isValid)
            {
                return new ErrorResponse("validation_failed", new { status = "validation_failed", diagnostics = validationErrors ?? Array.Empty<string>() });
            }
            else if (validationErrors != null && validationErrors.Length > 0)
            {
                // Log warnings but don't block update
                McpLog.Warn($"Script validation warnings for {name}:\n" + string.Join("\n", validationErrors));
            }

            try
            {
                WriteScriptFile(fullPath, contents, overwrite: true, expectedDigest: originalDigest);

                // Prepare success response BEFORE any operation that can trigger a domain reload
                var uri = ScriptUri(relativePath);
                var ok = new SuccessResponse(
                    $"Script '{name}.cs' updated successfully at '{relativePath}'.",
                    new
                    {
                        uri,
                        path = relativePath,
                        source_saved = true,
                        sha256 = ComputeSha256(contents),
                        bytes_sha256 = ComputeSha256(contents),
                        scheduledRefresh = true,
                    }
                );

                // Schedule a debounced import/compile on next editor tick to avoid stalling the reply
                try
                {
                    ManageScriptRefreshHelpers.ScheduleScriptRefresh(relativePath);
                }
                catch (Exception ex)
                {
                    return SavedScriptRefreshFailure(relativePath, ComputeSha256(contents), null, false, ex);
                }

                return ok;
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Failed to update script '{relativePath}': {e.Message}");
            }
        }

        /// <summary>
        /// Apply simple text edits specified by line/column ranges. Applies transactionally and validates result.
        /// </summary>
        private const int MaxEditPayloadBytes = 2048 * 1024;
        private const int MaxPreviewTextBytes = 8 * 1024 * 1024;

        private static object ApplyTextEdits(
            string fullPath,
            string relativePath,
            string name,
            JArray edits,
            string preconditionSha256,
            string refreshModeFromCaller = null,
            string validateMode = null,
            bool preview = false,
            string sourceBuffer = null,
            bool computeOnly = false
        ) =>
            ApplyTextEditsCore(
                fullPath,
                relativePath,
                name,
                edits,
                preconditionSha256,
                refreshModeFromCaller,
                validateMode,
                preview,
                sourceBuffer,
                computeOnly,
                null
            );

        private static object ApplyTextEditsCore(
            string fullPath,
            string relativePath,
            string name,
            JArray edits,
            string preconditionSha256,
            string refreshModeFromCaller,
            string validateMode,
            bool preview,
            string sourceBuffer,
            bool computeOnly,
            TextPositions positions
        )
        {
            if (!File.Exists(fullPath))
                return new ErrorResponse($"Script not found at '{relativePath}'.");
            try
            {
                fullPath = AssetPathUtility.GetFullAssetPath(relativePath);
            }
            catch (Exception)
            {
                return new ErrorResponse("Unsafe script path: linked or unreadable paths are not permitted.");
            }
            if (edits == null || edits.Count == 0)
                return new ErrorResponse("No edits provided.");

            string original;
            string originalDigest = null;
            try
            {
                original = computeOnly ? sourceBuffer : ReadScriptContentsWithDigest(fullPath, out originalDigest, requireUtf8: true);
            }
            catch (Exception ex)
            {
                return new ErrorResponse($"Failed to read script: {ex.Message}");
            }

            // Require precondition to avoid drift on large files
            string currentSha = ComputeSha256(original);
            if (string.IsNullOrEmpty(preconditionSha256))
                return new ErrorResponse("precondition_required", new { status = "precondition_required", current_sha256 = currentSha });
            if (!preconditionSha256.Equals(currentSha, StringComparison.OrdinalIgnoreCase))
                return new ErrorResponse(
                    "stale_file",
                    new
                    {
                        status = "stale_file",
                        expected_sha256 = preconditionSha256,
                        current_sha256 = currentSha,
                    }
                );

            // Convert edits to absolute index ranges
            var spans = new List<(int start, int end, string text)>();
            positions ??= new TextPositions(original);
            long totalBytes = 0;
            foreach (var e in edits)
            {
                try
                {
                    if (
                        !(e is JObject edit)
                        || new[] { "startLine", "startCol", "endLine", "endCol", "newText" }.Any(field =>
                            edit[field] == null || edit[field].Type == JTokenType.Null
                        )
                        || edit["newText"].Type != JTokenType.String
                    )
                        return new ErrorResponse("Invalid edit payload: requires startLine/startCol/endLine/endCol and a string newText (empty for deletion).");

                    if (
                        edit.Property("range") != null
                        || HasConflictingOperation(edit, true)
                        || new[] { "text", "insert", "content", "new_content", "newMethod", "new_method" }.Any(field =>
                            edit.Property(field) != null && !JToken.DeepEquals(edit[field], edit["newText"])
                        )
                        || edit["replacement"]?.Type == JTokenType.Null
                    )
                        return new ErrorResponse("invalid_edit", "Conflicting edit operation, coordinates or replacement text.");
                    int sl = e.ReadScalar<int>("startLine");
                    int sc = e.ReadScalar<int>("startCol");
                    int el = e.ReadScalar<int>("endLine");
                    int ec = e.ReadScalar<int>("endCol");
                    if (el < sl || (el == sl && ec < sc))
                        return new ErrorResponse("apply_text_edits: end precedes start");
                    sl = Math.Max(1, sl);
                    sc = Math.Max(1, sc);
                    el = Math.Max(1, el);
                    ec = Math.Max(1, ec);
                    string newText = e.Value<string>("newText") ?? string.Empty;

                    if (!positions.TryGet(sl, sc, out int sidx))
                        return new ErrorResponse($"apply_text_edits: start out of range (line {sl}, col {sc})");
                    if (!positions.TryGet(el, ec, out int eidx))
                        return new ErrorResponse($"apply_text_edits: end out of range (line {el}, col {ec})");
                    if (eidx < sidx)
                        return new ErrorResponse($"apply_text_edits: end (line {el}, col {ec}) precedes start (line {sl}, col {sc})");

                    spans.Add((sidx, eidx, newText));
                    checked
                    {
                        totalBytes += StrictFileUtf8.GetByteCount(newText);
                    }
                }
                catch (Exception ex)
                {
                    return new ErrorResponse($"Invalid edit payload: {ex.Message}");
                }
            }

            // Header guard: refuse edits that touch before the first 'using ' directive (after optional BOM) to prevent file corruption
            int headerBoundary = (original.Length > 0 && original[0] == '\uFEFF') ? 1 : 0; // skip BOM once if present
            // Find first top-level using (supports alias, static, and dotted namespaces)
            var mUsing = System.Text.RegularExpressions.Regex.Match(
                original,
                CrLineAnchors(@"(?m)^\s*using\s+(?:static\s+)?(?:[A-Za-z_]\w*\s*=\s*)?[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*\s*;"),
                System.Text.RegularExpressions.RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(2)
            );
            if (mUsing.Success)
            {
                headerBoundary = Math.Min(Math.Max(headerBoundary, mUsing.Index), original.Length);
            }
            foreach (var sp in spans)
            {
                if (sp.start < headerBoundary)
                {
                    return new ErrorResponse(
                        "using_guard",
                        new
                        {
                            status = "using_guard",
                            hint = "Refusing to edit before the first 'using'. Use anchor_insert near a method or a structured edit.",
                        }
                    );
                }
            }

            if (totalBytes > MaxEditPayloadBytes)
            {
                return new ErrorResponse(
                    "too_large",
                    new
                    {
                        status = "too_large",
                        limitBytes = MaxEditPayloadBytes,
                        hint = "split into smaller edits",
                    }
                );
            }

            // Validate descending ranges, then reverse once so inserts precede a
            // replacement at the same position and read in request order.
            spans = spans
                .Select((span, index) => (span, index))
                .OrderByDescending(item => item.span.start)
                .ThenByDescending(item => item.span.end > item.span.start)
                .ThenByDescending(item => item.index)
                .Select(item => item.span)
                .ToList();
            for (int i = 1; i < spans.Count; i++)
            {
                if (spans[i].end > spans[i - 1].start)
                {
                    var conflict = new[]
                    {
                        new
                        {
                            startA = spans[i].start,
                            endA = spans[i].end,
                            startB = spans[i - 1].start,
                            endB = spans[i - 1].end,
                        },
                    };
                    return new ErrorResponse(
                        "overlap",
                        new
                        {
                            status = "overlap",
                            conflicts = conflict,
                            hint = "Sort ranges descending by start and compute from the same snapshot.",
                        }
                    );
                }
            }

            spans.Reverse();
            string working = AssembleEdits(original, spans.Select(s => (s.start, s.end - s.start, s.text)));
            bool syntaxOnly = string.Equals(validateMode, "syntax", StringComparison.OrdinalIgnoreCase);
            if (computeOnly)
                return new SuccessResponse("Computed literal buffer without validation or writing.", new { new_contents = working });

            // No-op guard: if resulting text is identical, avoid writes and return explicit no-op
            if (string.Equals(working, original, StringComparison.Ordinal))
            {
                if (preview)
                    return ScriptPreviewResponse(fullPath, relativePath, original, working, 0);
                string noChangeSha = ComputeSha256(original);
                return new SuccessResponse(
                    $"No-op: contents unchanged for '{relativePath}'.",
                    new
                    {
                        uri = ScriptUri(relativePath),
                        path = relativePath,
                        editsApplied = 0,
                        no_op = true,
                        sha256 = noChangeSha,
                        evidence = new { reason = "identical_content" },
                    }
                );
            }

            // Always check final structural balance
            var textContext = ConditionalContext(relativePath, working);
            if (!CheckBalancedDelimiters(ActiveStructuralSource(working, textContext), out int line, out char expected))
            {
                int startLine = Math.Max(1, line - 5);
                int endLine = line + 5;
                string hint =
                    $"unbalanced_braces at line {line}. Call resources/read for lines {startLine}-{endLine} and resend a smaller apply_text_edits that restores balance.";
                return new ErrorResponse(
                    hint,
                    new
                    {
                        status = "unbalanced_braces",
                        line,
                        expected = expected.ToString(),
                        evidenceWindow = new { startLine, endLine },
                    }
                );
            }

#if USE_ROSLYN
            if (!syntaxOnly)
            {
                var tree = CSharpSyntaxTree.ParseText(working, textContext?.ParseOptions);
                var diagnostics = tree.GetDiagnostics()
                    .Where(d => d.Severity == DiagnosticSeverity.Error)
                    .Take(3)
                    .Select(d => new
                    {
                        line = d.Location.GetLineSpan().StartLinePosition.Line + 1,
                        col = d.Location.GetLineSpan().StartLinePosition.Character + 1,
                        code = d.Id,
                        message = d.GetMessage(),
                    })
                    .ToArray();
                if (diagnostics.Length > 0)
                {
                    int firstLine = diagnostics[0].line;
                    int startLineRos = Math.Max(1, firstLine - 5);
                    int endLineRos = firstLine + 5;
                    return new ErrorResponse(
                        "syntax_error",
                        new
                        {
                            status = "syntax_error",
                            diagnostics,
                            evidenceWindow = new { startLine = startLineRos, endLine = endLineRos },
                        }
                    );
                }
            }
#endif

            string newSha = ComputeSha256(working);

            // Atomic write and schedule refresh
            if (preview)
                return ScriptPreviewResponse(fullPath, relativePath, original, working, spans.Count);
            bool sourceSaved = false;
            bool immediate =
                string.Equals(refreshModeFromCaller, "immediate", StringComparison.OrdinalIgnoreCase)
                || string.Equals(refreshModeFromCaller, "sync", StringComparison.OrdinalIgnoreCase);
            try
            {
                WriteScriptFile(fullPath, working, overwrite: true, expectedDigest: originalDigest);
                sourceSaved = true;
                if (_textEditRefreshForTests != null)
                    _textEditRefreshForTests(relativePath, immediate);
                else if (immediate)
                    ManageScriptRefreshHelpers.ImportAndRequestCompile(relativePath);
                else
                    ManageScriptRefreshHelpers.ScheduleScriptRefresh(relativePath);

                return new SuccessResponse(
                    $"Applied {spans.Count} text edit(s) to '{relativePath}'.",
                    new
                    {
                        uri = ScriptUri(relativePath),
                        path = relativePath,
                        editsApplied = spans.Count,
                        source_saved = true,
                        sha256 = newSha,
                        bytes_sha256 = newSha,
                        scheduledRefresh = !immediate,
                        refresh_status = immediate ? "requested" : "scheduled",
                    }
                );
            }
            catch (Exception ex)
            {
                if (sourceSaved)
                    return new SuccessResponse(
                        "Text edits saved. The refresh follow-up needs attention.",
                        new
                        {
                            uri = ScriptUri(relativePath),
                            path = relativePath,
                            source_saved = true,
                            applied = true,
                            editsApplied = spans.Count,
                            sha256 = newSha,
                            bytes_sha256 = newSha,
                            failed_stage = immediate ? "import_and_compile" : "schedule_refresh",
                            scheduledRefresh = (bool?)null,
                            refresh_attempted = true,
                            refresh_status = "failed",
                            refresh_confirmation = "unknown",
                            refresh_error = ex.Message.Substring(0, Math.Min(512, ex.Message.Length)),
                            recovery = "Inspect the saved source and Editor import/compile state. Do not replay edits; request refresh separately with refresh_unity if needed.",
                        }
                    );
                return new ErrorResponse($"Failed to write edits: {ex.Message}");
            }
        }

        private static object ScriptPreviewResponse(string fullPath, string relativePath, string original, string candidate, int preparedCount)
        {
            if (candidate.Length > 0 && candidate[0] == '\uFEFF')
                return new ErrorResponse("invalid_script_contents", new { message = "A leading U+FEFF cannot round-trip without an explicit BOM." });
            if (original.IndexOf('\0') >= 0 || candidate.IndexOf('\0') >= 0)
                return new ErrorResponse("invalid_script_contents", new { message = "Script buffers must be NUL-free UTF-8." });
            long textBytes = (long)StrictFileUtf8.GetByteCount(original) + StrictFileUtf8.GetByteCount(candidate);
            if (textBytes > MaxPreviewTextBytes)
                return new ErrorResponse(
                    "too_large",
                    new
                    {
                        status = "too_large",
                        preview = true,
                        limitBytes = MaxPreviewTextBytes,
                        hint = "Inline preparation is limited to 8 MiB of combined original and candidate UTF-8 text.",
                    }
                );

            bool noOp = string.Equals(original, candidate, StringComparison.Ordinal);
            string originalSha = ComputeSha256(original);
            string candidateSha = ComputeSha256(candidate);
            return new SuccessResponse(
                noOp ? $"Preview no-op for '{relativePath}'." : $"Prepared {preparedCount} edit(s) for '{relativePath}' without writing.",
                new
                {
                    path = relativePath,
                    uri = ScriptUri(relativePath),
                    absolute_path = Path.GetFullPath(fullPath),
                    project_root = Path.GetDirectoryName(Path.GetFullPath(Application.dataPath)),
                    preview = true,
                    no_op = noOp,
                    editsApplied = 0,
                    editsPrepared = noOp ? 0 : preparedCount,
                    scheduledRefresh = false,
                    complete = true,
                    truncated = false,
                    original_contents = original,
                    new_contents = candidate,
                    original_sha256 = originalSha,
                    sha256 = originalSha,
                    candidate_sha256 = candidateSha,
                    // Direct writes use UTF-8 without BOM, so these declared bytes share
                    // the logical candidate hash. Original hashes exclude any input BOM.
                    candidate_bytes_sha256 = candidateSha,
                    encoding = "utf-8",
                    bom = false,
                }
            );
        }

        private sealed class RawScriptSnapshot
        {
            public readonly string Text;
            public readonly bool Bom;
            public readonly string RawSha;
            public readonly int ByteCount;

            public RawScriptSnapshot(byte[] bytes)
            {
                Bom = bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf;
                Text = StrictFileUtf8.GetString(bytes, Bom ? 3 : 0, bytes.Length - (Bom ? 3 : 0));
                if (Text.IndexOf('\0') >= 0)
                    throw new ArgumentException("UTF-16/32 and NUL-containing sources are not supported by ordered editing.");
                RawSha = RawSha256(bytes);
                ByteCount = bytes.Length;
            }
        }

        private static string RawSha256(byte[] bytes)
        {
            using var algorithm = SHA256.Create();
            return BitConverter.ToString(algorithm.ComputeHash(bytes)).Replace("-", string.Empty).ToLowerInvariant();
        }

        private static byte[] OrderedBytes(string text, bool bom)
        {
            RequireWritableText(text, bom);
            int count = StrictFileUtf8.GetByteCount(text);
            if (count > MaxPreviewTextBytes - (bom ? 3 : 0))
                throw new ArgumentException("Ordered script buffer exceeds the byte limit.");
            var bytes = new byte[count + (bom ? 3 : 0)];
            if (bom)
            {
                bytes[0] = 0xef;
                bytes[1] = 0xbb;
                bytes[2] = 0xbf;
            }
            StrictFileUtf8.GetBytes(text, 0, text.Length, bytes, bom ? 3 : 0);
            return bytes;
        }

        private static RawScriptSnapshot ReadOrderedSnapshot(string relativePath)
        {
            string fullPath = AssetPathUtility.GetFullAssetPath(relativePath);
            using var stream = File.Open(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxPreviewTextBytes)
                throw new ArgumentException("Ordered script file exceeds the byte limit.");
            var bytes = new byte[(int)stream.Length];
            int read = 0;
            while (read < bytes.Length)
            {
                int amount = stream.Read(bytes, read, bytes.Length - read);
                if (amount == 0)
                    throw new IOException("The script changed during its bounded read.");
                read += amount;
            }
            if (stream.ReadByte() != -1)
                throw new IOException("The script grew during its bounded read.");
            return new RawScriptSnapshot(bytes);
        }

        private static string OrderedString(JObject parameters, string field)
        {
            if (parameters[field]?.Type != JTokenType.String)
                throw new ArgumentException($"Ordered '{field}' must be a string.");
            return parameters.Value<string>(field);
        }

        private static bool OrderedBoolean(JObject parameters, string field)
        {
            if (parameters[field]?.Type != JTokenType.Boolean)
                throw new ArgumentException($"Ordered '{field}' must be a boolean.");
            return parameters.Value<bool>(field);
        }

        private static string OrderedDigest(JObject parameters, string field)
        {
            string digest = OrderedString(parameters, field);
            if (digest.Length != 64 || digest.Any(c => !Uri.IsHexDigit(c)))
                throw new ArgumentException($"Ordered '{field}' must be a 64-hex SHA256 digest.");
            return digest.ToLowerInvariant();
        }

        private static JObject OrderedOptions(JObject parameters)
        {
            _ = OrderedString(parameters, "action");
            _ = OrderedString(parameters, "name");
            _ = OrderedString(parameters, "path");
            var token = parameters["options"];
            if (token != null && token.Type != JTokenType.Object)
                throw new ArgumentException("Ordered options must be an object when supplied.");
            var options = token as JObject ?? new JObject();
            foreach (string field in new[] { "validate", "refresh", "applyMode", "apply_mode", "mixed_order" })
                if (options[field] != null && options[field].Type != JTokenType.String)
                    throw new ArgumentException($"Ordered option '{field}' must be a string.");
            if (options["preview"] != null && options["preview"].Type != JTokenType.Boolean)
                throw new ArgumentException("Ordered preview must be a boolean.");
            foreach (string field in new[] { "applyMode", "apply_mode" })
                if (options[field] != null && options.Value<string>(field) != "sequential")
                    throw new ArgumentException("Ordered interpretation requires sequential apply mode.");
            return options;
        }

        private static object OrderedRefusal(string code, string message)
        {
            return new
            {
                success = false,
                code,
                error = message,
                message,
                data = new { applied = false, outcome = "not_applied" },
            };
        }

        private static ErrorResponse ValidateOrderedFinal(string contents, JObject options, string path)
        {
            string requested = (options.Value<string>("validate") ?? "standard").ToLowerInvariant();
            var level = requested switch
            {
                "basic" => ValidationLevel.Basic,
                "syntax" => ValidationLevel.Basic,
                "standard" => ValidationLevel.Standard,
                "comprehensive" => ValidationLevel.Comprehensive,
                "strict" => ValidationLevel.Strict,
                _ => throw new ArgumentException("Unknown ordered validation level."),
            };
            var context = ConditionalContext(path, contents);
            if (!CheckBalancedDelimiters(ActiveStructuralSource(contents, context), out int line, out char expected))
                return new ErrorResponse("validation_failed", new { line, expected = expected.ToString() });
            if (!ValidateScriptSyntax(contents, level, out var errors, context))
                return new ErrorResponse("validation_failed", new { diagnostics = errors ?? Array.Empty<string>() });
            return null;
        }

        private static object OrderedPreviewResponse(string fullPath, string relativePath, RawScriptSnapshot original, string candidate, bool final)
        {
            byte[] bytes = OrderedBytes(candidate, original.Bom);
            if ((long)original.ByteCount + bytes.Length > MaxPreviewTextBytes)
                return OrderedRefusal("payload_too_large", "Original/final buffers exceed 8 MiB.");
            bool noOp = original.Text == candidate;
            return new SuccessResponse(
                "Prepared ordered buffer without writing or refreshing.",
                new
                {
                    path = relativePath,
                    uri = ScriptUri(relativePath),
                    absolute_path = Path.GetFullPath(fullPath),
                    project_root = Path.GetDirectoryName(Path.GetFullPath(Application.dataPath)),
                    preview = true,
                    complete = true,
                    truncated = false,
                    original_contents = original.Text,
                    new_contents = candidate,
                    original_sha256 = ComputeSha256(original.Text),
                    sha256 = ComputeSha256(original.Text),
                    candidate_sha256 = ComputeSha256(candidate),
                    original_bytes_sha256 = original.RawSha,
                    candidate_bytes_sha256 = RawSha256(bytes),
                    encoding = "utf-8",
                    original_bom = original.Bom,
                    bom = original.Bom,
                    editsApplied = 0,
                    editsPrepared = noOp ? 0 : 1,
                    scheduledRefresh = false,
                    no_op = noOp,
                    validation_status = final ? "passed" : "pending",
                }
            );
        }

        private static object PreviewScriptBuffer(string fullPath, string relativePath, string name, JObject parameters)
        {
            try
            {
                var options = OrderedOptions(parameters);
                var original = ReadOrderedSnapshot(relativePath);
                if (parameters["source_contents"] == null)
                {
                    if (parameters["edit"] != null || parameters["validate_final"] != null)
                        return OrderedRefusal("invalid_buffer", "A snapshot cannot contain an edit or final-validation request.");
                    return OrderedPreviewResponse(fullPath, relativePath, original, original.Text, false);
                }
                string source = OrderedString(parameters, "source_contents");
                bool bom = OrderedBoolean(parameters, "bom");
                bool final = OrderedBoolean(parameters, "validate_final");
                if (
                    OrderedBoolean(parameters, "original_bom") != original.Bom
                    || bom != original.Bom
                    || OrderedDigest(parameters, "original_bytes_sha256") != original.RawSha
                    || OrderedDigest(parameters, "original_sha256") != ComputeSha256(original.Text)
                )
                    return OrderedRefusal("stale_file", "Original raw bytes or preamble changed during preparation.");
                byte[] sourceBytes = OrderedBytes(source, bom);
                if (
                    OrderedDigest(parameters, "source_sha256") != ComputeSha256(source)
                    || OrderedDigest(parameters, "source_bytes_sha256") != RawSha256(sourceBytes)
                )
                    return OrderedRefusal("invalid_buffer", "Source logical/raw digests do not match the supplied buffer.");
                if ((long)original.ByteCount + sourceBytes.Length > MaxPreviewTextBytes)
                    return OrderedRefusal("payload_too_large", "Original/current buffers exceed the stage limit.");
                string candidate = source;
                if (parameters["edit"] != null)
                {
                    if (parameters["edit"] is not JObject edit)
                        return OrderedRefusal("invalid_edit", "The single buffer edit must be an object.");
                    object computed;
                    if (edit["startLine"] != null)
                    {
                        foreach (string field in new[] { "startLine", "startCol", "endLine", "endCol" })
                            if (edit[field]?.Type != JTokenType.Integer || edit.Value<long>(field) < 1 || edit.Value<long>(field) > int.MaxValue)
                                return OrderedRefusal("invalid_range", "Literal coordinates must be positive integers.");
                        _ = OrderedString(edit, "newText");
                        var positions = new TextPositions(source);
                        if (
                            !positions.TryGet(edit.Value<int>("startLine"), edit.Value<int>("startCol"), out int start)
                            || !positions.TryGet(edit.Value<int>("endLine"), edit.Value<int>("endCol"), out int end)
                            || end < start
                        )
                            return OrderedRefusal("invalid_range", "Literal range is outside the current source or reversed.");
                        computed = ApplyTextEditsCore(
                            fullPath,
                            relativePath,
                            name,
                            new JArray(edit),
                            ComputeSha256(source),
                            null,
                            null,
                            false,
                            source,
                            true,
                            positions
                        );
                    }
                    else
                    {
                        computed = EditScript(
                            fullPath,
                            relativePath,
                            name,
                            new JArray(edit),
                            new JObject { ["applyMode"] = "sequential" },
                            sourceBuffer: source,
                            computeOnly: true
                        );
                    }
                    var result = JObject.FromObject(computed);
                    if (result.Value<bool?>("success") != true)
                        return computed;
                    candidate = result["data"].Value<string>("new_contents");
                }
                else if (!final)
                    return OrderedRefusal("invalid_edit", "An empty operation is permitted only for final validation.");
                if ((long)original.ByteCount + sourceBytes.Length + OrderedBytes(candidate, bom).Length > MaxPreviewTextBytes)
                    return OrderedRefusal("payload_too_large", "Original/current/next buffers exceed 8 MiB.");
                if (final)
                {
                    var validationError = ValidateOrderedFinal(candidate, options, relativePath);
                    if (validationError != null)
                        return validationError;
                }
                return OrderedPreviewResponse(fullPath, relativePath, original, candidate, final);
            }
            catch (Exception ex)
                when (ex is IOException
                    || ex is UnauthorizedAccessException
                    || ex is ArgumentException
                    || ex is System.Text.DecoderFallbackException
                    || ex is System.Text.EncoderFallbackException
                    || ex is OverflowException
                )
            {
                return OrderedRefusal("invalid_buffer", ex.Message);
            }
        }

        private static object ApplyPreparedScript(string fullPath, string relativePath, JObject parameters)
        {
            string tempPath = null;
            string backupPath = null;
            bool ownsTemp = false;
            bool attempted = false;
            bool committed = false;
            bool backupVerified = false;
            string candidateSha = null;
            string expectedRaw = null;
            bool bom = false;
            try
            {
                var options = OrderedOptions(parameters);
                string originalSha = OrderedDigest(parameters, "original_bytes_sha256");
                expectedRaw = OrderedDigest(parameters, "candidate_bytes_sha256");
                string candidate = OrderedString(parameters, "candidate_contents");
                bom = OrderedBoolean(parameters, "bom");
                byte[] bytes = OrderedBytes(candidate, bom);
                candidateSha = ComputeSha256(candidate);
                if (RawSha256(bytes) != expectedRaw)
                    return OrderedRefusal("candidate_mismatch", "Candidate bytes do not match their digest.");
                var original = ReadOrderedSnapshot(relativePath);
                if (original.RawSha != originalSha || original.Bom != bom)
                    return OrderedRefusal("stale_file", "Original bytes or BOM changed before commit.");
                if ((long)original.ByteCount + bytes.Length > MaxPreviewTextBytes)
                    return OrderedRefusal("payload_too_large", "Original/final buffers exceed 8 MiB.");
                var validationError = ValidateOrderedFinal(candidate, options, relativePath);
                if (validationError != null)
                    return OrderedRefusal("validation_failed", JObject.FromObject(validationError).ToString());
                if (original.RawSha == expectedRaw)
                    return new SuccessResponse(
                        "Ordered no-op; no write or refresh.",
                        new
                        {
                            path = relativePath,
                            applied = false,
                            no_op = true,
                            editsApplied = 0,
                            scheduledRefresh = false,
                            sha256 = candidateSha,
                            bytes_sha256 = expectedRaw,
                            bom,
                        }
                    );
                fullPath = AssetPathUtility.GetFullAssetPath(relativePath);
                string attempt = Guid.NewGuid().ToString("N");
                tempPath = fullPath + "." + attempt + ".prepared.tmp";
                backupPath = fullPath + "." + attempt + ".prepared.bak";
                using (var stream = File.Open(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownsTemp = true;
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                _preparedCommitStageForTests?.Invoke("before_compare");
                if (ReadOrderedSnapshot(relativePath).RawSha != originalSha)
                    return OrderedRefusal("stale_file", "Original raw bytes changed at final comparison.");
                fullPath = AssetPathUtility.GetFullAssetPath(relativePath);
                _preparedCommitStageForTests?.Invoke("before_replace");
                if (AtomicAssetFile.DigestFile(tempPath) != expectedRaw)
                    return OrderedRefusal("candidate_mismatch", "Staged bytes no longer match the approved candidate.");
                attempted = true;
                File.Replace(tempPath, fullPath, backupPath);
                committed = true;
                _preparedCommitStageForTests?.Invoke("after_replace");
                // The final comparison cannot fence an external writer. Verify the bytes
                // actually displaced by replacement before allowing their recovery copy to be removed.
                if (ReadOrderedSnapshot(relativePath + "." + attempt + ".prepared.bak").RawSha != originalSha)
                    return new
                    {
                        success = false,
                        code = "external_writer",
                        error = "Replacement displaced an external edit; recovery bytes were retained. Inspect both versions before continuing.",
                        data = new
                        {
                            path = relativePath,
                            applied = true,
                            outcome = "conflict",
                            confirmation = "displaced_bytes_changed",
                            sha256 = candidateSha,
                            bytes_sha256 = expectedRaw,
                            bom,
                            scheduledRefresh = false,
                            refresh_status = "not_requested",
                            recovery_backup = backupPath,
                            retry_safe = false,
                        },
                    };
                backupVerified = true;
                if (ReadOrderedSnapshot(relativePath).RawSha != expectedRaw)
                    return new SuccessResponse(
                        "Commit completed but later bytes differ; refresh was not requested.",
                        new
                        {
                            path = relativePath,
                            applied = true,
                            outcome = "conflict",
                            confirmation = "postcommit_bytes_changed",
                            sha256 = candidateSha,
                            bytes_sha256 = expectedRaw,
                            bom,
                            scheduledRefresh = false,
                            refresh_status = "not_requested",
                        }
                    );
                bool immediate = options.Value<string>("refresh") == "immediate" || options.Value<string>("refresh") == "sync";
                try
                {
                    if (_preparedRefreshForTests != null)
                        _preparedRefreshForTests(relativePath, immediate);
                    else if (immediate)
                        ManageScriptRefreshHelpers.ImportAndRequestCompile(relativePath);
                    else
                        ManageScriptRefreshHelpers.ScheduleScriptRefresh(relativePath);
                    return new SuccessResponse(
                        "Prepared bytes committed once.",
                        new
                        {
                            path = relativePath,
                            applied = true,
                            sha256 = candidateSha,
                            bytes_sha256 = expectedRaw,
                            bom,
                            editsApplied = 1,
                            no_op = false,
                            scheduledRefresh = !immediate,
                            refresh_status = immediate ? "requested" : "scheduled",
                            confirmation = "candidate_bytes_observed",
                        }
                    );
                }
                catch (Exception ex)
                {
                    return new SuccessResponse(
                        "Prepared bytes committed; refresh failed.",
                        new
                        {
                            path = relativePath,
                            applied = true,
                            sha256 = candidateSha,
                            bytes_sha256 = expectedRaw,
                            bom,
                            editsApplied = 1,
                            scheduledRefresh = (bool?)null,
                            refresh_attempted = true,
                            refresh_confirmation = "unknown",
                            refresh_status = "failed",
                            refresh_error = ex.Message.Substring(0, Math.Min(512, ex.Message.Length)),
                        }
                    );
                }
            }
            catch (PlatformNotSupportedException ex)
            {
                if (committed)
                    return new SuccessResponse(
                        "File replacement completed; postcommit observation failed.",
                        new
                        {
                            path = relativePath,
                            applied = true,
                            sha256 = candidateSha,
                            bytes_sha256 = expectedRaw,
                            bom,
                            scheduledRefresh = false,
                            refresh_status = "not_requested",
                            confirmation = "postcommit_observation_failed",
                            recovery_backup = backupVerified ? null : backupPath,
                        }
                    );
                return OrderedRefusal("atomic_replace_unsupported", ex.Message);
            }
            // This commit boundary must retain returned-replace evidence even for unexpected postcommit failures.
            catch (Exception ex)
            {
                if (committed)
                    return new SuccessResponse(
                        "File replacement completed; postcommit observation failed.",
                        new
                        {
                            path = relativePath,
                            applied = true,
                            sha256 = candidateSha,
                            bytes_sha256 = expectedRaw,
                            bom,
                            scheduledRefresh = false,
                            refresh_status = "not_requested",
                            confirmation = "postcommit_observation_failed",
                            recovery_backup = backupVerified ? null : backupPath,
                        }
                    );
                if (attempted)
                    return new
                    {
                        success = false,
                        code = "outcome_unknown",
                        data = new
                        {
                            outcome = "unknown",
                            expected_bytes_sha256 = expectedRaw,
                            confirmation = "pending_verification",
                            refresh_status = "not_requested",
                            recovery_backup = backupPath,
                        },
                    };
                return OrderedRefusal("commit_refused", ex.Message);
            }
            finally
            {
                // These unique paths belong to this attempt only. Never roll a target back.
                if (ownsTemp && tempPath != null)
                    try
                    {
                        if (File.Exists(tempPath))
                            File.Delete(tempPath);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException) { }
                if (backupVerified && backupPath != null)
                    try
                    {
                        if (File.Exists(backupPath))
                            File.Delete(backupPath);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException) { }
            }
        }

        private static string AssembleEdits(string original, IEnumerable<(int start, int length, string text)> ordered)
        {
            var result = new StringBuilder(original.Length);
            int cursor = 0;
            foreach (var edit in ordered)
            {
                result.Append(original, cursor, edit.start - cursor);
                result.Append(edit.text);
                cursor = edit.start + edit.length;
            }
            return result.Append(original, cursor, original.Length - cursor).ToString();
        }

        // Index only the part of the input needed so far. Sampling complete Unicode
        // and newline boundaries avoids an entry per line on newline-heavy sources.
        internal sealed class TextPositions
        {
            private readonly string text;
            private readonly List<(int line, int column, int offset)> starts = new() { (1, 1, 0) };

            internal TextPositions(string text) => this.text = text;

            internal bool TryGet(int line1, int col1, out int index)
            {
                int lo = 0,
                    hi = starts.Count;
                while (lo + 1 < hi)
                {
                    int mid = lo + (hi - lo) / 2;
                    var marker = starts[mid];
                    if (marker.line < line1 || (marker.line == line1 && marker.column <= col1))
                        lo = mid;
                    else
                        hi = mid;
                }
                var (line, column, i) = starts[lo];
                int next = starts[starts.Count - 1].offset + 512;
                while (line < line1 || (line == line1 && column < col1))
                {
                    if (i == text.Length)
                        break;
                    char c = text[i++];
                    if (c == '\r' || c == '\n')
                    {
                        if (c == '\r' && i < text.Length && text[i] == '\n')
                            i++;
                        line++;
                        column = 1;
                    }
                    else
                    {
                        if (char.IsHighSurrogate(c) && i < text.Length && char.IsLowSurrogate(text[i]))
                            i++;
                        column++;
                    }
                    if (i >= next)
                    {
                        starts.Add((line, column, i));
                        next = i + 512;
                    }
                }
                index = line == line1 && column == col1 ? i : -1;
                return index >= 0;
            }
        }

        private static bool TryIndexFromLineCol(string text, int line1, int col1, out int index) => new TextPositions(text).TryGet(line1, col1, out index);

        private static string ComputeSha256(string contents)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = StrictFileUtf8.GetBytes(contents);
                var hash = sha.ComputeHash(bytes);
                return ScriptDigestHex(hash);
            }
        }

        /// <summary>
        /// Lightweight lexer that tracks whether the current position is inside a
        /// string literal (regular, verbatim, interpolated, raw) or a comment.
        /// Callers advance character-by-character and check <see cref="InNonCode"/>.
        /// </summary>
        private static bool IsLineTerminator(char value) => value is '\n' or '\r' or '\u0085' or '\u2028' or '\u2029';

        private static bool IsDirectiveIndent(char value) => char.IsWhiteSpace(value) && !IsLineTerminator(value);

        private static bool StartsDirective(string source, int start)
        {
            while (start > 0 && IsDirectiveIndent(source[start - 1]))
                start--;
            return start == 0 || IsLineTerminator(source[start - 1]);
        }

        private struct CSharpLexer
        {
            private readonly string _text;
            private int _pos;
            private readonly int _end;
            private readonly int _literalDepth;
            private int _line;

            // String/comment state
            private bool _inSingleComment;
            private bool _inMultiComment;

            public CSharpLexer(string text, int start = 0, int end = -1, int literalDepth = 0)
            {
                _text = text;
                _pos = start;
                _end = end < 0 ? text.Length : end;
                _literalDepth = literalDepth;
                _line = 1;
                // count newlines before start
                for (int i = 0; i < start && i < text.Length; i++)
                    if (BreaksLine(text, i))
                        _line++;
                _inSingleComment = false;
                _inMultiComment = false;
                InNonCode = false;
            }

            // Lines are counted by CR, LF and CRLF, the rule every caller-visible coordinate uses.
            private static bool BreaksLine(string text, int index) =>
                text[index] == '\n' || text[index] == '\r' && (index + 1 >= text.Length || text[index + 1] != '\n');

            public bool InNonCode { get; private set; }
            public int Position => _pos;
            public int Line => _line;

            // Validation directive messages are arbitrary text, not C# literals.
            // Only the validation view calls this after observing a code '#' at line start.
            public void SkipDirectiveLine()
            {
                while (_pos < _end && !IsLineTerminator(_text[_pos]))
                    _pos++;
            }

            public void ResumeAfterDisabledText(int position) => _pos = position;

            /// <summary>
            /// Advance to the next character, updating all state.
            /// Returns false at end of range.
            /// </summary>
            public bool Advance(out char c)
            {
                if (_pos >= _end)
                {
                    c = '\0';
                    return false;
                }

                c = _text[_pos];
                char next = _pos + 1 < _end ? _text[_pos + 1] : '\0';

                if (BreaksLine(_text, _pos))
                    _line++;
                // Every C# line terminator ends a single-line comment, not only LF.
                if (_inSingleComment && IsLineTerminator(c))
                    _inSingleComment = false;

                // Inside single-line comment
                if (_inSingleComment)
                {
                    InNonCode = true;
                    _pos++;
                    return true;
                }

                // Inside multi-line comment
                if (_inMultiComment)
                {
                    if (c == '*' && next == '/')
                    {
                        _inMultiComment = false;
                        InNonCode = true;
                        _pos += 2;
                        c = '/';
                        return true;
                    }
                    InNonCode = true;
                    _pos++;
                    return true;
                }

                // Start of comment
                if (c == '/' && next == '/')
                {
                    _inSingleComment = true;
                    InNonCode = true;
                    _pos += 2;
                    return true;
                }
                if (c == '/' && next == '*')
                {
                    _inMultiComment = true;
                    InNonCode = true;
                    _pos += 2;
                    return true;
                }

                // Interpolated raw string: $"""...""" or $$"""...""" etc. (C# 11)
                // Must check BEFORE regular $" and BEFORE plain """
                if (c == '$')
                {
                    int dollarCount = 1;
                    while (_pos + dollarCount < _end && _text[_pos + dollarCount] == '$')
                        dollarCount++;
                    int afterDollars = _pos + dollarCount;
                    if (afterDollars + 2 < _end && _text[afterDollars] == '"' && _text[afterDollars + 1] == '"' && _text[afterDollars + 2] == '"')
                    {
                        int q = 3;
                        while (afterDollars + q < _end && _text[afterDollars + q] == '"')
                            q++;
                        _pos = afterDollars + q; // past all opening quotes
                        SkipInterpolatedRawStringBody(dollarCount, q);
                        InNonCode = true;
                        return true;
                    }
                }

                // Raw string literal: """...""" (C# 11, non-interpolated)
                if (c == '"' && next == '"' && _pos + 2 < _end && _text[_pos + 2] == '"')
                {
                    int q = 3;
                    while (_pos + q < _end && _text[_pos + q] == '"')
                        q++;
                    _pos += q; // past opening quotes
                    int closeCount = 0;
                    while (_pos < _end)
                    {
                        if (BreaksLine(_text, _pos))
                            _line++;
                        if (_text[_pos] == '"')
                        {
                            closeCount++;
                            if (closeCount >= q)
                            {
                                _pos++;
                                break;
                            }
                        }
                        else
                            closeCount = 0;
                        _pos++;
                    }
                    InNonCode = true;
                    return true;
                }

                // Interpolated string: $"..." or $@"..." or @$"..."
                if (
                    (c == '$' && next == '"')
                    || (c == '$' && next == '@' && _pos + 2 < _end && _text[_pos + 2] == '"')
                    || (c == '@' && next == '$' && _pos + 2 < _end && _text[_pos + 2] == '"')
                )
                {
                    bool isVerbatim = (next == '@') || (c == '@');
                    _pos += (c == '$' && next == '"') ? 2 : 3;
                    SkipInterpolatedStringBody(isVerbatim);
                    InNonCode = true;
                    return true;
                }

                // Verbatim string: @"..."
                if (c == '@' && next == '"')
                {
                    _pos += 2;
                    while (_pos < _end)
                    {
                        if (BreaksLine(_text, _pos))
                            _line++;
                        if (_text[_pos] == '"')
                        {
                            if (_pos + 1 < _end && _text[_pos + 1] == '"')
                            {
                                _pos += 2;
                                continue;
                            }
                            _pos++;
                            break;
                        }
                        _pos++;
                    }
                    InNonCode = true;
                    return true;
                }

                // Regular string: "..."
                if (c == '"')
                {
                    _pos++;
                    while (_pos < _end)
                    {
                        if (_text[_pos] == '\\')
                        {
                            _pos += 2;
                            continue;
                        }
                        if (_text[_pos] == '"')
                        {
                            _pos++;
                            break;
                        }
                        if (BreaksLine(_text, _pos))
                            _line++;
                        _pos++;
                    }
                    InNonCode = true;
                    return true;
                }

                // Char literal: '...'
                if (c == '\'')
                {
                    _pos++;
                    while (_pos < _end)
                    {
                        if (_text[_pos] == '\\')
                        {
                            _pos += 2;
                            continue;
                        }
                        if (_text[_pos] == '\'')
                        {
                            _pos++;
                            break;
                        }
                        _pos++;
                    }
                    InNonCode = true;
                    return true;
                }

                InNonCode = false;
                _pos++;
                return true;
            }

            /// <summary>
            /// Skip the body of an interpolated string, handling nested interpolation holes.
            /// _pos should be right after the opening quote.
            /// </summary>
            private void SkipInterpolatedStringBody(bool isVerbatim)
            {
                int interpDepth = 0;
                while (_pos < _end)
                {
                    char ch = _text[_pos];
                    if (BreaksLine(_text, _pos))
                        _line++;

                    if (interpDepth > 0)
                    {
                        // Inside interpolation hole — this is code, scan for nested strings/braces
                        if (ch == '{')
                        {
                            interpDepth++;
                            _pos++;
                            continue;
                        }
                        if (ch == '}')
                        {
                            interpDepth--;
                            _pos++;
                            continue;
                        }
                        if (SkipNestedInterpolationLiteral())
                            continue;
                        if (ch == '/' && _pos + 1 < _end)
                        {
                            if (_text[_pos + 1] == '/')
                            {
                                _pos += 2;
                                while (_pos < _end && !IsLineTerminator(_text[_pos]))
                                    _pos++;
                                continue;
                            }
                            if (_text[_pos + 1] == '*')
                            {
                                _pos += 2;
                                while (_pos + 1 < _end && !(_text[_pos] == '*' && _text[_pos + 1] == '/'))
                                {
                                    if (BreaksLine(_text, _pos))
                                        _line++;
                                    _pos++;
                                }
                                if (_pos + 1 < _end)
                                    _pos += 2;
                                continue;
                            }
                        }
                        if (ch == '\'')
                        {
                            _pos++;
                            while (_pos < _end)
                            {
                                if (_text[_pos] == '\\')
                                {
                                    _pos += 2;
                                    continue;
                                }
                                if (_text[_pos] == '\'')
                                {
                                    _pos++;
                                    break;
                                }
                                _pos++;
                            }
                            continue;
                        }
                        _pos++;
                        continue;
                    }

                    // interpDepth == 0: inside string content
                    if (ch == '{')
                    {
                        if (_pos + 1 < _end && _text[_pos + 1] == '{')
                        {
                            _pos += 2;
                            continue;
                        } // escaped {{
                        interpDepth = 1;
                        _pos++;
                        continue;
                    }
                    if (ch == '}')
                    {
                        if (_pos + 1 < _end && _text[_pos + 1] == '}')
                        {
                            _pos += 2;
                            continue;
                        } // escaped }}
                        // Stray } at depth 0 — shouldn't happen in valid code, just advance
                        _pos++;
                        continue;
                    }
                    if (ch == '"')
                    {
                        if (isVerbatim && _pos + 1 < _end && _text[_pos + 1] == '"')
                        {
                            _pos += 2;
                            continue;
                        } // doubled quote
                        _pos++;
                        return; // closing quote
                    }
                    if (!isVerbatim && ch == '\\')
                    {
                        _pos += 2;
                        continue;
                    } // escape in regular interpolated
                    _pos++;
                }
            }

            /// <summary>
            /// Skip the body of an interpolated raw string ($"""...""", $$"""...""", etc.).
            /// dollarCount determines how many consecutive { start an interpolation hole.
            /// quoteCount is the number of " that close the string.
            /// _pos should be right after the opening quotes.
            /// </summary>
            private void SkipInterpolatedRawStringBody(int dollarCount, int quoteCount)
            {
                int interpDepth = 0;
                while (_pos < _end)
                {
                    char ch = _text[_pos];
                    if (BreaksLine(_text, _pos))
                        _line++;

                    if (interpDepth > 0)
                    {
                        // Inside interpolation hole — code context
                        if (ch == '{')
                        {
                            interpDepth++;
                            _pos++;
                            continue;
                        }
                        if (ch == '}')
                        {
                            interpDepth--;
                            _pos++;
                            continue;
                        }
                        if (SkipNestedInterpolationLiteral())
                            continue;
                        if (ch == '/' && _pos + 1 < _end)
                        {
                            if (_text[_pos + 1] == '/')
                            {
                                _pos += 2;
                                while (_pos < _end && !IsLineTerminator(_text[_pos]))
                                    _pos++;
                                continue;
                            }
                            if (_text[_pos + 1] == '*')
                            {
                                _pos += 2;
                                while (_pos + 1 < _end && !(_text[_pos] == '*' && _text[_pos + 1] == '/'))
                                {
                                    if (BreaksLine(_text, _pos))
                                        _line++;
                                    _pos++;
                                }
                                if (_pos + 1 < _end)
                                    _pos += 2;
                                continue;
                            }
                        }
                        _pos++;
                        continue;
                    }

                    // String content (interpDepth == 0)
                    // Check for closing quote sequence
                    if (ch == '"')
                    {
                        int qc = 1;
                        while (_pos + qc < _end && _text[_pos + qc] == '"')
                            qc++;
                        if (qc >= quoteCount)
                        {
                            _pos += quoteCount;
                            return;
                        }
                        // Fewer quotes than needed — literal content
                        _pos += qc;
                        continue;
                    }

                    // Check for interpolation hole: dollarCount consecutive {'s
                    if (ch == '{')
                    {
                        int bc = 1;
                        while (_pos + bc < _end && _text[_pos + bc] == '{')
                            bc++;
                        if (bc >= dollarCount)
                        {
                            // Exactly dollarCount opens an interpolation hole; extras are literal
                            _pos += dollarCount;
                            interpDepth = 1;
                        }
                        else
                        {
                            // Fewer than dollarCount — literal braces
                            _pos += bc;
                        }
                        continue;
                    }

                    // Closing braces with dollarCount threshold — literal if fewer
                    if (ch == '}')
                    {
                        int bc = 1;
                        while (_pos + bc < _end && _text[_pos + bc] == '}')
                            bc++;
                        _pos += bc; // all literal at depth 0
                        continue;
                    }

                    _pos++;
                }
            }

            private bool SkipNestedInterpolationLiteral()
            {
                char c = _text[_pos];
                if (c != '"' && c != '\'' && c != '@' && c != '$')
                    return false;
                // Unusually deep nested literals are left opaque and rejected by the
                // existing delimiter guard, rather than risking unbounded recursion.
                if (_literalDepth >= 64)
                {
                    _pos = _end;
                    return true;
                }
                var nested = new CSharpLexer(_text, _pos, _end, _literalDepth + 1);
                if (!nested.Advance(out _) || !nested.InNonCode || nested.Position <= _pos + 1)
                    return false;
                int end = Math.Min(_end, nested.Position);
                while (_pos < end)
                {
                    if (BreaksLine(_text, _pos))
                        _line++;
                    _pos++;
                }
                return true;
            }
        }

        private static bool CheckBalancedDelimiters(string text, out int line, out char expected)
        {
            var delimiters = new Stack<(char closing, int line)>();
            line = 1;
            expected = '\0';

            var lexer = new CSharpLexer(text);
            while (lexer.Advance(out char c))
            {
                if (lexer.InNonCode)
                    continue;

                switch (c)
                {
                    case '{':
                        delimiters.Push(('}', lexer.Line));
                        break;
                    case '(':
                        delimiters.Push((')', lexer.Line));
                        break;
                    case '[':
                        delimiters.Push((']', lexer.Line));
                        break;
                    case '}':
                    case ')':
                    case ']':
                        if (delimiters.Count == 0)
                        {
                            line = lexer.Line;
                            expected =
                                c == '}' ? '{'
                                : c == ')' ? '('
                                : '[';
                            return false;
                        }
                        var opening = delimiters.Pop();
                        if (c != opening.closing)
                        {
                            line = lexer.Line;
                            expected = opening.closing;
                            return false;
                        }
                        break;
                }
            }

            if (delimiters.Count > 0)
            {
                var opening = delimiters.Peek();
                line = opening.line;
                expected = opening.closing;
                return false;
            }

            return true;
        }

        private static object DeleteScript(string fullPath, string relativePath)
        {
            if (!File.Exists(fullPath))
            {
                return new ErrorResponse($"Script not found at '{relativePath}'. Cannot delete.");
            }

            bool deleted = false;
            try
            {
                // Use AssetDatabase.MoveAssetToTrash for safer deletion (allows undo)
                deleted = AssetDatabase.MoveAssetToTrash(relativePath);
                if (deleted)
                {
                    if (_deleteScriptRefreshForTests != null)
                        _deleteScriptRefreshForTests();
                    else
                        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                    return new SuccessResponse(
                        $"Script '{Path.GetFileName(relativePath)}' moved to trash successfully.",
                        new
                        {
                            deleted = true,
                            source_saved = true,
                            path = relativePath,
                        }
                    );
                }
                else
                {
                    // Fallback or error if MoveAssetToTrash fails
                    return new ErrorResponse($"Failed to move script '{relativePath}' to trash. It might be locked or in use.");
                }
            }
            catch (Exception e)
            {
                if (deleted)
                    return new SuccessResponse(
                        "Script moved to trash. The refresh follow-up needs attention.",
                        new
                        {
                            deleted = true,
                            source_saved = true,
                            path = relativePath,
                            uri = ScriptUri(relativePath),
                            failed_stage = "refresh",
                            refresh_attempted = true,
                            refresh_status = "failed",
                            refresh_confirmation = "unknown",
                            refresh_error = e.Message.Substring(0, Math.Min(512, e.Message.Length)),
                            retry_safe = false,
                            recovery = "Inspect the deleted path and Editor state. Do not replay deletion; request refresh separately if needed.",
                        }
                    );
                return new ErrorResponse($"Error deleting script '{relativePath}': {e.Message}");
            }
        }

        private static bool HasConflictingOperation(JObject edit, bool text)
        {
            if (
                new[]
                {
                    "replace_method",
                    "insert_method",
                    "delete_method",
                    "replace_class",
                    "delete_class",
                    "anchor_insert",
                    "anchor_replace",
                    "anchor_delete",
                }.Any(key => edit.Property(key) != null)
            )
                return true;
            string operation = null;
            foreach (var key in new[] { "mode", "op", "operation", "type" })
            {
                if (edit.Property(key) == null)
                    continue;
                if (edit[key].Type != JTokenType.String)
                    return true;
                string value = ((string)edit[key]).ToLowerInvariant();
                if (operation != null && value != operation)
                    return true;
                if (text && value != "replace_range" && value != "text_replace")
                    return true;
                operation = value;
            }
            return false;
        }

        private static bool ConflictsWith(JObject edit, JToken value, params string[] aliases)
        {
            return aliases.Any(alias => edit.Property(alias) != null && (edit[alias].Type == JTokenType.Null || !JToken.DeepEquals(edit[alias], value)));
        }

        private static ErrorResponse ValidateStructuredEdits(JArray edits, string path, AnchorSearch anchors = null)
        {
            if (edits == null || edits.Count == 0)
                return new ErrorResponse("invalid_edit", "No structured edits provided.");
            anchors ??= new AnchorSearch(true);
            foreach (var token in edits)
            {
                if (token is not JObject edit)
                    return new ErrorResponse("invalid_edit", "Each structured edit must be an object.");
                if (
                    HasConflictingOperation(edit, false)
                    || new[] { "startLine", "startCol", "endLine", "endCol", "range" }.Any(key => edit.Property(key) != null)
                )
                    return new ErrorResponse("invalid_edit", "Structured edits cannot include text coordinates or conflicting operations.");
                string mode = (edit.Value<string>("mode") ?? edit.Value<string>("op") ?? string.Empty).ToLowerInvariant();
                if ((mode is "anchor_insert" or "insert_method") && edit["position"] != null)
                {
                    try
                    {
                        edit["position"] =
                            mode == "anchor_insert"
                                ? ToolParams.Choice(edit["position"], "position", "before", "before", "after")
                                : ToolParams.Choice(edit["position"], "position", "end", "start", "end", "before", "after");
                    }
                    catch (ArgumentException error)
                    {
                        return new ErrorResponse("invalid_edit", error.Message);
                    }
                }
                var anchorName = string.Equals((edit["position"] as JValue)?.Value as string, "before", StringComparison.OrdinalIgnoreCase)
                    ? "beforeMethodName"
                    : "afterMethodName";
                if (
                    ConflictsWith(edit, edit["methodName"], "method_name", "method", "target")
                    || ConflictsWith(edit, edit["className"], "class_name", "class")
                    || ConflictsWith(edit, edit["beforeMethodName"], "before_method", "before")
                    || ConflictsWith(edit, edit["afterMethodName"], "after_method", "after")
                    || ConflictsWith(edit, edit[anchorName], "anchor_method")
                )
                    return new ErrorResponse("invalid_edit", "Use a single, unambiguous method or class selector.");
                if (edit["replacementBase64"]?.Type == JTokenType.Null && edit["text"] == null && edit["replacement"] == null)
                    return new ErrorResponse("invalid_edit", "A null replacementBase64 is not a deletion.");
                if (
                    ConflictsWith(
                        edit,
                        edit["text"] ?? edit["replacement"],
                        "text",
                        "replacement",
                        "insert",
                        "content",
                        "new_content",
                        "newMethod",
                        "new_method"
                    ) || ConflictsWith(edit, edit["text"], "newText")
                )
                    return new ErrorResponse("invalid_edit", "Use a single string text value for structured edits.");
                foreach (
                    string field in new[]
                    {
                        "mode",
                        "op",
                        "className",
                        "namespace",
                        "methodName",
                        "replacement",
                        "replacementBase64",
                        "text",
                        "anchor",
                        "position",
                        "returnType",
                        "parametersSignature",
                        "attributesContains",
                        "afterMethodName",
                        "beforeMethodName",
                        "afterReturnType",
                        "afterParametersSignature",
                        "afterAttributesContains",
                    }
                )
                {
                    var value = edit[field];
                    if (field == "className" && value != null && (value.Type != JTokenType.String || string.IsNullOrWhiteSpace(value.Value<string>())))
                        return new ErrorResponse("invalid_edit", "An explicit className must be a nonempty string.");
                    if (value != null && value.Type != JTokenType.Null && value.Type != JTokenType.String)
                        return new ErrorResponse("invalid_edit", $"Structured edit '{field}' must be a string.");
                    if (value?.Type == JTokenType.String)
                    {
                        try
                        {
                            string text = value.Value<string>();
                            if (text == null)
                                continue;
                            _ = StrictFileUtf8.GetByteCount(text);
                            if (field == "replacementBase64" && !string.IsNullOrEmpty(text))
                                _ = DecodeBase64(text);
                        }
                        catch (Exception ex)
                            when (ex is FormatException || ex is System.Text.DecoderFallbackException || ex is System.Text.EncoderFallbackException)
                        {
                            return new ErrorResponse(
                                "invalid_edit",
                                $"Structured edit '{field}' must contain valid Unicode and base64 where applicable: {ex.Message}"
                            );
                        }
                    }
                }
                switch (mode)
                {
                    case "replace_class":
                    case "delete_class":
                    case "replace_method":
                    case "delete_method":
                    case "insert_method":
                        if (string.IsNullOrWhiteSpace(edit.Value<string>("className")))
                            return new ErrorResponse("invalid_edit", $"{mode} requires 'className'.");
                        if ((mode == "replace_method" || mode == "delete_method") && string.IsNullOrWhiteSpace(edit.Value<string>("methodName")))
                            return new ErrorResponse("invalid_edit", $"{mode} requires 'methodName'.");
                        if (mode == "replace_class" || mode == "replace_method" || mode == "insert_method")
                        {
                            string replacement = ExtractReplacement(edit);
                            if (replacement == null || (mode == "insert_method" && string.IsNullOrWhiteSpace(replacement)))
                                return new ErrorResponse("invalid_edit", $"{mode} requires valid 'replacement' text (inline or base64).");
                            var snippetError = ValidateReplacementSnippet(
                                replacement,
                                mode == "replace_class",
                                edit.Value<string>("className"),
                                ConditionalContext(path, replacement)
                            );
                            if (snippetError != null)
                                return snippetError;
                        }
                        if (mode == "insert_method")
                        {
                            string position = (edit.Value<string>("position") ?? "end").ToLowerInvariant();
                            if ((position == "before" || position == "after") && string.IsNullOrEmpty(edit.Value<string>(position + "MethodName")))
                                return new ErrorResponse("invalid_edit", $"insert_method with position='{position}' requires '{position}MethodName'.");
                        }
                        break;
                    case "anchor_insert":
                    case "anchor_replace":
                    case "anchor_delete":
                        JToken selector = edit["anchor"] ?? edit["anchorText"] ?? edit["pattern"];
                        if (selector?.Type != JTokenType.String || ConflictsWith(edit, selector, "anchor", "anchorText", "pattern"))
                            return new ErrorResponse("invalid_edit", "Provide one unambiguous anchor.");
                        string anchor = selector.Value<string>();
                        edit["anchor"] = anchor;
                        if (string.IsNullOrWhiteSpace(anchor))
                            return new ErrorResponse("invalid_edit", $"{mode} requires 'anchor' (regex).");
                        try
                        {
                            anchors.Prepare(anchor);
                        }
                        catch (TimeoutException ex)
                        {
                            return new ErrorResponse("invalid_edit", ex.Message);
                        }
                        catch (ArgumentException ex)
                        {
                            return new ErrorResponse("invalid_edit", $"{mode} has an invalid anchor regex: {ex.Message}");
                        }
                        if (mode == "anchor_replace" && AnchorReplacement(edit) == null)
                            return new ErrorResponse("invalid_edit", "anchor_replace requires an explicit replacement, including an empty string to delete.");
                        if (mode == "anchor_insert" && (edit.Value<string>("text") ?? ExtractReplacement(edit)) == null)
                            return new ErrorResponse("invalid_edit", "anchor_insert requires 'text' or valid replacement text.");
                        break;
                    default:
                        return new ErrorResponse("invalid_edit", $"Unknown edit mode: '{mode}'.");
                }
            }
            return null;
        }

        /// <summary>
        /// Structured edits (AST-backed where available) on existing scripts.
        /// Supports class-level replace/delete with Roslyn span computation if USE_ROSLYN is defined,
        /// otherwise falls back to a conservative balanced-brace scan.
        /// </summary>
        private static object EditScript(
            string fullPath,
            string relativePath,
            string name,
            JArray edits,
            JObject options,
            bool preview = false,
            string sourceBuffer = null,
            bool computeOnly = false,
            string defaultNamespace = null
        )
        {
            string applyMode = (options?.Value<string>("applyMode") ?? options?.Value<string>("apply_mode"))?.ToLowerInvariant();
            bool applySequentially = applyMode == "sequential";
            var anchors = new AnchorSearch(applySequentially);
            var editError = ValidateStructuredEdits(edits, relativePath, anchors);
            if (editError != null)
                return editError;
            if (!File.Exists(fullPath))
                return new ErrorResponse($"Script not found at '{relativePath}'.");
            try
            {
                fullPath = AssetPathUtility.GetFullAssetPath(relativePath);
            }
            catch (Exception)
            {
                return new ErrorResponse("Unsafe script path: linked or unreadable paths are not permitted.");
            }
            if (edits == null || edits.Count == 0)
                return new ErrorResponse("No edits provided.");

            string original;
            string originalDigest = null;
            try
            {
                original = computeOnly ? sourceBuffer : ReadScriptContentsWithDigest(fullPath, out originalDigest, requireUtf8: true);
            }
            catch (Exception ex)
            {
                return new ErrorResponse($"Failed to read script: {ex.Message}");
            }

            var precondition = options?["precondition_sha256"];
            if (precondition != null)
            {
                if (precondition.Type != JTokenType.String || !Regex.IsMatch(precondition.Value<string>(), "^[0-9a-fA-F]{64}$"))
                    return new ErrorResponse("invalid_precondition", "precondition_sha256 must be a SHA256 string.");
                if (!string.Equals(precondition.Value<string>(), ComputeSha256(original), StringComparison.OrdinalIgnoreCase))
                    return new ErrorResponse("stale_file", new { status = "stale_file", current_sha256 = ComputeSha256(original) });
            }

            string working = original;
            ScriptValidationContext editContext = null;
            string lastBuffer = null,
                activeBuffer = null;
            string ActiveBuffer()
            {
                if (!ReferenceEquals(working, lastBuffer))
                {
                    editContext ??= ConditionalContext(relativePath, working);
                    activeBuffer = ActiveStructuralSource(working, editContext);
                    lastBuffer = working;
                }
                return activeBuffer;
            }

            anchors.ActiveText = ActiveBuffer;
            try
            {
                var replacements = new List<(int start, int length, string text)>();
                preview = preview || options?.ReadScalar<bool?>("preview") == true;
                var structuralInsertions = new HashSet<int>();
                int appliedCount = 0;

                // Apply mode: atomic (default) computes all spans against original and applies together.
                // Sequential applies each edit immediately to the current working text (useful for dependent edits).

                foreach (var e in edits)
                {
                    var op = (JObject)e;
                    var mode = (op.Value<string>("mode") ?? op.Value<string>("op") ?? string.Empty).ToLowerInvariant();
                    string ns = op.Value<string>("namespace") ?? defaultNamespace;

                    switch (mode)
                    {
                        case "replace_class":
                        {
                            string className = op.Value<string>("className");
                            string replacement = ExtractReplacement(op);

                            if (string.IsNullOrWhiteSpace(className))
                                return new ErrorResponse("replace_class requires 'className'.");
                            if (replacement == null)
                                return new ErrorResponse("replace_class requires 'replacement' (inline or base64).");

                            if (!TryComputeClassSpan(ActiveBuffer(), className, ns, out var spanStart, out var spanLength, out var why))
                                return new ErrorResponse($"replace_class failed: {why}");
                            if (DeclarationCrossesDirective(working, ActiveBuffer(), spanStart, spanLength))
                                return DirectiveBoundaryError();

                            replacement = FormatClassReplacement(working, ref spanStart, ref spanLength, replacement);

                            if (applySequentially)
                            {
                                working = working.Remove(spanStart, spanLength).Insert(spanStart, replacement);
                                appliedCount++;
                            }
                            else
                            {
                                replacements.Add((spanStart, spanLength, replacement));
                            }
                            break;
                        }

                        case "delete_class":
                        {
                            string className = op.Value<string>("className");
                            if (string.IsNullOrWhiteSpace(className))
                                return new ErrorResponse("delete_class requires 'className'.");

                            if (!TryComputeClassSpan(ActiveBuffer(), className, ns, out var s, out var l, out var why))
                                return new ErrorResponse($"delete_class failed: {why}");
                            if (DeclarationCrossesDirective(working, ActiveBuffer(), s, l))
                                return DirectiveBoundaryError();

                            int docs = BeforeClassDocumentation(working, s);
                            l += s - docs;
                            s = docs;
                            if (applySequentially)
                            {
                                working = working.Remove(s, l);
                                appliedCount++;
                            }
                            else
                            {
                                replacements.Add((s, l, string.Empty));
                            }
                            break;
                        }

                        case "replace_method":
                        {
                            string className = op.Value<string>("className");
                            string methodName = op.Value<string>("methodName");
                            string replacement = ExtractReplacement(op);
                            string returnType = op.Value<string>("returnType");
                            string parametersSignature = op.Value<string>("parametersSignature");
                            string attributesContains = op.Value<string>("attributesContains");

                            if (string.IsNullOrWhiteSpace(className))
                                return new ErrorResponse("replace_method requires 'className'.");
                            if (string.IsNullOrWhiteSpace(methodName))
                                return new ErrorResponse("replace_method requires 'methodName'.");
                            if (replacement == null)
                                return new ErrorResponse("replace_method requires 'replacement' (inline or base64).");

                            if (!TryComputeClassSpan(ActiveBuffer(), className, ns, out var clsStart, out var clsLen, out var whyClass))
                                return new ErrorResponse($"replace_method failed to locate class: {whyClass}");

                            if (
                                !TryComputeMethodSpan(
                                    ActiveBuffer(),
                                    clsStart,
                                    clsLen,
                                    methodName,
                                    returnType,
                                    parametersSignature,
                                    attributesContains,
                                    out var mStart,
                                    out var mLen,
                                    out var whyMethod
                                )
                            )
                            {
                                bool hasDependentInsert = edits.Any(j =>
                                    j is JObject jo
                                    && string.Equals(jo.Value<string>("className"), className, StringComparison.Ordinal)
                                    && string.Equals(jo.Value<string>("methodName"), methodName, StringComparison.Ordinal)
                                    && ((jo.Value<string>("mode") ?? jo.Value<string>("op") ?? string.Empty).ToLowerInvariant() == "insert_method")
                                );
                                string hint =
                                    hasDependentInsert && !applySequentially
                                        ? " Hint: This batch inserts this method. Use options.applyMode='sequential' or split into separate calls."
                                        : string.Empty;
                                return new ErrorResponse($"replace_method failed: {whyMethod}.{hint}");
                            }

                            if (DeclarationCrossesDirective(working, ActiveBuffer(), mStart, mLen))
                                return DirectiveBoundaryError();
                            replacement = FormatStructuralReplacement(working, mStart, mLen, replacement, clsStart, clsLen);
                            if (applySequentially)
                            {
                                working = working.Remove(mStart, mLen).Insert(mStart, replacement);
                                appliedCount++;
                            }
                            else
                            {
                                replacements.Add((mStart, mLen, replacement));
                            }
                            break;
                        }

                        case "delete_method":
                        {
                            string className = op.Value<string>("className");
                            string methodName = op.Value<string>("methodName");
                            string returnType = op.Value<string>("returnType");
                            string parametersSignature = op.Value<string>("parametersSignature");
                            string attributesContains = op.Value<string>("attributesContains");

                            if (string.IsNullOrWhiteSpace(className))
                                return new ErrorResponse("delete_method requires 'className'.");
                            if (string.IsNullOrWhiteSpace(methodName))
                                return new ErrorResponse("delete_method requires 'methodName'.");

                            if (!TryComputeClassSpan(ActiveBuffer(), className, ns, out var clsStart, out var clsLen, out var whyClass))
                                return new ErrorResponse($"delete_method failed to locate class: {whyClass}");

                            if (
                                !TryComputeMethodSpan(
                                    ActiveBuffer(),
                                    clsStart,
                                    clsLen,
                                    methodName,
                                    returnType,
                                    parametersSignature,
                                    attributesContains,
                                    out var mStart,
                                    out var mLen,
                                    out var whyMethod
                                )
                            )
                            {
                                bool hasDependentInsert = edits.Any(j =>
                                    j is JObject jo
                                    && string.Equals(jo.Value<string>("className"), className, StringComparison.Ordinal)
                                    && string.Equals(jo.Value<string>("methodName"), methodName, StringComparison.Ordinal)
                                    && ((jo.Value<string>("mode") ?? jo.Value<string>("op") ?? string.Empty).ToLowerInvariant() == "insert_method")
                                );
                                string hint =
                                    hasDependentInsert && !applySequentially
                                        ? " Hint: This batch inserts this method. Use options.applyMode='sequential' or split into separate calls."
                                        : string.Empty;
                                return new ErrorResponse($"delete_method failed: {whyMethod}.{hint}");
                            }

                            if (DeclarationCrossesDirective(working, ActiveBuffer(), mStart, mLen))
                                return DirectiveBoundaryError();
                            if (applySequentially)
                            {
                                working = working.Remove(mStart, mLen);
                                appliedCount++;
                            }
                            else
                            {
                                replacements.Add((mStart, mLen, string.Empty));
                            }
                            break;
                        }

                        case "insert_method":
                        {
                            string className = op.Value<string>("className");
                            string position = ToolParams.Choice(op["position"], "position", "end", "start", "end", "before", "after");
                            string afterMethodName = op.Value<string>("afterMethodName");
                            string afterReturnType = op.Value<string>("afterReturnType");
                            string afterParameters = op.Value<string>("afterParametersSignature");
                            string afterAttributesContains = op.Value<string>("afterAttributesContains");
                            string snippet = ExtractReplacement(op);
                            // Harden: refuse empty replacement for inserts
                            if (snippet == null || snippet.Trim().Length == 0)
                                return new ErrorResponse("insert_method requires a non-empty 'replacement' text.");

                            if (string.IsNullOrWhiteSpace(className))
                                return new ErrorResponse("insert_method requires 'className'.");
                            if (snippet == null)
                                return new ErrorResponse("insert_method requires 'replacement' (inline or base64) containing a full method declaration.");

                            if (!TryComputeClassSpan(ActiveBuffer(), className, ns, out var clsStart, out var clsLen, out var whyClass))
                                return new ErrorResponse($"insert_method failed to locate class: {whyClass}");

                            if (position == "after" || position == "before")
                            {
                                if (position == "before")
                                {
                                    afterMethodName = op.Value<string>("beforeMethodName");
                                    afterReturnType = afterParameters = afterAttributesContains = null;
                                }
                                if (string.IsNullOrEmpty(afterMethodName))
                                    return new ErrorResponse($"insert_method with position='{position}' requires '{position}MethodName'.");
                                if (
                                    !TryComputeMethodSpan(
                                        ActiveBuffer(),
                                        clsStart,
                                        clsLen,
                                        afterMethodName,
                                        afterReturnType,
                                        afterParameters,
                                        afterAttributesContains,
                                        out var aStart,
                                        out var aLen,
                                        out var whyAfter
                                    )
                                )
                                    return new ErrorResponse($"insert_method(after) failed to locate anchor method: {whyAfter}");
                                int insAt = position == "after" ? aStart + aLen : aStart;
                                if (position == "before" && DeclarationCrossesDirective(working, ActiveBuffer(), aStart, aLen))
                                    return DirectiveBoundaryError();
                                if (position == "before")
                                    insAt = BeforeMethodTrivia(working, clsStart, insAt);
                                string text = FormatMethodInsertion(working, clsStart, clsLen, ref insAt, snippet);
                                if (applySequentially)
                                {
                                    working = working.Insert(insAt, text);
                                    appliedCount++;
                                }
                                else
                                {
                                    QueueStructuralInsertion(replacements, structuralInsertions, insAt, text);
                                }
                            }
                            else if (!TryFindClassInsertionPoint(ActiveBuffer(), clsStart, clsLen, position, out var insAt, out var whyIns))
                                return new ErrorResponse($"insert_method failed: {whyIns}");
                            else
                            {
                                string text = FormatMethodInsertion(working, clsStart, clsLen, ref insAt, snippet);
                                if (applySequentially)
                                {
                                    working = working.Insert(insAt, text);
                                    appliedCount++;
                                }
                                else
                                {
                                    QueueStructuralInsertion(replacements, structuralInsertions, insAt, text);
                                }
                            }
                            break;
                        }

                        case "anchor_insert":
                        {
                            string anchor = op.Value<string>("anchor");
                            string position = ToolParams.Choice(op["position"], "position", "before", "before", "after");
                            string text = op.Value<string>("text") ?? ExtractReplacement(op);
                            if (string.IsNullOrWhiteSpace(anchor))
                                return new ErrorResponse("anchor_insert requires 'anchor' (regex).");
                            if (string.IsNullOrEmpty(text))
                                return new ErrorResponse("anchor_insert requires non-empty 'text'.");

                            try
                            {
                                var m = anchors.Find(working, anchor);
                                if (m == null)
                                    return new ErrorResponse($"anchor_insert: anchor not found: {anchor}");
                                int insAt = position == "after" ? m.Index + m.Length : m.Index;
                                string norm = text;
                                if (applySequentially)
                                {
                                    working = working.Insert(insAt, norm);
                                    appliedCount++;
                                }
                                else
                                {
                                    replacements.Add((insAt, 0, norm));
                                }
                            }
                            catch (Exception ex)
                            {
                                return new ErrorResponse($"anchor_insert failed: {ex.Message}");
                            }
                            break;
                        }

                        case "anchor_delete":
                        {
                            string anchor = op.Value<string>("anchor");
                            if (string.IsNullOrWhiteSpace(anchor))
                                return new ErrorResponse("anchor_delete requires 'anchor' (regex).");
                            try
                            {
                                var m = anchors.Find(working, anchor);
                                if (m == null)
                                    return new ErrorResponse($"anchor_delete: anchor not found: {anchor}");
                                int delAt = m.Index;
                                int delLen = m.Length;
                                if (applySequentially)
                                {
                                    working = working.Remove(delAt, delLen);
                                    appliedCount++;
                                }
                                else
                                {
                                    replacements.Add((delAt, delLen, string.Empty));
                                }
                            }
                            catch (Exception ex)
                            {
                                return new ErrorResponse($"anchor_delete failed: {ex.Message}");
                            }
                            break;
                        }

                        case "anchor_replace":
                        {
                            string anchor = op.Value<string>("anchor");
                            string replacement = AnchorReplacement(op);
                            if (replacement == null)
                                return new ErrorResponse("invalid_edit", "anchor_replace requires an explicit replacement.");
                            if (string.IsNullOrWhiteSpace(anchor))
                                return new ErrorResponse("anchor_replace requires 'anchor' (regex).");
                            try
                            {
                                var m = anchors.Find(working, anchor);
                                if (m == null)
                                    return new ErrorResponse($"anchor_replace: anchor not found: {anchor}");
                                int at = m.Index;
                                int len = m.Length;
                                string norm = replacement;
                                if (applySequentially)
                                {
                                    working = working.Remove(at, len).Insert(at, norm);
                                    appliedCount++;
                                }
                                else
                                {
                                    replacements.Add((at, len, norm));
                                }
                            }
                            catch (Exception ex)
                            {
                                return new ErrorResponse($"anchor_replace failed: {ex.Message}");
                            }
                            break;
                        }

                        default:
                            return new ErrorResponse(
                                $"Unknown edit mode: '{mode}'. Allowed: replace_class, delete_class, replace_method, delete_method, insert_method, anchor_insert, anchor_delete, anchor_replace."
                            );
                    }
                }

                if (!applySequentially)
                {
                    if (HasOverlaps(replacements))
                    {
                        var ordered = replacements.OrderByDescending(r => r.start).ThenByDescending(r => r.length > 0).ToList();
                        for (int i = 1; i < ordered.Count; i++)
                        {
                            if (ordered[i].start + ordered[i].length > ordered[i - 1].start)
                            {
                                var conflict = new[]
                                {
                                    new
                                    {
                                        startA = ordered[i].start,
                                        endA = ordered[i].start + ordered[i].length,
                                        startB = ordered[i - 1].start,
                                        endB = ordered[i - 1].start + ordered[i - 1].length,
                                    },
                                };
                                return new ErrorResponse(
                                    "overlap",
                                    new
                                    {
                                        status = "overlap",
                                        conflicts = conflict,
                                        hint = "Sort ranges descending by start and compute from the same snapshot.",
                                    }
                                );
                            }
                        }
                        return new ErrorResponse("overlap", new { status = "overlap" });
                    }

                    // Same tie order as ApplyTextEdits: equal-position inserts read in request order.
                    working = AssembleEdits(working, replacements.OrderBy(item => item.start).ThenBy(item => item.length > 0));
                    appliedCount = replacements.Count;
                }

                if (computeOnly)
                    return new SuccessResponse("Computed structured buffer without final validation or writing.", new { new_contents = working });

                // Guard against structural imbalance before validation
                if (!CheckBalancedDelimiters(ActiveBuffer(), out int lineBal, out char expectedBal))
                    return new ErrorResponse(
                        "unbalanced_braces",
                        new
                        {
                            status = "unbalanced_braces",
                            line = lineBal,
                            expected = expectedBal.ToString(),
                        }
                    );

                // No-op guard for structured edits: if text unchanged, return explicit no-op
                if (string.Equals(working, original, StringComparison.Ordinal))
                {
                    if (preview)
                        return ScriptPreviewResponse(fullPath, relativePath, original, working, 0);
                    var sameSha = ComputeSha256(original);
                    return new SuccessResponse(
                        $"No-op: contents unchanged for '{relativePath}'.",
                        new
                        {
                            path = relativePath,
                            uri = ScriptUri(relativePath),
                            editsApplied = 0,
                            no_op = true,
                            sha256 = sameSha,
                            evidence = new { reason = "identical_content" },
                        }
                    );
                }

                // Validate result using override from options if provided; otherwise GUI strictness
                var level = GetValidationLevelFromGUI();
                try
                {
                    var validateOpt = options?["validate"]?.ToString()?.ToLowerInvariant();
                    if (!string.IsNullOrEmpty(validateOpt))
                    {
                        level = validateOpt switch
                        {
                            "basic" => ValidationLevel.Basic,
                            "standard" => ValidationLevel.Standard,
                            "comprehensive" => ValidationLevel.Comprehensive,
                            "strict" => ValidationLevel.Strict,
                            _ => level,
                        };
                    }
                }
                catch { /* ignore option parsing issues */ }
                if (!ValidateScriptSyntax(working, level, out var errors, editContext))
                    return new ErrorResponse("validation_failed", new { status = "validation_failed", diagnostics = errors ?? Array.Empty<string>() });
                else if (errors != null && errors.Length > 0)
                    McpLog.Warn($"Script validation warnings for {name}:\n" + string.Join("\n", errors));

                // Atomic write with backup; schedule refresh
                if (preview)
                    return ScriptPreviewResponse(fullPath, relativePath, original, working, appliedCount);
                // Decide refresh behavior
                string refreshMode = options?["refresh"]?.ToString()?.ToLowerInvariant();
                bool immediate = refreshMode == "immediate" || refreshMode == "sync";

                // Persist changes atomically (no BOM), then compute/return new file SHA
                WriteScriptFile(fullPath, working, overwrite: true, expectedDigest: originalDigest);

                var newSha = ComputeSha256(working);
                var ok = new SuccessResponse(
                    $"Applied {appliedCount} structured edit(s) to '{relativePath}'.",
                    new
                    {
                        path = relativePath,
                        uri = ScriptUri(relativePath),
                        editsApplied = appliedCount,
                        source_saved = true,
                        scheduledRefresh = !immediate,
                        sha256 = newSha,
                        bytes_sha256 = newSha,
                    }
                );

                try
                {
                    if (immediate)
                    {
                        McpLog.Info($"[ManageScript] EditScript: immediate refresh for '{relativePath}'", always: false);
                        ManageScriptRefreshHelpers.ImportAndRequestCompile(relativePath);
                    }
                    else
                    {
                        ManageScriptRefreshHelpers.ScheduleScriptRefresh(relativePath);
                    }
                }
                catch (Exception ex)
                {
                    return SavedScriptRefreshFailure(relativePath, newSha, appliedCount, immediate, ex);
                }
                return ok;
            }
            catch (Exception ex)
            {
                return new ErrorResponse($"Edit failed: {ex.Message}");
            }
        }

        private static SuccessResponse SavedScriptRefreshFailure(string path, string sha256, int? editsApplied, bool immediate, Exception error)
        {
            return new SuccessResponse(
                "Script source saved. The refresh follow-up needs attention.",
                new
                {
                    path,
                    uri = ScriptUri(path),
                    source_saved = true,
                    applied = true,
                    editsApplied,
                    sha256,
                    bytes_sha256 = sha256,
                    scheduledRefresh = (bool?)null,
                    failed_stage = immediate ? "import_and_compile" : "schedule_refresh",
                    refresh_attempted = true,
                    refresh_status = "failed",
                    refresh_confirmation = "unknown",
                    refresh_error = error.Message.Substring(0, Math.Min(512, error.Message.Length)),
                    recovery = "Inspect the saved source and Editor import/compile state. Do not replay edits; request refresh separately if needed.",
                }
            );
        }

        private static bool HasOverlaps(IEnumerable<(int start, int length, string text)> list)
        {
            // At one start an insert precedes the replacement, matching the apply order.
            var arr = list.OrderBy(x => x.start).ThenBy(x => x.length > 0).ToArray();
            for (int i = 1; i < arr.Length; i++)
            {
                if (arr[i - 1].start + arr[i - 1].length > arr[i].start)
                    return true;
            }
            return false;
        }

        private static string AnchorReplacement(JObject op) =>
            op.Value<string>("text")
            ?? op.Value<string>("replacement")
            ?? (op.Value<string>("replacementBase64") == string.Empty ? string.Empty : ExtractReplacement(op));

        private static string ExtractReplacement(JObject op)
        {
            var inline = op.Value<string>("replacement");
            if (!string.IsNullOrEmpty(inline))
                return inline;

            var b64 = op.Value<string>("replacementBase64");
            if (!string.IsNullOrEmpty(b64))
            {
                try
                {
                    return DecodeBase64(b64);
                }
                catch
                {
                    return null;
                }
            }
            return null;
        }

        // Formatting is limited to structural snippets. Literal operations never use these helpers.
        private static bool[] ProtectedLiteralBytes(string text, bool literalsOnly = true)
        {
            var protectedBytes = new bool[text.Length];
            var lexer = new CSharpLexer(text);
            while (lexer.Position < text.Length)
            {
                int start = lexer.Position;
                if (!lexer.Advance(out _))
                    break;
                char c = text[start];
                if (lexer.InNonCode && (!literalsOnly || (lexer.Position > start + 1 && (c == '"' || c == '\'' || c == '@' || c == '$'))))
                    for (int i = start; i < Math.Min(text.Length, lexer.Position); i++)
                        protectedBytes[i] = true;
            }
            return protectedBytes;
        }

        private static IEnumerable<(int start, int end, int next)> FormattingLines(string text)
        {
            for (int start = 0; start < text.Length; )
            {
                int end = start;
                while (end < text.Length && text[end] != '\r' && text[end] != '\n')
                    end++;
                int next = end;
                if (next < text.Length && text[next++] == '\r' && next < text.Length && text[next] == '\n')
                    next++;
                yield return (start, end, next);
                start = next;
            }
        }

        private static string LineIndent(string text, int start)
        {
            int end = start;
            while (end < text.Length && (text[end] == ' ' || text[end] == '\t'))
                end++;
            return text.Substring(start, end - start);
        }

        private static string FormattingBaseIndent(string text, bool[] protectedBytes)
        {
            foreach (var line in FormattingLines(text))
            {
                string indent = LineIndent(text, line.start);
                int token = line.start + indent.Length;
                if (token < line.end && !protectedBytes[line.start] && text[token] != '#')
                    return indent;
            }
            return string.Empty;
        }

        private static string FormattingIndentUnit(string text, bool[] protectedBytes, bool includeZero = true)
        {
            var nonCode = ProtectedLiteralBytes(text, literalsOnly: false);
            var indents = new HashSet<string>();
            if (includeZero)
                indents.Add(string.Empty);
            foreach (var line in FormattingLines(text))
            {
                string indent = LineIndent(text, line.start);
                int token = line.start + indent.Length;
                if (token < line.end && !protectedBytes[line.start] && !nonCode[token] && text[token] != '#')
                    indents.Add(indent);
            }
            string unit = null;
            string outer = includeZero ? string.Empty : FormattingBaseIndent(text, protectedBytes);
            foreach (string inner in indents)
                if (inner.Length > outer.Length && inner.StartsWith(outer, StringComparison.Ordinal))
                {
                    // Compare to the declaration base, not differences between deeper
                    // aligned expressions (e.g. a six-space initializer under a four-space body).
                    string delta = inner.Substring(outer.Length);
                    if (unit == null || delta.Length < unit.Length)
                        unit = delta;
                }
            return unit;
        }

        private static string LocalFormattingNewline(string source, int position)
        {
            // The closest source boundary wins, including mixed-EOL files.
            var protectedBytes = ProtectedLiteralBytes(source);
            string newline = "\n";
            int closest = int.MaxValue;
            foreach (var line in FormattingLines(source))
            {
                int distance = Math.Abs(line.end - position);
                if (line.end < source.Length && !protectedBytes[line.end] && distance < closest)
                {
                    closest = distance;
                    newline = source.Substring(line.end, line.next - line.end);
                }
            }
            return newline;
        }

        private static string FormatStructuralSnippet(string snippet, string indent, string unit, string newline)
        {
            var protectedBytes = ProtectedLiteralBytes(snippet);
            string baseIndent = FormattingBaseIndent(snippet, protectedBytes);
            string snippetUnit = FormattingIndentUnit(snippet, protectedBytes, includeZero: false);
            // Only completely flat snippets need brace-based indentation. Existing relative
            // alignment is otherwise retained, rather than reformatted.
            var nonCode = snippetUnit == null ? ProtectedLiteralBytes(snippet, literalsOnly: false) : null;
            int braceDepth = 0;
            var result = new System.Text.StringBuilder(snippet.Length);
            var lines = FormattingLines(snippet).ToList();
            int first = 0;
            while (
                first < lines.Count
                && string.IsNullOrWhiteSpace(snippet.Substring(lines[first].start, lines[first].end - lines[first].start))
                && !protectedBytes[lines[first].start]
            )
                first++;
            int last = snippet.Length;
            while (last > 0 && char.IsWhiteSpace(snippet[last - 1]) && !protectedBytes[last - 1])
                last--;
            foreach (var line in lines.Skip(first))
            {
                if (line.start >= last)
                    break;
                int end = Math.Min(line.end, last);
                if (protectedBytes[line.start])
                    result.Append(snippet, line.start, end - line.start);
                else
                {
                    string leading = LineIndent(snippet, line.start);
                    int token = line.start + leading.Length;
                    if (token < end && snippet[token] != '#' && leading.StartsWith(baseIndent, StringComparison.Ordinal))
                    {
                        string relative = leading.Substring(baseIndent.Length);
                        result.Append(indent);
                        if (snippetUnit == null)
                        {
                            int closing = 0;
                            while (token + closing < end && snippet[token + closing] == '}' && !nonCode[token + closing])
                                closing++;
                            for (int depth = 0; depth < Math.Max(0, braceDepth - closing); depth++)
                                result.Append(unit);
                        }
                        else
                            while (relative.StartsWith(snippetUnit, StringComparison.Ordinal))
                            {
                                result.Append(unit);
                                relative = relative.Substring(snippetUnit.Length);
                            }
                        result.Append(relative).Append(snippet, token, end - token);
                    }
                    else
                        result.Append(snippet, line.start, end - line.start);
                }
                if (nonCode != null)
                {
                    int token = line.start + LineIndent(snippet, line.start).Length;
                    if (token < end && snippet[token] != '#')
                        for (int i = line.start; i < end; i++)
                            if (!nonCode[i])
                            {
                                if (snippet[i] == '{')
                                    braceDepth++;
                                else if (snippet[i] == '}')
                                    braceDepth = Math.Max(0, braceDepth - 1);
                            }
                }
                if (line.end < last)
                {
                    if (protectedBytes[line.end])
                        result.Append(snippet, line.end, line.next - line.end);
                    else
                        result.Append(newline);
                }
            }
            return result.ToString();
        }

        private static string FormatStructuralReplacement(string source, int start, int length, string snippet, int contextStart = -1, int contextLength = 0)
        {
            string old = source.Substring(start, length);
            var protectedBytes = ProtectedLiteralBytes(old);
            string indent = FormattingBaseIndent(old, protectedBytes);
            string context = contextStart >= 0 ? source.Substring(contextStart, contextLength) : old;
            string unit = FormattingIndentUnit(context, ProtectedLiteralBytes(context), includeZero: false)
                ?? FormattingIndentUnit(source, ProtectedLiteralBytes(source))
                ?? "    ";
            int first = 0;
            foreach (var line in FormattingLines(old))
            {
                if (!string.IsNullOrWhiteSpace(old.Substring(line.start, line.end - line.start)))
                    break;
                first = line.next;
            }
            int last = old.Length;
            while (last > first && char.IsWhiteSpace(old[last - 1]) && !protectedBytes[last - 1])
                last--;
            return old.Substring(0, first) + FormatStructuralSnippet(snippet, indent, unit, LocalFormattingNewline(source, start)) + old.Substring(last);
        }

        private static int BeforeMethodTrivia(string source, int classStart, int position)
        {
            int originalPosition = position;
            bool block = false;
            while (position > classStart)
            {
                int end = position;
                if (end > 0 && source[end - 1] == '\n')
                    end--;
                if (end > 0 && source[end - 1] == '\r')
                    end--;
                int start = end;
                while (start > classStart && source[start - 1] != '\r' && source[start - 1] != '\n')
                    start--;
                string line = source.Substring(start, end - start).Trim();
                if (line.EndsWith("*/", StringComparison.Ordinal))
                    block = true;
                if (!block && !line.StartsWith("//", StringComparison.Ordinal))
                    break;
                int opening = line.IndexOf("/*", StringComparison.Ordinal);
                if (block && opening >= 0)
                {
                    if (!string.IsNullOrWhiteSpace(line.Substring(0, opening)))
                        return originalPosition;
                    block = false;
                }
                position = start;
            }
            return block ? originalPosition : position;
        }

        private static void QueueStructuralInsertion(
            List<(int start, int length, string text)> replacements,
            HashSet<int> structuralInsertions,
            int position,
            string text
        )
        {
            // Equal-position inserts appear in request order. A line break needed against the original
            // prefix belongs only to the first snippet, so a later snippet at that position drops its own.
            bool follows = false;
            for (int i = 0; i < replacements.Count && !follows; i++)
                follows = structuralInsertions.Contains(i) && replacements[i].start == position;
            if (follows)
            {
                int prefix =
                    text.StartsWith("\r\n", StringComparison.Ordinal) ? 2
                    : text.StartsWith("\r", StringComparison.Ordinal) || text.StartsWith("\n", StringComparison.Ordinal) ? 1
                    : 0;
                text = text.Substring(prefix);
            }
            structuralInsertions.Add(replacements.Count);
            replacements.Add((position, 0, text));
        }

        private static string FormatMethodInsertion(string source, int classStart, int classLength, ref int insertAt, string snippet)
        {
            string classText = source.Substring(classStart, classLength);
            var protectedBytes = ProtectedLiteralBytes(classText);
            string classIndent = FormattingBaseIndent(classText, protectedBytes);
            string unit = FormattingIndentUnit(classText, protectedBytes, includeZero: false)
                ?? FormattingIndentUnit(source, ProtectedLiteralBytes(source))
                ?? "    ";
            int lineStart = insertAt;
            while (lineStart > 0 && source[lineStart - 1] != '\r' && source[lineStart - 1] != '\n')
                lineStart--;
            if (source.Substring(lineStart, insertAt - lineStart).All(c => c == ' ' || c == '\t'))
                insertAt = lineStart;
            else
            {
                int end = insertAt;
                while (end < source.Length && (source[end] == ' ' || source[end] == '\t'))
                    end++;
                if (end + 1 < source.Length && source[end] == '/' && source[end + 1] == '/')
                    while (end < source.Length && source[end] != '\r' && source[end] != '\n')
                        end++;
                if (end < source.Length && (source[end] == '\r' || source[end] == '\n'))
                {
                    insertAt = end + 1;
                    if (source[end] == '\r' && insertAt < source.Length && source[insertAt] == '\n')
                        insertAt++;
                }
            }
            string newline = LocalFormattingNewline(source, insertAt);
            string text = FormatStructuralSnippet(snippet, classIndent + unit, unit, newline);
            string before = insertAt > 0 && source[insertAt - 1] != '\n' && source[insertAt - 1] != '\r' ? newline : string.Empty;
            return before + text + newline;
        }

        private static ErrorResponse ValidateReplacementSnippet(string snippet, bool replacesClass, string className, ScriptValidationContext context)
        {
            string active = ActiveStructuralSource(snippet, context);
            if (!CheckBalancedDelimiters(active, out int line, out char expected))
                return new ErrorResponse(
                    "unbalanced_braces",
                    new
                    {
                        status = "unbalanced_braces",
                        line,
                        expected = expected.ToString(),
                    }
                );
            if (replacesClass && !ValidateClassSnippet(active, className, out string classError))
                return new ErrorResponse("invalid_edit", $"Replacement snippet invalid: {classError}");
            return null;
        }

        private static bool ValidateClassSnippet(string snippet, string expectedName, out string err)
        {
#if USE_ROSLYN
            try
            {
                var tree = CSharpSyntaxTree.ParseText(snippet);
                var root = tree.GetRoot();
                var classes = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>().ToList();
                if (classes.Count != 1)
                {
                    err = "snippet must contain exactly one class declaration";
                    return false;
                }
                // Optional: enforce expected name
                // if (classes[0].Identifier.ValueText != expectedName) { err = $"snippet declares '{classes[0].Identifier.ValueText}', expected '{expectedName}'"; return false; }
                err = null;
                return true;
            }
            catch (Exception ex)
            {
                err = ex.Message;
                return false;
            }
#else
            if (string.IsNullOrWhiteSpace(snippet) || !snippet.Contains("class "))
            {
                err = "no 'class' keyword found in snippet";
                return false;
            }
            err = null;
            return true;
#endif
        }

        private static bool TryComputeClassSpan(string source, string className, string ns, out int start, out int length, out string why)
        {
#if USE_ROSLYN
            try
            {
                var tree = CSharpSyntaxTree.ParseText(source);
                var root = tree.GetRoot();
                var classes = root.DescendantNodes()
                    .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax>()
                    .Where(c => c.Identifier.ValueText == className);

                if (!string.IsNullOrEmpty(ns))
                {
                    classes = classes.Where(c => GetDeclaringNamespace(c) == ns);
                }

                var list = classes.ToList();
                if (list.Count == 0)
                {
                    start = length = 0;
                    why = $"class '{className}' not found" + (ns != null ? $" in namespace '{ns}'" : "");
                    return false;
                }
                if (list.Count > 1)
                {
                    start = length = 0;
                    why = $"class '{className}' matched {list.Count} declarations (partial/nested?). Disambiguate.";
                    return false;
                }

                var cls = list[0];
                start = WithLineIndent(source, cls.SpanStart);
                length = cls.Span.End - start;
                why = null;
                return true;
            }
            catch
            {
                // fall back below
            }
#endif
            return TryComputeClassSpanBalanced(source, className, ns, out start, out length, out why);
        }

#if USE_ROSLYN
        private static string GetDeclaringNamespace(SyntaxNode declaration)
        {
            // Block and file-scoped declarations both own a namespace token and a name node.
            var names = declaration
                .Ancestors()
                .Where(node => node.ChildTokens().Any(token => token.IsKind(SyntaxKind.NamespaceKeyword)))
                .SelectMany(node => node.ChildNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.NameSyntax>())
                .Select(name => string.Concat(name.DescendantTokens().Select(token => token.ValueText)))
                .Reverse();
            return string.Join(".", names);
        }
#endif

        private const string Identifier = @"@?[\p{L}_]\w*";
        private const string NamespaceDeclaration = @"(?<![\w@])namespace\s+(?<namespace>" + Identifier + @"(?:\s*\.\s*" + Identifier + @")*)\s*";
        private const string ClassModifiers = "public|private|protected|internal|abstract|sealed|static|partial|unsafe|new|file";

        private static readonly Regex DeclarationScopes = new Regex(
            NamespaceDeclaration + @"(?<scope>[{;])" + @"|(?<![\w@])(?:(?:" + ClassModifiers + @")\s+)*class\s+(?<class>" + Identifier + @")|[{}]",
            RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(2)
        );

        // Preserve UTF-16 offsets so every match can be applied to the original source.
        private static string StructuralCode(string source)
        {
            var code = source.ToCharArray();
            var lexer = new CSharpLexer(source);
            int start = 0;
            while (lexer.Advance(out char c))
            {
                if (!lexer.InNonCode && c == '#')
                    lexer.SkipDirectiveLine();
                if (lexer.InNonCode || c == '#')
                    for (int i = start; i < lexer.Position; i++)
                        if (!IsLineTerminator(code[i]))
                            code[i] = ' ';
                start = lexer.Position;
            }
            return new string(code);
        }

        private static int WithLineIndent(string source, int start)
        {
            int i = start;
            while (i > 0 && IsDirectiveIndent(source[i - 1]))
                i--;
            return i == 0 || IsLineTerminator(source[i - 1]) ? i : start;
        }

        private static int BeforeClassDocumentation(string source, int start)
        {
            int position = start;
            while (position > 0)
            {
                int end = position;
                while (end > 0 && (source[end - 1] == ' ' || source[end - 1] == '\t'))
                    end--;
                if (end > 0 && source[end - 1] == '\n')
                    end--;
                if (end > 0 && source[end - 1] == '\r')
                    end--;
                int line = end;
                while (line > 0 && source[line - 1] != '\r' && source[line - 1] != '\n')
                    line--;
                string previous = source.Substring(line, end - line).Trim();
                if (previous.StartsWith("///", StringComparison.Ordinal) && !previous.StartsWith("////", StringComparison.Ordinal))
                    position = line;
                else if (previous.EndsWith("*/", StringComparison.Ordinal))
                {
                    int open = source.LastIndexOf("/*", end - 1, StringComparison.Ordinal);
                    if (open < 0 || open + 3 >= end || source[open + 2] != '*' || source[open + 3] == '*')
                        break;
                    position = WithLineIndent(source, open);
                }
                else
                    break;
            }
            return position;
        }

        private static string FormatClassReplacement(string source, ref int start, ref int length, string snippet)
        {
            string formatted = FormatStructuralReplacement(source, start, length, snippet);
            string originalCode = StructuralCode(source.Substring(start, length));
            int declaration = SkipWhitespace(originalCode, 0);
            while (declaration < originalCode.Length && originalCode[declaration] == '[')
                declaration = SkipWhitespace(originalCode, AfterDelimited(originalCode, declaration, ']'));
            string newCode = StructuralCode(formatted);
            int first = SkipWhitespace(newCode, 0);
            int firstLine = WithLineIndent(formatted, first);
            // Omitted metadata stays attached. A supplied attribute list or XML comment replaces its counterpart.
            if (first < newCode.Length && newCode[first] != '[' && originalCode.TrimStart().StartsWith("[", StringComparison.Ordinal))
                formatted = formatted.Insert(firstLine, source.Substring(start, WithLineIndent(originalCode, declaration)));
            if (BeforeClassDocumentation(formatted, firstLine) < firstLine)
            {
                int docs = BeforeClassDocumentation(source, start);
                length += start - docs;
                start = docs;
            }
            return formatted;
        }

        private static int AfterDelimited(string code, int open, char close)
        {
            int depth = 1;
            for (int i = open + 1; i < code.Length; i++)
            {
                if (code[i] == code[open])
                    depth++;
                else if (code[i] == close && --depth == 0)
                    return i + 1;
            }
            return code.Length + 1;
        }

        // Skip attributes and parameter lists, which can contain nested initializer braces.
        private static int HeaderEnd(string code, int start)
        {
            for (int i = start; i < code.Length; i++)
                switch (code[i])
                {
                    case '(':
                        i = AfterDelimited(code, i, ')') - 1;
                        break;
                    case '[':
                        i = AfterDelimited(code, i, ']') - 1;
                        break;
                    case '{':
                    case '}':
                    case ';':
                    case '=':
                        return i;
                }
            return code.Length;
        }

        private static bool TryComputeClassSpanBalanced(string source, string className, string ns, out int start, out int length, out string why)
        {
            start = length = 0;
            string code = StructuralCode(source);
            string owner = "";
            var namespaces = new Stack<(int depth, string parent)>();
            int depth = 0;
            Match selected = null;
            for (Match token = DeclarationScopes.Match(code); token.Success; token = token.NextMatch())
            {
                if (token.Groups["namespace"].Success)
                {
                    if (token.Groups["scope"].Value == "{")
                        namespaces.Push((++depth, owner));
                    string name = Regex.Replace(token.Groups["namespace"].Value, @"[\s@]+", "");
                    owner = owner.Length == 0 ? name : owner + "." + name;
                }
                else if (token.Groups["class"].Success)
                {
                    if (token.Groups["class"].Value.TrimStart('@') != className || (!string.IsNullOrEmpty(ns) && owner != ns))
                        continue;
                    if (selected != null)
                    {
                        why = $"class '{className}' matched multiple declarations. Disambiguate.";
                        return false;
                    }
                    selected = token;
                }
                else if (code[token.Index] == '{')
                    depth++;
                else
                {
                    if (namespaces.Count > 0 && namespaces.Peek().depth == depth)
                        owner = namespaces.Pop().parent;
                    depth--;
                }
            }
            if (selected == null)
            {
                why = $"class '{className}' not found" + (string.IsNullOrEmpty(ns) ? "" : $" in namespace '{ns}'");
                return false;
            }

            int open = HeaderEnd(code, selected.Index + selected.Length);
            if (open >= code.Length || code[open] != '{')
            {
                why = "no opening brace after class header";
                return false;
            }
            int end = AfterDelimited(code, open, '}');
            if (end > code.Length)
            {
                why = "unterminated class block";
                return false;
            }
            start = WithLineIndent(source, BeforeClassAttributes(code, selected.Index));
            length = end - start;
            why = null;
            return true;
        }

        private static int BeforeClassAttributes(string code, int declarationStart)
        {
            for (int i = declarationStart - 1; i >= 0; i--)
            {
                if (char.IsWhiteSpace(code[i]))
                    continue;
                if (code[i] != ']')
                    break;
                int lastBracket = i;
                int brackets = 1;
                while (i > 0 && brackets > 0)
                {
                    i--;
                    if (code[i] == ']')
                        brackets++;
                    else if (code[i] == '[')
                        brackets--;
                }
                if (brackets != 0 || Regex.IsMatch(code.Substring(i, lastBracket - i), @"^\[\s*(?:assembly|module)\s*:"))
                    break;
                declarationStart = i;
            }
            return declarationStart;
        }

        private static ErrorResponse DirectiveBoundaryError() =>
            new ErrorResponse("conditional_declaration", "The selected declaration crosses a directive boundary. Use explicit text ranges.");

        private static readonly Regex ConditionalDirective = new Regex(
            @"(?<![^\r\n\u0085\u2028\u2029])[\p{Zs}\t\v\f]*(?<marker>#)[\p{Zs}\t\v\f]*(?<kind>if|elif|else|endif|region|endregion)\b",
            RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(2)
        );

        private static bool DeclarationCrossesDirective(string source, string active, int start, int length)
        {
            if (ReferenceEquals(source, active))
                return false;
            // An inactive attribute is absent from the syntax tree but still owns this declaration in another configuration.
            string code = StructuralCode(source);
            if (ConditionalAttributeCanPrecede(source, active, code, start))
                return true;
            int open = HeaderEnd(StructuralCode(active.Substring(start, length)), 0);
            string header = source.Substring(start, open);
            if (header.IndexOf('#') >= 0 && header != ValidationDirectiveText(header))
                return true;
            // Alternative declaration headers can share a body after #endif. A contiguous edit would consume its sibling.
            int conditionals = 0,
                regions = 0;
            for (Match match = ConditionalDirective.Match(source, start, length); match.Success; match = match.NextMatch())
            {
                if (active[match.Groups["marker"].Index] == '#')
                    continue;
                switch (match.Groups["kind"].Value)
                {
                    case "if":
                        conditionals++;
                        break;
                    case "endif":
                        if (--conditionals < 0)
                            return true;
                        break;
                    case "else":
                    case "elif":
                        if (conditionals == 0)
                            return true;
                        break;
                    case "region":
                        regions++;
                        break;
                    case "endregion":
                        if (--regions < 0)
                            return true;
                        break;
                }
            }
            return conditionals != 0 || regions != 0;
        }

        // Track whether any arm can leave an attribute waiting for this declaration. Each sibling arm
        // starts with the same incoming state; a complete intervening declaration consumes that state.
        private static bool ConditionalAttributeCanPrecede(string source, string active, string code, int start)
        {
            var groups = new Stack<(bool incoming, bool earlierArms, bool hasElse)>();
            bool pending = false;
            int segment = 0;
            for (Match directive = ConditionalDirective.Match(source, 0, start); directive.Success; directive = directive.NextMatch())
            {
                if (active[directive.Groups["marker"].Index] == '#')
                    continue;
                pending = AttributeAtEnd(segment, directive.Index, pending);
                segment = directive.Index + directive.Length;
                switch (directive.Groups["kind"].Value)
                {
                    case "if":
                        groups.Push((pending, false, false));
                        break;
                    case "elif":
                    case "else":
                        if (groups.Count > 0)
                        {
                            var group = groups.Pop();
                            groups.Push((group.incoming, group.earlierArms || pending, directive.Groups["kind"].Value == "else"));
                            pending = group.incoming;
                        }
                        break;
                    case "endif":
                        if (groups.Count > 0)
                        {
                            var group = groups.Pop();
                            pending |= group.earlierArms || (!group.hasElse && group.incoming);
                        }
                        break;
                }
            }
            return AttributeAtEnd(segment, start, pending);

            bool AttributeAtEnd(int first, int end, bool incoming)
            {
                while (end > first && char.IsWhiteSpace(code[end - 1]))
                    end--;
                if (end == first)
                    return incoming;
                if (code[end - 1] == ']')
                    return BeforeClassAttributes(code, end) < end;
                // Only a complete sibling or the start of a new scope safely
                // separates a declaration from a conditional prefix (including
                // split modifiers, qualified return types and alias qualifiers).
                return code[end - 1] is not (';' or '{' or '}');
            }
        }

        private static int SkipWhitespace(string code, int i)
        {
            while (i < code.Length && char.IsWhiteSpace(code[i]))
                i++;
            return i;
        }

        private static bool TryComputeMethodSpan(
            string source,
            int classStart,
            int classLength,
            string methodName,
            string returnType,
            string parametersSignature,
            string attributesContains,
            out int start,
            out int length,
            out string why
        )
        {
            start = length = 0;
            string original = source.Substring(classStart, classLength);
            string code = StructuralCode(original);
            int open = HeaderEnd(code, 0);
            if (open >= code.Length || code[open] != '{')
            {
                why = "no opening brace after class header";
                return false;
            }
            const string modifiers = "public|private|protected|internal|static|virtual|override|sealed|async|extern|unsafe|new|partial|readonly|abstract";
            var header = new Regex(
                @"\G(?:(?:"
                    + modifiers
                    + @")\s+)*(?!(?:"
                    + modifiers
                    + @"|class|record|struct|enum|interface|delegate(?!\s*\*)|event)\b)"
                    + @"(?<return>[\w@(:][\w@.:\s,<>()?*\[\]]*?)\s+@?"
                    + Regex.Escape(methodName)
                    + @"\s*(?:<[^(){};]+>)?\s*\(",
                RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(2)
            );
            string signature = parametersSignature?.Trim();
            if (signature != null && signature.StartsWith("(") && signature.EndsWith(")"))
                signature = signature.Substring(1, signature.Length - 2);
            for (int member = SkipWhitespace(code, open + 1); member < code.Length && code[member] != '}'; )
            {
                int declaration = member;
                while (declaration < code.Length && code[declaration] == '[')
                    declaration = SkipWhitespace(code, AfterDelimited(code, declaration, ']'));
                int terminator = HeaderEnd(code, declaration);
                if (terminator == code.Length || code[terminator] == '}')
                    break;
                // A member's initializer/expression can contain braced lambdas, object initializers
                // and switch expressions. Only its outer semicolon ends the member.
                int end = terminator;
                if (code[end] == '=')
                {
                    do
                    {
                        end = HeaderEnd(code, code[end] == '{' ? AfterDelimited(code, end, '}') : end + 1);
                    } while (end < code.Length && (code[end] == '{' || code[end] == '='));
                }
                if (end >= code.Length || code[end] == '}')
                    break;
                end = code[end] == '{' ? AfterDelimited(code, end, '}') : end + 1;
                if (end > code.Length)
                {
                    why = "unterminated class member";
                    return false;
                }
                var match = header.Match(code, declaration, terminator - declaration);
                if (match.Success && !Regex.IsMatch(match.Value, @"(?<![\w@])operator\b"))
                {
                    int paren = match.Index + match.Length - 1;
                    int after = AfterDelimited(code, paren, ')');
                    int next = SkipWhitespace(code, after);
                    bool hasConstraints = next + 5 < terminator && string.CompareOrdinal(code, next, "where", 0, 5) == 0 && char.IsWhiteSpace(code[next + 5]);
                    if (
                        (next == terminator || hasConstraints)
                        && (code[terminator] != '=' || (terminator + 1 < code.Length && code[terminator + 1] == '>'))
                        && MatchesReturnType(match.Groups["return"].Value, returnType)
                        && (string.IsNullOrEmpty(parametersSignature) || original.Substring(paren + 1, after - paren - 2).Trim() == signature.Trim())
                        && (string.IsNullOrEmpty(attributesContains) || original.Substring(member, declaration - member).Contains(attributesContains))
                    )
                    {
                        if (length != 0)
                        {
                            why = $"method '{methodName}' is ambiguous in the declaring class. Specify a signature or attribute filter.";
                            return false;
                        }
                        int localStart = WithLineIndent(original, member);
                        start = classStart + localStart;
                        length = end - localStart;
                    }
                }
                member = SkipWhitespace(code, end);
            }
            why = length > 0 ? null : $"method '{methodName}' header not found in class";
            return length > 0;
        }

        private static bool MatchesReturnType(string declared, string requested)
        {
            if (string.IsNullOrEmpty(requested))
                return true;
            declared = Regex.Replace(declared.Trim(), @"\s+", " ");
            requested = Regex.Replace(requested.Trim(), @"\s+", " ");
            if (declared == requested)
                return true;
            if (!declared.StartsWith("ref ", StringComparison.Ordinal))
                return false;
            string referencedType = declared.Substring("ref ".Length);
            return referencedType == requested || referencedType == "readonly " + requested;
        }

        private static bool TryFindClassInsertionPoint(string source, int classStart, int classLength, string position, out int insertAt, out string why)
        {
            string code = StructuralCode(source.Substring(classStart, classLength));
            int open = HeaderEnd(code, 0);
            if (open >= code.Length || code[open] != '{')
            {
                insertAt = 0;
                why = "could not find class opening brace";
                return false;
            }
            int end = AfterDelimited(code, open, '}');
            insertAt = classStart + (position == "start" ? open + 1 : end - 1);
            why = end <= code.Length ? null : "could not find class closing brace";
            return why == null;
        }

        /// <summary>
        /// Lets multiline ^ and $ meet CR, LF and CRLF line endings alike.
        /// </summary>
        private static readonly Regex InlineRegexFlags = new Regex(
            @"\G\(\?([imnsx+-]+)([:)])",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
            TimeSpan.FromSeconds(2)
        );

        internal static string CrLineAnchors(string pattern)
        {
            var output = new StringBuilder(pattern.Length);
            int classDepth = 0;
            int firstClassMember = -1;
            bool multiline = true,
                verbose = false;
            var scopes = new Stack<(bool multiline, bool verbose)>();
            for (int i = 0; i < pattern.Length; i++)
            {
                char c = pattern[i];
                if (c == '\\')
                {
                    output.Append(c);
                    if (i + 1 < pattern.Length)
                        output.Append(pattern[++i]);
                    continue;
                }
                bool subtraction = classDepth > 0 && i > firstClassMember && c == '-' && i + 1 < pattern.Length && pattern[i + 1] == '[';
                if (subtraction)
                {
                    output.Append(c);
                    c = pattern[++i];
                }
                if (classDepth > 0 && !subtraction)
                {
                    if (c == ']')
                        classDepth--;
                }
                else if (string.CompareOrdinal(pattern, i, "(?#", 0, 3) == 0)
                {
                    // A comment ends at the first ')' and its anchors are text.
                    int close = pattern.IndexOf(')', i);
                    int end = close < 0 ? pattern.Length : close + 1;
                    output.Append(pattern, i, end - i);
                    i = end - 1;
                    continue;
                }
                else if (verbose && c == '#')
                {
                    int end = pattern.IndexOf('\n', i);
                    if (end < 0)
                        end = pattern.Length;
                    output.Append(pattern, i, end - i);
                    i = end - 1;
                    continue;
                }
                else if (c == '(')
                {
                    var options = InlineRegexFlags.Match(pattern, i);
                    if (options.Success)
                    {
                        if (options.Groups[2].Value == ":")
                            scopes.Push((multiline, verbose));
                        bool enable = true;
                        foreach (char flag in options.Groups[1].Value.ToLowerInvariant())
                        {
                            if (flag == '+' || flag == '-')
                                enable = flag == '+';
                            else if (flag == 'm')
                                multiline = enable;
                            else if (flag == 'x')
                                verbose = enable;
                        }
                        output.Append(options.Value);
                        i += options.Length - 1;
                        continue;
                    }
                    scopes.Push((multiline, verbose));
                }
                else if (c == ')' && scopes.Count > 0)
                    (multiline, verbose) = scopes.Pop();
                else if (c == '[')
                {
                    classDepth++;
                    // A leading ']' (after an optional '^') is a literal member of the class.
                    int end = i + 1 + (i + 1 < pattern.Length && pattern[i + 1] == '^' ? 1 : 0);
                    firstClassMember = end;
                    if (end < pattern.Length && pattern[end] == ']')
                    {
                        output.Append(pattern, i, end - i + 1);
                        i = end;
                        continue;
                    }
                }
                else if (multiline && c == '^')
                {
                    output.Append(@"(?:^|(?<=\r)(?!\n))");
                    continue;
                }
                else if (multiline && c == '$')
                {
                    // Before any CR, or at a native end that is not the LF of a CRLF.
                    output.Append(@"(?:(?=\r)|(?!(?<=\r)\n)$)");
                    continue;
                }
                output.Append(c);
            }
            return output.ToString();
        }

        internal sealed class AnchorSearch
        {
            private readonly Dictionary<string, Match> fixedMatches;
            private readonly System.Diagnostics.Stopwatch elapsed = new();
            private long remaining;
            private string previousPattern;
            private Regex previousRegex;
            private readonly Func<bool> timeoutForTests;

            internal Func<string> ActiveText { get; set; }

            private string Code(string text) => text.IndexOf('#') < 0 ? text : ActiveText?.Invoke() ?? ActiveStructuralSource(text, null);

            internal AnchorSearch(bool sequential, long scanBudget = 128L * 1024 * 1024, Func<bool> timeoutForTests = null)
            {
                this.timeoutForTests = timeoutForTests;
                remaining = scanBudget;
                if (!sequential)
                    fixedMatches = new Dictionary<string, Match>(StringComparer.Ordinal);
            }

            private void Check()
            {
                if (remaining < 0 || elapsed.Elapsed.TotalSeconds >= 10 || timeoutForTests?.Invoke() == true)
                    throw new TimeoutException("Anchor search budget exceeded. Split the edit or narrow its anchors.");
            }

            internal Regex Prepare(string pattern)
            {
                elapsed.Start();
                try
                {
                    Check();
                    if (previousPattern != pattern)
                    {
                        previousRegex = new Regex(CrLineAnchors(pattern), RegexOptions.Multiline, TimeSpan.FromSeconds(2));
                        previousPattern = pattern;
                    }
                    Check();
                    return previousRegex;
                }
                finally
                {
                    elapsed.Stop();
                }
            }

            internal Match Find(string text, string pattern)
            {
                if (fixedMatches != null && fixedMatches.TryGetValue(pattern, out Match cached))
                    return cached;
                var regex = Prepare(pattern);
                elapsed.Start();
                try
                {
                    remaining -= text.Length;
                    Check();
                    Match result = FindBestAnchorMatch(regex, text, pattern);
                    Check();
                    if (fixedMatches != null)
                        fixedMatches[pattern] = result;
                    return result;
                }
                finally
                {
                    elapsed.Stop();
                }
            }

            private Match FindBestAnchorMatch(Regex regex, string text, string pattern)
            {
                // Plain end-of-line braces need no Match object per method. Score
                // actual code candidates and ask the regex for the chosen span only.
                if (pattern == "}$" || pattern == @"\}$")
                    return LineEndBrace(regex, text);
                bool closing = Regex.IsMatch(
                    pattern,
                    @"\A\^?(?:\\[snt][+*?]?|[ \t]|\[\^\}\]\*)*(?:\\?\}|\[\}\])(?:\\s[+*?]?|[ \t]|\[\^\\n\]\*)*(?:\$|(?<=\\s\*))\z",
                    RegexOptions.None,
                    TimeSpan.FromMilliseconds(100)
                );
                bool sawBrace = false;
                Match last = null,
                    best = null;
                int depth = 0,
                    bestDepth = int.MaxValue,
                    count = 0;
                var lexer = new CSharpLexer(closing ? Code(text) : text);
                for (var match = regex.Match(text); match.Success; match = match.NextMatch())
                {
                    last = match;
                    count++;
                    Check();
                    if (!closing)
                        continue;
                    int brace = text.IndexOf('}', match.Index, match.Length);
                    if (brace < 0)
                        continue;
                    sawBrace = true;
                    // Match positions are ordered. Advance one lexer only as far as
                    // the first brace in each match, ignoring strings and comments.
                    while (lexer.Position <= brace && lexer.Advance(out char c))
                    {
                        if (lexer.InNonCode)
                            continue;
                        if (c == '{')
                            depth++;
                        else if (c == '}')
                        {
                            if (lexer.Position - 1 == brace && depth <= bestDepth)
                            {
                                best = match;
                                bestDepth = depth;
                            }
                            depth = Math.Max(0, depth - 1);
                        }
                    }
                }
                return sawBrace && count > 1 ? best : last;
            }

            private Match LineEndBrace(Regex regex, string text)
            {
                int single = -1;
                for (int pos = text.IndexOf('}'); pos >= 0; pos = text.IndexOf('}', pos + 1))
                {
                    if (pos + 1 < text.Length && text[pos + 1] != '\r' && text[pos + 1] != '\n')
                        continue;
                    if (single >= 0)
                    {
                        single = -2;
                        break;
                    }
                    single = pos;
                }
                if (single != -2)
                    return single < 0 ? null : regex.Match(text, single);
                int best = -1,
                    depth = 0,
                    bestDepth = int.MaxValue;
                var lexer = new CSharpLexer(Code(text));
                while (lexer.Advance(out char c))
                {
                    if (lexer.InNonCode)
                        continue;
                    if (c == '{')
                        depth++;
                    else if (c == '}')
                    {
                        if (depth <= bestDepth && (lexer.Position == text.Length || text[lexer.Position] == '\n' || text[lexer.Position] == '\r'))
                        {
                            bestDepth = depth;
                            best = lexer.Position - 1;
                        }
                        depth = Math.Max(0, depth - 1);
                    }
                }
                return best < 0 ? null : regex.Match(text, best);
            }
        }

        /// <summary>
        /// Generates basic C# script content based on name and type.
        /// </summary>
        private static string GenerateDefaultScriptContent(string name, string scriptType, string namespaceName)
        {
            string usingStatements = "using UnityEngine;\nusing System.Collections;\n";
            string classDeclaration;
            string body =
                "\n    // Use this for initialization\n    void Start() {\n\n    }\n\n    // Update is called once per frame\n    void Update() {\n\n    }\n";

            string baseClass = "";
            if (!string.IsNullOrEmpty(scriptType))
            {
                if (scriptType.Equals("MonoBehaviour", StringComparison.OrdinalIgnoreCase))
                    baseClass = " : MonoBehaviour";
                else if (scriptType.Equals("ScriptableObject", StringComparison.OrdinalIgnoreCase))
                {
                    baseClass = " : ScriptableObject";
                    body = ""; // ScriptableObjects don't usually need Start/Update
                }
                else if (
                    scriptType.Equals("Editor", StringComparison.OrdinalIgnoreCase) || scriptType.Equals("EditorWindow", StringComparison.OrdinalIgnoreCase)
                )
                {
                    usingStatements += "using UnityEditor;\n";
                    if (scriptType.Equals("Editor", StringComparison.OrdinalIgnoreCase))
                        baseClass = " : Editor";
                    else
                        baseClass = " : EditorWindow";
                    body = ""; // Editor scripts have different structures
                }
                // Add more types as needed
            }

            classDeclaration = $"public class {name}{baseClass}";

            string fullContent = $"{usingStatements}\n";
            bool useNamespace = !string.IsNullOrEmpty(namespaceName);

            if (useNamespace)
            {
                fullContent += $"namespace {namespaceName}\n{{\n";
                // Indent class and body if using namespace
                classDeclaration = "    " + classDeclaration;
                body = string.Join("\n", body.Split('\n').Select(line => "    " + line));
            }

            fullContent += $"{classDeclaration}\n{{\n{body}\n}}";

            if (useNamespace)
            {
                fullContent += "\n}"; // Close namespace
            }

            return fullContent.Trim() + "\n"; // Ensure a trailing newline
        }

        /// <summary>
        /// Gets the validation level from the GUI settings
        /// </summary>
        private static ValidationLevel GetValidationLevelFromGUI()
        {
            int savedLevel = EditorPrefs.GetInt(EditorPrefKeys.ValidationLevel, (int)ValidationLevel.Standard);
            return (ValidationLevel)Mathf.Clamp(savedLevel, 0, 3);
        }

        /// <summary>
        /// Validates C# script syntax using multiple validation layers.
        /// </summary>
        private static bool ValidateScriptSyntax(string contents)
        {
            return ValidateScriptSyntax(contents, ValidationLevel.Standard, out _);
        }

        /// <summary>
        /// Advanced syntax validation with detailed diagnostics and configurable strictness.
        /// </summary>
        private static bool ValidateScriptSyntax(string contents, ValidationLevel level, out string[] errors)
        {
            return ValidateScriptSyntax(contents, level, out errors, null);
        }

        private static bool ValidateScriptSyntax(string contents, ValidationLevel level, out string[] errors, ScriptValidationContext context)
        {
            var errorList = new System.Collections.Generic.List<string>();
            errors = null;
            if (context != null)
                context.Structural = true;

            if (string.IsNullOrEmpty(contents))
            {
                return true; // Empty content is valid
            }

            // Directive message text is not C# code; retain offsets while masking it.
            string structuralContents = ActiveStructuralSource(contents, context);
            // Basic structural validation: check balanced delimiters
            if (!CheckBalancedDelimiters(structuralContents, out int errLine, out char errExpected))
            {
                errorList.Add($"ERROR: Unbalanced delimiter at line {errLine} (expected '{errExpected}')");
                errors = errorList.ToArray();
                return false;
            }

            // Basic structural validation: check for duplicate method signatures
            CheckDuplicateMethodSignatures(structuralContents, errorList);

#if USE_ROSLYN
            // Advanced Roslyn-based validation: only run for Standard+; fail on Roslyn errors
            if (level >= ValidationLevel.Standard)
            {
                if (!ValidateScriptSyntaxRoslyn(contents, level, errorList, context))
                {
                    errors = errorList.ToArray();
                    return false;
                }
            }
#endif

            // Unity-specific validation
            if (level >= ValidationLevel.Standard)
            {
                if (context != null)
                    context.UnityRules = true;
                ValidateScriptSyntaxUnity(contents, errorList);
            }

            // Semantic analysis for common issues
            if (level >= ValidationLevel.Comprehensive)
            {
                ValidateSemanticRules(contents, errorList);
            }

#if USE_ROSLYN
            // Full semantic compilation validation for Strict level
            if (level == ValidationLevel.Strict)
            {
                if (!ValidateScriptSemantics(contents, errorList, context))
                {
                    errors = errorList.ToArray();
                    return false; // Strict level fails on any semantic errors
                }
            }
#endif

            errors = errorList.ToArray();
            return errorList.Count == 0 || (level != ValidationLevel.Strict && !errorList.Any(e => e.StartsWith("ERROR:")));
        }

        /// <summary>
        /// Validation strictness levels
        /// </summary>
        private enum ValidationLevel
        {
            Basic, // Only syntax errors
            Standard, // Syntax + Unity best practices
            Comprehensive, // All checks + semantic analysis
            Strict, // Treat all issues as errors
        }

        private sealed class ScriptValidationContext
        {
            internal string Path;
            internal bool Structural = false,
                Syntax = false,
                UnityRules = false,
                Semantics = false,
                Defines = false,
                References = false,
                PartialTypes = false;
            internal int SourceFileCount = 0;
            internal readonly List<string> Limitations = new();
            internal readonly Dictionary<string, JObject> CompilerDiagnostics = new();
#if !USE_ROSLYN
            internal string[] Symbols = Array.Empty<string>();
#endif
#if USE_ROSLYN
            internal UnityEditor.Compilation.Assembly Assembly;
            internal CSharpParseOptions ParseOptions;
#endif

            internal void SetSymbols(string[] symbols)
            {
#if USE_ROSLYN
                ParseOptions = CSharpParseOptions.Default.WithPreprocessorSymbols(symbols ?? Array.Empty<string>());
#else
                Symbols = symbols ?? Array.Empty<string>();
#endif
            }
        }

        private static ScriptValidationContext ConditionalContext(string path, string source)
        {
            if (source.IndexOf('#') < 0)
                return null;
            string name = CompilationPipeline.GetAssemblyNameFromScriptPath(path);
            if (name != null && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);
            var owner = CompilationPipelineCompat.GetProjects().FirstOrDefault(assembly => assembly.name == name);
            var context = new ScriptValidationContext { Path = path };
            context.SetSymbols(owner?.defines ?? EditorUserBuildSettings.activeScriptCompilationDefines);
            return context;
        }

        private static ScriptValidationContext CreateValidationContext(string path, ValidationLevel level, string source)
        {
            var context = ConditionalContext(path, source) ?? new ScriptValidationContext { Path = path };
            context.Limitations.Add(
                "This request does not run Unity project compilation. Use refresh_unity and its existing compilation job for native compiler results."
            );
            context.Limitations.Add(
                "Structural and Unity rules are lexical heuristics, not type or control-flow analysis; inactive preprocessor branches and interpolation expressions are not fully analyzed."
            );
#if USE_ROSLYN
            if (level >= ValidationLevel.Standard)
            {
                try
                {
                    string fullPath = ValidationFullPath(path);
                    context.Assembly = CompilationPipelineCompat
                        .EditorAssembliesWithCompilerDetails()
                        .FirstOrDefault(a =>
                            (a.sourceFiles ?? Array.Empty<string>()).Any(source =>
                                string.Equals(ValidationFullPath(source), fullPath, StringComparison.Ordinal)
                            )
                        );
                    if (context.Assembly != null)
                        context.SetSymbols(context.Assembly.defines);
                    else
                        context.Limitations.Add("No owning imported assembly was found; project defines and partial source context are unavailable.");
                }
                catch (Exception ex)
                {
                    context.Limitations.Add($"Owning assembly context is unavailable: {ex.Message}");
                }
            }
#else
            context.Limitations.Add("USE_ROSLYN is not enabled; compiler syntax and semantic diagnostics are unavailable.");
#endif
            return context;
        }

        internal static bool RoslynValidationAvailable
        {
            get
            {
#if USE_ROSLYN
                return true;
#else
                return false;
#endif
            }
        }

        private static object ValidationMetadata(string requested, ValidationLevel level, ScriptValidationContext context)
        {
            string effective =
                !context.Syntax && !context.UnityRules ? "basic_structural"
                : context.Semantics ? (context.PartialTypes ? "strict_assembly_semantic" : "strict_single_source_semantic")
                : context.Syntax ? level.ToString().ToLowerInvariant() + "_roslyn_syntax"
                : level.ToString().ToLowerInvariant() + "_heuristic";
            if (!context.Semantics)
                context.Limitations.Add("References and cross-file partial types were not semantically validated.");
            return new
            {
                requestedLevel = requested,
                effectiveLevel = effective,
                engine = context.Syntax || context.Semantics ? "roslyn" : "heuristic",
                capabilities = new
                {
                    roslynAvailable = RoslynValidationAvailable,
                    structural = context.Structural,
                    syntax = context.Syntax,
                    unityHeuristics = context.UnityRules,
                    semanticCompilation = context.Semantics,
                    projectCompilation = false,
                },
                context = new
                {
                    scope = context.PartialTypes ? "project_assembly" : "single_source",
#if USE_ROSLYN
                    assembly = context.Assembly?.name,
#else
                    assembly = (string)null,
#endif
                    defines = context.Defines,
                    references = context.References,
                    partialTypes = context.PartialTypes,
                    sourceFileCount = context.SourceFileCount > 0 ? context.SourceFileCount : 1,
                },
                limitations = context.Limitations.ToArray(),
            };
        }

        private static JObject ValidationDiagnostic(string raw, ScriptValidationContext context)
        {
            if (context.CompilerDiagnostics.TryGetValue(raw, out var compilerDiagnostic))
                return compilerDiagnostic;
            var match = Regex.Match(
                raw,
                @"^(ERROR|WARNING|INFO): (.*?)(?: \[([A-Z]+\d+)\])?(?: \(Line (\d+)(?:, Column (\d+))?\))?$",
                RegexOptions.CultureInvariant | RegexOptions.Singleline,
                TimeSpan.FromMilliseconds(250)
            );
            int line = match.Success && int.TryParse(match.Groups[4].Value, out int l) ? l : 0;
            int column = match.Success && int.TryParse(match.Groups[5].Value, out int c) ? c : 0;
            if (line == 0)
            {
                var structuralLocation = Regex.Match(raw, @"\bat line (\d+)\b", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
                if (structuralLocation.Success)
                    int.TryParse(structuralLocation.Groups[1].Value, out line);
            }
            return new JObject
            {
                ["line"] = line,
                ["col"] = column,
                ["severity"] = match.Success ? match.Groups[1].Value.ToLowerInvariant() : "info",
                ["message"] = match.Success ? match.Groups[2].Value : raw,
                ["id"] = match.Success && match.Groups[3].Success ? match.Groups[3].Value : null,
                ["file"] = context.Path,
            };
        }

#if USE_ROSLYN
        /// <summary>
        /// Cached compilation references for performance
        /// </summary>
        private static System.Collections.Generic.List<MetadataReference> _cachedReferences = null;
        private static DateTime _cacheTime = DateTime.MinValue;
        private static readonly TimeSpan CacheExpiry = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Validates syntax using Roslyn compiler services
        /// </summary>
        private static bool ValidateScriptSyntaxRoslyn(
            string contents,
            ValidationLevel level,
            System.Collections.Generic.List<string> errors,
            ScriptValidationContext context = null
        )
        {
            try
            {
                var syntaxTree = CSharpSyntaxTree.ParseText(contents, context?.ParseOptions, context?.Path ?? "");
                var diagnostics = syntaxTree.GetDiagnostics();
                if (context != null)
                {
                    context.Syntax = true;
                    context.Defines = context.ParseOptions != null;
                    context.SourceFileCount = 1;
                }

                bool hasErrors = false;
                foreach (var diagnostic in diagnostics)
                {
                    string severity = diagnostic.Severity.ToString().ToUpperInvariant();
                    string message = $"{severity}: {diagnostic.GetMessage()}";

                    if (diagnostic.Severity == DiagnosticSeverity.Error)
                    {
                        hasErrors = true;
                    }

                    // Include warnings in comprehensive mode
                    if (level >= ValidationLevel.Standard || diagnostic.Severity == DiagnosticSeverity.Error) //Also use Standard for now
                    {
                        var location = diagnostic.Location.GetLineSpan();
                        if (location.IsValid)
                        {
                            message += $" (Line {location.StartLinePosition.Line + 1})";
                        }
                        if (context != null)
                            message = RecordCompilerDiagnostic(diagnostic, context);
                        errors.Add(message);
                    }
                }

                return !hasErrors;
            }
            catch (Exception ex)
            {
                errors.Add($"ERROR: Roslyn validation failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Validates semantics in a bounded owning-assembly context when available, otherwise a single-source approximation.
        /// </summary>
        private static bool ValidateScriptSemantics(string contents, System.Collections.Generic.List<string> errors, ScriptValidationContext context = null)
        {
            try
            {
                const int maxSources = 4096;
                const int maxReferences = 2048;
                const long maxSourceBytes = 64 * 1024 * 1024;
                if (context != null && System.Text.Encoding.UTF8.GetByteCount(contents) > maxSourceBytes)
                {
                    context?.Limitations.Add("Semantic validation skipped: the requested source exceeds 64 MiB.");
                    return true;
                }
                var trees = new List<SyntaxTree>();
                var references = new List<MetadataReference>();
                bool assemblyContext = context?.Assembly != null;
                if (assemblyContext)
                {
                    var assembly = context.Assembly;
                    string[] sources = assembly.sourceFiles ?? Array.Empty<string>();
                    string[] paths = assembly.allReferences ?? Array.Empty<string>();
                    if (sources.Length == 0 || sources.Length > maxSources || paths.Length > maxReferences)
                    {
                        context.Limitations.Add($"Assembly semantic validation skipped: input limit is {maxSources} sources and {maxReferences} references.");
                        return true;
                    }
                    long totalBytes = 0;
                    string requestPath = ValidationFullPath(context.Path);
                    foreach (string source in sources)
                    {
                        string sourcePath = ValidationFullPath(source);
                        bool requestedSource = string.Equals(sourcePath, requestPath, StringComparison.Ordinal);
                        long bytes = requestedSource ? System.Text.Encoding.UTF8.GetByteCount(contents) : new FileInfo(sourcePath).Length;
                        totalBytes += bytes;
                        if (totalBytes > maxSourceBytes)
                        {
                            context.Limitations.Add("Assembly semantic validation skipped: source context exceeds 64 MiB.");
                            return true;
                        }
                        string text = requestedSource ? contents : ReadScriptContents(sourcePath);
                        trees.Add(CSharpSyntaxTree.ParseText(text, context.ParseOptions, ValidationSourcePath(sourcePath)));
                    }
                    // No cache: assembly references may change after a define/asmdef edit.
                    foreach (string reference in paths.Distinct(StringComparer.Ordinal))
                    {
                        if (!File.Exists(reference))
                        {
                            context.Limitations.Add($"Assembly semantic validation skipped: a compiler reference is missing ({Path.GetFileName(reference)}).");
                            return true;
                        }
                        references.Add(MetadataReference.CreateFromFile(reference));
                    }
                    context.Limitations.Add(
                        "Owning assembly sources, defines and references are used, but Unity compiler options, response files, analyzers and source generators are not reproduced."
                    );
                }
                else
                {
                    // Preserve the existing single-source strict path for unimported scripts and edit validation.
                    references = GetCompilationReferences();
                    if (context != null && references.Count > maxReferences)
                    {
                        context?.Limitations.Add($"Single-source semantic validation skipped: reference context exceeds {maxReferences} references.");
                        return true;
                    }
                    trees.Add(CSharpSyntaxTree.ParseText(contents, context?.ParseOptions, context?.Path ?? ""));
                    context?.Limitations.Add(
                        "Single-source semantic validation uses cached loaded references; asmdef reference isolation, project defines and cross-file partial types are not established."
                    );
                }
                if (references == null || references.Count == 0)
                {
                    errors.Add("WARNING: Could not load compilation references for semantic validation");
                    context?.Limitations.Add("Compilation references are unavailable; semantic validation was skipped.");
                    return true; // Don't fail if we can't get references
                }

                // This extends the existing in-memory strict path; native compilation stays with CompilationJobTracker.
                var compilation = CSharpCompilation.Create(
                    context?.Assembly?.name ?? "TempValidation",
                    trees,
                    references,
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                );

                using var cancellation = context == null ? new CancellationTokenSource() : new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var diagnostics = compilation.GetDiagnostics(cancellation.Token);
                if (context != null)
                {
                    context.Semantics = true;
                    context.References = true;
                    context.PartialTypes = assemblyContext;
                    context.SourceFileCount = trees.Count;
                }

                bool hasErrors = false;
                foreach (var diagnostic in diagnostics)
                {
                    if (diagnostic.Severity == DiagnosticSeverity.Error)
                    {
                        hasErrors = true;
                        var location = diagnostic.Location.GetLineSpan();
                        string locationInfo = location.IsValid
                            ? $" (Line {location.StartLinePosition.Line + 1}, Column {location.StartLinePosition.Character + 1})"
                            : "";

                        // Include diagnostic ID for better error identification
                        string diagnosticId = !string.IsNullOrEmpty(diagnostic.Id) ? $" [{diagnostic.Id}]" : "";
                        errors.Add(
                            context == null ? $"ERROR: {diagnostic.GetMessage()}{diagnosticId}{locationInfo}" : RecordCompilerDiagnostic(diagnostic, context)
                        );
                    }
                    else if (diagnostic.Severity == DiagnosticSeverity.Warning)
                    {
                        var location = diagnostic.Location.GetLineSpan();
                        string locationInfo = location.IsValid
                            ? $" (Line {location.StartLinePosition.Line + 1}, Column {location.StartLinePosition.Character + 1})"
                            : "";

                        string diagnosticId = !string.IsNullOrEmpty(diagnostic.Id) ? $" [{diagnostic.Id}]" : "";
                        errors.Add(
                            context == null ? $"WARNING: {diagnostic.GetMessage()}{diagnosticId}{locationInfo}" : RecordCompilerDiagnostic(diagnostic, context)
                        );
                    }
                }

                return !hasErrors;
            }
            catch (Exception ex)
            {
                context?.Limitations.Add($"Semantic validation could not complete: {ex.Message}");
                errors.Add($"ERROR: Semantic validation failed: {ex.Message}");
                return false;
            }
        }

        private static string ValidationSourcePath(string path)
        {
            string root = Path.GetFullPath(Path.Combine(Application.dataPath, "..")).Replace('\\', '/') + "/";
            string full = Path.GetFullPath(path).Replace('\\', '/');
            return full.StartsWith(root, StringComparison.Ordinal) ? full.Substring(root.Length) : full;
        }

        private static string ValidationFullPath(string path) =>
            Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(Application.dataPath, "..", path));

        private static string RecordCompilerDiagnostic(Diagnostic diagnostic, ScriptValidationContext context)
        {
            var span = diagnostic.Location.GetLineSpan();
            bool located = diagnostic.Location.IsInSource && span.IsValid;
            string file = located && !string.IsNullOrEmpty(span.Path) ? span.Path.Replace('\\', '/') : context.Path;
            int line = located ? span.StartLinePosition.Line + 1 : 0;
            int column = located ? span.StartLinePosition.Character + 1 : 0;
            string severity = diagnostic.Severity.ToString().ToLowerInvariant();
            string raw = $"{severity.ToUpperInvariant()}: {diagnostic.GetMessage()} [{diagnostic.Id}] (Line {line}, Column {column}) in {file}";
            context.CompilerDiagnostics[raw] = new JObject
            {
                ["line"] = line,
                ["col"] = column,
                ["severity"] = severity,
                ["message"] = diagnostic.GetMessage(),
                ["id"] = diagnostic.Id,
                ["file"] = file,
            };
            return raw;
        }

        /// <summary>
        /// Gets compilation references with caching for performance
        /// </summary>
        private static System.Collections.Generic.List<MetadataReference> GetCompilationReferences()
        {
            // Check cache validity
            if (_cachedReferences != null && DateTime.Now - _cacheTime < CacheExpiry)
            {
                return _cachedReferences;
            }

            try
            {
                var references = new System.Collections.Generic.List<MetadataReference>();

                var paths = new HashSet<string>(StringComparer.Ordinal);
                void AddReference(string path)
                {
                    if (paths.Add(path))
                        references.Add(MetadataReference.CreateFromFile(path));
                }

                // Core .NET assemblies
                AddReference(UnityAssembliesCompat.GetAssemblyPath(typeof(object).Assembly));
                AddReference(UnityAssembliesCompat.GetAssemblyPath(typeof(Enumerable).Assembly));
                AddReference(UnityAssembliesCompat.GetAssemblyPath(typeof(List<>).Assembly));

#if UNITY_7000_0_OR_NEWER
                // CoreCLR implementation assemblies alone do not resolve forwarded types in LINQ and Unity APIs.
                foreach (var assembly in UnityAssembliesCompat.GetLoadedAssemblies())
                {
                    if (assembly.IsDynamic || assembly.GetName().Name is not ("System.Runtime" or "netstandard"))
                        continue;
                    string path = UnityAssembliesCompat.GetAssemblyPath(assembly);
                    if (File.Exists(path))
                        AddReference(path);
                }
#endif

                // Unity assemblies
                try
                {
                    AddReference(UnityAssembliesCompat.GetAssemblyPath(typeof(UnityEngine.Debug).Assembly));
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"Could not load UnityEngine assembly: {ex.Message}");
                }

#if UNITY_EDITOR
                try
                {
                    AddReference(UnityAssembliesCompat.GetAssemblyPath(typeof(UnityEditor.Editor).Assembly));
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"Could not load UnityEditor assembly: {ex.Message}");
                }

                // Get Unity project assemblies
                try
                {
                    var assemblies = CompilationPipelineCompat.GetProjects();
                    foreach (var assembly in assemblies)
                    {
                        if (File.Exists(assembly.outputPath))
                        {
                            AddReference(assembly.outputPath);
                        }
                    }
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"Could not load Unity project assemblies: {ex.Message}");
                }
#endif

                // Cache the results
                _cachedReferences = references;
                _cacheTime = DateTime.Now;

                return references;
            }
            catch (Exception ex)
            {
                McpLog.Error($"Failed to get compilation references: {ex.Message}");
                return new System.Collections.Generic.List<MetadataReference>();
            }
        }
#else
        private static bool ValidateScriptSyntaxRoslyn(string contents, ValidationLevel level, System.Collections.Generic.List<string> errors)
        {
            // Fallback when Roslyn is not available
            return true;
        }
#endif

        private static int CountTopLevelParams(string paramStr)
        {
            if (string.IsNullOrWhiteSpace(paramStr))
                return 0;
            int depth = 0,
                count = 1;
            foreach (char c in paramStr)
            {
                if (c == '<' || c == '(' || c == '[')
                    depth++;
                else if (c == '>' || c == ')' || c == ']')
                    depth--;
                else if (c == ',' && depth == 0)
                    count++;
            }
            return count;
        }

        /// <summary>
        /// Extracts only the type portions from a parameter list, dropping parameter names.
        /// e.g. "Dictionary&lt;string, int&gt; data, List&lt;Vector3&gt; points" → "Dictionary&lt;string, int&gt;, List&lt;Vector3&gt;"
        /// </summary>
        private static string ExtractParamTypes(string paramStr)
        {
            if (string.IsNullOrWhiteSpace(paramStr))
                return "";
            var types = new System.Text.StringBuilder();
            // Split at top-level commas (respecting <> depth)
            int depth = 0,
                start = 0;
            for (int i = 0; i <= paramStr.Length; i++)
            {
                char c = i < paramStr.Length ? paramStr[i] : ','; // sentinel
                if (c == '<' || c == '(' || c == '[')
                    depth++;
                else if (c == '>' || c == ')' || c == ']')
                    depth--;
                else if (c == ',' && depth == 0)
                {
                    string param = paramStr.Substring(start, i - start).Trim();
                    if (types.Length > 0)
                        types.Append(", ");
                    // The type is everything except the last token (the name).
                    // But if the last token ends with '>' or ']', it's all type (e.g. "List<int>").
                    // Find the last whitespace that is NOT inside <> brackets.
                    int lastSplit = -1;
                    int d2 = 0;
                    for (int j = 0; j < param.Length; j++)
                    {
                        char pc = param[j];
                        if (pc == '<' || pc == '(' || pc == '[')
                            d2++;
                        else if (pc == '>' || pc == ')' || pc == ']')
                            d2--;
                        else if (d2 == 0 && char.IsWhiteSpace(pc))
                            lastSplit = j;
                    }
                    types.Append(lastSplit > 0 ? param.Substring(0, lastSplit).Trim() : param);
                    start = i + 1;
                }
            }
            return Regex.Replace(types.ToString(), @"\s+", " ");
        }

        /// <summary>
        /// Validates Unity-specific coding rules and best practices
        /// </summary>
        private static void ValidateScriptSyntaxUnity(string contents, System.Collections.Generic.List<string> errors)
        {
            string code = ValidationCodeOnly(contents);
            string update = ValidationUpdateCode(code);
            foreach (Match call in Regex.Matches(update, @"\bGameObject\s*\.\s*Find\s*\(", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)))
                AddValidationWarning(contents, call.Index, "MCPUNITY001", "GameObject.Find in Update() can cause performance issues", errors);
            foreach (
                Match call in Regex.Matches(
                    update,
                    @"\bFindObjectOfType\s*(?:<[^;{}()]+>)?\s*\(",
                    RegexOptions.CultureInvariant,
                    TimeSpan.FromMilliseconds(250)
                )
            )
                AddValidationWarning(contents, call.Index, "MCPUNITY002", "FindObjectOfType in Update() can cause performance issues", errors);

            contents = code;

            // Check for proper MonoBehaviour usage
            if (contents.Contains(": MonoBehaviour") && !contents.Contains("using UnityEngine"))
            {
                errors.Add("WARNING: MonoBehaviour requires 'using UnityEngine;'");
            }

            // Check for SerializeField usage
            if (contents.Contains("[SerializeField]") && !contents.Contains("using UnityEngine"))
            {
                errors.Add("WARNING: SerializeField requires 'using UnityEngine;'");
            }

            // Check for proper coroutine usage
            if (contents.Contains("StartCoroutine") && !contents.Contains("IEnumerator"))
            {
                errors.Add("WARNING: StartCoroutine typically requires IEnumerator methods");
            }

            // Check for Update without FixedUpdate for physics
            if (
                contents.Contains("Rigidbody")
                && Regex.IsMatch(update, @"\b(?:AddForce|MovePosition|MoveRotation)\s*\(", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250))
                && !Regex.IsMatch(contents, @"\bvoid\s+FixedUpdate\s*\(\s*\)", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250))
            )
            {
                errors.Add("WARNING: Consider using FixedUpdate() for Rigidbody operations");
            }

            // Check for missing null checks on Unity objects
            if (contents.Contains("GetComponent<") && !contents.Contains("!= null"))
            {
                errors.Add("WARNING: Consider null checking GetComponent results");
            }

            // Check for proper event function signatures
            if (contents.Contains("void Start(") && !contents.Contains("void Start()"))
            {
                errors.Add("WARNING: Start() should not have parameters");
            }

            if (contents.Contains("void Update(") && !contents.Contains("void Update()"))
            {
                errors.Add("WARNING: Update() should not have parameters");
            }

            // A '+' and a literal anywhere in a script do not establish string concatenation in Update.
        }

        private static string ValidationCodeOnly(string contents)
        {
            contents = ValidationDirectiveText(contents);
            var chars = contents.ToCharArray();
            var lexer = new CSharpLexer(contents);
            while (true)
            {
                int start = lexer.Position;
                if (!lexer.Advance(out _))
                    break;
                if (lexer.InNonCode)
                    for (int i = start; i < lexer.Position && i < chars.Length; i++)
                        if (chars[i] != '\n' && chars[i] != '\r')
                            chars[i] = ' ';
            }
            return new string(chars);
        }

        private static string ValidationDirectiveText(string contents)
        {
            var chars = contents.ToCharArray();
            var lexer = new CSharpLexer(contents);
            while (lexer.Advance(out char c))
            {
                if (lexer.InNonCode || c != '#')
                    continue;
                int start = lexer.Position - 1;
                if (!StartsDirective(contents, start))
                    continue;
                lexer.SkipDirectiveLine();
                for (int i = start; i < lexer.Position; i++)
                    if (!IsLineTerminator(chars[i]))
                        chars[i] = ' ';
            }
            return new string(chars);
        }

        // Keep offsets and line endings so selected declarations still index the original buffer.
        private static string ActiveStructuralSource(string source, ScriptValidationContext context)
        {
            if (source.IndexOf('#') < 0)
                return source;
            var chars = source.ToCharArray();
#if USE_ROSLYN
            var root = CSharpSyntaxTree.ParseText(source, context?.ParseOptions).GetRoot();
            foreach (var trivia in root.DescendantTrivia())
                if (trivia.IsDirective || trivia.IsKind(SyntaxKind.DisabledTextTrivia))
                    Mask(trivia.FullSpan.Start, trivia.FullSpan.End);
#else
            var symbols = new HashSet<string>(context?.Symbols ?? Array.Empty<string>(), StringComparer.Ordinal);
            var branches = new Stack<(bool parent, bool taken)>();
            bool active = true;
            var lexer = new CSharpLexer(source);
            while (lexer.Advance(out char c))
            {
                if (lexer.InNonCode || c != '#')
                    continue;
                int start = lexer.Position - 1;
                if (!StartsDirective(source, start))
                    continue;
                lexer.SkipDirectiveLine();
                string directive = source.Substring(start + 1, lexer.Position - start - 1).Split(new[] { "//" }, 2, StringSplitOptions.None)[0].Trim();
                var rule = Regex.Match(directive, @"^(?<name>\w+)\b\s*(?<value>.*)$");
                string value = rule.Groups["value"].Value.Trim();
                switch (rule.Groups["name"].Value)
                {
                    case "if":
                        bool test = active && PreprocessorCondition(value, symbols);
                        branches.Push((active, test));
                        active = test;
                        break;
                    case "elif":
                    case "else":
                        if (branches.Count > 0)
                        {
                            var arm = branches.Pop();
                            active = arm.parent && !arm.taken && (rule.Groups["name"].Value == "else" || PreprocessorCondition(value, symbols));
                            branches.Push((arm.parent, arm.taken || active));
                        }
                        break;
                    case "endif":
                        if (branches.Count > 0)
                            active = branches.Pop().parent;
                        break;
                    case "define" when active:
                        symbols.Add(value);
                        break;
                    case "undef" when active:
                        symbols.Remove(value);
                        break;
                }
                Mask(start, lexer.Position);
                // Disabled text is not tokenized as C#. Its quotes and comments cannot hide the next directive.
                if (!active)
                {
                    int next = lexer.Position;
                    while (next < source.Length)
                    {
                        if (IsLineTerminator(source[next]))
                        {
                            int first = next + 1;
                            while (first < source.Length && IsDirectiveIndent(source[first]))
                                first++;
                            if (first < source.Length && source[first] == '#')
                            {
                                next = first;
                                break;
                            }
                        }
                        next++;
                    }
                    Mask(lexer.Position, next);
                    lexer.ResumeAfterDisabledText(next);
                }
            }
#endif
            return new string(chars);

            void Mask(int first, int end)
            {
                for (int i = first; i < end; i++)
                    if (!IsLineTerminator(chars[i]))
                        chars[i] = ' ';
            }
        }

#if !USE_ROSLYN
        private static bool PreprocessorCondition(string expression, HashSet<string> symbols)
        {
            var values = new Stack<bool>();
            var operators = new Stack<string>();
            foreach (Match match in Regex.Matches(expression, @"\w+|!=|==|&&|\|\||[^\s]"))
            {
                string token = match.Value;
                if (token == "!" || token == "(")
                    operators.Push(token);
                else if (token == ")")
                {
                    while (operators.Count > 0 && operators.Peek() != "(")
                        if (!Reduce())
                            return false;
                    if (operators.Count == 0)
                        return false;
                    operators.Pop();
                }
                else if (Precedence(token) > 0)
                {
                    while (operators.Count > 0 && Precedence(operators.Peek()) >= Precedence(token))
                        if (!Reduce())
                            return false;
                    operators.Push(token);
                }
                else
                    values.Push(token == "true" || (token != "false" && symbols.Contains(token)));
            }
            while (operators.Count > 0)
                if (!Reduce())
                    return false;
            return values.Count == 1 && values.Pop();

            bool Reduce()
            {
                string op = operators.Pop();
                if (op == "(" || values.Count < (op == "!" ? 1 : 2))
                    return false;
                bool right = values.Pop();
                values.Push(
                    op switch
                    {
                        "!" => !right,
                        "==" => values.Pop() == right,
                        "!=" => values.Pop() != right,
                        "&&" => values.Pop() && right,
                        _ => values.Pop() || right,
                    }
                );
                return true;
            }

            static int Precedence(string op) =>
                op switch
                {
                    "!" => 4,
                    "==" or "!=" => 3,
                    "&&" => 2,
                    "||" => 1,
                    _ => 0,
                };
        }
#endif

        private static string ValidationUpdateCode(string code)
        {
            var chars = new string(' ', code.Length).ToCharArray();
            foreach (Match method in Regex.Matches(code, @"\bvoid\s+Update\s*\(\s*\)\s*(\{|=>)", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)))
            {
                int start = method.Index + method.Length;
                int end = start;
                if (method.Groups[1].Value == "=>")
                {
                    int semicolon = code.IndexOf(';', start);
                    end = semicolon < 0 ? code.Length : semicolon;
                }
                else
                {
                    int depth = 1;
                    while (end < code.Length && depth > 0)
                    {
                        if (code[end] == '{')
                            depth++;
                        else if (code[end] == '}')
                            depth--;
                        if (depth > 0)
                            end++;
                    }
                }
                for (int i = start; i < end; i++)
                    chars[i] = code[i];
            }
            return new string(chars);
        }

        private static void AddValidationWarning(string source, int index, string id, string message, List<string> errors)
        {
            int line = 1,
                lineStart = 0;
            // CR, LF and CRLF end a line, as in every other caller-visible coordinate.
            for (int i = 0; i < index; i++)
                if (source[i] == '\n' || source[i] == '\r' && (i + 1 >= source.Length || source[i + 1] != '\n'))
                {
                    line++;
                    lineStart = i + 1;
                }
            errors.Add($"WARNING: {message} [{id}] (Line {line}, Column {index - lineStart + 1})");
        }

        /// <summary>
        /// Checks for duplicate method signatures (same name + param types + scope).
        /// Catches corruption from anchor_replace overshoot and similar edit mistakes.
        /// Runs at Basic level since duplicates are structural errors, not style warnings.
        /// </summary>
        private static void CheckDuplicateMethodSignatures(string contents, System.Collections.Generic.List<string> errors)
        {
            // This view needs token boundaries, not source offsets. Collapse masked
            // comments/literals and whitespace so a large generated comment does not
            // become millions of regex start positions or per-position scope entries.
            var code = new System.Text.StringBuilder(Math.Min(contents.Length, 65536));
            var lexer = new CSharpLexer(contents);
            bool separator = true;
            while (lexer.Advance(out char c))
            {
                if (lexer.InNonCode || char.IsWhiteSpace(c))
                {
                    if (!separator)
                        code.Append(' ');
                    separator = true;
                }
                else
                {
                    code.Append(c);
                    separator = false;
                }
            }
            var codeOnly = code.ToString();

            // Step 2: Build containing type name at each position via single pass
            var typePattern = new Regex(
                NamespaceDeclaration
                    + @"(?=\{)|\b(?:class|struct|interface|record(?:\s+(?:class|struct))?)\s+(?<type>"
                    + Identifier
                    + @")\s*(?:<(?<parameters>[^>{};]+)>)?",
                RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(2)
            );
            // Map opening-brace position -> fully qualified type name
            var typeBraceMap = new System.Collections.Generic.Dictionary<int, string>();
            {
                var typeMatches = typePattern.Matches(codeOnly);
                // Pre-scan: for each type declaration, find its opening brace and record full name
                // We need to process in order and track nesting, so do a single forward pass
                var preStack = new System.Collections.Generic.List<(string name, int openDepth)>();
                int preBd = 0;
                int nextTm = 0;
                for (int i = 0; i < codeOnly.Length; i++)
                {
                    while (nextTm < typeMatches.Count && typeMatches[nextTm].Index == i)
                    {
                        int bp = codeOnly.IndexOf('{', typeMatches[nextTm].Index + typeMatches[nextTm].Length);
                        if (bp >= 0)
                        {
                            var declaration = typeMatches[nextTm];
                            string tn = declaration.Groups["type"].Success
                                ? declaration.Groups["type"].Value.TrimStart('@')
                                : Regex.Replace(declaration.Groups["namespace"].Value, @"[\s@]+", "");
                            if (declaration.Groups["parameters"].Success)
                                tn += "`" + CountTopLevelParams(declaration.Groups["parameters"].Value);
                            string fn = preStack.Count > 0 ? preStack[preStack.Count - 1].name + "." + tn : tn;
                            typeBraceMap[bp] = fn;
                        }
                        nextTm++;
                    }
                    if (codeOnly[i] == '{')
                    {
                        if (typeBraceMap.TryGetValue(i, out string mappedType))
                            preStack.Add((mappedType, preBd));
                        preBd++;
                    }
                    else if (codeOnly[i] == '}')
                    {
                        preBd = Math.Max(0, preBd - 1);
                        if (preStack.Count > 0 && preStack[preStack.Count - 1].openDepth == preBd)
                            preStack.RemoveAt(preStack.Count - 1);
                    }
                }
            }
            // Second pass: build per-position containing type array
            var containingTypeArr = new string[codeOnly.Length];
            var braceDepthArr = new int[codeOnly.Length];
            var typeMemberDepthArr = new int[codeOnly.Length];
            {
                var stack = new System.Collections.Generic.List<(string name, int openDepth)>();
                int bd2 = 0;
                string current = "";
                for (int i = 0; i < codeOnly.Length; i++)
                {
                    containingTypeArr[i] = current;
                    braceDepthArr[i] = bd2;
                    typeMemberDepthArr[i] = stack.Count > 0 ? stack[stack.Count - 1].openDepth + 1 : -1;

                    if (codeOnly[i] == '{')
                    {
                        if (typeBraceMap.TryGetValue(i, out string tn))
                        {
                            stack.Add((tn, bd2));
                            current = tn;
                        }
                        bd2++;
                    }
                    else if (codeOnly[i] == '}')
                    {
                        bd2 = Math.Max(0, bd2 - 1);
                        if (stack.Count > 0 && stack[stack.Count - 1].openDepth == bd2)
                        {
                            stack.RemoveAt(stack.Count - 1);
                            current = stack.Count > 0 ? stack[stack.Count - 1].name : "";
                        }
                    }
                }
            }

            // Step 3: Match method signatures on code-only text (includes => for expression-bodied)
            var methodSigPattern = new Regex(
                @"(?:(?:public|private|protected|internal|static|virtual|override|abstract|sealed|async|new|(?<partial>partial))\s+)*(\S+)\s+(\w+)\s*\(([^)]*)\)\s*(?:where\s+\S+\s*:\s*\S+\s*)?(?<body>[{;]|=>)",
                RegexOptions.Multiline | RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(2)
            );
            var sigMatches = methodSigPattern.Matches(codeOnly);
            var seen = new Dictionary<string, (bool definition, bool implementation, bool ordinary)>(StringComparer.Ordinal);
            foreach (Match sm in sigMatches)
            {
                string returnType = sm.Groups[1].Value;
                string methodName = sm.Groups[2].Value;
                if (string.Equals(returnType, "new", StringComparison.Ordinal))
                    continue; // constructor invocation, not a method declaration
                // A punctuation "return type" means this match is a CALL, not a declaration:
                // the opening brace of a method body ("{ Foo();") or an expression-bodied
                // member ("=> Foo();"). Both sit at class-member depth, so the brace-depth
                // guard below cannot reject them.
                if (returnType.Length == 0)
                    continue;
                char returnTypeStart = returnType[0];
                if (!char.IsLetter(returnTypeStart) && returnTypeStart != '_' && returnTypeStart != '@' && returnTypeStart != '(')
                    continue;
                if (IsCSharpKeyword(methodName))
                    continue;
                int paramCount = CountTopLevelParams(sm.Groups[3].Value);
                string paramTypes = ExtractParamTypes(sm.Groups[3].Value);
                string containingType = containingTypeArr[sm.Index];
                if (string.IsNullOrEmpty(containingType))
                    continue;
                if (braceDepthArr[sm.Index] != typeMemberDepthArr[sm.Index])
                    continue;
                string key = $"{containingType}/{methodName}/{paramCount}/{paramTypes}";
                seen.TryGetValue(key, out var prior);
                bool partial = sm.Groups["partial"].Success;
                bool definition = partial && sm.Groups["body"].Value == ";";
                bool implementation = partial && !definition;
                if (prior.ordinary || (prior.definition && !implementation) || (prior.implementation && !definition))
                    errors.Add(
                        $"ERROR: Duplicate method signature detected: '{methodName}' with {paramCount} parameter(s). This may indicate a corrupted edit."
                    );
                seen[key] = (prior.definition || definition, prior.implementation || implementation, prior.ordinary || !partial);
            }
        }

        private static readonly System.Collections.Generic.HashSet<string> CSharpKeywords = new System.Collections.Generic.HashSet<string>(
            System.StringComparer.Ordinal
        )
        {
            "if",
            "else",
            "for",
            "foreach",
            "while",
            "do",
            "switch",
            "case",
            "try",
            "catch",
            "finally",
            "throw",
            "return",
            "yield",
            "await",
            "lock",
            "using",
            "fixed",
            "checked",
            "unchecked",
            "typeof",
            "sizeof",
            "nameof",
            "default",
            "new",
            "stackalloc",
            "when",
            "in",
            "is",
            "as",
            "ref",
            "out",
            "params",
            "this",
            "base",
            "null",
            "true",
            "false",
            "get",
            "set",
            "var",
            "dynamic",
            "where",
            "from",
            "select",
            "group",
            "into",
            "orderby",
            "join",
            "let",
            "on",
            "equals",
            "by",
            "ascending",
            "descending",
        };

        private static bool IsCSharpKeyword(string name) => CSharpKeywords.Contains(name);

        /// <summary>
        /// Validates semantic rules and common coding issues
        /// </summary>
        private static void ValidateSemanticRules(string contents, System.Collections.Generic.List<string> errors)
        {
            // Check for potential memory leaks
            contents = ValidationCodeOnly(contents);
            string update = ValidationUpdateCode(contents);
            if (Regex.IsMatch(update, @"\bnew\s+", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)))
            {
                errors.Add("WARNING: Creating objects in Update() may cause memory issues");
            }

            // Check for magic numbers
            var magicNumberPattern = new Regex(@"\b\d+\.?\d*f?\b(?!\s*[;})\]])", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
            var matches = magicNumberPattern.Matches(contents);
            if (matches.Count > 5)
            {
                errors.Add("WARNING: Consider using named constants instead of magic numbers");
            }

            // Check for long methods (simple line count check)
            var methodPattern = new Regex(
                @"(public|private|protected|internal)?\s*(static)?\s*\w+\s+\w+\s*\([^)]*\)\s*{",
                RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(2)
            );
            var methodMatches = methodPattern.Matches(contents);
            foreach (Match match in methodMatches)
            {
                int startIndex = match.Index;
                int braceCount = 0;
                int lineCount = 0;
                bool inMethod = false;

                for (int i = startIndex; i < contents.Length; i++)
                {
                    if (contents[i] == '{')
                    {
                        braceCount++;
                        inMethod = true;
                    }
                    else if (contents[i] == '}')
                    {
                        braceCount--;
                        if (braceCount == 0 && inMethod)
                            break;
                    }
                    else if (contents[i] == '\n' && inMethod)
                    {
                        lineCount++;
                    }
                }

                if (lineCount > 50)
                {
                    errors.Add("WARNING: Method is very long, consider breaking it into smaller methods");
                    break; // Only report once
                }
            }

            // Check for proper exception handling
            if (contents.Contains("catch") && contents.Contains("catch()"))
            {
                errors.Add("WARNING: Empty catch blocks should be avoided");
            }

            // Check for proper async/await usage
            if (contents.Contains("async ") && !contents.Contains("await"))
            {
                errors.Add("WARNING: Async method should contain await or return Task");
            }
        }

        //TODO: A easier way for users to update incorrect scripts (now duplicated with the updateScript method and need to also update server side, put aside for now)
        /// <summary>
        /// Public method to validate script syntax with configurable validation level
        /// Returns detailed validation results including errors and warnings
        /// </summary>
        // public static object ValidateScript(JObject @params)
        // {
        //     string contents = @params["contents"]?.ToString();
        //     string validationLevel = @params["validationLevel"]?.ToString() ?? "standard";

        //     if (string.IsNullOrEmpty(contents))
        //     {
        //         return new ErrorResponse("Contents parameter is required for validation.");
        //     }

        //     // Parse validation level
        //     ValidationLevel level = ValidationLevel.Standard;
        //     switch (validationLevel.ToLower())
        //     {
        //         case "basic": level = ValidationLevel.Basic; break;
        //         case "standard": level = ValidationLevel.Standard; break;
        //         case "comprehensive": level = ValidationLevel.Comprehensive; break;
        //         case "strict": level = ValidationLevel.Strict; break;
        //         default:
        //             return new ErrorResponse($"Invalid validation level: '{validationLevel}'. Valid levels are: basic, standard, comprehensive, strict.");
        //     }

        //     // Perform validation
        //     bool isValid = ValidateScriptSyntax(contents, level, out string[] validationErrors);

        //     var errors = validationErrors?.Where(e => e.StartsWith("ERROR:")).ToArray() ?? new string[0];
        //     var warnings = validationErrors?.Where(e => e.StartsWith("WARNING:")).ToArray() ?? new string[0];

        //     var result = new
        //     {
        //         isValid = isValid,
        //         validationLevel = validationLevel,
        //         errorCount = errors.Length,
        //         warningCount = warnings.Length,
        //         errors = errors,
        //         warnings = warnings,
        //         summary = isValid
        //             ? (warnings.Length > 0 ? $"Validation passed with {warnings.Length} warnings" : "Validation passed with no issues")
        //             : $"Validation failed with {errors.Length} errors and {warnings.Length} warnings"
        //     };

        //     if (isValid)
        //     {
        //         return new SuccessResponse("Script validation completed successfully.", result);
        //     }
        //     else
        //     {
        //         return new ErrorResponse("Script validation failed.", result);
        //     }
        // }
    }

    // Debounced refresh/compile scheduler to coalesce bursts of edits
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    static class RefreshDebounce
    {
        private static readonly object _lock = new object();
        private static readonly HashSet<string> _paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> _scheduledPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static string[] _activePaths;
        private static bool _processing;

        // The timestamp of the most recent schedule request.
        private static DateTime _lastRequest;

        // Guard to ensure we only have a single ticking callback running.
        private static bool _scheduled;
        private static bool _compilePending;
        private static bool _stopped;
        private static TimeSpan _window;
        private static EditorApplication.CallbackFunction _tickCallback;
        private static long _callbackGeneration;

        internal static bool HasPendingNativeRefresh
        {
            get
            {
                lock (_lock)
                    return _scheduled && !EditorApplication.isPlayingOrWillChangePlaymode;
            }
        }

        static RefreshDebounce()
        {
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            EditorApplication.quitting += Stop;
            EditorApplication.playModeStateChanged += OnPlayModeChanged;
        }

        public static void Schedule(string relPath, TimeSpan window)
        {
            // Record that work is pending and track the path in a threadsafe way.
            lock (_lock)
            {
                if (_stopped)
                    throw new InvalidOperationException("The deferred script refresh scheduler is shutting down.");
                if (!string.IsNullOrEmpty(relPath))
                    _paths.Add(relPath);
                if (_processing)
                {
                    // A callback may save another script during import. This new
                    // request must not also authorize replay of a failed batch path.
                    if (!string.IsNullOrEmpty(relPath))
                        _scheduledPaths.Add(relPath);
                }
                else
                    _scheduledPaths.UnionWith(_paths);
                _lastRequest = DateTime.UtcNow;
                _window = window;

                // Unity defers script compilation while playing. Keep the saved paths
                // for Edit Mode without making Play observation wait for that work.
                if (EditorApplication.isPlayingOrWillChangePlaymode)
                    return;

                // If a debounce timer is already scheduled it will pick up the new request.
                if (_scheduled || _processing)
                    return;

                _scheduled = true;
            }

            // Kick off a ticking callback that waits until the window has elapsed
            // from the last request before performing the refresh.
            ScheduleTick(window);
            // Nudge the editor loop so ticks run even if the window is unfocused
            EditorApplication.QueuePlayerLoopUpdate();
        }

        private static void Tick(TimeSpan window, long callbackGeneration)
        {
            if (callbackGeneration != _callbackGeneration)
                return;
            _tickCallback = null;
            bool ready;
            lock (_lock)
            {
                if (_stopped || !_scheduled || _processing)
                    return;
                // Only proceed once the debounce window has fully elapsed.
                ready = (DateTime.UtcNow - _lastRequest) >= window;
            }

            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                DetachCallback();
                return;
            }
            if (ManageScript.RequireExplicitConsent() != null)
            {
                CancelCallback();
                return;
            }

            if (!ready || NativeOperationBarriers.TryGetScriptRefreshBlocker(null, out _))
            {
                // The callback is still owned; it must not wait on its own queued marker.
                ScheduleTick(window);
                return;
            }

            lock (_lock)
            {
                _processing = true;
                _activePaths = _scheduledPaths.ToArray();
                _scheduledPaths.Clear();
            }
            try
            {
                RunReserved(
                    (import, compile) => ProcessPending(import, compile, message => McpLog.Error(message)),
                    ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport,
                    deferred: true
                );
            }
            catch (Exception error)
            {
                McpLog.Error("[ManageScript] Deferred refresh could not acquire or settle native ownership: " + error.Message);
            }
            finally
            {
                DetachCallback();
                lock (_lock)
                {
                    _processing = false;
                    _activePaths = null;
                }
                ResumeScheduled();
            }
        }

        internal static void ImportNow(string path, ImportAssetOptions options) =>
            RunReserved(
                (import, compile) =>
                {
                    import(path);
                    compile();
                },
                options,
                deferred: false
            );

        private static void RunReserved(Action<Action<string>, Action> run, ImportAssetOptions options, bool deferred)
        {
            // Imports can start and finish compilation before returning. Publish
            // ownership before entering Unity and don't request that cycle twice.
            var reservation = CompilationJobTracker.Reservation;
            string generation = reservation.Reserve(
                Guid.NewGuid().ToString("N"),
                EditorApplication.timeSinceStartup + 60,
                refreshing: true,
                requestedDuringPlay: !deferred && EditorApplication.isPlaying
            );
            bool nativeInvoked = false;
            bool nativeInvocationFailed = false;
            void InvokeNative(Action invocation)
            {
                // A refusal before the next call does not invalidate completion
                // evidence for earlier successful imports in this batch.
                // A queue created during this import must wait for our cycle.
                // Only a queue already present at admission can block this owner.
                Revalidate(generation, deferred, nativeInvoked);
                reservation.BeginNative(generation);
                nativeInvoked = true;
                try
                {
                    invocation();
                }
                catch
                {
                    nativeInvocationFailed = true;
                    throw;
                }
                reservation.NativeReturned(generation);
            }
            try
            {
                run(
                    p => InvokeNative(() => AssetDatabase.ImportAsset(p, options)),
                    () =>
                    {
                        if (!reservation.CompleteRefreshDecision(generation))
                            InvokeNative(() => UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation());
                    }
                );
            }
            finally
            {
                if (nativeInvocationFailed)
                    reservation.InvocationFailed(generation);
                else if (!nativeInvoked)
                    reservation.AbortBeforeStart(generation);
                else
                    reservation.CompleteRefreshDecision(generation);
            }
        }

        private static void Revalidate(string generation, bool deferred, bool alreadyStarted)
        {
            if (_stopped || (deferred && EditorApplication.isPlayingOrWillChangePlaymode) || ManageScript.RequireExplicitConsent() != null)
                throw new InvalidOperationException("Script refresh was cancelled before its native invocation.");
            if (CompilationJobTracker.Reservation.State?.Generation != generation)
                throw new InvalidOperationException("Script refresh no longer owns its compilation reservation.");
            if (NativeOperationBarriers.TryGetScriptRefreshBlocker(generation, out var blocker, ignoreQueue: deferred || alreadyStarted))
                throw new InvalidOperationException("Script refresh blocked: " + blocker.Reason);
        }

        private static void ScheduleTick(TimeSpan window)
        {
            long generation = ++_callbackGeneration;
            _tickCallback = () => Tick(window, generation);
            EditorApplication.delayCall += _tickCallback;
        }

        private static void CancelCallback()
        {
            DetachCallback();
            lock (_lock)
                _scheduledPaths.Clear();
        }

        private static void DetachCallback()
        {
            _callbackGeneration++;
            if (_tickCallback != null)
                EditorApplication.delayCall -= _tickCallback;
            _tickCallback = null;
            lock (_lock)
                _scheduled = false;
        }

        private static void OnPlayModeChanged(PlayModeStateChange state)
        {
            if (state != PlayModeStateChange.EnteredEditMode)
            {
                DetachCallback();
                return;
            }
            ResumeScheduled();
        }

        private static void ResumeScheduled()
        {
            lock (_lock)
            {
                if (_stopped || _processing || _scheduled || _scheduledPaths.Count == 0 || EditorApplication.isPlayingOrWillChangePlaymode)
                    return;
                _scheduled = true;
            }
            ScheduleTick(_window);
            EditorApplication.QueuePlayerLoopUpdate();
        }

        private static void Stop()
        {
            _stopped = true;
            CancelCallback();
            // Uninvoked work cannot cross a reload. Source files are already saved;
            // only an actual native reservation survives via its existing checkpoint.
            lock (_lock)
            {
                _paths.Clear();
                _compilePending = false;
            }
        }

        // One attempt per scheduled batch. A later Schedule explicitly retries retained work.
        private static void ProcessPending(Action<string> import, Action compile, Action<string> reportFailure)
        {
            string[] batch;
            lock (_lock)
            {
                batch = _processing ? _activePaths : _paths.ToArray();
                foreach (string path in batch)
                    _paths.Remove(path);
            }
            int next = 0;
            try
            {
                for (; next < batch.Length; next++)
                {
                    import(ManageScriptRefreshHelpers.SanitizeAssetsPath(batch[next]));
                    lock (_lock)
                        _compilePending = true;
                }
                bool needsCompile;
                lock (_lock)
                    needsCompile = _compilePending;
                if (needsCompile)
                {
                    compile();
                    lock (_lock)
                        _compilePending = false;
                }
            }
            catch (Exception e)
            {
                lock (_lock)
                    for (int i = next; i < batch.Length; i++)
                        _paths.Add(batch[i]);
                reportFailure(
                    "[ManageScript] Deferred refresh failed: "
                        + e.Message
                        + ". Saved source was not replayed. Remaining imports and compilation are retained. "
                        + "Inspect native compilation/recovery status before explicitly scheduling another refresh or refreshing manually."
                );
            }
        }
    }

    static class ManageScriptRefreshHelpers
    {
        public static string SanitizeAssetsPath(string p)
        {
            if (string.IsNullOrEmpty(p))
                return p;
            p = AssetPathUtility.NormalizeSeparators(p).Trim();
            if (p.StartsWith("mcpforunity://path-v2/", StringComparison.OrdinalIgnoreCase))
                p = Uri.UnescapeDataString(p.Substring("mcpforunity://path-v2/".Length));
            else if (p.StartsWith("mcpforunity://path/", StringComparison.OrdinalIgnoreCase))
                p = p.Substring("mcpforunity://path/".Length);
            if (!p.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                p = "Assets/" + p.TrimStart('/');
            return p;
        }

        public static void ScheduleScriptRefresh(string relPath)
        {
            var sp = SanitizeAssetsPath(relPath);
            RefreshDebounce.Schedule(sp, TimeSpan.FromMilliseconds(200));
        }

        public static void ImportAndRequestCompile(string relPath, bool synchronous = true)
        {
            var sp = SanitizeAssetsPath(relPath);
            var opts = ImportAssetOptions.ForceUpdate;
            if (synchronous)
                opts |= ImportAssetOptions.ForceSynchronousImport;
            RefreshDebounce.ImportNow(sp, opts);
        }
    }
}
