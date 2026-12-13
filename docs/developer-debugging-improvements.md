# Ideas for improving Nitrox developer debugging

This document records the current debugger capabilities found in the repository and proposes improvements for investigating entity state, simulation ownership, colliders, and network behavior. It is an investigation and design note; none of the ideas below have been implemented.

Repository links below point to the existing code on GitHub. Snippets are excerpts from those files; they illustrate the current implementation rather than proposed finished code.

## Current debugger foundation

The client debugger framework is already a useful base:

- `NitroxDebugManager` opens with **F7**, lists available debuggers, and forwards `OnGUI` to each enabled debugger.
- Debugger subclasses are registered automatically in debug builds by `ClientAutoFacRegistrar`.
- `AbstractDebugger` provides tabs, windows, hotkeys, and skin handling.
- `SceneDebugger` has scene, hierarchy, and GameObject views. `SceneExtraDebugger` has object search and raycast tools, and can open a search result in the Scene debugger.

For example, registration is already automatic:

```csharp
#if DEBUG
containerBuilder.RegisterAssemblyTypes(currentAssembly)
                .AssignableTo<AbstractDebugger>()
                .As<AbstractDebugger>()
                .AsImplementedInterfaces()
                .AsSelf()
                .SingleInstance();
#endif
```

Source: [`ClientAutoFacRegistrar.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/ClientAutoFacRegistrar.cs#L54-L63), [`NitroxDebugManager.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/MonoBehaviours/NitroxDebugManager.cs#L13-L50), [`AbstractDebugger.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/Debuggers/AbstractDebugger.cs#L72-L120), [`SceneDebugger.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/Debuggers/SceneDebugger.cs#L17-L43), [`SceneExtraDebugger.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/Debuggers/SceneExtraDebugger.cs#L21-L44).

## 1. Simulation ownership overlay

### What exists

`EntityDebugger` already iterates Nitrox entities and draws an on-screen label containing ID and GameObject name. It only labels visible entities within a fixed 20 m distance. Its debugger window tab is currently empty.

```csharp
foreach (KeyValuePair<NitroxId, GameObject> gameObjectPairs in NitroxEntity.GetGameObjects())
{
    NitroxId id = gameObjectPairs.Key;
    GameObject gameObject = gameObjectPairs.Value;
    if (gameObject == null || gameObject == Player.mainObject)
    {
        continue;
    }

    Vector3 screenPos = Player.main.viewModelCamera.WorldToScreenPoint(gameObject.transform.position);
    if (screenPos.z > 0 && screenPos.z < 20 &&
        screenPos.x >= 0 && screenPos.x < Screen.width &&
        screenPos.y >= 0 && screenPos.y < Screen.height)
    {
        GUIContent textContent = new($"ID {id}   NAME {gameObject.name}");
        // ...
    }
}
```

Source: [`EntityDebugger.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/Debuggers/EntityDebugger.cs#L31-L59).

The server already broadcasts ownership changes to all clients. Each `SimulatedEntity` includes entity ID, owner `SessionId`, lock type, and whether the entity changes position:

```csharp
public bool ChangesPosition { get; }
public NitroxId Id { get; }
public SessionId SessionId { get; }
public SimulationLockType LockType { get; }
```

Source: [`SimulatedEntity.cs`](https://github.com/dartasen/Nitrox/blob/master/Nitrox.Model/DataStructures/SimulatedEntity.cs#L11-L26). The server broadcasts changes with `SendPacketToAllAsync`, and the client receives those records in `SimulationOwnershipChangeProcessor`.

Source: [`EntitySimulation.cs`](https://github.com/dartasen/Nitrox/blob/master/Nitrox.Server.Subnautica/Models/GameLogic/Entities/EntitySimulation.cs#L111-L117), [`SimulationOwnershipChangeProcessor.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/Communication/Packets/Processors/SimulationOwnershipChangeProcessor.cs#L8-L19).

The client currently stores only locks owned by its local player. `TreatSimulatedEntity` compares the received session ID to the local session, then updates local simulation state; remote ownership is not retained for display:

```csharp
bool isLocalPlayerNewOwner = multiplayerSession.Reservation.SessionId == simulatedEntity.SessionId;
// ...
if (isLocalPlayerNewOwner)
{
    SimulateEntity(simulatedEntity.Id, simulatedEntity.LockType);
}
```

Source: [`SimulationOwnership.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/GameLogic/SimulationOwnership.cs#L83-L101). The existing selected-object drawer consequently reports only the local simulation lock, or `NONE`.

Source: [`NitroxEntityDrawer.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/Debuggers/Drawer/Nitrox/NitroxEntityDrawer.cs#L49-L63).

### Proposed improvement

Retain an in-memory debug view of the latest ownership record for each entity. The natural place to observe changes is the existing ownership processing path, but the diagnostic view should be separate from the operational local-lock dictionary so it cannot change simulation behavior.

For each entity, expose:

- Owner session/player, lock type, and `ChangesPosition`.
- Whether the entry is known, pending, stale, or currently unowned.
- Time since the last ownership update; optionally a short ownership-change history.
- A stable, deterministic color per player, with a special color for server ownership and grey for unknown/unowned.

Render the color on the existing entity label, then add a separate 3D outline or collider overlay when the rendering layer described below exists. A settings tab can filter by player, lock type, distance, entity type, and selected object. Include a legend; color should be a cue, not the only way to distinguish states.

### Initial-sync limitation

On joining, `JoiningManager` obtains initial ownership records from `AssignGlobalRootEntitiesAndGetData`. That method iterates global root entities, so this is not a complete initial snapshot of every entity owned by other connected players. Subsequent ownership changes are broadcast, but a newly joining client can miss ownership that was already established.

Sources: [`JoiningManager.cs`](https://github.com/dartasen/Nitrox/blob/master/Nitrox.Server.Subnautica/Models/GameLogic/JoiningManager.cs#L177-L200), [`EntitySimulation.cs`](https://github.com/dartasen/Nitrox/blob/master/Nitrox.Server.Subnautica/Models/GameLogic/Entities/EntitySimulation.cs#L133-L148).

For a complete overlay, add an opt-in debug request/response that returns ownership records, or extend an appropriate initial-sync path. Keep this debug-only if the data volume or exposure is unsuitable for normal clients. The UI should clearly distinguish “no owner” from “ownership not yet loaded.”

## 2. Nitrox entity explorer

### What exists

`Entities` keeps a map from Nitrox ID to the type it was spawned as, plus transient queues such as pending children and metadata updates. It does not retain a general-purpose authoritative entity snapshot for browsing. `EntityMetadataManager` retains newer metadata only while an entity is still waiting in the spawn queue; once spawned, it applies the metadata to the GameObject.

Sources: [`Entities.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/GameLogic/Entities.cs#L32-L43), [`Entities.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/GameLogic/Entities.cs#L334-L364), [`EntityMetadataManager.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/GameLogic/Spawning/Metadata/EntityMetadataManager.cs#L17-L27), [`EntityMetadataManager.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/GameLogic/Spawning/Metadata/EntityMetadataManager.cs#L73-L99).

The Scene debugger can inspect a selected GameObject and its components. The existing entity drawer shows its Nitrox ID and local simulation lock, and the Scene Tools search can route a result into the Scene debugger.

Sources: [`SceneDebugger.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/Debuggers/SceneDebugger.cs#L17-L43), [`NitroxEntityDrawer.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/Debuggers/Drawer/Nitrox/NitroxEntityDrawer.cs#L10-L37), [`SceneExtraDebugger.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/Debuggers/SceneExtraDebugger.cs#L98-L109).

### Proposed improvement

Fill the empty `EntityDebugger` tab with an entity browser:

- Search by Nitrox ID, GameObject name, entity/model type, and class ID.
- Show the Nitrox entity hierarchy, GameObject hierarchy, prefab/class identifiers, transform, spawn status, and ownership record together.
- Show metadata fields in a readable form, with a clear distinction between data received from the server and values currently applied to the Unity object.
- Provide actions to select the object in `SceneDebugger`, show it in the world, copy its ID, and focus the camera on it.
- Include diagnostic state: known ID without a GameObject, GameObject without a Nitrox ID, pending parent, queued metadata, or entity awaiting spawn/deletion.

There are two different data sources with different guarantees:

1. **Client-side snapshot/cache:** capture spawn and metadata input as it passes through existing client paths. This is straightforward and useful for investigating what the client received, but it is not necessarily the server's current authoritative state.
2. **Server query:** add a debug request/response to retrieve authoritative entity data on demand. This can reveal server/client divergence, but requires protocol, authorization, payload-size, and entity-lifetime decisions.

Avoid silently presenting a cached client snapshot as current server truth. Show source and capture time in the UI.

## 3. Runtime 3D drawing and collider visualizers

### What exists

The repository has a custom drawer for `BoxCollider`. It exposes center, size, enabled state, trigger state, contact offset, and attached rigidbody, but it is an inspector and does not draw the collider in world space.

Source: [`BoxColliderDrawer.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/Debuggers/Drawer/Unity/BoxColliderDrawer.cs#L7-L75). It is currently the only collider-specific custom drawer under `NitroxClient/Debuggers/Drawer/Unity`.

There is already a screen-space line renderer inside `EntityDebugger.DrawLine`, but it uses GUI coordinates and is not suitable for 3D world geometry.

Source: [`EntityDebugger.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/Debuggers/EntityDebugger.cs#L93-L120).

### Gizmos and the game runtime

The game assemblies installed in the investigation environment contain `UWE.DebugGizmos`, with box, sphere, line, point, and quad elements whose draw callbacks call Unity's `Gizmos` API. This is an observation from the installed Subnautica managed assemblies, not repository source, so exact availability can vary by game version.

There is no `Editor.DrawRay` method to use here. `Gizmos.DrawRay` is the Unity gizmo API used from `OnDrawGizmos`; `Debug.DrawRay` is a separate Unity debug API. The game's `UWE.DebugGizmos` component wraps gizmo primitives in its own element API, but the `Gizmos`/`OnDrawGizmos` workflow is intended for editor visualization and should not be assumed to render in the shipped game. A developer-facing Nitrox debugger needs a runtime-capable drawing path rather than relying on editor gizmos. The installed game's `ClipMapManager` uses a camera post-render callback and low-level GL drawing for its own debug lines; this is a useful investigation lead, but not a repository implementation to copy verbatim.

### Proposed improvement

Create one small runtime debug-drawing service and use it for all in-world overlays. Support line, ray, wire-box, wire-sphere, wire-capsule, arrow, and label primitives, with explicit color, duration, depth behavior, and cleanup. Batch geometry by camera/frame where possible and keep drawing disabled unless a debug visualizer is enabled.

Then add collider visualizers:

- Draw `BoxCollider`, `SphereCollider`, and `CapsuleCollider` from their world-space transforms, including rotated/scaled objects.
- Draw `CharacterController` capsule bounds.
- For `MeshCollider`, prefer selected-object or explicitly filtered rendering; drawing all mesh edges can be expensive and visually noisy.
- Distinguish triggers, disabled colliders, rigidbody state, and collider type with both color and a legend/label.
- Offer filters for selected object, distance, layer, and trigger/solid state. Add a per-component “draw in world” toggle in the inspector.

The existing `BoxColliderDrawer` is a natural starting point for linking the world visualization to the component inspector. Drawing must be read-only by default: the current drawer itself exposes editable fields, so visualization should not accidentally mutate game collision state.

### Additional visualizers using the same service

- Rigidbody velocity and angular-velocity arrows.
- Raycast origin, direction, hit point, and hit normal for the existing Scene Tools raycast.
- Remote-player interpolation target compared with the rendered position.
- Entity bounds and world-cell boundaries.
- Ownership colors from the preceding section.

## 4. Network debugger improvements

### What exists

`NetworkDebugger` already has All, Sent, Received, Type Count, and Filter tabs, and keeps at most 100 displayed packet wrappers. It can expand a packet and displays `Packet.ToString()`.

Sources: [`NetworkDebugger.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/Debuggers/NetworkDebugger.cs#L13-L59), [`NetworkDebugger.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/Debuggers/NetworkDebugger.cs#L84-L118), [`NetworkDebugger.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/Debuggers/NetworkDebugger.cs#L186-L224).

### Proposed improvement

- Add a structured packet inspector instead of relying only on `ToString()`.
- Filter by entity ID, packet type, direction, and time range.
- Link entity-bearing packets to the Entity debugger and Scene debugger.
- Show per-type packet count and bytes, and optionally export a bounded capture for offline diagnosis.
- Make retention configurable and bounded by both packet count and memory/byte size.

The existing filter already includes high-value entity and ownership packet types, so structured presentation and entity navigation can add value without changing packet flow.

## 5. Scene debugger and workflow improvements

The Scene Tools search already paginates results and calls `InspectGameObject` on a selected result. Reuse that selection path instead of creating parallel scene-navigation state.

Potential additions:

- Add “copy Nitrox ID”, “open entity details”, and “draw bounds” actions wherever a Nitrox ID is shown.
- Cross-link a selected Scene object to its ownership record and recent packets.
- Remember enabled debugger windows and positions for the developer's current session.
- Make the entity label distance adjustable and provide filters; the current overlay hard-codes a 20 m depth cutoff and measures/positions labels while rendering.
- Add a small shared diagnostics panel for active scene, player/session, loaded entity count, and pending spawn/metadata counts.

Sources: [`SceneExtraDebugger.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/Debuggers/SceneExtraDebugger.cs#L80-L109), [`NitroxDebugManager.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/MonoBehaviours/NitroxDebugManager.cs#L93-L142), [`EntityDebugger.cs`](https://github.com/dartasen/Nitrox/blob/master/NitroxClient/Debuggers/EntityDebugger.cs#L48-L77).

## Suggested implementation order

1. **Fill the existing Entity debugger tab** with search, selection links, and local diagnostics; this needs no new protocol.
2. **Add ownership observation and display** using ownership change packets, while explicitly showing incomplete initial data until a snapshot mechanism exists.
3. **Implement and validate the runtime drawing service** with a single selected-object box before adding broad collider rendering.
4. **Add collider and movement visualizers** behind filters and opt-in toggles.
5. **Improve packet/entity cross-links**, then decide whether a server-side snapshot query is worth the protocol and authorization work.

This sequence favors local changes first, limits risk to gameplay, and gives later features a common entity-selection and rendering foundation.
