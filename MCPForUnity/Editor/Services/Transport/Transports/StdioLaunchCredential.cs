using System;
using System.IO;
using System.Runtime.InteropServices;
using MCPForUnity.Editor.Security;

namespace MCPForUnity.Editor.Services.Transport.Transports
{
    /// <summary>Publish a dedicated per-launch credential without Windows ACL assumptions.</summary>
    internal sealed class StdioLaunchCredential : IDisposable
    {
        private readonly string generation;
        private string ownerMarker;
        private readonly WindowsCredentialKeyStore windows = null;
        private int parentFd = -1;
        private int directoryFd = -1;
        private bool createdDirectory = false;

        [DllImport("libc", SetLastError = true)]
        private static extern int open(string path, int flags);

        [DllImport("libc", SetLastError = true)]
        private static extern int openat(int parent, string path, int flags, uint mode);

        [DllImport("libc", SetLastError = true)]
        private static extern int mkdirat(int parent, string path, uint mode);

        [DllImport("libc", SetLastError = true)]
        private static extern int unlinkat(int parent, string path, int flags);

        [DllImport("libc", SetLastError = true)]
        private static extern IntPtr write(int descriptor, byte[] bytes, UIntPtr length);

        [DllImport("libc")]
        private static extern int close(int descriptor);

        // Official Linux asm-generic/fcntl.h and Apple xnu bsd/sys/fcntl.h.
#if UNITY_EDITOR_OSX
        private const int DirectoryFlags = 0x00100000 | 0x00000100 | 0x01000000;
        private const int TokenFlags = 1 | 0x00000200 | 0x00000800 | 0x00000100 | 0x01000000;
        private const int RemoveDirectory = 0x0080;
#else
        private const int DirectoryFlags = (1 << 16) | (1 << 17) | (1 << 19);
        private const int TokenFlags = 1 | (1 << 6) | (1 << 7) | (1 << 17) | (1 << 19);
        private const int RemoveDirectory = 0x200;
#endif

        internal StdioLaunchCredential(string generation, string token, string ownedHome = null, bool trackOwner = false)
        {
            if (generation == null || !System.Text.RegularExpressions.Regex.IsMatch(generation, "\\A[0-9a-f]{32}\\z"))
                throw new ArgumentException("Invalid stdio launch generation");
            this.generation = generation;
#if UNITY_EDITOR_WIN
            windows = new WindowsCredentialKeyStore("MCPForUnity.Stdio");
            if (trackOwner)
                ownerMarker = TrackOwner(generation, windows.Delete);
            windows.Set(generation, token);
#else
#if UNITY_EDITOR_OSX
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                throw new PlatformNotSupportedException();
#elif UNITY_EDITOR_LINUX
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Linux) || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException();
#else
            throw new PlatformNotSupportedException("No secure stdio credential storage for this platform");
#endif
            try
            {
                parentFd = open(ownedHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), DirectoryFlags);
                if (parentFd < 0)
                    throw new IOException("Cannot open private stdio credential home");
                foreach (string part in new[] { ".unity-mcp", "stdio-auth" })
                {
                    int child = openat(parentFd, part, DirectoryFlags, 0);
                    if (child < 0 && Marshal.GetLastWin32Error() == 2)
                    {
                        if (mkdirat(parentFd, part, 448) != 0 && Marshal.GetLastWin32Error() != 17)
                            throw new IOException("Cannot create stdio credential directory");
                        child = openat(parentFd, part, DirectoryFlags, 0);
                    }
                    if (child < 0)
                        throw new IOException("Cannot open stdio credential directory without following links");
                    close(parentFd);
                    parentFd = child;
                }
                if (trackOwner)
                    ownerMarker = TrackOwner(generation, RetireDirectory);
                if (mkdirat(parentFd, generation, 448) != 0)
                    throw new IOException("Cannot create private stdio launch credential directory");
                createdDirectory = true;
                directoryFd = openat(parentFd, generation, DirectoryFlags, 0);
                if (directoryFd < 0)
                    throw new IOException("Cannot open private stdio launch credential directory");
                int tokenFd = openat(directoryFd, "token", TokenFlags, 384);
                if (tokenFd < 0)
                    throw new IOException("Cannot create private stdio launch credential file");
                try
                {
                    byte[] bytes = System.Text.Encoding.UTF8.GetBytes(token);
                    if (bytes.Length < 32 || bytes.Length > 256 || write(tokenFd, bytes, (UIntPtr)bytes.Length).ToInt64() != bytes.Length)
                        throw new IOException("Cannot publish private stdio launch credential");
                }
                finally
                {
                    close(tokenFd);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
#endif
        }

        private void RetireDirectory(string id)
        {
            int directory = openat(parentFd, id, DirectoryFlags, 0);
            if (directory < 0)
            {
                if (Marshal.GetLastWin32Error() == 2)
                    return;
                throw new IOException("Cannot confirm retired launch directory.");
            }
            try
            {
                if (unlinkat(directory, "token", 0) != 0 && Marshal.GetLastWin32Error() != 2)
                    throw new IOException("Retired launch still in use.");
            }
            finally
            {
                close(directory);
            }
            if (unlinkat(parentFd, id, RemoveDirectory) != 0 && Marshal.GetLastWin32Error() != 2)
                throw new IOException("Nonempty launch directory preserved.");
        }

        private static string TrackOwner(string generation, Action<string> remove)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!Path.IsPathRooted(local))
                return null;
            string root = Path.Combine(local, "MCPForUnity", "StdioOwners");
            try
            {
                Directory.CreateDirectory(root);
                for (DirectoryInfo current = new DirectoryInfo(root); current != null; current = current.Parent)
                    if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                        return null;
                RetireExitedOwners(root, remove, HasExited);
                using var process = System.Diagnostics.Process.GetCurrentProcess();
                string marker = Path.Combine(root, $"{generation}.{process.Id}.{process.StartTime.ToUniversalTime().Ticks}.owner");
                using (File.Open(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                return marker;
            }
            catch (Exception)
            {
                return null;
            } // Owner metadata must not prevent startup.
        }

        internal static bool HasExited(int pid, long ticks)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                // On Unix, observers can disagree on the wall-clock process start.
                // An uncertain live PID must retain its launch marker.
                return process.HasExited || RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && process.StartTime.ToUniversalTime().Ticks != ticks;
            }
            catch (ArgumentException)
            {
                return true;
            }
        }

        internal static void RetireExitedOwners(string root, Action<string> remove, Func<int, long, bool> exited)
        {
            foreach (string path in Directory.EnumerateFiles(root, "*.owner"))
            {
                try
                {
                    var fields = Path.GetFileName(path).Split('.');
                    if (
                        fields.Length != 4
                        || fields[3] != "owner"
                        || fields[0].Length != 32
                        || !Guid.TryParseExact(fields[0], "N", out var generation)
                        || generation.ToString("N") != fields[0]
                        || !int.TryParse(fields[1], out var pid)
                        || pid <= 0
                        || !long.TryParse(fields[2], out var ticks)
                        || ticks <= 0
                        || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
                        || new FileInfo(path).Length != 0
                        || !exited(pid, ticks)
                    )
                        continue;
                    remove(fields[0]);
                    File.Delete(path);
                }
                catch (Exception) { /* Unconfirmed process or deletion. Retry on the next launch. */ }
            }
        }

        public void Dispose()
        {
            if (windows != null)
                windows.Delete(generation);
            bool removed = true;
            if (directoryFd >= 0)
            {
                removed = unlinkat(directoryFd, "token", 0) == 0 || Marshal.GetLastWin32Error() == 2;
                close(directoryFd);
                directoryFd = -1;
            }
            if (parentFd >= 0)
            {
                if (createdDirectory)
                    removed &= unlinkat(parentFd, generation, RemoveDirectory) == 0 || Marshal.GetLastWin32Error() == 2;
                close(parentFd);
                parentFd = -1;
            }
            if (removed && ownerMarker != null)
            {
                try
                {
                    File.Delete(ownerMarker);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                ownerMarker = null;
            }
        }
    }
}
