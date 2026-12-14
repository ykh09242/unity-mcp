using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Editor.Tools.Addressables;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace MCPForUnityTests.Editor.Tools
{
    public partial class AddressablesAuthoringTests
    {
        [Test]
        public void CatalogSnapshotRejectsDeletedSettingsImmediately()
        {
            string owner = SnapshotOwner();
            var handle = SnapshotHandle(owner, StartSnapshot(owner));
            try
            {
                StringAssert.StartsWith(root + "/", settingsPath);
                Assert.IsTrue(AssetDatabase.DeleteAsset(settingsPath));
                var response = SnapshotPage(handle, 0);
                Assert.AreEqual("addressables_snapshot_unavailable", (string)response["code"], response.ToString());
                Assert.AreEqual("addressables_snapshot_unavailable", (string)SnapshotPage(handle, 0)["code"]);
                Assert.AreEqual("addressables_snapshot_unavailable", (string)Call("close_snapshot", handle)["code"]);
            }
            finally
            {
                Call("close_snapshot", handle);
            }
        }

        [TestCase("inspect")]
        [TestCase("open_snapshot")]
        public void CatalogSnapshotRefusesMalformedSectionBeforeCapture(string action)
        {
            foreach (var value in new JToken[] { new JObject(), new JArray(), true, 7 })
            {
                var request = new JObject { ["section"] = value };
                if (action == "open_snapshot")
                    request["snapshot_owner"] = SnapshotOwner();
                Assert.AreEqual("invalid_addressables_request", (string)Call(action, request)["code"]);
            }
        }

        [UnityTest, Explicit("Disposable Editor only. Requests an actual managed domain reload.")]
        public System.Collections.IEnumerator CatalogSnapshotInvalidAfterDomainReload()
        {
            Assert.IsTrue(Application.isBatchMode);
            const string evidence = "McpForUnity.Tests.SnapshotReload";
            Assert.IsEmpty(SessionState.GetString(evidence, ""));
            foreach (var owned in new[] { first, second, settings }.Cast<UnityEngine.Object>())
                AssetDatabase.SaveAssetIfDirty(owned);
            string owner = SnapshotOwner();
            var prior = SnapshotHandle(owner, StartSnapshot(owner));
            Assert.IsTrue((bool)SnapshotPage(prior, 0)["success"]);
            var marker = new JObject
            {
                ["handle"] = prior,
                ["domain"] = DomainIdentity,
                ["root"] = root,
                ["root_guid"] = rootGuid,
                ["settings_path"] = settingsPath,
            };
            SessionState.SetString(evidence, marker.ToString(Formatting.None));
            EditorUtility.RequestScriptReload();
            yield return new WaitForDomainReload();
            marker = JObject.Parse(SessionState.GetString(evidence, ""));
            SessionState.EraseString(evidence);
            Assert.AreNotEqual((string)marker["domain"], DomainIdentity);
            // Unity may run SetUp in the new domain before resuming this iterator.
            // Release that distinct fixture before restoring ownership of the original.
            if (root != null && root != (string)marker["root"])
            {
                string replacement = root;
                RemoveFixtureAssets();
                Assert.IsFalse(AssetDatabase.IsValidFolder(replacement));
            }
            root = (string)marker["root"];
            rootGuid = (string)marker["root_guid"];
            settingsPath = (string)marker["settings_path"];
            Assert.AreEqual(rootGuid, AssetDatabase.AssetPathToGUID(root));
            Assert.AreEqual("addressables_snapshot_unavailable", (string)SnapshotPage((JObject)marker["handle"], 0)["code"]);
            owner = (string)marker["handle"]["snapshot_owner"];
            var fresh = SnapshotHandle(owner, StartSnapshot(owner));
            Assert.IsTrue((bool)Call("close_snapshot", fresh)["success"]);
        }

        private static string SnapshotOwner() => Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

        private static JObject SnapshotHandle(string owner, JToken data) =>
            new JObject
            {
                ["snapshot_owner"] = owner,
                ["snapshot_id"] = data["snapshot_id"],
                ["expected_revision"] = data["revision"],
            };

        private JObject StartSnapshot(string owner, string section = "entries", string group = null, int size = 100)
        {
            var request = new JObject
            {
                ["snapshot_owner"] = owner,
                ["section"] = section,
                ["page_size"] = size,
            };
            if (group != null)
                request["group_guid"] = group;
            var response = Call("open_snapshot", request);
            Assert.IsTrue(response.Value<bool>("success"), response.Value<string>("code"));
            return (JObject)response["data"];
        }

        private JObject SnapshotPage(JObject handle, int offset, int limit = 100) =>
            Call("read_snapshot", new JObject(handle) { ["snapshot_offset"] = offset, ["page_size"] = limit });

        [TestCase("entries")]
        [TestCase("profiles")]
        [TestCase("groups")]
        public void CatalogSnapshotMatchesLiveRowsAndReleasesStorage(string section)
        {
            string owner = SnapshotOwner();
            var live = Read(section, 1, 100);
            var data = StartSnapshot(owner, section);
            var handle = SnapshotHandle(owner, data);
            try
            {
                Assert.IsTrue(JToken.DeepEquals(live["items"], data["items"]));
                Assert.AreEqual((string)live["revision"], (string)data["revision"]);
                Assert.IsTrue((bool)data["frozen"]);
                Assert.AreEqual(section, (string)data["section"]);
                Assert.Greater((int)data["retained_bytes"], 0);
                Assert.IsFalse(data.ToString().Contains(owner));
                var copy = data["items"].DeepClone();
                ((JArray)data["items"]).Clear();
                var replay = SnapshotPage(handle, 0);
                Assert.IsTrue(JToken.DeepEquals(copy, replay["data"]["items"]));
                Assert.AreEqual((string)data["captured_at"], (string)replay["data"]["captured_at"]);
                Assert.AreEqual((string)data["expires_at"], (string)replay["data"]["expires_at"]);
            }
            finally
            {
                Assert.IsTrue((bool)Call("close_snapshot", handle)["success"]);
            }
            Assert.AreEqual("addressables_snapshot_unavailable", (string)SnapshotPage(handle, 0)["code"]);
        }

        [Test]
        public void CatalogSnapshotFreezesRowsAndNeverAdmitsStaleEdits()
        {
            string owner = SnapshotOwner();
            string group = (string)Get(first, "m_GUID");
            string address = "2026-12-14T09:00:00Z";
            Invoke(entry, "SetAddress", address, true);
            var live = Read();
            var data = StartSnapshot(owner, group: group, size: 1);
            var handle = SnapshotHandle(owner, data);
            try
            {
                Assert.IsTrue((bool)data["has_more"]);
                Assert.AreEqual(group, (string)data["group_guid"]);
                var edit = new JObject
                {
                    ["entry_guid"] = assetGuid,
                    ["address"] = "owned/changed",
                    ["expected_revision"] = data["revision"],
                };
                Assert.IsTrue((bool)Call("set_address", edit)["success"]);
                Assert.AreEqual("stale_addressables_revision", (string)Call("set_address", edit)["code"]);
                var stale = new JObject { ["snapshot_owner"] = owner, ["expected_revision"] = data["revision"] };
                Assert.AreEqual("stale_addressables_revision", (string)Call("open_snapshot", stale)["code"]);
                Assert.AreEqual("stale_addressables_revision", (string)Call("inspect", new JObject { ["expected_revision"] = data["revision"] })["code"]);
                edit["expected_revision"] = Read()["revision"];
                edit["snapshot_id"] = handle["snapshot_id"];
                Assert.AreEqual("invalid_addressables_request", (string)Call("set_address", edit)["code"]);
                var page = SnapshotPage(handle, (int)data["next_offset"]);
                var all = new JArray(data["items"].Children().Concat(page["data"]["items"].Children()));
                Assert.IsTrue(JToken.DeepEquals(live["items"], all));
                var before = all.Single(r => (string)r["guid"] == assetGuid);
                Assert.AreEqual(JTokenType.String, before["address"].Type);
                Assert.AreEqual(address, (string)before["address"]);
                Assert.IsFalse((bool)page["data"]["has_more"]);
                Assert.AreEqual(JTokenType.Null, page["data"]["next_offset"].Type);
                Assert.AreEqual("owned/changed", (string)Get(entry, "address"));
            }
            finally
            {
                Call("close_snapshot", handle);
            }
        }

        [Test]
        public void CatalogSnapshotRejectsForeignHandlesInvalidOffsetsAndWrongRevisions()
        {
            string owner = SnapshotOwner();
            var data = StartSnapshot(owner, group: (string)Get(second, "m_GUID"));
            var handle = SnapshotHandle(owner, data);
            try
            {
                Assert.AreEqual(0, (int)data["total"]);
                Assert.IsFalse((bool)data["has_more"]);
                var foreign = new JObject(handle) { ["snapshot_owner"] = SnapshotOwner() };
                Assert.AreEqual("addressables_snapshot_unavailable", (string)SnapshotPage(foreign, 0)["code"]);
                Assert.AreEqual("addressables_snapshot_unavailable", (string)Call("close_snapshot", foreign)["code"]);
                var wrong = new JObject(handle) { ["expected_revision"] = "addr1:" + new string('c', 64) };
                Assert.AreEqual("stale_addressables_revision", (string)SnapshotPage(wrong, 0)["code"]);
                Assert.AreEqual("stale_addressables_revision", (string)Call("close_snapshot", wrong)["code"]);
                foreach (var invalid in new JToken[] { -1, 1, 9999999999L, 0.0, false, "0", JValue.CreateNull() })
                {
                    var args = new JObject(handle) { ["snapshot_offset"] = invalid };
                    Assert.AreEqual("invalid_addressables_request", (string)Call("read_snapshot", args)["code"]);
                }
                foreach (string field in new[] { "expected_revision", "snapshot_owner", "snapshot_id" })
                {
                    var args = new JObject(handle);
                    args.Remove(field);
                    Assert.AreEqual("invalid_addressables_request", (string)SnapshotPage(args, 0)["code"]);
                }
                var another = new JObject(handle)
                {
                    ["action"] = "read_snapshot",
                    ["snapshot_offset"] = 0,
                    ["settings_path"] = "Assets/Other.asset",
                };
                var refusal = JObject.FromObject(ManageAddressables.HandleCommand(another));
                Assert.AreEqual("addressables_snapshot_unavailable", (string)refusal["code"]);
                Assert.IsTrue((bool)SnapshotPage(handle, 0)["success"]);
            }
            finally
            {
                Call("close_snapshot", handle);
            }
        }

        [Test]
        public void CatalogSnapshotBytePagesPreserveUnicodeAndBoundedOwnership()
        {
            string owner = SnapshotOwner();
            string group = (string)Get(first, "m_GUID");
            var labels = Enumerable.Range(0, 20).Select(i => new string('한', 100) + i).ToArray();
            foreach (string label in labels)
                Invoke(settings, "AddLabel", label, false);
            for (int i = 0; i < 100; i++)
            {
                var row = Invoke(settings, "CreateOrMoveEntry", i.ToString("x32"), first, false, false);
                Invoke(row, "SetAddress", "dense/🎮/" + i, false);
                foreach (string label in labels)
                    Invoke(row, "SetLabel", label, true, false, false);
            }
            var data = StartSnapshot(owner, group: group);
            var handle = SnapshotHandle(owner, data);
            var two = SnapshotHandle(owner, StartSnapshot(owner, group: group));
            try
            {
                var denied = Call("open_snapshot", new JObject { ["snapshot_owner"] = owner });
                Assert.AreEqual("addressables_snapshot_capacity", (string)denied["code"]);
                var all = new List<string>();
                Assert.Less((int)data["next_offset"], 100);
                while (true)
                {
                    Assert.AreEqual(all.Count, (int)data["snapshot_offset"]);
                    Assert.LessOrEqual(Encoding.UTF8.GetByteCount(data.ToString(Formatting.None)), 262144);
                    foreach (var item in data["items"])
                    {
                        all.Add((string)item["guid"]);
                        if (((string)item["address"]).StartsWith("dense/", StringComparison.Ordinal))
                            CollectionAssert.AreEquivalent(labels, item["labels"].Values<string>());
                    }
                    if (!(bool)data["has_more"])
                        break;
                    int next = (int)data["next_offset"];
                    Assert.AreEqual(all.Count, next);
                    data = (JObject)SnapshotPage(handle, next)["data"];
                }
                var expected = ((System.Collections.IEnumerable)Get(first, "entries")).Cast<object>().Select(e => (string)Get(e, "guid"));
                CollectionAssert.AreEqual(expected.OrderBy(id => id, StringComparer.Ordinal), all);
            }
            finally
            {
                Call("close_snapshot", handle);
                Call("close_snapshot", two);
            }
        }

        [Test, Explicit("Disposable Editor only. Advances the store clock and expires all retained snapshots.")]
        public void CatalogSnapshotExpiryRestoresCapacity()
        {
            var handles = new List<JObject>();
            try
            {
                for (int i = 0; i < 4; i++)
                {
                    string owner = SnapshotOwner();
                    handles.Add(SnapshotHandle(owner, StartSnapshot(owner)));
                }
                Assert.AreEqual("addressables_snapshot_capacity", (string)Call("open_snapshot", new JObject { ["snapshot_owner"] = SnapshotOwner() })["code"]);
                AddressablesSnapshots.Expire(long.MaxValue);
                foreach (var handle in handles)
                    Assert.AreEqual("addressables_snapshot_unavailable", (string)SnapshotPage(handle, 0)["code"]);
                string replacement = SnapshotOwner();
                handles.Add(SnapshotHandle(replacement, StartSnapshot(replacement)));
            }
            finally
            {
                foreach (var handle in handles)
                    Call("close_snapshot", handle);
            }
        }

        private System.Threading.Tasks.Task<object> OpenThroughRegistry(string owner, string group, CancellationToken cancellation = default)
        {
            CommandRegistry.Initialize();
            return CommandRegistry.InvokeCommandAsync(
                "manage_addressables",
                new JObject
                {
                    ["action"] = "open_snapshot",
                    ["settings_path"] = settingsPath,
                    ["snapshot_owner"] = owner,
                    ["group_guid"] = group,
                    ["page_size"] = 100,
                },
                cancellation
            );
        }

        [UnityTest]
        public System.Collections.IEnumerator CatalogSnapshotDetachedRowsMatchInterleavedGroups()
        {
            string owner = SnapshotOwner();
            object[] groups = { first, second, Invoke(settings, "CreateGroup", "OwnedC", false, false, false, null, Array.Empty<Type>()) };
            for (int i = 360; i > 0; i--)
            {
                object row = Invoke(settings, "CreateOrMoveEntry", i.ToString("x32"), groups[i % groups.Length], false, false);
                Invoke(row, "SetAddress", "catalog/🎮/\\\"" + i, false);
            }
            string revision = (string)Read()["revision"];
            foreach (object nativeGroup in groups)
            {
                string group = (string)Get(nativeGroup, "m_GUID");
                var operation = OpenThroughRegistry(owner, group);
                while (!operation.IsCompleted)
                    yield return null;
                var opened = JObject.FromObject(operation.GetAwaiter().GetResult());
                Assert.IsTrue((bool)opened["success"], (string)opened["code"]);
                var page = (JObject)opened["data"];
                var handle = SnapshotHandle(owner, page);
                try
                {
                    for (int i = 1; i <= 2; i++)
                    {
                        var live = Call(
                            "inspect",
                            new JObject
                            {
                                ["group_guid"] = group,
                                ["page_number"] = i,
                                ["page_size"] = 100,
                                ["expected_revision"] = revision,
                            }
                        );
                        Assert.AreEqual(revision, (string)page["revision"]);
                        Assert.IsTrue(JToken.DeepEquals(live["data"]["items"], page["items"]));
                        if (i == 1)
                            page = (JObject)SnapshotPage(handle, (int)page["next_offset"])["data"];
                        else
                            Assert.AreEqual(JTokenType.Null, page["next_offset"].Type);
                    }
                }
                finally
                {
                    Call("close_snapshot", handle);
                }
            }
        }

        [UnityTest]
        public System.Collections.IEnumerator CatalogSnapshotDefersEncodingAndRejectsCancelledOrDeletedCapture()
        {
            string group = (string)Get(first, "m_GUID");
            string owner = SnapshotOwner();
            for (int i = 0; i < 2048; i++)
                Invoke(settings, "CreateOrMoveEntry", i.ToString("x32"), first, false, false);
            var original = Read("entries", 1, 100);
            var request = OpenThroughRegistry(owner, group);
            bool pending = !request.IsCompleted;
            Invoke(Invoke(settings, "FindAssetEntry", 0.ToString("x32")), "SetAddress", "after-capture", false);
            while (!request.IsCompleted)
                yield return null;
            var result = JObject.FromObject(request.GetAwaiter().GetResult());
            Assert.IsTrue((bool)result["success"], result.ToString());
            var handle = SnapshotHandle(owner, result["data"]);
            try
            {
                Assert.IsTrue(pending, "The registered command blocked through encoding.");
                Assert.AreEqual((string)original["revision"], (string)result["data"]["revision"]);
                Assert.IsTrue(JToken.DeepEquals(original["items"], result["data"]["items"]));
                Assert.AreNotEqual((string)original["revision"], (string)Read()["revision"]);
            }
            finally
            {
                Call("close_snapshot", handle);
            }

            using var cancellation = new CancellationTokenSource();
            request = OpenThroughRegistry(owner, group, cancellation.Token);
            cancellation.Cancel();
            while (!request.IsCompleted)
                yield return null;
            Assert.IsTrue(request.IsCanceled);
            var firstHandle = SnapshotHandle(owner, StartSnapshot(owner));
            var secondHandle = SnapshotHandle(owner, StartSnapshot(owner));
            Assert.IsTrue((bool)Call("close_snapshot", firstHandle)["success"]);
            Assert.IsTrue((bool)Call("close_snapshot", secondHandle)["success"]);

            request = OpenThroughRegistry(owner, group);
            Assert.IsTrue(AssetDatabase.DeleteAsset(settingsPath));
            while (!request.IsCompleted)
                yield return null;
            Assert.AreEqual("addressables_snapshot_unavailable", (string)JObject.FromObject(request.GetAwaiter().GetResult())["code"]);
        }

        [UnityTest, Explicit("Disposable Editor only. Imports 9,998 files and traverses 100 live and frozen pages."), Timeout(900000)]
        public System.Collections.IEnumerator MeasureImportedCatalogSnapshot() => MeasureSnapshot(10000, true);

        [UnityTest, Explicit("Disposable Editor only. Exercises every page of a full synthetic catalog."), Timeout(600000)]
        public System.Collections.IEnumerator MeasureFullCatalogSnapshot() => MeasureSnapshot(AddressablesState.ExplicitEntryLimit, false);

        [Test]
        public void CatalogSnapshotRetainsCapturedMembershipAcrossUnsavedChangesAndUndo()
        {
            string owner = SnapshotOwner();
            string group = (string)Get(first, "m_GUID");
            var data = StartSnapshot(owner, group: group);
            var handle = SnapshotHandle(owner, data);
            try
            {
                var moved = Call(
                    "move_entry",
                    new JObject
                    {
                        ["entry_guid"] = assetGuid,
                        ["group_guid"] = (string)Get(second, "m_GUID"),
                        ["expected_revision"] = data["revision"],
                    }
                );
                Assert.IsTrue((bool)moved["success"]);
                Assert.IsTrue(JToken.DeepEquals(data["items"], SnapshotPage(handle, 0)["data"]["items"]));
                Undo.PerformUndo();
                var restored = Invoke(settings, "FindAssetEntry", assetGuid);
                Assert.AreSame(first, Get(restored, "parentGroup"));
                Invoke(restored, "SetLabel", "owned-label", false, false, true);
                Assert.AreNotEqual((string)data["revision"], (string)Read()["revision"]);
                Assert.IsTrue(JToken.DeepEquals(data["items"], SnapshotPage(handle, 0)["data"]["items"]));
                Assert.AreEqual("stale_addressables_revision", (string)Call("inspect", new JObject { ["expected_revision"] = data["revision"] })["code"]);
            }
            finally
            {
                Call("close_snapshot", handle);
            }
        }

        private void VerifySnapshotByteBudget(string owner, string group, JObject firstHandle, int retained)
        {
            const int store = 80 * 1024 * 1024;
            Assert.LessOrEqual(3 * retained, store);
            Assert.Greater(4 * retained, store);
            var otherOwner = SnapshotOwner();
            var handles = new List<JObject>();
            try
            {
                handles.Add(SnapshotHandle(owner, StartSnapshot(owner, group: group)));
                handles.Add(SnapshotHandle(otherOwner, StartSnapshot(otherOwner, group: group)));
                // Three slots used, second owner has one free. Only the byte limit can reject this request.
                var denied = Call("open_snapshot", new JObject { ["snapshot_owner"] = otherOwner, ["group_guid"] = group });
                Assert.AreEqual("addressables_snapshot_capacity", (string)denied["code"]);
                Assert.IsTrue((bool)SnapshotPage(firstHandle, 0)["success"]);
                Assert.IsTrue((bool)Call("close_snapshot", handles[0])["success"]);
                handles.RemoveAt(0);
                handles.Add(SnapshotHandle(otherOwner, StartSnapshot(otherOwner, group: group)));
                Assert.IsTrue((bool)SnapshotPage(firstHandle, 65500)["success"]);
            }
            finally
            {
                foreach (var handle in handles)
                    Call("close_snapshot", handle);
            }
        }

        private System.Collections.IEnumerator MeasureSnapshot(int total, bool imported)
        {
            Assert.IsTrue(Application.isBatchMode);
            string group = (string)Get(first, "m_GUID");
            int existing = ((System.Collections.IEnumerable)Get(first, "entries")).Cast<object>().Count();
            string AssetPath(int i) => root + "/Text_" + i.ToString("D5") + ".txt";
            if (imported)
            {
                for (int i = existing; i < total; i++)
                    File.WriteAllText(AssetPath(i), "Entry " + i);
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            }
            for (int i = existing; i < total; i++)
            {
                string guid = imported ? AssetDatabase.AssetPathToGUID(AssetPath(i)) : i.ToString("x32");
                Assert.AreEqual(32, guid.Length);
                var row = Invoke(settings, "CreateOrMoveEntry", guid, first, false, false);
                Invoke(row, "SetAddress", "Characters/Localization/AdditionalContent/" + new string('x', imported ? 64 : 96) + i, false);
            }
            AssetDatabase.SaveAssetIfDirty((UnityEngine.Object)first);
            AssetDatabase.SaveAssetIfDirty((UnityEngine.Object)settings);
            var expected = ((System.Collections.IEnumerable)Get(first, "entries"))
                .Cast<object>()
                .Select(e => (string)Get(e, "guid"))
                .OrderBy(id => id, StringComparer.Ordinal)
                .ToArray();
            Assert.AreEqual(total, expected.Length);
            string revision = (string)Read("groups")["revision"];
            var liveHashes = new Dictionary<int, string>();
            int pages = (total + 99) / 100;

            string Verify(JObject data, int start)
            {
                Assert.AreEqual(revision, (string)data["revision"]);
                Assert.AreEqual(total, (int)data["total"]);
                Assert.AreEqual(start + 100 < total, (bool)data["has_more"]);
                var rows = (JArray)data["items"];
                Assert.AreEqual(Math.Min(100, total - start), rows.Count);
                for (int j = 0; j < rows.Count; j++)
                    Assert.AreEqual(expected[start + j], (string)rows[j]["guid"]);
                return AddressablesState.Hash(rows.ToString(Formatting.None), "");
            }

            long liveBase = GC.GetTotalMemory(true);
            long liveStart = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long livePeak = liveBase;
            var timer = Stopwatch.StartNew();
            for (int p = 0; p < pages; p++)
            {
                if (!imported && p != 0 && p != pages - 1)
                    continue;
                var live = Call(
                    "inspect",
                    new JObject
                    {
                        ["group_guid"] = group,
                        ["expected_revision"] = revision,
                        ["page_number"] = p + 1,
                        ["page_size"] = 100,
                    }
                );
                Assert.IsTrue((bool)live["success"], (string)live["code"]);
                liveHashes[p] = Verify((JObject)live["data"], p * 100);
                livePeak = Math.Max(livePeak, GC.GetTotalMemory(false));
            }
            long liveMs = timer.ElapsedMilliseconds;
            long liveEnd = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string owner = SnapshotOwner();
            CommandRegistry.Initialize();
            long baseline = GC.GetTotalMemory(true);
            long bulkStart = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            timer.Restart();
            var operation = OpenThroughRegistry(owner, group);
            long dispatchMs = timer.ElapsedMilliseconds;
            long lastTick = dispatchMs,
                maxWaitGapMs = 0;
            int ticks = 0;
            long openSample = GC.GetTotalMemory(false);
            while (!operation.IsCompleted)
            {
                ticks++;
                yield return null;
                long now = timer.ElapsedMilliseconds;
                maxWaitGapMs = Math.Max(maxWaitGapMs, now - lastTick);
                lastTick = now;
                openSample = Math.Max(openSample, GC.GetTotalMemory(false));
            }
            var result = JObject.FromObject(operation.GetAwaiter().GetResult());
            Assert.IsTrue((bool)result["success"], (string)result["code"]);
            var firstPage = (JObject)result["data"];
            long openMs = timer.ElapsedMilliseconds;
            var handle = SnapshotHandle(owner, firstPage);
            long peak = Math.Max(openSample, GC.GetTotalMemory(false));
            int retained = (int)firstPage["retained_bytes"];
            try
            {
                for (int p = 0; p < pages; p++)
                {
                    var data = p == 0 ? firstPage : (JObject)SnapshotPage(handle, p * 100)["data"];
                    Assert.AreEqual(p * 100, (int)data["snapshot_offset"]);
                    Assert.AreEqual(retained, (int)data["retained_bytes"]);
                    string digest = Verify(data, p * 100);
                    if (liveHashes.TryGetValue(p, out string liveDigest))
                        Assert.AreEqual(liveDigest, digest);
                    peak = Math.Max(peak, GC.GetTotalMemory(false));
                }
                long allMs = timer.ElapsedMilliseconds;
                long bulkEnd = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long post = GC.GetTotalMemory(true);
                TestContext.WriteLine(
                    $"SNAPSHOT_OPEN rows={total} dispatchMs={dispatchMs} openMs={openMs} ticks={ticks} maxWaitGapMs={maxWaitGapMs} openSample={openSample} baseline={baseline}"
                );
                TestContext.WriteLine($"SNAPSHOT_WINDOWS rows={total} live={liveStart},{liveEnd} bulk={bulkStart},{bulkEnd}");
                TestContext.WriteLine(
                    $"SNAPSHOT_BENCH rows={total} livePages={liveHashes.Count} liveMs={liveMs} pages={pages} openMs={openMs} snapshotMs={allMs} retained={retained} liveBase={liveBase} liveSample={livePeak} baseline={baseline} sample={peak} postGC={post}"
                );
                if (!imported)
                    VerifySnapshotByteBudget(owner, group, handle, retained);
            }
            finally
            {
                Assert.IsTrue((bool)Call("close_snapshot", handle)["success"]);
            }
            Assert.AreEqual("addressables_snapshot_unavailable", (string)SnapshotPage(handle, 0)["code"]);
            TestContext.WriteLine($"SNAPSHOT_RELEASE rows={total} postGC={GC.GetTotalMemory(true)}");
        }
    }
}
