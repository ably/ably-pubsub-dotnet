// RealtimeChannel PatchMessage Tests (RTL32, RTL32b, RTL32b1, RTL32d, RTL32f, RTL32g, MPD3, MPD3e, MPD4, TM2v, TM9)
// Derived from uts/realtime/unit/channels/channel_patch_message.md
// at ably/specification@4c7a9554f95efb90168a3ae6f825efcac66d8177
// Tier: unit
// Disclosures: the spec's MockWebSocketClient(...)/webSocketClient: option is the standard MockWebSocket + InstallMock; the ACK res field is built in its wire form (an array of PublishResult), the spec writes a single object

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Ably.PubSub.Encryption;
using Ably.PubSub.Realtime;
using Ably.PubSub.Tests.Uts.Infra;
using Ably.PubSub.Tests.Uts.Infra.Unit;
using Ably.PubSub.Types;
using FluentAssertions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;

namespace Ably.PubSub.Tests.Uts.RealtimeTests.Unit
{
    [Trait("uts", "unit")]
    public class ChannelPatchMessageTests : UtsUnitTestBase
    {
        public ChannelPatchMessageTests(ITestOutputHelper output)
            : base(output)
        {
        }

        // The spec's mock for the sending tests: CONNECTED on connect, every client message captured, and an ACK with
        // res: { "serials": ["version-serial-1"] } for MESSAGE
        // NOTE: the ACK res field is built in the wire form, an array of PublishResult ({ "serials": [...] }); the spec writes it as one object
        private void InstallAckingMock(CaptureList<ProtocolMessage> capturedMessages)
        {
            MockWebSocket mockWs = null;
            mockWs = new MockWebSocket(
                onConnectionAttempt: conn => conn.RespondWithSuccess(ProtocolMessages.ConnectedMessage()),
                onMessageFromClient: msg =>
                {
                    capturedMessages.Add(msg);
                    if (msg.Action == ProtocolMessage.MessageAction.Message)
                    {
                        var ack = ProtocolMessages.AckMessage(msg.MsgSerial, 1);
                        ack["res"] = new JArray(new JObject { ["serials"] = new JArray("version-serial-1") });
                        mockWs.ActiveConnection.SendToClient(ack);
                    }
                });
            InstallMock(mockWs);
        }

        // The spec's mock for the receiving tests: CONNECTED on connect, ATTACHED for ATTACH
        private MockWebSocket InstallAttachingMock(string channelName)
        {
            MockWebSocket mockWs = null;
            mockWs = new MockWebSocket(
                onConnectionAttempt: conn => conn.RespondWithSuccess(ProtocolMessages.ConnectedMessage()),
                onMessageFromClient: msg =>
                {
                    if (msg.Action == ProtocolMessage.MessageAction.Attach)
                    {
                        mockWs.ActiveConnection.SendToClient(ProtocolMessages.AttachedMessage(channelName));
                    }
                });
            InstallMock(mockWs);
            return mockWs;
        }

        private static ProtocolMessage FindMessageProtocolMessage(CaptureList<ProtocolMessage> capturedMessages)
        {
            ProtocolMessage messagePm = null;
            foreach (var pm in capturedMessages.Snapshot())
            {
                if (pm.Action == ProtocolMessage.MessageAction.Message)
                {
                    messagePm = pm;
                }
            }

            return messagePm;
        }

        private static void AssertJson(object actual, string expectedJson)
        {
            var expected = JToken.Parse(expectedJson);
            JToken.DeepEquals(actual as JToken, expected).Should().BeTrue("expected {0} but was {1}", expected.ToString(Formatting.None), (actual as JToken)?.ToString(Formatting.None) ?? actual?.ToString() ?? "null");
        }

        // UTS: realtime/unit/RTL32b1/patch-message-action-0
        [UtsFact]
        [Trait("spec", "RTL32b1")]
        public async Task RTL32b1_PatchMessageAction()
        {
            // Setup
            var channelName = "test-RTL32-patch-" + Guid.NewGuid().ToString("N");
            var capturedMessages = new CaptureList<ProtocolMessage>();
            InstallAckingMock(capturedMessages);

            var client = Realtime(new ClientOptions { Key = "appId.keyId:keySecret", AutoConnect = false, UseBinaryProtocol = false });
            var channel = client.Channels.Get(channelName);

            // Test Steps
            client.Connect();
            await UtsWait.AwaitConnectionState(client.Connection, ConnectionState.Connected);

            var result = await channel.PatchMessageAsync(
                new Message
                {
                    Serial = "msg-serial-1",
                    Patches = new MessagePatches
                    {
                        Data = new List<MessagePatchDataOperation>
                        {
                            new MessagePatchDataOperation { Op = "append", Path = "/text", Data = "lo" },
                        },
                        Extras = new MessagePatchExtras
                        {
                            Headers = new List<MessagePatchHeaderOperation>
                            {
                                new MessagePatchHeaderOperation { Op = "set", Key = "status", Value = "complete" },
                            },
                        },
                    },
                });
            result.IsSuccess.Should().BeTrue("AWAIT channel.patchMessage() succeeds ({0})", result.Error?.Message);

            // Assertions
            var messagePm = FindMessageProtocolMessage(capturedMessages);
            messagePm.Should().NotBeNull();

            messagePm.Channel.Should().Be(channelName);
            messagePm.Messages.Should().HaveCount(1);

            var msg = JObject.Parse(JsonHelper.Serialize(messagePm.Messages[0]));
            ((int)msg["action"]).Should().Be(6); // MESSAGE_PATCH numeric value
            ((string)msg["serial"]).Should().Be("msg-serial-1");
            AssertJson(msg["patches"]["data"], @"[{ ""op"": ""append"", ""path"": ""/text"", ""data"": ""lo"" }]");
            AssertJson(msg["patches"]["extras"]["headers"], @"[{ ""op"": ""set"", ""key"": ""status"", ""value"": ""complete"" }]");

            // ASSERT result IS UpdateDeleteResult: guaranteed by the declared type Result<UpdateDeleteResult>
            result.Value.Should().NotBeNull();
            result.Value.VersionSerial.Should().Be("version-serial-1");

            // The patch was sent without attaching the channel
            capturedMessages.Snapshot().Should().NotContain(pm => pm.Action == ProtocolMessage.MessageAction.Attach);
            channel.State.Should().Be(ChannelState.Initialized);
            await CloseClient(client);
        }

        // UTS: realtime/unit/RTL32f/patch-values-encoded-0
        [UtsFact]
        [Trait("spec", "RTL32f")]
        public async Task RTL32f_PatchValuesEncoded()
        {
            // Setup
            var channelName = "test-RTL32f-" + Guid.NewGuid().ToString("N");
            var capturedMessages = new CaptureList<ProtocolMessage>();
            InstallAckingMock(capturedMessages);

            var client = Realtime(new ClientOptions { Key = "appId.keyId:keySecret", AutoConnect = false, UseBinaryProtocol = false });
            var channel = client.Channels.Get(channelName);

            // Test Steps
            client.Connect();
            await UtsWait.AwaitConnectionState(client.Connection, ConnectionState.Connected);

            var result = await channel.PatchMessageAsync(
                new Message
                {
                    Serial = "s1",
                    Patches = new MessagePatches
                    {
                        Data = new List<MessagePatchDataOperation>
                        {
                            new MessagePatchDataOperation { Op = "set", Path = "/obj", Data = new JObject { ["b"] = 1 } },
                            new MessagePatchDataOperation { Op = "set", Path = "/name", Data = "text" },
                            new MessagePatchDataOperation { Op = "set", Path = "/done", Data = true },
                            new MessagePatchDataOperation { Op = "append", Data = Convert.FromBase64String("AQI=") },
                        },
                    },
                });
            result.IsSuccess.Should().BeTrue("AWAIT channel.patchMessage() succeeds ({0})", result.Error?.Message);

            // Assertions
            var messagePm = FindMessageProtocolMessage(capturedMessages);

            var ops = JObject.Parse(JsonHelper.Serialize(messagePm.Messages[0]))["patches"]["data"];
            AssertJson(JToken.Parse((string)ops[0]["data"]), @"{ ""b"": 1 }");
            ((string)ops[0]["encoding"]).Should().Be("json");
            AssertJson(ops[1], @"{ ""op"": ""set"", ""path"": ""/name"", ""data"": ""text"" }");
            ((string)ops[2]["data"]).Should().Be("true");
            ((string)ops[2]["encoding"]).Should().Be("json");
            AssertJson(ops[3], @"{ ""op"": ""append"", ""data"": ""AQI="", ""encoding"": ""base64"" }");
            await CloseClient(client);
        }

        // UTS: realtime/unit/RTL32g/patch-encrypted-channel-rejected-0
        [UtsFact]
        [Trait("spec", "RTL32g")]
        public async Task RTL32g_PatchEncryptedChannelRejected()
        {
            // Setup
            var capturedMessages = new CaptureList<ProtocolMessage>();
            var mockWs = new MockWebSocket(
                onConnectionAttempt: conn => conn.RespondWithSuccess(ProtocolMessages.ConnectedMessage()),
                onMessageFromClient: msg => capturedMessages.Add(msg));
            InstallMock(mockWs);

            var client = Realtime(new ClientOptions { Key = "appId.keyId:keySecret", AutoConnect = false });
            var channel = client.Channels.Get(
                "test-RTL32g-" + Guid.NewGuid().ToString("N"),
                new ChannelOptions(new CipherParams("aes", Convert.FromBase64String("WUP6u0K7MXI5Zeo0VppPwg=="), CipherMode.CBC)));

            // Test Steps and Assertions
            client.Connect();
            await UtsWait.AwaitConnectionState(client.Connection, ConnectionState.Connected);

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

            capturedMessages.Snapshot().Should().NotContain(pm => pm.Action == ProtocolMessage.MessageAction.Message);
            await CloseClient(client);
        }

        // UTS: realtime/unit/MPD4/patch-received-decoded-0
        [UtsFact]
        [Trait("spec", "MPD4")]
        public async Task MPD4_PatchReceivedDecoded()
        {
            // Setup
            var channelName = "test-MPD4-" + Guid.NewGuid().ToString("N");
            var mockWs = InstallAttachingMock(channelName);

            var client = Realtime(new ClientOptions { Key = "appId.keyId:keySecret", AutoConnect = false, UseBinaryProtocol = false });
            var channel = client.Channels.Get(channelName);
            var received = new CaptureList<Message>();

            // Test Steps
            client.Connect();
            await UtsWait.AwaitConnectionState(client.Connection, ConnectionState.Connected);

            // NOTE: Subscribe returns nothing to await; it attaches implicitly, so AWAIT channel.subscribe(...) waits for ATTACHED
            channel.Subscribe(msg => received.Add(msg));
            await UtsWait.AwaitChannelState(channel, ChannelState.Attached);

            mockWs.ActiveConnection.SendToClient(ProtocolMessages.MessageProtocolMessage(
                channelName,
                JArray.Parse(@"[{
                  'action': 6,
                  'serial': 'msg-serial-1',
                  'version': { 'serial': 'version-serial-2', 'timestamp': 1700000002000 },
                  'patches': {
                    'data': [
                      { 'op': 'set', 'path': '/a', 'data': '{""b"":1}', 'encoding': 'json' },
                      { 'op': 'set', 'path': '/c', 'data': 'plain' },
                      { 'op': 'append', 'path': '/d', 'data': 'text' }
                    ],
                    'extras': { 'headers': [{ 'op': 'set', 'key': 'status', 'value': 'complete' }] }
                  }
                }]"),
                new Dictionary<string, JToken> { ["id"] = "conn:0", ["timestamp"] = 1700000002000L }));
            await UtsWait.PollUntil(() => received.Count == 1, description: "received.length == 1");

            // Assertions
            var msg = received[0];
            msg.Action.Should().Be(MessageAction.MessagePatch);
            msg.Serial.Should().Be("msg-serial-1");
            msg.Version.Serial.Should().Be("version-serial-2");

            var ops = msg.Patches.Data;
            ops.Should().HaveCount(3);

            // MPD4 — JSON value is decoded
            ops[0].Op.Should().Be("set");
            ops[0].Path.Should().Be("/a");
            AssertJson(ops[0].Data, @"{ ""b"": 1 }");
            string.IsNullOrEmpty(ops[0].Encoding).Should().BeTrue();

            // MPD4 — a string without an encoding is left as it is
            ops[1].Data.Should().Be("plain");
            string.IsNullOrEmpty(ops[1].Encoding).Should().BeTrue();

            ops[2].Data.Should().Be("text");
            string.IsNullOrEmpty(ops[2].Encoding).Should().BeTrue();

            msg.Patches.Extras.Headers[0].Op.Should().Be("set");
            msg.Patches.Extras.Headers[0].Key.Should().Be("status");
            msg.Patches.Extras.Headers[0].Value.Should().Be("complete");
            await CloseClient(client);
        }

        // UTS: realtime/unit/TM9/subscriber-applies-patch-0
        [UtsFact]
        [Trait("spec", "TM9")]
        public async Task TM9_SubscriberAppliesPatch()
        {
            // Setup
            var channelName = "test-TM9-subscriber-" + Guid.NewGuid().ToString("N");
            var mockWs = InstallAttachingMock(channelName);

            var client = Realtime(new ClientOptions { Key = "appId.keyId:keySecret", AutoConnect = false, UseBinaryProtocol = false });
            var channel = client.Channels.Get(channelName);

            Message patchedMessage = null;
            var patchesApplied = 0;

            // Test Steps
            client.Connect();
            await UtsWait.AwaitConnectionState(client.Connection, ConnectionState.Connected);

            // NOTE: Subscribe returns nothing to await; it attaches implicitly, so AWAIT channel.subscribe(...) waits for ATTACHED
            channel.Subscribe(msg =>
            {
                if (msg.Action == MessageAction.MessageCreate)
                {
                    patchedMessage = msg;
                }
                else if (msg.Action == MessageAction.MessagePatch)
                {
                    patchedMessage = Message.ApplyPatch(patchedMessage, msg);
                    Interlocked.Increment(ref patchesApplied);
                }
            });
            await UtsWait.AwaitChannelState(channel, ChannelState.Attached);

            void SendMessage(string msgSerial, JObject wireMessage)
            {
                mockWs.ActiveConnection.SendToClient(ProtocolMessages.MessageProtocolMessage(
                    channelName,
                    new JArray(wireMessage),
                    new Dictionary<string, JToken> { ["id"] = "conn:" + msgSerial, ["timestamp"] = 1700000000000L }));
            }

            SendMessage("0", JObject.Parse(@"{
              'action': 0,
              'serial': 'msg-serial-1',
              'clientId': 'author',
              'name': 'reply',
              'data': '{""text"":""Hel"",""toolCalls"":[]}',
              'encoding': 'json'
            }"));
            SendMessage("1", JObject.Parse(@"{
              'action': 6,
              'serial': 'msg-serial-1',
              'clientId': 'patcher',
              'version': { 'serial': 'version-serial-2', 'timestamp': 1700000001000 },
              'patches': { 'data': [{ 'op': 'append', 'path': '/text', 'data': 'lo' }] }
            }"));
            SendMessage("2", JObject.Parse(@"{
              'action': 6,
              'serial': 'msg-serial-1',
              'version': { 'serial': 'version-serial-3', 'timestamp': 1700000002000 },
              'patches': {
                'data': [{ 'op': 'set', 'path': '/toolCalls/-', 'data': '{""name"":""search""}', 'encoding': 'json' }],
                'extras': { 'headers': [{ 'op': 'set', 'key': 'status', 'value': 'complete' }] }
              }
            }"));
            await UtsWait.PollUntil(() => Volatile.Read(ref patchesApplied) == 2, description: "patches_applied == 2");

            // Assertions
            patchedMessage.Action.Should().Be(MessageAction.MessageUpdate);
            patchedMessage.Serial.Should().Be("msg-serial-1");
            patchedMessage.Version.Serial.Should().Be("version-serial-3");
            AssertJson(patchedMessage.Data, @"{ ""text"": ""Hello"", ""toolCalls"": [{ ""name"": ""search"" }] }");
            AssertJson(patchedMessage.Extras.ToJson()["headers"], @"{ ""status"": ""complete"" }");

            // Kept from the MESSAGE_CREATE, not taken from the patches
            patchedMessage.ClientId.Should().Be("author");
            patchedMessage.Name.Should().Be("reply");
            await CloseClient(client);
        }
    }
}
