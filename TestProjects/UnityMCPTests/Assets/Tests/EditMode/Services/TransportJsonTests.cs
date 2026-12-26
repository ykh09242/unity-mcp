using System;
using MCPForUnity.Editor.Models;
using MCPForUnity.Editor.Services.Transport;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace MCPForUnityTests.Editor.Services
{
    [TestFixture]
    public class TransportJsonTests
    {
        [TestCase("2026-10-18T01:02:03Z")]
        [TestCase("2026-10-18T01:02:03.1234567Z")]
        [TestCase("2026-10-18T01:02:03+09:00")]
        [TestCase("2026-10-18T01:02:03-05:30")]
        [TestCase("2026-10-18")]
        [TestCase("/Date(1198908717056)/")]
        public void RawLiteralsStayStringsAcrossCommandEnvelopeAndAsyncResponse(string literal)
        {
            string quoted = JsonConvert.ToString(literal);
            string parameters = "{\"text\":" + quoted + ",\"nested\":{\"items\":[" + quoted + ",{\"text\":" + quoted + "}]}}";
            var command = TransportJson.DeserializeCommand("{\"type\":\"literal_probe\",\"params\":" + parameters + "}");
            Assert.AreEqual("literal_probe", command.type);
            AssertLiteral(command.@params, literal);
            var envelope = TransportJson.ParseObject("{\"type\":\"execute\",\"id\":" + quoted + ",\"name\":\"literal_probe\",\"params\":" + parameters + "}");
            Assert.AreEqual(JTokenType.String, envelope["id"].Type);
            Assert.AreEqual(literal, (string)envelope["id"]);
            AssertLiteral((JObject)envelope["params"], literal);
            var response = TransportCommandResponse.FromJson("{\"status\":\"success\",\"result\":" + parameters + "}");
            AssertLiteral((JObject)((JObject)response.Payload)["result"], literal);
            AssertLiteral((JObject)TransportJson.ParseObject(response.ToJson())["result"], literal);
        }

        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        [TestCase(false, false)]
        public void CompetingBatchListsPreserveAnimationEvidence(bool first, bool second)
        {
            string List(bool animation) => animation ? "[{\"params\":{},\"tool\":\"manage_animation\"}]" : "[{\"tool\":\"probe\"}]";
            string raw = "{\"type\":\"batch_execute\",\"params\":{\"commands\":" + List(first) + ",\"commands\":" + List(second) + "}}";
            foreach (string type in new[] { "batch_execute", "batch_validate", "batch_apply_preview" })
                Assert.Throws<JsonException>(() => TransportJson.DeserializeCommand(raw.Replace("batch_execute", type)));
        }

        [TestCase("manage_gameobject")]
        [TestCase("gameobject_create")]
        [TestCase("gameobject_edit")]
        [TestCase("manage_prefabs")]
        [TestCase("prefab_contents")]
        public void GuardedCommandsRefuseDuplicateFieldsBeforeDispatch(string tool)
        {
            string fields = "{componentsToAdd:[{typeName:'Light',typeName:'Camera'}]}";
            if (tool.Contains("prefab"))
                fields = "{create_child:[{name:'First'}," + fields + "]}";
            void Check(string command, string parameters)
            {
                string raw = "{type:'" + command + "',params:" + parameters + "}";
                string socket = "{type:'execute',name:'" + command + "',params:" + parameters + "}";
                Assert.Throws<JsonException>(() => TransportJson.DeserializeCommand(raw));
                Assert.Throws<JsonException>(() => TransportJson.ParseWebSocketMessage(socket));
                Assert.Throws<JsonException>(() => TransportJson.DeserializeCommand(raw.Replace("params:", "Params:/*comment*/")));
                string Control(string json) => json.Replace("typeName:'Camera'", "properties:{typeName:true,type_name:1}");
                var typed = TransportJson.DeserializeCommand(Control(raw));
                var envelope = TransportJson.ParseWebSocketMessage(Control(socket));
                Assert.IsTrue(JToken.DeepEquals(typed.@params, envelope["params"]));
            }
            Check(tool, fields);
            foreach (string batch in new[] { "batch_execute", "batch_validate", "batch_apply_preview" })
            {
                Check(batch, "{commands:[{tool:'probe'},{params:" + fields + ",tool:/*comment*/'" + tool + "'}]}");
                Check(batch, "{commands:[{tool:'" + tool + "',params:" + fields + "}]}");
            }
        }

        [TestCase("manage_asset", "filterDateAfter")]
        [TestCase("asset_edit", "filter_date_after")]
        [TestCase("asset_edit", "path")]
        [TestCase("manage_asset", "path")]
        [TestCase("manage_texture", "width")]
        [TestCase("manage_simulation_profiles", "profile_revision")]
        [TestCase("manage_ui", "stylesheet")]
        [TestCase("ui_source", "elementName")]
        [TestCase("manage_shader", "path")]
        [TestCase("manage_play_scenario", "name")]
        public void DeleteRefusesRepeatedKeysOnDirectAndBatchedTransports(string tool, string key)
        {
            string first = key == "path" ? "'Assets/Other.asset'" : "'2099-01-01'";
            string second = key == "path" ? "'Assets/Subject.asset'" : "null";
            string prefix = key == "path" ? "{action:'delete'," : "{action:'delete',path:'Assets/Subject.asset',";
            foreach (var pair in new[] { (first, second), (second, first) })
            {
                string request = prefix + key + ":" + pair.Item1 + "," + key + ":" + pair.Item2 + "}";
                foreach (string name in new[] { tool, "batch_execute", "batch_validate", "batch_apply_preview" })
                {
                    string parameters = name == tool ? request : "{commands:[{tool:'probe'},{params:" + request + ",tool:'" + tool + "'}]}";
                    string raw = "{type:'" + name + "',params:" + parameters + "}";
                    string socket = "{type:'execute',name:'" + name + "',params:" + parameters + "}";
                    Assert.Throws<JsonException>(() => TransportJson.DeserializeCommand(raw));
                    Assert.Throws<JsonException>(() => TransportJson.ParseWebSocketMessage(socket));
                    const string valid = "{action:'delete',path:'Assets/Subject.asset'}";
                    var command = TransportJson.DeserializeCommand(raw.Replace(request, valid));
                    var message = TransportJson.ParseWebSocketMessage(socket.Replace(request, valid));
                    Assert.IsTrue(JToken.DeepEquals(command.@params, message["params"]));
                }
            }
        }

        [Test]
        public void MixedBatchPreservesUnrelatedToolDuplicatePolicy()
        {
            const string json = "{type:'batch_execute',params:{commands:[{tool:'probe',params:{label:1,label:2}},{tool:'prefab_contents',params:{}}]}}";
            Assert.AreEqual(2, (int)TransportJson.DeserializeCommand(json).@params["commands"][0]["params"]["label"]);
        }

        private static void AssertLiteral(JObject value, string expected)
        {
            foreach (JToken token in new[] { value["text"], value["nested"]["items"][0], value["nested"]["items"][1]["text"] })
            {
                Assert.AreEqual(JTokenType.String, token.Type);
                Assert.AreEqual(expected, (string)token);
            }
        }

        [Test]
        public void EscapedTextAndMixedScalarKindsRemainUnchanged()
        {
            const string raw =
                "{\"type\":\"literal_probe\",\"params\":{\"text\":\"2026-10-18T01:02:03\\u005A\",\"integer\":9007199254740993,\"float\":1.25,\"yes\":true,\"no\":false,\"nil\":null}}";
            var parameters = TransportJson.DeserializeCommand(raw).@params;
            Assert.AreEqual(JTokenType.String, parameters["text"].Type);
            Assert.AreEqual("2026-10-18T01:02:03Z", (string)parameters["text"]);
            Assert.AreEqual(JTokenType.Integer, parameters["integer"].Type);
            Assert.AreEqual(9007199254740993L, (long)parameters["integer"]);
            Assert.AreEqual(JTokenType.Float, parameters["float"].Type);
            Assert.AreEqual(1.25, (double)parameters["float"]);
            Assert.AreEqual(JTokenType.Boolean, parameters["yes"].Type);
            Assert.AreEqual(true, (bool)parameters["yes"]);
            Assert.AreEqual(false, (bool)parameters["no"]);
            Assert.AreEqual(JTokenType.Null, parameters["nil"].Type);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("{")]
        [TestCase("{} {}")]
        [TestCase("{} trailing")]
        [TestCase("{} /* tail */")]
        [TestCase("[]")]
        [TestCase("null")]
        [TestCase("42")]
        [TestCase("{\"type\":\"probe\",\"params\":null}")]
        [TestCase("{\"type\":\"probe\"}")]
        [TestCase("{\"type\":\"probe\",\"params\":[]}")]
        public void ExistingInvalidRootNullAndCompletionBehaviorIsPreserved(string raw)
        {
            Assert.AreEqual(Outcome(() => JsonConvert.DeserializeObject<Command>(raw)), Outcome(() => TransportJson.DeserializeCommand(raw)));
            Assert.AreEqual(Outcome(() => JObject.Parse(raw)), Outcome(() => TransportJson.ParseObject(raw)));
            Assert.AreEqual(Outcome(() => JToken.Parse(raw)), Outcome(() => TransportJson.ParseToken(raw)));
        }

        private static string Outcome(Func<object> read)
        {
            try
            {
                return "value:" + JsonConvert.SerializeObject(read());
            }
            catch (Exception error)
            {
                return "error:" + error.GetType().FullName;
            }
        }

        [Test]
        public void TypedReadRetainsDefaultConverterButOverridesItsDateReadSetting()
        {
            var original = JsonConvert.DefaultSettings;
            var converter = new CommandConverter();
            try
            {
                JsonConvert.DefaultSettings = () => new JsonSerializerSettings { DateParseHandling = DateParseHandling.DateTime, Converters = { converter } };
                var value = TransportJson.DeserializeCommand("{\"type\":\"probe\",\"params\":{\"text\":\"2026-10-18T01:02:03+09:00\"}}");
                Assert.AreEqual(1, converter.Reads);
                Assert.AreEqual("converted:probe", value.type);
                Assert.AreEqual(JTokenType.String, value.@params["text"].Type);
                Assert.AreEqual("2026-10-18T01:02:03+09:00", (string)value.@params["text"]);
            }
            finally
            {
                JsonConvert.DefaultSettings = original;
            }
        }

        private sealed class CommandConverter : JsonConverter
        {
            internal int Reads;
            public override bool CanWrite => false;

            public override bool CanConvert(Type type) => type == typeof(Command);

            public override object ReadJson(JsonReader reader, Type type, object existing, JsonSerializer serializer)
            {
                Reads++;
                var value = JObject.Load(reader);
                return new Command { type = "converted:" + (string)value["type"], @params = (JObject)value["params"] };
            }

            public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer) => throw new NotSupportedException();
        }
    }
}
