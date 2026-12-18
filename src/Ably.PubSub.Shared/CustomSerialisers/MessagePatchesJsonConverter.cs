using System;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Ably.PubSub.CustomSerialisers
{
    /// <summary>
    /// Reads <see cref="MessagePatches"/> without turning date-like strings into <see cref="DateTime"/>
    /// values, so the values of a patch are those the publisher supplied (MPD4).
    /// </summary>
    internal class MessagePatchesJsonConverter : JsonConverter
    {
        public override bool CanWrite => false;

        public override bool CanConvert(Type objectType)
        {
            return objectType == typeof(MessagePatches);
        }

        public override object ReadJson(JsonReader reader, Type objectType, object existingValue, JsonSerializer serializer)
        {
            if (reader.TokenType == JsonToken.Null)
            {
                return null;
            }

            // The reader is on the start of the patches object, so the setting applies to every value inside it.
            var dateParseHandling = reader.DateParseHandling;
            JToken patches;
            try
            {
                reader.DateParseHandling = DateParseHandling.None;
                patches = JToken.ReadFrom(reader);
            }
            finally
            {
                reader.DateParseHandling = dateParseHandling;
            }

            using (var patchesReader = patches.CreateReader())
            {
                patchesReader.DateParseHandling = DateParseHandling.None;
                return serializer.Deserialize(patchesReader, objectType);
            }
        }

        public override void WriteJson(JsonWriter writer, object value, JsonSerializer serializer)
        {
            throw new NotSupportedException();
        }
    }
}
