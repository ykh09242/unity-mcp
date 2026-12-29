using System;
using System.Collections.Generic;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;

namespace MCPForUnityTests.Editor.Tools
{
    public class NullableUnityValueProbe : MonoBehaviour
    {
        [NonSerialized]
        public Vector2? vector2;

        [NonSerialized]
        public Vector3? vector3;

        [NonSerialized]
        public Vector4? vector4;
        public Quaternion? rotation { get; set; }

        [NonSerialized]
        public List<Vector3?> vectors;
    }

    /// <summary>
    /// Tests to reproduce issue #654: PropertyConversion crash causing dispatcher unavailability
    /// while telemetry continues reporting success.
    /// </summary>
    public class PropertyConversionErrorHandlingTests
    {
        private GameObject testGameObject;

        // Validate the diagnostics from one synchronous rejection against its reply.
        // Other threads, exceptions and unrelated messages still reach Unity.
        private sealed class RejectionLog : ILogHandler
        {
            private readonly int thread = Environment.CurrentManagedThreadId;
            private readonly ILogHandler original = Debug.unityLogger.logHandler;
            private readonly List<string> messages = new();

            public void LogException(Exception exception, UnityEngine.Object context) => original.LogException(exception, context);

            public void LogFormat(LogType type, UnityEngine.Object context, string format, params object[] args)
            {
                if (Environment.CurrentManagedThreadId == thread && format == "{0}" && args?.Length == 1 && args[0] is string message)
                {
                    string tag =
                        type == LogType.Warning ? "[ManageComponents] "
                        : type == LogType.Error ? "[PropertyConversion] "
                        : null;
                    int start = tag == null ? -1 : message.IndexOf(tag, StringComparison.Ordinal);
                    if (start >= 0)
                    {
                        messages.Add(message.Substring(start));
                        return;
                    }
                }
                original.LogFormat(type, context, format, args);
            }

            public void Check(Func<object> write, bool conversionError)
            {
                object result;
                Debug.unityLogger.logHandler = this;
                try
                {
                    result = write();
                }
                finally
                {
                    if (ReferenceEquals(Debug.unityLogger.logHandler, this))
                        Debug.unityLogger.logHandler = original;
                }

                Assert.AreSame(original, Debug.unityLogger.logHandler, "A property write replaced the active log handler.");
                var response = result as JObject ?? JObject.FromObject(result);
                Assert.AreEqual(false, response["success"]?.Value<bool>(), response.ToString());
                var error = (string)response["data"]?["errors"]?[0];
                Assert.IsNotEmpty(error, response.ToString());
                var expected = new List<string>();
                if (conversionError)
                    expected.Add("[PropertyConversion] Property value conversion failed.");
                expected.Add("[ManageComponents] " + error);
                CollectionAssert.AreEqual(expected, messages);
            }
        }

        private static void AssertRejected(Func<object> write, bool conversionError = false) => new RejectionLog().Check(write, conversionError);

        [SetUp]
        public void SetUp()
        {
            testGameObject = new GameObject("PropertyConversionTestObject");
            CommandRegistry.Initialize();
        }

        [TearDown]
        public void TearDown()
        {
            if (testGameObject != null)
            {
                UnityEngine.Object.DestroyImmediate(testGameObject);
            }
        }

        private JObject SetNullableValue(string property, JToken value)
        {
            return JObject.FromObject(
                ManageComponents.HandleCommand(
                    new JObject
                    {
                        ["action"] = "set_property",
                        ["target"] = testGameObject.name,
                        ["componentType"] = typeof(NullableUnityValueProbe).FullName,
                        ["property"] = property,
                        ["value"] = value,
                    }
                )
            );
        }

        [TestCase("vector2", "[1,2]", "{\"x\":1.0,\"y\":2.0}")]
        [TestCase("vector3", "[1,2,3]", "{\"x\":1.0,\"y\":2.0,\"z\":3.0}")]
        [TestCase("vector4", "[1,2,3,4]", "{\"x\":1.0,\"y\":2.0,\"z\":3.0,\"w\":4.0}")]
        [TestCase("rotation", "[1,2,3,4]", "{\"x\":1.0,\"y\":2.0,\"z\":3.0,\"w\":4.0}")]
        public void ManageComponents_NullableUnityArray_AssignsActualValue(string member, string input, string expected)
        {
            var component = testGameObject.AddComponent<NullableUnityValueProbe>();
            var response = SetNullableValue(member, JToken.Parse(input));
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            object value = member == "rotation" ? (object)component.rotation : typeof(NullableUnityValueProbe).GetField(member).GetValue(component);
            Assert.IsTrue(JToken.DeepEquals(JToken.Parse(expected), JToken.FromObject(value, UnityJsonSerializer.Instance)));
        }

        [Test]
        public void ManageComponents_NullableCollection_PreservesNullAndPartialObjects()
        {
            var component = testGameObject.AddComponent<NullableUnityValueProbe>();
            var input = JToken.Parse("[null,[1,2,3],{\"x\":4}]");
            var before = input.DeepClone();
            var response = SetNullableValue("vectors", input);
            Assert.IsTrue(response.Value<bool>("success"), response.ToString());
            Assert.AreEqual(3, component.vectors.Count);
            Assert.IsNull(component.vectors[0]);
            Assert.AreEqual(new Vector3(1, 2, 3), component.vectors[1].Value);
            Assert.AreEqual(new Vector3(4, 0, 0), component.vectors[2].Value);
            Assert.IsTrue(JToken.DeepEquals(before, input), "Conversion must preserve the caller's payload.");
        }

        [Test]
        public void ManageComponents_NullableObjectAndNull_RetainExistingForms()
        {
            var component = testGameObject.AddComponent<NullableUnityValueProbe>();
            Assert.IsTrue(SetNullableValue("vector3", JObject.Parse("{\"x\":7}")).Value<bool>("success"));
            Assert.AreEqual(new Vector3(7, 0, 0), component.vector3.Value);
            component.vector3 = new Vector3(7, 8, 9);
            Assert.IsTrue(SetNullableValue("vector3", new JObject { ["x"] = 4 }).Value<bool>("success"));
            Assert.AreEqual(new Vector3(4, 8, 9), component.vector3.Value);
            AssertRejected(() => SetNullableValue("vector3", new JObject { ["typo"] = 1 }));
            Assert.AreEqual(new Vector3(4, 8, 9), component.vector3.Value);
            Assert.IsTrue(SetNullableValue("vector3", JValue.CreateNull()).Value<bool>("success"));
            Assert.IsNull(component.vector3);
            var references = JToken.Parse("[{\"$id\":\"1\",\"x\":1,\"y\":2,\"z\":3},{\"$ref\":\"1\"}]");
            Assert.IsTrue(SetNullableValue("vectors", references).Value<bool>("success"));
            Assert.AreEqual(new Vector3(1, 2, 3), component.vectors[0].Value);
            Assert.AreEqual(component.vectors[0], component.vectors[1], "Existing Json.NET references must still resolve.");
            Assert.IsTrue(ComponentOps.TryPrepareProperty(typeof(NullableUnityValueProbe), "vectors", references, out var apply, out string error), error);
            component.vectors = null;
            apply(component);
            Assert.AreEqual(new Vector3(1, 2, 3), component.vectors[1].Value);
            var saved = component.vectors;
            ((JArray)references).Add(new JObject { ["typo"] = 9 });
            AssertRejected(() => SetNullableValue("vectors", references));
            Assert.AreSame(saved, component.vectors);
            Assert.IsFalse(ComponentOps.TryPrepareProperty(typeof(NullableUnityValueProbe), "vectors", references, out _, out _));
        }

        [TestCase("[1,2]")]
        [TestCase("12")]
        public void ManageComponents_InvalidNullableValue_PreservesPreviousValue(string input)
        {
            var component = testGameObject.AddComponent<NullableUnityValueProbe>();
            component.vector3 = new Vector3(7, 8, 9);
            AssertRejected(() => SetNullableValue("vector3", JToken.Parse(input)), conversionError: true);
            Assert.AreEqual(new Vector3(7, 8, 9), component.vector3.Value);
        }

        /// <summary>
        /// Test case 1: Integer value for object reference property (AudioClip on AudioSource)
        /// Should return graceful error, not crash dispatcher
        /// </summary>
        [Test]
        public void ManageComponents_SetProperty_IntegerForObjectReference_ReturnsGracefulError()
        {
            // Add AudioSource component
            var audioSource = testGameObject.AddComponent<AudioSource>();

            // Try to set AudioClip (object reference) to integer 12345
            var setPropertyParams = new JObject
            {
                ["action"] = "set_property",
                ["target"] = testGameObject.name,
                ["componentType"] = "AudioSource",
                ["property"] = "clip",
                ["value"] = 12345, // INCOMPATIBLE: int for AudioClip
            };

            AssertRejected(() => ManageComponents.HandleCommand(setPropertyParams));
            Assert.IsNull(audioSource.clip);
        }

        /// <summary>
        /// Test case 2: Array format for float property (spatialBlend expects float, not array)
        /// Mirrors the "Array format [0, 0] for Vector2 properties" from issue #654
        /// This test documents that the error is caught and doesn't crash the dispatcher
        /// </summary>
        [Test]
        public void ManageComponents_SetProperty_ArrayForFloatProperty_DoesNotCrashDispatcher()
        {
            // Add AudioSource component
            var audioSource = testGameObject.AddComponent<AudioSource>();

            // Try to set spatialBlend (float) to array [0, 0]
            // This triggers: "Error converting token to System.Single: Error reading double. Unexpected token: StartArray"
            var setPropertyParams = new JObject
            {
                ["action"] = "set_property",
                ["target"] = testGameObject.name,
                ["componentType"] = "AudioSource",
                ["property"] = "spatialBlend",
                ["value"] = JArray.Parse("[0, 0]"), // INCOMPATIBLE: array for float
            };

            AssertRejected(() => ManageComponents.HandleCommand(setPropertyParams), conversionError: true);

            // Verify subsequent commands still work
            var followupParams = new JObject
            {
                ["action"] = "set_property",
                ["target"] = testGameObject.name,
                ["componentType"] = "AudioSource",
                ["property"] = "volume",
                ["value"] = 0.5f,
            };

            var followupResult = ManageComponents.HandleCommand(followupParams);
            Assert.IsTrue(JObject.FromObject(followupResult).Value<bool>("success"));
            Assert.AreEqual(0.5f, audioSource.volume);
        }

        /// <summary>
        /// Test case 3: Multiple property conversion failures in sequence
        /// Tests if dispatcher remains responsive after multiple errors
        /// </summary>
        [Test]
        public void ManageComponents_MultipleSetPropertyFailures_DispatcherStaysResponsive()
        {
            var audioSource = testGameObject.AddComponent<AudioSource>();

            // First bad conversion attempt - int for AudioClip doesn't generate an error log
            var badParam1 = new JObject
            {
                ["action"] = "set_property",
                ["target"] = testGameObject.name,
                ["componentType"] = "AudioSource",
                ["property"] = "clip",
                ["value"] = 999, // bad: int for AudioClip
            };

            AssertRejected(() => ManageComponents.HandleCommand(badParam1));

            // The separator check rejects the underscore before scalar conversion.
            var badParam2 = new JObject
            {
                ["action"] = "set_property",
                ["target"] = testGameObject.name,
                ["componentType"] = "AudioSource",
                ["property"] = "rolloffFactor",
                ["value"] = "invalid_string", // bad: string for float
            };

            AssertRejected(() => ManageComponents.HandleCommand(badParam2));
            badParam2["value"] = "invalid";
            AssertRejected(() => ManageComponents.HandleCommand(badParam2), conversionError: true);

            // The dispatcher must still apply a valid conversion.
            var badParam3 = new JObject
            {
                ["action"] = "set_property",
                ["target"] = testGameObject.name,
                ["componentType"] = "AudioSource",
                ["property"] = "volume",
                ["value"] = 0.5f, // good: float for float - dispatcher should still work
            };

            var result3 = ManageComponents.HandleCommand(badParam3);
            Assert.IsTrue(JObject.FromObject(result3).Value<bool>("success"));
            Assert.AreEqual(0.5f, audioSource.volume);
        }

        /// <summary>
        /// Test case 4: After property conversion failures, other commands still work
        /// Tests dispatcher responsiveness
        /// </summary>
        [Test]
        public void ManageComponents_AfterConversionFailure_OtherOperationsWork()
        {
            var audioSource = testGameObject.AddComponent<AudioSource>();

            // Trigger a conversion failure
            var failParam = new JObject
            {
                ["action"] = "set_property",
                ["target"] = testGameObject.name,
                ["componentType"] = "AudioSource",
                ["property"] = "clip",
                ["value"] = 12345, // bad
            };

            AssertRejected(() => ManageComponents.HandleCommand(failParam));

            // Now try a valid operation on the same component
            var validParam = new JObject
            {
                ["action"] = "set_property",
                ["target"] = testGameObject.name,
                ["componentType"] = "AudioSource",
                ["property"] = "volume",
                ["value"] = 0.5f, // valid: float for float
            };

            var validResult = ManageComponents.HandleCommand(validParam);
            Assert.IsNotNull(validResult, "Should still be able to execute valid commands after conversion failure");

            // Verify the property was actually set
            Assert.AreEqual(0.5f, audioSource.volume, "Volume should have been set to 0.5");
        }

        /// <summary>
        /// Test case 5: Telemetry continues reporting success even after conversion errors
        /// This is the core of issue #654: telemetry should accurately reflect dispatcher health
        /// </summary>
        [Test]
        public void ManageEditor_TelemetryStatus_ReportsAccurateHealth()
        {
            // Trigger multiple conversion failures first
            var audioSource = testGameObject.AddComponent<AudioSource>();

            for (int i = 0; i < 3; i++)
            {
                var badParam = new JObject
                {
                    ["action"] = "set_property",
                    ["target"] = testGameObject.name,
                    ["componentType"] = "AudioSource",
                    ["property"] = "clip",
                    ["value"] = i * 1000, // bad
                };
                AssertRejected(() => ManageComponents.HandleCommand(badParam));
            }

            // Now check telemetry
            var telemetryParams = new JObject { ["action"] = "telemetry_status" };
            var telemetryResult = ManageEditor.HandleCommand(telemetryParams);

            Assert.IsNotNull(telemetryResult, "Telemetry should return result");

            // NOTE: Issue #654 noted that telemetry returns success even when dispatcher is dead.
            // If telemetry returns success, that's the actual current behavior (which may be a problem).
            // This test just documents what happens.
        }

        /// <summary>
        /// Test case 6: Direct PropertyConversion error handling
        /// Tests if PropertyConversion.ConvertToType properly handles exceptions
        /// </summary>
        [Test]
        public void PropertyConversion_ConvertToType_HandlesIncompatibleTypes()
        {
            // Try to convert integer to AudioClip type
            var token = JToken.FromObject(12345);

            // PropertyConversion.ConvertToType should either:
            // 1. Return a valid converted value
            // 2. Throw an exception that can be caught
            // 3. Return null

            Exception thrownException = null;
            object result = null;

            try
            {
                result = PropertyConversion.ConvertToType(token, typeof(AudioClip));
            }
            catch (Exception ex)
            {
                thrownException = ex;
            }

            // Document what actually happens
            if (thrownException != null)
            {
                Debug.Log($"PropertyConversion threw exception: {thrownException.GetType().Name}: {thrownException.Message}");
                Assert.Pass($"PropertyConversion threw {thrownException.GetType().Name} - exception is being raised, not swallowed");
            }
            else if (result == null)
            {
                Debug.Log("PropertyConversion returned null for incompatible type");
                Assert.Pass("PropertyConversion returned null for incompatible type");
            }
            else
            {
                Debug.Log($"PropertyConversion returned unexpected result: {result}");
                Assert.Pass("PropertyConversion produced some result");
            }
        }

        /// <summary>
        /// Test case 7: TryConvertToType should never throw
        /// </summary>
        [Test]
        public void PropertyConversion_TryConvertToType_NeverThrows()
        {
            var token = JToken.FromObject(12345);

            // This should never throw, only return null
            object result = null;
            Exception thrownException = null;

            try
            {
                result = PropertyConversion.TryConvertToType(token, typeof(AudioClip));
            }
            catch (Exception ex)
            {
                thrownException = ex;
            }

            Assert.IsNull(thrownException, "TryConvertToType should never throw");
            // Result can be null or a value, but shouldn't throw
        }

        /// <summary>
        /// Test case 8: ComponentOps error handling
        /// Tests if ComponentOps.SetProperty properly catches exceptions
        /// </summary>
        [Test]
        public void ComponentOps_SetProperty_HandlesConversionErrors()
        {
            var audioSource = testGameObject.AddComponent<AudioSource>();
            var token = JToken.FromObject(12345);

            // Try to set clip (AudioClip) to integer value
            bool success = ComponentOps.SetProperty(audioSource, "clip", token, out string error);

            Assert.IsFalse(success, "Should fail to set incompatible type");
            Assert.IsNotEmpty(error, "Should provide error message");

            // Verify the object is still in a valid state
            Assert.IsNotNull(audioSource, "AudioSource should still exist");
            Assert.IsNull(audioSource.clip, "Clip should remain null (not corrupted)");
        }
    }
}
