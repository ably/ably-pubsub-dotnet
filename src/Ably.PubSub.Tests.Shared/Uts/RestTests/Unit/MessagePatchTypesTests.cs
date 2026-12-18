// Message Patch Type Tests (TM5, TM2v, MPA1, MPA2, MPA2a, MPA2b, MPA2b1, MPA2b2, MPA2b3, MPD2, MPD2a–MPD2d, MPD4, MPH2, MPH2a–MPH2c, MPU2, MPU2a, MPU2b, MPP2, MPP2a)
// Derived from uts/rest/unit/types/message_patch_types.md
// at ably/specification@4c7a9554f95efb90168a3ae6f825efcac66d8177
// Tier: unit
// Disclosures: none

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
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
    public class MessagePatchTypesTests : UtsUnitTestBase
    {
        public MessagePatchTypesTests(ITestOutputHelper output)
            : base(output)
        {
        }

        // The spec's Message.fromEncoded(obj): the wire object, decoded as a received message is (TM3)
        private static Message FromEncoded(JObject wire)
        {
            return Message.FromEncoded(wire.ToString(Formatting.None));
        }

        private static void AssertJson(object actual, string expectedJson)
        {
            var expected = JToken.Parse(expectedJson);
            JToken.DeepEquals(actual as JToken, expected).Should().BeTrue("expected {0} but was {1}", expected.ToString(Formatting.None), (actual as JToken)?.ToString(Formatting.None) ?? actual?.ToString() ?? "null");
        }

        // UTS: rest/unit/TM5/message-patch-action-value-0
        [Fact]
        [Trait("spec", "TM5")]
        public void TM5_MessagePatchActionValue()
        {
            // Assertions
            ((int)MessageAction.MessagePatch).Should().Be(6);
            ((MessageAction)6).Should().Be(MessageAction.MessagePatch);

            var msg = JsonHelper.Deserialize<Message>(@"{ ""serial"": ""s1"", ""action"": 6 }");
            msg.Action.Should().Be(MessageAction.MessagePatch);
        }

        // UTS: rest/unit/TM2v/patches-parsed-from-wire-0
        [Fact]
        [Trait("spec", "TM2v")]
        public void TM2v_PatchesParsedFromWire()
        {
            // Test Steps
            var msg = FromEncoded(JObject.Parse(@"{
              'action': 6,
              'serial': 'msg-serial-1',
              'version': { 'serial': 'version-serial-2', 'timestamp': 1700000002000 },
              'patches': {
                'data': [
                  { 'op': 'append', 'path': '/content/0/text', 'data': ' more' },
                  { 'op': 'set', 'data': 'replaced' },
                  { 'op': 'remove', 'path': '/old' }
                ],
                'extras': {
                  'headers': [
                    { 'op': 'set', 'key': 'status', 'value': 'complete' },
                    { 'op': 'set', 'key': 'count', 'value': 3 },
                    { 'op': 'set', 'key': 'final', 'value': true },
                    { 'op': 'remove', 'key': 'draft' }
                  ],
                  'userClaim': { 'op': 'set', 'value': 'moderator' },
                  'privileged': { 'op': 'remove' }
                }
              }
            }"));

            // Assertions
            // ASSERT msg.patches IS MessagePatches: guaranteed at compile time (Message.Patches is a MessagePatches)
            msg.Patches.Should().NotBeNull();

            var dataOps = msg.Patches.Data;
            dataOps.Should().HaveCount(3);
            // ASSERT data_ops[0] IS MessagePatchDataOperation: guaranteed at compile time (List<MessagePatchDataOperation>)
            dataOps[0].Op.Should().Be("append");
            dataOps[0].Path.Should().Be("/content/0/text");
            dataOps[0].Data.Should().Be(" more");
            dataOps[1].Op.Should().Be("set");
            string.IsNullOrEmpty(dataOps[1].Path).Should().BeTrue();
            dataOps[1].Data.Should().Be("replaced");
            dataOps[2].Op.Should().Be("remove");
            dataOps[2].Path.Should().Be("/old");
            dataOps[2].Data.Should().BeNull();

            var headers = msg.Patches.Extras.Headers;
            headers.Should().HaveCount(4);
            // ASSERT headers[0] IS MessagePatchHeaderOperation: guaranteed at compile time (List<MessagePatchHeaderOperation>)
            headers[0].Op.Should().Be("set");
            headers[0].Key.Should().Be("status");
            headers[0].Value.Should().Be("complete");
            headers[1].Value.Should().Be(3L);
            headers[2].Value.Should().Be(true);
            headers[3].Op.Should().Be("remove");
            headers[3].Key.Should().Be("draft");
            headers[3].Value.Should().BeNull();

            // ASSERT msg.patches.extras.userClaim IS MessagePatchUserClaimOperation: guaranteed at compile time
            msg.Patches.Extras.UserClaim.Should().NotBeNull();
            msg.Patches.Extras.UserClaim.Op.Should().Be("set");
            msg.Patches.Extras.UserClaim.Value.Should().Be("moderator");

            // ASSERT msg.patches.extras.privileged IS MessagePatchPrivilegedOperation: guaranteed at compile time
            msg.Patches.Extras.Privileged.Should().NotBeNull();
            msg.Patches.Extras.Privileged.Op.Should().Be("remove");
        }

        // UTS: rest/unit/MPD4/patch-values-decoded-0
        [Fact]
        [Trait("spec", "MPD4")]
        public void MPD4_PatchValuesDecoded()
        {
            // Test Steps
            var msg = FromEncoded(new JObject
            {
                ["action"] = 6,
                ["serial"] = "s1",
                ["patches"] = new JObject
                {
                    ["data"] = new JArray
                    {
                        new JObject { ["op"] = "set", ["path"] = "/a", ["data"] = "{\"b\":1}", ["encoding"] = "json" },
                        new JObject { ["op"] = "set", ["path"] = "/n", ["data"] = "42", ["encoding"] = "json" },
                        new JObject { ["op"] = "append", ["path"] = "/d", ["data"] = "text" },
                        new JObject { ["op"] = "append", ["data"] = "AQI=", ["encoding"] = "base64" },
                        new JObject { ["op"] = "append", ["path"] = "/c", ["data"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("héllo")), ["encoding"] = "utf-8/base64" },
                        new JObject { ["op"] = "set", ["path"] = "/e", ["data"] = "{bad", ["encoding"] = "json" },
                    },
                },
            });

            // Assertions
            var ops = msg.Patches.Data;

            // MPD4 — JSON values are decoded, whatever their type
            AssertJson(ops[0].Data, @"{ ""b"": 1 }");
            string.IsNullOrEmpty(ops[0].Encoding).Should().BeTrue();
            ops[1].Data.Should().Be(42L);
            string.IsNullOrEmpty(ops[1].Encoding).Should().BeTrue();

            // MPD4 — a string without an encoding is left as it is
            ops[2].Data.Should().Be("text");
            string.IsNullOrEmpty(ops[2].Encoding).Should().BeTrue();

            // MPD4 — binary is decoded from Base64
            ops[3].Data.Should().BeOfType<byte[]>();
            ((byte[])ops[3].Data).Should().Equal(Convert.FromBase64String("AQI="));
            string.IsNullOrEmpty(ops[3].Encoding).Should().BeTrue();

            // MPD4 — chained transforms are decoded in reverse order
            ops[4].Data.Should().Be("héllo");
            string.IsNullOrEmpty(ops[4].Encoding).Should().BeTrue();

            // MPD4, RSL6b — a transform that fails is left, and the message is still decoded
            ops[5].Data.Should().Be("{bad");
            ops[5].Encoding.Should().Be("json");
        }

        // UTS: rest/unit/MPA2/patches-serialized-to-wire-0
        [Fact]
        [Trait("spec", "MPA2")]
        public void MPA2_PatchesSerializedToWire()
        {
            // Test Steps
            var msg = new Message
            {
                Serial = "s1",
                Action = MessageAction.MessagePatch,
                Patches = new MessagePatches
                {
                    Data = new List<MessagePatchDataOperation>
                    {
                        new MessagePatchDataOperation { Op = "append", Path = "/text", Data = "lo" },
                        new MessagePatchDataOperation { Op = "remove", Path = "/old" },
                    },
                    Extras = new MessagePatchExtras
                    {
                        Headers = new List<MessagePatchHeaderOperation>
                        {
                            new MessagePatchHeaderOperation { Op = "set", Key = "status", Value = "complete" },
                        },
                    },
                },
            };
            var jsonData = JObject.Parse(JsonHelper.Serialize(msg));

            // Assertions
            ((int)jsonData["action"]).Should().Be(6);
            ((string)jsonData["serial"]).Should().Be("s1");
            AssertJson(jsonData["patches"]["data"], @"[
              { ""op"": ""append"", ""path"": ""/text"", ""data"": ""lo"" },
              { ""op"": ""remove"", ""path"": ""/old"" }
            ]");
            AssertJson(jsonData["patches"]["extras"]["headers"], @"[
              { ""op"": ""set"", ""key"": ""status"", ""value"": ""complete"" }
            ]");
        }
    }
}
