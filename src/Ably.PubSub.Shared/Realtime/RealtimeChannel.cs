using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Ably.PubSub.MessageEncoders;
using Ably.PubSub.Push;
using Ably.PubSub.Http;
using Ably.PubSub.Shared.Utils;
using Ably.PubSub.Transport;
using Ably.PubSub.Types;
using Ably.PubSub.Utils;
using Newtonsoft.Json.Linq;

namespace Ably.PubSub.Realtime
{
    [DebuggerDisplay("{Name}. State = {_state}. Error = {ErrorReason} ")]
    internal class RealtimeChannel : EventEmitter<ChannelEvent, ChannelStateChange>, IRealtimeChannel
    {
#pragma warning disable CA2213
        private readonly Handlers<Message> _handlers = new Handlers<Message>();
#pragma warning restore CA2213

        private ChannelOptions _options;
        private volatile HttpChannel _restChannel; // see RestChannel
        private ChannelState _state;
        private readonly PushChannel _pushChannel;
        private int _retryCount = 0;

        private int _decodeRecoveryInProgress;

        // We use interlocked exchange because it is a thread safe way to read a variable
        // without the need of locking. Generally DecodeRecovery is set from a method triggered by
        // the RealtimeWorkflow but it can also be called inside a callback which can potentially
        // triggered on another thread.
        internal bool DecodeRecovery
        {
            get => Interlocked.CompareExchange(ref _decodeRecoveryInProgress, 0, 0) == 1;
            set => Interlocked.Exchange(ref _decodeRecoveryInProgress, value ? 1 : 0);
        }

        internal LastMessageIds LastSuccessfulMessageIds { get; set; } = LastMessageIds.Empty;

        internal DecodingContext MessageDecodingContext { get; private set; }

        public event EventHandler<ChannelStateChange> StateChanged = delegate { };

        internal event EventHandler<ChannelStateChange> InternalStateChanged = delegate { };

        public event EventHandler<ChannelErrorEventArgs> Error = delegate { };

        internal PubSubRealtimeClient RealtimeClient { get; }

        private ConnectionState ConnectionState => Connection.State;

        private IConnectionManager ConnectionManager => RealtimeClient.ConnectionManager;

        private Connection Connection => RealtimeClient.Connection;

        // A REST channel of the same name carrying this channel's current options, so that payloads of
        // the messages, presence messages and annotations it retrieves (history included) are decoded
        // (and decrypted) as the realtime ones are. It is this channel's own instance, not the one in
        // HttpClient.Channels: getting that one with options would replace the options the app set on
        // it (RSN3c), e.g. drop its cipher so that a later REST publish goes out unencrypted.
        // It is cached and rebuilt when Options changes. Every change replaces the ChannelOptions
        // object (the setter, SetOptions, Channels.Get with options), and HttpChannel reads its
        // options on each request, so a reference check is enough to never use stale options. A
        // concurrent rebuild only creates a spare instance with the same options.
        internal IHttpChannel RestChannel
        {
            get
            {
                var options = Options;
                var restChannel = _restChannel;
                if (restChannel == null || !ReferenceEquals(restChannel.Options, options))
                {
                    restChannel = new HttpChannel(RealtimeClient.HttpClient, Name, options);
                    _restChannel = restChannel;
                }

                return restChannel;
            }
        }

        internal ChannelAwaiter AttachedAwaiter { get; }

        internal ChannelAwaiter DetachedAwaiter { get; }

        protected override Action<Action> NotifyClient => RealtimeClient.NotifyExternalClients;

        public ErrorInfo ErrorReason { get; internal set; }

        public ChannelProperties Properties { get; } = new ChannelProperties();

        public ChannelOptions Options
        {
            get => _options;
            set
            {
                _options = value ?? new ChannelOptions();

                // RTL16: received messages are decoded with the channel's current options. Update the
                // context in place: it also holds the delta base payload (RTL19), which must survive.
                if (MessageDecodingContext != null)
                {
                    MessageDecodingContext.ChannelOptions = _options;
                }
            }
        }

        public ReadOnlyChannelParams Params { get; internal set; } = new ReadOnlyChannelParams(new Dictionary<string, string>());

        public ReadOnlyChannelModes Modes { get; internal set; } = new ReadOnlyChannelModes(new List<ChannelMode>());

        public string Name { get; }

        public ChannelState State
        {
            get => _state;
            internal set
            {
                if (value != _state)
                {
                    PreviousState = _state;
                    _state = value;
                }
            }
        }

        internal ChannelState PreviousState { get; set; }

        public Presence Presence { get; }

        public RealtimeAnnotations Annotations { get; }

        /// <inheritdoc />
        public PushChannel Push
        {
            get
            {
                if (_pushChannel is null)
                {
                    Logger.Warning($"Device push notifications are not available in Ably Pub/Sub 2.0, so channel.Push is null. To request this feature, comment on {PushRealtime.DevicePushFeatureRequestUrl}.");
                    return null;
                }

                return _pushChannel;
            }
        }

        internal RealtimeChannel(
            string name,
            string clientId,
            PubSubRealtimeClient realtimeClient,
            ChannelOptions options = null,
            IMobileDevice mobileDevice = null)
            : base(options?.Logger ?? realtimeClient.Logger)
        {
            Name = name;
            Options = options;
            MessageDecodingContext = new DecodingContext(Options) { DeltaDecoder = realtimeClient.Options.DeltaDecoder };
            Presence = new Presence(realtimeClient.ConnectionManager, this, clientId, Logger);
            Annotations = new RealtimeAnnotations(this);
            RealtimeClient = realtimeClient;
            State = ChannelState.Initialized;
            AttachedAwaiter = new ChannelAwaiter(this, ChannelState.Attached, Logger, OnAttachTimeout, realtimeClient.Options.TimerScheduler);
            DetachedAwaiter = new ChannelAwaiter(this, ChannelState.Detached, Logger, OnDetachTimeout, realtimeClient.Options.TimerScheduler);

            if (mobileDevice != null)
            {
                _pushChannel = new PushChannel(name, realtimeClient.HttpClient);
            }
        }

        internal void ConnectionStateChanged(ConnectionStateChange connectionStateChange)
        {
            switch (connectionStateChange.Current)
            {
                case ConnectionState.Connected:

                    /*
                     * (RTN24) An update arrives on the connection we already hold, so it must not
                     * touch channel state at all - RTL3d governs *entering* CONNECTED. ably-js
                     * touches no channel on a mid-connection CONNECTED either.
                     */
                    if (connectionStateChange.Event == ConnectionEvent.Update)
                    {
                        break;
                    }

                    /*
                     * On entering CONNECTED, every channel that was attached or pending needs its
                     * ATTACH - or its DETACH - sent again; the previous transport will never answer.
                     *
                     * The two branches have different owners. RTL3d names ATTACHING, ATTACHED and
                     * SUSPENDED, and asks for an RTL4c attach. DETACHING is RTN19b instead, which
                     * requires the respective ATTACH or DETACH of any pending channel to be resent.
                     * ably-js splits it the same way, between checkPendingState and notifyState.
                     *
                     * RTL3d1 requires all of this to be applied before CONNECTED reaches external
                     * listeners, which is why it lives here: Connection.NotifyUpdate runs the
                     * internal handlers, this among them, before the emit.
                     *
                     * Unconditional, deliberately. Whether the connection was resumed belongs
                     * inside the ATTACH, in the channelSerial RTL4c1 carries, rather than in a
                     * decision about whether to send one at all. ably-js reattaches unconditionally
                     * for the same reason.
                     */
                    switch (State)
                    {
                        case ChannelState.Suspended:
                        case ChannelState.Attaching:
                        case ChannelState.Attached:
                            Attach(null, force: true, emitUpdate: false);
                            break;
                        case ChannelState.Detaching:
                            Detach(null, force: true, emitUpdate: true);
                            break;
                    }

                    break;
                case ConnectionState.Disconnected:
                    AttachedAwaiter.Fail(new ErrorInfo("Connection is Disconnected"));
                    DetachedAwaiter.Fail(new ErrorInfo("Connection is Disconnected"));
                    break;
                case ConnectionState.Closing:

                    // RTN11b - on connect() while CLOSING, channels "first transition to DETACHED,
                    // following RTL3b, and then reinitialize ... per RTN11d". Done at the connection
                    // transition rather than inside RTN11d so a close() with no connect() behind it
                    // is covered too. See DetachForConnectionGoingAway for the states involved.
                    DetachForConnectionGoingAway(
                        new ErrorInfo("Connection is closing", ErrorCodes.ChannelOperationFailed));

                    break;
                case ConnectionState.Closed:

                    // The same four states as CLOSING, for the same RTP5a reason. CLOSED is
                    // reachable without CLOSING: ConnectionSuspendedState.Close() queues
                    // SetClosedStateCommand directly.
                    DetachForConnectionGoingAway(
                        new ErrorInfo("Connection is closed", ErrorCodes.ChannelOperationFailed));

                    break;
                case ConnectionState.Suspended:
                    AttachedAwaiter.Fail(new ErrorInfo("Connection is suspended"));
                    DetachedAwaiter.Fail(new ErrorInfo("Connection is suspended"));

                    // RTL3c names only ATTACHING and ATTACHED; DETACHING is ably-js parity rather
                    // than a spec requirement - propogateConnectionInterruption maps suspended over
                    // ['attaching','attached','detaching','suspended']. It matters because the lines
                    // above have just failed the awaiter that would have finished a detach, leaving
                    // the channel in DETACHING with no DETACHED coming and no callback.
                    //
                    // The connection's own reason is carried rather than a constant, as ably-js does
                    // by passing change.reason into notifyState.
                    if (State == ChannelState.Attached || State == ChannelState.Attaching ||
                        State == ChannelState.Detaching)
                    {
                        SetChannelState(
                            ChannelState.Suspended,
                            connectionStateChange.Reason ?? ErrorInfo.ReasonSuspended);
                    }

                    break;
                case ConnectionState.Failed:
                    if (State != ChannelState.Detached && State != ChannelState.Initialized &&
                        State != ChannelState.Failed)
                    {
                        SetChannelState(ChannelState.Failed, connectionStateChange.Reason ?? ErrorInfo.ReasonFailed);
                    }

                    break;
            }
        }

        /// <summary>
        /// RTN11b/RTL3b - the connection is going away, so a channel that is attached or pending has
        /// to detach. RTP5a clears the presence maps on entering DETACHED, which is why all four
        /// pending states are covered and not just the two RTL3b names: a channel left SUSPENDED or
        /// DETACHING carries its members from the abandoned connection into the next one.
        /// </summary>
        /// <param name="awaiterError">reported to anyone waiting on an attach or detach that this
        /// transition abandons. Deliberately not carried into the channel state: RTL24 lists RTN11d,
        /// RTL3a, RTL4g and RTL14 as the sources of RealtimeChannel#errorReason, and a connection
        /// close is none of them.</param>
        private void DetachForConnectionGoingAway(ErrorInfo awaiterError)
        {
            AttachedAwaiter.Fail(awaiterError);

            if (State == ChannelState.Attached || State == ChannelState.Attaching ||
                State == ChannelState.Suspended)
            {
                DetachedAwaiter.Fail(awaiterError);
                Detach(null, force: false, emitUpdate: false);
            }
            else if (State == ChannelState.Detaching)
            {
                // DetachedAwaiter is deliberately left alone: the detach the caller asked for is
                // about to complete, so the DETACHED transition below finishes it as a success.
                // ably-js resolves detach() here for the same reason.
                SetChannelState(ChannelState.Detached);
            }
            else
            {
                DetachedAwaiter.Fail(awaiterError);
            }
        }

        public void Attach(Action<bool, ErrorInfo> callback = null)
        {
            Attach(null, null, callback);
        }

        internal void Attach(
            ErrorInfo error,
            ProtocolMessage msg = null,
            Action<bool, ErrorInfo> callback = null,
            bool force = false,
            bool emitUpdate = false)
        {
            if (force == false)
            {
                if (State == ChannelState.Attached)
                {
                    ActionUtils.SafeExecute(() => callback?.Invoke(true, null), Logger, $"{Name}-Attach()");
                    return;
                }

                /* TODO: Handle RTL4h where Attach operation should be queued if another attach is in progress. */
            }

            if (IsInStateThatShouldFailAttach())
            {
                var connectionState = RealtimeClient.State.Connection.CurrentStateObject;
                var connectionStateError = connectionState.Error ?? connectionState.DefaultErrorInfo;
                ActionUtils.SafeExecute(() => callback?.Invoke(
                    false,
                    new ErrorInfo(
                        $"Cannot attach when connection is in {ConnectionState} state",
                        ErrorCodes.ChannelOperationFailed,
                        cause: connectionStateError)));
                return;
            }

            var actualError = error == null && msg?.Error != null ? msg.Error : error;
            SetChannelState(ChannelState.Attaching, actualError, msg, emitUpdate);

            if (AttachedAwaiter.StartWait(callback, ConnectionManager.Options.RealtimeRequestTimeout, force))
            {
                if (ConnectionState == ConnectionState.Initialized)
                {
                    Connection.Connect();
                }

                var protocolMessage = CreateAttachMessage();

                SendMessage(protocolMessage);
            }

            // RTL4b States that should fail an Attach call
            bool IsInStateThatShouldFailAttach()
            {
                return ConnectionState == ConnectionState.Closed ||
                        ConnectionState == ConnectionState.Closing ||
                        ConnectionState == ConnectionState.Failed ||
                        ConnectionState == ConnectionState.Suspended;
            }

            ProtocolMessage CreateAttachMessage()
            {
                var message = new ProtocolMessage(ProtocolMessage.MessageAction.Attach, Name);

                // RTL4c1
                message.ChannelSerial = Properties.ChannelSerial;

                if (DecodeRecovery && LastSuccessfulMessageIds != LastMessageIds.Empty)
                {
                    message.ChannelSerial = LastSuccessfulMessageIds.ProtocolMessageChannelSerial; // Excludes PresenceMessage ChannelSerial (not included in backlogs anyways)
                }

                if (Options.Params.Any())
                {
                    message.Params = Options.Params;
                }

                if (Options.Modes.Any())
                {
                    message.SetModesAsFlags(Options.Modes);
                }

                return message;
            }
        }

        public async Task<Result> AttachAsync()
        {
            return await TaskWrapper.Wrap(Attach);
        }

        internal void StartDecodeFailureRecovery(ErrorInfo reason)
        {
            Logger.Debug("DecodeRecovery: Starting decode failure recovery.");
            if (DecodeRecovery)
            {
                Logger.Warning("Decode recovery already in progress. Skipping ...");
                return;
            }

            DecodeRecovery = true;

            Attach(
                error: reason,
                msg: null,
                callback: (success, error) =>
                {
                    if (success)
                    {
                        Logger.Debug("DecodeRecovery: Successfully recovered from a decode failure.");
                    }
                    else
                    {
                        Logger.Debug("DecodeRecovery: Failed to recover from decode failure.");
                    }

                    DecodeRecovery = false;
                },
                force: true);
        }

        private void OnAttachTimeout()
        {
            if (Logger.IsDebug)
            {
                Logger.Debug($"#{Name} didn't Attach within {ConnectionManager.Options.RealtimeRequestTimeout}. Setting state to {ChannelState.Suspended}");
            }

            // RTL4f
            SetChannelState(ChannelState.Suspended, new ErrorInfo($"Channel didn't attach within  {ConnectionManager.Options.RealtimeRequestTimeout}", ErrorCodes.ChannelOperationFailedNoServerResponse, HttpStatusCode.RequestTimeout));
        }

        private void OnDetachTimeout()
        {
            if (Logger.IsDebug)
            {
                Logger.Debug($"#{Name} didn't Detach within {ConnectionManager.Options.RealtimeRequestTimeout}. Setting state back to {PreviousState}");
            }

            SetChannelState(PreviousState, new ErrorInfo("Channel didn't detach within the default timeout", ErrorCodes.InternalError));
        }

        public void Detach(Action<bool, ErrorInfo> callback = null)
        {
            Detach(callback, force: false, emitUpdate: false);
        }

        private void Detach(Action<bool, ErrorInfo> callback, bool force, bool emitUpdate)
        {
            if (force == false && (State == ChannelState.Initialized || State == ChannelState.Detaching ||
                State == ChannelState.Detached))
            {
                ActionUtils.SafeExecute(() => callback?.Invoke(true, null), Logger, $"{Name}-Detach()");
                return;
            }

            if (State == ChannelState.Failed)
            {
                Logger.Warning("Cannot Detach channel because it is in Failed state.");
                var error = new ErrorInfo("Cannot Detach channel because it is in Failed state.", ErrorCodes.ChannelOperationFailed);
                ActionUtils.SafeExecute(() => callback?.Invoke(false, error), Logger, $"{Name}-Detach()");
                return;
            }

            if (DetachedAwaiter.StartWait(callback, ConnectionManager.Options.RealtimeRequestTimeout, force))
            {
                SetChannelState(ChannelState.Detaching, emitUpdate);

                // RTL5l - "if the connection state is anything other than CONNECTED and none of the
                // preceding channel state conditions apply, the channel transitions immediately to
                // the DETACHED state". Tested as anything-but-CONNECTED rather than enumerated, so
                // DISCONNECTED cannot fall through to the RTL6c2 queue.
                if (ConnectionState != ConnectionState.Connected)
                {
                    SetChannelState(ChannelState.Detached);
                }
                else
                {
                    SendMessage(new ProtocolMessage(ProtocolMessage.MessageAction.Detach, Name));
                }
            }
            else
            {
                Logger.Debug("Detach is already happening. Channel: " + Name);
            }
        }

        /// <summary>
        /// RTL5k - "If the channel receives an ATTACHED message while in the DETACHING or DETACHED
        /// state, it should send a new DETACH message and remain in (or transition to) the DETACHING
        /// state".
        /// </summary>
        internal void DetachForUnexpectedAttached()
        {
            // State is read once: a concurrent Attach() on the caller's thread may already have moved
            // the channel on, in which case the ATTACHED is no longer unexpected.
            var state = State;
            if (state != ChannelState.Detaching && state != ChannelState.Detached)
            {
                return;
            }

            switch (ConnectionState)
            {
                case ConnectionState.Connected:
                    Logger.Debug($"#{Name}: ATTACHED received in {state} state; sending DETACH (RTL5k)");

                    if (state == ChannelState.Detaching && DetachedAwaiter.Waiting)
                    {
                        // The detach in progress already owns the RTL5f timer, so only the DETACH
                        // is resent.
                        SendMessage(new ProtocolMessage(ProtocolMessage.MessageAction.Detach, Name));
                    }
                    else
                    {
                        // The ordinary detach path transitions to DETACHING, starts the RTL5f timer,
                        // which returns the channel to its previous state if no DETACHED arrives, and
                        // sends the DETACH.
                        Detach(null, force: true, emitUpdate: false);
                    }

                    break;

                case ConnectionState.Connecting:
                case ConnectionState.Disconnected:
                    // A DETACHING channel has its DETACH sent, and its RTL5f timer started, once the
                    // connection becomes CONNECTED (RTN19b).
                    Logger.Debug($"#{Name}: ATTACHED received in {state} state while connection is {ConnectionState}; DETACH will be sent once connected (RTL5k)");

                    if (state == ChannelState.Detached)
                    {
                        SetChannelState(ChannelState.Detaching);
                    }

                    break;

                default:
                    Logger.Debug($"#{Name}: ATTACHED received in {state} state while connection is {ConnectionState}; not sending DETACH");
                    break;
            }
        }

        public async Task<Result> DetachAsync()
        {
            return await TaskWrapper.Wrap(Detach);
        }

        public void SetOptions(ChannelOptions options, Action<bool, ErrorInfo> callback = null)
        {
            // We need to make the check before we replace the options
            var shouldReAttach = ShouldReAttach(options);
            Options = options;
            if (shouldReAttach)
            {
                Attach(null, null, callback, force: true);
            }
            else
            {
                ActionUtils.SafeExecute(() => callback?.Invoke(true, null), Logger, "SetOptions - no need to attach");
            }
        }

        public async Task<Result> SetOptionsAsync(ChannelOptions options)
        {
            void Action(Action<bool, ErrorInfo> callback) => SetOptions(options, callback);

            return await TaskWrapper.Wrap(Action);
        }

        public void Subscribe(Action<Message> handler)
        {
            if (State != ChannelState.Attached && State != ChannelState.Attaching)
            {
                Attach();
            }

            _handlers.Add(new MessageHandlerAction<Message>(handler));
        }

        public void Subscribe(string eventName, Action<Message> handler)
        {
            if (State != ChannelState.Attached && State != ChannelState.Attaching)
            {
                Attach();
            }

            _handlers.Add(eventName, handler.ToHandlerAction());
        }

        public void Unsubscribe(Action<Message> handler)
        {
            _handlers.Remove(handler.ToHandlerAction());
        }

        public void Unsubscribe(string eventName, Action<Message> handler)
        {
            _handlers.Remove(eventName, handler.ToHandlerAction());
        }

        public void Unsubscribe()
        {
            _handlers.RemoveAll();
        }

        public void Publish(string name, object data, Action<bool, ErrorInfo> callback = null, string clientId = null)
        {
            PublishImpl(new[] { new Message(name, data, clientId) }, ToResultCallback(callback));
        }

        /// <summary>Publish a single message on this channel based on a given event name and payload.</summary>
        public Task<Result<PublishResult>> PublishAsync(string name, object data, string clientId = null)
        {
            return PublishAsync(new[] { new Message(name, data, clientId) });
        }

        public void Publish(Message message, Action<bool, ErrorInfo> callback = null)
        {
            Publish(new[] { message }, callback);
        }

        public Task<Result<PublishResult>> PublishAsync(Message message)
        {
            return PublishAsync(new[] { message });
        }

        /// <summary>Publish several messages on this channel.</summary>
        public void Publish(IEnumerable<Message> messages, Action<bool, ErrorInfo> callback = null)
        {
            PublishImpl(messages, ToResultCallback(callback));
        }

        /// <summary>Publish several messages on this channel.</summary>
        public async Task<Result<PublishResult>> PublishAsync(IEnumerable<Message> messages)
        {
            var tw = new PublishTaskWrapper();
            try
            {
                PublishImpl(messages, tw.Callback);
            }
            catch (Exception ex)
            {
                tw.SetException(ex);
            }

            var failResult = Result.Fail<PublishResult>(new ErrorInfo("PublishAsync timeout expired. Message was not confirmed by the server"));
            return await tw.Task.TimeoutAfter(RealtimeClient.Options.RealtimeRequestTimeout, failResult, RealtimeClient.Options.TimerScheduler);
        }

        public Task<Result<UpdateDeleteResult>> UpdateMessageAsync(Message message, MessageOperation operation = null, IDictionary<string, string> parameters = null)
        {
            return EditMessageAsync(message, operation, parameters, MessageAction.MessageUpdate);
        }

        public Task<Result<UpdateDeleteResult>> DeleteMessageAsync(Message message, MessageOperation operation = null, IDictionary<string, string> parameters = null)
        {
            return EditMessageAsync(message, operation, parameters, MessageAction.MessageDelete);
        }

        public Task<Result<UpdateDeleteResult>> AppendMessageAsync(Message message, MessageOperation operation = null, IDictionary<string, string> parameters = null)
        {
            return EditMessageAsync(message, operation, parameters, MessageAction.MessageAppend);
        }

        public Task<Result<UpdateDeleteResult>> PatchMessageAsync(Message message, MessageOperation operation = null, IDictionary<string, string> parameters = null)
        {
            return EditMessageAsync(message, operation, parameters, MessageAction.MessagePatch);
        }

        public Task<PaginatedResult<Message>> HistoryAsync()
        {
            var query = new PaginatedRequestParams();
            return RestChannel.HistoryAsync(query);
        }

        public Task<PaginatedResult<Message>> HistoryAsync(bool untilAttach)
        {
            var query = new PaginatedRequestParams();
            if (untilAttach)
            {
                query = WithUntilAttachParameter(query); // RTL10b
            }

            return RestChannel.HistoryAsync(query);
        }

        public Task<PaginatedResult<Message>> HistoryAsync(PaginatedRequestParams query)
        {
            query = query ?? new PaginatedRequestParams();
            return RestChannel.HistoryAsync(query);
        }

        public Task<PaginatedResult<Message>> HistoryAsync(PaginatedRequestParams query, bool untilAttach)
        {
            query = query ?? new PaginatedRequestParams();
            if (untilAttach)
            {
                query = WithUntilAttachParameter(query); // RTL10b
            }

            return RestChannel.HistoryAsync(query);
        }

        public Task<Message> GetMessageAsync(string serial)
        {
            return RestChannel.GetMessageAsync(serial);
        }

        public Task<Message> GetMessageAsync(Message message)
        {
            return RestChannel.GetMessageAsync(message);
        }

        public Task<PaginatedResult<Message>> GetMessageVersionsAsync(string serial, PaginatedRequestParams query = null)
        {
            return RestChannel.GetMessageVersionsAsync(serial, query);
        }

        public Task<PaginatedResult<Message>> GetMessageVersionsAsync(Message message, PaginatedRequestParams query = null)
        {
            return RestChannel.GetMessageVersionsAsync(message, query);
        }

        public void OnError(ErrorInfo error)
        {
            ErrorReason = error; // Set or clear the error

            if (error != null)
            {
                RealtimeClient.NotifyExternalClients(() => Error?.Invoke(this, new ChannelErrorEventArgs(error)));
            }
        }

        internal void RemoveAllListeners()
        {
            AttachedAwaiter?.Dispose();
            DetachedAwaiter?.Dispose();
            _handlers.RemoveAll();
            Presence?.RemoveAllListeners();
            Annotations?.RemoveAllListeners();
            StateChanged = null;
            Error = null;
            InternalStateChanged = null;
        }

        // RTL10b. Returns a copy carrying fromSerial, so the caller's query - which may be reused, or be
        // the shared PaginatedRequestParams.Empty - is left unchanged.
        internal PaginatedRequestParams WithUntilAttachParameter(PaginatedRequestParams query)
        {
            if (State != ChannelState.Attached)
            {
                throw new AblyException("Channel is not attached. Cannot use untilAttach parameter");
            }

            var result = new PaginatedRequestParams
            {
                HttpMethod = query.HttpMethod,
                Headers = query.Headers,
                Body = query.Body,
                Path = query.Path,
                Start = query.Start,
                End = query.End,
                Limit = query.Limit,
                Direction = query.Direction,
                ExtraParameters = query.ExtraParameters != null
                    ? new Dictionary<string, string>(query.ExtraParameters)
                    : new Dictionary<string, string>(),
            };
            result.ExtraParameters["fromSerial"] = Properties.AttachSerial;
            return result;
        }

        private void EnsureCanPublish()
        {
            if (State == ChannelState.Suspended || State == ChannelState.Failed)
            {
                throw new AblyException(new ErrorInfo($"Unable to publish in {State} state", ErrorCodes.BadRequest, HttpStatusCode.BadRequest));
            }

            if (!Connection.CanPublishMessages)
            {
                throw new AblyException(new ErrorInfo($"Message cannot be published. Client is not allowed to queue messages when connection is in {Connection.State} state", ErrorCodes.BadRequest, HttpStatusCode.BadRequest));
            }
        }

        private void PublishImpl(IEnumerable<Message> messages, Action<PublishResult, ErrorInfo> callback)
        {
            EnsureCanPublish();

            var msg = new ProtocolMessage(ProtocolMessage.MessageAction.Message, Name)
            {
                Messages = messages.ToArray(),
            };

            SendMessage(msg, callback);
        }

        // RTL32a - an empty serial throws a 40003 error, as publishing in a state which refuses it throws (RTL32 mirrors RTL6c).
        private async Task<Result<UpdateDeleteResult>> EditMessageAsync(Message message, MessageOperation operation, IDictionary<string, string> parameters, MessageAction action)
        {
            // RTL32b, RTL32b1, RTL32b2, RTL32c
            var edit = Message.CreateEdit(message, operation, action);

            // RTL32g, MPD3b - a patch that cannot be sent fails before any protocol message.
            if (action == MessageAction.MessagePatch)
            {
                var patchError = MessagePatchEncoding.ValidateForSending(edit, Options);
                if (patchError != null)
                {
                    throw new AblyException(patchError);
                }
            }

            // The refusal is not wrapped, so the error code of the refusal is preserved (as for publish and annotations).
            EnsureCanPublish();

            var msg = new ProtocolMessage(ProtocolMessage.MessageAction.Message, Name)
            {
                Messages = new[] { edit },
            };

            // RTL32e
            if (parameters != null)
            {
                msg.Params = new ChannelParams();
                foreach (var parameter in parameters)
                {
                    msg.Params[parameter.Key] = parameter.Value;
                }
            }

            var tw = new PublishTaskWrapper();
            SendMessage(msg, tw.Callback);

            var failResult = Result.Fail<PublishResult>(new ErrorInfo("Message edit timeout expired. The edit was not confirmed by the server"));
            var published = await tw.Task.TimeoutAfter(RealtimeClient.Options.RealtimeRequestTimeout, failResult, RealtimeClient.Options.TimerScheduler);
            if (published.IsFailure)
            {
                return Result.Fail<UpdateDeleteResult>(published.Error);
            }

            // RTL32d - the version serial is the first serial of the ACK's res. No result, or no serial, means the
            // edit was superseded before it was published (UDR2a).
            var serials = published.Value?.Serials;
            return Result.Ok(new UpdateDeleteResult(serials != null && serials.Count > 0 ? serials[0] : null));
        }

        // RTAN1b - the connection and channel state conditions are those of publishing a message (RTL6c).
        // RTAN1c - the annotation travels in the annotations array of an ANNOTATION protocol message.
        internal void PublishAnnotation(Annotation annotation, Action<bool, ErrorInfo> callback)
        {
            EnsureCanPublish();

            var msg = new ProtocolMessage(ProtocolMessage.MessageAction.Annotation, Name)
            {
                Annotations = new[] { annotation },
            };

            SendMessage(msg, ToResultCallback(callback));
        }

        // Adapts a legacy success/error callback to the result-carrying send pipeline: error == null means success.
        private static Action<PublishResult, ErrorInfo> ToResultCallback(Action<bool, ErrorInfo> callback)
        {
            return callback == null ? (Action<PublishResult, ErrorInfo>)null : (result, error) => callback(error == null, error);
        }

        internal void SetChannelState(ChannelState state, ProtocolMessage protocolMessage)
        {
            SetChannelState(state, protocolMessage?.Error, protocolMessage);
        }

        private void SetChannelState(ChannelState state, bool emitUpdate)
        {
            SetChannelState(state, null, null, emitUpdate);
        }

        internal void SetChannelState(ChannelState state, ErrorInfo error = null, ProtocolMessage protocolMessage = null, bool emitUpdate = false)
        {
            if (Logger.IsDebug)
            {
                var errorMessage = error != null ? "Error: " + error : string.Empty;
                Logger.Debug($"#{Name}: Changing state to: '{state}'. {errorMessage}");
            }

            OnError(error);

            // never emit a ChannelState ChannelEvent for a state equal to the previous state (RTL2g)
            if (!emitUpdate && State == state)
            {
                Logger.Debug($"#{Name}: Duplicate state '{state}' received, not updating.");
                return;
            }

            ChannelEvent channelEvent = emitUpdate ? ChannelEvent.Update : (ChannelEvent)state;

            var channelStateChange = new ChannelStateChange(channelEvent, state, State, error, protocolMessage);
            HandleStateChange(state, error, protocolMessage);

            InternalStateChanged?.Invoke(this, channelStateChange);

            // Notify external client using the thread they subscribe on
            RealtimeClient.NotifyExternalClients(() =>
            {
                try
                {
                    StateChanged?.Invoke(this, channelStateChange);
                }
                catch (Exception ex)
                {
                    Logger.Error($"Error notifying event handlers for state change: {state}", ex);
                }

                Emit(channelEvent, channelStateChange);
            });
        }

        private void HandleStateChange(ChannelState state, ErrorInfo error, ProtocolMessage protocolMessage)
        {
            if (Logger.IsDebug)
            {
                Logger.Debug($"HandleStateChange state change from {State} to {state}");
            }

            // RTL15b2 - "If the channel enters the DETACHED or FAILED state, it must clear its
            // channelSerial. (Unlike previous spec versions, it must not clear it when entering the
            // SUSPENDED state)." Retaining it in SUSPENDED lets a channel suspended by an RTL4f
            // attach timeout carry its serial on the reattach RTL4c1 asks for.
            if (state == ChannelState.Detached || state == ChannelState.Failed)
            {
                Properties.ChannelSerial = null;
            }

            var previousState = State;
            State = state;

            switch (state)
            {
                case ChannelState.Attaching:
                    DetachedAwaiter.Fail(new ErrorInfo("Channel transitioned to Attaching", ErrorCodes.InternalError));
                    break;
                case ChannelState.Detaching:
                    AttachedAwaiter.Fail(new ErrorInfo("Channel transitioned to detaching", ErrorCodes.InternalError));
                    break;
                case ChannelState.Attached:
                    _retryCount = 0;
                    break;
                case ChannelState.Detached:
                    /* RTL13a check for unexpected detach */
                    switch (previousState)
                    {
                        /* (RTL13a) If the channel is in the @ATTACHED@ or @SUSPENDED@ states,
                         an attempt to reattach the channel should be made immediately */
                        case ChannelState.Attached:
                        case ChannelState.Suspended:
                            // TODO: Cleanup - I don't think we need that
                            // SetChannelState(ChannelState.Detached, error, protocolMessage);
                            Reattach(error, protocolMessage);
                            break;

                        case ChannelState.Attaching:
                            // Since attachtimeout will transition state to suspended, no need to suspend it twice
                            AttachedAwaiter.Fail(new ErrorInfo("Channel transitioned to suspended", ErrorCodes.InternalError));
                            /* RTL13b says we need to become suspended, but continue to retry */
                            Logger.Debug($"Server initiated detach for channel {Name} whilst attaching; moving to suspended");
                            SetChannelState(ChannelState.Suspended, error, protocolMessage);
                            ReattachAfterTimeout(error, protocolMessage);
                            break;

                        case ChannelState.Initialized:
                        case ChannelState.Detaching:
                        case ChannelState.Detached:
                        case ChannelState.Failed:
                            // Nothing to do here.
                            break;

                        default:
                            throw new ArgumentOutOfRangeException();
                    }

                    Presence.ChannelDetachedOrFailed(error);

                    break;
                case ChannelState.Failed:
                    _retryCount = 0;
                    AttachedAwaiter.Fail(error);
                    DetachedAwaiter.Fail(error);
                    Presence.ChannelDetachedOrFailed(error);
                    break;
                case ChannelState.Suspended:
                    Presence.ChannelSuspended(error);
                    break;
            }
        }

        private void Reattach(ErrorInfo error, ProtocolMessage msg)
        {
            try
            {
                Attach(error, msg, (success, info) =>
                {
                    if (!success)
                    {
                        // If the attach timed out the channel will set SUSPENDED (as described by RTL4f and RTL13b)
                        if (State == ChannelState.Suspended)
                        {
                            ReattachAfterTimeout(error, msg);
                        }
                    }
                });
            }
            catch (Exception e)
            {
                Logger.Error("Reattach channel failed; channel = " + Name, e);
            }
        }

        /// <summary>
        /// should only be called when the channel gets into SUSPENDED.
        /// RTL13b.
        /// </summary>
        private void ReattachAfterTimeout(ErrorInfo error, ProtocolMessage msg)
        {
            _retryCount++;

            var retryTimeout = TimeSpan.FromMilliseconds(ReconnectionStrategy.
                GetRetryTime(RealtimeClient.Options.ChannelRetryTimeout.TotalMilliseconds, _retryCount));

            // We capture the task but ignore it to make sure an error doesn't take down
            // the thread
            _ = Task.Run(async () =>
            {
                await RealtimeClient.Options.TimerScheduler.Delay(retryTimeout);

                // only retry if the connection is connected (RTL13c)
                if (Connection.State == ConnectionState.Connected)
                {
                    Reattach(error, msg);
                }
            }).ConfigureAwait(false);
        }

        internal void OnMessage(Message message)
        {
            var channelHandlers = _handlers.GetHandlers().ToList();
            if (Logger.IsDebug)
            {
                Logger.Debug($"Notifying {channelHandlers.Count} handlers in #{Name} channel");
            }

            foreach (var handler in channelHandlers)
            {
                var loopHandler = handler;
                RealtimeClient.NotifyExternalClients(() => loopHandler.SafeHandle(message, Logger));
            }

            if (message.Name.IsNotEmpty())
            {
                var namedHandlers = _handlers.GetHandlers(message.Name).ToList();
                if (Logger.IsDebug)
                {
                    Logger.Debug($"Notifying {namedHandlers.Count} handlers for messages {message.Name} in #{Name} channel");
                }

                foreach (var specificHandler in namedHandlers)
                {
                    var loopHandler = specificHandler;
                    RealtimeClient.NotifyExternalClients(() => loopHandler.SafeHandle(message, Logger));
                }
            }
        }

        private void SendMessage(ProtocolMessage protocolMessage, Action<PublishResult, ErrorInfo> callback = null)
        {
            if (Logger.IsDebug)
            {
                Logger.Debug($"RealtimeChannel.SendMessage:{protocolMessage.Action}");
            }

            ConnectionManager.Send(protocolMessage, callback, Options);
        }

        internal void EmitErrorUpdate(ErrorInfo errorInfo, bool resumed, ProtocolMessage message = null)
        {
            Emit(ChannelEvent.Update, new ChannelStateChange(ChannelEvent.Update, State, State, errorInfo, resumed)
            {
                ProtocolMessage = message,
            });
        }

        internal bool ShouldReAttach(ChannelOptions options)
        {
            bool isAttachedOrAttaching = State == ChannelState.Attached || State == ChannelState.Attaching;
            bool hasModesWhichAreDifferentThanCurrentOptions =
                (options.Modes.All(x => _options.Modes.Contains(x)) &&
                _options.Modes.All(x => options.Modes.Contains(x))) == false;
            bool hasParamsWhichAreDifferentThanCurrentOptions =
                (options.Params.All(x => _options.Params.Contains(x))
                && _options.Params.All(x => options.Params.Contains(x))) == false;

            return isAttachedOrAttaching && (hasModesWhichAreDifferentThanCurrentOptions || hasParamsWhichAreDifferentThanCurrentOptions);
        }

        public JObject GetCurrentState()
        {
            var state = new JObject
            {
                ["name"] = Name,
                ["options"] = JObject.FromObject(_options),
                ["state"] = JToken.FromObject(_state),
                ["timers"] = JObject.FromObject(new
                {
                    awaitTimer = AttachedAwaiter.Waiting,
                    detachTimer = DetachedAwaiter.Waiting,
                }),
                ["emitters"] = GetState(),
                ["handlers"] = _handlers.GetState(),
                ["presence"] = Presence.GetState(),
            };
            return state;
        }
    }
}
