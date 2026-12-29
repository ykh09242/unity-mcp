using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MCPForUnity.Editor.Helpers
{
    // A file may be replaced across an Editor update even with identical
    // length and LastWriteTime. Never cache a handle per inventory entry.
    internal static class FileRevision
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Identity
        {
            internal ulong Volume,
                Low,
                High;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicInfo
        {
            internal long Creation,
                Access,
                LastWrite,
                Change;
            internal uint Attributes;
        }

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
        private static extern int ReadIdentity(SafeFileHandle handle, int kind, out Identity identity, uint size);

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
        private static extern int ReadTimes(SafeFileHandle handle, int kind, out BasicInfo times, uint size);

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle OpenMetadata(
            string path,
            uint access,
            FileShare share,
            IntPtr security,
            FileMode disposition,
            uint flags,
            IntPtr template
        );

        internal static bool SameObject((ulong, ulong, long, long) left, (ulong, ulong, long, long) right) =>
            left.Item1 == right.Item1 && left.Item2 == right.Item2 && (Path.DirectorySeparatorChar != '\\' || left.Item3 == right.Item3);

        // Rollback needs an object identity, even when the filesystem
        // cannot provide a fine-grained change time for cached admission.
        internal static (ulong, ulong, long, long)? ReadObject(string path, bool directory = false) => Read(path, directory, requireRevision: false);

        internal static (ulong, ulong, long, long) Require(string path, bool directory = false) =>
            Read(path, directory) ?? throw new IOException("Cannot verify the build output identity on this filesystem. No file content was read.");

        internal static (ulong, ulong, long, long)? Read(string path, bool directory = false) => Read(path, directory, requireRevision: true);

        private static (ulong, ulong, long, long)? Read(string path, bool directory, bool requireRevision)
        {
            if (Path.DirectorySeparatorChar != '\\')
                return UnixFileIdentity.Read(path, requireRevision: requireRevision);
            // Metadata access only. Inspect a reparse point itself, never its target.
            const uint openReparsePoint = 0x00200000;
            const uint backupSemantics = 0x02000000;
            using var handle = OpenMetadata(
                path,
                0,
                FileShare.ReadWrite | FileShare.Delete,
                IntPtr.Zero,
                FileMode.Open,
                openReparsePoint | (directory ? backupSemantics : 0),
                IntPtr.Zero
            );
            if (handle.IsInvalid)
                throw new IOException("Cannot open the file for identity verification.", Marshal.GetLastWin32Error());
            if (ReadTimes(handle, 0, out var info, (uint)Marshal.SizeOf<BasicInfo>()) != 0)
            {
                if ((info.Attributes & (uint)FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Cannot verify a linked file.");
                if (((info.Attributes & (uint)FileAttributes.Directory) != 0) != directory)
                    throw new IOException("The output changed between a file and a directory.");
                if ((!requireRevision || info.Change != 0) && ReadIdentity(handle, 18, out var identity, (uint)Marshal.SizeOf<Identity>()) != 0)
                    return (identity.Volume, identity.Low, unchecked((long)identity.High), info.Change);
            }

            // Do not hash an unbounded file on the Editor thread. A caller must
            // either repeat admission or decline destructive work without a revision.
            return null;
        }
    }

    // Mono.Posix is optional in Editor profiles. Use the runtime's portable stat
    // mapping rather than duplicating the different Darwin and Linux struct layouts.
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class UnixFileIdentity
    {
        private static readonly Type Stat = Type.GetType("Mono.Unix.Native.Stat, Mono.Posix", false);
        private static readonly MethodInfo ReadStat = Stat
            ?.Assembly.GetType("Mono.Unix.Native.Syscall")
            ?.GetMethod("stat", new[] { typeof(string), Stat.MakeByRefType() });
        private static readonly FieldInfo Device = Stat?.GetField("st_dev");
        private static readonly FieldInfo Inode = Stat?.GetField("st_ino");
        private static readonly FieldInfo Changed = Stat?.GetField("st_ctime");
        private static readonly FieldInfo Nanoseconds = Stat?.GetField("st_ctime_nsec");
        private static volatile bool unavailable;

        internal static (ulong, ulong, long, long)? Read(string file, Func<InvalidOperationException> drift = null, bool requireRevision = true)
        {
            if (unavailable || ReadStat == null || Device == null || Inode == null || (requireRevision && (Changed == null || Nanoseconds == null)))
                return null;
            object[] args = { file, null };
            try
            {
                if ((int)ReadStat.Invoke(null, args) != 0)
                    throw drift?.Invoke() ?? new InvalidOperationException("Could not inspect the file identity.");
            }
            catch (TargetInvocationException ex) when (ex.GetBaseException() is DllNotFoundException || ex.GetBaseException() is EntryPointNotFoundException)
            {
                unavailable = true;
                return null;
            }
            object stat = args[1];
            if (!requireRevision)
                return ((ulong)Device.GetValue(stat), (ulong)Inode.GetValue(stat), 0L, 0L);
            long nanoseconds = (long)Nanoseconds.GetValue(stat);
            // A low-resolution filesystem may silently return whole seconds.
            if (nanoseconds == 0)
                return null;
            return ((ulong)Device.GetValue(stat), (ulong)Inode.GetValue(stat), (long)Changed.GetValue(stat), nanoseconds);
        }
    }
}
