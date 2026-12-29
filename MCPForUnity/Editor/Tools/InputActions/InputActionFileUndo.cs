using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.InputActions
{
    internal sealed class InputActionUndoState : ScriptableObject
    {
        [SerializeField]
        internal bool IsAfter;
    }

#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [InitializeOnLoad]
    internal static class InputActionFileUndo
    {
        private sealed class Record
        {
            internal string Path,
                Guid;
            internal byte[] Before,
                After;
            internal bool Applied,
                Conflict;
            internal int Group;
            internal long Size => (long)Before.Length + After.Length;
            internal InputActionUndoState State;
        }

        private static readonly List<Record> Records = new();
        private const int RecordLimit = 32;
        private const long ByteLimit = 64L * 1024 * 1024;

        private static void TrimHistory()
        {
            // Only retire complete native groups after a successful publication.
            long bytes = Records.Sum(entry => entry.Size);
            while (Records.Count > RecordLimit || bytes > ByteLimit)
            {
                int group = Records[0].Group;
                do
                {
                    var first = Records[0];
                    bytes -= first.Size;
                    Records.RemoveAt(0);
                    Release(first);
                } while (Records.Count > 0 && Records[0].Group == group);
            }
        }

        static InputActionFileUndo()
        {
            Undo.undoRedoPerformed += Restore;
            AssemblyReloadEvents.beforeAssemblyReload += Clear;
            EditorApplication.quitting += Clear;
        }

        internal static string Status(string path) => Records.Any(record => record.Path == path && record.Conflict) ? "conflict" : "ready";

        internal static void Apply(string path, string guid, byte[] before, byte[] after, Action beforeCommit = null) =>
            ApplyObserved(path, guid, before, after, beforeCommit);

        internal static void ApplyObserved(string path, string guid, byte[] before, byte[] after, Action beforeCommit = null, Action afterWrite = null)
        {
            // A temporarily unavailable path can be restored. Evict by
            // committed history only, never by observing one missing member.
            // Start a new group only when one contiguous group would itself
            // exceed the retention window. Failed publication keeps old records.
            int group = Undo.GetCurrentGroup();
            var current = Records.Where(entry => entry.Group == group);
            if (current.Count() >= RecordLimit || current.Sum(entry => entry.Size) + before.Length + after.Length > ByteLimit)
            {
                Undo.IncrementCurrentGroup();
                group = Undo.GetCurrentGroup();
            }
            var state = ScriptableObject.CreateInstance<InputActionUndoState>();
            state.hideFlags = HideFlags.HideAndDontSave;
            state.name = "InputAction source edit";
            var record = new Record
            {
                Path = path,
                Guid = guid,
                Group = group,
                Before = (byte[])before.Clone(),
                After = (byte[])after.Clone(),
                State = state,
            };
            Undo.RegisterCompleteObjectUndo(state, "Edit InputAction source");
            try
            {
                Write(path, guid, before, after, beforeCommit);
                afterWrite?.Invoke();
                record.Applied = true;
                state.IsAfter = true;
                Records.Add(record);
                Undo.FlushUndoRecordObjects();
                TrimHistory();
                Import(path, guid);
            }
            catch
            {
                if (!Records.Contains(record))
                    Release(record);
                throw;
            }
        }

        private static void Write(string path, string guid, byte[] expected, byte[] replacement, Action beforeCommit = null)
        {
            string full = AssetPathUtility.GetFullAssetPath(path);
            VerifyIdentity(path, full, guid);
            AtomicAssetFile.Replace(full, replacement, AtomicAssetFile.Digest(expected), () =>
            {
                beforeCommit?.Invoke();
                VerifyIdentity(path, full, guid);
            });
        }

        private static void VerifyIdentity(string path, string full, string guid)
        {
            if (AssetDatabase.AssetPathToGUID(path) != guid)
                throw new InvalidOperationException("InputAction asset identity changed; no file restoration was attempted.");
            var meta = new FileInfo(full + ".meta");
            if (!meta.Exists || meta.Length > 16384 || !File.ReadAllLines(meta.FullName).Contains("guid: " + guid))
                throw new InvalidOperationException("InputAction metadata identity changed; no source write was attempted.");
        }

        private static void Import(string path, string guid)
        {
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            if (AssetDatabase.AssetPathToGUID(path) != guid || AssetDatabase.LoadAssetAtPath(path, ManageInputActions.AssetType) == null)
                throw new InvalidOperationException(
                    "InputAction source was written, but native import or identity verification failed. Inspect before retrying."
                );
        }

        private static void Restore()
        {
            // A native Undo group may contain several writes: undo newest first, redo oldest first.
            var pending = Records.Where(record => record.State != null && record.State.IsAfter != record.Applied && !record.Conflict).ToArray();
            foreach (Record record in pending.Where(record => !record.State.IsAfter).Reverse())
                Restore(record);
            foreach (Record record in pending.Where(record => record.State.IsAfter))
                Restore(record);
        }

        private static void Restore(Record record)
        {
            try
            {
                Write(record.Path, record.Guid, record.Applied ? record.After : record.Before, record.State.IsAfter ? record.After : record.Before);
                record.Applied = record.State.IsAfter;
                Import(record.Path, record.Guid);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is ArgumentException)
            {
                record.Conflict = true;
                Debug.LogWarning(
                    "InputAction file Undo/Redo could not restore its recorded source; drift never authorizes overwriting external bytes: " + ex.Message
                );
            }
        }

        private static void Release(Record record)
        {
            if (record.State == null)
                return;
            Undo.ClearUndo(record.State);
            UnityEngine.Object.DestroyImmediate(record.State);
        }

        private static void Clear()
        {
            foreach (Record record in Records)
                Release(record);
            Records.Clear();
        }
    }
}
