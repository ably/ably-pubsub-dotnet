using System.Collections.Generic;
using Ably.PubSub.MessageEncoders;
using Ably.PubSub.Types;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Ably.PubSub.Tests.Types
{
    // A received patch value is the value the publisher supplied (MPD4): strings that look like
    // dates stay strings, and are never read as DateTime by the JSON reader.
    public class MessagePatchDateStringSpecs
    {
        private const string DateText = "2024-01-01T00:00:00.000Z";

        // Wire JSON is written as text, not built with JObject.Parse, which would itself read the dates as DateTime.
        private static string PatchWire(string operationsJson) =>
            "{\"serial\":\"s1\",\"timestamp\":1,\"action\":6,\"version\":{\"serial\":\"v2\",\"timestamp\":2},\"patches\":{\"data\":[" + operationsJson + "]}}";

        private static Message ReceivePatch(string operationsJson)
        {
            var messages = JsonHelper.Deserialize<List<Message>>("[" + PatchWire(operationsJson) + "]");
            var protocolMessage = new ProtocolMessage { Id = "pm:1", ConnectionId = "conn" };
            var handler = new MessageHandler(DefaultLogger.LoggerInstance, Protocol.Json);
            handler.DecodeMessages(protocolMessage, messages, new DecodingContext()).IsSuccess.Should().BeTrue();
            return messages[0];
        }

        [Fact]
        public void ReceivedStringData_ThatLooksLikeADate_StaysAString()
        {
            var patch = ReceivePatch("{\"op\":\"append\",\"path\":\"/text\",\"data\":\"" + DateText + "\"}");

            patch.Patches.Data[0].Data.Should().Be(DateText);
        }

        [Fact]
        public void ReceivedJsonData_WithADateLikeMember_KeepsItAsAString()
        {
            var patch = ReceivePatch("{\"op\":\"set\",\"path\":\"/obj\",\"data\":\"{\\\"at\\\":\\\"" + DateText + "\\\"}\",\"encoding\":\"json\"}");

            var data = patch.Patches.Data[0].Data.Should().BeOfType<JObject>().Subject;
            data["at"].Type.Should().Be(JTokenType.String);
            ((string)data["at"]).Should().Be(DateText);
        }

        [Fact]
        public void FromEncoded_ReadsDateLikePatchValuesAsStrings()
        {
            var patch = Message.FromEncoded(PatchWire("{\"op\":\"append\",\"path\":\"/text\",\"data\":\"" + DateText + "\"}"));

            patch.Patches.Data[0].Data.Should().Be(DateText);
        }

        [Fact]
        public void ApplyPatch_AppendsADateLikeString()
        {
            var message = Message.FromEncoded("{\"serial\":\"s1\",\"timestamp\":1,\"data\":\"{\\\"text\\\":\\\"at \\\"}\"}");
            var patch = ReceivePatch("{\"op\":\"append\",\"path\":\"/text\",\"data\":\"" + DateText + "\"}");

            var patched = Message.ApplyPatch(message, patch);

            ((string)patched.Data).Should().Be("{\"text\":\"at " + DateText + "\"}");
        }

        [Fact]
        public void ApplyPatch_SetsAJsonValueWithADateLikeMember_WithoutChangingIt()
        {
            var message = Message.FromEncoded("{\"serial\":\"s1\",\"timestamp\":1,\"data\":\"{}\"}");
            var patch = ReceivePatch("{\"op\":\"set\",\"path\":\"/obj\",\"data\":\"{\\\"at\\\":\\\"" + DateText + "\\\"}\",\"encoding\":\"json\"}");

            var patched = Message.ApplyPatch(message, patch);

            ((string)patched.Data).Should().Be("{\"obj\":{\"at\":\"" + DateText + "\"}}");
        }
    }
}
