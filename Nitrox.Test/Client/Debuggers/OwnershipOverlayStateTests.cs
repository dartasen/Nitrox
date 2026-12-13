#if DEBUG
using System.Diagnostics;
using Nitrox.Model.Core;
using Nitrox.Model.DataStructures;
using Nitrox.Model.Packets;
using Nitrox.Model.Subnautica.Packets;

namespace NitroxClient.Debuggers;

[TestClass]
public class OwnershipOverlayStateTests
{
    private static readonly SessionId local = (ushort)1;
    private static readonly SessionId remote = (ushort)2;

    [TestMethod]
    public void ExplicitDropIsDifferentFromMissingObservationAndServerMarker()
    {
        OwnershipOverlayState tracker = new();
        NitroxId id = new();

        tracker.GetSnapshot(id, 1).Latest.Should().BeNull();

        Observe(tracker, Assignment(id, SessionId.SERVER_ID), 2);
        tracker.GetSnapshot(id, 2).Latest!.Value.Owner.Should().Be((SessionId)SessionId.SERVER_ID);

        Observe(tracker, new DropSimulationOwnership(id), 3);

        OwnershipOverlayState.Observation dropped = tracker.GetSnapshot(id, 3).Latest!.Value;
        dropped.Source.Should().Be(OwnershipOverlayState.Source.Drop);
        dropped.Owner.Should().BeNull();
        dropped.Lock.Should().BeNull();
    }

    [TestMethod]
    public void DeniedRequestKeepsRemoteObservationAndGrantRecordsLocalWithUnknownMovement()
    {
        OwnershipOverlayState tracker = new();
        NitroxId id = new();
        Observe(tracker, Assignment(id, remote, changesPosition: true), 1);

        tracker.ObserveRequest(new(local, id, SimulationLockType.EXCLUSIVE), 2);
        OwnershipOverlayState.Snapshot pending = tracker.GetSnapshot(id, 2);
        pending.PendingLock.Should().Be(SimulationLockType.EXCLUSIVE);
        pending.Latest!.Value.Owner.Should().Be(remote);

        Observe(tracker, new SimulationOwnershipResponse(id, false, SimulationLockType.EXCLUSIVE), 3);
        OwnershipOverlayState.Snapshot denied = tracker.GetSnapshot(id, 3);
        denied.PendingLock.Should().BeNull();
        denied.Latest.Should().Be(pending.Latest);
        tracker.GetHistory(id).Should().ContainSingle();

        tracker.ObserveRequest(new(local, id, SimulationLockType.EXCLUSIVE), 4);
        Observe(tracker, new SimulationOwnershipResponse(id, true, SimulationLockType.EXCLUSIVE), 5);
        OwnershipOverlayState.Snapshot granted = tracker.GetSnapshot(id, 5);
        granted.PendingLock.Should().BeNull();
        granted.Latest!.Value.Owner.Should().Be(local);
        granted.Latest.Value.Lock.Should().Be(SimulationLockType.EXCLUSIVE);
        granted.Latest.Value.ChangesPosition.Should().BeNull();
    }

    [TestMethod]
    public void AReplyForAnotherLockDoesNotClearPendingButItCanExpire()
    {
        OwnershipOverlayState tracker = new();
        NitroxId id = new();
        tracker.ObserveRequest(new(local, id, SimulationLockType.EXCLUSIVE), 1);

        Observe(tracker, new SimulationOwnershipResponse(id, false, SimulationLockType.TRANSIENT), 2);

        tracker.GetSnapshot(id, 2).PendingLock.Should().Be(SimulationLockType.EXCLUSIVE);
        tracker.GetSnapshot(id, 11 * Stopwatch.Frequency).Should().Be(default(OwnershipOverlayState.Snapshot));
        tracker.GetHistory(id).Should().BeEmpty();
    }

    [TestMethod]
    public void InitialSyncFillsMissingRecordsWithoutReplayingOlderOwnership()
    {
        OwnershipOverlayState tracker = new();
        NitroxId spawnedId = new();
        NitroxId initialOnlyId = new();
        Observe(tracker, new SpawnEntities([], [new(spawnedId, remote, true, SimulationLockType.TRANSIENT)], [], true), 1);

        tracker.ObserveInitialSync(
            [new(spawnedId, local, false, SimulationLockType.EXCLUSIVE), new(initialOnlyId, local, false, SimulationLockType.TRANSIENT)],
            FindName, 2);

        OwnershipOverlayState.Observation spawned = tracker.GetSnapshot(spawnedId, 2).Latest!.Value;
        spawned.Owner.Should().Be(remote);
        spawned.Source.Should().Be(OwnershipOverlayState.Source.Spawn);
        tracker.GetHistory(spawnedId).Should().ContainSingle();
        tracker.GetSnapshot(initialOnlyId, 2).Latest!.Value.Source.Should().Be(OwnershipOverlayState.Source.InitialSync);
    }

    [TestMethod]
    public void DisconnectMarksOnlyStillOwnedEntitiesStaleUntilReassignment()
    {
        OwnershipOverlayState tracker = new();
        NitroxId staleId = new();
        NitroxId transferredId = new();
        Observe(tracker, Assignment(staleId, remote), 1);
        Observe(tracker, Assignment(transferredId, remote), 1);
        Observe(tracker, Assignment(transferredId, local), 2);

        Observe(tracker, new Disconnect(remote), 3);

        OwnershipOverlayState.Observation stale = tracker.GetSnapshot(staleId, 3).Latest!.Value;
        stale.Owner.Should().Be(remote);
        stale.OwnerName.Should().Be("Remote player");
        stale.StaleSince.Should().Be(3);
        stale.ObservedAt.Should().Be(1);
        tracker.GetSnapshot(transferredId, 3).Latest!.Value.StaleSince.Should().BeNull();

        Observe(tracker, Assignment(staleId, local), 4);

        tracker.GetSnapshot(staleId, 4).Latest!.Value.StaleSince.Should().BeNull();
        tracker.GetHistory(staleId).Select(item => item.StaleSince).Should().Equal(null, 3L, null);
    }

    [TestMethod]
    public void HistoryDeduplicatesAndEvictsOldestObservationsAndEntities()
    {
        OwnershipOverlayState tracker = new(2, 2);
        NitroxId tracked = new();
        NitroxId evicted = new();
        NitroxId third = new();
        Observe(tracker, Assignment(tracked, remote), 1);
        Observe(tracker, Assignment(evicted, local), 2);
        Observe(tracker, Assignment(tracked, remote), 3);
        tracker.GetSnapshot(tracked, 3).Latest!.Value.ObservedAt.Should().Be(3);
        tracker.GetHistory(tracked).Should().ContainSingle();

        Observe(tracker, Assignment(third, remote), 4);
        Observe(tracker, new DropSimulationOwnership(tracked), 5);
        Observe(tracker, Assignment(tracked, local), 6);

        tracker.GetSnapshot(evicted, 6).Latest.Should().BeNull();
        tracker.GetHistory(tracked).Select(item => item.Source).Should()
               .Equal(OwnershipOverlayState.Source.Drop, OwnershipOverlayState.Source.Broadcast);

        Observe(tracker, new EntityDestroyed(tracked), 7);
        tracker.GetHistory(tracked).Should().BeEmpty();
        tracker.GetSnapshot(tracked, 7).Latest.Should().BeNull();
    }

    private static void Observe(OwnershipOverlayState tracker, Packet packet, long now) => tracker.Observe(packet, local, FindName, now);

    private static string? FindName(SessionId id) => id == remote ? "Remote player" : null;

    private static SimulationOwnershipChange Assignment(NitroxId id, SessionId owner, bool changesPosition = false) =>
        new(id, owner, SimulationLockType.TRANSIENT, changesPosition);
}
#endif
