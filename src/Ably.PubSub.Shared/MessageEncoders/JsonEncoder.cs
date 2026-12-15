using System;

namespace Ably.PubSub.MessageEncoders
{
    internal class JsonEncoder : MessageEncoder
    {
        private const string EncodingNameStr = "json";

        private readonly bool _parseDates;

        /// <param name="parseDates">false to keep strings that look like dates as strings, as patch values need (MPD4).</param>
        public JsonEncoder(bool parseDates = true)
        {
            _parseDates = parseDates;
        }

        public override string EncodingName => EncodingNameStr;

        public override Result<ProcessedPayload> Decode(IPayload payload, DecodingContext context)
        {
            var options = context.ChannelOptions;
            var logger = options?.Logger ?? DefaultLogger.LoggerInstance;

            if (IsEmpty(payload.Data) || !CurrentEncodingIs(payload, EncodingName))
            {
                return Result.Ok(new ProcessedPayload(payload));
            }

            try
            {
                return Result.Ok(new ProcessedPayload(
                    _parseDates ? JsonHelper.Deserialize(payload.Data as string) : JsonHelper.DeserializeWithoutDateParsing(payload.Data as string),
                    RemoveCurrentEncodingPart(payload)));
            }
            catch (Exception ex)
            {
                logger.Error($"Invalid Json data: '{payload.Data}'", ex);
                return Result.Fail<ProcessedPayload>(new ErrorInfo($"Invalid Json data: '{payload.Data}'"));
            }
        }

        public override bool CanProcess(string currentEncoding)
        {
            return currentEncoding.EqualsTo(EncodingNameStr);
        }

        public override Result<ProcessedPayload> Encode(IPayload payload, DecodingContext context)
        {
            if (IsEmpty(payload.Data))
            {
                return Result.Ok(new ProcessedPayload(payload));
            }

            if (NeedsJsonEncoding(payload))
            {
                return Result.Ok(new ProcessedPayload(
                    JsonHelper.Serialize(payload.Data),
                    AddEncoding(payload, EncodingName)));
            }

            return Result.Ok(new ProcessedPayload(payload));
        }

        private static bool NeedsJsonEncoding(IPayload payload)
        {
            return payload.Data is string == false && payload.Data is byte[] == false;
        }
    }
}
