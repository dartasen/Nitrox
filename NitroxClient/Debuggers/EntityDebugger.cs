#if DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Nitrox.Model.Core;
using Nitrox.Model.DataStructures;
using NitroxClient.MonoBehaviours;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace NitroxClient.Debuggers;

[ExcludeFromCodeCoverage]
public sealed class EntityDebugger : AbstractDebugger
{
    private const int WINDOW_ID = 421;
    private const float DEFAULT_RANGE = 20f;
    private const float TEXT_X_OFFSET = 20f;
    private const float LINE_MAX_DISTANCE = 15f;
    private const float FULL_SIZE_DISTANCE = 5f;
    private const int NEAR_FONT_SIZE = 13;
    private const int FAR_FONT_SIZE = 8;
    private const int MAX_STACKED_LABELS = 4;
    private const float RENDERER_CACHE_SECONDS = 2f;
    private static readonly Color labelBgColor = new(0.2f, 0.2f, 0.2f, 0.5f);
    private static readonly Color serverMarkerColor = new(1f, 0.55f, 0.15f);
    private static readonly SimulationLockType[] lockTypes = (SimulationLockType[])Enum.GetValues(typeof(SimulationLockType));
    private static readonly string[] lockOptions = ["Any", "None", .. Enum.GetNames(typeof(SimulationLockType))];

    private readonly SceneDebugger sceneDebugger;
    private readonly List<LabelCandidate> candidates = [];
    private readonly List<PlacedLabel> placedLabels = [];
    private readonly List<LabelCluster> clusters = [];
    private readonly Dictionary<int, GUIStyle> labelStyles = [];
    private readonly Dictionary<int, Renderer[]> renderersByObject = [];
    private float rendererCacheTime;
    private bool showOwnership;
    private bool glowSimulated = true;
    private bool selectedOnly;
    private float range = DEFAULT_RANGE;
    private string ownerFilter = "";
    private string entityTypeFilter = "";
    private int lockFilter;

    public EntityDebugger(SceneDebugger sceneDebugger) : base(WINDOW_ID, 380, null, KeyCode.E, true, false, false, GUISkinCreationOptions.DERIVEDCOPY)
    {
        this.sceneDebugger = sceneDebugger;
        ActiveTab = AddTab("Ownership", RenderOwnershipTab);
    }

    private void RenderOwnershipTab()
    {
        showOwnership = GUILayout.Toggle(showOwnership, "Show ownership on entity labels");
        if (!showOwnership)
        {
            return;
        }

        glowSimulated = GUILayout.Toggle(glowSimulated, "Outline entities this client simulates");
        GUILayout.Label("Owner (name, session ID, or status)");
        ownerFilter = GUILayout.TextField(ownerFilter);
        GUILayout.Label("Simulation lock");
        lockFilter = GUILayout.Toolbar(lockFilter, lockOptions);
        GUILayout.Label($"Range: {range:0} m");
        range = GUILayout.HorizontalSlider(range, 1f, 200f);
        GUILayout.Label("Entity type");
        entityTypeFilter = GUILayout.TextField(entityTypeFilter);
        selectedOnly = GUILayout.Toggle(selectedOnly, "Only the object selected in the Scene debugger");

        GUILayout.Space(8f);
        GUILayout.Label("Legend: player colors are assigned per session.");
        GUILayout.Label("Orange: server marker. Gray: unknown or unowned.");
        GUILayout.Label("Pulsing outline: this client holds a simulation lock.");
        GUILayout.Label("Last observed by this client; not a server snapshot.");
        if (!Multiplayer.Joined)
        {
            GUILayout.Label("Join a multiplayer session to see ownership.");
            return;
        }

        GameObject selected = sceneDebugger.SelectedObject;
        if (!selected || !selected.TryGetComponent(out NitroxEntity entity) || entity.Id == null)
        {
            GUILayout.Label("Select a Nitrox entity in the Scene debugger to see its history.");
            return;
        }

        RenderSelectedEntity(Multiplayer.Main, entity.Id);
    }

    public override void OnGUI()
    {
        if (!Enabled)
        {
            return;
        }

        if (Event.current.type == EventType.Repaint && Player.main && Player.main.viewModelCamera)
        {
            Multiplayer? session = showOwnership && Multiplayer.Joined ? Multiplayer.Main : null;
            DrawEntityLabels(Player.main.viewModelCamera, session);
        }
        base.OnGUI();
    }

    private void DrawEntityLabels(Camera camera, Multiplayer? session)
    {
        candidates.Clear();
        string ownerQuery = ownerFilter.Trim();
        string typeQuery = entityTypeFilter.Trim();
        GameObject selected = sceneDebugger.SelectedObject;
        Transform playerTransform = Player.main.transform;
        float maxDistance = session != null ? range : DEFAULT_RANGE;
        bool drawGlow = session != null && glowSimulated;
        Color localColor = session != null ? GetOwnerColor(session.OwnershipLocalSessionId) : Color.white;
        Vector3 cameraPosition = camera.transform.position;
        long now = Stopwatch.GetTimestamp();
        foreach (KeyValuePair<NitroxId, GameObject> pair in NitroxEntity.GetGameObjects())
        {
            NitroxId id = pair.Key;
            GameObject gameObject = pair.Value;
            // Inventory items, equipment and held tools live under the player and would all stack on the camera.
            if (!gameObject || !gameObject.activeInHierarchy || gameObject.transform.IsChildOf(playerTransform) ||
                (session != null && selectedOnly && gameObject != selected))
            {
                continue;
            }

            Vector3 position = gameObject.transform.position;
            float distance = Vector3.Distance(position, cameraPosition);
            if (distance > maxDistance)
            {
                continue;
            }
            Vector3 screenPos = camera.WorldToScreenPoint(position);
            if (!(screenPos.z > 0 && screenPos.x >= 0 && screenPos.x < Screen.width &&
                  screenPos.y >= 0 && screenPos.y < Screen.height))
            {
                continue;
            }

            Color? accent = null;
            string ownerSuffix = "";
            if (session != null)
            {
                if (typeQuery.Length > 0)
                {
                    Type? entityType = session.FindOwnershipEntityType(id);
                    if (!Matches(entityType?.Name ?? "Unknown", typeQuery))
                    {
                        continue;
                    }
                }

                OwnershipOverlayState.Snapshot snapshot = session.OwnershipOverlay.GetSnapshot(id, now);
                SimulationLockType? currentLock = snapshot.Latest?.Lock;
                if (!MatchesLock(currentLock))
                {
                    continue;
                }
                string owner = FormatOwner(snapshot.Latest, session, resolveLiveName: true);
                if (!Matches(owner, ownerQuery))
                {
                    continue;
                }

                accent = GetOwnerColor(snapshot.Latest?.Owner);
                string lockSuffix = currentLock is { } lockType ? $" [{lockType}]" : "";
                string pendingSuffix = snapshot.PendingLock is not null ? " (pending)" : "";
                ownerSuffix = $"   {owner}{lockSuffix}{pendingSuffix}";

                if (drawGlow && session.IsLocallySimulated(id))
                {
                    DrawGlow(camera, gameObject, localColor);
                }
            }

            candidates.Add(new(screenPos, distance, $"ID {id}   NAME {gameObject.name}{ownerSuffix}", accent));
        }

        // Nearest labels get placement priority, so crowded far-away entities are the ones collapsed.
        candidates.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));
        placedLabels.Clear();
        clusters.Clear();
        foreach (LabelCandidate candidate in candidates)
        {
            DrawLabel(candidate, maxDistance);
        }
        foreach (LabelCluster cluster in clusters)
        {
            if (cluster.Hidden > 0)
            {
                GUIContent more = new($"+{cluster.Hidden} more");
                GUIStyle style = GetLabelStyle(FAR_FONT_SIZE);
                Vector2 size = style.CalcSize(more);
                GUI.Box(new Rect(cluster.Bottom.x, cluster.Bottom.yMax, size.x, size.y), more, style);
            }
        }
    }

    private void DrawLabel(LabelCandidate candidate, float maxDistance)
    {
        float scale = Mathf.InverseLerp(FULL_SIZE_DISTANCE, Mathf.Max(maxDistance, FULL_SIZE_DISTANCE + 1f), candidate.Distance);
        GUIStyle style = GetLabelStyle(Mathf.RoundToInt(Mathf.Lerp(NEAR_FONT_SIZE, FAR_FONT_SIZE, scale)));
        GUIContent content = new(candidate.Text);
        Vector2 size = style.CalcSize(content) + new Vector2(10f, 0f);
        Vector2 point = new(candidate.ScreenPos.x, Screen.height - candidate.ScreenPos.y);
        Rect drawSize = new(point.x + TEXT_X_OFFSET, point.y, size.x, size.y);
        LabelCluster? cluster = null;
        int stacked = 0;
        while (TryFindOverlap(drawSize, out PlacedLabel overlapped))
        {
            cluster ??= overlapped.Cluster;
            drawSize.x = overlapped.Rect.x;
            drawSize.y = overlapped.Rect.yMax;
            if (++stacked > MAX_STACKED_LABELS || drawSize.yMax > Screen.height)
            {
                cluster.Hidden++;
                return;
            }
        }

        if (cluster == null)
        {
            cluster = new LabelCluster { Bottom = drawSize };
            clusters.Add(cluster);
        }
        else if (drawSize.yMax > cluster.Bottom.yMax)
        {
            cluster.Bottom = drawSize;
        }
        placedLabels.Add(new(drawSize, cluster));

        if (candidate.Distance <= LINE_MAX_DISTANCE)
        {
            DrawLine(point, new Vector2(drawSize.x, drawSize.center.y), candidate.Accent ?? Color.white, 2f);
        }

        Color oldBgColor = GUI.backgroundColor;
        Color oldColor = GUI.color;
        GUI.backgroundColor = labelBgColor;
        GUI.color = Color.white;
        GUI.Box(drawSize, content, style);
        if (candidate.Accent is { } color)
        {
            GUI.color = color;
            GUI.DrawTexture(new Rect(drawSize.x, drawSize.y, 3f, drawSize.height), Texture2D.whiteTexture);
        }
        GUI.backgroundColor = oldBgColor;
        GUI.color = oldColor;
    }

    private bool TryFindOverlap(Rect rect, out PlacedLabel overlapped)
    {
        foreach (PlacedLabel placed in placedLabels)
        {
            if (placed.Rect.Overlaps(rect))
            {
                overlapped = placed;
                return true;
            }
        }
        overlapped = default;
        return false;
    }

    private GUIStyle GetLabelStyle(int fontSize)
    {
        if (!labelStyles.TryGetValue(fontSize, out GUIStyle style))
        {
            style = new GUIStyle(GUI.skin.box) { fontSize = fontSize, alignment = TextAnchor.MiddleLeft, wordWrap = false };
            labelStyles.Add(fontSize, style);
        }
        return style;
    }

    /// <summary>
    ///     Screen-space outline around the entity's renderers. Read-only: it never touches materials or the game's rendering.
    /// </summary>
    private void DrawGlow(Camera camera, GameObject gameObject, Color color)
    {
        if (!TryGetScreenBounds(camera, gameObject, out Rect bounds))
        {
            return;
        }

        float pulse = 0.6f + 0.25f * Mathf.Sin(Time.unscaledTime * 4f);
        Color oldColor = GUI.color;
        for (int layer = 0; layer < 3; layer++)
        {
            float padding = 2f + layer * 3f;
            GUI.color = new Color(color.r, color.g, color.b, pulse / (layer + 1));
            DrawOutline(new Rect(bounds.x - padding, bounds.y - padding, bounds.width + 2f * padding, bounds.height + 2f * padding), 3f);
        }
        GUI.color = oldColor;
    }

    private bool TryGetScreenBounds(Camera camera, GameObject gameObject, out Rect screenBounds)
    {
        screenBounds = default;
        if (Time.unscaledTime - rendererCacheTime > RENDERER_CACHE_SECONDS)
        {
            renderersByObject.Clear();
            rendererCacheTime = Time.unscaledTime;
        }
        int key = gameObject.GetInstanceID();
        if (!renderersByObject.TryGetValue(key, out Renderer[] renderers))
        {
            renderers = gameObject.GetComponentsInChildren<Renderer>();
            renderersByObject.Add(key, renderers);
        }

        Bounds worldBounds = new(gameObject.transform.position, Vector3.one * 0.5f);
        bool hasRendererBounds = false;
        foreach (Renderer renderer in renderers)
        {
            if (!renderer || !renderer.enabled || renderer is ParticleSystemRenderer)
            {
                continue;
            }
            if (hasRendererBounds)
            {
                worldBounds.Encapsulate(renderer.bounds);
            }
            else
            {
                worldBounds = renderer.bounds;
                hasRendererBounds = true;
            }
        }

        Vector2 min = new(float.MaxValue, float.MaxValue);
        Vector2 max = new(float.MinValue, float.MinValue);
        for (int i = 0; i < 8; i++)
        {
            Vector3 direction = new((i & 1) == 0 ? -1f : 1f, (i & 2) == 0 ? -1f : 1f, (i & 4) == 0 ? -1f : 1f);
            Vector3 screen = camera.WorldToScreenPoint(worldBounds.center + Vector3.Scale(worldBounds.extents, direction));
            if (screen.z <= 0)
            {
                // Camera is inside or behind the bounds (e.g. piloting the entity); an outline would cover the whole screen.
                return false;
            }
            Vector2 guiPoint = new(screen.x, Screen.height - screen.y);
            min = Vector2.Min(min, guiPoint);
            max = Vector2.Max(max, guiPoint);
        }

        screenBounds = Rect.MinMaxRect(min.x, min.y, max.x, max.y);
        return true;
    }

    private static void DrawOutline(Rect rect, float thickness)
    {
        GUI.DrawTexture(new Rect(rect.x, rect.y, rect.width, thickness), Texture2D.whiteTexture);
        GUI.DrawTexture(new Rect(rect.x, rect.yMax - thickness, rect.width, thickness), Texture2D.whiteTexture);
        GUI.DrawTexture(new Rect(rect.x, rect.y, thickness, rect.height), Texture2D.whiteTexture);
        GUI.DrawTexture(new Rect(rect.xMax - thickness, rect.y, thickness, rect.height), Texture2D.whiteTexture);
    }

    private readonly record struct LabelCandidate(Vector3 ScreenPos, float Distance, string Text, Color? Accent);

    private readonly record struct PlacedLabel(Rect Rect, LabelCluster Cluster);

    private sealed class LabelCluster
    {
        public Rect Bottom { get; set; }
        public int Hidden { get; set; }
    }

    private static void RenderSelectedEntity(Multiplayer session, NitroxId id)
    {
        OwnershipOverlayState tracker = session.OwnershipOverlay;
        long now = Stopwatch.GetTimestamp();
        OwnershipOverlayState.Snapshot snapshot = tracker.GetSnapshot(id, now);

        GUILayout.Label($"Selected: {id}");
        GUILayout.Label($"Owner: {FormatOwner(snapshot.Latest, session, resolveLiveName: true)}");
        if (snapshot.PendingLock is { } pendingLock)
        {
            GUILayout.Label($"Pending: {pendingLock} lock request");
        }
        if (snapshot.Latest is not { } latest)
        {
            return;
        }

        GUILayout.Label($"Lock: {latest.Lock?.ToString() ?? "None reported"}");
        GUILayout.Label($"Changes position: {FormatMovement(latest.ChangesPosition)}");
        GUILayout.Label($"Last observation: {Age(now, latest.ObservedAt):0.0}s ago ({FormatSource(latest.Source)})");
        GUILayout.Space(8f);
        GUILayout.Label("Recent changes (oldest first)");
        foreach (OwnershipOverlayState.Observation change in tracker.GetHistory(id))
        {
            string source = change.StaleSince.HasValue ? "owner disconnected" : FormatSource(change.Source);
            string owner = FormatOwner(change, session, resolveLiveName: false);
            string lockType = change.Lock?.ToString() ?? "-";
            double age = Age(now, change.StaleSince ?? change.ObservedAt);
            GUILayout.Label($"{age:0.0}s ago | {owner} | {lockType} | Moves: {FormatMovement(change.ChangesPosition)} ({source})");
        }
    }

    private static string FormatOwner(OwnershipOverlayState.Observation? observation, Multiplayer session, bool resolveLiveName)
    {
        if (observation is not { } record)
        {
            return "Unknown";
        }
        if (record.Owner is not { } owner)
        {
            return "Unowned (observed)";
        }
        if (!owner.IsPlayer)
        {
            return "Server (marker)";
        }
        if (owner == session.OwnershipLocalSessionId)
        {
            return $"You (#{owner})";
        }

        string? name = record.OwnerName ?? (resolveLiveName && !record.StaleSince.HasValue ? session.FindOwnershipPlayerName(owner) : null);
        string text = name == null ? $"Session #{owner}" : $"{name} (#{owner})";
        return record.StaleSince.HasValue ? $"{text} (stale)" : text;
    }

    private static Color GetOwnerColor(SessionId? owner)
    {
        if (owner is not { } sessionId)
        {
            return Color.gray;
        }
        return !sessionId.IsPlayer ? serverMarkerColor : Color.HSVToRGB(((ushort)sessionId * 0.618034f) % 1f, 0.6f, 1f);
    }

    private bool MatchesLock(SimulationLockType? lockType) => lockFilter switch
    {
        0 => true,
        1 => lockType is null,
        _ => lockType == lockTypes[lockFilter - 2]
    };

    private static bool Matches(string text, string query) => query.Length == 0 || text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;

    private static string FormatMovement(bool? moves) => moves switch { true => "Yes", false => "No", null => "Unknown" };

    private static double Age(long now, long observedAt) => (now - observedAt) / (double)Stopwatch.Frequency;

    private static string FormatSource(OwnershipOverlayState.Source source) => source switch
    {
        OwnershipOverlayState.Source.InitialSync => "initial sync",
        OwnershipOverlayState.Source.Broadcast => "broadcast",
        OwnershipOverlayState.Source.Spawn => "spawn",
        OwnershipOverlayState.Source.Grant => "lock granted",
        OwnershipOverlayState.Source.Drop => "ownership dropped",
        _ => source.ToString()
    };

    private static void DrawLine(Vector2 pointA, Vector2 pointB, Color color, float width)
    {
        Matrix4x4 matrix = GUI.matrix;
        Color savedColor = GUI.color;
        GUI.color = color;

        float angle = Vector3.Angle(pointB - pointA, Vector2.right);

        if (pointA.y > pointB.y)
        {
            angle = -angle;
        }

        GUIUtility.ScaleAroundPivot(new Vector2((pointB - pointA).magnitude, width), new Vector2(pointA.x, pointA.y + 0.5f));

        GUIUtility.RotateAroundPivot(angle, pointA);

        GUI.DrawTexture(new Rect(pointA.x, pointA.y, 1, 1), Texture2D.whiteTexture);

        GUI.matrix = matrix;
        GUI.color = savedColor;
    }
}
#endif
