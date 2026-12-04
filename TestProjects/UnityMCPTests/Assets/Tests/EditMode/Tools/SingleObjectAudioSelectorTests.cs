using System;
using System.Collections;
using System.Linq;
using MCPForUnity.Editor.Tools;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace MCPForUnityTests.Editor.Tools
{
    public class SingleObjectAudioSelectorTests
    {
        [UnityTest]
        public IEnumerator PlayByName() => Exercise("play", false);

        [UnityTest]
        public IEnumerator PlayById() => Exercise("play", true);

        [UnityTest]
        public IEnumerator StopByName() => Exercise("stop", false);

        [UnityTest]
        public IEnumerator StopById() => Exercise("stop", true);

        [UnityTearDown]
        public IEnumerator LeavePlayMode()
        {
            if (EditorApplication.isPlaying)
                yield return new ExitPlayMode();
        }

        private static string OwnedName()
        {
            const string name = "McpSingleObjectAudioSelectorFixture";
            return UnityEngine.Resources.FindObjectsOfTypeAll<GameObject>().Any(go => go != null && go.scene.IsValid() && go.name == name)
                ? name + Guid.NewGuid().ToString("N")
                : name;
        }

        private static IEnumerator Exercise(string action, bool exact)
        {
            yield return new EnterPlayMode();
            string name = OwnedName();
            var a = new GameObject(name).AddComponent<AudioSource>();
            var b = new GameObject(name).AddComponent<AudioSource>();
            var firstClip = AudioClip.Create("A", 80000, 1, 8000, false);
            var secondClip = AudioClip.Create("B", 80000, 1, 8000, false);
            bool playing = action == "stop";
            try
            {
                a.clip = firstClip;
                b.clip = secondClip;
                foreach (var source in new[] { a, b })
                {
                    source.mute = true;
                    source.loop = true;
                    if (playing)
                        source.Play();
                }
                yield return null;
                JArray State() => new JArray(a.isPlaying, b.isPlaying, a.clip.GetInstanceIDCompat(), b.clip.GetInstanceIDCompat());
                var before = State();
                var request = new JObject { ["action"] = action, ["target"] = exact ? b.gameObject.GetInstanceIDCompat().ToString() : name };
                var response = JObject.FromObject(ManageAudio.HandleCommand(request));
                yield return null;
                var after = State();
                TestContext.Out.WriteLine(
                    new JObject
                    {
                        ["request"] = request,
                        ["response"] = response,
                        ["before"] = before,
                        ["after"] = after,
                    }.ToString(Formatting.None)
                );
                Assert.AreEqual(playing, (bool)before[0], "First source playback precondition");
                Assert.AreEqual(playing, (bool)before[1], "Second source playback precondition");
                Assert.AreEqual(exact, (bool?)response["success"], response.ToString());
                if (exact)
                    Assert.AreEqual(b.gameObject.GetInstanceIDCompat(), (int)response["data"]["instanceID"]);
                else
                    StringAssert.Contains("ambiguous", response.ToString().ToLowerInvariant());
                Assert.AreEqual(playing, a.isPlaying);
                Assert.AreEqual(exact ? !playing : playing, b.isPlaying);
                Assert.AreSame(firstClip, a.clip);
                Assert.AreSame(secondClip, b.clip);
            }
            finally
            {
                Object.DestroyImmediate(a.gameObject);
                Object.DestroyImmediate(b.gameObject);
                Object.DestroyImmediate(firstClip);
                Object.DestroyImmediate(secondClip);
            }
        }
    }
}
