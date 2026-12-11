using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace MCPForUnityTests.Editor.Tools
{
    public partial class AddressablesAuthoringTests
    {
        private JObject RegistrationIntent(string path) =>
            new JObject
            {
                ["asset_path"] = path,
                ["entry_guid"] = AssetDatabase.AssetPathToGUID(path),
                ["group_guid"] = (string)Get(second, "Guid"),
            };

        [TestCase(null)]
        [TestCase("ui/logo")]
        public void RegisterExistingAssetPreservesReferencesAndReplaysWithoutMutation(string customAddress)
        {
            string path = root + "/Logo.asset";
            var texture = new Texture2D(2, 2);
            AssetDatabase.CreateAsset(texture, path);
            var args = RegistrationIntent(path);
            if (customAddress != null)
                args["address"] = customAddress;
            string guid = (string)args["entry_guid"];
            var reference = AssetDatabase.LoadAssetAtPath<AddressablesReferenceFixture>(root + "/Reference.asset");
            reference.Reference = Activator.CreateInstance(reference.Reference.GetType(), new object[] { guid });
            EditorUtility.SetDirty(reference);
            AssetDatabase.SaveAssetIfDirty(reference);
            var original = File.ReadAllBytes(path);
            var meta = File.ReadAllBytes(path + ".meta");
            var referenceBytes = File.ReadAllBytes(AssetDatabase.GetAssetPath(reference));
            var preview = Call("preview_registration", args);
            Assert.IsTrue(preview.Value<bool>("success"), preview.ToString());
            Assert.IsFalse((bool)preview["data"]["registered"]);
            Assert.IsNull(Invoke(settings, "FindAssetEntry", guid));
            args["include_preflight"] = true;
            args["expected_revision"] = preview["data"]["revision"];
            var result = Call("register_existing", args);
            Assert.IsTrue(result.Value<bool>("success"), result.ToString());
            Assert.IsTrue((bool)result["data"]["changed"]);
            Assert.AreEqual(guid, (string)result.SelectToken("data.verification.observed_values.entry.guid"));
            object nativeEntry = Invoke(settings, "FindAssetEntry", guid);
            Assert.AreEqual(customAddress ?? path, Get(nativeEntry, "address"));
            Assert.AreSame(second, Get(nativeEntry, "parentGroup"));
            Assert.AreEqual(guid, Get(reference.Reference, "AssetGUID"));
            SameAsset(texture, AssetDatabase.LoadMainAssetAtPath(path));
            CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
            CollectionAssert.AreEqual(meta, File.ReadAllBytes(path + ".meta"));
            CollectionAssert.AreEqual(referenceBytes, File.ReadAllBytes(AssetDatabase.GetAssetPath(reference)));
            int undo = Undo.GetCurrentGroup();
            var replay = Call("register_existing", args);
            Assert.IsTrue(replay.Value<bool>("success"), replay.ToString());
            Assert.IsFalse((bool)replay["data"]["changed"]);
            Assert.AreEqual(undo, Undo.GetCurrentGroup());
            Undo.PerformUndo();
            Assert.IsNull(Invoke(settings, "FindAssetEntry", guid));
            SameAsset(texture, AssetDatabase.LoadMainAssetAtPath(path));
        }

        [Test]
        public void RegistrationRefusesImplicitMembershipIdentityAndAddressConflicts()
        {
            string folderGuid = AssetDatabase.CreateFolder(root, "Art");
            string path = root + "/Art/Logo.asset";
            AssetDatabase.CreateAsset(new Texture2D(2, 2), path);
            var intent = RegistrationIntent(path);
            var preview = Call("preview_registration", intent);
            Assert.IsTrue(preview.Value<bool>("success"), preview.ToString());
            intent["expected_revision"] = preview["data"]["revision"];
            var folder = Invoke(settings, "CreateOrMoveEntry", folderGuid, first, false, false);
            Invoke(folder, "SetAddress", "art", false);
            Assert.AreEqual("stale_addressables_revision", Call("register_existing", intent).Value<string>("code"));
            intent.Remove("expected_revision");
            Assert.AreEqual("addressables_implicit_entry", Call("preview_registration", intent).Value<string>("code"));
            var mismatch = (JObject)intent.DeepClone();
            mismatch["entry_guid"] = assetGuid;
            Assert.AreEqual("addressables_asset_identity_mismatch", Call("preview_registration", mismatch).Value<string>("code"));
            var free = root + "/Free.asset";
            AssetDatabase.CreateAsset(new Texture2D(2, 2), free);
            intent = RegistrationIntent(free);
            intent["address"] = "art/Logo.asset";
            Assert.AreEqual("duplicate_address", Call("preview_registration", intent).Value<string>("code"));
            intent["address"] = "owned/first";
            Assert.AreEqual("duplicate_address", Call("preview_registration", intent).Value<string>("code"));
            Assert.IsFalse(Read()["items"].Any(e => (string)e["guid"] == (string)intent["entry_guid"]));
        }
    }
}
