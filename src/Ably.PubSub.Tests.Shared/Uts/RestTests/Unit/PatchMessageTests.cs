// REST Channel PatchMessage Tests (RSL15, RSL15a, RSL15b, RSL15b1, RSL15e, RSL15g, RSL15h, MPD3, MPD3a, MPD3b, MPD3c, MPD3d, MPD3e, MPD3f)
// Derived from uts/rest/unit/channel/patch_message.md
// at ably/specification@4c7a9554f95efb90168a3ae6f825efcac66d8177
// Tier: unit
// Disclosures: none

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Ably.PubSub.Encryption;
using Ably.PubSub.Http;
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
    public class PatchMessageTests : UtsUnitTestBase
    {
        public PatchMessageTests(ITestOutputHelper output)
            : base(output)
        {
        }

        // The spec's shared mock: every request is captured and answered with { "versionSerial": "vs1" }
        private void InstallCapturingMock(CaptureList<PendingHttpRequest> capturedRequests)
        {
            var mockHttp = new MockHttpClient(
                onConnectionAttempt: conn => conn.RespondWithSuccess(),
                onRequest: req =>
                {
                    capturedRequests.Add(req);
                    req.RespondWith(200, new JObject { ["versionSerial"] = "vs1" });
                });
            InstallMock(mockHttp);
        }

        private static void AssertJson(JToken actual, string expectedJson)
        {
            var expected = JToken.Parse(expectedJson);
            JToken.DeepEquals(actual, expected).Should().BeTrue("expected {0} but was {1}", expected.ToString(Formatting.None), actual?.ToString(Formatting.None) ?? "null");
        }

        // UTS: rest/unit/RSL15b1/patch-sends-patch-action-0
        [UtsFact]
        [Trait("spec", "RSL15b1")]
        public async Task RSL15b1_PatchSendsPatchAction()
        {
            // Setup
            var channelName = "test-RSL15-patch-" + Guid.NewGuid().ToString("N");
            var capturedRequests = new CaptureList<PendingHttpRequest>();
            InstallCapturingMock(capturedRequests);

            var client = Rest(new ClientOptions
            {
                Key = "appId.keyId:keySecret",
                UseBinaryProtocol = false,
            });
            var channel = client.Channels.Get(channelName);

            // Test Steps
            var result = await channel.PatchMessageAsync(
                new Message
                {
                    Serial = "msg-serial-1",
                    Patches = new MessagePatches
                    {
                        Data = new List<MessagePatchDataOperation>
                        {
                            new MessagePatchDataOperation { Op = "append", Path = "/content/0/text", Data = " more text" },
                        },
                        Extras = new MessagePatchExtras
                        {
                            Headers = new List<MessagePatchHeaderOperation>
                            {
                                new MessagePatchHeaderOperation { Op = "set", Key = "status", Value = "complete" },
                                new MessagePatchHeaderOperation { Op = "remove", Key = "draft" },
                            },
                        },
                    },
                });

            // Assertions
            capturedRequests.Should().HaveCount(1);

            var request = capturedRequests[0];
            request.Method.Should().Be("PATCH");
            request.Path.Should().Be("/channels/" + Uri.EscapeDataString(channelName) + "/messages/msg-serial-1");

            var body = JObject.Parse(request.BodyText);
            ((int)body["action"]).Should().Be(6); // MESSAGE_PATCH numeric value
            ((string)body["serial"]).Should().Be("msg-serial-1");
            AssertJson(body["patches"]["data"], @"[
              { ""op"": ""append"", ""path"": ""/content/0/text"", ""data"": "" more text"" }
            ]");
            AssertJson(body["patches"]["extras"]["headers"], @"[
              { ""op"": ""set"", ""key"": ""status"", ""value"": ""complete"" },
              { ""op"": ""remove"", ""key"": ""draft"" }
            ]");

            // ASSERT result IS UpdateDeleteResult: guaranteed at compile time (PatchMessageAsync returns UpdateDeleteResult)
            result.VersionSerial.Should().Be("vs1");
        }

        // UTS: rest/unit/RSL15g/patch-values-encoded-json-0
        [UtsFact]
        [Trait("spec", "RSL15g")]
        public async Task RSL15g_PatchValuesEncodedJson()
        {
            // Setup
            var channelName = "test-RSL15g-json-" + Guid.NewGuid().ToString("N");
            var capturedRequests = new CaptureList<PendingHttpRequest>();
            InstallCapturingMock(capturedRequests);

            var client = Rest(new ClientOptions
            {
                Key = "appId.keyId:keySecret",
                UseBinaryProtocol = false,
            });
            var channel = client.Channels.Get(channelName);

            // Test Steps
            await channel.PatchMessageAsync(
                new Message
                {
                    Serial = "s1",
                    Patches = new MessagePatches
                    {
                        Data = new List<MessagePatchDataOperation>
                        {
                            new MessagePatchDataOperation { Op = "append", Path = "/text", Data = "lo" },
                            new MessagePatchDataOperation { Op = "set", Path = "/obj", Data = new JObject { ["b"] = 1 } },
                            new MessagePatchDataOperation { Op = "set", Path = "/list/-", Data = new JArray(1, 2) },
                            new MessagePatchDataOperation { Op = "set", Path = "/count", Data = 42 },
                            new MessagePatchDataOperation { Op = "set", Path = "/done", Data = true },

                            // NOTE: the spec's data: null is JSON null, which this SDK takes as JValue.CreateNull(); a C# null is no data (MPD3d)
                            new MessagePatchDataOperation { Op = "set", Path = "/cleared", Data = JValue.CreateNull() },
                            new MessagePatchDataOperation { Op = "remove", Path = "/old" },
                            new MessagePatchDataOperation { Op = "append", Data = Convert.FromBase64String("AQI=") },
                        },
                    },
                });

            // Assertions
            var ops = (JArray)JObject.Parse(capturedRequests[0].BodyText)["patches"]["data"];
            ops.Should().HaveCount(8);

            // MPD3a — string unchanged
            AssertJson(ops[0], @"{ ""op"": ""append"", ""path"": ""/text"", ""data"": ""lo"" }");

            // MPD3c — every other JSON value as JSON text
            ops[1]["data"].Type.Should().Be(JTokenType.String);
            AssertJson(JToken.Parse((string)ops[1]["data"]), @"{ ""b"": 1 }");
            ((string)ops[1]["encoding"]).Should().Be("json");
            AssertJson(JToken.Parse((string)ops[2]["data"]), "[1, 2]");
            ((string)ops[2]["encoding"]).Should().Be("json");
            ((string)ops[3]["data"]).Should().Be("42");
            ((string)ops[3]["encoding"]).Should().Be("json");
            ((string)ops[4]["data"]).Should().Be("true");
            ((string)ops[4]["encoding"]).Should().Be("json");
            ((string)ops[5]["data"]).Should().Be("null");
            ((string)ops[5]["encoding"]).Should().Be("json");

            // MPD3d — no data, no encoding
            AssertJson(ops[6], @"{ ""op"": ""remove"", ""path"": ""/old"" }");

            // MPD3e — binary as Base64
            AssertJson(ops[7], @"{ ""op"": ""append"", ""data"": ""AQI="", ""encoding"": ""base64"" }");
        }

        // UTS-NA: rest/unit/RSL15g/patch-values-encoded-msgpack-1 — not applicable: msgpack is compiled out of this SDK build (UseBinaryProtocol is a no-op)

        // UTS: rest/unit/MPD3b/patch-values-rejected-0
        [UtsFact]
        [Trait("spec", "MPD3b")]
        public async Task MPD3b_PatchValuesRejected()
        {
            // Setup
            var capturedRequests = new CaptureList<PendingHttpRequest>();
            InstallCapturingMock(capturedRequests);

            var client = Rest(new ClientOptions { Key = "appId.keyId:keySecret" });
            var channel = client.Channels.Get("test-MPD3b-" + Guid.NewGuid().ToString("N"));

            // Test Steps and Assertions
            var operations = new[]
            {
                new MessagePatchDataOperation { Op = "append", Path = "/bin", Data = Convert.FromBase64String("AQI=") },
                new MessagePatchDataOperation { Op = "set", Data = Convert.FromBase64String("AQI="), Encoding = "json" },
                new MessagePatchDataOperation { Op = "set", Path = "/a", Data = "x", Encoding = "utf-8" },
            };
            foreach (var op in operations)
            {
                Func<Task> act = () => channel.PatchMessageAsync(new Message
                {
                    Serial = "s1",
                    Patches = new MessagePatches { Data = new List<MessagePatchDataOperation> { op } },
                });
                var error = (await act.Should().ThrowAsync<AblyException>()).Which.ErrorInfo;
                error.Code.Should().Be(40000);
                ((int?)error.StatusCode).Should().Be(400);
            }

            capturedRequests.Should().HaveCount(0);
        }

        // UTS: rest/unit/RSL15h/patch-encrypted-channel-rejected-0
        [UtsFact]
        [Trait("spec", "RSL15h")]
        public async Task RSL15h_PatchEncryptedChannelRejected()
        {
            // Setup
            var capturedRequests = new CaptureList<PendingHttpRequest>();
            InstallCapturingMock(capturedRequests);

            var client = Rest(new ClientOptions { Key = "appId.keyId:keySecret" });
            var channel = client.Channels.Get(
                "test-RSL15h-" + Guid.NewGuid().ToString("N"),
                new ChannelOptions(new CipherParams("aes", Convert.FromBase64String("WUP6u0K7MXI5Zeo0VppPwg=="), CipherMode.CBC)));

            // Test Steps and Assertions
            Func<Task> act = () => channel.PatchMessageAsync(new Message
            {
                Serial = "s1",
                Patches = new MessagePatches
                {
                    Data = new List<MessagePatchDataOperation> { new MessagePatchDataOperation { Op = "append", Path = "/text", Data = "x" } },
                },
            });
            var error = (await act.Should().ThrowAsync<AblyException>()).Which.ErrorInfo;
            error.Code.Should().Be(40000);
            ((int?)error.StatusCode).Should().Be(400);
            capturedRequests.Should().HaveCount(0);

            // Other operations are still sent on an encrypted channel
            await channel.UpdateMessageAsync(new Message { Serial = "s1", Data = "updated" });
            capturedRequests.Should().HaveCount(1);
        }

        // NOTE: MPD3f is not in the spec commit this file derives from; this test is translated from
        // uts/rest/unit/channel/patch_message.md at ably/specification@eb86e87db6e5945ac5a0ba2a55643ea443b409e1 (spec PR 607)
        // UTS: rest/unit/MPD3f/patch-operations-rejected-0
        // DEVIATION: spec PR 607 expects 40013; this SDK fails every patch operation that cannot be sent with 40000, as MPD3b does in spec PR 602 — see deviations.md
        [UtsTheory]
        [Trait("spec", "MPD3f")]
        [InlineData("set", "/a", null, null)] // MPD3f1
        [InlineData("append", "/text", null, null)] // MPD3f2
        [InlineData("append", "/count", 1, null)] // MPD3f2
        [InlineData("append", "/text", "\"x\"", "json")] // MPD3f2
        [InlineData("remove", "/a", "x", null)] // MPD3f3
        [InlineData("remove", "/a", null, "json")] // MPD3f3
        [InlineData("move", "/a", "/b", null)] // MPD3f4
        public async Task MPD3f_PatchOperationsRejected(string op, string path, object data, string encoding)
        {
            // Setup
            var capturedRequests = new CaptureList<PendingHttpRequest>();
            InstallCapturingMock(capturedRequests);

            var client = Rest(new ClientOptions { Key = "appId.keyId:keySecret", UseBinaryProtocol = false });
            var channel = client.Channels.Get("test-MPD3f-" + Guid.NewGuid().ToString("N"));

            // Test Steps and Assertions
            Func<Task> act = () => channel.PatchMessageAsync(new Message
            {
                Serial = "s1",
                Patches = new MessagePatches
                {
                    Data = new List<MessagePatchDataOperation>
                    {
                        new MessagePatchDataOperation { Op = "set", Path = "/ok", Data = "fine" },
                        new MessagePatchDataOperation { Op = op, Path = path, Data = data, Encoding = encoding },
                    },
                },
            });
            var error = (await act.Should().ThrowAsync<AblyException>()).Which.ErrorInfo;

            // DEVIATION: 40000, not the 40013 of spec PR 607 — see deviations.md
            error.Code.Should().Be(40000);
            ((int?)error.StatusCode).Should().Be(400);

            capturedRequests.Should().HaveCount(0);

            // MPD3d — a remove whose data is null is sent, without data or encoding
            // NOTE: JSON null is JValue.CreateNull() in this SDK; a C# null is absent data, which a remove also allows
            await channel.PatchMessageAsync(new Message
            {
                Serial = "s1",
                Patches = new MessagePatches
                {
                    Data = new List<MessagePatchDataOperation> { new MessagePatchDataOperation { Op = "remove", Path = "/a", Data = JValue.CreateNull() } },
                },
            });
            capturedRequests.Should().HaveCount(1);
            AssertJson(JObject.Parse(capturedRequests[0].BodyText)["patches"]["data"], @"[{ ""op"": ""remove"", ""path"": ""/a"" }]");
        }

        // UTS: rest/unit/RSL15a/patch-serial-required-0
        [UtsFact]
        [Trait("spec", "RSL15a")]
        public async Task RSL15a_PatchSerialRequired()
        {
            // Setup
            var capturedRequests = new CaptureList<PendingHttpRequest>();
            InstallCapturingMock(capturedRequests);

            var client = Rest(new ClientOptions { Key = "appId.keyId:keySecret" });
            var channel = client.Channels.Get("test-RSL15a-patch-" + Guid.NewGuid().ToString("N"));

            // Test Steps and Assertions
            Func<Task> act = () => channel.PatchMessageAsync(new Message
            {
                Patches = new MessagePatches
                {
                    Data = new List<MessagePatchDataOperation> { new MessagePatchDataOperation { Op = "append", Path = "/text", Data = "x" } },
                },
            });
            var error = (await act.Should().ThrowAsync<AblyException>()).Which.ErrorInfo;
            error.Code.Should().Be(40003);

            capturedRequests.Should().HaveCount(0);
        }
    }
}
