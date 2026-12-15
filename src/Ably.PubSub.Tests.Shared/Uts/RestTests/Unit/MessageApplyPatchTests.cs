// Message.applyPatch Tests (TM9, TM9a, TM9b, TM9c, TM9d, TM9d1–TM9d4, TM9e, TM9f, TM9f1–TM9f5, TM9g, TM9g1–TM9g4)
// Derived from uts/rest/unit/types/message_apply_patch.md
// at ably/specification@4c7a9554f95efb90168a3ae6f825efcac66d8177
// Tier: unit
// Disclosures: the spec's json_parse is Newtonsoft's JToken.Parse; JSON values are compared with JToken.DeepEquals after writing integral floats as integers, so 1 and 1.0 are the same value (TM9f5a)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Ably.PubSub.Realtime;
using Ably.PubSub.Tests.Uts.Infra;
using Ably.PubSub.Tests.Uts.Infra.Unit;
using Ably.PubSub.Types;
using FluentAssertions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;

namespace Ably.PubSub.Tests.Uts.RestTests.Unit
{
    [Trait("uts", "unit")]
    public class MessageApplyPatchTests : UtsUnitTestBase
    {
        public MessageApplyPatchTests(ITestOutputHelper output)
            : base(output)
        {
        }

        // FUNCTION decode(values): RETURN AWAIT Message.fromEncoded({ "serial": "s1", "timestamp": 1, ...values })
        private static Message Decode(JObject values)
        {
            var wire = new JObject { ["serial"] = "s1", ["timestamp"] = 1 };
            foreach (var property in values.Properties())
            {
                wire[property.Name] = property.Value.DeepClone();
            }

            return Message.FromEncoded(wire.ToString(Formatting.None));
        }

        private static Message Decode(string valuesJson)
        {
            return Decode(JObject.Parse(valuesJson));
        }

        // FUNCTION decode_patch(patches, values = {})
        private static Message DecodePatch(JObject patches, JObject values = null)
        {
            var wire = new JObject
            {
                ["action"] = 6, // MESSAGE_PATCH
                ["version"] = new JObject { ["serial"] = "v2", ["timestamp"] = 2 },
                ["patches"] = patches,
            };
            foreach (var property in (values ?? new JObject()).Properties())
            {
                wire[property.Name] = property.Value.DeepClone();
            }

            return Decode(wire);
        }

        private static Message DecodePatch(string patchesJson, string valuesJson = null)
        {
            return DecodePatch(JObject.Parse(patchesJson), valuesJson == null ? null : JObject.Parse(valuesJson));
        }

        private static void AssertJson(object actual, string expectedJson)
        {
            AssertJson(actual, JToken.Parse(expectedJson));
        }

        private static void AssertJson(object actual, JToken expected)
        {
            JsonValuesEqual(actual as JToken, expected).Should().BeTrue("expected {0} but was {1}", expected.ToString(Formatting.None), (actual as JToken)?.ToString(Formatting.None) ?? actual?.ToString() ?? "null");
        }

        // The spec compares JSON values, not text: a number is the same value whatever form it is written in (1 and 1.0), TM9f5a
        private static bool JsonValuesEqual(JToken actual, JToken expected)
        {
            return JToken.DeepEquals(NormalizeNumbers(actual), NormalizeNumbers(expected));
        }

        private static JToken NormalizeNumbers(JToken token)
        {
            if (token == null)
            {
                return null;
            }

            var copy = token.DeepClone();
            var values = copy is JContainer container ? container.DescendantsAndSelf().OfType<JValue>().ToList() : new List<JValue> { (JValue)copy };
            foreach (var value in values.Where(v => v.Type == JTokenType.Float))
            {
                var number = Convert.ToDouble(value.Value, System.Globalization.CultureInfo.InvariantCulture);
                if (number == Math.Floor(number) && Math.Abs(number) < 9e15)
                {
                    value.Value = (long)number;
                }
            }

            return copy;
        }

        // json_parse: the result's JSON text, parsed with the SDK's JSON parser
        private static JToken JsonParse(object text)
        {
            text.Should().BeOfType<string>();
            return JToken.Parse((string)text);
        }

        private static ErrorInfo ApplyPatchFails(Message message, Message patch)
        {
            Action apply = () => Message.ApplyPatch(message, patch);
            return apply.Should().Throw<AblyException>().Which.ErrorInfo;
        }

        // UTS: rest/unit/TM9f3/apply-to-decoded-data-0
        [Fact]
        [Trait("spec", "TM9f3")]
        public void TM9f3_ApplyToDecodedData()
        {
            // Test Steps
            var message = Decode(@"{
              'name': 'reply',
              'data': '{""content"":[{""type"":""text"",""text"":""Hel""}],""meta"":{""kept"":true}}',
              'encoding': 'json',
              'extras': { 'headers': { 'status': 'streaming', 'model': 'm1' } }
            }");
            var patch = DecodePatch(@"{
              'data': [
                { 'op': 'append', 'path': '/content/0/text', 'data': 'lo' },
                { 'op': 'set', 'path': '/content/-', 'data': '{""type"":""tool""}', 'encoding': 'json' },
                { 'op': 'set', 'path': '/done', 'data': 'true', 'encoding': 'json' }
              ],
              'extras': {
                'headers': [
                  { 'op': 'set', 'key': 'status', 'value': 'complete' },
                  { 'op': 'remove', 'key': 'model' }
                ]
              }
            }");

            var patched = Message.ApplyPatch(message, patch);

            // Assertions
            patched.Action.Should().Be(MessageAction.MessageUpdate);
            patched.Serial.Should().Be("s1");
            patched.Name.Should().Be("reply");
            patched.Version.Serial.Should().Be("v2");
            AssertJson(patched.Data, @"{
              ""content"": [{ ""type"": ""text"", ""text"": ""Hello"" }, { ""type"": ""tool"" }],
              ""meta"": { ""kept"": true },
              ""done"": true
            }");
            string.IsNullOrEmpty(patched.Encoding).Should().BeTrue();
            AssertJson(patched.Extras.ToJson(), @"{ ""headers"": { ""status"": ""complete"" } }");
            patched.Patches.Should().BeNull();
            // ASSERT patched IS Message: guaranteed at compile time (ApplyPatch returns Message)
        }

        // UTS: rest/unit/TM9d/keeps-message-fields-0
        [Fact]
        [Trait("spec", "TM9d")]
        public void TM9d_KeepsMessageFields()
        {
            // Test Steps
            var message = Decode(@"{ 'clientId': 'author', 'connectionId': 'c1', 'data': 'Hel' }");
            var patch = DecodePatch(
                @"{ 'data': [{ 'op': 'append', 'data': 'lo' }] }",
                @"{ 'clientId': 'patcher', 'connectionId': 'c2', 'timestamp': 2 }");

            var patched = Message.ApplyPatch(message, patch);

            // Assertions
            patched.ClientId.Should().Be("author");
            patched.ConnectionId.Should().Be("c1");
            patched.Timestamp.Should().Be(DateTimeOffset.FromUnixTimeMilliseconds(1));
            patched.Version.Serial.Should().Be("v2");
            patched.Data.Should().Be("Hello");
        }

        // UTS: rest/unit/TM9c/message-not-mutated-0
        [Fact]
        [Trait("spec", "TM9c")]
        public void TM9c_MessageNotMutated()
        {
            // Test Steps
            var message = Decode(@"{
              'action': 0,
              'data': '{""a"":{""text"":""x""},""b"":{""unchanged"":true},""list"":[1]}',
              'encoding': 'json',
              'extras': { 'headers': { 'h': 'v' } }
            }"); // action 0: MESSAGE_CREATE
            var before = JsonHelper.Serialize(message);
            var patch = DecodePatch(@"{
              'data': [
                { 'op': 'append', 'path': '/a/text', 'data': 'y' },
                { 'op': 'set', 'path': '/list/-', 'data': '2', 'encoding': 'json' }
              ],
              'extras': { 'headers': [{ 'op': 'set', 'key': 'h', 'value': 'w' }] }
            }");

            var patched = Message.ApplyPatch(message, patch);

            // Assertions
            JsonHelper.Serialize(message).Should().Be(before);
            message.Action.Should().Be(MessageAction.MessageCreate);
            AssertJson(message.Data, @"{ ""a"": { ""text"": ""x"" }, ""b"": { ""unchanged"": true }, ""list"": [1] }");
            AssertJson(message.Extras.ToJson(), @"{ ""headers"": { ""h"": ""v"" } }");

            AssertJson(patched.Data, @"{ ""a"": { ""text"": ""xy"" }, ""b"": { ""unchanged"": true }, ""list"": [1, 2] }");
            AssertJson(patched.Extras.ToJson(), @"{ ""headers"": { ""h"": ""w"" } }");
        }

        // UTS: rest/unit/TM9f5/apply-to-json-text-0
        [Fact]
        [Trait("spec", "TM9f5")]
        public void TM9f5_ApplyToJsonText()
        {
            // Test Steps
            var text = "{ \"content\" : [ {\"text\":\"Hel\"} ], \"n\": 1.0 }";
            var message = Decode(new JObject { ["data"] = text });
            var patch = DecodePatch(new JObject
            {
                ["data"] = new JArray
                {
                    new JObject { ["op"] = "append", ["path"] = "/content/0/text", ["data"] = "lo \"world\"" },
                    new JObject { ["op"] = "set", ["path"] = "/obj", ["data"] = "{ \"spaced\" : 1 }", ["encoding"] = "json" },
                    new JObject { ["op"] = "set", ["path"] = "/content/-", ["data"] = "end" },
                },
            });

            var patched = Message.ApplyPatch(message, patch);

            // Assertions
            patched.Data.Should().BeOfType<string>();
            AssertJson(JsonParse(patched.Data), @"{
              ""content"": [{ ""text"": ""Hello \""world\"""" }, ""end""],
              ""n"": 1,
              ""obj"": { ""spaced"": 1 }
            }");
            string.IsNullOrEmpty(patched.Encoding).Should().BeTrue();
        }

        // UTS: rest/unit/TM9f3/path-on-binary-rejected-0
        [Fact]
        [Trait("spec", "TM9f3")]
        public void TM9f3_PathOnBinaryRejected()
        {
            // Test Steps
            var text = "{ \"content\" : [ {\"text\":\"Hel\"} ] }";
            var message = Decode(new JObject { ["data"] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text)), ["encoding"] = "base64" });
            var patch = DecodePatch(@"{
              'data': [{ 'op': 'append', 'path': '/content/0/text', 'data': 'lo' }]
            }");

            // Assertions
            var error = ApplyPatchFails(message, patch);
            error.Code.Should().Be(40038);
            ((int?)error.StatusCode).Should().Be(400);
        }

        // UTS: rest/unit/TM9f5/remove-from-json-text-0
        [Fact]
        [Trait("spec", "TM9f5")]
        public void TM9f5_RemoveFromJsonText()
        {
            // Test Steps
            var patch = DecodePatch(@"{
              'data': [
                { 'op': 'remove', 'path': '/a/1' },
                { 'op': 'remove', 'path': '/b' },
                { 'op': 'remove', 'path': '/c' },
                { 'op': 'remove', 'path': '/d/only' }
              ]
            }");
            var message = new Message { Serial = "s1", Data = "{\"a\":[1,2,3],\"b\":2,\"c\":3,\"d\":{\"only\":true}}" };

            var patched = Message.ApplyPatch(message, patch);

            // Assertions
            patched.Data.Should().BeOfType<string>();
            AssertJson(JsonParse(patched.Data), @"{ ""a"": [1, 3], ""d"": {} }");

            // Test Steps (last of several)
            var message2 = new Message { Serial = "s1", Data = "{\"a\":1, \"b\":2}" };
            var patch2 = DecodePatch(@"{ 'data': [{ 'op': 'remove', 'path': '/b' }] }");

            var patched2 = Message.ApplyPatch(message2, patch2);

            // Assertions (last of several)
            patched2.Data.Should().BeOfType<string>();
            AssertJson(JsonParse(patched2.Data), @"{ ""a"": 1 }");
        }

        // UTS: rest/unit/TM9f5/escaped-member-name-0
        [Fact]
        [Trait("spec", "TM9f5")]
        public void TM9f5_EscapedMemberName()
        {
            // Test Steps
            var message = Decode(new JObject { ["data"] = "{\"a\\u0062\":\"x\",\"c/d\":\"y\"}" });
            var patch = DecodePatch(@"{
              'data': [
                { 'op': 'append', 'path': '/ab', 'data': '1' },
                { 'op': 'append', 'path': '/c~1d', 'data': '2' }
              ]
            }");

            var patched = Message.ApplyPatch(message, patch);

            // Assertions
            patched.Data.Should().BeOfType<string>();
            AssertJson(JsonParse(patched.Data), new JObject { ["ab"] = "x1", ["c/d"] = "y2" });
        }

        // UTS: rest/unit/TM9f5/json-string-escaping-0
        [Fact]
        [Trait("spec", "TM9f5")]
        public void TM9f5_JsonStringEscaping()
        {
            // Test Steps
            var message = Decode(new JObject { ["data"] = "{\"t\":\"\"}" });
            var patch = DecodePatch(new JObject
            {
                ["data"] = new JArray
                {
                    new JObject { ["op"] = "append", ["path"] = "/t", ["data"] = "q\"b\\n\nt\tc\u0001\u001f/é<>&" },
                    new JObject { ["op"] = "set", ["path"] = "/new\nkey", ["data"] = "v" },
                },
            });

            var patched = Message.ApplyPatch(message, patch);

            // Assertions
            patched.Data.Should().BeOfType<string>();
            AssertJson(JsonParse(patched.Data), new JObject { ["t"] = "q\"b\\n\nt\tc\u0001\u001f/é<>&", ["new\nkey"] = "v" });
        }

        // UTS: rest/unit/TM9f2/apply-to-whole-data-0
        [Fact]
        [Trait("spec", "TM9f2")]
        public void TM9f2_ApplyToWholeData()
        {
            // Test Steps and Assertions
            var append = DecodePatch(@"{ 'data': [{ 'op': 'append', 'data': ' world' }] }");

            // TM9f2c — string
            Message.ApplyPatch(Decode(@"{ 'data': 'hello' }"), append).Data.Should().Be("hello world");

            // TM9f2b — absent data
            var appended = Message.ApplyPatch(Decode("{}"), append);
            appended.Data.Should().Be(" world");
            string.IsNullOrEmpty(appended.Encoding).Should().BeTrue();

            var appendBinary = DecodePatch(@"{ 'data': [{ 'op': 'append', 'data': 'Aw==', 'encoding': 'base64' }] }");

            // TM9f2c — binary
            appended = Message.ApplyPatch(Decode(@"{ 'data': 'AQI=', 'encoding': 'base64' }"), appendBinary);
            appended.Data.Should().BeOfType<byte[]>();
            ((byte[])appended.Data).Should().Equal(Convert.FromBase64String("AQID"));
            string.IsNullOrEmpty(appended.Encoding).Should().BeTrue();

            // TM9f2b — absent data, binary
            appended = Message.ApplyPatch(Decode("{}"), appendBinary);
            ((byte[])appended.Data).Should().Equal(Convert.FromBase64String("Aw=="));
            string.IsNullOrEmpty(appended.Encoding).Should().BeTrue();

            // TM9f2a — set to a JSON value
            var set = DecodePatch(@"{ 'data': [{ 'op': 'set', 'data': '{""a"":1}', 'encoding': 'json' }] }");
            var patched = Message.ApplyPatch(Decode(@"{ 'data': 'hello' }"), set);
            AssertJson(patched.Data, @"{ ""a"": 1 }");
            string.IsNullOrEmpty(patched.Encoding).Should().BeTrue();

            // TM9f2a — set to a string
            var setString = DecodePatch(@"{ 'data': [{ 'op': 'set', 'data': 'replaced' }] }");
            Message.ApplyPatch(Decode(@"{ 'data': '{""a"":1}', 'encoding': 'json' }"), setString).Data.Should().Be("replaced");

            // TM9f2a — set to a JSON scalar
            var scalars = new[]
            {
                new object[] { "null", null },
                new object[] { "1", 1L },
                new object[] { "true", true },
                new object[] { "\"s\"", "s" },
            };
            foreach (var scalar in scalars)
            {
                var text = (string)scalar[0];
                var value = scalar[1];
                var setScalar = DecodePatch(new JObject { ["data"] = new JArray { new JObject { ["op"] = "set", ["data"] = text, ["encoding"] = "json" } } });
                patched = Message.ApplyPatch(Decode(@"{ 'data': 'hello' }"), setScalar);
                patched.Data.Should().Be(value, "set to the JSON text {0}", text);
                string.IsNullOrEmpty(patched.Encoding).Should().BeTrue();
            }

            // TM9f2a — set to binary
            var setBinary = DecodePatch(@"{ 'data': [{ 'op': 'set', 'data': 'AQI=', 'encoding': 'base64' }] }");
            patched = Message.ApplyPatch(Decode(@"{ 'data': 'hello' }"), setBinary);
            ((byte[])patched.Data).Should().Equal(Convert.FromBase64String("AQI="));
            string.IsNullOrEmpty(patched.Encoding).Should().BeTrue();

            // TM9f2a — set with an encoding that could not be decoded (RSL6b), which is kept
            var setEncoded = DecodePatch(@"{ 'data': [{ 'op': 'set', 'data': 'AQI=', 'encoding': 'custom/base64' }] }");
            patched = Message.ApplyPatch(Decode(@"{ 'data': 'hello' }"), setEncoded);
            ((byte[])patched.Data).Should().Equal(Convert.FromBase64String("AQI="));
            patched.Encoding.Should().Be("custom");
        }

        // UTS: rest/unit/TM9f2d/append-whole-non-string-0
        [Fact]
        [Trait("spec", "TM9f2d")]
        public void TM9f2d_AppendWholeNonString()
        {
            // Test Steps and Assertions
            var message = Decode(@"{ 'data': '{""a"":1}', 'encoding': 'json' }");

            var append = DecodePatch(@"{ 'data': [{ 'op': 'append', 'data': 'x' }] }");
            var error = ApplyPatchFails(message, append);
            error.Code.Should().Be(40038);
            ((int?)error.StatusCode).Should().Be(400);

            var remove = DecodePatch(@"{ 'data': [{ 'op': 'remove' }] }");
            error = ApplyPatchFails(message, remove);
            error.Code.Should().Be(40038);
            ((int?)error.StatusCode).Should().Be(400);

            // A string cannot be appended to binary data, nor binary to a string
            var binary = Decode(@"{ 'data': 'AQI=', 'encoding': 'base64' }");
            error = ApplyPatchFails(binary, append);
            error.Code.Should().Be(40038);
            ((int?)error.StatusCode).Should().Be(400);

            var appendBinary = DecodePatch(@"{ 'data': [{ 'op': 'append', 'data': 'AQI=', 'encoding': 'base64' }] }");
            error = ApplyPatchFails(Decode(@"{ 'data': 'text' }"), appendBinary);
            error.Code.Should().Be(40038);
            ((int?)error.StatusCode).Should().Be(400);

            // TM9f2b, TM9f2c — the operation's data must be a string or binary
            var appendJson = DecodePatch(@"{ 'data': [{ 'op': 'append', 'data': '1', 'encoding': 'json' }] }");
            foreach (var target in new[] { Decode("{}"), Decode(@"{ 'data': 'text' }") })
            {
                error = ApplyPatchFails(target, appendJson);
                error.Code.Should().Be(40038);
                ((int?)error.StatusCode).Should().Be(400);
            }
        }

        // UTS: rest/unit/TM9e/atomic-rejection-0
        [Fact]
        [Trait("spec", "TM9e")]
        public void TM9e_AtomicRejection()
        {
            // Test Steps
            var message = Decode(@"{ 'data': '{""a"":""x""}', 'encoding': 'json', 'extras': { 'headers': { 'h': 'v' } } }");
            var patch = DecodePatch(@"{
              'data': [
                { 'op': 'append', 'path': '/a', 'data': 'y' },
                { 'op': 'append', 'path': '/missing', 'data': 'y' }
              ],
              'extras': { 'headers': [{ 'op': 'set', 'key': 'h', 'value': 'w' }] }
            }");

            // Assertions
            var error = ApplyPatchFails(message, patch);
            error.Code.Should().Be(40038);
            ((int?)error.StatusCode).Should().Be(400);

            AssertJson(message.Data, @"{ ""a"": ""x"" }");
            AssertJson(message.Extras.ToJson(), @"{ ""headers"": { ""h"": ""v"" } }");
        }

        // UTS: rest/unit/TM9f3/invalid-operations-rejected-0
        [Fact]
        [Trait("spec", "TM9f3")]
        public void TM9f3_InvalidOperationsRejected()
        {
            // Test Steps and Assertions
            var cases = new[]
            {
                // [data, operation]
                new[] { @"{ 'a': 1 }", @"{ 'op': 'append', 'path': '/a', 'data': 'x' }" }, // TM9f3f: not a string
                new[] { @"{ 'a': [] }", @"{ 'op': 'append', 'path': '/a/-', 'data': 'x' }" }, // TM9f3f: "-"
                new[] { @"{ 'a': 'x' }", @"{ 'op': 'append', 'path': '/a', 'data': '1', 'encoding': 'json' }" }, // TM9f3f: data is not a string
                new[] { @"{ 'a': [] }", @"{ 'op': 'remove', 'path': '/a/-' }" }, // TM9f3g: "-"
                new[] { @"{ 'a': [] }", @"{ 'op': 'set', 'path': '/a/0', 'data': 'x' }" }, // TM9f3e: no element 0
                new[] { @"{ 'a': [1] }", @"{ 'op': 'set', 'path': '/a/01', 'data': 'x' }" }, // TM9f3e: leading zero is not an index
                new[] { @"{ 'a': 1 }", @"{ 'op': 'set', 'path': '/a/b', 'data': 'x' }" }, // TM9f3c: parent is a number
                new[] { @"{ 'a': 1 }", @"{ 'op': 'set', 'path': '/x/y', 'data': 'x' }" }, // TM9f3b: /x does not exist
                new[] { @"{ 'a': 1 }", @"{ 'op': 'set', 'path': 'a', 'data': 'x' }" }, // TM9f3a: no leading "/"
                new[] { @"{ 'a': 1 }", @"{ 'op': 'set', 'path': '/~2', 'data': 'x' }" }, // TM9f3a: invalid "~" escape
                new[] { @"{ 'a': 1 }", @"{ 'op': 'remove', 'path': '/b' }" }, // TM9f3g: /b does not exist
                new[] { @"{ 'a': 1 }", @"{ 'op': 'move', 'path': '/a' }" }, // TM9f1: unknown op
                new[] { @"{ 'a': 1 }", @"{ 'op': 'set', 'path': '/a', 'data': 'x', 'encoding': 'custom' }" }, // TM9f1: encoding not json
                new[] { @"{ 'a': 1 }", @"{ 'op': 'set', 'path': '/a', 'data': 'AQI=', 'encoding': 'base64' }" }, // TM9f3i: binary value
            };

            foreach (var testCase in cases)
            {
                var data = JObject.Parse(testCase[0]).ToString(Formatting.None);
                var op = JObject.Parse(testCase[1]);
                var messages = new[]
                {
                    Decode(new JObject { ["data"] = data, ["encoding"] = "json" }), // decoded JSON
                    Decode(new JObject { ["data"] = data }), // JSON text
                };
                foreach (var message in messages)
                {
                    var patch = DecodePatch(new JObject { ["data"] = new JArray { op } });
                    var error = ApplyPatchFails(message, patch);
                    error.Code.Should().Be(40038, "the operation {0} on {1} cannot be applied", op.ToString(Formatting.None), data);
                    ((int?)error.StatusCode).Should().Be(400);
                }
            }

            // TM9f3 — a path operation on data that is not a JSON object or array
            var notContainer = Decode(@"{ 'data': 'plain text' }");
            var setPatch = DecodePatch(@"{ 'data': [{ 'op': 'set', 'path': '/a', 'data': 'x' }] }");
            ApplyPatchFails(notContainer, setPatch).Code.Should().Be(40038);

            // TM9f1 — an encoding other than json cannot be applied to an append to the whole of data either
            var appendEncoded = DecodePatch(@"{ 'data': [{ 'op': 'append', 'data': 'x', 'encoding': 'custom' }] }");
            var appendError = ApplyPatchFails(Decode(@"{ 'data': 'text' }"), appendEncoded);
            appendError.Code.Should().Be(40038);
            ((int?)appendError.StatusCode).Should().Be(400);
        }

        // UTS: rest/unit/TM9g1/remove-missing-header-0
        [Fact]
        [Trait("spec", "TM9g1")]
        public void TM9g1_RemoveMissingHeader()
        {
            // Test Steps and Assertions
            var message = Decode(@"{ 'data': 'x' }");
            var patch = DecodePatch(@"{ 'extras': { 'headers': [{ 'op': 'remove', 'key': 'h' }] } }");

            var error = ApplyPatchFails(message, patch);
            error.Code.Should().Be(40038);
            ((int?)error.StatusCode).Should().Be(400);
        }

        // UTS: rest/unit/TM9g1/set-header-adds-extras-1
        [Fact]
        [Trait("spec", "TM9g1")]
        public void TM9g1_SetHeaderAddsExtras()
        {
            // Test Steps and Assertions
            var message = Decode(@"{ 'data': 'x' }");
            var patch = DecodePatch(@"{ 'extras': { 'headers': [{ 'op': 'set', 'key': 'status', 'value': 'done' }] } }");

            AssertJson(Message.ApplyPatch(message, patch).Extras.ToJson(), @"{ ""headers"": { ""status"": ""done"" } }");
        }

        // UTS: rest/unit/TM9g2/user-claim-operations-0
        [Fact]
        [Trait("spec", "TM9g2")]
        public void TM9g2_UserClaimOperations()
        {
            // Test Steps and Assertions
            var message = Decode(@"{ 'data': 'x', 'extras': { 'headers': { 'h': 'v' }, 'userClaim': 'moderator' } }");

            var set = DecodePatch(
                @"{ 'data': [{ 'op': 'append', 'data': 'y' }], 'extras': { 'userClaim': { 'op': 'set', 'value': 'guest' } } }",
                @"{ 'extras': { 'push': { 'notification': { 'title': 't' } }, 'userClaim': 'guest' } }");
            var patched = Message.ApplyPatch(message, set);
            AssertJson(patched.Extras.ToJson(), @"{ ""headers"": { ""h"": ""v"" }, ""userClaim"": ""guest"" }");
            patched.Version.Serial.Should().Be("v2");

            var remove = DecodePatch(@"{
              'data': [{ 'op': 'append', 'data': 'y' }],
              'extras': { 'userClaim': { 'op': 'remove' } }
            }");
            AssertJson(Message.ApplyPatch(message, remove).Extras.ToJson(), @"{ ""headers"": { ""h"": ""v"" } }");

            // Removing a missing claim succeeds, and leaves no extras (TM9g4)
            var unclaimed = Decode(@"{ 'data': 'x' }");
            Message.ApplyPatch(unclaimed, remove).Extras.Should().BeNull();
        }

        // UTS: rest/unit/TM9g3/privileged-remove-0
        [Fact]
        [Trait("spec", "TM9g3")]
        public void TM9g3_PrivilegedRemove()
        {
            // Test Steps and Assertions
            var message = Decode(@"{ 'data': 'x', 'extras': { 'headers': { 'h': 'v' }, 'privileged': { 'skipRule': '*' } } }");
            var patch = DecodePatch(@"{
              'extras': {
                'headers': [{ 'op': 'set', 'key': 'h', 'value': 'w' }],
                'privileged': { 'op': 'remove' }
              }
            }");

            AssertJson(Message.ApplyPatch(message, patch).Extras.ToJson(), @"{ ""headers"": { ""h"": ""w"" } }");
        }

        // UTS: rest/unit/TM9a/reject-non-patch-or-serial-0
        [Fact]
        [Trait("spec", "TM9a")]
        public void TM9a_RejectNonPatchOrSerial()
        {
            // Test Steps and Assertions
            var message = Decode(@"{ 'data': 'x' }");

            // TM9b
            var other = DecodePatch(@"{ 'data': [{ 'op': 'append', 'data': 'y' }] }", @"{ 'serial': 's2' }");
            var error = ApplyPatchFails(message, other);
            error.Code.Should().Be(40000);
            ((int?)error.StatusCode).Should().Be(400);

            // TM9a
            error = ApplyPatchFails(message, message);
            error.Code.Should().Be(40000);
            ((int?)error.StatusCode).Should().Be(400);
        }

        // UTS: rest/unit/TM9f4/reserved-member-name-0
        [Fact]
        [Trait("spec", "TM9f4")]
        public void TM9f4_ReservedMemberName()
        {
            // Test Steps
            var message = Decode(@"{ 'data': '{}', 'encoding': 'json' }");
            var patch = DecodePatch(@"{
              'data': [{ 'op': 'set', 'path': '/__proto__', 'data': '{""polluted"":true}', 'encoding': 'json' }]
            }");

            var patched = Message.ApplyPatch(message, patch);

            // Assertions
            patched.Data.Should().BeOfType<JObject>();
            ((JObject)patched.Data).Properties().Select(p => p.Name).Should().Equal("__proto__");
            AssertJson(((JObject)patched.Data)["__proto__"], @"{ ""polluted"": true }");
        }
    }
}
