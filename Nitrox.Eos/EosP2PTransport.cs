#if NITROX_EOS
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Epic.OnlineServices;
using Epic.OnlineServices.Connect;
using Epic.OnlineServices.Logging;
using Epic.OnlineServices.P2P;
using Epic.OnlineServices.Platform;
using Nitrox.Model.Core;
using Nitrox.Model.Networking.P2P;

namespace Nitrox.Eos;

/// <summary>
///     Sends datagrams through Epic Online Services, which connects players directly by punching through their NATs.
/// </summary>
/// <remarks>
///     The SDK isn't thread safe, so everything that uses it runs on a single thread. Other threads only add work to a queue.
/// </remarks>
internal sealed class EosP2PTransport(Action<string> log) : IP2PTransport
{
    /// <summary>
    ///     Relays are run by Epic. If allowed, players that can't connect directly are able to play too, but with a higher ping.
    /// </summary>
    private const RelayControl RELAY_CONTROL = RelayControl.NoRelays;

    private const int MAX_QUEUED_DATAGRAMS = 4096;
    private const int MAX_RECEIVES_PER_TICK = 512;
    private const int ACTIVE_WAIT_MILLISECONDS = 2;
    private const int LOGIN_WAIT_MILLISECONDS = 10;
    private const int IDLE_WAIT_MILLISECONDS = 100;

    /// <summary>
    ///     How long the SDK needs to tell others that a connection was closed. Without it, the host waits for the player to come
    ///     back and ignores new requests from them for half a minute.
    /// </summary>
    private static readonly TimeSpan closeGracePeriod = TimeSpan.FromMilliseconds(750);

    private static readonly TimeSpan loginTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan loginRetryDelay = TimeSpan.FromSeconds(15);

    private readonly Action<string> log = log;
    private readonly List<TaskCompletionSource<string>> loginWaiters = [];
    private readonly byte[] receiveBuffer = new byte[P2PInterface.MAX_PACKET_SIZE];
    private readonly Dictionary<string, EosSocket> sockets = [];
    private readonly LockObject startLock = new();
    private readonly Stopwatch time = Stopwatch.StartNew();
    private readonly Dictionary<IntPtr, string> userIdsByHandle = [];
    private readonly AutoResetEvent wakeUp = new(false);
    private readonly ConcurrentQueue<Work> workQueue = new();

    private ConnectInterface? connect;
    private bool hasHighResolutionTimer;
    private TimeSpan? lastCloseAt;
    private ProductUserId? localUser;
    private int loginAttempt;
    private TimeSpan? loginDeadline;
    private TimeSpan? nextLoginAt;
    private P2PInterface? p2p;
    private PlatformInterface? platform;
    private int queuedDatagrams;
    private ProductUserId receivedFrom = new();
    private SocketId receivedOn = new();
    private P2PException? startError;
    private volatile bool stopping;
    private Thread? thread;

    public int MaxDatagramSize => P2PInterface.MAX_PACKET_SIZE;

    public async Task<string> LoginAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource<string> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
        EnsureStarted();
        Post(() =>
        {
            if (startError != null)
            {
                completion.TrySetException(startError);
            }
            else if (localUser != null)
            {
                completion.TrySetResult(GetUserId(localUser));
            }
            else
            {
                loginWaiters.Add(completion);
                if (loginDeadline == null)
                {
                    StartLogin();
                }
            }
        }, () => completion.TrySetException(CreateStoppedException()));
        return await completion.Task.ConfigureAwait(false);
    }

    public Task<IP2PSocket> OpenSocketAsync(string name, IP2PSocketHandler handler)
    {
        TaskCompletionSource<IP2PSocket> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        EnsureStarted();
        Post(() =>
        {
            if (localUser == null)
            {
                completion.TrySetException(startError ?? new P2PException(P2PError.LOGIN_FAILED, "Not logged in to Epic Online Services"));
                return;
            }
            if (sockets.ContainsKey(name))
            {
                completion.TrySetException(new InvalidOperationException("P2P socket is already open"));
                return;
            }
            EosSocket socket = new(this, name, handler);
            sockets.Add(name, socket);
            socket.AddNotifications();
            completion.TrySetResult(socket);
        }, () => completion.TrySetException(CreateStoppedException()));
        return completion.Task;
    }

    public void Dispose()
    {
        Thread? startedThread;
        lock (startLock)
        {
            stopping = true;
            startedThread = thread;
        }
        wakeUp.Set();
        if (startedThread != null && startedThread != Thread.CurrentThread)
        {
            startedThread.Join(TimeSpan.FromSeconds(2));
        }
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint milliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint milliseconds);

    private static P2PException CreateStoppedException() => new(P2PError.UNAVAILABLE, "Epic Online Services has stopped");

    private void EnsureStarted()
    {
        lock (startLock)
        {
            if (thread != null || stopping)
            {
                return;
            }
            thread = new Thread(Run) { IsBackground = true, Name = "Nitrox EOS" };
            thread.Start();
        }
    }

    private void Post(Action action, Action? onStopped = null)
    {
        workQueue.Enqueue(new Work(action, onStopped, null, "", [], 0));
        if (stopping)
        {
            // The thread might not look at the queue anymore.
            CancelQueuedWork();
            return;
        }
        wakeUp.Set();
    }

    private void Run()
    {
        try
        {
            Start();
        }
        catch (Exception ex)
        {
            startError = ex as P2PException ?? new P2PException(P2PError.UNAVAILABLE, $"Epic Online Services could not be started: {ex.Message}", ex);
            log(startError.Message);
        }

        while (!stopping)
        {
            int wait = sockets.Count > 0 ? ACTIVE_WAIT_MILLISECONDS : loginDeadline != null ? LOGIN_WAIT_MILLISECONDS : IDLE_WAIT_MILLISECONDS;
            wakeUp.WaitOne(startError != null ? Timeout.Infinite : wait);
            Guard(() =>
            {
                UpdateTimerResolution();
                HandleQueuedWork();
                if (platform != null)
                {
                    platform.Tick();
                    ReceiveAll();
                    CheckLogin();
                }
            });
        }

        Guard(Stop);
        CancelQueuedWork();
    }

    private void Start()
    {
        EosNativeLibrary.Load();

        InitializeOptions initializeOptions = new() { ProductName = "Nitrox", ProductVersion = NitroxEnvironment.Version.ToString() };
        Result result = PlatformInterface.Initialize(ref initializeOptions);
        if (result is not (Result.Success or Result.AlreadyConfigured))
        {
            throw new P2PException(P2PError.UNAVAILABLE, $"Epic Online Services could not be initialized: {result}");
        }
        LoggingInterface.SetLogLevel(LogCategory.AllCategories, LogLevel.Warning);
        LoggingInterface.SetCallback((ref LogMessage message) =>
        {
            string text = $"[EOS {message.Category}] {message.Message}";
            Guard(() => log(text));
        });

        Options options = new()
        {
            ProductId = EosCredentials.PRODUCT_ID,
            SandboxId = EosCredentials.SANDBOX_ID,
            DeploymentId = EosCredentials.DEPLOYMENT_ID,
            ClientCredentials = new ClientCredentials { ClientId = EosCredentials.CLIENT_ID, ClientSecret = EosCredentials.CLIENT_SECRET },
            Flags = PlatformFlags.DisableOverlay | PlatformFlags.DisableSocialOverlay
        };
        platform = PlatformInterface.Create(ref options) ?? throw new P2PException(P2PError.UNAVAILABLE, "Epic Online Services refused the credentials of this build");
        connect = platform.GetConnectInterface();
        p2p = platform.GetP2PInterface();

        SetRelayControlOptions relayOptions = new() { RelayControl = RELAY_CONTROL };
        ThrowIfFailed(p2p.SetRelayControl(ref relayOptions), "set relay control");

        AddNotifyAuthExpirationOptions expirationOptions = new();
        connect.AddNotifyAuthExpiration(ref expirationOptions, null, (ref AuthExpirationCallbackInfo _) => Guard(StartLogin));
        AddNotifyLoginStatusChangedOptions statusOptions = new();
        connect.AddNotifyLoginStatusChanged(ref statusOptions, null, (ref LoginStatusChangedCallbackInfo info) =>
        {
            LoginStatus status = info.CurrentStatus;
            Guard(() =>
            {
                if (status == LoginStatus.NotLoggedIn && localUser != null)
                {
                    log("Lost the connection to Epic Online Services");
                    localUser = null;
                    nextLoginAt = sockets.Count > 0 ? time.Elapsed + loginRetryDelay : null;
                }
            });
        });
    }

    private void Stop()
    {
        foreach (TaskCompletionSource<string> waiter in loginWaiters)
        {
            waiter.TrySetException(CreateStoppedException());
        }
        loginWaiters.Clear();
        foreach (EosSocket socket in sockets.Values.ToArray())
        {
            Close(socket);
        }
        UpdateTimerResolution();
        if (platform != null)
        {
            do
            {
                platform.Tick();
                Thread.Sleep(LOGIN_WAIT_MILLISECONDS);
            }
            while (lastCloseAt + closeGracePeriod > time.Elapsed);
            platform.Release();
            platform = null;
            PlatformInterface.Shutdown();
        }
    }

    /// <summary>
    ///     Exceptions must not end the thread nor travel through native code.
    /// </summary>
    private void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            try
            {
                log($"Error in Epic Online Services transport: {ex}");
            }
            catch
            {
                // ignored
            }
        }
    }

    private void StartLogin()
    {
        int attempt = ++loginAttempt;
        loginDeadline = time.Elapsed + loginTimeout;
        nextLoginAt = null;

        CreateDeviceIdOptions deviceOptions = new() { DeviceModel = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "PC Windows" : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "Mac" : "PC Linux" };
        connect!.CreateDeviceId(ref deviceOptions, null, (ref CreateDeviceIdCallbackInfo info) =>
        {
            Result result = info.ResultCode;
            Guard(() =>
            {
                if (!Common.IsOperationComplete(result))
                {
                    return;
                }
                // The device keeps its id, so it usually exists already.
                if (result is Result.Success or Result.DuplicateNotAllowed)
                {
                    LoginWithDeviceId(attempt);
                    return;
                }
                FailLogin(attempt, $"could not create a device id: {result}");
            });
        });
    }

    private void LoginWithDeviceId(int attempt)
    {
        LoginOptions loginOptions = new()
        {
            Credentials = new Credentials { Type = ExternalCredentialType.DeviceidAccessToken },
            UserLoginInfo = new UserLoginInfo { DisplayName = "Nitrox player" }
        };
        connect!.Login(ref loginOptions, null, (ref LoginCallbackInfo info) =>
        {
            Result result = info.ResultCode;
            ProductUserId user = info.LocalUserId;
            ContinuanceToken continuanceToken = info.ContinuanceToken;
            Guard(() =>
            {
                if (!Common.IsOperationComplete(result))
                {
                    return;
                }
                switch (result)
                {
                    case Result.Success:
                        CompleteLogin(user);
                        break;
                    case Result.InvalidUser:
                        CreateUser(attempt, continuanceToken);
                        break;
                    default:
                        FailLogin(attempt, result.ToString());
                        break;
                }
            });
        });
    }

    private void CreateUser(int attempt, ContinuanceToken continuanceToken)
    {
        CreateUserOptions userOptions = new() { ContinuanceToken = continuanceToken };
        connect!.CreateUser(ref userOptions, null, (ref CreateUserCallbackInfo info) =>
        {
            Result result = info.ResultCode;
            ProductUserId user = info.LocalUserId;
            Guard(() =>
            {
                if (!Common.IsOperationComplete(result))
                {
                    return;
                }
                if (result == Result.Success)
                {
                    CompleteLogin(user);
                    return;
                }
                FailLogin(attempt, $"could not create a user: {result}");
            });
        });
    }

    private void CompleteLogin(ProductUserId user)
    {
        bool wasLoggedOut = localUser == null;
        localUser = user;
        loginDeadline = null;
        nextLoginAt = null;
        if (wasLoggedOut)
        {
            foreach (EosSocket socket in sockets.Values)
            {
                socket.RemoveNotifications();
                socket.AddNotifications();
            }
        }
        foreach (TaskCompletionSource<string> waiter in loginWaiters)
        {
            waiter.TrySetResult(GetUserId(user));
        }
        loginWaiters.Clear();
    }

    private void FailLogin(int attempt, string reason)
    {
        if (attempt != loginAttempt || loginDeadline == null)
        {
            return;
        }
        loginDeadline = null;
        if (sockets.Count > 0)
        {
            nextLoginAt = time.Elapsed + loginRetryDelay;
        }
        foreach (TaskCompletionSource<string> waiter in loginWaiters)
        {
            waiter.TrySetException(new P2PException(P2PError.LOGIN_FAILED, $"Login to Epic Online Services failed: {reason}"));
        }
        loginWaiters.Clear();
        log($"Login to Epic Online Services failed: {reason}");
    }

    private void CheckLogin()
    {
        if (loginDeadline is { } deadline && time.Elapsed > deadline)
        {
            FailLogin(loginAttempt, "no answer");
        }
        if (nextLoginAt is { } next && time.Elapsed > next)
        {
            StartLogin();
        }
    }

    private void HandleQueuedWork()
    {
        // Bounded so that the SDK still gets to run when other threads keep adding work.
        for (int i = 0; i < MAX_QUEUED_DATAGRAMS && workQueue.TryDequeue(out Work work); i++)
        {
            if (work.Socket == null)
            {
                Guard(work.Action!);
                continue;
            }
            Interlocked.Decrement(ref queuedDatagrams);
            try
            {
                Send(work);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(work.Buffer);
            }
        }
    }

    private void CancelQueuedWork()
    {
        while (workQueue.TryDequeue(out Work work))
        {
            work.OnStopped?.Invoke();
        }
    }

    private void Send(in Work work)
    {
        if (localUser == null || !work.Socket!.IsOpen)
        {
            return;
        }
        SendPacketOptions options = new()
        {
            LocalUserId = localUser,
            RemoteUserId = work.Socket.GetPeer(work.PeerId),
            SocketId = work.Socket.Id,
            Channel = 0,
            Data = new ArraySegment<byte>(work.Buffer, 0, work.Length),
            AllowDelayedDelivery = false,
            // LiteNetLib handles reliability and order.
            Reliability = PacketReliability.UnreliableUnordered,
            DisableAutoAcceptConnection = true
        };
        p2p!.SendPacket(ref options);
    }

    private void ReceiveAll()
    {
        for (int i = 0; i < MAX_RECEIVES_PER_TICK && localUser != null; i++)
        {
            ReceivePacketOptions options = new() { LocalUserId = localUser, MaxDataSizeBytes = (uint)receiveBuffer.Length, RequestedChannel = null };
            if (p2p!.ReceivePacket(ref options, ref receivedFrom, ref receivedOn, out _, new ArraySegment<byte>(receiveBuffer), out uint length) != Result.Success)
            {
                return;
            }
            if (receivedOn.SocketName is { } name && sockets.TryGetValue(name, out EosSocket? socket))
            {
                socket.Handler.OnReceived(GetUserId(receivedFrom), new ArraySegment<byte>(receiveBuffer, 0, (int)length));
            }
        }
    }

    private void Close(EosSocket socket)
    {
        if (!socket.IsOpen)
        {
            return;
        }
        socket.IsOpen = false;
        sockets.Remove(socket.Name);
        socket.RemoveNotifications();
        if (localUser != null)
        {
            CloseConnectionsOptions options = new() { LocalUserId = localUser, SocketId = socket.Id };
            p2p!.CloseConnections(ref options);
            lastCloseAt = time.Elapsed;
        }
    }

    /// <summary>
    ///     By default, Windows rounds short waits up to 15 ms, which would add to the ping.
    /// </summary>
    private void UpdateTimerResolution()
    {
        bool needsHighResolution = sockets.Count > 0;
        if (needsHighResolution == hasHighResolutionTimer || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }
        hasHighResolutionTimer = needsHighResolution;
        if (needsHighResolution)
        {
            TimeBeginPeriod(1);
        }
        else
        {
            TimeEndPeriod(1);
        }
    }

    /// <summary>
    ///     Datagrams are received often, so this avoids creating a string for each. The SDK uses one handle per user.
    /// </summary>
    private string GetUserId(ProductUserId user)
    {
        if (!userIdsByHandle.TryGetValue(user.InnerHandle, out string? id))
        {
            userIdsByHandle[user.InnerHandle] = id = user.ToString();
        }
        return id;
    }

    private static void ThrowIfFailed(Result result, string action)
    {
        if (result != Result.Success)
        {
            throw new P2PException(P2PError.UNAVAILABLE, $"Epic Online Services could not {action}: {result}");
        }
    }

    private readonly record struct Work(Action? Action, Action? OnStopped, EosSocket? Socket, string PeerId, byte[] Buffer, int Length);

    /// <summary>
    ///     Public members can be used from any thread, except for the setters.
    /// </summary>
    private sealed class EosSocket(EosP2PTransport transport, string name, IP2PSocketHandler handler) : IP2PSocket
    {
        private readonly Dictionary<string, ProductUserId> peers = [];
        private readonly EosP2PTransport transport = transport;
        private ulong closedNotification;
        private ulong establishedNotification;
        private ulong requestNotification;

        public IP2PSocketHandler Handler { get; } = handler;
        public SocketId Id { get; } = new() { SocketName = name };
        public bool IsOpen { get; set; } = true;
        public string Name { get; } = name;

        public void Connect(string peerId) => transport.Post(() =>
        {
            if (!IsOpen)
            {
                return;
            }
            // Accepting a user who didn't send a request asks them to connect.
            Result result = transport.localUser == null ? Result.InvalidUser : Accept(GetPeer(peerId));
            if (result != Result.Success)
            {
                transport.log($"Could not start a P2P connection: {result}");
                Handler.OnDisconnected(peerId, P2PError.HOST_UNREACHABLE);
            }
        });

        public void Send(string peerId, ArraySegment<byte> datagram)
        {
            if (transport.stopping || datagram.Count > transport.MaxDatagramSize)
            {
                return;
            }
            if (Interlocked.Increment(ref transport.queuedDatagrams) > MAX_QUEUED_DATAGRAMS)
            {
                Interlocked.Decrement(ref transport.queuedDatagrams);
                return;
            }
            byte[] buffer = ArrayPool<byte>.Shared.Rent(datagram.Count);
            Buffer.BlockCopy(datagram.Array!, datagram.Offset, buffer, 0, datagram.Count);
            transport.workQueue.Enqueue(new Work(null, null, this, peerId, buffer, datagram.Count));
            transport.wakeUp.Set();
        }

        public void Disconnect(string peerId) => transport.Post(() => CloseConnection(GetPeer(peerId)));

        public void Dispose() => transport.Post(() => transport.Close(this));

        public ProductUserId GetPeer(string peerId)
        {
            if (!peers.TryGetValue(peerId, out ProductUserId? peer))
            {
                peers[peerId] = peer = ProductUserId.FromString(peerId);
            }
            return peer;
        }

        public void AddNotifications()
        {
            AddNotifyPeerConnectionRequestOptions requestOptions = new() { LocalUserId = transport.localUser, SocketId = Id };
            requestNotification = transport.p2p!.AddNotifyPeerConnectionRequest(ref requestOptions, null, (ref OnIncomingConnectionRequestInfo info) =>
            {
                ProductUserId peer = info.RemoteUserId;
                transport.Guard(() =>
                {
                    if (IsOpen && Handler.ShouldAccept(transport.GetUserId(peer)))
                    {
                        Accept(peer);
                        return;
                    }
                    CloseConnection(peer);
                });
            });

            AddNotifyPeerConnectionEstablishedOptions establishedOptions = new() { LocalUserId = transport.localUser, SocketId = Id };
            establishedNotification = transport.p2p.AddNotifyPeerConnectionEstablished(ref establishedOptions, null, (ref OnPeerConnectionEstablishedInfo info) =>
            {
                ProductUserId peer = info.RemoteUserId;
                ConnectionEstablishedType type = info.ConnectionType;
                transport.Guard(() =>
                {
                    if (IsOpen && type == ConnectionEstablishedType.NewConnection)
                    {
                        Handler.OnConnected(transport.GetUserId(peer));
                    }
                });
            });

            AddNotifyPeerConnectionClosedOptions closedOptions = new() { LocalUserId = transport.localUser, SocketId = Id };
            closedNotification = transport.p2p.AddNotifyPeerConnectionClosed(ref closedOptions, null, (ref OnRemoteConnectionClosedInfo info) =>
            {
                ProductUserId peer = info.RemoteUserId;
                ConnectionClosedReason reason = info.Reason;
                transport.Guard(() =>
                {
                    if (!IsOpen || reason == ConnectionClosedReason.ClosedByLocalUser)
                    {
                        return;
                    }
                    transport.log($"P2P connection closed: {reason}");
                    Handler.OnDisconnected(transport.GetUserId(peer), ToError(reason));
                });
            });
        }

        public void RemoveNotifications()
        {
            transport.p2p!.RemoveNotifyPeerConnectionRequest(requestNotification);
            transport.p2p.RemoveNotifyPeerConnectionEstablished(establishedNotification);
            transport.p2p.RemoveNotifyPeerConnectionClosed(closedNotification);
        }

        private static P2PError ToError(ConnectionClosedReason reason) => reason switch
        {
            ConnectionClosedReason.ClosedByPeer or ConnectionClosedReason.TooManyConnections or ConnectionClosedReason.ConnectionIgnored => P2PError.REFUSED_BY_HOST,
            ConnectionClosedReason.ConnectionFailed or ConnectionClosedReason.NegotiationFailed => P2PError.DIRECT_CONNECTION_FAILED,
            _ => P2PError.HOST_UNREACHABLE
        };

        private Result Accept(ProductUserId peer)
        {
            AcceptConnectionOptions options = new() { LocalUserId = transport.localUser, RemoteUserId = peer, SocketId = Id };
            return transport.p2p!.AcceptConnection(ref options);
        }

        private void CloseConnection(ProductUserId peer)
        {
            if (!IsOpen || transport.localUser == null)
            {
                return;
            }
            CloseConnectionOptions options = new() { LocalUserId = transport.localUser, RemoteUserId = peer, SocketId = Id };
            transport.p2p!.CloseConnection(ref options);
        }
    }
}
#endif
