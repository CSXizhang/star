using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace StardewAI.Companion.Mod.Transport;

public delegate void TransportLogger(string message, string level = "Info");

public sealed class WebSocketTransportServer : ITransportServer
{
    private const int MaxMessageSizeBytes = 65536; // 64 KB
    private const int MaxObservationResultBytes = 2 * 1024 * 1024;
    private const int MaxJsonDepth = 32;

    private readonly int _maxNormalOutboundCapacity;
    private readonly int _maxCriticalOutboundCapacity;

    private sealed record OutboundItem(EnvelopeDto Envelope, bool IsCritical, long Generation);

    private readonly HttpListener _listener;
    private readonly BoundedMessageQueue _queue;
    private readonly IdempotencyManager _idempotencyManager;
    private readonly ITransportHandler _handler;
    private readonly TransportLogger? _logger;
    private readonly object _stateLock = new();

    // Outbound async queuing (dedicated sender task) tagged with socket generation
    private readonly Queue<OutboundItem> _outboundCriticalQueue = new();
    private readonly Queue<OutboundItem> _outboundNormalQueue = new();
    private readonly SemaphoreSlim _outboundSignal = new(0);
    private readonly object _outboundLock = new();

    private WebSocket? _activeSocket;
    private long _socketGeneration;
    private CancellationTokenSource? _serverCts;
    private CancellationTokenSource? _socketCts;
    private Task? _listenerLoopTask;
    private Task? _senderTask;

    private string? _saveId;
    private string? _gameSessionId;
    private readonly string _senderInstanceId;
    private long _outgoingSequenceNumber;
    private bool _disposed;
    private bool _initialSnapshotPending;

    // Disconnect events pending for main thread dispatch across generations
    private readonly Queue<(long Generation, string Reason)> _pendingDisconnects = new();
    private readonly object _disconnectLock = new();

    public int Port { get; }
    public string SessionToken { get; }
    public TransportState State { get; private set; } = TransportState.Disconnected;
    public bool IsClientConnected => _activeSocket is { State: WebSocketState.Open };
    public string? ActiveCommandId { get; private set; }
    public IdempotencyManager Idempotency => _idempotencyManager;

    private WebSocket? _chatSocket;
    private long _chatSocketGeneration;
    private CancellationTokenSource? _chatSocketCts;
    private readonly Queue<ChatReplyPayload> _pendingChatReplies = new();
    private readonly BoundedMessageQueue _pendingChatCommands = new();
    private readonly Queue<LifeChatReplyPayload> _pendingLifeChatReplies = new();
    private readonly Queue<LifeProfileStatePayload> _pendingLifeProfileStates = new();
    private readonly Queue<LifeMemoryStatePayload> _pendingLifeMemoryStates = new();
    private readonly Queue<LifeCarePayload> _pendingLifeCarePayloads = new();
    private readonly Queue<LifeMilestonesStatePayload> _pendingLifeMilestonesStates = new();
    private readonly object _chatLock = new();
    private readonly SemaphoreSlim _chatSendLock = new(1, 1);
    private readonly Queue<(long Generation, string Reason, bool SendFailure)> _pendingChatProblems = new();
    private long _chatSendFailureGeneration = -1;
    private WorldSnapshotPayload? _lastSnapshot;
    private long _lastSnapshotRevision;

    public bool IsChatConnected => _chatSocket is { State: WebSocketState.Open };
    public long ChatGeneration => Interlocked.Read(ref _chatSocketGeneration);
    public event Action<ChatReplyPayload>? OnChatReplyReceived;
    public event Action<ConnectionStatePayload>? OnConnectionStateReceived;
    public Task<bool> SendConnectionSourceAsync(string requestId, string source) => SendChatEnvelopeAsync(
        CreateEnvelope("connection.source.set", new JsonObject { ["requestId"] = requestId, ["source"] = source }));
    public event Action<AutonomyStatePayload>? OnAutonomyStateReceived;
    public event Action<string?, string?, string>? OnChatChannelProblem;
    public string ActorMode { get; set; } = "companion";
    public bool SupportsThinkingPause { get; set; }
    public long? ActorMultiplayerId { get; set; }
    public event Action<string, JsonObject>? OnPlayerMessage;
    public Task<bool> SendPlayerAuthorityAsync(string owner,string reason) => SendChatEnvelopeAsync(CreateEnvelope("player.authority",new JsonObject { ["owner"]=owner,["reason"]=reason,["saveId"]=_saveId }));
    public event Action<LifeChatReplyPayload>? OnLifeChatReplyReceived;
    public event Action<LifeProfileStatePayload>? OnLifeProfileStateReceived;
    public event Action<LifeMemoryStatePayload>? OnLifeMemoryStateReceived;
    public event Action<LifeCarePayload>? OnLifeCareReceived;
    public event Action<LifeMilestonesStatePayload>? OnLifeMilestonesStateReceived;


    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = MaxJsonDepth,
        WriteIndented = false
    };

    public WebSocketTransportServer(
        int port,
        string? sessionToken,
        ITransportHandler handler,
        string? saveId = null,
        string? gameSessionId = null,
        TransportLogger? logger = null,
        int maxNormalOutboundCapacity = 128,
        int maxCriticalOutboundCapacity = 64,
        string? completedArchiveDirectory = null)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _logger = logger;
        _saveId = saveId;
        _gameSessionId = gameSessionId;
        _senderInstanceId = $"mod-{Guid.NewGuid():N}"[..12];
        _maxNormalOutboundCapacity = maxNormalOutboundCapacity > 0 ? maxNormalOutboundCapacity : 128;
        _maxCriticalOutboundCapacity = maxCriticalOutboundCapacity > 0 ? maxCriticalOutboundCapacity : 64;

        Port = port > 0 ? port : GetAvailablePort();
        SessionToken = string.IsNullOrWhiteSpace(sessionToken)
            ? GenerateSecureToken()
            : sessionToken;

        _queue = new BoundedMessageQueue(maxNormalCapacity: 64, maxPriorityCapacity: 16);
        _idempotencyManager = new IdempotencyManager(maxCapacity: 256, completedArchiveDirectory: completedArchiveDirectory);

        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
    }

    public WebSocketTransportServer(
        int port,
        string? sessionToken,
        ITransportHandler handler,
        string? saveId,
        string? gameSessionId,
        Action<string>? simpleLogger,
        string? completedArchiveDirectory = null)
        : this(port, sessionToken, handler, saveId, gameSessionId,
            simpleLogger != null ? new TransportLogger((msg, _) => simpleLogger(msg)) : (TransportLogger?)null,
            completedArchiveDirectory: completedArchiveDirectory)
    {
    }

    public WebSocketTransportServer(
        int port,
        string? sessionToken,
        ITransportHandler handler,
        string? saveId,
        string? gameSessionId,
        Action<string, StardewModdingAPI.LogLevel>? smapiLogger,
        string? completedArchiveDirectory = null)
        : this(port, sessionToken, handler, saveId, gameSessionId,
            smapiLogger != null ? new TransportLogger((msg, level) => smapiLogger(msg, ParseSmapiLevel(level))) : (TransportLogger?)null,
            completedArchiveDirectory: completedArchiveDirectory)
    {
    }

    private static StardewModdingAPI.LogLevel ParseSmapiLevel(string level) => level switch
    {
        "Warn" or "Warning" => StardewModdingAPI.LogLevel.Warn,
        "Error" => StardewModdingAPI.LogLevel.Error,
        "Trace" => StardewModdingAPI.LogLevel.Trace,
        _ => StardewModdingAPI.LogLevel.Info
    };

    public void SetGameSession(string saveId, string gameSessionId)
    {
        lock (_stateLock)
        {
            _saveId = saveId;
            _gameSessionId = gameSessionId;
        }
    }

    public void Start()
    {
        lock (_stateLock)
        {
            if (State != TransportState.Disconnected && State != TransportState.Offline)
            {
                return;
            }

            _serverCts = new CancellationTokenSource();
            _listener.Start();
            State = TransportState.Listening;
            _listenerLoopTask = Task.Run(() => AcceptLoopAsync(_serverCts.Token));
            _logger?.Invoke($"WebSocket transport server listening on 127.0.0.1:{Port}");
        }
    }

    public void Stop()
    {
        lock (_stateLock)
        {
            if (State == TransportState.Disconnected)
            {
                return;
            }

            _serverCts?.Cancel();
            try
            {
                if (_listener.IsListening)
                {
                    _listener.Stop();
                }
            }
            catch (Exception ex)
            {
                _logger?.Invoke($"Error stopping HttpListener: {ex.Message}", "Warn");
            }

            CloseActiveSocketNonBlocking("Server stopping");
            _queue.Clear();
            ClearOutboundQueues();
            ActiveCommandId = null;
            State = TransportState.Disconnected;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener.IsListening)
        {
            try
            {
                var context = await _listener.GetContextAsync().ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    context.Response.Abort();
                    break;
                }

                _logger?.Invoke($"Incoming connection from {context.Request.RemoteEndPoint} (Method={context.Request.HttpMethod}, Path={context.Request.Url?.AbsolutePath}, IsWebSocket={context.Request.IsWebSocketRequest})", "Trace");

                // Security: Validate loopback origin only
                if (!IPAddress.IsLoopback(context.Request.RemoteEndPoint.Address))
                {
                    _logger?.Invoke($"Rejected non-loopback connection from {context.Request.RemoteEndPoint} (403 Forbidden)", "Warn");
                    context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                    context.Response.ContentLength64 = 0;
                    context.Response.Close();
                    continue;
                }

                // Security: Session token authentication (prefer header over query)
                if (!ValidateSessionToken(context.Request))
                {
                    bool hasAuth = !string.IsNullOrEmpty(context.Request.Headers["Authorization"]);
                    bool hasQuery = !string.IsNullOrEmpty(context.Request.QueryString["token"]);
                    _logger?.Invoke($"Rejected unauthorized connection from {context.Request.RemoteEndPoint} (401 Unauthorized, HasAuthHeader={hasAuth}, HasQueryToken={hasQuery})", "Warn");
                    context.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
                    context.Response.ContentLength64 = 0;
                    context.Response.Close();
                    continue;
                }

                // Validate WebSocket upgrade request
                if (!context.Request.IsWebSocketRequest)
                {
                    string upgrade = context.Request.Headers["Upgrade"] ?? "<none>";
                    string conn = context.Request.Headers["Connection"] ?? "<none>";
                    _logger?.Invoke($"Rejected non-WebSocket request from {context.Request.RemoteEndPoint} (400 BadRequest, Upgrade='{upgrade}', Connection='{conn}')", "Warn");
                    context.Response.StatusCode = (int)HttpStatusCode.BadRequest;
                    context.Response.ContentLength64 = 0;
                    context.Response.Close();
                    continue;
                }

                // Route /chat to dedicated chat channel
                if (string.Equals(context.Request.Url?.AbsolutePath.TrimEnd('/'), "/chat", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleChatConnectionAsync(context, ct).ConfigureAwait(false);
                    continue;
                }

                // Enforce single connected client for skill execution
                lock (_stateLock)
                {
                    if (_activeSocket != null && _activeSocket.State == WebSocketState.Open)
                    {
                        _logger?.Invoke($"Rejected concurrent connection from {context.Request.RemoteEndPoint} (409 Conflict, active socket exists in generation {_socketGeneration})", "Warn");
                        context.Response.StatusCode = (int)HttpStatusCode.Conflict;
                        context.Response.ContentLength64 = 0;
                        context.Response.Close();
                        continue;
                    }
                }

                _logger?.Invoke($"Accepting WebSocket connection from {context.Request.RemoteEndPoint}...", "Info");
                var wsContext = await context.AcceptWebSocketAsync(subProtocol: null).ConfigureAwait(false);
                long gen = Interlocked.Increment(ref _socketGeneration);

                lock (_stateLock)
                {
                    // Clean up previous socket CTS
                    _socketCts?.Cancel();
                    _socketCts?.Dispose();
                    _socketCts = new CancellationTokenSource();

                    _activeSocket = wsContext.WebSocket;
                    State = TransportState.Handshaking;
                    // NOTE: DO NOT clear _pendingDisconnects! Any pending disconnect from a previous
                    // generation must be preserved and delivered on the main thread in Update()
                    // before new executable commands are accepted.
                }

                // Reset outgoing sequence number for the new socket generation
                Interlocked.Exchange(ref _outgoingSequenceNumber, 0);

                // Purge stale messages from previous generations
                _queue.PurgeOlderThanGeneration(gen);
                ClearOutboundQueuesOlderThan(gen);

                _logger?.Invoke($"WebSocket client connected (generation {gen}) from {context.Request.RemoteEndPoint}. Awaiting handshake.", "Info");

                // Start dedicated background sender and receiver loops
                var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _socketCts.Token);
                _senderTask = Task.Run(() => SendLoopAsync(wsContext.WebSocket, gen, combinedCts.Token), combinedCts.Token);
                _ = Task.Run(() => ReceiveLoopAsync(wsContext.WebSocket, gen, combinedCts.Token), combinedCts.Token);
            }
            catch (HttpListenerException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    _logger?.Invoke($"AcceptLoop exception: {ex.Message}", "Warn");
                }
            }
        }
    }

    private bool ValidateSessionToken(HttpListenerRequest request)
    {
        // 1. Prefer Authorization header: Bearer <token>
        var authHeader = request.Headers["Authorization"];
        if (!string.IsNullOrEmpty(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var bearerToken = authHeader[7..].Trim();
            if (CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(bearerToken),
                    Encoding.UTF8.GetBytes(SessionToken)))
            {
                return true;
            }
        }

        // 2. Fall back to query string: ?token=<token>
        var queryToken = request.QueryString["token"];
        if (!string.IsNullOrEmpty(queryToken) &&
            CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(queryToken),
                Encoding.UTF8.GetBytes(SessionToken)))
        {
            return true;
        }

        return false;
    }

    private async Task ReceiveLoopAsync(WebSocket socket, long gen, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        _logger?.Invoke($"ReceiveLoop started for generation {gen}.", "Trace");

        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;

                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        _logger?.Invoke($"Client initiated WebSocket close in generation {gen} (CloseStatus={result.CloseStatus}, Description='{result.CloseStatusDescription}').", "Info");
                        ScheduleDisconnect(gen, "Client requested close");
                        return;
                    }

                    if (ms.Length + result.Count > MaxMessageSizeBytes)
                    {
                        _logger?.Invoke($"Message exceeded maximum size limit ({MaxMessageSizeBytes} bytes) in generation {gen}. Closing socket.", "Warn");
                        ScheduleDisconnect(gen, "Message too big");
                        return;
                    }

                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    var jsonString = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    _logger?.Invoke($"Received text frame ({ms.Length} bytes) in generation {gen}.", "Trace");
                    ProcessIncomingRawMessage(jsonString, gen);
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger?.Invoke($"ReceiveLoop cancelled for generation {gen}.", "Trace");
        }
        catch (WebSocketException ex)
        {
            _logger?.Invoke($"WebSocket receive error in generation {gen}: {ex.WebSocketErrorCode} - {ex.Message}", "Warn");
            ScheduleDisconnect(gen, "WebSocket exception");
        }
        catch (Exception ex)
        {
            _logger?.Invoke($"ReceiveLoop unexpected error in generation {gen}: {ex.Message}", "Error");
            ScheduleDisconnect(gen, "Unexpected error");
        }
        finally
        {
            _logger?.Invoke($"ReceiveLoop exited for generation {gen}.", "Trace");
        }
    }

    private void ProcessIncomingRawMessage(string json, long gen)
    {
        EnvelopeDto? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<EnvelopeDto>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            _logger?.Invoke($"Failed to deserialize message: {ex.Message}", "Warn");
            _ = SendProtocolErrorAsync("MALFORMED_JSON", "Envelope JSON could not be parsed.");
            return;
        }

        if (envelope == null)
        {
            _ = SendProtocolErrorAsync("EMPTY_MESSAGE", "Envelope cannot be null.");
            return;
        }

        if (envelope.ProtocolVersion != "0.1")
        {
            _ = SendProtocolErrorAsync("UNSUPPORTED_PROTOCOL", "Protocol version must be 0.1.", envelope.MessageId);
            return;
        }

        if (envelope.SequenceNumber < 0)
        {
            _ = SendProtocolErrorAsync("INVALID_SEQUENCE", "Sequence number must be non-negative.", envelope.MessageId);
            return;
        }

        if (string.IsNullOrWhiteSpace(envelope.MessageType))
        {
            _ = SendProtocolErrorAsync("MISSING_MESSAGE_TYPE", "MessageType cannot be empty.", envelope.MessageId);
            return;
        }

        if (string.IsNullOrWhiteSpace(envelope.MessageId))
        {
            _ = SendProtocolErrorAsync("MISSING_MESSAGE_ID", "MessageId cannot be empty.", envelope.MessageId);
            return;
        }

        // Handle Handshake runtime.hello immediately on network thread
        if (string.Equals(envelope.MessageType, "runtime.hello", StringComparison.OrdinalIgnoreCase))
        {
            HandleRuntimeHello(envelope);
            return;
        }

        // Enqueue to main-thread bounded queue
        // Enqueue to main-thread bounded queue tagged with receiving socket generation
        if (!_queue.TryEnqueue(envelope, gen, out bool purgedQueuedCommand))
        {
            if (purgedQueuedCommand)
            {
                _logger?.Invoke($"Command {envelope.MessageId} cancelled before execution; purged.", "Info");
            }
            else
            {
                _logger?.Invoke("Queue full. Shedding message.", "Warn");
                _ = SendProtocolErrorAsync("QUEUE_FULL", "Main thread queue capacity exceeded.", envelope.MessageId);
            }
        }
    }

    private void HandleRuntimeHello(EnvelopeDto helloEnvelope)
    {
        lock (_stateLock)
        {
            _logger?.Invoke($"Received runtime.hello in generation {_socketGeneration} (sender={helloEnvelope.SenderInstanceId}, protocolVersion={helloEnvelope.ProtocolVersion}).", "Info");

            var welcomePayload = new ModWelcomePayload(
                SelectedProtocolVersion: "0.1",
                ModVersion: "0.1.0",
                GameVersion: "1.6.15",
                SmapiVersion: "4.2.1",
                LifecycleState: "syncing",
                Skills: ActorMode == "player"
                    ? new[] { "navigate-to", "water-zone", "harvest-zone", "open-chest", "open-shop", "deposit-chest", "organize-chest", "withdraw-chest", "hoe-tiles", "plant-seeds", "ship-items", "purchase-items", "sleep", "wait", "refill-watering-can", "clear-debris", "cut-grass", "apply-fertilizer", "pickup-items" }
                    : new[] { "water-zone", "harvest-zone", "deposit-chest", "organize-chest", "hoe-tiles", "plant-seeds", "ship-items", "withdraw-chest", "wait" },
                ActorMode: ActorMode, ActorMultiplayerId: ActorMultiplayerId,
                CommandResultQuery: true
            );

            var welcomeJson = JsonSerializer.SerializeToNode(welcomePayload, JsonOptions)!.AsObject();
            welcomeJson["supportsThinkingPause"] = ActorMode == "player" && SupportsThinkingPause;
            var welcomeEnvelope = CreateEnvelope("mod.welcome", welcomeJson, helloEnvelope.MessageId);

            EnqueueOutbound(welcomeEnvelope, isCritical: true, _socketGeneration);

            State = TransportState.Syncing;
            _initialSnapshotPending = true;
            _logger?.Invoke($"Handshake accepted in generation {_socketGeneration}. Sent mod.welcome. Initial snapshot pending.", "Info");
        }
    }

    /// <summary>
    /// Dedicated background loop that handles non-blocking asynchronous outbound frame transmission.
    /// Eliminates synchronous GetAwaiter().GetResult() blocking of the game thread.
    /// </summary>
    private async Task SendLoopAsync(WebSocket socket, long gen, CancellationToken ct)
    {
        _logger?.Invoke($"SendLoop started for generation {gen}.", "Trace");
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                await _outboundSignal.WaitAsync(ct).ConfigureAwait(false);

                OutboundItem? item = null;
                lock (_outboundLock)
                {
                    if (_outboundCriticalQueue.Count > 0)
                    {
                        item = _outboundCriticalQueue.Dequeue();
                    }
                    else if (_outboundNormalQueue.Count > 0)
                    {
                        item = _outboundNormalQueue.Dequeue();
                    }
                }

                if (item == null)
                {
                    continue;
                }

                // Discard outbound item if it belongs to a stale socket generation
                if (item.Generation != gen)
                {
                    _logger?.Invoke($"Discarding outbound envelope {item.Envelope.MessageType} for stale generation {item.Generation} (current: {gen})", "Info");
                    continue;
                }

                // Monotonic outgoing sequence number assigned in ACTUAL send order right before wire transmission
                long seq = Interlocked.Increment(ref _outgoingSequenceNumber) - 1;
                var envelopeToSend = item.Envelope with { SequenceNumber = seq };

                var json = JsonSerializer.Serialize(envelopeToSend, JsonOptions);
                var bytes = Encoding.UTF8.GetBytes(json);

                int outboundLimit = envelopeToSend.MessageType == "skill.result" &&
                    IsObservationSkill(envelopeToSend.Payload["skillId"]?.ToString())
                    ? MaxObservationResultBytes : MaxMessageSizeBytes;
                if (bytes.Length > outboundLimit)
                {
                    _logger?.Invoke("Outgoing envelope exceeds max frame size. Dropping.", "Warn");
                    continue;
                }

                using var sendTimeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, sendTimeoutCts.Token);

                await socket.SendAsync(
                    new ArraySegment<byte>(bytes),
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    linkedCts.Token
                ).ConfigureAwait(false);
                _logger?.Invoke($"Sent envelope {envelopeToSend.MessageType} (seq={seq}) to wire in generation {gen}.", "Trace");
            }
        }
        catch (OperationCanceledException)
        {
            _logger?.Invoke($"SendLoop cancelled for generation {gen}.", "Trace");
        }
        catch (Exception ex)
        {
            _logger?.Invoke($"SendLoop error in generation {gen}: {ex.Message}", "Warn");
            ScheduleDisconnect(gen, "Send failure");
        }
        finally
        {
            _logger?.Invoke($"SendLoop exited for generation {gen}.", "Trace");
        }
    }

    private void EnqueueOutbound(EnvelopeDto envelope, bool isCritical, long gen)
    {
        lock (_outboundLock)
        {
            if (isCritical)
            {
                if (_outboundCriticalQueue.Count < _maxCriticalOutboundCapacity)
                {
                    _outboundCriticalQueue.Enqueue(new OutboundItem(envelope, IsCritical: true, Generation: gen));
                    _outboundSignal.Release();
                }
                else
                {
                    _logger?.Invoke("Outbound critical queue saturated; triggering explicit disconnect with cached replay outcome retained.", "Error");
                    // Critical overflow: trigger explicit disconnect and backpressure failure instead of dropping silently.
                    // Cached outcome in IdempotencyManager is preserved so client can recover outcome on reconnect.
                    ScheduleDisconnect(gen, "BACKPRESSURE_CRITICAL_OVERFLOW: Critical outbound queue saturated");
                }
            }
            else
            {
                if (_outboundNormalQueue.Count < _maxNormalOutboundCapacity)
                {
                    _outboundNormalQueue.Enqueue(new OutboundItem(envelope, IsCritical: false, Generation: gen));
                    _outboundSignal.Release();
                }
                else
                {
                    _logger?.Invoke("Outbound normal queue full; shedding message.", "Warn");
                }
            }
        }
    }

    private void ClearOutboundQueuesOlderThan(long activeGeneration)
    {
        lock (_outboundLock)
        {
            var criticalItems = _outboundCriticalQueue.Where(i => i.Generation == activeGeneration).ToList();
            _outboundCriticalQueue.Clear();
            foreach (var item in criticalItems)
            {
                _outboundCriticalQueue.Enqueue(item);
            }

            var normalItems = _outboundNormalQueue.Where(i => i.Generation == activeGeneration).ToList();
            _outboundNormalQueue.Clear();
            foreach (var item in normalItems)
            {
                _outboundNormalQueue.Enqueue(item);
            }
        }
    }

    private void ClearOutboundQueues()
    {
        lock (_outboundLock)
        {
            _outboundCriticalQueue.Clear();
            _outboundNormalQueue.Clear();
        }
    }

    /// <summary>
    /// Thread-safe generation-scoped disconnect schedule.
    /// Does NOT call handler callbacks on the network thread; queues disconnect for Update().
    /// </summary>
    private void ScheduleDisconnect(long gen, string reason)
    {
        lock (_stateLock)
        {
            if (gen != _socketGeneration || State == TransportState.Disconnected)
            {
                return;
            }

            State = TransportState.Offline;
            lock (_disconnectLock)
            {
                _pendingDisconnects.Enqueue((gen, reason));
            }
            CloseActiveSocketNonBlocking(reason);
        }

        _logger?.Invoke($"WebSocket disconnect scheduled for main thread (gen {gen}): {reason}", "Info");
    }

    private void CloseActiveSocketNonBlocking(string reason)
    {
        var socket = _activeSocket;
        _activeSocket = null;
        _socketCts?.Cancel();
        _logger?.Invoke($"CloseActiveSocket non-blocking initiated: {reason}", "Trace");

        if (socket != null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (socket.State == WebSocketState.Open)
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, reason, cts.Token).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Suppress network tear-down exceptions
                }
                finally
                {
                    socket.Dispose();
                }
            });
        }
    }

    private const int MaxEnvelopesPerTick = 32;
    private static readonly TimeSpan MaxTickProcessingTime = TimeSpan.FromMilliseconds(4);

    /// <summary>
    /// Called every tick on SMAPI's GameLoop.UpdateTicked on the main game thread.
    /// Drains the bounded message queue and executes callbacks against ITransportHandler.
    /// </summary>
    public void Update()
    {
        // Only the current chat generation may report an asynchronous send failure.
        // Prefer its concrete send reason over the resulting generic receive exit.
        lock (_chatLock)
        {
            var problems = _pendingChatProblems.Where(p => p.Generation == _chatSocketGeneration).ToList();
            _pendingChatProblems.Clear();
            if (problems.Count > 0)
            {
                var problem = problems.FirstOrDefault(p => p.SendFailure);
                if (!problem.SendFailure) problem = problems[0];
                OnChatChannelProblem?.Invoke(null, null, problem.Reason);
            }
        }
        // 1. Process and deliver pending disconnect callbacks on the main game thread.
        // This MUST be delivered before processing any new incoming commands or snapshots
        // to ensure active tasks from the previous generation are cancelled first.
        List<(long Gen, string Reason)> disconnectsToDeliver = new();
        lock (_disconnectLock)
        {
            while (_pendingDisconnects.Count > 0)
            {
                disconnectsToDeliver.Add(_pendingDisconnects.Dequeue());
            }
        }

        foreach (var (discGen, reason) in disconnectsToDeliver)
        {
            _logger?.Invoke($"Delivering disconnect callback on main thread for generation {discGen}: {reason}", "Info");
            ActiveCommandId = null;
            try
            {
                _handler.OnTransportDisconnected(reason);
            }
            catch (Exception ex)
            {
                _logger?.Invoke($"Error in OnTransportDisconnected: {ex.Message}", "Error");
            }
        }

        // 2. Process initial snapshot once handshake is accepted for the current connection
        if (_initialSnapshotPending && (State == TransportState.Syncing || State == TransportState.Ready))
        {
            _initialSnapshotPending = false;
            try
            {
                var snapshot = _handler.CaptureCurrentSnapshot(worldRevision: 1);
                _ = SendSnapshotAsync(snapshot, worldRevision: 1);
                lock (_stateLock)
                {
                    State = TransportState.Ready;
                }
                _logger?.Invoke("Initial snapshot sent. Transport is now Ready.");
            }
            catch (Exception ex)
            {
                _logger?.Invoke($"Error capturing initial snapshot: {ex.Message}", "Error");
            }
        }

        // Chat cancellation uses the same main-thread handler, with its own socket
        // generation and the session checked again at dispatch time.
        while (_pendingChatCommands.TryDequeue(out var chatCommand, out long chatGeneration))
        {
            if (chatCommand != null && chatGeneration == ChatGeneration
                && chatCommand.SaveId == _saveId && chatCommand.GameSessionId == _gameSessionId)
                ProcessMainThreadEnvelope(chatCommand);
        }

        // 3. Drain pending messages from the main-thread bounded queue with per-tick count and time budget
        var sw = Stopwatch.StartNew();
        int processedCount = 0;

        while (processedCount < MaxEnvelopesPerTick && sw.Elapsed < MaxTickProcessingTime && _queue.TryDequeue(out var envelope, out long msgGen))
        {
            if (envelope == null)
            {
                continue;
            }

            // Stale socket cross-talk prevention: discard messages from older socket generations
            if (msgGen != _socketGeneration)
            {
                _logger?.Invoke($"Dropping stale incoming envelope {envelope.MessageId} from generation {msgGen} (current: {_socketGeneration})", "Info");
                continue;
            }

            ProcessMainThreadEnvelope(envelope);
            processedCount++;
        }

        // 4. Drain pending chat replies from agent bridge and deliver callbacks on main thread
        List<ChatReplyPayload> chatRepliesToDeliver = new();
        lock (_chatLock)
        {
            while (_pendingChatReplies.Count > 0)
            {
                chatRepliesToDeliver.Add(_pendingChatReplies.Dequeue());
            }
        }

        foreach (var chatReply in chatRepliesToDeliver)
        {
            try
            {
                OnChatReplyReceived?.Invoke(chatReply);
            }
            catch (Exception ex)
            {
                _logger?.Invoke($"Error delivering OnChatReplyReceived callback: {ex.Message}", "Error");
            }
        }

        // 5. Drain life.* queued payloads and deliver on main thread
        List<LifeChatReplyPayload> lifeChatReplies = new();
        List<LifeProfileStatePayload> lifeProfileStates = new();
        List<LifeMemoryStatePayload> lifeMemoryStates = new();
        List<LifeCarePayload> lifeCarePayloads = new();
        List<LifeMilestonesStatePayload> lifeMilestonesStates = new();
        lock (_chatLock)
        {
            while (_pendingLifeChatReplies.Count > 0) lifeChatReplies.Add(_pendingLifeChatReplies.Dequeue());
            while (_pendingLifeProfileStates.Count > 0) lifeProfileStates.Add(_pendingLifeProfileStates.Dequeue());
            while (_pendingLifeMemoryStates.Count > 0) lifeMemoryStates.Add(_pendingLifeMemoryStates.Dequeue());
            while (_pendingLifeCarePayloads.Count > 0) lifeCarePayloads.Add(_pendingLifeCarePayloads.Dequeue());
            while (_pendingLifeMilestonesStates.Count > 0) lifeMilestonesStates.Add(_pendingLifeMilestonesStates.Dequeue());
        }
        foreach (var p in lifeChatReplies)
        {
            try { OnLifeChatReplyReceived?.Invoke(p); }
            catch (Exception ex) { _logger?.Invoke($"Error delivering OnLifeChatReplyReceived: {ex.Message}", "Error"); }
        }
        foreach (var p in lifeProfileStates)
        {
            try { OnLifeProfileStateReceived?.Invoke(p); }
            catch (Exception ex) { _logger?.Invoke($"Error delivering OnLifeProfileStateReceived: {ex.Message}", "Error"); }
        }
        foreach (var p in lifeMemoryStates)
        {
            try { OnLifeMemoryStateReceived?.Invoke(p); }
            catch (Exception ex) { _logger?.Invoke($"Error delivering OnLifeMemoryStateReceived: {ex.Message}", "Error"); }
        }
        foreach (var p in lifeCarePayloads)
        {
            try { OnLifeCareReceived?.Invoke(p); }
            catch (Exception ex) { _logger?.Invoke($"Error delivering OnLifeCareReceived: {ex.Message}", "Error"); }
        }
        foreach (var p in lifeMilestonesStates)
        {
            try { OnLifeMilestonesStateReceived?.Invoke(p); }
            catch (Exception ex) { _logger?.Invoke($"Error delivering OnLifeMilestonesStateReceived: {ex.Message}", "Error"); }
        }
    }

    private void ProcessMainThreadEnvelope(EnvelopeDto envelope)
    {
        // Read-only reconciliation has a strict session boundary of its own. It
        // never enters execute/reject paths or changes an idempotency record.
        if (envelope.MessageType == "skill.result.query")
        {
            HandleSkillResultQuery(envelope);
            return;
        }

        // Fail-closed expiration check
        if (envelope.ExpiresAt.HasValue && envelope.ExpiresAt.Value < DateTimeOffset.UtcNow)
        {
            _logger?.Invoke($"Command {envelope.MessageId} expired. Rejecting.", "Warn");
            SendTerminalRejection(envelope, "EXPIRED", "Command expired before execution.", recordIdempotency: false);
            return;
        }

        // Save ID and Session ID validation (fail-closed if bound to a save)
        if (!string.IsNullOrEmpty(_saveId) && !string.IsNullOrEmpty(envelope.SaveId) &&
            !string.Equals(_saveId, envelope.SaveId, StringComparison.Ordinal))
        {
            SendTerminalRejection(envelope, "SAVE_MISMATCH", "Target save ID does not match active game session.", recordIdempotency: false);
            return;
        }

        if (ActorMode == "player" && (envelope.SaveId != _saveId || envelope.GameSessionId != _gameSessionId)) {
            _ = SendProtocolErrorAsync("ACTOR_SESSION_MISMATCH","Player actions require the immutable save and session.",envelope.MessageId); return;
        }
        switch (envelope.MessageType.ToLowerInvariant())
        {
            case "player.control":
            case "agent.thinking":
                OnPlayerMessage?.Invoke(envelope.MessageType,envelope.Payload);
                break;
            case "skill.execute":
                HandleSkillExecute(envelope);
                break;

            case "skill.cancel":
                HandleSkillCancel(envelope);
                break;

            case "skill.pause":
                HandleSkillPause(envelope);
                break;

            case "skill.resume":
                HandleSkillResume(envelope);
                break;

            default:
                _logger?.Invoke($"Unrecognized message type: {envelope.MessageType}", "Warn");
                _ = SendProtocolErrorAsync("UNKNOWN_TYPE", $"Unrecognized message type {envelope.MessageType}", envelope.MessageId);
                break;
        }
    }

    private void HandleSkillResultQuery(EnvelopeDto envelope)
    {
        if (State != TransportState.Ready)
        {
            _ = SendProtocolErrorAsync("NOT_READY", "Transport session is not Ready.", envelope.MessageId);
            return;
        }
        if (string.IsNullOrEmpty(_saveId) || string.IsNullOrEmpty(_gameSessionId)
            || envelope.SaveId != _saveId || envelope.GameSessionId != _gameSessionId)
        {
            _ = SendProtocolErrorAsync("RESULT_SESSION_MISMATCH", "Result query requires the active save and game session.", envelope.MessageId);
            return;
        }
        if (envelope.Payload?["commandId"] is not JsonValue commandValue
            || !commandValue.TryGetValue<string>(out var commandId) || string.IsNullOrWhiteSpace(commandId) || commandId.Length > 256)
        {
            _ = SendProtocolErrorAsync("INVALID_PARAMETERS", "Result query requires a non-empty commandId (max 256 characters).", envelope.MessageId);
            return;
        }

        if (_idempotencyManager.TryGetCompletedResult(commandId, out var result))
        {
            // Replay one genuine cached receipt directly, without running completion
            // bookkeeping again, clearing active work, or resending skill.execute.
            var payload = JsonSerializer.SerializeToNode(result, JsonOptions)!.AsObject();
            EnqueueOutbound(CreateEnvelope("skill.result", payload, envelope.MessageId,
                worldRevision: result!.FinalWorldRevision), isCritical: true, _socketGeneration);
        }
        else
        {
            var payload = new JsonObject { ["commandId"] = commandId,
                ["status"] = ActiveCommandId == commandId ? "in-flight" : "unknown" };
            EnqueueOutbound(CreateEnvelope("skill.result.status", payload, envelope.MessageId), isCritical: true, _socketGeneration);
        }
    }

    private void HandleSkillExecute(EnvelopeDto envelope)
    {
        // Ready-before-execute invariant
        if (State != TransportState.Ready)
        {
            SendTerminalRejection(envelope, "NOT_READY", "Transport session is not in Ready state.", recordIdempotency: false);
            return;
        }

        // Reject missing idempotencyKey (schema strictly requires it, never synthesize!)
        if (string.IsNullOrWhiteSpace(envelope.IdempotencyKey))
        {
            SendTerminalRejection(envelope, "MISSING_IDEMPOTENCY_KEY", "idempotencyKey is required for skill.execute.", recordIdempotency: false);
            return;
        }

        // Check if command was tombstoned by an earlier cancel-before-execute
        string idempotencyKey = envelope.IdempotencyKey;

        SkillExecutePayload? payload;
        try
        {
            payload = envelope.Payload.Deserialize<SkillExecutePayload>(JsonOptions);
        }
        catch (Exception ex)
        {
            SendTerminalRejection(envelope, "INVALID_PAYLOAD", $"Could not parse skill.execute payload: {ex.Message}", recordIdempotency: false);
            return;
        }

        if (payload == null)
        {
            SendTerminalRejection(envelope, "EMPTY_PAYLOAD", "skill.execute payload cannot be null.", recordIdempotency: false);
            return;
        }

        if (string.IsNullOrWhiteSpace(payload.CommandId) || string.IsNullOrWhiteSpace(payload.TaskId))
        {
            SendTerminalRejection(envelope, "INVALID_IDENTIFIERS", "commandId and taskId must be non-empty.", recordIdempotency: false);
            return;
        }

        // Cancel-before-execute tombstone check
        if (_queue.IsCommandTombstoned(payload.CommandId))
        {
            _logger?.Invoke($"Command {payload.CommandId} was cancelled before execution started.", "Info");
            var cancelledResult = new SkillResultPayload(
                CommandId: payload.CommandId,
                TaskId: payload.TaskId,
                TerminalState: "cancelled",
                CompletedCount: 0,
                SkippedCount: 0,
                FailedCount: 0,
                FinalWorldRevision: envelope.WorldRevision,
                Effects: new List<Dictionary<string, object>>(),
                Resources: null,
                Error: new SkillResultError("CANCELLED_BEFORE_EXECUTE", "Command was cancelled before execution started.", null, false)
            );
            _ = SendSkillResultAsync(cancelledResult, envelope.MessageId, idempotencyKey);
            return;
        }

        // Validate parameter and budget bounds for the requested skill
        if (!ValidateSkillBounds(payload, out var boundsError))
        {
            SendTerminalRejection(envelope, "BOUNDS_VIOLATION", boundsError!, recordIdempotency: false);
            return;
        }

        // Canonical full semantic fingerprinting (covers all parameters, budgets, policies, and sorted tiles)
        string semanticFingerprint = IdempotencyManager.ComputeSemanticFingerprint(payload);

        var check = _idempotencyManager.Check(idempotencyKey, payload.CommandId, semanticFingerprint, out var cachedResult);
        switch (check)
        {
            case IdempotencyCheck.ReceiptUnavailable:
                SendTerminalRejection(envelope, "IDEMPOTENCY_RECEIPT_UNAVAILABLE", "Completed command receipts could not be preserved or read; execution is stopped to prevent duplicates.", recordIdempotency: false);
                return;

            case IdempotencyCheck.CapacityExceeded:
                SendTerminalRejection(envelope, "IDEMPOTENCY_CAPACITY_EXCEEDED", "Idempotency cache capacity reached for this session.", recordIdempotency: false);
                return;

            case IdempotencyCheck.Conflict:
                // CRITICAL RULE: Conflict rejection must NEVER overwrite the legitimate in-flight or completed record!
                _logger?.Invoke($"Idempotency conflict for key {idempotencyKey}. Rejecting conflicting request.", "Warn");
                SendTerminalRejection(envelope, "IDEMPOTENCY_CONFLICT", "Idempotency key reused with mismatched command semantics.", recordIdempotency: false);
                return;

            case IdempotencyCheck.CompletedReplay:
                _logger?.Invoke($"Replaying cached result for idempotency key {idempotencyKey}", "Info");
                if (cachedResult != null)
                {
                    // Replay preserves original result identity with fresh sequence number
                    _ = SendSkillResultAsync(cachedResult, envelope.MessageId, idempotencyKey);
                }
                return;

            case IdempotencyCheck.InFlightDuplicate:
                _logger?.Invoke($"Duplicate in-flight command for key {idempotencyKey}. Acknowledging.", "Info");
                return;

            case IdempotencyCheck.New:
            default:
                break;
        }

        // One active task invariant: reject if another task is currently active
        if (ActiveCommandId != null)
        {
            SendTerminalRejection(envelope, "BUSY", $"Another command is currently active ({ActiveCommandId}).", recordIdempotency: false);
            return;
        }

        // Register in-flight
        if (!_idempotencyManager.TryMarkInFlight(idempotencyKey, payload.CommandId, semanticFingerprint))
        {
            SendTerminalRejection(envelope, _idempotencyManager.ReceiptStorageUnavailable
                ? "IDEMPOTENCY_RECEIPT_UNAVAILABLE" : "IDEMPOTENCY_CAPACITY_EXCEEDED",
                "Idempotency receipt storage is unavailable or all hot records remain in flight.", recordIdempotency: false);
            return;
        }

        ActiveCommandId = payload.CommandId;

        // Dispatch to mechanics actor / handler on main thread
        if (!_handler.TryAcceptSkillExecute(payload, envelope, out var rejectResult))
        {
            ActiveCommandId = null;
            if (rejectResult != null)
            {
                _ = SendSkillResultAsync(rejectResult, envelope.MessageId, idempotencyKey);
            }
        }
    }

    private static bool ValidateSkillBounds(SkillExecutePayload payload, out string? error)
    {
        if (payload.Parameters == null)
        {
            error = "Parameters object is required.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(payload.Parameters.LocationId))
        {
            error = "LocationId is required.";
            return false;
        }

        string skillId = payload.SkillId ?? "";
        bool isWater = string.Equals(skillId, "water-zone", StringComparison.OrdinalIgnoreCase);
        bool isHarvest = string.Equals(skillId, "harvest-zone", StringComparison.OrdinalIgnoreCase);
        bool isDeposit = string.Equals(skillId, "deposit-chest", StringComparison.OrdinalIgnoreCase);
        bool isOrganize = string.Equals(skillId, "organize-chest", StringComparison.OrdinalIgnoreCase);
        bool isWithdraw = string.Equals(skillId, "withdraw-chest", StringComparison.OrdinalIgnoreCase);
        bool isHoe = string.Equals(skillId, "hoe-tiles", StringComparison.OrdinalIgnoreCase);
        bool isPlant = string.Equals(skillId, "plant-seeds", StringComparison.OrdinalIgnoreCase);
        bool isShip = string.Equals(skillId, "ship-items", StringComparison.OrdinalIgnoreCase);

        if (isWater || isHarvest || isHoe || isPlant)
        {
            if (payload.Parameters.Tiles == null || payload.Parameters.Tiles.Count == 0)
            {
                error = "Tiles list cannot be empty.";
                return false;
            }

            if (payload.Parameters.Tiles.Count > 100)
            {
                error = "Tiles list exceeds maximum allowed batch size of 100 tiles.";
                return false;
            }

            if (isPlant && string.IsNullOrWhiteSpace(payload.Parameters.SeedItemId))
            {
                error = "SeedItemId is required for plant-seeds.";
                return false;
            }
        }
        else if (isDeposit || isOrganize || isWithdraw)
        {
            if (payload.Parameters.ChestTile is null)
            {
                error = "ChestTile is required for chest skills.";
                return false;
            }

            if (isWithdraw)
            {
                if ((payload.Parameters.Items is null || payload.Parameters.Items.Count == 0) &&
                    string.IsNullOrWhiteSpace(payload.Parameters.SeedItemId))
                {
                    error = "Items list (or seedItemId) is required for withdraw-chest.";
                    return false;
                }

                if (payload.Parameters.Items is not null)
                {
                    if (payload.Parameters.Items.Count > 36)
                    {
                        error = "Items list exceeds maximum allowed size of 36.";
                        return false;
                    }

                    if (payload.Parameters.Items.Any(i => string.IsNullOrWhiteSpace(i.ItemId) || i.Count < 1))
                    {
                        error = "Items entries must specify non-empty itemId and count >= 1.";
                        return false;
                    }
                }
            }
            else if (isDeposit && payload.Parameters.ItemIds is not null)
            {
                if (payload.Parameters.ItemIds.Count > 36)
                {
                    error = "ItemIds list exceeds maximum allowed size of 36.";
                    return false;
                }

                if (payload.Parameters.ItemIds.Any(string.IsNullOrWhiteSpace))
                {
                    error = "ItemIds must be non-empty strings.";
                    return false;
                }
            }
        }
        else if (isShip)
        {
            if (!string.Equals(payload.Parameters.LocationId, "Farm", StringComparison.OrdinalIgnoreCase))
            {
                error = "Shipping is only supported on the 'Farm' location.";
                return false;
            }

            if (payload.Parameters.Items == null || payload.Parameters.Items.Count == 0)
            {
                error = "Items list cannot be empty.";
                return false;
            }

            if (payload.Parameters.Items.Count > 36)
            {
                error = "Items list exceeds maximum allowed batch size of 36.";
                return false;
            }

            if (payload.Parameters.Items.Any(i => string.IsNullOrWhiteSpace(i.ItemId) || i.Count < 1))
            {
                error = "Items entries must specify non-empty itemId and count >= 1.";
                return false;
            }
        }
        // Unknown skills pass shape validation here; the handler rejects them as UNSUPPORTED_SKILL.

        if ((skillId == "place-items" || skillId == "remove-items" || skillId == "rotate-furniture") &&
            (string.IsNullOrWhiteSpace(payload.Parameters.ItemId) || payload.Parameters.Tiles is not { Count: > 0 and <= 64 }))
        {
            error = "Construction requires itemId and 1-64 explicit tiles.";
            return false;
        }
        bool isNativeTiled = skillId is "place-items" or "remove-items" or "rotate-furniture" or "chop-tree" or "cut-grass" || string.Equals(skillId, "refill-watering-can", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(skillId, "apply-fertilizer", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(skillId, "clear-debris", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(skillId, "pickup-items", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(skillId, "collect-machine", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(skillId, "pet-animal", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(skillId, "collect-animal-produce", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(skillId, "toggle-animal-door", StringComparison.OrdinalIgnoreCase);

        if (isNativeTiled)
        {
            if (payload.Parameters.Tiles == null || payload.Parameters.Tiles.Count == 0)
            {
                error = $"Tiles list cannot be empty for {skillId}.";
                return false;
            }

            if (payload.Parameters.Tiles.Count > 100)
            {
                error = "Tiles list exceeds maximum allowed batch size of 100 tiles.";
                return false;
            }

            if (string.Equals(skillId, "apply-fertilizer", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(payload.Parameters.FertilizerItemId))
            {
                error = "FertilizerItemId is required for apply-fertilizer.";
                return false;
            }

            if ((string.Equals(skillId, "pet-animal", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(skillId, "collect-animal-produce", StringComparison.OrdinalIgnoreCase)) &&
                string.IsNullOrWhiteSpace(payload.Parameters.AnimalName) && string.IsNullOrWhiteSpace(payload.Parameters.AnimalId))
            {
                error = $"AnimalName is required for {skillId}.";
                return false;
            }
        }
        else if (string.Equals(skillId, "insert-machine", StringComparison.OrdinalIgnoreCase))
        {
            if (payload.Parameters.Tile == null)
            {
                error = "Tile is required for insert-machine.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(payload.Parameters.ItemId))
            {
                error = "ItemId is required for insert-machine.";
                return false;
            }
            if (payload.Parameters.ItemCount is < 1 or > 36)
            {
                error = "ItemCount for insert-machine must be between 1 and 36.";
                return false;
            }
        }
        else if (string.Equals(skillId, "feed-animals", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(payload.Parameters.BuildingName))
            {
                error = "BuildingName (animal building interior) is required for feed-animals.";
                return false;
            }
        }

        if (payload.Budgets == null)
        {
            error = "Budgets object is required.";
            return false;
        }

        if (payload.Budgets.MaxGameMinutes < 0)
        {
            error = "MaxGameMinutes must be non-negative; 0 means no time limit.";
            return false;
        }

        if (payload.Budgets.MaxStamina < 0f)
        {
            error = "MaxStamina must be non-negative.";
            return false;
        }

        if (payload.Budgets.MaxWater < 0)
        {
            error = "MaxWater must be non-negative.";
            return false;
        }

        error = null;
        return true;
    }

    private void HandleSkillCancel(EnvelopeDto envelope)
    {
        SkillCancelPayload? payload;
        try
        {
            payload = envelope.Payload.Deserialize<SkillCancelPayload>(JsonOptions);
        }
        catch (Exception ex)
        {
            _logger?.Invoke($"Failed to parse skill.cancel: {ex.Message}", "Warn");
            return;
        }

        if (payload != null)
        {
            if (string.Equals(ActiveCommandId, payload.CommandId, StringComparison.Ordinal))
            {
                _handler.OnCancelSkill(payload, envelope);
            }
            else
            {
                // Command was purged before execution or never started; emit terminal cancelled result
                var cancelledResult = new SkillResultPayload(
                    CommandId: payload.CommandId,
                    TaskId: "task-cancelled",
                    TerminalState: "cancelled",
                    CompletedCount: 0,
                    SkippedCount: 0,
                    FailedCount: 0,
                    FinalWorldRevision: envelope.WorldRevision,
                    Effects: new List<Dictionary<string, object>>(),
                    Resources: null,
                    Error: new SkillResultError("CANCELLED_BEFORE_EXECUTE", "Command was cancelled before execution started.", null, false)
                );
                _ = SendSkillResultAsync(cancelledResult, envelope.MessageId, idempotencyKey: null);
                _handler.OnCancelSkill(payload, envelope);
            }
        }
    }

    private void HandleSkillPause(EnvelopeDto envelope)
    {
        SkillPausePayload? payload;
        try
        {
            payload = envelope.Payload.Deserialize<SkillPausePayload>(JsonOptions);
        }
        catch (Exception ex)
        {
            _logger?.Invoke($"Failed to parse skill.pause: {ex.Message}", "Warn");
            return;
        }

        if (payload != null)
        {
            _handler.OnPauseSkill(payload, envelope);
        }
    }

    private void HandleSkillResume(EnvelopeDto envelope)
    {
        SkillResumePayload? payload;
        try
        {
            payload = envelope.Payload.Deserialize<SkillResumePayload>(JsonOptions);
        }
        catch (Exception ex)
        {
            _logger?.Invoke($"Failed to parse skill.resume: {ex.Message}", "Warn");
            return;
        }

        if (payload != null)
        {
            _handler.OnResumeSkill(payload, envelope);
        }
    }

    private void SendTerminalRejection(EnvelopeDto request, string code, string message, bool recordIdempotency)
    {
        string commandId = "unknown";
        string taskId = "unknown";
        string? skillId = null;
        if (request.Payload.TryGetPropertyValue("commandId", out var cNode) && cNode != null)
        {
            commandId = cNode.ToString();
        }
        if (request.Payload.TryGetPropertyValue("taskId", out var tNode) && tNode != null)
        {
            taskId = tNode.ToString();
        }
        if (request.Payload.TryGetPropertyValue("skillId", out var sNode) && sNode != null)
        {
            skillId = sNode.ToString();
        }

        var rejectResult = new SkillResultPayload(
            CommandId: commandId,
            TaskId: taskId,
            TerminalState: "rejected",
            CompletedCount: 0,
            SkippedCount: 0,
            FailedCount: 0,
            FinalWorldRevision: request.WorldRevision,
            Effects: new List<Dictionary<string, object>>(),
            Resources: null,
            Error: new SkillResultError(code, message, null, false),
            SkillId: skillId
        );

        string? key = recordIdempotency ? request.IdempotencyKey : null;
        _ = SendSkillResultAsync(rejectResult, request.MessageId, key);
    }

    public Task SendSnapshotAsync(WorldSnapshotPayload snapshot, long worldRevision)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_chatLock)
        {
            _lastSnapshot = snapshot;
            _lastSnapshotRevision = worldRevision;
        }
        // Keep the latest snapshot for the next handshake, but an idle command
        // socket has no sender. Queuing every TimeChanged snapshot after it closes
        // would fill the critical queue and report a false backpressure failure.
        lock (_stateLock)
        {
            // Serialize with HandleRuntimeHello's welcome enqueue. A connected
            // socket is not yet a negotiated session: an observation must not
            // reach the command client before mod.welcome.
            if (IsClientConnected && State is TransportState.Syncing or TransportState.Ready)
            {
                var payloadNode = JsonSerializer.SerializeToNode(snapshot, JsonOptions)!.AsObject();
                var envelope = CreateEnvelope("world.snapshot", payloadNode, correlationId: null, worldRevision: worldRevision);
                EnqueueOutbound(envelope, isCritical: true, _socketGeneration);
            }
        }
        return SendChatSnapshotAsync(snapshot, worldRevision);
    }

    private async Task<bool> SendChatSnapshotAsync(WorldSnapshotPayload snapshot, long worldRevision)
    {
        if (!IsChatConnected) return false;
        var envelope = CreateEnvelope("world.snapshot", JsonSerializer.SerializeToNode(snapshot, JsonOptions)!.AsObject(), worldRevision: worldRevision);
        return await SendChatEnvelopeAsync(envelope).ConfigureAwait(false);
    }

    public Task SendSkillResultAsync(SkillResultPayload result, string correlationId, string? idempotencyKey = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        int resultLimit = IsObservationSkill(result.SkillId) ? MaxObservationResultBytes : MaxMessageSizeBytes;
        // Reserve envelope metadata overhead. Never silently drop a terminal result: doing so leaves
        // the runtime waiting forever for a command the game has already completed.
        if (JsonSerializer.SerializeToUtf8Bytes(result, JsonOptions).Length > resultLimit - 4096)
            result = result with { TerminalState = "failed", Details = null, Effects = new(),
                Error = new SkillResultError("RESPONSE_TOO_LARGE", "Result exceeds the bounded transport size; inspect a smaller region.", null, false),
                RetryRecommended = false };

        if (idempotencyKey != null)
        {
            _idempotencyManager.MarkCompleted(idempotencyKey, result);
        }

        if (string.Equals(ActiveCommandId, result.CommandId, StringComparison.Ordinal))
        {
            ActiveCommandId = null;
        }

        var payloadNode = JsonSerializer.SerializeToNode(result, JsonOptions)!.AsObject();
        var envelope = CreateEnvelope(
            messageType: "skill.result",
            payload: payloadNode,
            correlationId: correlationId,
            worldRevision: result.FinalWorldRevision,
            idempotencyKey: idempotencyKey
        );

        EnqueueOutbound(envelope, isCritical: true, _socketGeneration);
        return Task.CompletedTask;
    }

    private static bool IsObservationSkill(string? skillId) => skillId is "inspect-player-activities" or "inspect-location" or "inspect-map-image" or "inspect-crafting" or "inspect-machines" or "inspect-production" or "inspect-building-services" or "inspect-planting" or "inspect-route" or "inspect-livestock" or "inspect-shop";

    public Task SendProtocolErrorAsync(string code, string message, string? correlationId = null)
    {
        var errPayload = new ProtocolErrorPayload(code, message);
        var payloadNode = JsonSerializer.SerializeToNode(errPayload, JsonOptions)!.AsObject();
        var envelope = CreateEnvelope("protocol.error", payloadNode, correlationId);
        EnqueueOutbound(envelope, isCritical: true, _socketGeneration);
        return Task.CompletedTask;
    }

    private EnvelopeDto CreateEnvelope(
        string messageType,
        JsonObject payload,
        string? correlationId = null,
        long worldRevision = 1,
        string? idempotencyKey = null)
    {
        return new EnvelopeDto(
            ProtocolVersion: "0.1",
            MessageType: messageType,
            MessageId: $"msg-{Guid.NewGuid():N}"[..16],
            SenderInstanceId: _senderInstanceId,
            SequenceNumber: 0,
            WorldRevision: worldRevision,
            SentAt: DateTimeOffset.UtcNow,
            Payload: payload,
            CorrelationId: correlationId,
            SaveId: _saveId,
            GameSessionId: _gameSessionId,
            IdempotencyKey: idempotencyKey
        );
    }

    private static int GetAvailablePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            listener.Start();
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }

    private static string GenerateSecureToken()
    {
        byte[] bytes = new byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private async Task HandleChatConnectionAsync(HttpListenerContext context, CancellationToken ct)
    {
        _logger?.Invoke($"Accepting Chat WebSocket connection from {context.Request.RemoteEndPoint}...", "Info");
        var wsContext = await context.AcceptWebSocketAsync(subProtocol: null).ConfigureAwait(false);
        long gen = Interlocked.Increment(ref _chatSocketGeneration);

        lock (_chatLock)
        {
            _chatSocketCts?.Cancel();
            _chatSocketCts?.Dispose();
            _chatSocketCts = new CancellationTokenSource();
            _chatSocket = wsContext.WebSocket;
            _pendingChatCommands.PurgeOlderThanGeneration(gen);
        }

        _logger?.Invoke($"Chat bridge connected (generation {gen}) from {context.Request.RemoteEndPoint}.", "Info");
        WorldSnapshotPayload? snapshot;
        long snapshotRevision;
        lock (_chatLock)
        {
            snapshot = _lastSnapshot;
            snapshotRevision = _lastSnapshotRevision;
        }
        if (snapshot != null)
        {
            _ = SendChatSnapshotAsync(snapshot, snapshotRevision);
        }
        var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _chatSocketCts.Token);
        _ = Task.Run(() => ReceiveChatLoopAsync(wsContext.WebSocket, gen, combinedCts.Token), combinedCts.Token);
    }

    private async Task ReceiveChatLoopAsync(WebSocket socket, long gen, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        _logger?.Invoke($"ReceiveChatLoop started for generation {gen}.", "Trace");

        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        _logger?.Invoke($"Chat client initiated close in generation {gen}.", "Info");
                        try
                        {
                            if (socket.State == WebSocketState.CloseReceived)
                            {
                                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None).ConfigureAwait(false);
                            }
                        }
                        catch { }
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text)
                {
                    var jsonString = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                    try
                    {
                        using var doc = JsonDocument.Parse(jsonString);
                        var root = doc.RootElement;
                        ChatReplyPayload? reply = null;
                        var playerType = root.TryGetProperty("messageType",out var pt) ? pt.GetString() : null;
                        if (playerType is "agent.thinking" or "player.control") {
                            if (!root.TryGetProperty("saveId",out var sid) || sid.GetString() != _saveId) continue;
                            if (!root.TryGetProperty("gameSessionId",out var session) || session.GetString() != _gameSessionId) continue;
                            var data = JsonNode.Parse(root.GetProperty("payload").GetRawText())!.AsObject();
                            OnPlayerMessage?.Invoke(playerType,data); continue;
                        }


                        string? msgType = root.TryGetProperty("messageType", out var mtProp)
                            ? mtProp.GetString()
                            : null;

                        if (msgType == "skill.cancel")
                        {
                            var cancel = JsonSerializer.Deserialize<EnvelopeDto>(jsonString, JsonOptions);
                            if (cancel != null && cancel.SaveId == _saveId && cancel.GameSessionId == _gameSessionId)
                                lock (_chatLock)
                                {
                                    if (gen == ChatGeneration)
                                        _pendingChatCommands.TryEnqueue(cancel, gen, out _);
                                }
                            continue;
                        }

                        bool hasPayload = root.TryGetProperty("payload", out var payloadElem);

                        if (msgType == "connection.state" && hasPayload)
                        {
                            if (gen != Interlocked.Read(ref _chatSocketGeneration)) continue;
                            var state = payloadElem.Deserialize<ConnectionStatePayload>(JsonOptions);
                            if (state != null) OnConnectionStateReceived?.Invoke(state);
                        }
                        else if (string.Equals(msgType, "autonomy.state", StringComparison.OrdinalIgnoreCase) && hasPayload)
                        {
                            var state = payloadElem.Deserialize<AutonomyStatePayload>(JsonOptions);
                            if (state != null) OnAutonomyStateReceived?.Invoke(state);
                        }
                        else if (string.Equals(msgType, "chat.reply", StringComparison.OrdinalIgnoreCase) && hasPayload)
                        {
                            reply = payloadElem.Deserialize<ChatReplyPayload>(JsonOptions);
                        }
                        else if (string.Equals(msgType, "life.chat.reply", StringComparison.OrdinalIgnoreCase) && hasPayload)
                        {
                            var lifeReply = payloadElem.Deserialize<LifeChatReplyPayload>(JsonOptions);
                            if (lifeReply != null)
                                lock (_chatLock) { _pendingLifeChatReplies.Enqueue(lifeReply); }
                        }
                        else if (string.Equals(msgType, "life.profile.state", StringComparison.OrdinalIgnoreCase) && hasPayload)
                        {
                            var profileState = payloadElem.Deserialize<LifeProfileStatePayload>(JsonOptions);
                            if (profileState != null)
                                lock (_chatLock) { _pendingLifeProfileStates.Enqueue(profileState); }
                        }
                        else if (string.Equals(msgType, "life.memory.state", StringComparison.OrdinalIgnoreCase) && hasPayload)
                        {
                            var memState = payloadElem.Deserialize<LifeMemoryStatePayload>(JsonOptions);
                            if (memState != null)
                                lock (_chatLock) { _pendingLifeMemoryStates.Enqueue(memState); }
                        }
                        else if (string.Equals(msgType, "life.care", StringComparison.OrdinalIgnoreCase) && hasPayload)
                        {
                            var care = payloadElem.Deserialize<LifeCarePayload>(JsonOptions);
                            if (care != null)
                                lock (_chatLock) { _pendingLifeCarePayloads.Enqueue(care); }
                        }
                        else if (string.Equals(msgType, "life.milestones.state", StringComparison.OrdinalIgnoreCase) && hasPayload)
                        {
                            var milestones = payloadElem.Deserialize<LifeMilestonesStatePayload>(JsonOptions);
                            if (milestones != null)
                                lock (_chatLock) { _pendingLifeMilestonesStates.Enqueue(milestones); }
                        }
                        else
                        {
                            // Legacy fallback: try to parse bare ChatReplyPayload
                            reply = JsonSerializer.Deserialize<ChatReplyPayload>(jsonString, JsonOptions);
                        }

                        if (reply != null)
                        {
                            lock (_chatLock)
                            {
                                _pendingChatReplies.Enqueue(reply);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger?.Invoke($"Error parsing chat reply: {ex.Message}", "Warn");
                        string? requestId = null, saveId = null;
                        try
                        {
                            using var failed = JsonDocument.Parse(jsonString);
                            var payload = failed.RootElement.TryGetProperty("payload", out var part) ? part : failed.RootElement;
                            if (payload.TryGetProperty("requestId", out var id) && id.ValueKind == JsonValueKind.String) requestId = id.GetString();
                            if (payload.TryGetProperty("saveId", out var save) && save.ValueKind == JsonValueKind.String) saveId = save.GetString();
                        }
                        catch (JsonException) { }
                        OnChatChannelProblem?.Invoke(requestId, saveId, $"回复解析失败：{ex.Message}。请更新配套版本后重试；动作结果未确认。");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.Invoke($"ReceiveChatLoop exited: {ex.Message}", "Trace");
        }
        finally
        {
            lock (_chatLock)
            {
                if (_chatSocket == socket)
                {
                    _chatSocket = null;
                    OnPlayerMessage?.Invoke("disconnected",new JsonObject());
                    if (_chatSendFailureGeneration != gen)
                        _pendingChatProblems.Enqueue((gen, "伙伴连接已断开，请恢复服务后重试；动作结果未确认。", false));
                }
            }
        }
    }

    public async Task<bool> SendChatSubmitAsync(ChatSubmitPayload payload)
    {
        WebSocket? socket;
        lock (_chatLock)
        {
            socket = _chatSocket;
        }

        if (socket == null || socket.State != WebSocketState.Open)
        {
            return false;
        }

        var envelope = new EnvelopeDto(
            ProtocolVersion: "0.1",
            MessageType: "chat.submit",
            MessageId: $"chat-{Guid.NewGuid():N}"[..12],
            SenderInstanceId: _senderInstanceId,
            SequenceNumber: 0,
            WorldRevision: 0,
            SentAt: DateTimeOffset.UtcNow,
            Payload: JsonSerializer.SerializeToNode(payload, JsonOptions)!.AsObject(),
            SaveId: _saveId,
            GameSessionId: _gameSessionId
        );

        return await SendChatEnvelopeAsync(envelope).ConfigureAwait(false);
    }

    public Task<bool> SendChatDeliveryAckAsync(string requestId, string saveId, IReadOnlyList<string> outboxIds)
    {
        var payload = JsonSerializer.SerializeToNode(new { requestId, saveId, outboxIds }, JsonOptions)!.AsObject();
        return SendChatEnvelopeAsync(CreateEnvelope("chat.delivery.ack", payload));
    }

    public async Task<bool> SendAutonomyControlAsync(AutonomyControlPayload payload)
    {
        WebSocket? socket;
        lock (_chatLock) socket = _chatSocket;
        if (socket == null || socket.State != WebSocketState.Open) return false;
        var envelope = new EnvelopeDto(
            "0.1", "autonomy.control", $"autonomy-{Guid.NewGuid():N}"[..12],
            _senderInstanceId, 0, 0, DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToNode(payload, JsonOptions)!.AsObject(),
            SaveId: payload.SaveId, GameSessionId: _gameSessionId);
        return await SendChatEnvelopeAsync(envelope).ConfigureAwait(false);
    }

    public async Task<bool> SendChatCancelAsync(ChatCancelPayload payload)
    {
        WebSocket? socket;
        lock (_chatLock)
        {
            socket = _chatSocket;
        }

        if (socket == null || socket.State != WebSocketState.Open)
        {
            return false;
        }

        var envelope = new EnvelopeDto(
            ProtocolVersion: "0.1",
            MessageType: "chat.cancel",
            MessageId: $"cancel-{Guid.NewGuid():N}"[..12],
            SenderInstanceId: _senderInstanceId,
            SequenceNumber: 0,
            WorldRevision: 0,
            SentAt: DateTimeOffset.UtcNow,
            Payload: JsonSerializer.SerializeToNode(payload, JsonOptions)!.AsObject(),
            SaveId: _saveId,
            GameSessionId: _gameSessionId
        );

        return await SendChatEnvelopeAsync(envelope).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Stop();
        _serverCts?.Dispose();
        _socketCts?.Dispose();
        _outboundSignal.Dispose();
        _listener.Close();
    }

    // -----------------------------------------------------------------------
    // Life.* send methods (§1, C#→Py direction)
    // -----------------------------------------------------------------------

    /// <summary>
    /// §1.1 Sends a life.chat.submit envelope on the /chat channel.
    /// </summary>
    public async Task<bool> SendLifeChatSubmitAsync(LifeChatSubmitPayload payload, WorldSnapshotPayload? observation = null)
    {
        WebSocket? socket;
        lock (_chatLock) { socket = _chatSocket; }
        if (socket == null || socket.State != WebSocketState.Open) return false;

        // Await publication on the same ordered channel before the dialogue
        // request can build its model input. A failed observation must not dispatch.
        if (observation != null)
        {
            lock (_chatLock)
            {
                _lastSnapshot = observation;
                _lastSnapshotRevision = observation.CapturedRevision;
            }
            if (!await SendChatSnapshotAsync(observation, observation.CapturedRevision).ConfigureAwait(false)) return false;
        }

        var envelope = new EnvelopeDto(
            ProtocolVersion: "0.1",
            MessageType: "life.chat.submit",
            MessageId: $"lcs-{Guid.NewGuid():N}"[..12],
            SenderInstanceId: _senderInstanceId,
            SequenceNumber: 0,
            WorldRevision: 0,
            SentAt: DateTimeOffset.UtcNow,
            Payload: JsonSerializer.SerializeToNode(payload, JsonOptions)!.AsObject(),
            SaveId: _saveId,
            GameSessionId: _gameSessionId);

        return await SendChatEnvelopeAsync(envelope).ConfigureAwait(false);
    }

    /// <summary>
    /// §1.3 Sends a life.profile.get envelope on the /chat channel.
    /// </summary>
    public async Task<bool> SendLifeProfileGetAsync(LifeProfileGetPayload payload)
    {
        WebSocket? socket;
        lock (_chatLock) { socket = _chatSocket; }
        if (socket == null || socket.State != WebSocketState.Open) return false;

        var envelope = new EnvelopeDto(
            ProtocolVersion: "0.1",
            MessageType: "life.profile.get",
            MessageId: $"lpg-{Guid.NewGuid():N}"[..12],
            SenderInstanceId: _senderInstanceId,
            SequenceNumber: 0,
            WorldRevision: 0,
            SentAt: DateTimeOffset.UtcNow,
            Payload: JsonSerializer.SerializeToNode(payload, JsonOptions)!.AsObject(),
            SaveId: _saveId,
            GameSessionId: _gameSessionId);

        return await SendChatEnvelopeAsync(envelope).ConfigureAwait(false);
    }

    /// <summary>
    /// §1.4 Sends a life.profile.set envelope on the /chat channel.
    /// </summary>
    public async Task<bool> SendLifeProfileSetAsync(LifeProfileSetPayload payload)
    {
        WebSocket? socket;
        lock (_chatLock) { socket = _chatSocket; }
        if (socket == null || socket.State != WebSocketState.Open) return false;

        var envelope = new EnvelopeDto(
            ProtocolVersion: "0.1",
            MessageType: "life.profile.set",
            MessageId: $"lps-{Guid.NewGuid():N}"[..12],
            SenderInstanceId: _senderInstanceId,
            SequenceNumber: 0,
            WorldRevision: 0,
            SentAt: DateTimeOffset.UtcNow,
            Payload: JsonSerializer.SerializeToNode(payload, JsonOptions)!.AsObject(),
            SaveId: _saveId,
            GameSessionId: _gameSessionId);

        return await SendChatEnvelopeAsync(envelope).ConfigureAwait(false);
    }

    /// <summary>
    /// §1.5 Sends a life.memory.list envelope on the /chat channel.
    /// </summary>
    public async Task<bool> SendLifeMemoryListAsync(LifeMemoryListPayload payload)
    {
        WebSocket? socket;
        lock (_chatLock) { socket = _chatSocket; }
        if (socket == null || socket.State != WebSocketState.Open) return false;

        var envelope = new EnvelopeDto(
            ProtocolVersion: "0.1",
            MessageType: "life.memory.list",
            MessageId: $"lml-{Guid.NewGuid():N}"[..12],
            SenderInstanceId: _senderInstanceId,
            SequenceNumber: 0,
            WorldRevision: 0,
            SentAt: DateTimeOffset.UtcNow,
            Payload: JsonSerializer.SerializeToNode(payload, JsonOptions)!.AsObject(),
            SaveId: _saveId,
            GameSessionId: _gameSessionId);

        return await SendChatEnvelopeAsync(envelope).ConfigureAwait(false);
    }

    /// <summary>
    /// §1.6 Sends a life.memory.edit envelope on the /chat channel.
    /// </summary>
    public async Task<bool> SendLifeMemoryEditAsync(LifeMemoryEditPayload payload)
    {
        WebSocket? socket;
        lock (_chatLock) { socket = _chatSocket; }
        if (socket == null || socket.State != WebSocketState.Open) return false;

        var envelope = new EnvelopeDto(
            ProtocolVersion: "0.1",
            MessageType: "life.memory.edit",
            MessageId: $"lme-{Guid.NewGuid():N}"[..12],
            SenderInstanceId: _senderInstanceId,
            SequenceNumber: 0,
            WorldRevision: 0,
            SentAt: DateTimeOffset.UtcNow,
            Payload: JsonSerializer.SerializeToNode(payload, JsonOptions)!.AsObject(),
            SaveId: _saveId,
            GameSessionId: _gameSessionId);

        return await SendChatEnvelopeAsync(envelope).ConfigureAwait(false);
    }

    /// <summary>
    /// §2.1 Sends a life.milestones.get envelope on the /chat channel.
    /// </summary>
    public async Task<bool> SendLifeMilestonesGetAsync(LifeMilestonesGetPayload payload)
    {
        WebSocket? socket;
        lock (_chatLock) { socket = _chatSocket; }
        if (socket == null || socket.State != WebSocketState.Open) return false;

        var envelope = new EnvelopeDto(
            ProtocolVersion: "0.1",
            MessageType: "life.milestones.get",
            MessageId: $"lmg-{Guid.NewGuid():N}"[..12],
            SenderInstanceId: _senderInstanceId,
            SequenceNumber: 0,
            WorldRevision: 0,
            SentAt: DateTimeOffset.UtcNow,
            Payload: JsonSerializer.SerializeToNode(payload, JsonOptions)!.AsObject(),
            SaveId: _saveId,
            GameSessionId: _gameSessionId);

        return await SendChatEnvelopeAsync(envelope).ConfigureAwait(false);
    }

    /// <summary>
    /// Shared helper: serialise and send an envelope on the /chat WebSocket with a 5-second timeout.
    /// </summary>
    private async Task<bool> SendChatEnvelopeAsync(EnvelopeDto envelope)
    {
        WebSocket? socket;
        long generation;
        lock (_chatLock) { socket = _chatSocket; generation = _chatSocketGeneration; }
        if (socket == null || socket.State != WebSocketState.Open) return false;

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope, JsonOptions));
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        bool acquired = false;
        try
        {
            await _chatSendLock.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            acquired = true;
            lock (_chatLock)
                if (_chatSocket != socket || _chatSocketGeneration != generation || socket.State != WebSocketState.Open)
                    return false;
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, timeoutCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            ReportChatSendFailure(generation, envelope.MessageType, acquired
                ? "发送超时（5秒），伙伴后台未及时读取游戏消息。连接可能已中断，请恢复连接后核对结果。"
                : "等待发送超时（5秒），伙伴消息发送通道正忙。请恢复连接后核对结果。", "timeout");
            return false;
        }
        catch (WebSocketException)
        {
            ReportChatSendFailure(generation, envelope.MessageType,
                "发送失败，伙伴聊天连接已发生异常。请恢复连接后核对结果。", "WebSocket failure");
            return false;
        }
        catch (ObjectDisposedException)
        {
            ReportChatSendFailure(generation, envelope.MessageType,
                "发送失败，伙伴聊天连接已关闭。请恢复连接后核对结果。", "closed socket");
            return false;
        }
        finally { if (acquired) _chatSendLock.Release(); }
    }

    private void ReportChatSendFailure(long generation, string messageType, string detail, string category)
    {
        lock (_chatLock)
        {
            if (_serverCts?.IsCancellationRequested == true || generation != _chatSocketGeneration ||
                _chatSendFailureGeneration == generation) return;
            _chatSendFailureGeneration = generation;
            string subject = messageType == "world.snapshot" ? "游戏状态快照" : "伙伴消息";
            _pendingChatProblems.Enqueue((generation, subject + detail, true));
            // Protocol metadata only: no envelope payload, credentials or CLI output.
            _logger?.Invoke($"Chat send {category}: {messageType}, generation {generation}.", "Warn");
        }
    }
}
