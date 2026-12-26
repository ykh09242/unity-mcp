using System;
using System.IO;
using MCPForUnity.Editor.Services.ScriptQuality;
using MCPForUnity.Editor.Tools;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace MCPForUnityTests.Editor.Tools
{
    public class VerificationProfileStoreTests
    {
        private string root;

        [SetUp]
        public void SetUp()
        {
            root = Path.Combine(Path.GetTempPath(), "MCPVerification_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(root, true);
        }

        [Test]
        public void OversizedProfileReturnsARefusalWithoutRewritingTheFile()
        {
            string settings = Directory.CreateDirectory(Path.Combine(root, "ProjectSettings")).FullName;
            string path = Path.Combine(settings, "MCPVerificationProfiles.json");
            byte[] oversized = new byte[256 * 1024 + 1];
            File.WriteAllBytes(path, oversized);
            JObject response = JObject.FromObject(ManageVerification.Handle(new JObject { ["action"] = "profiles" }, root));
            Assert.IsFalse((bool)response["success"]);
            Assert.AreEqual("analysis_file_bytes_limit", (string)response["data"]["reason"]);
            CollectionAssert.AreEqual(oversized, File.ReadAllBytes(path));
        }

        [TestCase("2026-12-23T10:00:00Z")]
        [TestCase("2026-12-23T10:00:00.1234567+05:30")]
        [TestCase("/Date(1198908717056)/")]
        public void SavedSelectorTextIsNotReinterpretedAsDate(string literal)
        {
            var profile = new JObject { ["test_mode"] = "EditMode", ["category_names"] = new JArray(literal, "ordinary") };
            var written = VerificationProfileStore.Write(root, "local", profile, "missing");
            VerificationProfileStore.Write(root, "other", new JObject(), (string)written["byte_hash"]);
            var reloaded = VerificationProfileStore.Read(root);
            Assert.IsTrue(JToken.DeepEquals(profile, reloaded["document"]["profiles"]["local"]));
        }

        [Test]
        public void ReadingAbsentProfilesNeverCreatesProjectSettings()
        {
            var result = VerificationProfileStore.Read(root);
            Assert.That((string)result["byte_hash"], Is.EqualTo("missing"));
            Assert.That(Directory.GetFileSystemEntries(root), Is.Empty);
        }

        [Test]
        public void ExplicitProfileWritesRequireCurrentHashAndPreserveConflictingBytes()
        {
            var created = VerificationProfileStore.Write(root, "local", new JObject(), "missing");
            string path = Path.Combine(root, "ProjectSettings", "MCPVerificationProfiles.json");
            byte[] original = File.ReadAllBytes(path);
            Assert.Throws<InvalidOperationException>(() => VerificationProfileStore.Write(root, "local", new JObject(), "missing"));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));
            var updated = VerificationProfileStore.Write(root, "local", new JObject { ["refresh_policy"] = "never" }, (string)created["byte_hash"]);
            Assert.That((string)updated["byte_hash"], Is.Not.EqualTo((string)created["byte_hash"]));
            Assert.Throws<InvalidOperationException>(() =>
                VerificationProfileStore.Write(root, "other", new JObject(), (string)updated["byte_hash"], () => File.AppendAllText(path, "\n "))
            );
            Assert.That(File.ReadAllText(path), Does.EndWith("\n "));
            Assert.That(Directory.GetFiles(Path.GetDirectoryName(path), "*.tmp"), Is.Empty);
        }

        [Test]
        public void SavedProfileRetainsSourceFormat([Values("\n", "\r\n")] string newline, [Values] bool trailing, [Values] bool bom)
        {
            VerificationProfileStore.Write(root, "local", new JObject(), "missing");
            string path = Path.Combine(root, "ProjectSettings", "MCPVerificationProfiles.json");
            string original = File.ReadAllText(path);
            Assert.That(original, Does.Not.Contain("\r").And.EndWith("\n"));
            File.WriteAllText(path, original.TrimEnd('\n').Replace("\n", newline) + (trailing ? newline : ""), new System.Text.UTF8Encoding(bom));
            byte[] expected = File.ReadAllBytes(path);
            string hash = (string)VerificationProfileStore.Read(root)["byte_hash"];
            Assert.AreEqual(hash, (string)VerificationProfileStore.Write(root, "local", new JObject(), hash)["byte_hash"]);
            CollectionAssert.AreEqual(expected, File.ReadAllBytes(path));
        }

        [TestCase("format", "true")]
        [TestCase("command", "\"cmd.exe\"")]
        [TestCase("test_mode", "\"Everything\"")]
        [TestCase("deadlines", "{\"tests\":0}")]
        [TestCase("deadlines", "{\"tests\":601}")]
        [TestCase("scene_save_policy", "\"discard\"")]
        [TestCase("scene_save_policy", "\"preserve\"")]
        public void NativeBoundaryRejectsUnknownStagesAndInvalidProfiles(string field, string value)
        {
            Assert.Throws<ArgumentException>(() => VerificationProfileStore.Write(root, "bad", new JObject { [field] = JToken.Parse(value) }, "missing"));
            Assert.That(Directory.GetFileSystemEntries(root), Is.Empty);
        }

        [TestCase("save")]
        [TestCase("preserve")]
        public void ExplicitScenePolicyRoundTripsAlongsideLegacyTestProfile(string policy)
        {
            var legacy = VerificationProfileStore.Write(root, "legacy", new JObject { ["test_mode"] = "EditMode" }, "missing");
            VerificationProfileStore.Write(
                root,
                "local",
                new JObject { ["test_mode"] = "PlayMode", ["scene_save_policy"] = policy },
                (string)legacy["byte_hash"]
            );
            var stored = VerificationProfileStore.Read(root)["document"]["profiles"];
            Assert.AreEqual(policy, (string)stored["local"]["scene_save_policy"]);
            Assert.IsNull(stored["legacy"]["scene_save_policy"]);
        }
    }
}
