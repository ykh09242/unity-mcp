using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Resources;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace MCPForUnity.Editor.Services
{
    public class ResourceDiscoveryService : IResourceDiscoveryService
    {
        private Dictionary<string, ResourceMetadata> _cachedResources;
        private bool _preferencesInitialized;
        private readonly Func<string, bool> hasPreference;
        private readonly Func<string, bool, bool> getPreference;
        private readonly Action<string, bool> setPreference;

        public ResourceDiscoveryService()
            : this(EditorPrefs.HasKey, EditorPrefs.GetBool, EditorPrefs.SetBool) { }

        internal ResourceDiscoveryService(Func<string, bool> hasPreference, Func<string, bool, bool> getPreference, Action<string, bool> setPreference)
        {
            this.hasPreference = hasPreference;
            this.getPreference = getPreference;
            this.setPreference = setPreference;
        }

        public List<ResourceMetadata> DiscoverAllResources()
        {
            EnsureResourcesDiscovered();
            return _cachedResources.Values.ToList();
        }

        internal JObject CaptureDiagnosticCounts()
        {
            EnsureResourcesDiscovered(false);
            return new JObject { ["known"] = _cachedResources.Count, ["enabled"] = _cachedResources.Keys.Count(IsResourceEnabled) };
        }

        private void EnsureResourcesDiscovered(bool initializePreferences = true)
        {
            _cachedResources ??= DiscoverResources();
            if (initializePreferences && !_preferencesInitialized)
            {
                foreach (var metadata in _cachedResources.Values)
                    EnsurePreferenceInitialized(metadata);
                _preferencesInitialized = true;
            }
        }

        private Dictionary<string, ResourceMetadata> DiscoverResources()
        {
            var resources = new Dictionary<string, ResourceMetadata>();
            var resourceTypes = ToolDiscoveryService.InRegistrationOrder(TypeCache.GetTypesWithAttribute<McpForUnityResourceAttribute>());
            foreach (var type in resourceTypes)
            {
                McpForUnityResourceAttribute resourceAttr;
                try
                {
                    resourceAttr = type.GetCustomAttribute<McpForUnityResourceAttribute>();
                    if (CommandRegistry.GetCommandMethod(type) == null)
                        continue;
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"Failed to discover MCP resource {type.FullName}: {ex.Message}");
                    continue;
                }

                if (resourceAttr == null)
                {
                    continue;
                }

                var metadata = ExtractResourceMetadata(type, resourceAttr);
                if (metadata != null)
                {
                    if (resources.ContainsKey(metadata.Name))
                    {
                        McpLog.Warn($"Duplicate resource name '{metadata.Name}' from {type.FullName}; overwriting previous registration.");
                    }
                    resources[metadata.Name] = metadata;
                }
            }

            McpLog.Info($"Discovered {resources.Count} MCP resources via reflection", false);
            return resources;
        }

        public ResourceMetadata GetResourceMetadata(string resourceName)
        {
            if (string.IsNullOrEmpty(resourceName))
            {
                return null;
            }

            EnsureResourcesDiscovered();

            return _cachedResources.TryGetValue(resourceName, out var metadata) ? metadata : null;
        }

        public List<ResourceMetadata> GetEnabledResources()
        {
            EnsureResourcesDiscovered();
            return _cachedResources.Values.Where(r => IsResourceEnabled(r.Name)).ToList();
        }

        public bool IsResourceEnabled(string resourceName)
        {
            if (string.IsNullOrEmpty(resourceName))
            {
                return false;
            }

            string key = GetResourcePreferenceKey(resourceName);
            if (hasPreference(key))
            {
                return getPreference(key, true);
            }

            // Default: all resources enabled
            return true;
        }

        public void SetResourceEnabled(string resourceName, bool enabled)
        {
            if (string.IsNullOrEmpty(resourceName))
            {
                return;
            }

            string key = GetResourcePreferenceKey(resourceName);
            setPreference(key, enabled);
        }

        public void InvalidateCache()
        {
            _cachedResources = null;
            _preferencesInitialized = false;
        }

        private ResourceMetadata ExtractResourceMetadata(Type type, McpForUnityResourceAttribute resourceAttr)
        {
            try
            {
                string resourceName = resourceAttr.ResourceName;
                if (string.IsNullOrEmpty(resourceName))
                {
                    resourceName = StringCaseUtility.ToSnakeCase(type.Name);
                }

                string description = resourceAttr.Description ?? $"Resource: {resourceName}";

                var metadata = new ResourceMetadata
                {
                    Name = resourceName,
                    Description = description,
                    ClassName = type.Name,
                    Namespace = type.Namespace ?? "",
                    AssemblyName = type.Assembly.GetName().Name,
                };

                metadata.IsBuiltIn = StringCaseUtility.IsBuiltInMcpType(type, metadata.AssemblyName, "MCPForUnity.Editor.Resources");

                return metadata;
            }
            catch (Exception ex)
            {
                McpLog.Error($"Failed to extract metadata for resource {type.Name}: {ex.Message}");
                return null;
            }
        }

        private void EnsurePreferenceInitialized(ResourceMetadata metadata)
        {
            if (metadata == null || string.IsNullOrEmpty(metadata.Name))
            {
                return;
            }

            string key = GetResourcePreferenceKey(metadata.Name);
            if (!hasPreference(key))
            {
                setPreference(key, true);
            }
        }

        private static string GetResourcePreferenceKey(string resourceName)
        {
            return EditorPrefKeys.ResourceEnabledPrefix + resourceName;
        }
    }
}
