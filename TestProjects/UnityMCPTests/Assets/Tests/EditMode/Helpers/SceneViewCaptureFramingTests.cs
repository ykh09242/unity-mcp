using System;
using System.Threading;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace MCPForUnityTests.Editor.Helpers
{
    public class SceneViewCaptureFramingTests
    {
        [Test]
        public void CoordinateTargetFramesWorldPositionAfterFocusing()
        {
            int focusCount = 0;
            Bounds? framedBounds = null;

            var response = ManageScene.FocusCaptureView(
                new JArray(1, 2, 3),
                CancellationToken.None,
                () => focusCount++,
                bounds =>
                {
                    Assert.That(focusCount, Is.EqualTo(1));
                    Assert.That(framedBounds, Is.Null);
                    framedBounds = bounds;
                }
            );

            Assert.That(response, Is.Null);
            Assert.That(framedBounds, Is.EqualTo(new Bounds(new Vector3(1, 2, 3), Vector3.one)));
        }

        [Test]
        public void NamedTargetStillFramesGameObjectBounds()
        {
            var subject = new GameObject("framing-" + Guid.NewGuid().ToString("N"));
            try
            {
                subject.transform.position = new Vector3(-1, 4, 9);
                var collider = subject.AddComponent<BoxCollider>();
                collider.size = new Vector3(2, 4, 6);
                Bounds? framedBounds = null;

                var response = ManageScene.FocusCaptureView(subject.name, CancellationToken.None, () => { }, bounds => framedBounds = bounds);

                Assert.That(response, Is.Null);
                Assert.That(framedBounds, Is.EqualTo(new Bounds(subject.transform.position, collider.size)));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(subject);
            }
        }

        [TestCase("[1,2]")]
        [TestCase("[1,2,3,4]")]
        [TestCase("[1,null,3]")]
        [TestCase("[1,true,3]")]
        [TestCase("[1,NaN,3]")]
        [TestCase("[1,1e39,3]")]
        public void InvalidCoordinatesDoNotFocusOrFrame(string json)
        {
            var response = ManageScene.FocusCaptureView(
                JArray.Parse(json),
                CancellationToken.None,
                () => Assert.Fail("Invalid coordinates focused the Scene View."),
                _ => Assert.Fail("Invalid coordinates framed the Scene View.")
            );

            Assert.That(response?.Error, Does.Contain("view_target must contain exactly three finite coordinates"));
        }
    }
}
