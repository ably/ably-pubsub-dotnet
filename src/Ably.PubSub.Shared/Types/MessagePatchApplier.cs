using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using Ably.PubSub.Types;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Ably.PubSub
{
    /// <summary>
    /// Applies a <see cref="MessageAction.MessagePatch"/> message to a copy of the message it patches (TM9).
    /// </summary>
    internal static class MessagePatchApplier
    {
        private const string HeadersMember = "headers";
        private const string UserClaimMember = "userClaim";
        private const string PrivilegedMember = "privileged";

        /// <summary>
        /// Returns a new message that represents <paramref name="message"/> with <paramref name="patch"/> applied.
        /// Neither argument, nor any value they hold, is changed (TM9c).
        /// </summary>
        /// <param name="message">the message to patch.</param>
        /// <param name="patch">the patch, whose action is <see cref="MessageAction.MessagePatch"/>.</param>
        /// <returns>The patched copy of the message.</returns>
        /// <exception cref="AblyException">The patch cannot be applied (TM9a, TM9b, TM9e).</exception>
        internal static Message Apply(Message message, Message patch)
        {
            if (message == null)
            {
                throw new ArgumentNullException(nameof(message));
            }

            if (patch == null)
            {
                throw new ArgumentNullException(nameof(patch));
            }

            // TM9a
            if (patch.Action != MessageAction.MessagePatch)
            {
                throw new AblyException(new ErrorInfo($"Only a message whose action is MESSAGE_PATCH can be applied, not {patch.Action?.ToString() ?? "none"}", ErrorCodes.BadRequest, HttpStatusCode.BadRequest));
            }

            // TM9b
            if (!string.Equals(patch.Serial, message.Serial, StringComparison.Ordinal))
            {
                throw new AblyException(new ErrorInfo($"The patch is for the message with serial '{patch.Serial}', not '{message.Serial}'", ErrorCodes.BadRequest, HttpStatusCode.BadRequest));
            }

            // TM9e - every operation is applied to values this method owns, so a failure leaves no trace.
            var data = new DataState(message.Data, message.Encoding);
            var dataOperations = patch.Patches?.Data;
            if (dataOperations != null)
            {
                for (var index = 0; index < dataOperations.Count; index++)
                {
                    ApplyDataOperation(data, dataOperations[index], index);
                }
            }

            var extras = ApplyExtrasOperations(message.Extras, patch.Patches?.Extras);

            // TM9d
            return new Message
            {
                Id = message.Id,
                ClientId = message.ClientId,
                ConnectionId = message.ConnectionId,
                ConnectionKey = message.ConnectionKey,
                Name = message.Name,
                Timestamp = message.Timestamp,
                Serial = message.Serial,
                Annotations = message.Annotations,
                Patches = message.Patches,
                Action = MessageAction.MessageUpdate, // TM9d1
                Data = data.Data, // TM9d2
                Encoding = data.Encoding.IsEmpty() ? null : data.Encoding,
                Extras = extras, // TM9d3
                Version = patch.Version, // TM9d4
            };
        }

        // TM9f
        private static void ApplyDataOperation(DataState state, MessagePatchDataOperation operation, int index)
        {
            if (operation == null)
            {
                throw CannotApply("data", index, "the operation is missing");
            }

            var op = operation.Op;
            if (op != MessagePatchDataOperation.Set && op != MessagePatchDataOperation.Append && op != MessagePatchDataOperation.Remove)
            {
                throw CannotApply("data", index, $"the operation '{op}' is unknown");
            }

            var hasPath = operation.Path.IsNotEmpty();

            // TM9f1 - an encoding is left only on an operation whose data could not be decoded.
            if (!(op == MessagePatchDataOperation.Set && !hasPath) && operation.Encoding.IsNotEmpty())
            {
                throw CannotApply("data", index, $"its data has an encoding, '{operation.Encoding}', that could not be decoded");
            }

            if (hasPath)
            {
                ApplyToValueInside(state, operation, index);
            }
            else
            {
                ApplyToWholeData(state, operation, index);
            }
        }

        // TM9f2
        private static void ApplyToWholeData(DataState state, MessagePatchDataOperation operation, int index)
        {
            switch (operation.Op)
            {
                // TM9f2a
                case MessagePatchDataOperation.Set:
                    state.Data = operation.Data is JToken token ? token.DeepClone() : operation.Data;
                    state.Encoding = operation.Encoding;
                    state.OwnsData = true;
                    return;

                // TM9f2b
                case MessagePatchDataOperation.Append when state.Data == null && (operation.Data is string || operation.Data is byte[]):
                    state.Data = operation.Data;
                    state.Encoding = null;
                    return;

                // TM9f2c
                case MessagePatchDataOperation.Append when state.Encoding.IsEmpty() && state.Data is string text && operation.Data is string suffix:
                    state.Data = text + suffix;
                    state.Encoding = null;
                    return;

                case MessagePatchDataOperation.Append when state.Encoding.IsEmpty() && state.Data is byte[] bytes && operation.Data is byte[] suffixBytes:
                    state.Data = bytes.Concat(suffixBytes).ToArray();
                    state.Encoding = null;
                    return;

                // TM9f2d
                default:
                    throw CannotApply("data", index, $"'{operation.Op}' without a path cannot be applied to the data");
            }
        }

        // TM9f3
        private static void ApplyToValueInside(DataState state, MessagePatchDataOperation operation, int index)
        {
            // TM9f3i
            if (operation.Data is byte[])
            {
                throw CannotApply("data", index, "an operation with a path cannot have binary data");
            }

            switch (state.Data)
            {
                // TM9f4 - a JSON-encodable object or array stays one.
                case JContainer container when container is JObject || container is JArray:
                    if (!state.OwnsData)
                    {
                        container = (JContainer)container.DeepClone();
                        state.OwnsData = true;
                    }

                    ApplyAtPointer(container, operation, index);
                    state.Data = container;
                    return;

                // TM9f5 - JSON text stays JSON text.
                case string text:
                    var root = ParseJsonText(text) as JContainer;
                    if (!(root is JObject) && !(root is JArray))
                    {
                        throw CannotApply("data", index, "the data is not JSON text that holds an object or array");
                    }

                    ApplyAtPointer(root, operation, index);
                    state.Data = WriteJsonText(root);
                    return;

                // Any other object (such as one the caller built) is treated as the JSON it serializes to.
                case object other when !(other is byte[]) && !(other is JToken) && !IsPrimitive(other):
                    var converted = JToken.FromObject(other, JsonSerializer.Create(JsonHelper.Settings)) as JContainer;
                    if (!(converted is JObject) && !(converted is JArray))
                    {
                        throw CannotApply("data", index, "the data is not a JSON object or array");
                    }

                    ApplyAtPointer(converted, operation, index);
                    state.Data = converted;
                    state.OwnsData = true;
                    return;

                default:
                    throw CannotApply("data", index, "an operation with a path applies only to data that is a JSON object or array");
            }
        }

        private static void ApplyAtPointer(JContainer root, MessagePatchDataOperation operation, int index)
        {
            // TM9f3a
            var tokens = ParsePointer(operation.Path);
            if (tokens == null)
            {
                throw CannotApply("data", index, $"the path '{operation.Path}' is not a JSON Pointer");
            }

            // TM9f3b
            JToken parent = root;
            for (var i = 0; i < tokens.Length - 1; i++)
            {
                parent = GetChild(parent, tokens[i]);
                if (parent == null)
                {
                    throw CannotApply("data", index, $"the path '{operation.Path}' references no value");
                }
            }

            // TM9f3c
            if (!(parent is JObject) && !(parent is JArray))
            {
                throw CannotApply("data", index, $"the path '{operation.Path}' does not reference a member of an object or an element of an array");
            }

            var last = tokens[tokens.Length - 1];
            switch (operation.Op)
            {
                case MessagePatchDataOperation.Set:
                    Set(parent, last, ToJsonValue(operation.Data), operation, index);
                    return;

                // TM9f3f
                case MessagePatchDataOperation.Append:
                    if (GetChild(parent, last) is JValue existing && existing.Type == JTokenType.String && operation.Data is string suffix)
                    {
                        existing.Value = (string)existing.Value + suffix;
                        return;
                    }

                    throw CannotApply("data", index, $"append requires a string value at '{operation.Path}' and string data");

                // TM9f3g
                default:
                    if (parent is JObject removeFrom && removeFrom.Property(last) != null)
                    {
                        removeFrom.Remove(last);
                        return;
                    }

                    if (parent is JArray removeFromArray && TryGetIndex(last, removeFromArray.Count, out var removeIndex))
                    {
                        removeFromArray.RemoveAt(removeIndex);
                        return;
                    }

                    throw CannotApply("data", index, $"the path '{operation.Path}' references no value to remove");
            }
        }

        private static void Set(JToken parent, string last, JToken value, MessagePatchDataOperation operation, int index)
        {
            // TM9f3d, TM9f4 - the member is set as an ordinary member, whatever its name.
            if (parent is JObject obj)
            {
                obj[last] = value;
                return;
            }

            // TM9f3e
            var array = (JArray)parent;
            if (last == "-")
            {
                array.Add(value);
                return;
            }

            if (TryGetIndex(last, array.Count, out var setIndex))
            {
                array[setIndex] = value;
                return;
            }

            throw CannotApply("data", index, $"the path '{operation.Path}' references no element of the array");
        }

        // RFC 6901 section 3 and 4. Returns null if the path is not a JSON Pointer.
        private static string[] ParsePointer(string path)
        {
            if (path.IsEmpty() || path[0] != '/')
            {
                return null;
            }

            var tokens = path.Substring(1).Split('/');
            for (var t = 0; t < tokens.Length; t++)
            {
                var token = tokens[t];
                for (var i = 0; i < token.Length; i++)
                {
                    if (token[i] == '~' && (i + 1 >= token.Length || (token[i + 1] != '0' && token[i + 1] != '1')))
                    {
                        return null;
                    }
                }

                tokens[t] = token.Replace("~1", "/").Replace("~0", "~");
            }

            return tokens;
        }

        private static JToken GetChild(JToken parent, string token)
        {
            if (parent is JObject obj)
            {
                return obj.Property(token)?.Value;
            }

            if (parent is JArray array && TryGetIndex(token, array.Count, out var index))
            {
                return array[index];
            }

            return null;
        }

        // An array index: decimal digits without leading zeros (RFC 6901 section 4), less than the length of the array.
        private static bool TryGetIndex(string token, int count, out int index)
        {
            index = -1;
            if (token.Length == 0 || (token.Length > 1 && token[0] == '0') || token.Any(c => c < '0' || c > '9'))
            {
                return false;
            }

            return int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out index) && index < count;
        }

        // TM9f3h
        private static JToken ToJsonValue(object data)
        {
            switch (data)
            {
                case null:
                    return JValue.CreateNull();
                case JToken token:
                    return token.DeepClone();
                default:
                    return JToken.FromObject(data, JsonSerializer.Create(JsonHelper.Settings));
            }
        }

        // TM9g
        private static MessageExtras ApplyExtrasOperations(MessageExtras messageExtras, MessagePatchExtras operations)
        {
            if (operations == null || ((operations.Headers == null || operations.Headers.Count == 0) && operations.UserClaim == null && operations.Privileged == null))
            {
                return messageExtras;
            }

            var json = messageExtras?.ToJson(); // a copy (TM9c)
            if (json != null && json.Type != JTokenType.Object && json.Type != JTokenType.Null)
            {
                throw CannotApply("extras", "the extras of the message are not an object");
            }

            var extras = json as JObject;

            // TM9g1
            var headerOperations = operations.Headers;
            for (var index = 0; headerOperations != null && index < headerOperations.Count; index++)
            {
                var operation = headerOperations[index];
                var headers = extras?[HeadersMember] as JObject;
                switch (operation?.Op)
                {
                    case MessagePatchHeaderOperation.Set when operation.Key != null:
                        if (extras == null)
                        {
                            extras = new JObject();
                        }

                        if (headers == null)
                        {
                            headers = new JObject();
                            extras[HeadersMember] = headers;
                        }

                        headers[operation.Key] = ToJsonValue(operation.Value);
                        break;

                    case MessagePatchHeaderOperation.Remove when operation.Key != null && headers?.Property(operation.Key) != null:
                        headers.Remove(operation.Key);
                        break;

                    default:
                        throw CannotApply("extras.headers", index, operation?.Op == MessagePatchHeaderOperation.Remove ? $"the header '{operation.Key}' does not exist" : $"the operation '{operation?.Op}' cannot be applied");
                }
            }

            var removed = false;

            // TM9g2
            var userClaim = operations.UserClaim;
            if (userClaim != null)
            {
                switch (userClaim.Op)
                {
                    case "set":
                        if (extras == null)
                        {
                            extras = new JObject();
                        }

                        extras[UserClaimMember] = ToJsonValue(userClaim.Value);
                        break;

                    case "remove":
                        removed |= extras?.Remove(UserClaimMember) == true;
                        break;

                    default:
                        throw CannotApply("extras.userClaim", $"the operation '{userClaim.Op}' cannot be applied");
                }
            }

            // TM9g3
            var privileged = operations.Privileged;
            if (privileged != null)
            {
                if (privileged.Op != "remove")
                {
                    throw CannotApply("extras.privileged", $"the operation '{privileged.Op}' cannot be applied");
                }

                removed |= extras?.Remove(PrivilegedMember) == true;
            }

            // TM9g4
            if (extras == null || (removed && extras.Count == 0))
            {
                return null;
            }

            return new MessageExtras(extras);
        }

        private static bool IsPrimitive(object value)
        {
            return value is string || value is bool || value is char || value is DateTime || value is DateTimeOffset || value is Guid || value is decimal || value.GetType().IsPrimitive;
        }

        private static JToken ParseJsonText(string text)
        {
            try
            {
                using (var reader = new JsonTextReader(new StringReader(text)) { DateParseHandling = DateParseHandling.None })
                {
                    var token = JToken.ReadFrom(reader);
                    if (reader.Read() && reader.TokenType != JsonToken.Comment)
                    {
                        return null; // TM9f5c - trailing content is not valid JSON
                    }

                    return token;
                }
            }
            catch (JsonException)
            {
                return null; // TM9f5c
            }
        }

        // TM9f5, TM9f5d - the text represents the value, and every string in it is written as its JSON string.
        private static string WriteJsonText(JToken token)
        {
            var builder = new StringBuilder();
            WriteJsonValue(builder, token);
            return builder.ToString();
        }

        private static void WriteJsonValue(StringBuilder builder, JToken token)
        {
            switch (token.Type)
            {
                case JTokenType.Object:
                    builder.Append('{');
                    var first = true;
                    foreach (var property in ((JObject)token).Properties())
                    {
                        if (!first)
                        {
                            builder.Append(',');
                        }

                        first = false;
                        WriteJsonString(builder, property.Name);
                        builder.Append(':');
                        WriteJsonValue(builder, property.Value);
                    }

                    builder.Append('}');
                    return;

                case JTokenType.Array:
                    builder.Append('[');
                    var firstElement = true;
                    foreach (var element in (JArray)token)
                    {
                        if (!firstElement)
                        {
                            builder.Append(',');
                        }

                        firstElement = false;
                        WriteJsonValue(builder, element);
                    }

                    builder.Append(']');
                    return;

                case JTokenType.String:
                    WriteJsonString(builder, (string)token);
                    return;

                case JTokenType.Null:
                case JTokenType.Undefined:
                    builder.Append("null");
                    return;

                case JTokenType.Boolean:
                    builder.Append((bool)token ? "true" : "false");
                    return;

                default:
                    builder.Append(token.ToString(Formatting.None));
                    return;
            }
        }

        private static void WriteJsonString(StringBuilder builder, string value)
        {
            builder.Append('"');
            foreach (var c in value)
            {
                switch (c)
                {
                    case '"':
                        builder.Append("\\\"");
                        break;
                    case '\\':
                        builder.Append("\\\\");
                        break;
                    case '\b':
                        builder.Append("\\b");
                        break;
                    case '\f':
                        builder.Append("\\f");
                        break;
                    case '\n':
                        builder.Append("\\n");
                        break;
                    case '\r':
                        builder.Append("\\r");
                        break;
                    case '\t':
                        builder.Append("\\t");
                        break;
                    default:
                        if (c < ' ')
                        {
                            builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            builder.Append(c);
                        }

                        break;
                }
            }

            builder.Append('"');
        }

        // TM9e - the message names the operation by its index.
        private static AblyException CannotApply(string list, int index, string reason)
        {
            return CannotApply($"{list}[{index}]", reason);
        }

        private static AblyException CannotApply(string operation, string reason)
        {
            return new AblyException(new ErrorInfo($"Unable to apply patches.{operation}: {reason}", ErrorCodes.PatchOperationCannotBeApplied, HttpStatusCode.BadRequest));
        }

        private class DataState
        {
            public DataState(object data, string encoding)
            {
                Data = data;
                Encoding = encoding;
            }

            public object Data { get; set; }

            public string Encoding { get; set; }

            // Whether Data is a JSON value this method made, which it may change in place (TM9c).
            public bool OwnsData { get; set; }
        }
    }
}
