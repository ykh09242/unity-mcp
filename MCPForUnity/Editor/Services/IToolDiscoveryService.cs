using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Services
{
    /// <summary>
    /// Metadata for a discovered tool
    /// </summary>
    public class ToolMetadata
    {
        public string Name { get; set; }
        public string DisplayName { get; set; }
        public string Description { get; set; }
        public bool StructuredOutput { get; set; }
        public List<ParameterMetadata> Parameters { get; set; }
        public string ClassName { get; set; }
        public string Namespace { get; set; }
        public string AssemblyName { get; set; }
        public bool AutoRegister { get; set; } = true;
        public bool RequiresExplicitConsent { get; set; }
        public bool RequiresPolling { get; set; } = false;
        public string PollAction { get; set; } = "status";
        public int MaxPollSeconds { get; set; } = 0;
        public bool IsBuiltIn { get; set; }
        public string Group { get; set; } = "core";

        /// <summary>Initial selection only. Saved preferences and scoped consent take precedence.</summary>
        public bool EnabledByDefault =>
            !RequiresExplicitConsent && (IsBuiltIn ? string.Equals(Group ?? "core", "core", System.StringComparison.OrdinalIgnoreCase) : AutoRegister);
        public int SchemaVersion { get; set; }
        public JObject InputSchema { get; set; }
        public JObject OutputDataSchema { get; set; }
        public string SchemaError { get; set; }

        // A declaration-level failure is isolated before either catalog is serialized.
        // Other failures (e.g. unsupported schema contracts) still abort the snapshot.
        internal bool InvalidDeclaration { get; set; }
    }

    /// <summary>
    /// Metadata for a tool parameter
    /// </summary>
    public class ParameterMetadata
    {
        public string Name { get; set; }
        public string Description { get; set; }
        public string Type { get; set; } // "string", "int", "bool", "float", etc.
        public bool Required { get; set; }
        public string DefaultValue { get; set; }
    }

    /// <summary>
    /// Service for discovering MCP tools via reflection
    /// </summary>
    public interface IToolDiscoveryService
    {
        /// <summary>
        /// Discovers tools marked with [McpForUnityTool] that expose a supported command handler.
        /// </summary>
        List<ToolMetadata> DiscoverAllTools();

        /// <summary>
        /// Gets metadata for a specific tool
        /// </summary>
        ToolMetadata GetToolMetadata(string toolName);

        /// <summary>
        /// Returns only the tools currently enabled for registration
        /// </summary>
        List<ToolMetadata> GetEnabledTools();

        /// <summary>
        /// Checks whether a tool is currently enabled for registration
        /// </summary>
        bool IsToolEnabled(string toolName);

        /// <summary>
        /// Updates the enabled state for a tool
        /// </summary>
        void SetToolEnabled(string toolName, bool enabled);

        /// <summary>
        /// Invalidates the tool discovery cache
        /// </summary>
        void InvalidateCache();
    }
}
