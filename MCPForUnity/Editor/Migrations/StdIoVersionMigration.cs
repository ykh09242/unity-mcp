using System;
using System.Linq;
using MCPForUnity.Editor.Clients;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Models;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Migrations
{
    /// <summary>
    /// Keeps stdio MCP clients in sync with the current package version by rewriting their configs when the package updates.
    /// </summary>
    internal static class StdIoVersionMigration
    {
        internal static void RunMigrationIfNeeded()
        {
            if (!EditorPrefs.GetBool(EditorPrefKeys.AutoRegisterEnabled, true))
                return;
            string currentVersion = AssetPathUtility.GetPackageVersion();
            if (string.IsNullOrEmpty(currentVersion) || string.Equals(currentVersion, "unknown", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            string upgradeIdentity;
            try
            {
                upgradeIdentity = GetUpgradeIdentity(currentVersion, AssetPathUtility.GetMcpServerPackageSource());
            }
            catch (Exception ex)
            {
                McpLog.Warn($"Cannot refresh stdio configs: {ex.Message}");
                return;
            }

            foreach (var configurator in McpClientRegistry.All.OfType<McpClientConfiguratorBase>())
            {
                try
                {
                    if (!configurator.SupportsAutoConfigure)
                        continue;
                    string receiptKey = configurator.StdioMigrationReceiptKey;
                    if (string.IsNullOrEmpty(receiptKey))
                        continue;
                    string receipt = EditorPrefs.GetString(receiptKey, "");
                    if (!GeneratedClientConfigOwnership.IsCurrentProjectReceipt(receipt))
                        continue;
                    string marker = receiptKey + ".StdioUpgrade";
                    if (EditorPrefs.GetString(marker, "") == CompletionStamp(upgradeIdentity, receipt))
                        continue;

                    // The configurator verifies this project's exact entry before admitting a refresh.
                    var status = configurator.RefreshForStdioMigration();
                    if (status == McpStatus.Configured)
                    {
                        string updated = EditorPrefs.GetString(receiptKey, "");
                        if (GeneratedClientConfigOwnership.IsCurrentProjectReceipt(updated))
                            EditorPrefs.SetString(marker, CompletionStamp(upgradeIdentity, updated));
                    }
                    else if (status.HasValue)
                        McpLog.Warn($"Stdio config for {configurator.DisplayName} was not refreshed; it remains eligible for retry.");
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"Failed to refresh stdio config for {configurator.DisplayName}: {ex.GetType().Name}");
                }
            }
        }

        internal static string CompletionStamp(string identity, string receipt) => Hash128.Compute(identity + "|" + receipt).ToString();

        internal static string GetUpgradeIdentity(string version, string source) => version + "|" + source;
    }
}
