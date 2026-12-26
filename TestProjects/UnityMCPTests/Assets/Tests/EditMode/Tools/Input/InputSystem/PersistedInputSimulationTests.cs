#if MCP_INPUT_SYSTEM && ENABLE_INPUT_SYSTEM
using System;
using MCPForUnity.Editor.Services.PlayScenarios;
using MCPForUnity.Editor.Tools.Input;
using MCPForUnity.Runtime.PlayScenarios;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.InputSystem;
using InputApi = UnityEngine.InputSystem.InputSystem;

namespace MCPForUnityTests.EditMode.Tools.Input
{
    public sealed class PersistedInputSimulationTests : InputTestFixture
    {
        private sealed class TimedBackend : RuntimeInputSystemSimulationBackend
        {
            public double Now;
            protected override double Clock => Now;
        }

        private sealed class ReplayHost : IPlayScenarioHost, IPlayScenarioInputHost
        {
            private readonly PlayScenarioInputSession input = new PlayScenarioInputSession();

            public PlayScenarioObservation Evaluate(PlayScenarioStep step, bool firstPoll) =>
                step.Action == "input" ? input.Evaluate(step, firstPoll) : new PlayScenarioObservation(true, "ready");

            public void MaintainInput() => input.Maintain();

            public void ReleaseInput() => input.Release();

            public void Release() => input.Release();
        }

        private Func<IScenarioInputSimulationBackend> previousFactory;
        private PlayScenarioInputSession session;
        private RuntimeInputSystemSimulationBackend direct;

        public override void Setup()
        {
            base.Setup();
            InputApi.settings.updateMode = InputSettings.UpdateMode.ProcessEventsInDynamicUpdate;
            previousFactory = PlayScenarioPlayerInput.CreateInputBackend;
            PlayScenarioPlayerInput.CreateInputBackend = () => new RuntimeInputSystemSimulationBackend();
            session = new PlayScenarioInputSession();
            direct = new RuntimeInputSystemSimulationBackend();
        }

        public override void TearDown()
        {
            session.Release();
            direct.ReleaseAll();
            PlayScenarioPlayerInput.CreateInputBackend = previousFactory;
            base.TearDown();
        }

        private static PlayScenarioStep Step(string command) =>
            new PlayScenarioStep
            {
                Action = "input",
                Input = JObject.Parse(command),
                WaitFrames = 1,
            };

        [Test]
        public void WaitingForUpdatesRenewsIdleDevicesButTheNextStallStillExpires()
        {
            var backend = new TimedBackend();
            PlayScenarioPlayerInput.CreateInputBackend = () => backend;
            var step = Step("{'action':'wheel','delta':[0,1]}");
            step.WaitFrames = 4;
            for (int dispatch = 0; dispatch < 4; dispatch++)
            {
                Assert.That(session.Evaluate(step, true).Ready, Is.False);
                for (int update = 1; update <= 4; update++)
                {
                    backend.Now += 10;
                    InputApi.Update();
                    session.Maintain();
                    Assert.That(session.Evaluate(step, false).Ready, Is.EqualTo(update == 4));
                }
            }
            Mouse mouse = Mouse.current;
            backend.Now += InputSimulationRequest.DeviceTimeoutSeconds;
            session.Maintain();
            Assert.That(mouse.added, Is.False);
        }

        [TestCase(100)]
        [TestCase(250)]
        [TestCase(2000)]
        public void ReplayRecordedTouchDragAndChordAcrossMultipleUpdatesPerHostTick(int pollInterval)
        {
            var draft = new PlayScenarioRecordingDraft("replay", "Assets/Menu.unity");
            draft.InputObserved(JObject.Parse("{'action':'touch','position':[2,3]}"), 0);
            draft.InputObserved(JObject.Parse("{'action':'touch','state':'move','position':[3,4]}"), 2);
            draft.InputObserved(JObject.Parse("{'action':'touch','state':'release'}"), 6);
            draft.InputObserved(JObject.Parse("{'action':'mouse','position':[0,1]}"), 7);
            for (int move = 1; move <= 20; move++)
                draft.InputObserved(
                    new JObject
                    {
                        ["action"] = "mouse",
                        ["state"] = "move",
                        ["position"] = new JArray(move, 1),
                    },
                    7 + move
                );
            draft.InputObserved(JObject.Parse("{'action':'mouse','state':'release'}"), 28);
            draft.InputObserved(JObject.Parse("{'action':'key','key':'LeftCtrl'}"), 29);
            draft.InputObserved(JObject.Parse("{'action':'key','key':'C'}"), 30);
            draft.InputObserved(JObject.Parse("{'action':'key','key':'C','state':'release'}"), 31);
            draft.InputObserved(JObject.Parse("{'action':'key','key':'LeftCtrl','state':'release'}"), 32);
            var definition = draft.Definition();
            definition.Draft = false;
            definition.PollIntervalMs = pollInterval;
            var engine = new PlayScenarioEngine(PlayScenarioEngine.Create(definition, new string('a', 32), 1, 60, 0), new ReplayHost());
            try
            {
                engine.EnteredPlayMode();
                engine.Tick(0, true);
                engine.Tick(1, true);
                int moves = 0;
                bool chord = false;
                for (int tick = 1; tick <= 100 && engine.Running; tick++)
                {
                    for (int update = 0; update < 3; update++)
                        InputApi.Update();
                    var step = engine.CurrentStep;
                    if ((string)step?.Input?["action"] == "mouse" && (string)step.Input["state"] == "move")
                    {
                        Assert.That(Mouse.current.leftButton.isPressed, Is.True);
                        Assert.That(Mouse.current.position.ReadValue().x, Is.EqualTo(++moves));
                    }
                    if (Keyboard.current != null && Keyboard.current.cKey.isPressed)
                    {
                        Assert.That(Keyboard.current.leftCtrlKey.isPressed, Is.True);
                        chord = true;
                    }
                    engine.Tick(tick * 50, true);
                }
                Assert.That(engine.State.Status, Is.EqualTo("succeeded"), engine.State.Error);
                Assert.That(moves, Is.EqualTo(20));
                Assert.That(chord, Is.True);
            }
            finally
            {
                engine.Release();
            }
        }

        [Test]
        public void LongObservedInputContinuesWhileUpdatesProgressAndExpiresWhenStalled()
        {
            var backend = new TimedBackend();
            PlayScenarioPlayerInput.CreateInputBackend = () => backend;
            session.Evaluate(Step("{'action':'key','key':'Space','frames':36000}"), true);
            Keyboard keyboard = Keyboard.current;
            for (int update = 1; update <= 100; update++)
            {
                backend.Now = update * 10;
                InputApi.Update();
                session.Maintain();
                Assert.That(backend.LeaseActive, Is.True);
                Assert.That(keyboard.spaceKey.isPressed, Is.True);
            }
            backend.Now += InputSimulationRequest.DeviceTimeoutSeconds;
            session.Maintain();
            Assert.That(keyboard.added, Is.False);
        }

        [Test]
        public void ProgressCannotKeepOwnedDevicesBeyondTheActiveLifetime()
        {
            var backend = new TimedBackend();
            PlayScenarioPlayerInput.CreateInputBackend = () => backend;
            session.Evaluate(Step("{'action':'key','key':'Space','frames':36000}"), true);
            Keyboard keyboard = Keyboard.current;
            for (int update = 1; update < 180; update++)
            {
                backend.Now = update * 20;
                InputApi.Update();
                Assert.That(backend.LeaseActive, Is.True);
            }
            backend.Now = InputSimulationRequest.MaximumActiveSeconds;
            InputApi.Update();
            Assert.That(keyboard.added, Is.False);
        }

        [Test]
        public void ExpiredLeaseRemovesOwnedDeviceWithoutAnotherInputUpdate()
        {
            var backend = new TimedBackend();
            PlayScenarioPlayerInput.CreateInputBackend = () => backend;
            session.Evaluate(Step("{'action':'key','key':'Space','frames':600}"), true);
            Keyboard keyboard = Keyboard.current;
            InputApi.Update();
            Assert.That(keyboard.spaceKey.isPressed, Is.True);
            backend.Now = InputSimulationRequest.DeviceTimeoutSeconds;
            int updates = 0;
            Action countUpdate = () => updates++;
            InputApi.onBeforeUpdate += countUpdate;
            try
            {
                session.Maintain();
            }
            finally
            {
                InputApi.onBeforeUpdate -= countUpdate;
            }
            Assert.That(updates, Is.Zero);
            Assert.That(keyboard.added, Is.False);
            Assert.That(backend.LeaseActive, Is.False);
        }

        [Test]
        public void SavedMousePressMoveReleaseFormsAContinuousDrag()
        {
            var press = Step("{'action':'mouse','position':[10,20],'frames':20}");
            Assert.That(session.Evaluate(press, true).Ready, Is.False);
            Mouse mouse = Mouse.current;
            InputApi.Update();
            Assert.That(session.Evaluate(press, false).Ready, Is.True);
            Assert.That(mouse.leftButton.isPressed, Is.True);
            var move = Step("{'action':'mouse','state':'move','position':[80,90]}");
            Assert.That(session.Evaluate(move, true).Ready, Is.False);
            InputApi.Update();
            Assert.That(session.Evaluate(move, false).Ready, Is.True);
            Assert.That(mouse.leftButton.isPressed, Is.True);
            Assert.That(mouse.position.ReadValue(), Is.EqualTo(new Vector2(80, 90)));
            var release = Step("{'action':'mouse','state':'release'}");
            session.Evaluate(release, true);
            InputApi.Update();
            Assert.That(session.Evaluate(release, false).Ready, Is.True);
            Assert.That(mouse.leftButton.isPressed, Is.False);
            session.Release();
            Assert.That(mouse.added, Is.False);
        }

        [Test]
        public void ScenarioCleanupDoesNotRemoveDirectInputDevices()
        {
            direct.Apply(InputSimulationRequest.Parse(JObject.Parse("{'action':'key','key':'A','frames':10}")));
            Keyboard directKeyboard = Keyboard.current;
            session.Evaluate(Step("{'action':'key','key':'Space','frames':10}"), true);
            Keyboard scenarioKeyboard = Keyboard.current;
            Assert.That(scenarioKeyboard, Is.Not.SameAs(directKeyboard));
            InputApi.Update();
            Assert.That(directKeyboard.aKey.isPressed, Is.True);
            Assert.That(scenarioKeyboard.spaceKey.isPressed, Is.True);
            session.Release();
            Assert.That(scenarioKeyboard.added, Is.False);
            Assert.That(directKeyboard.added, Is.True);
            Assert.That(directKeyboard.aKey.isPressed, Is.True);
            Assert.That(Keyboard.current, Is.SameAs(directKeyboard));
        }

        [Test]
        public void SavedTouchMoveRetainsContactUntilExplicitRelease()
        {
            var press = Step("{'action':'touch','touch_id':2,'position':[10,20],'frames':20}");
            session.Evaluate(press, true);
            Touchscreen screen = Touchscreen.current;
            InputApi.Update();
            var move = Step("{'action':'touch','state':'move','touch_id':2,'position':[30,40]}");
            session.Evaluate(move, true);
            InputApi.Update();
            Assert.That(screen.primaryTouch.press.isPressed, Is.True);
            Assert.That(screen.primaryTouch.position.ReadValue(), Is.EqualTo(new Vector2(30, 40)));
            var release = Step("{'action':'touch','state':'release','touch_id':2}");
            session.Evaluate(release, true);
            InputApi.Update();
            Assert.That(screen.primaryTouch.press.isPressed, Is.False);
        }
    }
}
#endif
