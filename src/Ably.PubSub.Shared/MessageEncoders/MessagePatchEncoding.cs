using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Ably.PubSub.MessageEncoders
{
    /// <summary>
    /// Encodes the data of the operations of a message's <see cref="MessagePatches"/> for sending (MPD3), and decodes them
    /// on receipt (MPD4).
    /// </summary>
    internal static class MessagePatchEncoding
    {
        private const string JsonEncoding = "json";
        private const string Base64Encoding = "base64";

        // MPD4 - the data of an operation is decoded as a message's data is, but is never delta-decoded.
        private static readonly List<MessageEncoder> DecodeEncoders = new List<MessageEncoder>
        {
            new JsonEncoder(parseDates: false), new Utf8Encoder(), new CipherEncoder(), new Base64Encoder(),
        };

        /// <summary>
        /// Checks that a patch can be sent on a channel with the given options (RSL15h, RTL32g, MPD3b).
        /// </summary>
        /// <param name="patch">the message to send, whose action is <see cref="MessageAction.MessagePatch"/>.</param>
        /// <param name="options">the options of the channel it is sent on.</param>
        /// <returns><c>null</c> if the patch can be sent, else the error to fail with (40000, 400).</returns>
        internal static ErrorInfo ValidateForSending(Message patch, ChannelOptions options)
        {
            // RSL15h, RTL32g - patches cannot be encrypted. CipherParams always holds defaults, so only Encrypted says
            // whether the channel has a cipher.
            if (options != null && options.Encrypted)
            {
                return BadRequest("A message cannot be patched on a channel with a cipher, as patches cannot be encrypted");
            }

            // MPD3b
            var operations = patch.Patches?.Data ?? Enumerable.Empty<MessagePatchDataOperation>();
            var index = 0;
            foreach (var operation in operations)
            {
                if (operation != null)
                {
                    var encoding = operation.Encoding;
                    if (encoding.IsNotEmpty() && encoding != JsonEncoding)
                    {
                        return BadRequest($"The encoding of patches.data[{index}] must be absent or 'json', not '{encoding}'");
                    }

                    if (operation.Data is byte[] && (operation.Path.IsNotEmpty() || encoding == JsonEncoding))
                    {
                        return BadRequest($"patches.data[{index}] has binary data, which is allowed only for an operation without a path or an encoding");
                    }
                }

                index++;
            }

            return null;
        }

        /// <summary>
        /// Encodes the data of each operation of the message's patches in place (MPD3). The message must be a copy whose
        /// operations are not the caller's (see <see cref="MessagePatches.Copy"/>). Encoding an operation twice leaves it
        /// as the first encoding left it.
        /// </summary>
        /// <param name="message">the message to send.</param>
        internal static void EncodeForSending(Message message)
        {
            var operations = message.Patches?.Data;
            if (operations == null)
            {
                return;
            }

            foreach (var operation in operations.Where(x => x != null))
            {
                switch (operation.Data)
                {
                    // MPD3d
                    case null:
                        operation.Encoding = null;
                        break;

                    // MPD3a
                    case string _:
                        break;

                    // MPD3e - the JSON protocol sends binary as Base64.
                    case byte[] bytes:
                        operation.Data = Convert.ToBase64String(bytes);
                        operation.Encoding = operation.Encoding.IsEmpty() ? Base64Encoding : operation.Encoding + "/" + Base64Encoding;
                        break;

                    // MPD3c - every other value, a number, boolean or null included, is sent as JSON text.
                    default:
                        operation.Data = JsonHelper.Serialize(operation.Data);
                        operation.Encoding = JsonEncoding;
                        break;
                }
            }
        }

        /// <summary>
        /// Decodes the data of each operation of a received message's patches in place (MPD4). An operation whose data
        /// cannot be decoded keeps the rest of its encoding (RSL6b) and does not fail the message.
        /// </summary>
        /// <param name="message">the received message.</param>
        /// <param name="options">the options of the channel it was received on.</param>
        /// <param name="logger">a logger for operations that cannot be decoded.</param>
        internal static void DecodeReceived(Message message, ChannelOptions options, ILogger logger)
        {
            var operations = message.Patches?.Data;
            if (operations == null)
            {
                return;
            }

            foreach (var operation in operations.Where(x => x != null && x.Encoding.IsNotEmpty()))
            {
                // A context of its own, so the data of an operation is never the base payload of a delta (MPD4).
                Result result;
                try
                {
                    result = MessageHandler.DecodePayload(operation, new DecodingContext(options), DecodeEncoders);
                }
                catch (Exception ex)
                {
                    // Malformed wire data (such as a JSON object with an encoding) is left as received.
                    result = Result.Fail(new ErrorInfo(ex.Message));
                }

                if (result.IsFailure)
                {
                    logger?.Warning($"Unable to decode the data of a patch operation of message {message.Id}: {result.Error?.Message}");
                }
            }
        }

        private static ErrorInfo BadRequest(string reason)
        {
            return new ErrorInfo(reason, ErrorCodes.BadRequest, HttpStatusCode.BadRequest);
        }
    }
}
