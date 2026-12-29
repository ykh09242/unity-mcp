using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Services.ScriptQuality;
using Newtonsoft.Json.Linq;
using UnityEditor;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace MCPForUnity.Editor.Setup
{
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class ScriptAnalysisHostInstaller
    {
        private static CancellationTokenSource _setup;
        internal static bool Installing => _setup != null;
        internal static bool CanCancel => _setup != null && !_setup.IsCancellationRequested;
        internal static string Status { get; private set; }
        internal static event Action StatusChanged;

        internal static void Cancel()
        {
            if (!CanCancel)
                return;
            Status = "Canceling analysis host setup...";
            _setup.Cancel();
            StatusChanged?.Invoke();
        }

        internal static JObject Inspect(string root, out string reason)
        {
            try
            {
                return AnalysisHostInstallation.Inspect(root, out reason, ExpectedSourceSignature());
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                reason = error.Message;
                return null;
            }
        }

        internal static string ExpectedSourceSignature() => AnalysisHostInstallation.SourceSignature(FindSource());

        internal static string ResolveVerifiedHost(string root, string sourceSignature) => AnalysisHostInstallation.ResolveVerifiedHost(root, sourceSignature);

        private static string FindSource()
        {
            string package = PackageInfo.FindForAssembly(typeof(ScriptAnalysisHostInstaller).Assembly)?.resolvedPath;
            string source = package != null ? Path.Combine(package, "Editor", "ScriptDiagnosticsHost~") : null;
            if (source == null)
            {
                string script = AssetDatabase
                    .FindAssets("ScriptAnalysisHostInstaller t:MonoScript", new[] { "Assets" })
                    .Select(AssetDatabase.GUIDToAssetPath)
                    .SingleOrDefault(path => Path.GetFileName(path) == "ScriptAnalysisHostInstaller.cs");
                if (script != null)
                    source = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(script), "..", "ScriptDiagnosticsHost~"));
            }
            if (source == null || !Directory.Exists(source))
                throw new IOException("shipped_host_source_unavailable");
            return source;
        }

        internal static Task<JObject> InstallAsync(CancellationToken cancellation) => InstallAsync(cancellation, InstallHostAsync);

        private static Task<JObject> InstallHostAsync(CancellationToken cancellation)
        {
            if (ScriptAnalysisHost.HasUnsettledProcess())
                throw new InvalidOperationException("analysis_process_unsettled");
            return AnalysisHostInstallation.InstallAsync(FindSource(), ScriptAnalysisHost.CacheRoot, ScriptAnalysisHost.Owner, cancellation);
        }

        internal static async Task<JObject> InstallAsync(CancellationToken cancellation, Func<CancellationToken, Task<JObject>> install)
        {
            if (Installing)
                throw new InvalidOperationException("host_setup_already_running");
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            _setup = setup;
            try
            {
                Status = "Analysis host setup is running...";
                StatusChanged?.Invoke();
                var result = await install(setup.Token);
                Status = "Analysis host installed. Enable analysis for this Editor session to use it.";
                return result;
            }
            catch (OperationCanceledException) when (setup.IsCancellationRequested)
            {
                Status = "Analysis host setup canceled.";
                throw;
            }
            catch (Exception error)
            {
                Status = "Analysis setup: " + error.Message;
                throw;
            }
            finally
            {
                _setup = null;
                StatusChanged?.Invoke();
            }
        }
    }
}
