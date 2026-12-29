using System;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Clients;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace MCPForUnity.Editor.Helpers
{
    // The client speaks stdio. The Editor, server and tool profile stay on Local HTTP.
    internal static class StdioHttpProxy
    {
        internal const string Code = "Claude Code";
        internal const string Desktop = "Claude Desktop";
        private const string Script = "unity_mcp_proxy.py";

        internal static string PreferenceKey(string clientName) => $"{EditorPrefKeys.StdioHttpProxy}.{Hash128.Compute(Application.dataPath)}.{clientName}";

        internal static bool Available(string clientName) =>
            (clientName == Code || clientName == Desktop) && HttpEndpointUtility.GetCurrentServerTransport() == ConfiguredTransport.Http;

        internal static bool Enabled(string clientName) => Available(clientName) && EditorPrefs.GetBool(PreferenceKey(clientName), false);

        internal static void SetEnabled(string clientName, bool value)
        {
            if (value)
                EditorPrefs.SetBool(PreferenceKey(clientName), true);
            else
                EditorPrefs.DeleteKey(PreferenceKey(clientName));
        }

        // Capture on the Editor thread. Background Claude CLI operations only compare or serialize the captured JSON.
        internal static JObject Capture(string clientName)
        {
            if (!Enabled(clientName))
                return null;

            string root = PackageInfo.FindForAssembly(typeof(StdioHttpProxy).Assembly)?.resolvedPath ?? AssetPathUtility.GetMcpPackageRootPath();
            if (string.IsNullOrEmpty(root))
                throw new InvalidOperationException("Cannot locate the Unity MCP package for the stdio proxy.");
            string script = Path.GetFullPath(Path.Combine(root, "Editor", "StdioProxy~", Script));
            if (!File.Exists(script))
                throw new InvalidOperationException("The Unity MCP stdio proxy script is missing. Reinstall the package before configuring Claude.");

            string executable = MCPServiceLocator.Paths.GetUvxPath();
            if (JsonFileMcpConfigurator.GeneratedExecutableIssue(executable) is string issue)
                throw new InvalidOperationException(issue);
            return Build(executable, AssetPathUtility.ResolveMcpServerPackageSource(persistCorrection: false), script, HttpEndpointUtility.GetLocalMcpRpcUrl());
        }

        internal static JObject Build(string executable, string source, string script, string url)
        {
            if (string.IsNullOrWhiteSpace(executable))
                throw new AssetPathUtility.UvxUnavailableException();
            if (
                !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttp
                || (uri.Host != "localhost" && uri.Host != "127.0.0.1" && uri.Host != "[::1]")
                || uri.Port <= 0
                || uri.UserInfo.Length != 0
                || uri.PathAndQuery != "/mcp"
                || uri.Fragment.Length != 0
            )
                throw new InvalidOperationException("The stdio proxy requires a loopback HTTP URL such as http://localhost:8080/mcp.");

            var args = AssetPathUtility.UvxArgumentPrefix(executable);
            args.AddRange(AssetPathUtility.GetBetaServerFromArgsList(source, null));
            args.AddRange(new[] { "python", "-I", "-u", script, "--url", uri.AbsoluteUri });
            return new JObject
            {
                ["type"] = "stdio",
                ["command"] = executable,
                ["args"] = new JArray(args),
            };
        }

        // This marker identifies stale registrations too. Only an exact match to Capture is current.
        internal static bool IsProxy(JObject entry) =>
            entry?["args"] is JArray args
            && args.Any(arg =>
                arg.Type == JTokenType.String && ((string)arg == Script || ((string)arg).Replace('\\', '/').EndsWith("/" + Script, StringComparison.Ordinal))
            );
    }
}
