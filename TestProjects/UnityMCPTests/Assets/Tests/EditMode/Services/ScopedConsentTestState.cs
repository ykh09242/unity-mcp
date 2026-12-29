using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Services;
using NUnit.Framework;
using UnityEditor;

namespace MCPForUnityTests.Editor.Services
{
    // Uses the real consent transaction with an isolated preference domain. It
    // never grants into the user's EditorPrefs or consumes Shared latch capacity.
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal sealed class ScopedConsentTestState : IToolConsentStorage, IDisposable
    {
        private static readonly FieldInfo ServiceField = typeof(MCPServiceLocator).GetField(
            "_toolConsentService",
            BindingFlags.Static | BindingFlags.NonPublic
        );
        private readonly object previous;
        private readonly int mainThread = Thread.CurrentThread.ManagedThreadId;
        private readonly Dictionary<(ToolConsentStorageScope, string), bool> bools = new();
        private readonly Dictionary<(ToolConsentStorageScope, string), string> strings = new();
        internal readonly ToolConsentProcessState Domain = new();
        internal string Root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "core12-entry-" + Guid.NewGuid().ToString("N")));
        internal ToolConsentService Service { get; }
        internal int StorageReads,
            StorageWrites;
        internal bool FailAfterNextWrite,
            FailAll;

        internal ScopedConsentTestState(params string[] enabled)
        {
            previous = ServiceField.GetValue(null);
            Service = new ToolConsentService(this, () => Thread.CurrentThread.ManagedThreadId == mainThread, () => Root, Domain);
            ServiceField.SetValue(null, Service);
            try
            {
                foreach (string name in enabled)
                    Assert.IsTrue(Service.Grant(name, ToolConsentScope.EditorSession).Succeeded);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void Read()
        {
            StorageReads++;
            if (FailAll)
                throw new IOException("Owned consent read failure");
        }

        private void BeforeWrite()
        {
            StorageWrites++;
            if (FailAll)
                throw new IOException("Owned consent write failure");
        }

        private void AfterWrite()
        {
            if (!FailAfterNextWrite)
                return;
            FailAfterNextWrite = false;
            throw new IOException("Owned committed write then failure");
        }

        public bool GetBool(ToolConsentStorageScope scope, string key)
        {
            Read();
            if (key.StartsWith(EditorPrefKeys.ToolEnabledPrefix + "ExplicitConsent.", StringComparison.Ordinal))
                return EditorPrefs.GetBool(key, false);
            return bools.TryGetValue((scope, key), out bool value) && value;
        }

        public void SetBool(ToolConsentStorageScope scope, string key, bool value)
        {
            BeforeWrite();
            bools[(scope, key)] = value;
            AfterWrite();
        }

        public void DeleteBool(ToolConsentStorageScope scope, string key)
        {
            BeforeWrite();
            bools.Remove((scope, key));
            AfterWrite();
        }

        public string GetString(ToolConsentStorageScope scope, string key)
        {
            Read();
            return strings.TryGetValue((scope, key), out string value) ? value : null;
        }

        public void SetString(ToolConsentStorageScope scope, string key, string value)
        {
            BeforeWrite();
            strings[(scope, key)] = value;
            AfterWrite();
        }

        public void Dispose() => ServiceField.SetValue(null, previous);
    }
}
