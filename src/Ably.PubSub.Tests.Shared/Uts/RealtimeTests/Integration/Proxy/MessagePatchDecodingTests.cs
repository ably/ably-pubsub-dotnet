// Message Patch Decoding — Proxy Integration Tests (MPD4, TM2v)
// Derived from uts/realtime/integration/proxy/message_patch_decoding.md
// at ably/specification@4c7a9554f95efb90168a3ae6f825efcac66d8177
// Tier: proxy
// Unit spec: uts/rest/unit/types/message_patch_types.md, uts/rest/unit/types/message_apply_patch.md
// Disclosures: infra stand-in: one sandbox app per collection, not per spec file (SandboxAppFixture); token auth via SandboxTokenCallback (basic auth needs TLS; the proxy hop is plain)

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Ably.PubSub.Realtime;
using Ably.PubSub.Tests.Uts.Infra;
using Ably.PubSub.Tests.Uts.Infra.Integration;
using Ably.PubSub.Tests.Uts.Infra.Integration.Proxy;
using Ably.PubSub.Tests.Uts.Infra.Unit;
using Ably.PubSub.Types;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;

namespace Ably.PubSub.Tests.Uts.RealtimeTests.Integration.Proxy
{
    /// <summary>Proxy integration test against the Ably Sandbox endpoint. Uses the programmable uts-proxy to inject transport-level faults while the SDK communicates with the real Ably backend. See uts/docs/proxy.md for proxy infrastructure details.</summary>
    [Collection(UtsProxyCollection.Name)]
    [Trait("uts", "proxy")]
    [Trait("type", "integration")]
    public class MessagePatchDecodingTests : UtsProxyTestBase
    {
        private const int TestTimeoutMs = 60000;

        public MessagePatchDecodingTests(SandboxAppFixture fixture, ITestOutputHelper output)
            : base(fixture, output)
        {
        }

        // UTS: realtime/proxy/MPD4/unknown-operation-kept-0
        [Fact(Timeout = TestTimeoutMs)]
        [Trait("spec", "MPD4")]
        public async Task MPD4_UnknownOperationKept()
        {
            // Setup
            var channelName = "message-patch-unknown-op-" + RandomId();

            // A clean passthrough session: the patch is injected imperatively once attached
            var session = await CreateProxySession();

            var client = ProxyRealtime(session, new ClientOptions
            {
                Key = ApiKey,
                UseBinaryProtocol = false,
                AutoConnect = false,
            });

            // Test Steps
            client.Connect();
            await AwaitConnectionState(client.Connection, ConnectionState.Connected, TimeSpan.FromSeconds(15));

            var channel = client.Channels.Get(channelName);
            var received = new CaptureList<Message>();
            channel.Subscribe(msg => received.Add(msg));
            AssertSucceeded(await channel.AttachAsync(), "channel.attach()");

            var channelStateChanges = UtsRecord.ChannelStateChanges(channel);

            // Inject a MESSAGE_PATCH with an operation whose op is unknown
            await session.TriggerActionAsync(ProxyRules.InjectToClient(JObject.Parse(@"{
              'action': 15,
              'channel': '" + channelName + @"',
              'id': 'injected:0',
              'timestamp': 1700000000000,
              'messages': [{
                'action': 6,
                'serial': 'msg-serial-1',
                'version': { 'serial': 'version-serial-2', 'timestamp': 1700000000000 },
                'patches': {
                  'data': [
                    { 'op': 'append', 'path': '/text', 'data': 'lo' },
                    { 'op': 'move', 'path': '/a' }
                  ]
                }
              }]
            }")));

            await UtsWait.PollUntil(
                () => received.Count >= 1,
                timeout: TimeSpan.FromSeconds(10),
                interval: TimeSpan.FromMilliseconds(500),
                description: "the injected patch was received");

            // A real message published afterwards still arrives, so the channel is still working
            AssertSucceeded(await channel.PublishAsync("after", "still-working"), "channel.publish()");

            await UtsWait.PollUntil(
                () => received.Count >= 2,
                timeout: TimeSpan.FromSeconds(10),
                interval: TimeSpan.FromMilliseconds(500),
                description: "the message published afterwards was received");

            // Assertions
            // The patch was delivered with both of its operations, in order
            var patch = received[0];
            patch.Action.Should().Be(MessageAction.MessagePatch);
            patch.Serial.Should().Be("msg-serial-1");
            patch.Version.Serial.Should().Be("version-serial-2");

            var ops = patch.Patches.Data;
            ops.Should().HaveCount(2);
            ops[0].Op.Should().Be("append");
            ops[0].Path.Should().Be("/text");
            ops[0].Data.Should().Be("lo");

            // The unknown operation is kept as received
            ops[1].Op.Should().Be("move");
            ops[1].Path.Should().Be("/a");
            ops[1].Data.Should().BeNull();
            ops[1].Encoding.Should().BeNull();

            // The message published afterwards arrived
            received[1].Name.Should().Be("after");
            received[1].Data.Should().Be("still-working");

            // Neither the channel nor the connection changed state or failed
            channelStateChanges.Snapshot().Should().HaveCount(0);
            channel.State.Should().Be(ChannelState.Attached);
            channel.ErrorReason.Should().BeNull();
            client.Connection.State.Should().Be(ConnectionState.Connected);
        }
    }
}
