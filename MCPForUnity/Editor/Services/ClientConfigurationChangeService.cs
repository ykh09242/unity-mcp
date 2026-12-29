using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using MCPForUnity.Editor.Clients;
using MCPForUnity.Editor.Clients.Configurators;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.External.Tommy;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace MCPForUnity.Editor.Services
{
    internal sealed class ClientConfigurationInputs
    {
        internal readonly bool UseHttp,
            Remote,
            UseStdioHttpProxy,
            Locked;
        internal readonly string Endpoint,
            Command,
            SystemRoot,
            LocalHelperCommand;
        internal readonly string[] Args;
        internal readonly IDictionary<string, string> Headers;
        internal readonly bool? CodexHelperSupported;

        internal ClientConfigurationInputs(
            bool useHttp,
            string endpoint,
            string command,
            string[] args,
            IDictionary<string, string> headers,
            string systemRoot,
            bool remote,
            bool? codexHelperSupported,
            string localHelperCommand,
            bool locked
        )
        {
            UseHttp = useHttp;
            Endpoint = endpoint;
            Command = command;
            Args = args?.ToArray() ?? Array.Empty<string>();
            Headers = new SortedDictionary<string, string>(headers ?? new Dictionary<string, string>(), StringComparer.Ordinal);
            SystemRoot = systemRoot;
            Remote = remote;
            CodexHelperSupported = codexHelperSupported;
            LocalHelperCommand = localHelperCommand;
            Locked = locked;
        }

        internal ClientConfigurationInputs(JObject proxy, bool locked)
            : this(false, null, (string)proxy["command"], proxy["args"].ToObject<string[]>(), null, null, false, null, null, locked)
        {
            UseStdioHttpProxy = true;
        }

        internal string Fingerprint()
        {
            string serialized = JsonConvert.SerializeObject(
                new object[]
                {
                    UseHttp,
                    Endpoint,
                    Command,
                    Args,
                    Headers,
                    SystemRoot,
                    Remote,
                    CodexHelperSupported,
                    LocalHelperCommand,
                    Locked,
                    UseStdioHttpProxy,
                }
            );
            if (Encoding.UTF8.GetByteCount(serialized) > 65536)
                throw new ConfigurationLimitException();
            return ClientConfigurationChangeService.Hash(serialized);
        }
    }

    internal sealed class ClientConfigurationFileTarget
    {
        internal readonly object ClientIdentity;
        internal readonly string ClientId,
            Path,
            Format;
        internal readonly McpClient Descriptor;

        internal ClientConfigurationFileTarget(object clientIdentity, string clientId, string path, string format, McpClient descriptor)
        {
            ClientIdentity = clientIdentity;
            ClientId = clientId;
            Path = System.IO.Path.GetFullPath(path);
            Format = format;
            Descriptor = descriptor;
        }

        internal string Fingerprint() =>
            ClientConfigurationChangeService.Hash(
                JsonConvert.SerializeObject(
                    new object[]
                    {
                        ClientId,
                        Path,
                        Format,
                        Descriptor?.IsVsCodeLayout,
                        Descriptor?.ServerContainerKey,
                        Descriptor?.SupportsHttpTransport,
                        Descriptor?.HttpUrlProperty,
                        Descriptor?.HttpTypeValue,
                        Descriptor?.StdioTypeValue,
                        Descriptor?.EnsureEnvObject,
                        Descriptor?.StripEnvWhenNotRequired,
                        Descriptor?.DefaultUnityFields,
                    }
                )
            );
    }

    internal sealed class ConfigurationLockedException : InvalidOperationException
    {
        internal ConfigurationLockedException()
            : base("Configuration is locked. No settings were changed.") { }
    }

    internal sealed class ConfigurationLimitException : Exception { }

    internal sealed class ConfigurationPathException : IOException
    {
        internal ConfigurationPathException()
            : base("Choose a regular configuration file. A linked parent directory is supported.") { }
    }

    internal sealed class ConfigurationLayoutException : FormatException { }

    public sealed class ClientConfigurationPreview
    {
        public string Code { get; internal set; }
        public bool CanApply => Code == "prepared";
        public string DisplayText { get; internal set; }
        public string Operation { get; internal set; }
        internal ClientConfigurationFileTarget Target;
        internal IMcpClientConfigurator Client;
        internal string TargetHash,
            ContextHash,
            Proposed,
            OriginalEntry,
            OriginalOwnership;
        internal byte[] Original;
        internal Encoding FileEncoding;
    }

    public sealed class ClientConfigurationReceipt
    {
        internal ClientConfigurationFileTarget Target;
        internal IMcpClientConfigurator Client;
        internal string TargetHash,
            WrittenEntry,
            OriginalToml,
            WrittenToml,
            OriginalEntry,
            OriginalOwnership,
            WrittenOwnership;
    }

    public sealed class ClientConfigurationChangeResult
    {
        public string Code { get; internal set; }
        public ClientConfigurationReceipt Receipt { get; internal set; }
    }

    /// <summary>One reviewed change and one entry-scoped restore, held only in this editor domain.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    public sealed class ClientConfigurationChangeService
    {
        public static ClientConfigurationChangeService Shared { get; } = new ClientConfigurationChangeService();
        private readonly Func<string, ClientConfigurationInputs> capture;
        private readonly Func<IMcpClientConfigurator, ClientConfigurationFileTarget> resolve;
        private ClientConfigurationPreview pending;
        private ClientConfigurationReceipt undo;
        private Action beforeCommitComparison = null;
        private Func<bool> readLock = null;
        private const int FileLimit = 1024 * 1024;

        public ClientConfigurationChangeService()
            : this(Capture, Resolve)
        {
            readLock = ReadLock;
        }

        internal ClientConfigurationChangeService(
            Func<string, ClientConfigurationInputs> capture,
            Func<IMcpClientConfigurator, ClientConfigurationFileTarget> resolver
        )
        {
            this.capture = capture;
            resolve = resolver;
            readLock = () => false;
        }

        public void CancelPreview() => pending = null;

        internal ClientConfigurationReceipt RestoreReceiptFor(IMcpClientConfigurator client) =>
            undo != null && ReferenceEquals(undo.Client, client) ? undo : null;

        public ClientConfigurationPreview Prepare(IMcpClientConfigurator client)
        {
            pending = null;
            try
            {
                var target = resolve(client);
                if (target == null)
                    return Refused("unsupported_client");
                byte[] bytes = Read(target.Path);
                string document = Decode(bytes, out var encoding, target.Format == "json");
                string original = Entry(document, target);
                ValidatePreflight(document, target);
                var inputs = CaptureInputs(target);
                if (inputs.Locked)
                    return Refused("locked");
                string context = inputs.Fingerprint();
                ValidateInputs(inputs, target.Format);
                if (target.Format == "toml" && inputs.UseHttp && !inputs.Remote && inputs.CodexHelperSupported != true)
                    return Refused("capability_unavailable");
                string proposal;
                if (target.Format == "json")
                {
                    var source = new JsonConfigSource(document, allowBlank: true);
                    proposal = source.Edit(root =>
                    {
                        if (client is OpenCodeConfigurator)
                            OpenCodeConfigurator.ApplyConfiguration(root, inputs, bytes == null, target.Descriptor?.SchemaUrl);
                        else
                            ConfigJsonBuilder.ApplyUnityServerToExistingConfig(root, null, target.Descriptor, inputs, false);
                    });
                }
                else if (target.Format == "toml")
                {
                    proposal = CodexConfigHelper.UpsertCodexServerBlock(document, null, inputs);
                }
                else
                    return Refused("unsupported_client");
                if (encoding.GetByteCount(proposal) + encoding.GetPreamble().Length > FileLimit)
                    throw new ConfigurationLimitException();
                string proposedEntry = Entry(proposal, target);
                string operation =
                    SameEntry(original, proposedEntry, target.Format) ? "unchanged"
                    : original == null ? "create"
                    : "update";
                pending = new ClientConfigurationPreview
                {
                    Code = "prepared",
                    Target = target,
                    Client = client,
                    TargetHash = target.Fingerprint(),
                    ContextHash = context,
                    Original = bytes,
                    OriginalEntry = original,
                    OriginalOwnership = OwnershipFormat(target) is string ownershipFormat
                        ? GeneratedClientConfigOwnership.Receipt(ownershipFormat, target.Path)
                        : null,
                    Proposed = proposal,
                    FileEncoding = encoding,
                    Operation = operation,
                    DisplayText =
                        "Change: "
                        + operation
                        + ". Unity MCP entry only. Transport: "
                        + (
                            inputs.UseStdioHttpProxy ? "stdio to local HTTP proxy"
                            : inputs.UseHttp && target.Descriptor?.SupportsHttpTransport != false ? "HTTP"
                            : "stdio"
                        )
                        + ". All values, paths, arguments, headers and user-defined names are redacted. Other settings are preserved.",
                };
                return pending;
            }
            catch (Exception error)
            {
                return Refused(Classify(error));
            }
        }

        internal string ValidatePreview(ClientConfigurationPreview preview, IMcpClientConfigurator client)
        {
            try
            {
                return CheckPreview(preview, client, out _);
            }
            catch (Exception error)
            {
                return Classify(error);
            }
        }

        private string CheckPreview(ClientConfigurationPreview preview, IMcpClientConfigurator client, out ClientConfigurationFileTarget target)
        {
            target = null;
            if (preview == null || !ReferenceEquals(preview, pending) || !ReferenceEquals(preview.Client, client))
                return "stale_handle";
            target = resolve(client);
            if (!SameTarget(preview.Target, preview.TargetHash, target))
                return "stale_target";
            var inputs = CaptureInputs(target);
            if (inputs.Locked)
                return "locked";
            string currentContext = inputs.Fingerprint();
            ValidateInputs(inputs, target.Format);
            if (currentContext != preview.ContextHash)
                return "stale_context";
            string ownershipFormat = OwnershipFormat(target);
            if (ownershipFormat != null && GeneratedClientConfigOwnership.Receipt(ownershipFormat, target.Path) != preview.OriginalOwnership)
                return "stale_context";
            return SameBytes(Read(target.Path), preview.Original) ? "prepared" : "stale_file";
        }

        public ClientConfigurationChangeResult Apply(ClientConfigurationPreview preview, IMcpClientConfigurator client)
        {
            try
            {
                string code = CheckPreview(preview, client, out var target);
                if (code != "prepared")
                    return Result(code);
                string writtenEntry = Entry(preview.Proposed, target);
                string ownershipFormat = OwnershipFormat(target);
                string priorOwnership = ownershipFormat == null ? null : GeneratedClientConfigOwnership.Receipt(ownershipFormat, target.Path);
                string writtenOwnership = GeneratedClientConfigOwnership.EntryReceipt(OwnershipEntry(target, preview.Proposed));
                if (SameEntry(writtenEntry, preview.OriginalEntry, target.Format))
                {
                    // Explicit confirmation may adopt this exact reviewed generated entry.
                    // Status/migration paths never adopt an entry merely from its shape.
                    if (ownershipFormat != null)
                        GeneratedClientConfigOwnership.RestoreReceipt(ownershipFormat, target.Path, writtenOwnership);
                    pending = null;
                    return Result("unchanged");
                }
                CommitWithOwnership(target, preview.Proposed, preview.FileEncoding, preview.Original, writtenOwnership);
                undo = new ClientConfigurationReceipt
                {
                    Target = target,
                    Client = client,
                    TargetHash = preview.TargetHash,
                    OriginalEntry = preview.OriginalEntry,
                    WrittenEntry = writtenEntry,
                    OriginalToml = target.Format == "toml" ? Decode(preview.Original, out _) : null,
                    WrittenToml = target.Format == "toml" ? preview.Proposed : null,
                    OriginalOwnership = priorOwnership,
                    WrittenOwnership = writtenOwnership,
                };
                pending = null;
                return new ClientConfigurationChangeResult { Code = "applied", Receipt = undo };
            }
            catch (Exception error)
            {
                return Result(Classify(error));
            }
        }

        public ClientConfigurationChangeResult Restore(ClientConfigurationReceipt receipt, IMcpClientConfigurator client)
        {
            if (receipt == null || !ReferenceEquals(receipt, undo) || !ReferenceEquals(receipt.Client, client))
                return Result("stale_handle");
            try
            {
                var target = resolve(client);
                if (!SameTarget(receipt.Target, receipt.TargetHash, target))
                    return Result("stale_target");
                if (readLock())
                    return Result("locked");
                byte[] bytes = Read(target.Path);
                string document = Decode(bytes, out var encoding, target.Format == "json");
                if (!SameEntry(Entry(document, target), receipt.WrittenEntry, target.Format))
                    return Result("owned_entry_changed");
                string ownershipFormat = OwnershipFormat(target);
                if (ownershipFormat != null && GeneratedClientConfigOwnership.Receipt(ownershipFormat, target.Path) != receipt.WrittenOwnership)
                    return Result("owned_entry_changed");
                string restored;
                if (target.Format == "json")
                {
                    var source = new JsonConfigSource(document);
                    var owned = (JObject)JsonContainer(source.Root, target.Descriptor)["unityMCP"];
                    restored =
                        receipt.OriginalEntry == null
                            ? source.Edit(root => JsonContainer(root, target.Descriptor).Remove("unityMCP"))
                            : source.ReplaceObject(owned, receipt.OriginalEntry);
                }
                else
                    restored = CodexConfigHelper.RestoreOwnedSource(document, receipt.OriginalToml, receipt.WrittenToml);
                CommitWithOwnership(target, restored, encoding, bytes, receipt.OriginalOwnership);
                undo = null;
                pending = null;
                return Result("restored");
            }
            catch (Exception error)
            {
                return Result(Classify(error));
            }
        }

        // Unregister shares the same bounded reader and final guarded replacement as preview/apply.
        // The transformation runs on the snapshot; no writer may silently replace a later edit.
        internal void MutateFile(string path, Func<string, string> transform, bool createIfMissing = false, Action beforeCommit = null, bool json = false)
        {
            if (readLock())
                throw new ConfigurationLockedException();
            byte[] original = Read(path);
            if (original == null && !createIfMissing)
                return;
            string document = Decode(original, out var encoding, json);
            string updated = transform(original == null ? null : document);
            if (updated != document)
                Commit(path, updated, encoding, original, beforeCommit);
            else
                McpConfigurationHelper.CheckUnchangedConfiguration(path, original, beforeCommit);
        }

        private static string OwnershipFormat(ClientConfigurationFileTarget target) =>
            target.ClientIdentity is CodexMcpConfigurator ? "Codex"
            : target.ClientIdentity is OpenCodeConfigurator ? "OpenCode"
            : target.ClientIdentity is JsonFileMcpConfigurator ? "Json"
            : null;

        private static string OwnershipEntry(ClientConfigurationFileTarget target, string document)
        {
            if (target.ClientIdentity is CodexMcpConfigurator)
                return CodexMcpConfigurator.GeneratedStdioEntry(document);
            var entry = target.Format == "json" ? JsonContainer(ParseJson(document), target.Descriptor)?["unityMCP"] as JObject : null;
            if (target.ClientIdentity is OpenCodeConfigurator)
                return OpenCodeConfigurator.GeneratedStdioEntry(entry);
            return target.ClientIdentity is JsonFileMcpConfigurator && JsonFileMcpConfigurator.IsGeneratedStdioEntry(entry)
                ? entry.ToString(Formatting.None)
                : null;
        }

        private void CommitWithOwnership(ClientConfigurationFileTarget target, string text, Encoding encoding, byte[] expected, string ownership)
        {
            string format = OwnershipFormat(target);
            if (format == null)
            {
                Commit(target.Path, text, encoding, expected);
                return;
            }
            string previous = GeneratedClientConfigOwnership.Receipt(format, target.Path);
            // Metadata is prepared first: if it cannot be stored, no file is changed.
            // Any refused/failed guarded replacement restores the exact prior receipt.
            GeneratedClientConfigOwnership.RestoreReceipt(format, target.Path, ownership);
            try
            {
                Commit(target.Path, text, encoding, expected, () =>
                {
                    if (GeneratedClientConfigOwnership.Receipt(format, target.Path) != ownership)
                        throw new McpConfigurationHelper.ConfigurationConflictException();
                });
            }
            catch
            {
                if (GeneratedClientConfigOwnership.Receipt(format, target.Path) == ownership)
                    GeneratedClientConfigOwnership.RestoreReceipt(format, target.Path, previous);
                throw;
            }
        }

        private void Commit(string path, string text, Encoding encoding, byte[] expected, Action validateOwnership = null)
        {
            if (encoding.GetByteCount(text) + encoding.GetPreamble().Length > FileLimit)
                throw new ConfigurationLimitException();
            ValidatePath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            McpConfigurationHelper.WriteGuardedConfiguration(
                path,
                text,
                expected,
                () =>
                {
                    beforeCommitComparison?.Invoke();
                    validateOwnership?.Invoke();
                    if (readLock())
                        throw new ConfigurationLockedException();
                    ValidatePath(path);
                },
                encoding
            );
        }

        private static ClientConfigurationPreview Refused(string code) =>
            new ClientConfigurationPreview { Code = code, DisplayText = "Preview unavailable: " + code + ". No configuration was written." };

        private static ClientConfigurationChangeResult Result(string code) => new ClientConfigurationChangeResult { Code = code };

        private static bool SameBytes(byte[] left, byte[] right) => left == null ? right == null : right != null && left.SequenceEqual(right);

        private static bool SameTarget(ClientConfigurationFileTarget original, string hash, ClientConfigurationFileTarget current) =>
            current != null && ReferenceEquals(original.ClientIdentity, current.ClientIdentity) && hash == current.Fingerprint();

        internal static string Hash(string text)
        {
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(text)));
        }

        private static string Classify(Exception error) =>
            error is ConfigurationLockedException ? "locked"
            : error is AssetPathUtility.UvxUnavailableException ? "uv_executable_unavailable"
            : error is McpConfigurationHelper.ConfigurationAuthenticationUnavailableException ? "local_auth_unavailable"
            : error is HttpEndpointUtility.AuthenticationOriginChangedException ? "authentication_origin_changed"
            : error is ConfigurationLimitException ? "input_limit"
            : error is ConfigurationPathException ? "unsupported_path"
            : error is McpConfigurationHelper.ConfigurationRecoveryException ? "recovery_required"
            : error is McpConfigurationHelper.ConfigurationConflictException ? "stale_file"
            : error is ConfigurationLayoutException ? "unsupported_layout"
            : error is FormatException || error is JsonException ? "invalid_configuration"
            : "write_failed";

        internal static void ValidatePath(string path)
        {
            // A parent link remains intact across a same-directory replacement.
            // Replacing a linked leaf would remove the user's indirection.
            try
            {
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new ConfigurationPathException();
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }

        private static byte[] Read(string path)
        {
            ValidatePath(path);
            if (!File.Exists(path))
                return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > FileLimit)
                throw new ConfigurationLimitException();
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = stream.Read(buffer, 0, buffer.Length)) != 0)
            {
                if (output.Length + count > FileLimit)
                    throw new ConfigurationLimitException();
                output.Write(buffer, 0, count);
            }
            return output.ToArray();
        }

        private static string Decode(byte[] bytes, out Encoding encoding, bool json = false)
        {
            if (json)
                return McpConfigurationHelper.DecodeJsonConfiguration(bytes, out encoding);
            string text = McpConfigurationHelper.DecodeConfiguration(bytes, out bool bom);
            encoding = new UTF8Encoding(bom, true);
            return text;
        }

        private static JObject ParseJson(string document) => new JsonConfigSource(document, allowBlank: true).Root;

        private static bool SameEntry(string left, string right, string format)
        {
            if (left == null || right == null)
                return left == right;
            return format == "json"
                ? JToken.DeepEquals(ParseJson(left), ParseJson(right))
                : CodexConfigHelper.SameToml(CodexConfigHelper.ParseConfiguration(left), CodexConfigHelper.ParseConfiguration(right));
        }

        private static JObject JsonContainer(JObject root, McpClient descriptor)
        {
            string key =
                descriptor?.IsVsCodeLayout == true ? "servers"
                : string.IsNullOrEmpty(descriptor?.ServerContainerKey) ? "mcpServers"
                : descriptor.ServerContainerKey;
            foreach (string alias in new[] { "mcpServers", "servers", "mcp_servers", "mcp" })
                if (alias != key && root[alias] is JObject other && other["unityMCP"] != null)
                    throw new FormatException();
            if (root[key] != null && root[key] is not JObject)
                throw new FormatException();
            return root[key] as JObject;
        }

        private static string Entry(string document, ClientConfigurationFileTarget target)
        {
            string entry;
            if (target.Format == "json")
            {
                var source = new JsonConfigSource(document, allowBlank: true);
                var container = JsonContainer(source.Root, target.Descriptor);
                var owned = container?["unityMCP"];
                if (owned != null && owned is not JObject)
                    throw new FormatException();
                if (owned is JObject ownedObject && (ownedObject["headersHelper"] != null || ownedObject["http_headers_helper"] != null))
                    throw new FormatException();
                entry = owned == null ? null : source.ObjectText((JObject)owned);
            }
            else if (target.Format == "toml")
            {
                var owned = CodexConfigHelper.OwnedEntry(document);
                if (owned == null)
                    entry = null;
                else
                {
                    using var writer = new StringWriter();
                    owned.IsInline = false;
                    owned.WriteTo(writer);
                    entry = writer.ToString();
                }
            }
            else
                throw new FormatException();
            if (entry != null && Encoding.UTF8.GetByteCount(entry) > 262144)
                throw new ConfigurationLimitException();
            return entry;
        }

        // Setup remembers only the managed entry, not other servers or the cleartext credentials.
        internal static string SetupEntryFingerprint(IMcpClientConfigurator client)
        {
            if (client is not (JsonFileMcpConfigurator or OpenCodeConfigurator or CodexMcpConfigurator or OpenClawConfigurator))
                return null;
            var path = client.GetConfigPath();
            var bytes = Read(path) ?? throw new FileNotFoundException();
            bool toml = client is CodexMcpConfigurator;
            string document = Decode(bytes, out _, json: !toml);
            var descriptor = ((McpClientConfiguratorBase)client).Client;
            if (toml)
                return Hash(Entry(document, new ClientConfigurationFileTarget(client, client.Id, path, "toml", descriptor)) ?? throw new FormatException());
            var root = ParseJson(document);
            var saved = client is OpenClawConfigurator ? OpenClawConfigurator.SavedUnityServer(root) : JsonContainer(root, descriptor)?["unityMCP"] as JObject;
            return Hash((saved ?? throw new FormatException()).ToString(Formatting.None));
        }

        private static ClientConfigurationFileTarget Resolve(IMcpClientConfigurator client)
        {
            if (
                client is not McpClientConfiguratorBase known
                || client.GetType().Assembly != typeof(ClientConfigurationChangeService).Assembly
                || !client.SupportsAutoConfigure
            )
                return null;
            var declaration = client.GetType().GetMethod("Configure")?.DeclaringType;
            string format =
                declaration == typeof(JsonFileMcpConfigurator) || declaration == typeof(OpenCodeConfigurator) ? "json"
                : declaration == typeof(CodexMcpConfigurator) ? "toml"
                : null;
            return format == null ? null : new ClientConfigurationFileTarget(client, client.Id, client.GetConfigPath(), format, known.Client);
        }

        private static void ValidatePreflight(string document, ClientConfigurationFileTarget target)
        {
            try
            {
                if (target.Format == "json")
                    ConfigJsonBuilder.ValidatePreviewConfiguration(ParseJson(document), target.Descriptor);
                else
                    CodexConfigHelper.ValidatePreviewConfiguration(document);
            }
            catch (InvalidOperationException)
            {
                throw new FormatException();
            }
        }

        private static bool ReadLock() => EditorPrefs.GetBool(EditorPrefKeys.LockCursorConfig, false);

        private static void ValidateInputs(ClientConfigurationInputs inputs, string format)
        {
            if (inputs.UseHttp)
            {
                if (!Uri.TryCreate(inputs.Endpoint, UriKind.Absolute, out var endpoint) || (endpoint.Scheme != "http" && endpoint.Scheme != "https"))
                    throw new FormatException();
                if (format == "json")
                    McpConfigurationHelper.RequireStaticHttpAuthentication(inputs.Remote, inputs.Headers);
            }
            else if (string.IsNullOrWhiteSpace(inputs.Command) || inputs.Args.Any(arg => arg == null))
                throw new FormatException();
        }

        private ClientConfigurationInputs CaptureInputs(ClientConfigurationFileTarget target)
        {
            if (target.Format == "json" && target.Descriptor?.SupportsHttpTransport == false)
                return CaptureDesktopProxyInputs(target.Descriptor) ?? capture("stdio");
            return capture(target.Format);
        }

        internal static ClientConfigurationInputs CaptureDesktopProxyInputs(McpClient client)
        {
            if (client?.name != StdioHttpProxy.Desktop || StdioHttpProxy.Capture(client.name) is not JObject proxy)
                return null;
            // The executable and complete argument list (including the endpoint) are part of the
            // preview fingerprint. The proxy obtains authentication itself at launch.
            return new ClientConfigurationInputs(proxy, ReadLock());
        }

        internal static ClientConfigurationInputs CaptureStdioInputs() => Capture("stdio");

        private static ClientConfigurationInputs Capture(string format)
        {
            bool http = format != "stdio" && EditorConfigurationCache.Instance.UseHttpTransport;
            string command = null;
            string[] args = Array.Empty<string>();
            if (!http)
            {
                var parts = AssetPathUtility.GetUvxCommandParts();
                command = parts.Item1;
                args = ConfigJsonBuilder.BuildUvxArgs(parts.Item1, parts.Item2, parts.Item3).ToArray();
            }
            bool remote = http && HttpEndpointUtility.IsRemoteScope();
            var connection = http ? HttpEndpointUtility.CaptureConnectionSettings(remote) : null;
            string endpoint = connection?.McpRpcUrl;
            var headers = http && (format != "toml" || remote) ? connection.GetAuthHeaders() : null;
            return new ClientConfigurationInputs(
                http,
                endpoint,
                command,
                args,
                headers,
                !http ? Environment.GetEnvironmentVariable("SystemRoot") : null,
                remote,
                http && format == "toml" && !remote ? CodexHttpAuth.CachedHeadersHelper : null,
                http && format == "toml" && !remote ? LocalHttpAuth.CommandForEndpoint(endpoint) : null,
                ReadLock()
            );
        }
    }
}
