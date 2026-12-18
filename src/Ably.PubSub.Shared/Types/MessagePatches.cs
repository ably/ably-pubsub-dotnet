using System.Collections.Generic;
using System.Linq;
using Ably.PubSub.Shared.CustomSerialisers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Ably.PubSub
{
    /// <summary>
    /// The changes that a message whose action is <see cref="MessageAction.MessagePatch"/> makes to a message (MPA1):
    /// values inside its JSON data, and individual fields of its extras. Each member is optional.
    /// Apply them to a copy of the message with <see cref="Message.ApplyPatch(Message, Message)"/>.
    /// </summary>
    public class MessagePatches
    {
        /// <summary>
        /// Operations that change the message's data, applied in order (MPA2a).
        /// </summary>
        [JsonProperty("data")]
        public List<MessagePatchDataOperation> Data { get; set; }

        /// <summary>
        /// Operations that change fields of the message's extras (MPA2b).
        /// </summary>
        [JsonProperty("extras")]
        public MessagePatchExtras Extras { get; set; }

        /// <inheritdoc/>
        public override bool Equals(object obj)
        {
            if (ReferenceEquals(this, obj))
            {
                return true;
            }

            if (obj == null || obj.GetType() != GetType())
            {
                return false;
            }

            return JToken.DeepEquals(ToJsonToken(this), ToJsonToken((MessagePatches)obj));
        }

        /// <inheritdoc/>
        public override int GetHashCode()
        {
            return new JTokenEqualityComparer().GetHashCode(ToJsonToken(this));
        }

        /// <summary>
        /// Copies the patches and their operations, so that encoding the copy for sending (MPD3) leaves the
        /// operations the caller supplied untouched. The values the operations hold are shared, not copied.
        /// </summary>
        internal MessagePatches Copy()
        {
            return new MessagePatches
            {
                Data = Data?.Select(x => x?.Copy()).ToList(),
                Extras = Extras?.Copy(),
            };
        }

        private static JToken ToJsonToken(MessagePatches patches)
        {
            return JToken.Parse(JsonHelper.Serialize(patches));
        }
    }

    /// <summary>
    /// The operations of a <see cref="MessagePatches"/> that change fields of a message's extras (MPA2b).
    /// </summary>
    public class MessagePatchExtras
    {
        /// <summary>
        /// Operations that change the message's <c>extras.headers</c>, applied in order (MPA2b1).
        /// </summary>
        [JsonProperty("headers")]
        public List<MessagePatchHeaderOperation> Headers { get; set; }

        /// <summary>
        /// An operation that sets or removes the message's <c>extras.userClaim</c> (MPA2b2). Only Ably sets it.
        /// </summary>
        [JsonProperty("userClaim")]
        public MessagePatchUserClaimOperation UserClaim { get; set; }

        /// <summary>
        /// An operation that removes the message's <c>extras.privileged</c> (MPA2b3). Only Ably sets it.
        /// </summary>
        [JsonProperty("privileged")]
        public MessagePatchPrivilegedOperation Privileged { get; set; }

        internal MessagePatchExtras Copy()
        {
            return new MessagePatchExtras
            {
                Headers = Headers?.Select(x => x == null ? null : new MessagePatchHeaderOperation { Op = x.Op, Key = x.Key, Value = x.Value }).ToList(),
                UserClaim = UserClaim == null ? null : new MessagePatchUserClaimOperation { Op = UserClaim.Op, Value = UserClaim.Value },
                Privileged = Privileged == null ? null : new MessagePatchPrivilegedOperation { Op = Privileged.Op },
            };
        }
    }

    /// <summary>
    /// An operation that changes a message's data, or a value inside it (MPD1).
    /// </summary>
    public class MessagePatchDataOperation : IPayload
    {
        /// <summary>The <c>set</c> operation.</summary>
        public const string Set = "set";

        /// <summary>The <c>append</c> operation.</summary>
        public const string Append = "append";

        /// <summary>The <c>remove</c> operation.</summary>
        public const string Remove = "remove";

        /// <summary>
        /// The operation: <c>set</c>, <c>append</c> or <c>remove</c> (MPD2a). An operation received from Ably keeps an
        /// <c>op</c> this library does not know.
        /// </summary>
        [JsonProperty("op")]
        public string Op { get; set; }

        /// <summary>
        /// A JSON Pointer (RFC 6901) to a value inside the data (MPD2b). Without a path, the operation applies to the whole
        /// of the data.
        /// </summary>
        [JsonProperty("path")]
        public string Path { get; set; }

        /// <summary>
        /// The value that the operation uses (MPD2c): a string, binary (<c>byte[]</c>), or any JSON value. Binary is allowed
        /// only for an operation without a path. When sending, every value other than a string or binary is sent as JSON,
        /// including numbers and booleans; use <see cref="JValue.CreateNull"/> to send JSON <c>null</c>, as a <c>null</c>
        /// here means the operation has no value. On a received operation, the value is decoded as a message's data is
        /// (MPD4), so a JSON object or array is a <see cref="JToken"/>.
        /// </summary>
        [JsonProperty("data")]
        [JsonConverter(typeof(MessageDataConverter))]
        public object Data { get; set; }

        /// <summary>
        /// The encoding of <see cref="Data"/> (MPD2d). When sending, either absent or <c>json</c>, in which case a string
        /// value holds JSON text. On a received operation it is empty unless the value could not be decoded (MPD4).
        /// </summary>
        [JsonProperty("encoding")]
        public string Encoding { get; set; }

        internal MessagePatchDataOperation Copy()
        {
            return new MessagePatchDataOperation { Op = Op, Path = Path, Data = Data, Encoding = Encoding };
        }
    }

    /// <summary>
    /// An operation that changes a header in a message's <c>extras.headers</c> (MPH1).
    /// </summary>
    public class MessagePatchHeaderOperation
    {
        /// <summary>The <c>set</c> operation.</summary>
        public const string Set = "set";

        /// <summary>The <c>remove</c> operation.</summary>
        public const string Remove = "remove";

        /// <summary>The operation: <c>set</c> or <c>remove</c> (MPH2a).</summary>
        [JsonProperty("op")]
        public string Op { get; set; }

        /// <summary>The name of the header (MPH2b).</summary>
        [JsonProperty("key")]
        public string Key { get; set; }

        /// <summary>
        /// The new value of the header, for <c>set</c> (MPH2c): a string, number or boolean. A number received from Ably
        /// is a <see cref="long"/> or a <see cref="double"/>.
        /// </summary>
        [JsonProperty("value")]
        public object Value { get; set; }
    }

    /// <summary>
    /// An operation that sets or removes a message's <c>extras.userClaim</c> (MPU1).
    /// </summary>
    public class MessagePatchUserClaimOperation
    {
        /// <summary>The operation: <c>set</c> or <c>remove</c> (MPU2a).</summary>
        [JsonProperty("op")]
        public string Op { get; set; }

        /// <summary>The claim, for <c>set</c> (MPU2b).</summary>
        [JsonProperty("value")]
        public string Value { get; set; }
    }

    /// <summary>
    /// An operation that removes a message's <c>extras.privileged</c> (MPP1).
    /// </summary>
    public class MessagePatchPrivilegedOperation
    {
        /// <summary>The operation, which is <c>remove</c> (MPP2a).</summary>
        [JsonProperty("op")]
        public string Op { get; set; }
    }
}
