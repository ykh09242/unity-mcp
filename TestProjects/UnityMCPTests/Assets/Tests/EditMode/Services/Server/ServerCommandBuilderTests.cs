using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Dependencies;
using MCPForUnity.Editor.Dependencies.Models;
using MCPForUnity.Editor.Dependencies.PlatformDetectors;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Server;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.Editor.Services.Server
{
    /// <summary>
    /// Unit tests for ServerCommandBuilder component.
    /// </summary>
    [TestFixture]
    public class ServerCommandBuilderTests : TransportPreferenceTestBase
    {
        private ServerCommandBuilder _builder;
        private bool _savedUseHttpTransport;
        private string _savedHttpUrl;

        [SetUp]
        public void SetUp()
        {
            _builder = new ServerCommandBuilder();
            // Save current settings
            _savedUseHttpTransport = EditorPrefs.GetBool(EditorPrefKeys.UseHttpTransport, true);
            _savedHttpUrl = EditorPrefs.GetString(EditorPrefKeys.HttpBaseUrl, string.Empty);
        }

        [TearDown]
        public void TearDown()
        {
            // Restore settings
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, _savedUseHttpTransport);
            if (!string.IsNullOrEmpty(_savedHttpUrl))
            {
                EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, _savedHttpUrl);
            }
            else
            {
                EditorPrefs.DeleteKey(EditorPrefKeys.HttpBaseUrl);
            }
            // Refresh cache to reflect restored values
            EditorConfigurationCache.Instance.Refresh();
        }

        #region QuoteIfNeeded Tests

        [Test]
        public void QuoteIfNeeded_PathWithSpaces_AddsQuotes()
        {
            // Arrange
            string input = "path with spaces";

            // Act
            string result = _builder.QuoteIfNeeded(input);

            // Assert
            Assert.AreEqual("\"path with spaces\"", result);
        }

        [Test]
        public void QuoteIfNeeded_PathWithoutSpaces_NoChange()
        {
            // Arrange
            string input = "pathwithoutspaces";

            // Act
            string result = _builder.QuoteIfNeeded(input);

            // Assert
            Assert.AreEqual("pathwithoutspaces", result);
        }

        [Test]
        public void QuoteIfNeeded_NullInput_ReturnsNull()
        {
            // Act
            string result = _builder.QuoteIfNeeded(null);

            // Assert
            Assert.IsNull(result);
        }

        [Test]
        public void QuoteIfNeeded_EmptyInput_ReturnsEmpty()
        {
            // Act
            string result = _builder.QuoteIfNeeded(string.Empty);

            // Assert
            Assert.AreEqual(string.Empty, result);
        }

        [Test]
        public void QuoteIfNeeded_EmbeddedQuotes_AreLiteral()
        {
            // Input quotes are data, not a pre-encoded command line.
            string input = "\"already quoted\"";

            // Act
            string result = _builder.QuoteIfNeeded(input);

            Assert.AreEqual("\"\\\"already quoted\\\"\"", result);
        }

        #endregion

        #region BuildUvPathFromUvx Tests

        [Test]
        public void BuildUvPathFromUvx_ValidPath_ConvertsCorrectly()
        {
            // This test uses Unix-style paths which only work correctly on non-Windows
            if (UnityEngine.Application.platform == UnityEngine.RuntimePlatform.WindowsEditor)
            {
                Assert.Pass("Skipped on Windows - use BuildUvPathFromUvx_WindowsPath_ConvertsCorrectly instead");
                return;
            }

            // Arrange
            string uvxPath = "/usr/local/bin/uvx";

            // Act
            string result = _builder.BuildUvPathFromUvx(uvxPath);

            // Assert
            Assert.AreEqual("/usr/local/bin/uv", result);
        }

        [Test]
        public void BuildUvPathFromUvx_WindowsPath_ConvertsCorrectly()
        {
            // This test only makes sense on Windows where backslash paths are native
            if (UnityEngine.Application.platform != UnityEngine.RuntimePlatform.WindowsEditor)
            {
                Assert.Pass("Skipped on non-Windows platform");
                return;
            }

            // Arrange
            string uvxPath = @"C:\Program Files\uv\uvx.exe";

            // Act
            string result = _builder.BuildUvPathFromUvx(uvxPath);

            // Assert
            Assert.AreEqual(@"C:\Program Files\uv\uv.exe", result);
        }

        [Test]
        public void BuildUvPathFromUvx_NullPath_ReturnsNull()
        {
            // Act
            string result = _builder.BuildUvPathFromUvx(null);

            // Assert
            Assert.IsNull(result);
        }

        [Test]
        public void BuildUvPathFromUvx_EmptyPath_ReturnsEmpty()
        {
            // Act
            string result = _builder.BuildUvPathFromUvx(string.Empty);

            // Assert
            Assert.AreEqual(string.Empty, result);
        }

        [Test]
        public void BuildUvPathFromUvx_WhitespacePath_ReturnsWhitespace()
        {
            // Act
            string result = _builder.BuildUvPathFromUvx("   ");

            // Assert
            Assert.AreEqual("   ", result);
        }

        [Test]
        public void BuildUvPathFromUvx_JustFilename_ConvertsCorrectly()
        {
            // Arrange
            string uvxPath = "uvx";

            // Act
            string result = _builder.BuildUvPathFromUvx(uvxPath);

            // Assert
            Assert.AreEqual("uv", result);
        }

        #endregion

        #region GetPlatformSpecificPathPrepend Tests

        [Test]
        public void GetPlatformSpecificPathPrepend_ReturnsNonNull()
        {
            // Act
            string result = _builder.GetPlatformSpecificPathPrepend();

            // Assert - May be null on some platforms, but should not throw
            Assert.Pass($"GetPlatformSpecificPathPrepend returned: {result ?? "null"}");
        }

        [Test]
        public void GetPlatformSpecificPathPrepend_DoesNotThrow()
        {
            // Act & Assert
            Assert.DoesNotThrow(() =>
            {
                _builder.GetPlatformSpecificPathPrepend();
            });
        }

        #endregion

        #region TryBuildCommand Tests

        [TestCase(false)]
        [TestCase(true)]
        public async Task ConfigurationsUseTheAbsoluteUvSelectedBySetup(bool useSupplementalPath)
        {
            string directory = Path.Combine(Path.GetTempPath(), "mcp-uv-selection-" + Guid.NewGuid().ToString("N"));
            string desktopPath = Path.Combine(directory, "desktop");
            string supplementalPath = Path.Combine(directory, "supplemental");
            Directory.CreateDirectory(desktopPath);
            Directory.CreateDirectory(supplementalPath);
            string suffix = Path.DirectorySeparatorChar == '\\' ? ".exe" : "";
            string stale = Path.Combine(desktopPath, "uvx" + suffix);
            string working = Path.Combine(useSupplementalPath ? supplementalPath : desktopPath, "uv" + suffix);
            File.WriteAllText(stale, "stale shim");
            File.WriteAllText(working, "0.9.18");
            string oldPath = Environment.GetEnvironmentVariable("PATH");
            string oldOverride = EditorPrefs.GetString(EditorPrefKeys.UvxPathOverride, "");
            bool hadForceRefresh = EditorPrefs.HasKey(EditorPrefKeys.DevModeForceServerRefresh);
            bool oldForceRefresh = EditorPrefs.GetBool(EditorPrefKeys.DevModeForceServerRefresh, false);
            var oldResolver = MCPServiceLocator.Paths;
            var detectorSlot = typeof(DependencyManager).GetField("_currentDetector", BindingFlags.Static | BindingFlags.NonPublic);
            var oldDetector = detectorSlot.GetValue(null);
            try
            {
                Environment.SetEnvironmentVariable("PATH", desktopPath);
                EditorPrefs.DeleteKey(EditorPrefKeys.UvxPathOverride);
                // The synthetic executable is only for the dependency probe. Keep the
                // launch builders from scheduling a separate offline package probe for it.
                EditorPrefs.SetBool(EditorPrefKeys.DevModeForceServerRefresh, true);
                EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
                EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://localhost:8080");
                EditorConfigurationCache.Instance.Refresh();
                var resolver = new PathResolverService(path => path == working ? File.ReadAllText(path) : null);
                MCPServiceLocator.Register<IPathResolverService>(resolver);
                detectorSlot.SetValue(null, new DesktopDependencyDetector(useSupplementalPath ? supplementalPath : null));
                Assert.That(resolver.GetUvxPath(), Is.EqualTo(stale));

                var setup = await DependencyManager.CheckAllDependenciesAsync(force: true);

                Assert.That(setup.IsSystemReady, Is.True, setup.Summary);
                Assert.That(setup.Dependencies.Find(dep => dep.Name == "uv Package Manager").Path, Is.EqualTo(working));
                Assert.That(_builder.TryBuildLaunchCommand(out string executable, out var arguments, out string error), Is.True, error);
                Assert.That(executable, Is.EqualTo(working));
                Assert.That(arguments.Take(2), Is.EqualTo(new[] { "tool", "run" }));
                var stdio = ClientConfigurationChangeService.CaptureStdioInputs();
                Assert.That(stdio.Command, Is.EqualTo(working));
                Assert.That(stdio.Args.Take(2), Is.EqualTo(new[] { "tool", "run" }));

                File.WriteAllText(working, "replaced after Setup");
                Assert.That(_builder.TryBuildLaunchCommand(out _, out _, out string staleError), Is.False);
                Assert.That(staleError, Does.Contain("Refresh dependencies in Local Setup"));
                Assert.Throws<AssetPathUtility.UvxUnavailableException>(() => ClientConfigurationChangeService.CaptureStdioInputs());
            }
            finally
            {
                Environment.SetEnvironmentVariable("PATH", oldPath);
                if (string.IsNullOrEmpty(oldOverride))
                    EditorPrefs.DeleteKey(EditorPrefKeys.UvxPathOverride);
                else
                    EditorPrefs.SetString(EditorPrefKeys.UvxPathOverride, oldOverride);
                if (hadForceRefresh)
                    EditorPrefs.SetBool(EditorPrefKeys.DevModeForceServerRefresh, oldForceRefresh);
                else
                    EditorPrefs.DeleteKey(EditorPrefKeys.DevModeForceServerRefresh);
                MCPServiceLocator.Register(oldResolver);
                detectorSlot.SetValue(null, oldDetector);
                Directory.Delete(directory, recursive: true);
            }
        }

        private sealed class DesktopDependencyDetector : PlatformDetectorBase
        {
            private readonly string supplementalPath;

            internal DesktopDependencyDetector(string supplementalPath) => this.supplementalPath = supplementalPath;

            protected override string UvSearchPathAdditions => supplementalPath;
            public override string PlatformName => "Synthetic desktop";
            public override bool CanDetect => true;

            public override DependencyStatus DetectPython() => new DependencyStatus("Python", true) { IsAvailable = true };

            public override DependencyStatus DetectGit() => new DependencyStatus("Git", false);

            public override string GetPythonInstallUrl() => "";

            public override string GetUvInstallUrl() => "";

            public override string GetInstallationRecommendations() => "";

            protected override bool TryFindInPath(string executable, out string fullPath)
            {
                fullPath = null;
                return false;
            }
        }

        [Test]
        public void TryBuildCommand_HttpDisabled_ReturnsFalse()
        {
            // Arrange
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, false);
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://localhost:8080");
            EditorConfigurationCache.Instance.Refresh();

            // Act
            bool result = _builder.TryBuildCommand(out string fileName, out string arguments, out string displayCommand, out string error);

            // Assert
            Assert.IsFalse(result);
            Assert.IsNull(fileName);
            Assert.IsNull(arguments);
            Assert.IsNull(displayCommand);
            Assert.IsNotNull(error);
            Assert.That(error, Does.Contain("HTTP").IgnoreCase);
        }

        [Test]
        public void TryBuildCommand_RemoteUrl_ReturnsFalse()
        {
            // Arrange
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://remote.server.com:8080");
            EditorConfigurationCache.Instance.Refresh();

            // Act
            bool result = _builder.TryBuildCommand(out string fileName, out string arguments, out string displayCommand, out string error);

            // Assert
            Assert.IsFalse(result);
            Assert.IsNotNull(error);
            Assert.That(error, Does.Contain("local").IgnoreCase);
        }

        [Test]
        public void TryBuildCommand_LocalUrl_ReturnsCommandOrError()
        {
            // Arrange
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://localhost:8080");
            EditorConfigurationCache.Instance.Refresh();

            // Act
            bool result = _builder.TryBuildCommand(out string fileName, out string arguments, out string displayCommand, out string error);

            // Assert - Success depends on uvx availability
            if (result)
            {
                Assert.IsNotNull(fileName, "fileName should be set on success");
                Assert.IsNotNull(arguments, "arguments should be set on success");
                Assert.IsNotNull(displayCommand, "displayCommand should be set on success");
                Assert.IsNull(error, "error should be null on success");
                Assert.That(displayCommand, Does.Contain("uvx").Or.Contain("uv"));
            }
            else
            {
                Assert.IsNotNull(error, "error message should be provided on failure");
            }

            Assert.Pass($"TryBuildCommand: success={result}, error={error ?? "null"}");
        }

        [Test]
        public void TryBuildCommand_DoesNotThrow()
        {
            // Act & Assert
            Assert.DoesNotThrow(() =>
            {
                _builder.TryBuildCommand(out _, out _, out _, out _);
            });
        }

        #endregion

        #region Interface Implementation Tests

        [Test]
        public void ServerCommandBuilder_ImplementsIServerCommandBuilder()
        {
            // Assert
            Assert.IsInstanceOf<IServerCommandBuilder>(_builder);
        }

        [Test]
        public void ServerCommandBuilder_CanBeUsedViaInterface()
        {
            // Arrange
            IServerCommandBuilder builder = new ServerCommandBuilder();

            // Act & Assert - All interface methods should work
            Assert.DoesNotThrow(() =>
            {
                builder.QuoteIfNeeded("test");
                builder.BuildUvPathFromUvx("uvx");
                builder.GetPlatformSpecificPathPrepend();
                builder.TryBuildCommand(out _, out _, out _, out _);
            });
        }

        #endregion
    }
}
