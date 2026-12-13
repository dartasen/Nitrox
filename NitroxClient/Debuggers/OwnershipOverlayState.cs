#if DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics;
using Nitrox.Model.Core;
using Nitrox.Model.DataStructures;
using Nitrox.Model.Packets;
using Nitrox.Model.Subnautica.Packets;

namespace NitroxClient.Debuggers;

internal sealed class OwnershipOverlayState
{
    private static readonly long requestTimeout = 10 * Stopwatch.Frequency;
    private readonly Dictionary<NitroxId, Entry> entries = [];
    private readonly LinkedList<NitroxId> recency = new();
    private readonly int maxEntities;
    private readonly int historySize;

    public OwnershipOverlayState() : this(4096, 8)
    {
    }

    internal OwnershipOverlayState(int maxEntities, int historySize)
    {
        this.maxEntities = maxEntities;
        this.historySize = historySize;
    }

    public void Observe(Packet packet, SessionId? localSessionId, Func<SessionId, string?> findName, long now)
    {
        switch (packet)
        {
            case InitialPlayerSync initialSync:
                ObserveInitialSync(initialSync.InitialSimulationOwnerships, findName, now);
                break;
            case SimulationOwnershipChange change:
                ObserveSimulation(change.Entities, Source.Broadcast, findName, now);
                break;
            case SpawnEntities spawn:
                ObserveSimulation(spawn.Simulations, Source.Spawn, findName, now);
                break;
            case SimulationOwnershipResponse { Id: { } id } response:
                if (entries.TryGetValue(id, out Entry entry) && entry.Pending?.Lock == response.LockType)
                {
                    entry.Pending = null;
                }
                if (response.LockAcquired && localSessionId is { } owner)
                {
                    Record(id, new(owner, null, response.LockType, null, Source.Grant, now));
                }
                break;
            case DropSimulationOwnership { EntityId: { } id }:
                Record(id, new(null, null, null, null, Source.Drop, now));
                break;
            case Disconnect disconnect when disconnect.SessionId.IsPlayer && disconnect.SessionId != localSessionId:
                foreach (Entry existing in entries.Values)
                {
                    if (existing.Latest is { StaleSince: null } observation && observation.Owner == disconnect.SessionId)
                    {
                        existing.Update(observation with { StaleSince = now });
                    }
                }
                break;
            case EntityDestroyed { Id: { } id } when entries.TryGetValue(id, out Entry destroyed):
                recency.Remove(destroyed.Node);
                entries.Remove(id);
                break;
        }
    }

    internal void ObserveInitialSync(IEnumerable<SimulatedEntity>? simulations, Func<SessionId, string?> findName, long now) =>
        ObserveSimulation(simulations, Source.InitialSync, findName, now);

    public void ObserveRequest(SimulationOwnershipRequest request, long now)
    {
        if (request.Id is { } id)
        {
            Touch(id).Pending = new(request.LockType, now);
        }
    }

    public Snapshot GetSnapshot(NitroxId id, long now)
    {
        if (!entries.TryGetValue(id, out Entry entry))
        {
            return default;
        }

        SimulationLockType? pendingLock = entry.Pending is { } pending && now - pending.SentAt < requestTimeout
            ? pending.Lock
            : null;
        return new(entry.Latest, pendingLock);
    }

    public IEnumerable<Observation> GetHistory(NitroxId id) => entries.TryGetValue(id, out Entry entry) ? entry.History : [];

    private void ObserveSimulation(IEnumerable<SimulatedEntity>? simulations, Source source, Func<SessionId, string?> findName, long now)
    {
        if (simulations == null)
        {
            return;
        }

        foreach (SimulatedEntity simulation in simulations)
        {
            if (simulation?.Id is not { } id ||
                (source == Source.InitialSync && entries.TryGetValue(id, out Entry existing) && existing.Latest is not null))
            {
                continue;
            }

            SessionId owner = simulation.SessionId;
            Record(id, new(owner, owner.IsPlayer ? findName(owner) : null, simulation.LockType, simulation.ChangesPosition, source, now));
        }
    }

    private void Record(NitroxId id, Observation observation) => Touch(id).Update(observation);

    private Entry Touch(NitroxId id)
    {
        if (entries.TryGetValue(id, out Entry entry))
        {
            recency.Remove(entry.Node);
            recency.AddLast(entry.Node);
            return entry;
        }

        if (entries.Count == maxEntities && recency.First is { } oldest)
        {
            entries.Remove(oldest.Value);
            recency.RemoveFirst();
        }
        entry = new(recency.AddLast(id), historySize);
        entries.Add(id, entry);
        return entry;
    }

    internal enum Source
    {
        InitialSync,
        Broadcast,
        Spawn,
        Grant,
        Drop
    }

    internal readonly record struct Observation(
        SessionId? Owner, string? OwnerName, SimulationLockType? Lock, bool? ChangesPosition, Source Source, long ObservedAt, long? StaleSince = null);

    internal readonly record struct Snapshot(Observation? Latest, SimulationLockType? PendingLock);

    private sealed class Entry(LinkedListNode<NitroxId> node, int historySize)
    {
        public LinkedListNode<NitroxId> Node { get; } = node;
        public Observation? Latest { get; private set; }
        public Queue<Observation> History { get; } = new(historySize);
        public (SimulationLockType Lock, long SentAt)? Pending { get; set; }

        public void Update(Observation next)
        {
            Observation? previous = Latest;
            if (next.OwnerName == null && previous is { StaleSince: null } last && last.Owner == next.Owner)
            {
                next = next with { OwnerName = last.OwnerName };
            }
            Latest = next;

            if (previous is { } previousValue &&
                previousValue.Owner == next.Owner && previousValue.Lock == next.Lock &&
                previousValue.ChangesPosition == next.ChangesPosition && previousValue.StaleSince == next.StaleSince)
            {
                return;
            }

            if (History.Count == historySize)
            {
                History.Dequeue();
            }
            History.Enqueue(next);
        }
    }
}
#endif
