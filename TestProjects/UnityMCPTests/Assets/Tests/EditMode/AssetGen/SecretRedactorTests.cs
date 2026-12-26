using MCPForUnity.Editor.Security;
using NUnit.Framework;

namespace MCPForUnityTests.Editor.AssetGen
{
    public class SecretRedactorTests
    {
        [Test]
        public void Scrub_RedactsBearerToken()
        {
            string s = SecretRedactor.Scrub("Authorization: Bearer tsk_abc123XYZ");
            StringAssert.DoesNotContain("tsk_abc123XYZ", s);
            StringAssert.Contains("REDACTED", s);
        }

        [Test]
        public void Scrub_RedactsKeyAndTokenSchemes()
        {
            StringAssert.DoesNotContain("falkey123456", SecretRedactor.Scrub("Authorization: Key falkey123456"));
            StringAssert.DoesNotContain("sktoken987654", SecretRedactor.Scrub("Authorization: Token sktoken987654"));
        }

        [Test]
        public void Scrub_WithExplicitSecret_RedactsThatValue()
        {
            string s = SecretRedactor.Scrub("error: key sk-supersecret rejected", "sk-supersecret");
            StringAssert.DoesNotContain("sk-supersecret", s);
        }

        [TestCase("Asset JSON exceeds the token budget. Simplify metadata or adjust the Editor's model JSON token budget.")]
        [TestCase("The provider key needed to reconnect is unavailable.")]
        [TestCase("Invalid API key provided.")]
        [TestCase("No API key configured for 'test'.")]
        [TestCase("textures/Key texture.png")]
        public void Scrub_LeavesNormalTextAlone(string message)
        {
            Assert.AreEqual(message, SecretRedactor.Scrub(message));
            Assert.AreEqual(message, SecretRedactor.Scrub(message, "synthetic-value"));
        }

        [TestCase("Authorization: Bearer budget")]
        [TestCase("Authorization: Key budget")]
        [TestCase("Authorization: Token budget")]
        [TestCase(@"{""authorization"": ""Token budget""}")]
        [TestCase("Proxy-Authorization = key budget")]
        [TestCase("Bearer budget")]
        [TestCase("Key budget_456")]
        [TestCase("Token budget123")]
        public void Scrub_MasksHeadersAndCredentialShapedValues(string message)
        {
            StringAssert.DoesNotContain("budget", SecretRedactor.Scrub(message));
        }

        [TestCase("budget")]
        [TestCase("abc")]
        public void Scrub_AlwaysMasksKnownValues(string value)
        {
            StringAssert.DoesNotContain(value, SecretRedactor.Scrub("Response contained " + value, value));
        }

        [Test]
        public void LaunchLogKeepsBroadMaskingEvenForOrdinaryWords()
        {
            var text = SecretRedactor.ScrubLaunchLog("Key budget Token provided Bearer needed synthetic-value", "synthetic-value");
            Assert.AreEqual("Key ***REDACTED*** Token ***REDACTED*** Bearer ***REDACTED*** ***REDACTED***", text);
        }
    }
}
