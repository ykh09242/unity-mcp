using System.Collections.Generic;
using System.IO;
using MCPForUnity.Editor.Clients;
using MCPForUnity.Editor.Clients.Configurators;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services;
using MCPForUnityTests.Editor.Helpers;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.Editor.Clients
{
    [Parallelizable(ParallelScope.None)]
    public class ClaudeDesktopProxyTests : TransportPreferenceTestBase
    {
        private readonly Dictionary<string, string> strings = new();
        private readonly Dictionary<string, bool?> flags = new();
        private ClaudeDesktopConfigurator client;
        private IPathResolverService originalPaths;
        private string file,
            executable;

        [SetUp]
        public void SetUp()
        {
            originalPaths = MCPServiceLocator.Paths;
            file = Path.GetTempFileName();
            executable = Path.Combine(Directory.CreateDirectory(file + ".bin").FullName, "uvx.exe");
            File.WriteAllText(executable, "synthetic fixture, never launched");
            MCPServiceLocator.Register<IPathResolverService>(new SyntheticClientPaths { UvxPath = executable });
            client = new ClaudeDesktopConfigurator();
            client.Client.windowsConfigPath = client.Client.macConfigPath = client.Client.linuxConfigPath = file;

            SetString(EditorPrefKeys.HttpTransportScope, "local");
            SetString(EditorPrefKeys.HttpBaseUrl, "http://127.0.0.1:18081");
            SetString(StartupToolProfile.PreferenceKey(ProjectIdentityUtility.GetProjectHash()), "minimal");
            SetString(
                EditorPrefKeys.GitUrlOverride,
                "https://github.com/ykh09242/unity-mcp/archive/0000000000000000000000000000000000000000.zip#subdirectory=Server"
            );
            SetBool(EditorPrefKeys.LockCursorConfig, false);
            SetBool(EditorPrefKeys.AutoRegisterEnabled, true);
            SetBool(EditorPrefKeys.DevModeForceServerRefresh, true);
            SetBool(StdioHttpProxy.PreferenceKey(StdioHttpProxy.Desktop), true);
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorConfigurationCache.Instance.Refresh();
        }

        private void SetString(string key, string value)
        {
            strings.Add(key, EditorPrefs.HasKey(key) ? EditorPrefs.GetString(key) : null);
            EditorPrefs.SetString(key, value);
        }

        private void SetBool(string key, bool value)
        {
            flags.Add(key, EditorPrefs.HasKey(key) ? EditorPrefs.GetBool(key) : (bool?)null);
            EditorPrefs.SetBool(key, value);
        }

        [TearDown]
        public void TearDown()
        {
            MCPServiceLocator.Register(originalPaths);
            foreach (var pair in strings)
                if (pair.Value == null)
                    EditorPrefs.DeleteKey(pair.Key);
                else
                    EditorPrefs.SetString(pair.Key, pair.Value);
            foreach (var pair in flags)
                if (pair.Value.HasValue)
                    EditorPrefs.SetBool(pair.Key, pair.Value.Value);
                else
                    EditorPrefs.DeleteKey(pair.Key);
            strings.Clear();
            flags.Clear();
            EditorPrefs.DeleteKey(GeneratedClientConfigOwnership.Key("Json", file));
            File.Delete(file);
            File.Delete(executable);
            Directory.Delete(Path.GetDirectoryName(executable));
        }

        private static JObject Entry(string json) => (JObject)JObject.Parse(json)["mcpServers"]["unityMCP"];

        [Test]
        public void ManualPreviewApplyAndRestoreUseTheSameProxyAndPreserveOtherServers()
        {
            const string original = @"{""mcpServers"":{""other"":{""custom"":true},""unityMCP"":{""command"":""wrapper"",""env"":{""CUSTOM"":""old""}}}}";
            File.WriteAllText(file, original);
            Assert.IsFalse(client.Client.SupportsHttpTransport);
            CollectionAssert.Contains(client.SupportedTransports, ConfiguredTransport.Http);
            JObject expected = StdioHttpProxy.Capture(StdioHttpProxy.Desktop);
            Assert.IsTrue(JToken.DeepEquals(expected, Entry(client.GetManualSnippet())));
            var service = new ClientConfigurationChangeService();
            var preview = service.Prepare(client);
            Assert.AreEqual("prepared", preview.Code);
            StringAssert.Contains("stdio to local HTTP proxy", preview.DisplayText);
            StringAssert.DoesNotContain("18081", preview.DisplayText);
            StringAssert.DoesNotContain(executable, preview.DisplayText);
            Assert.AreEqual(original, File.ReadAllText(file));
            var result = service.Apply(preview, client);
            Assert.AreEqual("applied", result.Code);
            string written = File.ReadAllText(file);
            Assert.IsTrue(JToken.DeepEquals(expected, Entry(written)));
            Assert.IsTrue((bool)JObject.Parse(written)["mcpServers"]["other"]["custom"]);
            Assert.IsNull(GeneratedClientConfigOwnership.Receipt("Json", file));
            Assert.AreEqual(McpStatus.Configured, client.CheckStatus());
            Assert.AreEqual(ConfiguredTransport.Http, client.ConfiguredTransport);
            Assert.AreEqual("Unregister", client.GetConfigureActionLabel());
            Assert.AreEqual("restored", service.Restore(result.Receipt, client).Code);
            Assert.IsTrue(JToken.DeepEquals(JObject.Parse(original), JObject.Parse(File.ReadAllText(file))));
        }

        [TestCase("toggle")]
        [TestCase("endpoint")]
        [TestCase("scope")]
        public void ChangedSelectionInvalidatesTheReviewedCommand(string change)
        {
            var service = new ClientConfigurationChangeService();
            var preview = service.Prepare(client);
            Assert.AreEqual("prepared", preview.Code);
            if (change == "toggle")
                StdioHttpProxy.SetEnabled(StdioHttpProxy.Desktop, false);
            else if (change == "endpoint")
                EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://127.0.0.1:18082");
            else
                EditorPrefs.SetString(EditorPrefKeys.HttpTransportScope, "remote");
            EditorConfigurationCache.Instance.Refresh();
            Assert.AreEqual("stale_context", service.Apply(preview, client).Code);
            Assert.IsEmpty(File.ReadAllText(file));
        }

        [Test]
        public void SwitchingInEitherDirectionRequiresExplicitConfiguration()
        {
            StdioHttpProxy.SetEnabled(StdioHttpProxy.Desktop, false);
            CollectionAssert.DoesNotContain(client.SupportedTransports, ConfiguredTransport.Http);
            client.Configure();
            string stdio = File.ReadAllText(file);
            Assert.IsTrue(JsonFileMcpConfigurator.IsGeneratedStdioEntry(Entry(stdio)));
            Assert.AreEqual(ConfiguredTransport.Stdio, client.ConfiguredTransport);
            StdioHttpProxy.SetEnabled(StdioHttpProxy.Desktop, true);
            Assert.AreEqual(McpStatus.IncorrectPath, client.CheckStatus(true));
            Assert.IsNull(client.RefreshForStdioMigration());
            Assert.AreEqual(stdio, File.ReadAllText(file));

            client.Configure();
            string proxy = File.ReadAllText(file);
            Assert.IsTrue(JToken.DeepEquals(StdioHttpProxy.Capture(StdioHttpProxy.Desktop), Entry(proxy)));
            Assert.AreEqual(McpStatus.Configured, client.Status);
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://127.0.0.1:18082");
            Assert.AreEqual(McpStatus.IncorrectPath, client.CheckStatus(true));
            Assert.AreEqual("Configure", client.GetConfigureActionLabel());
            StdioHttpProxy.SetEnabled(StdioHttpProxy.Desktop, false);
            Assert.AreEqual(McpStatus.IncorrectPath, client.CheckStatus(true));
            Assert.IsNull(client.RefreshForStdioMigration());
            Assert.AreEqual(proxy, File.ReadAllText(file));
            client.Configure();
            Assert.IsTrue(JToken.DeepEquals(Entry(stdio), Entry(File.ReadAllText(file))));
            Assert.AreEqual(ConfiguredTransport.Stdio, client.ConfiguredTransport);
        }

        [Test]
        public void MissingExecutableOrConflictingFieldsNeverValidateAndUnregisterOnlyRemovesUnity()
        {
            File.WriteAllText(file, @"{""mcpServers"":{""other"":{}}}");
            client.Configure();
            var document = JObject.Parse(File.ReadAllText(file));
            var entry = (JObject)document["mcpServers"]["unityMCP"];
            foreach (string field in new[] { "headers", "url", "env", "disabled" })
            {
                entry[field] = true;
                File.WriteAllText(file, document.ToString());
                Assert.AreEqual(McpStatus.IncorrectPath, client.CheckStatus(true), field);
                entry.Remove(field);
            }
            File.WriteAllText(file, document.ToString());
            File.Delete(executable);
            Assert.AreEqual(McpStatus.IncorrectPath, client.CheckStatus(true));
            client.Unregister();
            Assert.IsTrue(JToken.DeepEquals(JObject.Parse(@"{""mcpServers"":{""other"":{}}}"), JObject.Parse(File.ReadAllText(file))));
            Assert.AreEqual(ConfiguredTransport.Unknown, client.ConfiguredTransport);
        }
    }
}
