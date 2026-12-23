using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using Newtonsoft.Json.Linq;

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
        /// Checks that a patch can be sent on a channel with the given options (RSL15h, RTL32g, MPD3b, MPD3f).
        /// </summary>
        /// <param name="patch">the message to send, whose action is <see cref="MessageAction.MessagePatch"/>.</param>
        /// <param name="options">the options of the channel it is sent on.</param>
        /// <returns><c>null</c> if the patch can be sent, else the error to fail with: 40000 for a channel with a cipher, and 40039 for an operation that cannot be sent.</returns>
        internal static ErrorInfo ValidateForSending(Message patch, ChannelOptions options)
        {
            // RSL15h, RTL32g - patches cannot be encrypted. CipherParams always holds defaults, so only Encrypted says
            // whether the channel has a cipher.
            if (options != null && options.Encrypted)
            {
                return BadRequest("A message cannot be patched on a channel with a cipher, as patches cannot be encrypted");
            }

            // MPD3b, MPD3f
            var operations = patch.Patches?.Data ?? Enumerable.Empty<MessagePatchDataOperation>();
            var index = 0;
            foreach (var operation in operations)
            {
                if (operation != null)
                {
                    var encoding = operation.Encoding;
                    if (encoding.IsNotEmpty() && encoding != JsonEncoding)
                    {
                        return InvalidPatch($"The encoding of patches.data[{index}] must be absent or 'json', not '{encoding}'");
                    }

                    if (operation.Data is byte[] && (operation.Path.IsNotEmpty() || encoding == JsonEncoding))
                    {
                        return InvalidPatch($"patches.data[{index}] has binary data, which is allowed only for an operation without a path or an encoding");
                    }

                    var formError = CheckForm(operation);
                    if (formError != null)
                    {
                        return InvalidPatch($"patches.data[{index}] ({operation.Op} at '{operation.Path}') {formError}");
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
                // MPD3d - a remove is sent without data or encoding.
                if (operation.Op == MessagePatchDataOperation.Remove)
                {
                    operation.Data = null;
                    operation.Encoding = null;
                    continue;
                }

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
                var hadData = operation.Data != null;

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

                // JSON null decodes to a C# null, which means no data: keep it distinct, so a received set-to-null stays one.
                if (result.IsSuccess && hadData && operation.Data == null)
                {
                    operation.Data = JValue.CreateNull();
                }

                if (result.IsFailure)
                {
                    logger?.Warning($"Unable to decode the data of a patch operation of message {message.Id}: {result.Error?.Message}");
                }
            }
        }

        // MPD3f - an operation must have the form its op requires. Returns null if it does, else why not.
        private static string CheckForm(MessagePatchDataOperation operation)
        {
            switch (operation.Op)
            {
                // MPD3f1 - a C# null is absent data; JSON null is JValue.CreateNull().
                case MessagePatchDataOperation.Set:
                    return operation.Data == null ? "is a set without data" : null;

                // MPD3f2
                case MessagePatchDataOperation.Append:
                    if (!(operation.Data is string || operation.Data is byte[]))
                    {
                        return "is an append whose data is not a string or binary";
                    }

                    return operation.Encoding.IsNotEmpty() ? "is an append with an encoding" : null;

                // MPD3f3
                case MessagePatchDataOperation.Remove:
                    if (operation.Encoding.IsNotEmpty())
                    {
                        return "is a remove with an encoding";
                    }

                    var isNull = operation.Data == null || (operation.Data is JToken token && token.Type == JTokenType.Null);
                    return isNull ? null : "is a remove with data";

                // MPD3f4
                default:
                    return $"has an op, '{operation.Op}', that is not set, append or remove";
            }
        }

        private static ErrorInfo BadRequest(string reason)
        {
            return new ErrorInfo(reason, ErrorCodes.BadRequest, HttpStatusCode.BadRequest);
        }

        // MPD3b, MPD3f - an operation that cannot be sent.
        private static ErrorInfo InvalidPatch(string reason)
        {
            return new ErrorInfo(reason, ErrorCodes.InvalidMessagePatch, HttpStatusCode.BadRequest);
        }
    }
}
