using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.AssetGen;
using MCPForUnity.Editor.Services.PlayScenarios;
using MCPForUnity.Editor.Tools.Build;
using MCPForUnity.Editor.Windows;
using MCPForUnity.Editor.Windows.Components.Activity;
using MCPForUnity.Editor.Windows.Components.ReferenceGraph;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace MCPForUnityTests.EditMode.Windows
{
    [Parallelizable(ParallelScope.None)]
    public sealed class DiagnosticBundleTests
    {
        private static JObject Sample() =>
            JObject.Parse(
                @"{
          'versions':{'unity':'6000.0.69f1','package':'11.16.0-beta.7'},
          'connection':{'selected_transport':'http','selected_scope':'remote','existing_client_connected':true,'endpoint':'https://sk-synthetic-secret.invalid/?key=sk-synthetic-secret'},
          'capabilities':{'tools':{'known':100000,'enabled':80000,'application':{'stage':'applied','desired_revision':7,'confirmed_revision':7,'message':'sk-synthetic-secret','epoch':'sk-synthetic-secret'}},'resources':{'known':50000,'enabled':40000,'configuration':{'key':'sk-synthetic-secret'}}},
          'graph':{'revision':8,'ready':1000000,'pending':45,'errors':1,'native_current':false,'coverage':'partial_static','worker_error':'sk-synthetic-secret','providers':{'external:sk-synthetic-secret':{'state':'failed','error':'sk-synthetic-secret','root':'C:/sk-synthetic-secret','last_verified_at':1792627200}}},
          'operation':{'owner':'build','job_id':'build-1111111111','state':'failed','active':false,'can_cancel':false,'evidence_available':true,'phase':'sk-synthetic-secret','detail':'sk-synthetic-secret','result':{'key':'sk-synthetic-secret'}},
          'api_key':'sk-synthetic-secret'
        }"
            );

        private static JObject Build(JObject input, int categories) => McpDiagnosticBundle.Build(input, categories, DateTimeOffset.UtcNow);

        [Test]
        public void ConnectionHealthAllowsOnlySafeSummaryFields()
        {
            var input = Sample();
            input["connection"]["last_check"] = JObject.Parse(
                "{'status':'sk-synthetic-secret','age_seconds':-1,'current_session':'sk-synthetic-secret','url':'sk-synthetic-secret','session_id':'sk-synthetic-secret'}"
            );
            var result = Build(input, McpDiagnosticBundle.Connection);
            StringAssert.DoesNotContain("sk-synthetic-secret", result.ToString());
            var check = result["connection"]["last_check"];
            Assert.AreEqual("unknown", check.Value<string>("status"));
            Assert.AreEqual(JTokenType.Null, check["age_seconds"].Type);
            Assert.AreEqual(JTokenType.Null, check["current_session"].Type);
            Assert.AreEqual("existing_client_only", result["connection"].Value<string>("observation"));
        }

        [Test]
        public void SelectedCategoriesExportAllowlistedSummariesWithoutRawSecrets()
        {
            var all = Build(Sample(), 31);
            StringAssert.DoesNotContain("sk-synthetic-secret", all.ToString());
            Assert.AreEqual(100000, all["capabilities"]["tools"].Value<int>("known"));
            Assert.AreEqual(1000000, all["graph"].Value<int>("ready"));
            Assert.AreEqual(1, all["graph"].Value<int>("provider_count"));
            Assert.AreEqual("applied", all["capabilities"]["tools"]["application"].Value<string>("stage"));
            Assert.AreEqual("unavailable", all["capabilities"]["resources"].Value<string>("server_confirmation"));
            Assert.AreEqual("editor_access_enforced_locally", all["capabilities"]["resources"].Value<string>("server_confirmation_reason"));
            Assert.AreEqual("build", all["operation"].Value<string>("owner"));
            Assert.AreEqual("build-1111111111", all["operation"].Value<string>("job_id"));
            var versionOnly = Build(Sample(), 1);
            Assert.IsNotNull(versionOnly["versions"]);
            Assert.IsNull(versionOnly["connection"]);
            Assert.IsNull(versionOnly["graph"]);
            Assert.IsNull(versionOnly["operation"]);
            Assert.IsNull(Build(Sample(), 0)["versions"]);
        }

        private static void AssertActivityExport(OperationActivityRow row)
        {
            var snapshot = new JObject { ["operation"] = McpDiagnosticBundle.OperationSummary(row) };
            var operation = Build(snapshot, McpDiagnosticBundle.Operation)["operation"];
            Assert.AreEqual(row.Owner, operation.Value<string>("owner"));
            Assert.AreEqual(row.Id, operation.Value<string>("job_id"), row.Owner);
            Assert.AreEqual(row.State, operation.Value<string>("state"), row.Owner);
        }

        private static void AssertActivityExport(string owner, string id, string state) =>
            AssertActivityExport(
                new OperationActivityRow
                {
                    Owner = owner,
                    Id = id,
                    State = state,
                }
            );

        [Test]
        public void SelectedOperationRetainsOwnerIdsAndStatesThroughPreview()
        {
            string id = Guid.NewGuid().ToString("N");
            foreach (TestJobStatus state in Enum.GetValues(typeof(TestJobStatus)))
                AssertActivityExport(OperationActivity.TestRow(new TestJob { JobId = id, Status = state }));
            foreach (PackageJobStatus state in Enum.GetValues(typeof(PackageJobStatus)))
            {
                AssertActivityExport(OperationActivity.PackageRow(new PackageJob { JobId = "package-" + id, Status = state }));
                AssertActivityExport(OperationActivity.PackageRow(new PackageJob { JobId = id, Status = state }));
            }
            foreach (string state in new[] { "running", "succeeded", "failed", "cancelled", "interrupted", "timed_out" })
                AssertActivityExport(OperationActivity.ScenarioRow(new PlayScenarioRun { JobId = id, Status = state }, true));

            // These stores only expose global capture. Exercise their row formats without starting or restoring jobs.
            foreach (AssetGenJobState state in Enum.GetValues(typeof(AssetGenJobState)))
                AssertActivityExport("generation", id, state.ToString().ToLowerInvariant());
            AssertActivityExport("generation", id, "unknown");
            foreach (BuildJobState state in Enum.GetValues(typeof(BuildJobState)))
            {
                string value = state.ToString().ToLowerInvariant();
                AssertActivityExport("build", BuildJobStore.CreateJobId(), value);
                AssertActivityExport("build", "build-" + id, value);
                AssertActivityExport("batch", BuildJobStore.CreateBatchId(), value);
                AssertActivityExport("batch", "batch-" + id, value);
            }
            AssertActivityExport("batch", BuildJobStore.CreateBatchId(), "cancelling");
        }

        [TestCase("build", "batch-1234567890")]
        [TestCase("build", "build-1234567890\n")]
        [TestCase("build", "build-123456789A")]
        [TestCase("batch", "batch-12345678901")]
        [TestCase("package", "package-1234567890")]
        [TestCase("test", "11111111-1111-1111-1111-111111111111")]
        [TestCase("generation", "11111111111111111111111111111111-synthetic")]
        public void SelectedOperationRejectsUnrecognizedIdsAndStates(string owner, string id)
        {
            var row = new OperationActivityRow
            {
                Owner = owner,
                Id = id,
                State = "done-synthetic",
            };
            var operation = McpDiagnosticBundle.OperationSummary(row);
            Assert.AreEqual(JTokenType.Null, operation["job_id"].Type);
            Assert.AreEqual("unknown", operation.Value<string>("state"));
            var preview = Build(new JObject { ["operation"] = operation }, McpDiagnosticBundle.Operation);
            Assert.AreEqual(JTokenType.Null, preview["operation"]["job_id"].Type);
            Assert.AreEqual(JTokenType.Null, JObject.Parse(preview.ToString())["operation"]["job_id"].Type);
        }

        [Test]
        public void MalformedAndUnavailableObservationsCannotLeakThroughTypedFields()
        {
            var data = Sample();
            data["versions"]["unity"] = "6000.0.69f1-sk-synthetic-secret";
            data["versions"]["package"] = new JObject { ["key"] = "sk-synthetic-secret" };
            data["connection"]["selected_transport"] = "sk-synthetic-secret";
            data["connection"]["existing_client_connected"] = new JObject { ["key"] = "sk-synthetic-secret" };
            data["graph"]["revision"] = new JObject { ["key"] = "sk-synthetic-secret" };
            data["operation"]["owner"] = "sk-synthetic-secret";
            data["operation"]["state"] = "sk-synthetic-secret";
            data["operation"]["job_id"] = "sk-synthetic-secret";
            var result = Build(data, 31);
            StringAssert.DoesNotContain("sk-synthetic-secret", result.ToString());
            Assert.AreEqual("unknown", result["versions"].Value<string>("unity"));
            Assert.AreEqual("unknown", result["connection"].Value<string>("selected_transport"));
            Assert.AreEqual("unknown", result["operation"].Value<string>("owner"));
            var unavailable = Build(new JObject(), 31);
            Assert.IsFalse(unavailable["graph"].Value<bool>("available"));
            Assert.AreEqual("no_status_for_current_connection", unavailable["graph"].Value<string>("reason"));
            Assert.IsFalse(unavailable["operation"].Value<bool>("available"));
            Assert.AreEqual("no_operation_selected", unavailable["operation"].Value<string>("reason"));
            Assert.AreEqual("catalog_not_loaded", unavailable["capabilities"]["tools"].Value<string>("reason"));
            Assert.AreEqual("catalog_not_loaded", unavailable["capabilities"]["resources"].Value<string>("reason"));
            var missing = Build(new JObject { ["graph_transport"] = "stdio", ["operation_selected"] = true }, 24);
            Assert.AreEqual("graph_panel_requires_http", missing["graph"].Value<string>("reason"));
            Assert.AreEqual("selected_operation_no_longer_listed", missing["operation"].Value<string>("reason"));
            Assert.IsNull(missing["connection"]);
            var emptyGraph = Build(
                new JObject
                {
                    ["graph"] = new JObject { ["revision"] = 0, ["ready"] = 0 },
                },
                8
            );
            Assert.IsTrue(emptyGraph["graph"].Value<bool>("available"));
            Assert.AreEqual(0, emptyGraph["graph"].Value<int>("ready"));
        }

        [Test]
        public void MalformedContainersAndLargeNumbersRemainUnavailable()
        {
            var data = JObject.Parse(
                "{'versions':['sk-synthetic-secret'],'connection':'sk-synthetic-secret','capabilities':1,'graph':{'revision':999999999999999999999999999999999999},'operation':[]}"
            );
            var result = Build(data, 31);
            Assert.AreEqual("unknown", result["versions"].Value<string>("unity"));
            Assert.IsFalse(result["capabilities"]["tools"].Value<bool>("available"));
            Assert.AreEqual(JTokenType.Null, result["graph"]["revision"].Type);
            StringAssert.DoesNotContain("sk-synthetic-secret", result.ToString());
            var valid = Sample();
            valid["graph"]["providers"]["external:sk-synthetic-secret"]["last_verified_at"] = 1792627200.75;
            Assert.AreEqual(1792627200L, Build(valid, 8)["graph"].Value<long>("oldest_verification_unix_seconds"));
            valid["versions"]["unity"] = "6000.0.69f1\n";
            valid["versions"]["package"] = "11.16.0-beta.7\n";
            Assert.AreEqual("unknown", Build(valid, 1)["versions"].Value<string>("unity"));
            Assert.AreEqual("unknown", Build(valid, 1)["versions"].Value<string>("package"));
        }

        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static Type WindowType => typeof(MCPForUnityEditorWindow).Assembly.GetType("MCPForUnity.Editor.Windows.McpDiagnosticWindow");

        private McpCatalogSearchTests.OwnedPanel headlessPanel;

        [TearDown]
        public void DisposeHeadlessPanel()
        {
            headlessPanel?.Dispose();
            headlessPanel = null;
        }

        private EditorWindow Create(Func<int, JObject> source)
        {
            Assert.IsNotNull(WindowType);
            var window = (EditorWindow)ScriptableObject.CreateInstance(WindowType);
            WindowType.GetMethod("Configure", Instance).Invoke(window, new object[] { source });
            // Toggle.value dispatches its ChangeEvent through the panel, including in headless tests.
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null)
                headlessPanel = new McpCatalogSearchTests.OwnedPanel(window.rootVisualElement);
            else
                window.ShowUtility();
            WindowType.GetMethod("CreateGUI", Instance).Invoke(window, null);
            return window;
        }

        private static void Set(EditorWindow window, string name, object value) => WindowType.GetField(name, Instance).SetValue(window, value);

        private static void Click(EditorWindow window, string name)
        {
            var button = window.rootVisualElement.Q<Button>(name);
            Assert.IsNotNull(button, name);
            Assert.IsTrue(button.enabledSelf, name);
            typeof(Clickable).GetMethod("Invoke", Instance).Invoke(button.clickable, new object[] { null });
        }

        [Test]
        public void PreviewIsExplicitAndCopySaveExportExactlyTheReviewedSnapshot()
        {
            int captures = 0,
                selected = 0,
                saves = 0;
            var input = Sample();
            var window = Create(mask =>
            {
                captures++;
                selected = mask;
                return input;
            });
            try
            {
                var root = window.rootVisualElement;
                Assert.Zero(captures);
                Assert.IsFalse(root.Q<Button>("diagnostics-copy").enabledSelf);
                Assert.IsFalse(root.Q<Button>("diagnostics-save").enabledSelf);
                Click(window, "diagnostics-generate");
                Assert.AreEqual(1, captures);
                Assert.AreEqual(31, selected);
                string preview = root.Q<TextField>("diagnostics-preview").value;
                StringAssert.DoesNotContain("sk-synthetic-secret", preview);
                input["graph"]["ready"] = 2000000;
                string copied = null,
                    savedPath = null,
                    savedText = null;
                Set(window, "CopyText", (Action<string>)(text => copied = text));
                Set(
                    window,
                    "SaveText",
                    (Action<string, string>)(
                        (path, text) =>
                        {
                            saves++;
                            savedPath = path;
                            savedText = text;
                        }
                    )
                );
                Click(window, "diagnostics-copy");
                Assert.AreEqual(preview, copied);
                Set(window, "ChooseSavePath", (Func<string>)(() => ""));
                Click(window, "diagnostics-save");
                Assert.Zero(saves);
                Set(window, "ChooseSavePath", (Func<string>)(() => "synthetic-selected-path.json"));
                Click(window, "diagnostics-save");
                Assert.AreEqual(1, saves);
                Assert.AreEqual("synthetic-selected-path.json", savedPath);
                Assert.AreEqual(preview, savedText);
                Assert.AreEqual(1, captures);
                root.Q<Toggle>("diagnostics-category-8").value = false;
                Assert.IsEmpty(root.Q<TextField>("diagnostics-preview").value);
                Assert.IsFalse(root.Q<Button>("diagnostics-copy").enabledSelf);
                Assert.IsFalse(root.Q<Button>("diagnostics-save").enabledSelf);
                Click(window, "diagnostics-generate");
                Assert.AreEqual(23, selected);
                Assert.IsNull(JObject.Parse(root.Q<TextField>("diagnostics-preview").value)["graph"]);
                Assert.AreEqual(2, captures);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(window);
            }
        }

        [Test]
        public void CaptureExportFailuresAndReloadDoNotExposeExceptionPayloads()
        {
            var window = Create(_ => throw new InvalidOperationException("sk-synthetic-secret"));
            try
            {
                Click(window, "diagnostics-generate");
                Assert.IsFalse(window.rootVisualElement.Q<Button>("diagnostics-copy").enabledSelf);
                StringAssert.DoesNotContain("sk-synthetic-secret", window.rootVisualElement.Q<Label>("diagnostics-status").text);
                WindowType.GetMethod("Configure", Instance).Invoke(window, new object[] { (Func<int, JObject>)(_ => Sample()) });
                Click(window, "diagnostics-generate");
                Set(window, "CopyText", (Action<string>)(_ => throw new IOException("sk-synthetic-secret")));
                Click(window, "diagnostics-copy");
                StringAssert.Contains("Could not copy", window.rootVisualElement.Q<Label>("diagnostics-status").text);
                Set(window, "ChooseSavePath", (Func<string>)(() => "synthetic-selected-path.json"));
                Set(window, "SaveText", (Action<string, string>)((_, __) => throw new IOException("sk-synthetic-secret")));
                Click(window, "diagnostics-save");
                StringAssert.Contains("Could not save", window.rootVisualElement.Q<Label>("diagnostics-status").text);
                StringAssert.DoesNotContain("sk-synthetic-secret", window.rootVisualElement.Q<Label>("diagnostics-status").text);
                WindowType.GetMethod("Configure", Instance).Invoke(window, new object[] { (Func<int, JObject>)(_ => null) });
                Click(window, "diagnostics-generate");
                StringAssert.Contains("unavailable", window.rootVisualElement.Q<Label>("diagnostics-status").text);
                WindowType.GetMethod("OnDisable", Instance).Invoke(window, null);
                WindowType.GetMethod("CreateGUI", Instance).Invoke(window, null);
                Assert.IsEmpty(window.rootVisualElement.Q<TextField>("diagnostics-preview").value);
                Assert.IsFalse(window.rootVisualElement.Q<Button>("diagnostics-generate").enabledSelf);
                StringAssert.Contains("Reopen", window.rootVisualElement.Q<Label>("diagnostics-status").text);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(window);
            }
        }

        private sealed class Host : EditorWindow { }

        [Test]
        public void ColdCatalogCountsMatchNormalDiscoveryWithoutPersistingDefaults()
        {
            var prefs = new Dictionary<string, bool> { [MCPForUnity.Editor.Constants.EditorPrefKeys.ToolEnabledPrefix + "manage_scene"] = false };
            bool Read(string key, bool fallback) => prefs.TryGetValue(key, out bool value) ? value : fallback;
            var tools = new ToolDiscoveryService(prefs.ContainsKey, Read, (key, value) => prefs[key] = value);
            var resources = new ResourceDiscoveryService(prefs.ContainsKey, Read, (key, value) => prefs[key] = value);
            var toolCounts = tools.CaptureDiagnosticCounts();
            var resourceCounts = resources.CaptureDiagnosticCounts();
            Assert.AreEqual(1, prefs.Count, "Passive catalog discovery wrote preferences.");
            var discoveredTools = tools.DiscoverAllTools();
            Assert.Greater(discoveredTools.Count, 0);
            Assert.AreEqual(discoveredTools.Count, (int)toolCounts["known"]);
            Assert.AreEqual(discoveredTools.Count(tool => tools.IsToolEnabled(tool.Name)), (int)toolCounts["enabled"]);
            var discoveredResources = resources.DiscoverAllResources();
            Assert.Greater(discoveredResources.Count, 0);
            Assert.AreEqual(discoveredResources.Count, (int)resourceCounts["known"]);
            Assert.AreEqual(discoveredResources.Count, (int)resourceCounts["enabled"]);
            resources.SetResourceEnabled(discoveredResources[0].Name, false);
            Assert.AreEqual(discoveredResources.Count - 1, (int)resources.CaptureDiagnosticCounts()["enabled"]);
        }

        [Test]
        public void DisabledGraphToolOffersLocalRecoveryWithoutChangingTheReviewedPreview()
        {
            var preferences = new Dictionary<string, bool>();
            var tools = new ToolDiscoveryService(
                preferences.ContainsKey,
                (key, fallback) => preferences.TryGetValue(key, out bool value) ? value : fallback,
                (key, value) => preferences[key] = value
            );
            int checks = 0,
                requests = 0;
            var window = Create(_ => new JObject { ["graph_transport"] = "http" });
            try
            {
                Set(window, "GraphIdentity", (Func<string>)(() => "fixture-generation"));
                Set(
                    window,
                    "GraphToolEnabled",
                    (Func<bool?>)(
                        () =>
                        {
                            checks++;
                            return tools.DiagnosticEnablement("manage_reference_graph");
                        }
                    )
                );
                Set(
                    window,
                    "CollectGraph",
                    (Func<string, bool, CancellationToken, Task<bool>>)(
                        (_, observeOnly, __) =>
                        {
                            Assert.IsFalse(observeOnly);
                            requests++;
                            return Task.FromException<bool>(new InvalidOperationException());
                        }
                    )
                );
                Click(window, "diagnostics-generate");
                Assert.AreEqual(1, checks);
                var root = window.rootVisualElement;
                string reviewed = root.Q<TextField>("diagnostics-preview").value;
                Click(window, "diagnostics-refresh_reference_graph_status");
                Assert.AreEqual(2, checks);
                Assert.Zero(requests);
                Assert.IsEmpty(preferences);
                var status = root.Q<Label>("diagnostics-status");
                StringAssert.Contains("Enable Reference Graph (manage_reference_graph) in Tools", status.text);
                Assert.AreEqual(reviewed, root.Q<TextField>("diagnostics-preview").value);
                Assert.IsTrue(root.Q<Button>("diagnostics-copy").enabledSelf);
                preferences[MCPForUnity.Editor.Constants.EditorPrefKeys.ToolEnabledPrefix + "manage_reference_graph"] = true;
                Click(window, "diagnostics-refresh_reference_graph_status");
                Assert.AreEqual(3, checks);
                Assert.AreEqual(1, requests);
                Assert.AreEqual("Could not collect graph status for this connection.", status.text);
                Assert.AreEqual(reviewed, root.Q<TextField>("diagnostics-preview").value);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(window);
            }
        }

        [Test]
        public void EmptyCatalogAndReceiptBelongToOneRegistrationEvenWhenTheSessionIdIsReused()
        {
            var state = new ToolSettingsState();
            object first = new(),
                second = new();
            state.SetConnection(first, "session", true, null);
            string generation = state.Status.RegistrationGeneration;
            Assert.AreEqual("pending", state.Status.Stage);
            Assert.IsNull(state.Status.KnownTools);
            var settings = state.Capture(new JArray(), new JObject());
            Assert.Zero(state.Status.KnownTools.Value);
            Assert.Zero(state.Status.LocallyEnabledTools.Value);
            state.BeginAttempt(first);
            var receipt = new JObject
            {
                ["type"] = "tool_settings_result",
                ["session_id"] = "session",
                ["settings_epoch"] = settings.Epoch,
                ["desired_revision"] = settings.Revision,
                ["status"] = "applied",
                ["catalog_revision"] = 3,
                ["enabled_tool_count"] = 0,
            };
            Assert.IsTrue(state.AcceptReceipt(first, receipt));
            Assert.AreEqual("applied", state.Status.Stage);
            Assert.AreEqual(3, state.Status.ServerCatalogRevision);
            state.Disconnect(first);
            state.SetConnection(second, "session", false, null);
            Assert.AreNotEqual(generation, state.Status.RegistrationGeneration);
            Assert.IsNull(state.Status.ConfirmedRevision);
            Assert.IsNull(state.Status.KnownTools);
            Assert.IsFalse(state.AcceptReceipt(first, receipt));
            state.Capture(new JArray(), new JObject());
            Assert.AreEqual("unconfirmed", state.Status.Stage);
            Assert.AreEqual(0, state.Status.KnownTools);
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public async Task CancelledOrTimedOutGraphReadPreservesOtherObservations(bool timeout, bool automatic)
        {
            var window = Create(_ => new JObject
            {
                ["graph_transport"] = "http",
                ["graph"] = new JObject { ["revision"] = 3 },
            });
            var late = new TaskCompletionSource<bool>();
            CancellationToken request = default;
            try
            {
                Set(window, "GraphIdentity", (Func<string>)(() => "fixture-generation"));
                Set(window, "GraphToolEnabled", (Func<bool?>)(() => automatic ? true : (bool?)null));
                Set(window, "GraphTimeout", TimeSpan.FromMilliseconds(timeout ? 50 : 10000));
                Set(
                    window,
                    "CollectGraph",
                    (Func<string, bool, CancellationToken, Task<bool>>)(
                        (_, observeOnly, token) =>
                        {
                            Assert.AreEqual(automatic, observeOnly);
                            request = token;
                            return late.Task;
                        }
                    )
                );
                Click(window, "diagnostics-generate");
                var root = window.rootVisualElement;
                var preview = root.Q<TextField>("diagnostics-preview");
                string reviewed = preview.value;
                if (automatic)
                {
                    Assert.IsEmpty(reviewed);
                    Assert.IsFalse(root.Q<Button>("diagnostics-copy").enabledSelf);
                    Assert.IsFalse(root.Q<Button>("diagnostics-save").enabledSelf);
                }
                else
                    Click(window, "diagnostics-refresh_reference_graph_status");
                Assert.IsFalse(root.Q<Button>("diagnostics-generate").enabledSelf);
                if (!timeout)
                    Click(window, "diagnostics-cancel-graph");
                var status = root.Q<Label>("diagnostics-status");
                string expected = timeout ? "Graph refresh timed out." : "Graph refresh cancelled.";
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (status.text != expected && DateTime.UtcNow < deadline)
                    await Task.Yield();
                Assert.AreEqual(expected, status.text);
                Assert.IsTrue(request.IsCancellationRequested);
                if (automatic)
                {
                    reviewed = preview.value;
                    var report = JObject.Parse(reviewed);
                    Assert.IsNotNull(report["connection"]);
                    Assert.IsFalse(report["graph"].Value<bool>("available"));
                    Assert.AreEqual("graph_status_unavailable", report["graph"].Value<string>("reason"));
                    Assert.IsNull(report["graph"]["revision"]);
                }
                late.SetResult(true);
                await Task.Yield();
                Assert.AreEqual(reviewed, preview.value);
                Assert.IsTrue(root.Q<Button>("diagnostics-copy").enabledSelf);
                Assert.IsTrue(root.Q<Button>("diagnostics-generate").enabledSelf);
                Assert.IsTrue(root.Q<Button>("diagnostics-refresh_reference_graph_status").enabledSelf);
            }
            finally
            {
                late.TrySetResult(true);
                UnityEngine.Object.DestroyImmediate(window);
            }
        }

        [Test]
        public void UnknownGraphEnablementKeepsManualRecoveryAvailable()
        {
            int requests = 0;
            string transport = "http";
            EditorWindow window = null;
            try
            {
                var graph = new McpDiagnosticGraph(() => "fixture-account");
                window = Create(_ => new JObject { ["graph"] = graph.Capture(), ["graph_transport"] = transport });
                Set(window, "OpenObservation", (Func<string, bool>)(_ => throw new AssertionException("Graph collection opened another panel.")));
                Set(window, "GraphIdentity", graph.Identity);
                Set(
                    window,
                    "CollectGraph",
                    (Func<string, bool, CancellationToken, Task<bool>>)(
                        (owner, observeOnly, _) =>
                        {
                            Assert.IsFalse(observeOnly);
                            requests++;
                            graph.Record(owner, new JObject { ["revision"] = 8, ["ready"] = 0 });
                            return Task.FromResult(true);
                        }
                    )
                );
                var root = window.rootVisualElement;
                const string refreshName = "diagnostics-refresh_reference_graph_status";
                Click(window, "diagnostics-generate");
                Assert.Zero(requests);
                Assert.IsNotNull(root.Q<Button>("diagnostics-select_job_in_activity"));
                Assert.IsNotNull(root.Q<Button>("diagnostics-open_tools_panel"));
                Assert.IsNotNull(root.Q<Button>("diagnostics-open_resources_panel"));

                transport = "stdio";
                Click(window, "diagnostics-generate");
                Assert.IsNull(root.Q<Button>(refreshName));
                transport = "http";
                root.Q<Toggle>("diagnostics-category-8").value = false;
                Click(window, "diagnostics-generate");
                Assert.IsNull(root.Q<Button>(refreshName));
                root.Q<Toggle>("diagnostics-category-8").value = true;
                Click(window, "diagnostics-generate");
                Click(window, refreshName);
                Assert.AreEqual(1, requests);
                Assert.IsTrue(root.Q<Button>(refreshName).enabledSelf);
                var report = JObject.Parse(root.Q<TextField>("diagnostics-preview").value);
                Assert.IsTrue(report["graph"].Value<bool>("available"));
                Assert.AreEqual(0, report["graph"].Value<int>("ready"));
                Assert.Greater(report["graph"].Value<long>("observed_at_unix_seconds"), 0);
                Assert.GreaterOrEqual(report["graph"].Value<int>("age_seconds"), 0);
                Assert.AreEqual(8, report["graph"].Value<int>("revision"));
            }
            finally
            {
                if (window != null)
                    UnityEngine.Object.DestroyImmediate(window);
            }
        }

        [Test]
        public void GenerateReadsCurrentGraphOnEveryEnabledHttpPreview()
        {
            string transport = "http";
            bool connected = false;
            int requests = 0;
            var graph = new McpDiagnosticGraph(() => connected && transport == "http" ? "fixture-generation" : null);
            var window = Create(_ => new JObject { ["graph_transport"] = transport, ["graph"] = graph.Capture() });
            try
            {
                Set(window, "GraphIdentity", graph.Identity);
                Set(window, "GraphToolEnabled", (Func<bool?>)(() => true));
                Set(
                    window,
                    "CollectGraph",
                    (Func<string, bool, CancellationToken, Task<bool>>)(
                        (owner, observeOnly, _) =>
                        {
                            Assert.IsTrue(observeOnly);
                            graph.Record(
                                owner,
                                new JObject
                                {
                                    ["revision"] = ++requests,
                                    ["ready"] = 0,
                                    ["initialized"] = false,
                                    ["watching"] = false,
                                }
                            );
                            return Task.FromResult(true);
                        }
                    )
                );
                var root = window.rootVisualElement;
                var preview = root.Q<TextField>("diagnostics-preview");
                Click(window, "diagnostics-generate");
                Assert.Zero(requests, "Disconnected");
                connected = true;
                transport = "stdio";
                Click(window, "diagnostics-generate");
                Assert.Zero(requests, "Stdio");
                transport = "http";
                root.Q<Toggle>("diagnostics-category-8").value = false;
                Click(window, "diagnostics-generate");
                Assert.IsNull(JObject.Parse(preview.value)["graph"]);
                Assert.Zero(requests, "Graph excluded");
                root.Q<Toggle>("diagnostics-category-8").value = true;
                for (int revision = 1; revision <= 2; revision++)
                {
                    Click(window, "diagnostics-generate");
                    Assert.AreEqual(revision, requests);
                    var observed = JObject.Parse(preview.value)["graph"];
                    Assert.IsTrue(observed.Value<bool>("available"));
                    Assert.AreEqual(revision, observed.Value<int>("revision"));
                    Assert.AreEqual(0, observed.Value<int>("ready"));
                    Assert.AreEqual(false, (bool?)observed["initialized"]);
                    Assert.AreEqual(false, (bool?)observed["watching"]);
                    Assert.Greater(observed.Value<long>("observed_at_unix_seconds"), 0);
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(window);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task ReconnectionCannotPublishAnOldAutomaticGraph(bool generateReplacement)
        {
            string identity = "first";
            int requests = 0;
            var late = new TaskCompletionSource<bool>();
            var graph = new McpDiagnosticGraph(() => identity);
            var window = Create(_ => new JObject { ["graph_transport"] = "http", ["graph"] = graph.Capture() });
            try
            {
                Set(window, "GraphIdentity", graph.Identity);
                Set(window, "GraphToolEnabled", (Func<bool?>)(() => true));
                Set(
                    window,
                    "CollectGraph",
                    (Func<string, bool, CancellationToken, Task<bool>>)(
                        (owner, _, __) =>
                        {
                            if (++requests == 1)
                                return late.Task;
                            graph.Record(owner, new JObject { ["revision"] = 42 });
                            return Task.FromResult(true);
                        }
                    )
                );
                var root = window.rootVisualElement;
                var preview = root.Q<TextField>("diagnostics-preview");
                Click(window, "diagnostics-generate");
                Assert.IsFalse(root.Q<Button>("diagnostics-generate").enabledSelf);
                identity = "second";
                string replacement = null;
                if (generateReplacement)
                {
                    var category = root.Q<Toggle>("diagnostics-category-8");
                    category.value = false;
                    category.value = true;
                    Click(window, "diagnostics-generate");
                    replacement = preview.value;
                    Assert.AreEqual(42, JObject.Parse(replacement)["graph"].Value<int>("revision"));
                }
                late.SetResult(true);
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!root.Q<Button>("diagnostics-generate").enabledSelf && DateTime.UtcNow < deadline)
                    await Task.Yield();
                await Task.Yield();
                if (generateReplacement)
                    Assert.AreEqual(replacement, preview.value);
                else
                    Assert.IsFalse(JObject.Parse(preview.value)["graph"].Value<bool>("available"));
                Assert.AreEqual(generateReplacement ? 2 : 1, requests);
            }
            finally
            {
                late.TrySetResult(true);
                UnityEngine.Object.DestroyImmediate(window);
            }
        }

        [Test]
        public async Task ReferenceDiagnosticsNeverCrossIdentityOrRefreshTheGraph()
        {
            string identity = "fixture-account-a";
            int requests = 0;
            var host = ScriptableObject.CreateInstance<Host>();
            try
            {
                using var section = new McpReferenceGraphSection(
                    host.rootVisualElement,
                    (_, __, ___) =>
                    {
                        requests++;
                        return Task.FromResult(new JObject { ["graph_status"] = Sample()["graph"] });
                    },
                    () => identity
                );
                section.SetVisible(true);
                var capture = typeof(McpReferenceGraphSection).GetMethod("CaptureDiagnostics", Instance);
                Assert.IsNull(capture.Invoke(section, null));
                await section.Run("overview", new JObject());
                int before = requests;
                var summary = (JObject)capture.Invoke(section, null);
                Assert.IsNotNull(summary);
                StringAssert.DoesNotContain("sk-synthetic-secret", summary.ToString());
                identity = "fixture-account-b";
                Assert.IsNull(capture.Invoke(section, null));
                Assert.AreEqual(before, requests);
                section.Dispose();
                Assert.IsNull(capture.Invoke(section, null));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(host);
            }
        }

        [Test]
        public void HiddenActivityReportsTheCurrentStateOfOnlyTheSelectedJob()
        {
            var rows = new List<OperationActivityRow>();
            long revision = 0;
            int reads = 0;
            using var activity = new McpActivitySection(
                new VisualElement(),
                () =>
                {
                    reads++;
                    return new List<OperationActivityRow>(rows);
                },
                () => revision
            );
            Assert.IsFalse(activity.HasDiagnosticSelection);
            Assert.IsNull(activity.CaptureDiagnosticSelection());
            Assert.AreEqual(0, reads);

            string id = Guid.NewGuid().ToString("N");
            rows.Add(
                new OperationActivityRow
                {
                    Owner = "test",
                    Id = id,
                    State = "running",
                    Active = true,
                }
            );
            activity.SetVisible(true);
            typeof(McpActivitySection).GetMethod("Select", Instance).Invoke(activity, new object[] { rows[0] });
            activity.SetVisible(false);
            Assert.AreEqual("running", activity.CaptureDiagnosticSelection().Value<string>("state"));
            Assert.AreEqual(1, reads);

            rows[0] = new OperationActivityRow
            {
                Owner = "test",
                Id = id,
                State = "succeeded",
            };
            revision++;
            Assert.AreEqual("succeeded", activity.CaptureDiagnosticSelection().Value<string>("state"));
            rows[0] = new OperationActivityRow
            {
                Owner = "generation",
                Id = id,
                State = "running",
            };
            revision++;
            Assert.IsTrue(activity.HasDiagnosticSelection);
            Assert.IsNull(activity.CaptureDiagnosticSelection());
        }

        [Test]
        public void ProducerReadsOnlyChosenExistingObservationsWithoutInitializingTransport()
        {
            var owner = ScriptableObject.CreateInstance<MCPForUnityEditorWindow>();
            try
            {
                var field = typeof(MCPServiceLocator).GetField("_transportManager", BindingFlags.Static | BindingFlags.NonPublic);
                var existing = field.GetValue(null);
                var capture = typeof(MCPForUnityEditorWindow).GetMethod("CaptureDiagnosticInput", Instance);
                Assert.IsNull(capture.Invoke(owner, new object[] { 31 }));
                typeof(MCPForUnityEditorWindow).GetField("guiCreated", Instance).SetValue(owner, true);
                Assert.Zero(((JObject)capture.Invoke(owner, new object[] { 0 })).Count);
                var data = (JObject)capture.Invoke(owner, new object[] { 31 });
                Assert.IsNotNull(data["versions"]);
                Assert.AreEqual(JTokenType.Null, data["graph"].Type);
                var report = Build(data, 31);
                foreach (string catalog in new[] { "tools", "resources" })
                {
                    Assert.IsTrue(report["capabilities"][catalog].Value<bool>("available"), catalog);
                    Assert.Greater(report["capabilities"][catalog].Value<int>("known"), 0, catalog);
                }
                Assert.IsFalse(report["operation"].Value<bool>("selected"));
                Assert.AreEqual("no_operation_selected", (string)report["operation"]["reason"]);
                Assert.AreSame(existing, field.GetValue(null));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(owner);
            }
        }

        [UnityTest, Explicit("Actual diagnostic preview in narrow/wide native light/dark themes.")]
        public IEnumerator ActualDiagnosticPreviewLayout()
        {
            Assert.IsTrue(Guid.TryParseExact(Environment.GetEnvironmentVariable("UNITY_MCP_NATIVE_QA_NONCE"), "N", out _));
            Assert.AreNotEqual(UnityEngine.Rendering.GraphicsDeviceType.Null, SystemInfo.graphicsDeviceType, "Run the layout capture with a graphics device.");
            var skin = typeof(EditorGUIUtility).GetProperty("skinIndex", BindingFlags.Static | BindingFlags.NonPublic);
            var original = skin.GetValue(null);
            EditorWindow window = null;
            string directory = Path.GetFullPath(Path.Combine(Application.dataPath, "../Library/McpTestEvidence/diagnostics-" + Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(directory);
            try
            {
                foreach (int theme in new[] { 1, 0 })
                {
                    skin.SetValue(null, theme);
                    UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
                    for (int i = 0; i < 12; i++)
                        yield return null;
                    Assert.AreEqual(theme == 1, EditorGUIUtility.isProSkin);
                    window = Create(_ => Sample());
                    window.titleContent = new GUIContent("Diagnostic bundle");
                    window.minSize = new Vector2(360, 320);
                    foreach (var size in new[] { new Vector2(360, 320), new Vector2(500, 600), new Vector2(900, 700) })
                    {
                        window.position = new Rect(30, 30, size.x, size.y);
                        Click(window, "diagnostics-generate");
                        var body = window.rootVisualElement.Q<ScrollView>("diagnostics-body");
                        body.scrollOffset = Vector2.zero;
                        for (int i = 0; i < 12; i++)
                        {
                            window.Repaint();
                            yield return null;
                        }
                        foreach (string name in new[] { "diagnostics-generate", "diagnostics-copy", "diagnostics-save" })
                        {
                            var button = window.rootVisualElement.Q<Button>(name);
                            Assert.GreaterOrEqual(button.worldBound.height, 28);
                            Assert.LessOrEqual(button.worldBound.xMax, window.rootVisualElement.worldBound.xMax);
                        }
                        Assert.LessOrEqual(body.horizontalScroller.highValue, 1);
                        string path = Path.Combine(directory, "diagnostics-" + size.x + "-" + size.y + "-" + theme + ".png");
                        typeof(OperationActivityTests)
                            .GetMethod("Capture", BindingFlags.Static | BindingFlags.NonPublic)
                            .Invoke(null, new object[] { window, path });
                        TestContext.Out.WriteLine("DIAGNOSTICS_CAPTURE " + path);
                        if (size.x == 360)
                        {
                            body.ScrollTo(window.rootVisualElement.Q<TextField>("diagnostics-preview"));
                            for (int i = 0; i < 12; i++)
                            {
                                window.Repaint();
                                yield return null;
                            }
                            path = Path.Combine(directory, "diagnostics-preview-360-320-" + theme + ".png");
                            typeof(OperationActivityTests)
                                .GetMethod("Capture", BindingFlags.Static | BindingFlags.NonPublic)
                                .Invoke(null, new object[] { window, path });
                            TestContext.Out.WriteLine("DIAGNOSTICS_CAPTURE " + path);
                        }
                    }
                    window.Close();
                    window = null;
                }
            }
            finally
            {
                if (window != null)
                    window.Close();
                skin.SetValue(null, original);
                UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
            }
        }
    }
}
