using System;
using System.Collections.Generic;
using System.Reflection;
using MCPForUnity.Editor.Windows;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace MCPForUnityTests.EditMode.Windows
{
    [Parallelizable(ParallelScope.None)]
    public sealed class DependencyRecoveryTests
    {
        private const string Id = "com.unity.cinemachine";
        private const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;

        private sealed class Host : EditorWindow { }

        private MCPForUnityEditorWindow controller;
        private Host host;
        private readonly Dictionary<string, string> registered = new();
        private readonly Dictionary<string, string> declared = new();
        private Action<string[], string> completeSearch;
        private int searches;
        private VisualElement Root => host.rootVisualElement;
        private TextField Selection => Root.Q<TextField>(Id + "-version");
        private Button Apply => Root.Q<Button>(Id + "-apply");
        private Label Message => Root.Q<Label>(Id + "-message");

        [SetUp]
        public void SetUp()
        {
            registered.Clear();
            declared.Clear();
            searches = 0;
            controller = ScriptableObject.CreateInstance<MCPForUnityEditorWindow>();
            host = ScriptableObject.CreateInstance<Host>();
            host.ShowUtility();
            Set("readDependencyRegistered", (Func<Dictionary<string, string>>)(() => new Dictionary<string, string>(registered)));
            Set("readDependencyDeclared", (Func<Dictionary<string, string>>)(() => new Dictionary<string, string>(declared)));
            Set(
                "searchDependencyVersions",
                (Action<string, Action<string[], string>>)(
                    (id, done) =>
                    {
                        Assert.AreEqual(Id, id);
                        searches++;
                        completeSearch = done;
                    }
                )
            );
        }

        [TearDown]
        public void TearDown()
        {
            completeSearch?.Invoke(Array.Empty<string>(), "cancelled");
            completeSearch = null;
            if (host != null)
                host.Close();
            if (controller != null)
                UnityEngine.Object.DestroyImmediate(controller);
        }

        [Test]
        public void UnresolvedDeclarationIsNotLabelledInstalled()
        {
            declared[Id] = "2.9.7";
            Build();
            string status = Root.Q<Label>(Id + "-status").text;
            StringAssert.Contains("Declared", status);
            StringAssert.DoesNotContain("Installed", status);
            StringAssert.Contains("not registered", status);
            Assert.IsFalse(Apply.enabledSelf);
        }

        [Test]
        public void InvalidAndUnchangedVersionsCannotBeApplied()
        {
            registered[Id] = declared[Id] = "2.9.7";
            Build();
            Assert.IsFalse(Apply.enabledSelf);
            StringAssert.Contains("already", Message.text);
            Selection.value = Id + "@latest";
            Assert.IsFalse(Apply.enabledSelf);
            StringAssert.Contains("exact", Message.text);
            Selection.value = Id + "@3.0.0";
            Assert.IsTrue(Apply.enabledSelf);
        }

        [Test]
        public void ExplicitRefreshShowsExternalChangesAndKeepsEditedVersion()
        {
            registered[Id] = declared[Id] = "2.9.7";
            Build();
            Selection.value = Id + "@2.9.8";
            registered[Id] = declared[Id] = "3.0.0";
            Click(Root.Q<Button>("dependencies-refresh"));
            Assert.AreEqual(Id + "@2.9.8", Selection.value);
            StringAssert.Contains("3.0.0", Root.Q<Label>(Id + "-status").text);
            Assert.AreEqual(0, searches);
        }

        [Test]
        public void RefreshRetainsManualDraftAndShowsItsExactTarget()
        {
            Build();
            string draft = Id + "@3.1.2";
            Selection.value = draft;
            Click(Root.Q<Button>("dependencies-refresh"));
            Assert.IsTrue(Selection.GetFirstAncestorOfType<Foldout>().value);
            Assert.AreEqual(draft, Selection.value);
            Assert.IsFalse(Message.ClassListContains("hidden"));
            StringAssert.Contains(draft, Message.text);
            Assert.IsTrue(Apply.enabledSelf);
            Assert.AreEqual(0, searches);
        }

        [Test]
        public void DiagnosticsDisclosureKeepsDraftWithoutReloadingPackageState()
        {
            int registeredReads = 0;
            int declaredReads = 0;
            Set(
                "readDependencyRegistered",
                (Func<Dictionary<string, string>>)(
                    () =>
                    {
                        registeredReads++;
                        return new Dictionary<string, string>(registered);
                    }
                )
            );
            Set(
                "readDependencyDeclared",
                (Func<Dictionary<string, string>>)(
                    () =>
                    {
                        declaredReads++;
                        return new Dictionary<string, string>(declared);
                    }
                )
            );
            Build();
            Selection.value = Id + "@3.0.0";
            var originalField = Selection;
            var diagnostics = Root.Q<Foldout>("dependencies-diagnostics");
            Assert.IsFalse(diagnostics.value);
            Assert.IsEmpty(Root.Q<Label>("stdio-server-versions").text);

            diagnostics.value = true;
            Assert.IsNotEmpty(Root.Q<Label>("stdio-server-versions").text);
            diagnostics.value = false;
            diagnostics.value = true;

            Assert.AreSame(originalField, Selection);
            Assert.AreEqual(Id + "@3.0.0", Selection.value);
            Assert.AreEqual(1, registeredReads);
            Assert.AreEqual(1, declaredReads);
            Assert.AreEqual(0, searches);
        }

        [Test]
        public void OperationFeedbackReappearsAfterAnInitiallyEmptyLayout()
        {
            var flags = BindingFlags.Static | BindingFlags.NonPublic;
            var field = typeof(MCPForUnityEditorWindow).GetField("dependencyOperationStatus", flags);
            string previous = (string)field.GetValue(null);
            var update = typeof(MCPForUnityEditorWindow).GetMethod("SetDependencyOperationStatus", flags);
            var windows = (HashSet<MCPForUnityEditorWindow>)typeof(MCPForUnityEditorWindow).GetField("OpenWindows", flags).GetValue(null);
            bool registeredHere = windows.Add(controller);
            try
            {
                update.Invoke(null, new object[] { string.Empty });
                Build();
                var label = Root.Q<Label>("dependencies-operation-status");
                Assert.AreEqual(DisplayStyle.None, label.style.display.value);

                update.Invoke(null, new object[] { "Synthetic package recovery feedback" });
                Assert.AreEqual(DisplayStyle.Flex, label.style.display.value);
                Assert.AreEqual("Synthetic package recovery feedback", label.text);

                update.Invoke(null, new object[] { string.Empty });
                Assert.AreEqual(DisplayStyle.None, label.style.display.value);
                Assert.AreEqual(0, searches);
            }
            finally
            {
                update.Invoke(null, new object[] { previous });
                if (registeredHere)
                    windows.Remove(controller);
            }
        }

        [Test]
        public void CompatibleLookupIsExplicitAndNeverSelectsOrInstallsAutomatically()
        {
            var panel = typeof(MCPForUnityEditorWindow).GetNestedType("ActivePanel", BindingFlags.NonPublic);
            Set("activePanel", Enum.Parse(panel, "Deps"));
            var progress = new Label { name = "dependencies-progress" };
            controller.rootVisualElement.Add(progress);
            Build();
            Assert.AreEqual(0, searches);
            var choices = Root.Q<DropdownField>(Id + "-versions");
            Assert.IsTrue(choices.ClassListContains("hidden"));
            Assert.IsTrue(progress.ClassListContains("hidden"));
            Click(Root.Q<Button>(Id + "-find-versions"));
            Assert.AreEqual(1, searches);
            StringAssert.Contains("Cinemachine", progress.text);
            Assert.IsFalse(progress.ClassListContains("hidden"));
            Assert.IsFalse(Apply.enabledInHierarchy);
            var done = completeSearch;
            completeSearch = null;
            done(new[] { "2.9.7", "latest", "3.0.0", "2.9.7" }, null);
            Assert.IsTrue(progress.ClassListContains("hidden"));
            Assert.AreEqual(Id + "@", Selection.value);
            Assert.IsFalse(Apply.enabledSelf);
            Assert.IsFalse(choices.ClassListContains("hidden"));
            CollectionAssert.DoesNotContain(choices.choices, "latest");
            choices.value = "3.0.0";
            Assert.AreEqual(Id + "@3.0.0", Selection.value);
            Assert.IsTrue(Apply.enabledSelf);
            StringAssert.Contains(Id + "@3.0.0", Message.text);
            Selection.value = Id + "@2.9.7";
            Assert.AreEqual("Choose a version", choices.value);
            StringAssert.Contains(Id + "@2.9.7", Message.text);
            Assert.IsEmpty(registered);
            Assert.IsEmpty(declared);
        }

        [Test]
        public void LookupFailureKeepsManualDraftAndAllowsRetry()
        {
            Build();
            Selection.value = Id + "@3.0.0";
            var find = Root.Q<Button>(Id + "-find-versions");
            Click(find);
            var done = completeSearch;
            completeSearch = null;
            done(null, "synthetic-private-detail");
            Assert.AreEqual(Id + "@3.0.0", Selection.value);
            Assert.IsTrue(find.enabledSelf);
            StringAssert.DoesNotContain("synthetic-private-detail", Root.Q<Label>(Id + "-lookup-status").text);
            Click(find);
            Assert.AreEqual(2, searches);
        }

        [Test]
        public void ExternalSourceChangeBlocksAStaleInstallBeforeAnyUpmRequest()
        {
            Build();
            Selection.value = Id + "@3.0.0";
            declared[Id] = "file:../synthetic-package";
            Click(Apply);
            StringAssert.Contains("changed", Message.text);
            Assert.IsFalse(Apply.enabledSelf);
            Assert.AreEqual(Id + "@3.0.0", Selection.value);
        }

        [Test]
        public void LookupRequestFailureCompletesOnceAndReleasesTheActionGate()
        {
            var flags = BindingFlags.Static | BindingFlags.NonPublic;
            int completions = 0;
            var routine = (System.Collections.IEnumerator)
                typeof(MCPForUnityEditorWindow)
                    .GetMethod("PollCompatibleVersions", flags)
                    .Invoke(
                        null,
                        new object[]
                        {
                            null,
                            Id,
                            (Action<string[], string>)(
                                (versions, error) =>
                                {
                                    completions++;
                                    Assert.IsNotNull(error);
                                }
                            ),
                        }
                    );
            Assert.IsFalse(routine.MoveNext());
            Assert.AreEqual(1, completions);
        }

        private void Set(string fieldName, object value)
        {
            var field = typeof(MCPForUnityEditorWindow).GetField(fieldName, Instance);
            Assert.IsNotNull(field, fieldName);
            field.SetValue(controller, value);
        }

        private void Build() => typeof(MCPForUnityEditorWindow).GetMethod("BuildDependenciesSection", Instance).Invoke(controller, new object[] { Root });

        private static void Click(Button button)
        {
            Assert.IsNotNull(button);
            using var evt = NavigationSubmitEvent.GetPooled();
            evt.target = button;
            button.SendEvent(evt);
        }
    }
}
