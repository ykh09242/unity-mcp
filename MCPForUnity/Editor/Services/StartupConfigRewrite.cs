using System;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Migrations;
using UnityEditor;
using UnityEditor.PackageManager;

namespace MCPForUnity.Editor.Services
{
    /// <summary>Refreshes owned stdio configurations after domain load and package registration.</summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [InitializeOnLoad]
    public static class StartupConfigRewrite
    {
        public const string SESSION_GUARD_KEY = "MCPForUnity.StartupConfigRewrite.Ran";

        static StartupConfigRewrite()
        {
            if (UnityEditorInternal.InternalEditorUtility.inBatchMode)
                return;
            // AssetImportWorker subprocesses share [InitializeOnLoad] but don't host MCP and
            // shouldn't be writing client configs from a half-loaded domain (same surface as
            // issue #1134 in CommandRegistry).
            if (IsRunningInAssetImportWorker())
                return;
            Events.registeredPackages += OnPackagesRegistered;
            ScheduleRefresh();
        }

        private static void OnPackagesRegistered(PackageRegistrationEventArgs packages)
        {
            if (packages.added.Concat(packages.changedTo).Any(package => package.name == "com.ykh09242.unity-mcp"))
                ScheduleRefresh();
        }

        private static void ScheduleRefresh()
        {
            EditorApplication.delayCall -= RunOnce;
            EditorApplication.delayCall += RunOnce;
        }

        private static void RunOnce()
        {
            // Preserve the public session indicator. Per-entry completion stamps decide eligibility
            // even when a package changes after this Editor session has already started.
            SessionState.SetBool(SESSION_GUARD_KEY, true);
            StdIoVersionMigration.RunMigrationIfNeeded();
        }

        private static bool? _cachedIsAssetImportWorker;

        private static bool IsRunningInAssetImportWorker()
        {
            if (_cachedIsAssetImportWorker.HasValue)
                return _cachedIsAssetImportWorker.Value;

            bool result = false;
            try
            {
                var method = typeof(UnityEditor.AssetDatabase).GetMethod(
                    "IsAssetImportWorkerProcess",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic
                );
                if (method != null && method.GetParameters().Length == 0)
                    result = method.Invoke(null, null) is bool b && b;
            }
            catch { }

            if (!result)
            {
                try
                {
                    string cmd = Environment.CommandLine ?? string.Empty;
                    if (
                        cmd.IndexOf("-importWorker", StringComparison.OrdinalIgnoreCase) >= 0
                        || cmd.IndexOf("AssetImportWorker", StringComparison.OrdinalIgnoreCase) >= 0
                    )
                        result = true;
                }
                catch { }
            }

            _cachedIsAssetImportWorker = result;
            return result;
        }
    }
}
