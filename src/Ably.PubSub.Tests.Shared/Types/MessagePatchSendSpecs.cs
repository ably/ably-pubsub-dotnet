using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Ably.PubSub.MessageEncoders;
using Ably.PubSub.Realtime;
using Ably.PubSub.Tests.Uts.Infra;
using Ably.PubSub.Tests.Uts.Infra.Unit;
using Ably.PubSub.Types;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;

namespace Ably.PubSub.Tests.Types
{
    // Sending and receiving patches: the caller's operations are never changed by sending (RSL15c, RTL32c, MPD3),
    // operations that cannot be sent are refused on realtime too (MPD3f), a received set-to-null stays a set to JSON
    // null (MPD4), and JSON-text data has no depth limit (TM9f5).
    public class MessagePatchSendSpecs : UtsUnitTestBase
    {
        private static readonly byte[] Bytes = { 1, 2, 3 };

        public MessagePatchSendSpecs(ITestOutputHelper output)
            : base(output)
        {
        }

        // One operation each holding a JObject, an int and a byte[], all values that sending encodes (MPD3c, MPD3e).
        private static Message CallerPatch(JObject value) => new Message
        {
            Serial = "s1",
            Patches = new MessagePatches
            {
                Data = new List<MessagePatchDataOperation>
                {
                    new MessagePatchDataOperation { Op = "set", Path = "/obj", Data = value },
                    new MessagePatchDataOperation { Op = "set", Path = "/n", Data = 5 },
                    new MessagePatchDataOperation { Op = "set", Data = Bytes },
                },
            },
        };

        private static void AssertUnchanged(Message message, JObject value)
        {
            var operations = message.Patches.Data;
            operations[0].Data.Should().BeSameAs(value);
            JToken.DeepEquals(value, new JObject { ["b"] = 1 }).Should().BeTrue();
            operations[1].Data.Should().Be(5);
            operations[2].Data.Should().BeSameAs(Bytes);
            ((byte[])operations[2].Data).Should().Equal(1, 2, 3);
            operations.Should().OnlyContain(x => x.Encoding == null);
        }

        private MockWebSocket InstallAckingMock(CaptureList<ProtocolMessage> capturedMessages)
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
                        ack["res"] = new JArray(new JObject { ["serials"] = new JArray("vs1") });
                        mockWs.ActiveConnection.SendToClient(ack);
                    }
                });
            InstallMock(mockWs);
            return mockWs;
        }

        private static JToken SentPatches(ProtocolMessage protocolMessage) =>
            JObject.Parse(JsonHelper.Serialize(protocolMessage.Messages[0]))["patches"];

        [UtsFact]
        public async Task RestPatchMessage_DoesNotChangeTheCallersOperations()
        {
            var capturedRequests = new CaptureList<PendingHttpRequest>();
            InstallMock(new MockHttpClient(
                onConnectionAttempt: conn => conn.RespondWithSuccess(),
                onRequest: req =>
                {
                    capturedRequests.Add(req);
                    req.RespondWith(200, new JObject { ["versionSerial"] = "vs1" });
                }));
            var channel = Rest(new ClientOptions { Key = ValidKey, UseBinaryProtocol = false }).Channels.Get("patch-" + Guid.NewGuid().ToString("N"));
            var value = new JObject { ["b"] = 1 };
            var message = CallerPatch(value);

            await channel.PatchMessageAsync(message);
            await channel.PatchMessageAsync(message);

            AssertUnchanged(message, value);
            capturedRequests.Should().HaveCount(2);
            var first = JObject.Parse(capturedRequests[0].BodyText)["patches"];
            var second = JObject.Parse(capturedRequests[1].BodyText)["patches"];
            JToken.DeepEquals(first, second).Should().BeTrue("both requests send the same patches, but were {0} and {1}", first, second);
            ((string)first["data"][2]["data"]).Should().Be("AQID");
        }

        [UtsFact]
        public async Task RealtimePatchMessage_DoesNotChangeTheCallersOperations()
        {
            var capturedMessages = new CaptureList<ProtocolMessage>();
            InstallAckingMock(capturedMessages);
            var client = Realtime(new ClientOptions { Key = ValidKey, AutoConnect = false, UseBinaryProtocol = false });
            var channel = client.Channels.Get("patch-" + Guid.NewGuid().ToString("N"));
            client.Connect();
            await UtsWait.AwaitConnectionState(client.Connection, ConnectionState.Connected);
            var value = new JObject { ["b"] = 1 };
            var message = CallerPatch(value);

            (await channel.PatchMessageAsync(message)).IsSuccess.Should().BeTrue();
            (await channel.PatchMessageAsync(message)).IsSuccess.Should().BeTrue();

            AssertUnchanged(message, value);
            var sent = capturedMessages.Snapshot().Where(x => x.Action == ProtocolMessage.MessageAction.Message).ToList();
            sent.Should().HaveCount(2);
            JToken.DeepEquals(SentPatches(sent[0]), SentPatches(sent[1])).Should().BeTrue();
            await CloseClient(client);
        }

        // MPD3f2 on realtime: an append whose data is not a string or binary fails without sending a message.
        [UtsFact]
        public async Task RealtimePatchMessage_RefusesAnOperationThatCannotBeSent()
        {
            var capturedMessages = new CaptureList<ProtocolMessage>();
            InstallAckingMock(capturedMessages);
            var client = Realtime(new ClientOptions { Key = ValidKey, AutoConnect = false, UseBinaryProtocol = false });
            var channel = client.Channels.Get("patch-" + Guid.NewGuid().ToString("N"));
            client.Connect();
            await UtsWait.AwaitConnectionState(client.Connection, ConnectionState.Connected);

            Func<Task> act = () => channel.PatchMessageAsync(new Message
            {
                Serial = "s1",
                Patches = new MessagePatches
                {
                    Data = new List<MessagePatchDataOperation> { new MessagePatchDataOperation { Op = "append", Path = "/count", Data = 1 } },
                },
            });

            var error = (await act.Should().ThrowAsync<AblyException>()).Which.ErrorInfo;
            error.Code.Should().Be(40000);
            ((int?)error.StatusCode).Should().Be(400);
            capturedMessages.Snapshot().Should().NotContain(x => x.Action == ProtocolMessage.MessageAction.Message);
            await CloseClient(client);
        }

        // A received set to JSON null decodes to JSON null, not to no data, so it can be applied and sent again.
        [Fact]
        public void ReceivedSetToNull_StaysASetToJsonNull()
        {
            var messages = JsonHelper.Deserialize<List<Message>>(
                "[{\"serial\":\"s1\",\"timestamp\":1,\"action\":6,\"version\":{\"serial\":\"v2\",\"timestamp\":2}," +
                "\"patches\":{\"data\":[{\"op\":\"set\",\"path\":\"/a\",\"data\":\"null\",\"encoding\":\"json\"}]}}]");
            var handler = new MessageHandler(DefaultLogger.LoggerInstance, Protocol.Json);
            handler.DecodeMessages(new ProtocolMessage { Id = "pm:1", ConnectionId = "conn" }, messages, new DecodingContext()).IsSuccess.Should().BeTrue();
            var operation = messages[0].Patches.Data[0];

            operation.Data.Should().BeAssignableTo<JToken>().Which.Type.Should().Be(JTokenType.Null);
            string.IsNullOrEmpty(operation.Encoding).Should().BeTrue();

            var message = Message.FromEncoded("{\"serial\":\"s1\",\"timestamp\":1,\"data\":\"{\\\"a\\\":1}\"}");
            ((string)Message.ApplyPatch(message, messages[0]).Data).Should().Be("{\"a\":null}");
        }

        // JSON text deeper than Newtonsoft's default limit of 64 can be patched, and patched again.
        [Fact]
        public void ApplyPatch_PatchesDeepJsonTextTwice()
        {
            const int depth = 70;
            var deep = new string('[', depth) + new string(']', depth);
            JToken value = new JArray();
            for (var i = 1; i < depth; i++)
            {
                value = new JArray(value);
            }

            var message = Message.FromEncoded("{\"serial\":\"s1\",\"timestamp\":1,\"data\":\"{\\\"a\\\":0,\\\"b\\\":\\\"x\\\"}\"}");

            // A received json value arrives decoded (MPD4), so the patch holds the JSON value itself.
            var once = Message.ApplyPatch(message, Patch(new MessagePatchDataOperation { Op = "set", Path = "/a", Data = value }));
            var twice = Message.ApplyPatch(once, Patch(new MessagePatchDataOperation { Op = "append", Path = "/b", Data = "y" }));

            ((string)twice.Data).Should().Be("{\"a\":" + deep + ",\"b\":\"xy\"}");
        }

        [Fact]
        public void ApplyPatch_ToInvalidJsonText_SaysItIsNotValidJson()
        {
            var message = Message.FromEncoded("{\"serial\":\"s1\",\"timestamp\":1,\"data\":\"{\\\"a\\\":\"}");

            Action apply = () => Message.ApplyPatch(message, Patch(new MessagePatchDataOperation { Op = "set", Path = "/a", Data = "x" }));

            apply.Should().Throw<AblyException>().Which.ErrorInfo.Message.Should().Contain("not valid JSON");
        }

        // The server refuses all three forms (40000), so only a hand-built patch can carry one.
        [Theory]
        [InlineData("{\"op\":\"set\",\"path\":\"/a\"}")]
        [InlineData("{\"op\":\"set\",\"path\":\"/a\",\"data\":null}")]
        [InlineData("{\"op\":\"set\"}")]
        public void ApplyPatch_SetWithNoData_IsRefused(string operationJson)
        {
            var message = Message.FromEncoded("{\"serial\":\"s1\",\"timestamp\":1,\"data\":\"{\\\"a\\\":1}\",\"encoding\":\"json\"}");
            var patch = Message.FromEncoded("{\"action\":6,\"serial\":\"s1\",\"version\":{\"serial\":\"v2\"},\"patches\":{\"data\":[" + operationJson + "]}}");

            Action apply = () => Message.ApplyPatch(message, patch);

            var error = apply.Should().Throw<AblyException>().Which.ErrorInfo;
            error.Code.Should().Be(ErrorCodes.PatchOperationCannotBeApplied);
            error.Message.Should().Contain("requires data");
            ((JToken)message.Data).ToString(Newtonsoft.Json.Formatting.None).Should().Be("{\"a\":1}");
        }

        private static Message Patch(MessagePatchDataOperation operation) => new Message
        {
            Action = MessageAction.MessagePatch,
            Serial = "s1",
            Version = new MessageVersion { Serial = "v2" },
            Patches = new MessagePatches { Data = new List<MessagePatchDataOperation> { operation } },
        };
    }
}
