using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using Nitrox.Model.Core;
using Nitrox.Model.Networking.P2P;
using Nitrox.Server.Subnautica.Models.AppEvents;

namespace Nitrox.Server.Subnautica.Models.Communication;

/// <summary>
///     Assigns session ids to player connections. Each session id is unique for the current server instance.
///     A session id will be reused when connections are lost. It will take at least 10 minutes before a session id is
///     reused to prevent impersonation and other bugs.
/// </summary>
internal sealed class SessionManager(ISessionCleaner.Trigger sessionCleanTrigger, P2PPeerRegistry p2pPeerRegistry, ILogger<SessionManager> logger)
{
    private readonly ILogger<SessionManager> logger = logger;
    private readonly P2PPeerRegistry p2pPeerRegistry = p2pPeerRegistry;
    private readonly Queue<(TimeSpan ReturnedTimeStamp, SessionId Id)> returnedSessionIds = [];
    private readonly ISessionCleaner.Trigger sessionCleanTrigger = sessionCleanTrigger;
    private readonly Dictionary<EndpointKey, SessionId> sessionIdByEndpoint = [];
    private readonly Lock sessionLock = new();
    private readonly Dictionary<SessionId, Session> sessions = [];
    private readonly Stopwatch time = Stopwatch.StartNew();

    /// <summary>
    ///     The next session id. Returns a prior id if <see cref="returnedSessionIds" /> are available.
    /// </summary>
    private SessionId NextSessionId
    {
        get
        {
            SessionId id = 0;
            lock (sessionLock)
            {
                if (returnedSessionIds.Count > 0 && returnedSessionIds.TryPeek(out (TimeSpan ReturnedTimeStamp, SessionId Id) entry) && (time.Elapsed - entry.ReturnedTimeStamp).TotalMinutes >= SessionId.DELAY_REUSE_MINUTES)
                {
                    id = returnedSessionIds.Dequeue().Id;
                }
                if (id == 0)
                {
                    id = ++field;
                }
            }
            Debug.Assert(id > 0);
            return id;
        }
    }

    public Session GetOrCreateSession(IPEndPoint endPoint)
    {
        Session session;
        EndpointKey key = ToKey(endPoint);
        bool created = false;
        lock (sessionLock)
        {
            if (!sessionIdByEndpoint.TryGetValue(key, out SessionId id))
            {
                id = NextSessionId;
                if (sessionIdByEndpoint.TryAdd(key, id))
                {
                    session = new Session(id, endPoint, p2pPeerRegistry.GetPeerId(endPoint));
                    sessions.Add(id, session);
                    created = true;
                }
            }

            session = sessions[id];
        }
        if (created)
        {
            logger.ZLogInformation($"Created session #{session.Id} for connection {endPoint}");
        }
        return session;
    }

    public IPEndPoint? GetEndPoint(SessionId sessionId)
    {
        lock (sessionLock)
        {
            sessions.TryGetValue(sessionId, out Session session);
            return session?.EndPoint;
        }
    }

    /// <summary>
    ///     Returns the P2P user id of the player or null if the player isn't connected through a P2P tunnel.
    /// </summary>
    public string? GetP2PUserId(SessionId sessionId)
    {
        lock (sessionLock)
        {
            sessions.TryGetValue(sessionId, out Session session);
            return session?.P2PUserId;
        }
    }

    /// <summary>
    ///     Returns true if the player runs the game on the same machine as this server. Checking the IP address isn't enough
    ///     because P2P tunnels end on this machine.
    /// </summary>
    public bool IsOnHostMachine(SessionId sessionId)
    {
        Session session;
        lock (sessionLock)
        {
            sessions.TryGetValue(sessionId, out session);
        }
        return session is { P2PUserId: null } && session.EndPoint.Address.IsLocalhost();
    }

    public bool IsConnected(SessionId sessionId)
    {
        lock (sessionLock)
        {
            return sessions.ContainsKey(sessionId);
        }
    }

    public async Task<bool> RemoveSessionAsync(SessionId sessionId)
    {
        Session session;
        int sessionCountAfter;
        lock (sessionLock)
        {
            if (!sessions.Remove(sessionId, out session))
            {
                return false;
            }
            sessionCountAfter = sessions.Count;
            sessionIdByEndpoint.Remove(ToKey(session.EndPoint));
            returnedSessionIds.Enqueue((time.Elapsed, session.Id));
        }
        logger.ZLogTrace($"Removing session #{sessionId}");
        await sessionCleanTrigger.InvokeAsync(new ISessionCleaner.Args(session, sessionCountAfter));
        logger.ZLogTrace($"Removed session #{sessionId}");
        return true;
    }

    public int GetSessionCount()
    {
        lock (sessionLock)
        {
            return sessions.Count;
        }
    }

    private EndpointKey ToKey(IPEndPoint endPoint) => new(endPoint.Address, (ushort)endPoint.Port);

    /// <param name="Id">The session id.</param>
    /// <param name="EndPoint">The remote address, or the server's end of the tunnel if connected through P2P.</param>
    /// <param name="P2PUserId">Only set if the player is connected through P2P.</param>
    public record Session(SessionId Id, IPEndPoint EndPoint, string? P2PUserId = null);

    private record EndpointKey(IPAddress Address, ushort Port);
}
