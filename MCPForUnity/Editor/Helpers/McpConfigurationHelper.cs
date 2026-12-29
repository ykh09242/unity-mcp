using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using MCPForUnity.Editor.Clients;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Dependencies;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Helpers
{
    /// <summary>
    /// Shared helper for MCP client configuration management with sophisticated
    /// logic for preserving existing configs and handling different client types
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public static class McpConfigurationHelper
    {
        private const string LOCK_CONFIG_KEY = EditorPrefKeys.LockCursorConfig;

        /// <summary>
        /// Writes MCP configuration to the specified path using sophisticated logic
        /// that preserves existing configuration and only writes when necessary
        /// </summary>
        public static string WriteMcpConfiguration(string configPath, McpClient mcpClient = null) => WriteMcpConfiguration(configPath, mcpClient, null);

        internal static string WriteMcpConfiguration(
            string configPath,
            McpClient mcpClient,
            Action beforeComparison,
            GeneratedClientConfigOwnership.AutomaticRefresh automatic = null,
            bool recordOwnership = false
        )
        {
            // 0) Respect explicit lock (hidden pref or UI toggle)
            try
            {
                if (EditorPrefs.GetBool(LOCK_CONFIG_KEY, false))
                    return "Skipped (locked)";
            }
            catch { }

            // Read existing config if it exists
            string existingJson = null;
            byte[] snapshot = null;
            Encoding encoding = new UTF8Encoding(false, true);
            ClientConfigurationChangeService.ValidatePath(configPath);
            if (File.Exists(configPath))
            {
                try
                {
                    snapshot = File.ReadAllBytes(configPath);
                    existingJson = DecodeJsonConfiguration(snapshot, out encoding);
                }
                catch (Exception e)
                {
                    McpLog.Warn($"Error reading existing config: {e.Message}.");
                    throw new IOException("Existing configuration could not be read and was not changed.", e);
                }
            }

            // Parse the existing JSON while preserving all properties
            JsonConfigSource document;
            try
            {
                document = new JsonConfigSource(existingJson, allowBlank: true);
            }
            catch (JsonException e)
            {
                throw new FormatException("Existing configuration must be a JSON object without duplicate properties and was not changed.", e);
            }

            if (automatic != null)
            {
                var existing = ConfigJsonBuilder.ExistingUnityNode(document.Root, mcpClient);
                automatic.ValidateEntry(configPath, existing?.ToString(Formatting.None));
                if (mcpClient?.name == StdioHttpProxy.Desktop && (StdioHttpProxy.IsProxy(existing) || StdioHttpProxy.Enabled(mcpClient.name)))
                    throw new ConfigurationConflictException();
            }
            bool useHttp = automatic?.MigrationOnly != true && EditorConfigurationCache.Instance.UseHttpTransport && mcpClient?.SupportsHttpTransport != false;
            string uvxPath = useHttp ? null : MCPServiceLocator.Paths.GetUvxPath();
            if (!useHttp && string.IsNullOrEmpty(uvxPath))
                return PathResolverService.UvxUnavailableMessage;

            var inputs =
                useHttp ? CaptureStaticHttpInputs()
                : automatic != null && (automatic.MigrationOnly || mcpClient?.name == StdioHttpProxy.Desktop)
                    ? ClientConfigurationChangeService.CaptureStdioInputs()
                : null;
            string mergedJson = document.Edit(root => ConfigJsonBuilder.ApplyUnityServerToExistingConfig(root, uvxPath, mcpClient, inputs, addSchema: true));
            // Ownership fingerprints include property order. Use the entry actually emitted.
            var written = automatic != null || recordOwnership ? ConfigJsonBuilder.ExistingUnityNode(new JsonConfigSource(mergedJson).Root, mcpClient) : null;
            if (automatic != null)
            {
                string property = string.IsNullOrEmpty(mcpClient?.HttpUrlProperty) ? "url" : mcpClient.HttpUrlProperty;
                string endpoint = (string)written?[property];
                beforeComparison += () => automatic.ValidateProposal(endpoint);
            }

            EnsureConfigDirectoryExists(configPath);
            if (mergedJson == existingJson)
                CheckUnchangedConfiguration(configPath, snapshot, beforeComparison);
            else
                WriteGuardedConfiguration(configPath, mergedJson, snapshot, beforeComparison, encoding);
            if (recordOwnership)
            {
                GeneratedClientConfigOwnership.Record(
                    "Json",
                    configPath,
                    JsonFileMcpConfigurator.IsGeneratedStdioEntry(written) ? written.ToString(Formatting.None) : null
                );
            }

            return "Configured successfully";
        }

        internal static ClientConfigurationInputs CaptureStaticHttpInputs()
        {
            var connection = HttpEndpointUtility.CaptureConnectionSettings();
            var headers = connection.GetAuthHeaders();
            RequireStaticHttpAuthentication(connection.Remote, headers);
            return new ClientConfigurationInputs(true, connection.McpRpcUrl, null, null, headers, null, connection.Remote, null, null, false);
        }

        internal static void RequireStaticHttpAuthentication(bool remote, IDictionary<string, string> headers)
        {
            if (JsonFileMcpConfigurator.AuthenticationPrerequisite(remote, headers) is string prerequisite)
                throw new ConfigurationAuthenticationUnavailableException(prerequisite);
        }

        internal sealed class ConfigurationAuthenticationUnavailableException : InvalidOperationException
        {
            internal ConfigurationAuthenticationUnavailableException(string message)
                : base(message) { }
        }

        /// <summary>
        /// Configures a Codex client with sophisticated TOML handling
        /// </summary>
        public static string ConfigureCodexClient(string configPath, McpClient mcpClient) => ConfigureCodexClient(configPath, mcpClient, null);

        internal static string ConfigureCodexClient(
            string configPath,
            McpClient mcpClient,
            Action beforeComparison,
            GeneratedClientConfigOwnership.AutomaticRefresh automatic = null,
            bool recordOwnership = false
        )
        {
            try
            {
                if (EditorPrefs.GetBool(LOCK_CONFIG_KEY, false))
                    return "Skipped (locked)";
            }
            catch { }

            string existingToml = string.Empty;
            byte[] snapshot = null;
            ClientConfigurationChangeService.ValidatePath(configPath);
            if (File.Exists(configPath))
            {
                try
                {
                    snapshot = File.ReadAllBytes(configPath);
                    existingToml = DecodeConfiguration(snapshot, out _);
                }
                catch (Exception e)
                {
                    McpLog.Warn($"UnityMCP: Failed to read Codex config '{configPath}': {e.Message}");
                    throw new IOException("Existing Codex configuration could not be read and was not changed.", e);
                }
            }

            if (automatic != null)
            {
                automatic.ValidateEntry(configPath, CodexMcpConfigurator.GeneratedStdioEntry(existingToml));
            }
            bool useHttp = automatic?.MigrationOnly != true && EditorConfigurationCache.Instance.UseHttpTransport;
            string uvxPath = useHttp ? null : MCPServiceLocator.Paths.GetUvxPath();
            if (!useHttp && string.IsNullOrEmpty(uvxPath))
            {
                return PathResolverService.UvxUnavailableMessage;
            }

            var inputs = automatic?.MigrationOnly == true ? ClientConfigurationChangeService.CaptureStdioInputs() : null;
            string updatedToml = CodexConfigHelper.UpsertCodexServerBlock(existingToml, uvxPath, inputs);
            if (automatic != null)
            {
                if (!CodexConfigHelper.TryParseCodexServer(updatedToml, out _, out _, out string endpoint))
                    throw new ConfigurationConflictException();
                beforeComparison += () => automatic.ValidateProposal(endpoint);
            }

            if (snapshot != null && string.Equals(updatedToml, existingToml, StringComparison.Ordinal))
            {
                // An unchanged entry leaves the file, its timestamps and its bytes untouched.
                CheckUnchangedConfiguration(configPath, snapshot, beforeComparison);
            }
            else
            {
                EnsureConfigDirectoryExists(configPath);
                bool bom = snapshot != null && snapshot.Length >= 3 && snapshot[0] == 0xEF && snapshot[1] == 0xBB && snapshot[2] == 0xBF;
                WriteGuardedConfiguration(configPath, updatedToml, snapshot, beforeComparison, new UTF8Encoding(bom));
            }
            if (recordOwnership)
                GeneratedClientConfigOwnership.Record("Codex", configPath, CodexMcpConfigurator.GeneratedStdioEntry(updatedToml));

            return "Configured successfully";
        }

        /// <summary>
        /// Gets the appropriate config file path for the given MCP client based on OS
        /// </summary>
        public static string GetClientConfigPath(McpClient mcpClient)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return mcpClient.windowsConfigPath;
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                return string.IsNullOrEmpty(mcpClient.macConfigPath) ? mcpClient.linuxConfigPath : mcpClient.macConfigPath;
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                return mcpClient.linuxConfigPath;
            }
            else
            {
                return mcpClient.linuxConfigPath; // fallback
            }
        }

        /// <summary>
        /// Creates the directory for the config file if it doesn't exist
        /// </summary>
        public static void EnsureConfigDirectoryExists(string configPath)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(configPath));
        }

        public static string ExtractUvxUrl(string[] args)
        {
            if (args == null)
                return null;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], "--from", StringComparison.OrdinalIgnoreCase))
                {
                    return args[i + 1];
                }
            }
            return null;
        }

        public static bool PathsEqual(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
                return false;
            // Package specs can contain characters that Mono rejects in file paths.
            if (string.Equals(a.Trim(), b.Trim(), StringComparison.Ordinal))
                return true;
            try
            {
                string na = Path.GetFullPath(a.Trim());
                string nb = Path.GetFullPath(b.Trim());
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    return string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
                }
                return string.Equals(na, nb, StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        internal static string DecodeConfiguration(byte[] bytes, out bool bom)
        {
            bom = bytes != null && bytes.Length >= 3 && bytes[0] == 239 && bytes[1] == 187 && bytes[2] == 191;
            if (bytes == null)
                return "";
            try
            {
                string text = new UTF8Encoding(false, true).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
                if (text.IndexOf('\0') >= 0)
                    throw new FormatException("Configuration must be UTF-8 text.");
                return text;
            }
            catch (DecoderFallbackException ex)
            {
                throw new FormatException("Configuration must be UTF-8 text.", ex);
            }
        }

        private static bool MatchesExpectedFile(string path, byte[] expected)
        {
            ClientConfigurationChangeService.ValidatePath(path);
            if (!File.Exists(path))
                return expected == null;
            if (expected == null)
                return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length != expected.Length)
                return false;
            var buffer = new byte[8192];
            int offset = 0,
                read;
            while ((read = stream.Read(buffer, 0, Math.Min(buffer.Length, expected.Length - offset))) != 0)
            {
                for (int index = 0; index < read; index++)
                    if (buffer[index] != expected[offset + index])
                        return false;
                offset += read;
            }
            return offset == expected.Length && stream.ReadByte() == -1;
        }

        internal static string DecodeJsonConfiguration(byte[] snapshot, out Encoding encoding)
        {
            encoding = new UTF8Encoding(false, true);
            if (snapshot == null)
                return "";
            using var stream = new MemoryStream(snapshot, false);
            using var reader = new StreamReader(stream, encoding, true);
            reader.Peek();
            encoding = (Encoding)reader.CurrentEncoding.Clone();
            encoding.DecoderFallback = DecoderFallback.ExceptionFallback;
            encoding.EncoderFallback = EncoderFallback.ExceptionFallback;
            int preamble = encoding.GetPreamble().Length;
            string text = encoding.GetString(snapshot, preamble, snapshot.Length - preamble);
            if (text.IndexOf('\0') >= 0)
                throw new FormatException("Unexpected NUL in the configuration.");
            return text;
        }

        internal sealed class ConfigurationConflictException : IOException { }

        internal sealed class ConfigurationRecoveryException : IOException
        {
            internal ConfigurationRecoveryException(string backup, Exception error = null)
                : base($"Configuration changed during publication. Inspect the target and recovery file '{backup}' before retrying.", error) { }
        }

        internal static ConfigurationRecoveryException FindRecovery(Exception error)
        {
            if (error is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                    if (FindRecovery(inner) is { } found)
                        return found;
            }
            return error as ConfigurationRecoveryException ?? (error?.InnerException == null ? null : FindRecovery(error.InnerException));
        }

        private static readonly object guardedWriteGate = new object();

        internal static void CheckUnchangedConfiguration(string path, byte[] expected, Action beforeComparison)
        {
            lock (guardedWriteGate)
            {
                beforeComparison?.Invoke();
                if (!MatchesExpectedFile(path, expected))
                    throw new ConfigurationConflictException();
            }
        }

        internal static void WriteGuardedConfiguration(string path, string contents, byte[] expected, Action beforeComparison, Encoding encoding = null)
        {
            lock (guardedWriteGate)
                WriteAtomicFileCore(path, contents, expected, true, beforeComparison, encoding);
        }

        public static void WriteAtomicFile(string path, string contents, Encoding encoding = null) =>
            WriteAtomicFileCore(path, contents, null, false, null, encoding);

        internal static void WriteAtomicFileCore(
            string path,
            string contents,
            byte[] expected,
            bool compare,
            Action beforeComparison,
            Encoding encoding = null,
            Action<string, string, string> replace = null,
            Action afterBackup = null
        )
        {
            ClientConfigurationChangeService.ValidatePath(path);
            string attempt = Guid.NewGuid().ToString("N");
            string tmp = path + "." + attempt + ".tmp";
            string backup = path + "." + attempt + ".backup";
            bool writeDone = false;
            bool backupCreated = false;
            try
            {
                File.WriteAllText(tmp, contents, encoding ?? new UTF8Encoding(false));
                if (compare)
                {
                    beforeComparison?.Invoke();
                    if (!MatchesExpectedFile(path, expected))
                        throw new ConfigurationConflictException();
                }
                ClientConfigurationChangeService.ValidatePath(path);
                try
                {
                    // An expected-absent target must never replace a file created after comparison.
                    if (compare && expected == null)
                        File.Move(tmp, path);
                    else
                    {
                        (replace ?? File.Replace)(tmp, path, backup);
                        if (compare)
                        {
                            // File.Replace is not compare-and-swap. Keep a displaced writer's
                            // version, even when the post-replacement read itself fails.
                            bool same;
                            try
                            {
                                same = MatchesExpectedFile(backup, expected);
                            }
                            catch (Exception error)
                            {
                                throw new ConfigurationRecoveryException(backup, error);
                            }
                            if (!same)
                                throw new ConfigurationRecoveryException(backup);
                        }
                    }
                    writeDone = true;
                }
                catch (FileNotFoundException)
                {
                    if (compare)
                        throw new ConfigurationConflictException();
                    File.Move(tmp, path);
                    writeDone = true;
                }
                catch (PlatformNotSupportedException)
                {
                    if (compare && expected == null)
                        throw;
                    if (compare || File.Exists(path))
                    {
                        File.Move(path, backup);
                        backupCreated = true;
                        afterBackup?.Invoke();
                        if (compare && !MatchesExpectedFile(backup, expected))
                            throw new ConfigurationConflictException();
                    }
                    File.Move(tmp, path);
                    writeDone = true;
                }
            }
            catch (Exception ex)
            {
                if (!writeDone && backupCreated)
                {
                    // Never overwrite a file another owner published after the backup move.
                    try
                    {
                        File.Move(backup, path);
                    }
                    catch (Exception rollback)
                    {
                        throw new ConfigurationRecoveryException(backup, new AggregateException(ex, rollback));
                    }
                }
                if (ex is ConfigurationConflictException || ex is ConfigurationRecoveryException)
                    throw;
                throw new Exception($"Failed to write config file '{path}': {ex.Message}", ex);
            }
            finally
            {
                try
                {
                    if (File.Exists(tmp))
                        File.Delete(tmp);
                }
                catch { }
                try
                {
                    if (writeDone && File.Exists(backup))
                        File.Delete(backup);
                }
                catch { }
            }
        }
    }
}
