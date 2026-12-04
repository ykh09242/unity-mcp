using System;
using System.IO;
using MCPForUnity.Editor.Dependencies.Models;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;

namespace MCPForUnity.Editor.Dependencies.PlatformDetectors
{
    /// <summary>
    /// Base class for platform-specific dependency detection
    /// </summary>
    public abstract class PlatformDetectorBase : IPlatformDetector
    {
        public abstract string PlatformName { get; }
        public abstract bool CanDetect { get; }

        public abstract DependencyStatus DetectPython();
        public abstract string GetPythonInstallUrl();
        public abstract string GetUvInstallUrl();
        public abstract string GetInstallationRecommendations();

        private string capturedUvxPath;
        private bool pathsCaptured;
        private bool capturedOverride;
        private bool capturedFallback;
        private Func<string, System.Threading.Tasks.Task<string>> validateUvx;
        private PathResolverService capturedResolver;
        private string capturedSearchKey;

        // Capture preferences on the Editor thread; the clone is owned by one background check.
        internal PlatformDetectorBase CaptureForBackground()
        {
            var copy = (PlatformDetectorBase)MemberwiseClone();
            var paths = MCPServiceLocator.Paths;
            copy.capturedResolver = paths as PathResolverService;
            copy.capturedSearchKey = copy.capturedResolver?.UvxSearchKey;
            copy.capturedUvxPath = copy.capturedResolver == null ? paths.GetUvxPath() : copy.capturedResolver.GetUvxCandidatePath();
            copy.capturedOverride = paths.HasUvxPathOverride;
            copy.capturedFallback = paths.HasUvxPathFallback;
            copy.validateUvx = paths.ValidateUvxExecutableAsync;
            copy.pathsCaptured = true;
            return copy;
        }

        internal string UvxInputIdentity => capturedSearchKey + "|" + capturedUvxPath + "|" + capturedOverride + "|" + capturedFallback;
        internal string UvxInputPath => capturedUvxPath;

        internal void RecordUvxSelection(DependencyStatus status)
        {
            if (status.IsAvailable && !string.IsNullOrEmpty(status.Path))
            {
                status.CheckedExecutableIdentity = PathResolverService.ExecutableIdentity(status.Path);
                status.UvxSearchKey = capturedSearchKey;
            }
            if (capturedResolver == null || capturedResolver.RecordUvxSelection(capturedSearchKey, status.IsAvailable ? status.Path : null, capturedFallback))
                return;
            status.IsAvailable = false;
            status.ErrorMessage = "The uv executable changed during validation. Refresh to check it again.";
        }

        protected bool HasExplicitUvxOverride => pathsCaptured ? capturedOverride : MCPServiceLocator.Paths.HasUvxPathOverride;
        protected bool HasUvxFallback => pathsCaptured ? capturedFallback : MCPServiceLocator.Paths.HasUvxPathFallback;
        protected virtual string UvSearchPathAdditions => null;

        protected bool TryFindPythonViaUv(out string version, out string fullPath)
        {
            version = null;
            fullPath = null;
            try
            {
                var uv = DetectUv();
                if (!uv.IsAvailable || string.IsNullOrWhiteSpace(uv.Path))
                    return false;
                string executable = uv.Path;
                if (!Path.IsPathRooted(executable) && TryFindInPath(executable, out string resolved))
                    executable = resolved;
                // uvx is the tool runner, not the Python-management command. Stay with
                // its selected installation rather than falling back to another uv on PATH.
                if (string.Equals(Path.GetFileNameWithoutExtension(executable), "uvx", StringComparison.OrdinalIgnoreCase))
                    executable = Path.Combine(Path.GetDirectoryName(executable) ?? "", "uv" + Path.GetExtension(executable));
                if (!Path.IsPathRooted(executable) || !File.Exists(executable))
                    return false;

                const string arguments = "python find --managed-python --no-python-downloads --system \">=3.11\"";
                if (!RunPythonDiscoveryCommand(executable, arguments, out string output, out _))
                    return false;
                // `python find` emits one full executable path; whitespace within it is significant.
                string candidate = output.Trim();
                if (!Path.IsPathRooted(candidate) || !File.Exists(candidate))
                    return false;
                if (!RunPythonDiscoveryCommand(candidate, "--version", out string stdout, out string stderr))
                    return false;
                string reported = (string.IsNullOrWhiteSpace(stdout) ? stderr : stdout).Trim();
                if (!reported.StartsWith("Python ", StringComparison.Ordinal))
                    return false;
                string detectedVersion = reported.Substring(7);
                if (!IsSupportedPythonVersion(detectedVersion))
                    return false;
                version = detectedVersion;
                fullPath = candidate;
                return true;
            }
            catch
            {
                return false;
            }
        }

        protected virtual bool RunPythonDiscoveryCommand(string executable, string arguments, out string stdout, out string stderr)
        {
            return ExecPath.TryRun(executable, arguments, null, out stdout, out stderr, 5000);
        }

        public virtual DependencyStatus DetectUv()
        {
            var status = new DependencyStatus("uv Package Manager", isRequired: true) { InstallationHint = GetUvInstallUrl() };

            try
            {
                // Get uv path from PathResolverService (respects override)
                var paths = pathsCaptured ? null : MCPServiceLocator.Paths;
                string uvxPath =
                    pathsCaptured ? capturedUvxPath
                    : paths is PathResolverService resolver ? resolver.GetUvxCandidatePath()
                    : paths.GetUvxPath();

                // Verify uv executable and get version
                string version = ProbeUvx(uvxPath);
                if (version == null && (!HasExplicitUvxOverride || HasUvxFallback))
                {
                    string additions = UvSearchPathAdditions;
                    if (
                        TryValidateUvWithPath("uv", additions, out string discoveredVersion, out string discoveredPath)
                        || TryValidateUvWithPath("uvx", additions, out discoveredVersion, out discoveredPath)
                    )
                    {
                        version = discoveredVersion;
                        uvxPath = discoveredPath;
                    }
                }
                if (version != null)
                {
                    status.IsAvailable = true;
                    status.Version = version;
                    status.Path = uvxPath;

                    // Check if we used fallback from override to system path
                    if (HasUvxFallback)
                    {
                        status.Details = $"Using {uvxPath} (override unavailable)";
                    }
                    else
                    {
                        status.Details = $"Using {uvxPath}";
                    }
                    return status;
                }

                status.ErrorMessage =
                    HasExplicitUvxOverride && !HasUvxFallback
                        ? "The configured uv override could not be validated. Check Advanced Settings and refresh."
                        : "No usable uv or uvx executable was found.";
            }
            catch (Exception ex)
            {
                status.ErrorMessage = $"Error detecting uvx: {ex.Message}";
            }

            return status;
        }

        // Git is not needed to run the bridge, only to add or update the package from a Git URL
        // in the Package Manager, which is the install path most users take (issue #1216). It is
        // reported as optional so a missing git never blocks setup, but the row tells the user why
        // "Error when executing git command" appeared and how to clear it.
        public const string GitInstallUrl = "https://git-scm.com/downloads";

        public virtual DependencyStatus DetectGit()
        {
            var status = new DependencyStatus("Git", isRequired: false) { InstallationHint = GitInstallUrl };

            try
            {
                if (!TryFindInPath("git", out string gitPath))
                {
                    status.ErrorMessage = "git not found";
                    status.Details = "Only needed to add or update MCP for Unity from a Git URL in the Package Manager.";
                    return status;
                }

                if (
                    ExecPath.TryRun(gitPath, "--version", null, out string stdout, out string stderr, 5000)
                    && TryParseGitVersion(string.IsNullOrWhiteSpace(stdout) ? stderr : stdout, out string version)
                )
                {
                    status.IsAvailable = true;
                    status.Version = version;
                    status.Path = gitPath;
                    status.Details =
                        "If the Package Manager still reports 'not in a git directory', git is refusing a folder "
                        + "owned by another user: run git config --global --add safe.directory \"<your Unity project folder>\"";
                    return status;
                }

                status.ErrorMessage = "git found but did not report a version";
                status.Path = gitPath;
            }
            catch (Exception ex)
            {
                status.ErrorMessage = $"Error detecting git: {ex.Message}";
            }

            return status;
        }

        /// <summary>Parses "git version 2.45.1.windows.1" or "git version 2.39.5 (Apple Git-154)" into "2.45.1.windows.1" / "2.39.5".</summary>
        internal static bool TryParseGitVersion(string output, out string version)
        {
            version = null;
            string line = (output ?? string.Empty).Trim();
            const string prefix = "git version ";
            if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string rest = line.Substring(prefix.Length).Trim();
            int end = rest.IndexOfAny(new[] { ' ', '\r', '\n' });
            version = end >= 0 ? rest.Substring(0, end) : rest;
            return version.Length > 0 && char.IsDigit(version[0]);
        }

        internal bool IsSupportedPythonVersion(string version)
        {
            return TryParseVersion(version, out int major, out int minor) && (major > 3 || (major == 3 && minor >= 11));
        }

        protected bool TryParseVersion(string version, out int major, out int minor)
        {
            major = 0;
            minor = 0;

            try
            {
                var parts = version.Split('.');
                if (parts.Length >= 2)
                {
                    return int.TryParse(parts[0], out major) && int.TryParse(parts[1], out minor);
                }
            }
            catch
            {
                // Ignore parsing errors
            }

            return false;
        }

        private string ProbeUvx(string executable) =>
            pathsCaptured
                ? validateUvx(executable).GetAwaiter().GetResult()
                : (MCPServiceLocator.Paths.TryValidateUvxExecutable(executable, out string detected) ? detected : null);

        private bool TryValidateUvWithPath(string command, string augmentedPath, out string version, out string fullPath)
        {
            version = null;
            fullPath = null;

            try
            {
                foreach (string candidate in PathResolverService.EnumerateCommandCandidates(command, augmentedPath))
                {
                    if (!File.Exists(candidate))
                        continue;
                    string absolutePath = Path.GetFullPath(candidate);
                    // Probe the exact path with the inherited environment that can also
                    // be used by a client launched separately from Unity.
                    version = ProbeUvx(absolutePath);
                    if (version == null)
                        continue;
                    fullPath = absolutePath;
                    return true;
                }
            }
            catch
            {
                // Ignore validation errors
            }

            return false;
        }

        // Add abstract method for subclasses to implement
        protected abstract bool TryFindInPath(string executable, out string fullPath);
    }
}
