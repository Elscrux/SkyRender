using OpenTK.Mathematics;
using SkyRender.Viewport.Input;
using SkyRender.Viewport.Navmesh;
using SkyRender.Viewport.Scene;
using SkyRender.Viewport.Selection;
using SkyRender.Viewport.Session;

namespace SkyRender.Viewport.Host;

/// <summary>A record's stable identity across the host API: the defining plugin's file name
/// and its local form id — the same "000800:Plugin.esp" string a Mutagen FormKey prints, so
/// a host converts with <c>RecordKey.Parse(formKey.ToString())</c> and back with
/// <c>FormKey.Factory</c>. The library stays free of Mutagen; this is the neutral stand-in.
/// Nodes are addressed by their scene-graph ids internally; the facade's registry
/// (<see cref="ViewportEditorApi.RegisterReference"/>) is the one place that knows both.</summary>
public readonly record struct RecordKey(string Plugin, uint Id)
{
    public override string ToString() => $"{Id:X6}:{Plugin}";

    /// <summary>Parses "000800:Plugin.esp" (the form a Mutagen FormKey prints and
    /// <see cref="ToString"/> prints): hex form id, colon, plugin file name. Throws when
    /// the text is not that shape.</summary>
    public static RecordKey Parse(string text)
    {
        var trimmed = text.Trim();
        var separator = trimmed.LastIndexOf(':');
        if (separator <= 0 || separator == trimmed.Length - 1)
            throw new FormatException($"'{text}' is not a 000800:Plugin.esp record key.");
        var idText = trimmed[..separator].Trim();
        var hex = idText.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? idText[2..] : idText;
        var plugin = trimmed[(separator + 1)..];
        return new RecordKey(plugin, Convert.ToUInt32(hex, 16));
    }
}

/// <summary>The complete viewport-relevant state of one placed reference. The host extracts
/// it from its record (or writes it back into one); SkyRender never sees Mutagen types.
/// <see cref="ViewportEditorApi.UpdateReference"/> pushes a state in,
/// <see cref="ViewportEditorApi.ReferenceChanged"/> carries one out — both directions always
/// carry the complete state, so the plugin and the viewport can never drift.</summary>
public sealed record ReferenceState(
    string Label,
    System.Numerics.Vector3 Position,
    System.Numerics.Vector3 RotationRadians,
    float Scale,
    bool Enabled,
    System.Numerics.Vector3? Bounds);

/// <summary>Where a <see cref="ReferenceChangedEvent"/> came from: the viewport edited the
/// reference (a gizmo drag, a delete, an undo — write the state into the record), or the
/// host pushed an external update (the record changed outside; the event is the echo).</summary>
public enum ChangeSource
{
    ViewportEdit,
    ExternalUpdate,
}

public sealed record ReferenceChangedEvent(RecordKey Reference, ReferenceState State, ChangeSource Source);

public sealed record SelectionSnapshot(IReadOnlyList<RecordKey> References);

/// <summary>A serializable camera pose: the eye position, the look target and the vertical
/// field of view in degrees. <see cref="ViewportEditorApi.GetCamera"/> reads it,
/// <see cref="ViewportEditorApi.SetCamera"/> restores it, and the throttled
/// <see cref="ViewportEditorApi.CameraMoved"/> keeps an IDE-side view sync in step.</summary>
public sealed record CameraSnapshot(System.Numerics.Vector3 Eye, System.Numerics.Vector3 Target, float FieldOfViewDegrees);

public sealed record EditCommittedEvent(string Label, IReadOnlyList<RecordKey> References);

/// <summary>One landscape cell's complete editable state: the height grid (33×33,
/// x-fastest, world Z) and, per quadrant, the base texture and the alpha layers with their
/// 17×17 per-vertex opacities. <see cref="ViewportEditorApi.GetLandscape"/> reads it, the
/// <c>SetLandscape*</c> commands write its parts back.</summary>
public sealed record LandscapeCellState(
    int GridX,
    int GridY,
    IReadOnlyList<float> Heights,
    IReadOnlyList<LandscapeQuadrantState?> Quadrants)
{
    internal static LandscapeCellState Of(SkyRender.World.TerrainCell cell) => new(
        cell.GridX, cell.GridY,
        cell.Heights.ToArray(),
        cell.Quadrants.Select(q => q is null ? null : LandscapeQuadrantState.Of(q)).ToList());
}

/// <summary>One quadrant's paint: the base texture's game-relative path (null: the white
/// fallback) and the alpha layers in record order.</summary>
public sealed record LandscapeQuadrantState(string? BaseTexture, IReadOnlyList<LandscapeLayerState> Layers)
{
    internal static LandscapeQuadrantState Of(SkyRender.World.TerrainQuadrant quad) => new(
        quad.Base?.DiffusePath,
        quad.Layers.Select(l => new LandscapeLayerState(l.Texture.DiffusePath, l.Opacity.ToArray())).ToList());
}

/// <summary>One alpha layer: its texture's game-relative path and its 17×17 per-vertex
/// opacity (0..1), x-fastest within the quadrant.</summary>
public sealed record LandscapeLayerState(string DiffuseTexture, IReadOnlyList<float> Opacity);

/// <summary>A landscape cell's data changed — a viewport stroke (or an undo/redo of one),
/// or the echo of a <c>SetLandscape*</c> command. The host pulls the cell's full state
/// with <see cref="ViewportEditorApi.GetLandscape"/> and syncs its LAND record.</summary>
public sealed record LandscapeCellEvent(int GridX, int GridY);

/// <summary>The host's cell-streaming backend. The library's viewport knows nodes, not
/// cells — loading a cell's content (its references, terrain, water) is the host installer's
/// job (the cell walk in the demos is the reference implementation). The facade routes its
/// cell commands and <see cref="ViewportEditorApi.GoToReference"/>'s cell lookup through
/// this; a host without one gets a facade that manages the loaded scene only.</summary>
public interface ICellSceneSource
{
    /// <summary>Whether the cell's content is installed in the scene graph right now.</summary>
    bool IsLoaded(RecordKey cell);

    /// <summary>Installs the cell's content (async work inside is the implementation's
    /// business; the facade watches for the nodes appearing).</summary>
    void LoadCell(RecordKey cell);

    /// <summary>Removes the cell's content. The nodes' Removed events clean the facade's
    /// registry.</summary>
    void UnloadCell(RecordKey cell);

    /// <summary>Which cell holds this reference, or null when unknown.</summary>
    RecordKey? CellOf(RecordKey reference);

    /// <summary>The cells currently installed.</summary>
    IEnumerable<RecordKey> LoadedCells { get; }
}

/// <summary>The host-facing editor API over a <see cref="ViewportSession"/>: the commands an
/// IDE calls, the queries it asks, and the events it consumes — everything on one type, so
/// IntelliSense finds it all. Built by the session (<c>session.Host</c>); configure the
/// event dispatch thread and the cell backend through the builder's
/// <c>WithHostDispatcher</c> / <c>WithCellSource</c>.
///
/// <para>Identity: hosts address references by <see cref="RecordKey"/>; the viewport addresses
/// them by node id. Register the mapping as the installer mints nodes
/// (<see cref="RegisterReference"/>), and every command, query and event speaks keys.</para>
///
/// <para>State sync: <see cref="UpdateReference"/> is the only write path for a reference's
/// state — push the full <see cref="ReferenceState"/> and the node updates everything it
/// draws from it; viewport changes come back as <see cref="ReferenceChanged"/> events
/// carrying the complete new state. The session's undo/redo works on scene state; the host's
/// record-level undo re-pushes through <see cref="UpdateReference"/>.</para>
///
/// <para>Threading: commands are queued to the GL thread (applied at the start of the next
/// frame); events are raised through the host dispatcher (inline when none was set);
/// queries read the last applied state. The registry methods are GL-thread calls (the
/// installer makes them while it builds the cell's nodes).</para></summary>
public sealed class ViewportEditorApi
{
    private readonly ViewportSession _session;
    private readonly Action<Action>? _dispatcher;
    private readonly ICellSceneSource? _cellSource;
    private readonly object _gate = new();
    private readonly Dictionary<RecordKey, ulong> _nodesByKey = [];
    private readonly Dictionary<ulong, RecordKey> _keysByNode = [];
    private readonly HashSet<RecordKey> _hidden = [];
    private readonly Dictionary<RecordKey, bool> _enabled = [];
    private readonly HashSet<RecordKey> _pendingGoto = [];
    private bool _applyingExternal;
    private CameraSnapshot? _lastCameraFired;
    private float _cameraFireCooldown;

    internal ViewportEditorApi(ViewportSession session, Action<Action>? dispatcher, ICellSceneSource? cellSource)
    {
        _session = session;
        _dispatcher = dispatcher;
        _cellSource = cellSource;

        session.SelectionChanged += OnSelectionChanged;
        session.NodeChanged += OnNodeChanged;
        session.TeleportMarkerActivated += OnTeleportActivated;
        session.EditCommitted += OnEditCommitted;
        session.Updated += OnUpdated;
        session.LandscapeChanged += OnLandscapeChanged;
        session.NavmeshEditor.Changed += OnNavmeshChanged;
    }

    // ---- registry (GL thread, from the installer) ----

    /// <summary>Maps a reference's key to the node the installer minted for it. Call while
    /// installing the cell's content (the GL thread), before the node's first event can
    /// matter. Re-registering a key moves it; registering a node twice throws. A pending
    /// go-to for this key (the cell was still loading when
    /// <see cref="GoToReference"/> ran) selects and frames it here.</summary>
    public void RegisterReference(RecordKey reference, ulong nodeId)
    {
        lock (_gate)
        {
            if (_keysByNode.TryGetValue(nodeId, out var existing) && existing != reference)
                throw new ArgumentException($"Scene node {nodeId} is already registered as {existing}.");
            _nodesByKey.Remove(reference, out _);
            _nodesByKey[reference] = nodeId;
            _keysByNode[nodeId] = reference;
        }
        bool gotoPending;
        lock (_gate) gotoPending = _pendingGoto.Remove(reference);
        if (gotoPending) SelectAndFrame(reference);
    }

    /// <summary>Drops a key→node mapping (the reference left the scene for good).</summary>
    public void UnregisterReference(RecordKey reference)
    {
        lock (_gate)
        {
            if (_nodesByKey.Remove(reference, out var nodeId)) _keysByNode.Remove(nodeId);
            _hidden.Remove(reference);
            _enabled.Remove(reference);
        }
    }

    /// <summary>The key a node was registered under, or null.</summary>
    public RecordKey? ReferenceOf(ulong nodeId)
    {
        lock (_gate) { return _keysByNode.TryGetValue(nodeId, out var key) ? key : null; }
    }

    /// <summary>The node a key was registered under, or null (the reference is not in the
    /// scene — its cell is not loaded, or it was deleted).</summary>
    public ulong? NodeOf(RecordKey reference)
    {
        lock (_gate) { return _nodesByKey.TryGetValue(reference, out var id) ? id : null; }
    }

    // ---- scene lifecycle ----

    /// <summary>Installs a cell's content through the cell source. Without a source this
    /// throws — the facade manages the loaded scene only.</summary>
    public void LoadCell(RecordKey cell)
    {
        if (_cellSource is null) throw new InvalidOperationException("No cell source: the facade manages the loaded scene only.");
        _cellSource.LoadCell(cell);
    }

    public void UnloadCell(RecordKey cell)
    {
        if (_cellSource is null) throw new InvalidOperationException("No cell source: the facade manages the loaded scene only.");
        _cellSource.UnloadCell(cell);
    }

    public bool IsLoaded(RecordKey cell) => _cellSource?.IsLoaded(cell) ?? false;

    public IReadOnlyList<RecordKey> LoadedCells =>
        _cellSource?.LoadedCells.ToList() ?? (IReadOnlyList<RecordKey>)[];

    // ---- navigation & selection ----

    /// <summary>Navigates to a reference: loads its cell when the cell source says it is not
    /// loaded, then frames the camera on it and selects it once its node appears.</summary>
    public void GoToReference(RecordKey reference)
    {
        var cell = _cellSource?.CellOf(reference);
        if (cell is { } c && !_cellSource!.IsLoaded(c))
        {
            lock (_gate) _pendingGoto.Add(reference);
            _cellSource.LoadCell(c);
            return;
        }
        SelectAndFrame(reference);
    }

    /// <summary>Replaces the selection with these references (unknown keys are skipped).</summary>
    public void Select(IReadOnlyList<RecordKey> references) =>
        PostSelection(selection => selection.Replace(Ids(references)));

    public void AddToSelection(IReadOnlyList<RecordKey> references)
    {
        foreach (var reference in references)
            PostSelection(selection => { if (NodeOf(reference) is { } id) selection.Add(id); });
    }

    public void RemoveFromSelection(IReadOnlyList<RecordKey> references)
    {
        foreach (var reference in references)
            PostSelection(selection => { if (NodeOf(reference) is { } id) selection.Remove(id); });
    }

    public void ClearSelection() => PostSelection(selection => selection.Clear());

    /// <summary>The selected references (nodes without a registered key are skipped).</summary>
    public IReadOnlyList<RecordKey> GetSelection()
    {
        var selection = _session.Selection;
        if (selection is null) return [];
        var keys = new List<RecordKey>();
        foreach (var id in selection.Nodes)
            if (ReferenceOf(id) is { } key) keys.Add(key);
        return keys;
    }

    /// <summary>What the pointer would hit right now (a CPU pick over the last frame's
    /// scene), or false when nothing is under it.</summary>
    public bool TryPickAt(float x, float y, out RecordKey reference)
    {
        reference = default;
        if (_session.Scene is not { } scene) return false;
        var ray = ViewportPicker.RayFromScreen(_session.Camera, x, y, _session.ViewportWidth, _session.ViewportHeight);
        var pixelScale = ViewportPicker.PixelScale(_session.Camera.FieldOfView, _session.ViewportHeight);
        if (ViewportPicker.Pick(scene, ray, pixelWorldAtUnitDepth: pixelScale) is not { } pick) return false;
        if (ReferenceOf(pick.Node.Id) is not { } key) return false;
        reference = key;
        return true;
    }

    public void SetCameraMode(NavigationMode mode) => _session.Post(_ => _session.NavigationMode = mode);

    /// <summary>Fits the camera to the selected references' bounds (the editor "F").</summary>
    public void FrameSelection()
    {
        var ids = _session.Selection?.Nodes.ToList() ?? [];
        _session.Post(_ => FrameNodes(ids));
    }

    public CameraSnapshot GetCamera() => new(
        _session.Camera.GetEyePosition().ToSystem(),
        _session.Camera.Target.ToSystem(),
        _session.Camera.FieldOfView);

    /// <summary>Restores a camera pose: the eye/target pair is decomposed back into the
    /// orbit camera's target, distance, azimuth and elevation (degrees — the camera's
    /// angles are degree-valued); the field of view applies as is.</summary>
    public void SetCamera(CameraSnapshot pose)
    {
        var eye = pose.Eye.ToOpenTK();
        var target = pose.Target.ToOpenTK();
        var direction = eye - target;
        float distance = direction.Length;
        float elevation = distance > 1e-5f ? MathF.Asin(Math.Clamp(direction.Y / distance, -1f, 1f)) : 0f;
        float azimuth = MathF.Atan2(direction.X, direction.Z);
        const float toDegrees = 180f / MathF.PI;
        _session.Post(_ =>
        {
            _session.Camera.Target = target;
            _session.Camera.Elevation = elevation * toDegrees;
            _session.Camera.Azimuth = azimuth * toDegrees;
            _session.Camera.Distance = Math.Clamp(distance, _session.Camera.MinDistance, _session.Camera.MaxDistance);
            _session.Camera.FieldOfView = pose.FieldOfViewDegrees;
        });
    }

    // ---- editing: full record state in, full record state out ----

    /// <summary>The only write path for a reference's state: the host re-reads its record
    /// (after a recompile, another tool's edit, its own undo) and pushes the complete
    /// <see cref="ReferenceState"/>; the node updates everything it draws from it —
    /// placement, label, bounds, enable state — and the echo comes back as
    /// <see cref="ReferenceChanged"/> with <see cref="ChangeSource.ExternalUpdate"/>. Unknown
    /// keys (the cell is not loaded) are ignored.</summary>
    public void UpdateReference(RecordKey reference, ReferenceState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _session.Post(_ =>
        {
            if (NodeOf(reference) is not { } nodeId || _session.Scene?.Find(nodeId) is not { } node) return;
            _applyingExternal = true;
            try
            {
                if (node.Placement is { } placement &&
                    (placement.Position != state.Position || placement.RotationRadians != state.RotationRadians
                     || placement.Scale != state.Scale))
                    node.SetPlacement(new NodePlacement(state.Position, state.RotationRadians, state.Scale));
                if (!string.Equals(node.Label, state.Label, StringComparison.Ordinal))
                    _session.Scene!.SetNodeLabel(node.Id, state.Label);
                if (node.Bounds != state.Bounds && state.Bounds is { } bounds)
                    node.SetBounds(bounds);
                lock (_gate) _enabled[reference] = state.Enabled;
                ApplyVisibility(node, reference);
            }
            finally { _applyingExternal = false; }
            FireReferenceChanged(reference, StateOf(node), ChangeSource.ExternalUpdate);
        });
    }

    /// <summary>Removes a reference's node (undoable in the viewport; the host syncs the
    /// record deletion from <see cref="ReferenceRemoved"/>). Unknown keys are ignored.</summary>
    public void Delete(RecordKey reference)
    {
        _session.Post(_ =>
        {
            if (NodeOf(reference) is not { } nodeId || _session.Scene?.Find(nodeId) is not { } node) return;
            _session.PushEdit(new Editing.DeleteEdit([node]));
            _session.Scene!.RemoveNode(nodeId);
            _session.Selection?.Remove(nodeId);
        });
    }

    /// <summary>Hides a reference in the viewport only — a temporary view convenience, never
    /// synced to the plugin (that is what <see cref="ReferenceState.Enabled"/> is for).
    /// Undoable.</summary>
    public void Hide(RecordKey reference) => SetHidden(reference, hidden: true);

    /// <summary>Brings a hidden reference back.</summary>
    public void Unhide(RecordKey reference) => SetHidden(reference, hidden: false);

    private void SetHidden(RecordKey reference, bool hidden)
    {
        _session.Post(_ =>
        {
            if (NodeOf(reference) is not { } nodeId || _session.Scene?.Find(nodeId) is not { } node) return;
            lock (_gate)
            {
                if (hidden ? !_hidden.Add(reference) : !_hidden.Remove(reference)) return;
            }
            _session.PushEdit(new Editing.VisibilityEdit([(node, !hidden)]));
            ApplyVisibility(node, reference);
        });
    }

    public void Undo() => _session.Post(_ => _session.Undo());
    public void Redo() => _session.Post(_ => _session.Redo());

    // ---- view ----

    public void ApplyViewOptions(ViewOptions options) => _session.Post(_ => _session.ApplyView(options));

    // ---- animation ----

    /// <summary>The NIF animation clips the reference's model carries — the names a host can
    /// pass to <see cref="PlayAnimation"/>. Empty for a reference without animation or an
    /// unknown key.</summary>
    public IReadOnlyList<string> GetAnimations(RecordKey reference)
    {
        if (NodeOf(reference) is not { } nodeId || _session.Scene?.Find(nodeId) is not { } node) return [];
        return node.Animations.Select(c => c.Name).ToList();
    }

    /// <summary>The clip currently playing on the reference, or null (none, or stopped).</summary>
    public string? GetCurrentAnimation(RecordKey reference)
    {
        if (NodeOf(reference) is not { } nodeId || _session.Scene?.Find(nodeId) is not { } node) return null;
        return node.CurrentAnimation;
    }

    /// <summary>Plays the named clip on the reference: the shapes its animated nodes carry
    /// move with their own chain's delta, the rest of the model stays put. False when the
    /// reference is unknown, carries no clip of that name, or the clip animates none of its
    /// chains. <paramref name="clipName"/> null stops the current animation and returns
    /// true. The play itself is posted to the GL thread; the bool is the synchronous
    /// validation.</summary>
    public bool PlayAnimation(RecordKey reference, string? clipName)
    {
        if (NodeOf(reference) is not { } nodeId || _session.Scene?.Find(nodeId) is not { } node) return false;
        if (clipName is not null && !node.CanPlay(clipName)) return false;
        _session.Post(_ => _session.Scene?.Find(nodeId)?.PlayAnimation(clipName));
        return true;
    }

    // ---- landscape ----

    /// <summary>The loaded landscape cell at the grid coordinates, or null when it is not
    /// loaded. The heights and paint are the cell's live arrays — what the landscape tool
    /// edits and what a host writes a LAND record from.</summary>
    public LandscapeCellState? GetLandscape(int gridX, int gridY)
    {
        var entry = _session.Landscape.At(gridX, gridY);
        return entry is null ? null : LandscapeCellState.Of(entry.Cell);
    }

    /// <summary>Replaces a loaded cell's height grid (33×33, x-fastest, world Z). The
    /// quadrant meshes re-upload in place; the change raises <see cref="LandscapeChanged"/>.
    /// Not undoable in the viewport (an external update, like
    /// <see cref="UpdateReference"/>); queued to the GL thread.</summary>
    public void SetLandscapeHeights(int gridX, int gridY, IReadOnlyList<float> heights)
    {
        if (heights.Count != SkyRender.World.TerrainCell.Side * SkyRender.World.TerrainCell.Side)
            throw new ArgumentException(
                $"a cell's height grid is {SkyRender.World.TerrainCell.Side}×{SkyRender.World.TerrainCell.Side} values, got {heights.Count}",
                nameof(heights));
        _session.Post(_ =>
        {
            if (_session.Landscape.At(gridX, gridY) is not { } entry) return;
            for (int i = 0; i < heights.Count; i++) entry.Cell.Heights[i] = heights[i];
            for (int q = 0; q < 4; q++) SkyRender.World.GlWorldFactory.UpdateTerrainQuadrant(entry.Gpu, q);
            _session.RaiseLandscapeChanged(entry.Cell);
        });
    }

    /// <summary>Replaces one quadrant's alpha layers (the base texture stays). The change
    /// raises <see cref="LandscapeChanged"/> — the host's handler re-resolves the quadrant
    /// meshes' layers and materials (new textures need loading), which is also what makes
    /// the new paint visible. Queued to the GL thread.</summary>
    public void SetLandscapePaint(int gridX, int gridY, int quadrant, IReadOnlyList<LandscapeLayerState> layers)
    {
        if (quadrant is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(quadrant));
        _session.Post(_ =>
        {
            if (_session.Landscape.At(gridX, gridY) is not { } entry) return;
            var quad = entry.Cell.Quadrants[quadrant];
            entry.Cell.Quadrants[quadrant] = new SkyRender.World.TerrainQuadrant
            {
                Base = quad?.Base,
                Layers = layers.Select(l => new SkyRender.World.TerrainLayer(
                    new SkyRender.World.TerrainTexture(l.DiffuseTexture), l.Opacity.ToArray())).ToList(),
            };
            _session.RaiseLandscapeChanged(entry.Cell);
        });
    }

    // ---- navmesh ----

    /// <summary>The loaded navmesh's complete editable state (vertices in Skyrim Z-up world
    /// units, triangles with links/flags), or null when it is not loaded. The snapshot is what
    /// the host writes back into its NAVM record.</summary>
    public NavmeshState? GetNavmesh(RecordKey navmesh)
    {
        var doc = _session.Navmesh.Find(navmesh);
        return doc?.Snapshot();
    }

    /// <summary>Every loaded navmesh's editable state.</summary>
    public IReadOnlyList<NavmeshState> GetNavmeshes() =>
        _session.Navmesh.Documents.Select(d => d.Snapshot()).ToList();

    /// <summary>The editable states of the navmeshes belonging to a cell.</summary>
    public IReadOnlyList<NavmeshState> GetNavmeshes(RecordKey cell) =>
        _session.Navmesh.ForCell(cell).Select(d => d.Snapshot()).ToList();

    /// <summary>Pushes an external navmesh update (the host changed a NAVM record outside the
    /// viewport). Replaces the loaded document's geometry, clamps the editor selection,
    /// raises <see cref="NavmeshChanged"/> as an echo (<see cref="ChangeSource.ExternalUpdate"/>)
    /// and is not undoable in the viewport. Queued to the GL thread.</summary>
    public void UpdateNavmesh(NavmeshState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _session.Post(_ => _session.NavmeshEditor.ApplyExternalState(state));
    }

    // ---- input ----

    /// <summary>Replaces an action's bindings with one binding (the host's rebind UI).
    /// Applied on the next frame like every command; <see cref="GetBindings"/> reads the
    /// last applied state.</summary>
    public void Rebind(ViewportAction action, ViewportBinding binding) =>
        _session.Post(_ =>
        {
            _session.Input.Clear(action);
            if (binding.IsKey) _session.Input.Bind(action, binding.Key, binding.Modifiers);
            else if (binding.IsButton) _session.Input.Bind(action, binding.Button, binding.Modifiers);
        });

    /// <summary>Removes every binding of an action (the host leaves it unbound).</summary>
    public void Unbind(ViewportAction action) => _session.Post(_ => _session.Input.Clear(action));

    /// <summary>A snapshot of every bound action's bindings, for the host's keybind UI.
    /// Reads the last applied state (a just-queued <see cref="Rebind"/> lands on the next
    /// frame).</summary>
    public IReadOnlyDictionary<ViewportAction, IReadOnlyList<ViewportBinding>> GetBindings()
    {
        var snapshot = new Dictionary<ViewportAction, IReadOnlyList<ViewportBinding>>();
        foreach (ViewportAction action in Enum.GetValues<ViewportAction>())
        {
            if (action == ViewportAction.None) continue;
            var bindings = _session.Input.Bindings(action);
            if (bindings.Count > 0) snapshot[action] = bindings;
        }
        return snapshot;
    }

    /// <summary>Writes the current bindings as text (the <see cref="InputMap.SaveBindings"/>
    /// format) — the host persists its users' rebinds with this.</summary>
    public void SaveBindings(Stream target) => _session.Post(_ => _session.Input.SaveBindings(target));

    /// <summary>Replaces the bindings with the ones read from <paramref name="source"/>
    /// (the <see cref="InputMap.LoadBindings"/> format; unknown entries are skipped).</summary>
    public void LoadBindings(Stream source) => _session.Post(_ => _session.Input.LoadBindings(source));

    // ---- events (viewport -> host, marshalled to the host thread) ----

    /// <summary>The selection changed (a click, a rubber band, a facade command).</summary>
    public event Action<SelectionSnapshot>? SelectionChanged;
    /// <summary>A reference's complete state changed — from a viewport edit (write it into
    /// the record) or an external update (the echo of <see cref="UpdateReference"/>).</summary>
    public event Action<ReferenceChangedEvent>? ReferenceChanged;
    /// <summary>A reference's node left the scene (deleted, or its cell unloaded) — the host
    /// syncs the record deletion.</summary>
    public event Action<RecordKey>? ReferenceRemoved;
    /// <summary>An incoming-teleport marker was clicked: the door the marker leads from.
    /// The host navigates (load the door's cell, select the door).</summary>
    public event Action<RecordKey>? TeleportActivated;
    /// <summary>The camera moved, throttled to about 10 Hz, for an IDE-side view sync.</summary>
    public event Action<CameraSnapshot>? CameraMoved;
    /// <summary>An editing action was committed (a drag ended, a delete landed, an undo
    /// ran) — the label and the affected references, for dirty tracking.</summary>
    public event Action<EditCommittedEvent>? EditCommitted;
    /// <summary>A landscape cell's heights or paint changed (a viewport stroke, an
    /// undo/redo of one, or the echo of a <c>SetLandscape*</c> command). Pull the cell's
    /// full state with <see cref="GetLandscape"/> and sync the LAND record.</summary>
    public event Action<LandscapeCellEvent>? LandscapeChanged;
    /// <summary>A navmesh's editable geometry changed — a viewport edit (move/delete/split/
    /// create/duplicate/extrude/weld or a flag toggle), an undo/redo of one, or the echo of
    /// <see cref="UpdateNavmesh"/>. Carries the complete new state; write it into the NAVM
    /// record.</summary>
    public event Action<NavmeshChangedEvent>? NavmeshChanged;
    /// <summary>A queued command threw; the render loop survived.</summary>
    public event Action<Exception>? CommandError;

    // ---- internals ----

    internal void RaiseCommandError(Exception exception) => CommandError?.Invoke(exception);

    private void PostSelection(Action<SelectionSet> action)
    {
        _session.Post(_ =>
        {
            if (_session.Selection is { } selection) action(selection);
        });
    }

    private IEnumerable<ulong> Ids(IReadOnlyList<RecordKey> references)
    {
        var ids = new List<ulong>(references.Count);
        foreach (var reference in references)
            if (NodeOf(reference) is { } id) ids.Add(id);
        return ids;
    }

    private void SelectAndFrame(RecordKey reference)
    {
        _session.Post(_ =>
        {
            if (NodeOf(reference) is not { } nodeId || _session.Scene?.Find(nodeId) is not { } node) return;
            _session.Selection?.Replace([nodeId]);
            FrameNodes([nodeId]);
        });
    }

    /// <summary>Fits the camera to the nodes' union bounding sphere (their shapes' local
    /// spheres through the node transforms), keeping the current azimuth and elevation.</summary>
    private void FrameNodes(IReadOnlyList<ulong> nodeIds)
    {
        if (_session.Scene is not { } scene) return;
        Vector3 sum = default;
        int count = 0;
        foreach (var id in nodeIds)
        {
            if (scene.Find(id) is not { } node) continue;
            foreach (var shape in node.Shapes)
            {
                var (localCenter, _) = shape.Mesh.LocalBoundingSphere;
                var transform = shape.Mesh.ModelTransform ?? node.Transform;
                sum += Vector3.TransformPosition(localCenter.ToOpenTK(), transform);
                count++;
            }
        }
        if (count == 0) return;
        var sphereCenter = sum / count;
        float radius = 1f;
        foreach (var id in nodeIds)
        {
            if (scene.Find(id) is not { } node) continue;
            foreach (var shape in node.Shapes)
            {
                var (localCenter, localRadius) = shape.Mesh.LocalBoundingSphere;
                var transform = shape.Mesh.ModelTransform ?? node.Transform;
                var center = Vector3.TransformPosition(localCenter.ToOpenTK(), transform);
                float scale = MathF.Max(MathF.Max(transform.Row0.Xyz.Length, transform.Row1.Xyz.Length),
                    transform.Row2.Xyz.Length);
                radius = MathF.Max(radius, (center - sphereCenter).Length + localRadius * scale);
            }
        }
        var camera = _session.Camera;
        camera.Target = sphereCenter;
        float fit = radius / MathF.Max(MathF.Tan(MathHelper.DegreesToRadians(camera.FieldOfView) * 0.5f), 1e-3f);
        camera.Distance = Math.Clamp(fit * 1.2f + radius * 0.2f, camera.MinDistance, camera.MaxDistance);
    }

    /// <summary>The reference's current state as the viewport holds it (the node's label,
    /// placement and bounds, the enabled flag). Null for an unknown key. What an inspector
    /// reads before the first <see cref="ReferenceChanged"/> event arrives.</summary>
    public ReferenceState? GetReferenceState(RecordKey reference)
    {
        if (NodeOf(reference) is not { } nodeId || _session.Scene?.Find(nodeId) is not { } node) return null;
        return StateOf(node);
    }

    private ReferenceState StateOf(SceneNode node)
    {
        var placement = node.Placement ?? new NodePlacement(default, default, 1f);
        var reference = ReferenceOf(node.Id);
        bool enabled;
        lock (_gate) { enabled = reference is not { } key || !_enabled.TryGetValue(key, out var e) || e; }
        return new ReferenceState(node.Label, placement.Position, placement.RotationRadians, placement.Scale,
            enabled, node.Bounds);
    }

    private void ApplyVisibility(SceneNode node, RecordKey reference)
    {
        bool visible;
        lock (_gate)
        {
            visible = (!_enabled.TryGetValue(reference, out var enabled) || enabled)
                      && !_hidden.Contains(reference);
        }
        node.Visible = visible;
    }

    private void FireReferenceChanged(RecordKey reference, ReferenceState state, ChangeSource source) =>
        Dispatch(() => ReferenceChanged?.Invoke(new ReferenceChangedEvent(reference, state, source)));

    private void Dispatch(Action raise)
    {
        if (_dispatcher is { } dispatcher) dispatcher(raise);
        else raise();
    }

    private void OnSelectionChanged(SelectionChangedEventArgs args)
    {
        var keys = GetSelection();
        Dispatch(() => SelectionChanged?.Invoke(new SelectionSnapshot(keys)));
    }

    private void OnNodeChanged(NodeChangedEventArgs args)
    {
        var node = args.Node;
        var reference = ReferenceOf(node.Id);
        switch (args.Kind)
        {
            case NodeChangeKind.Removed:
                // The registry entry survives the removal, so an undo (the node comes back)
                // re-links the key without a re-register; UnregisterReference drops it for
                // good. The host still hears the removal.
                if (reference is { } removedKey)
                    Dispatch(() => ReferenceRemoved?.Invoke(removedKey));
                return;
            case NodeChangeKind.Added:
                if (reference is { } addedKey)
                {
                    bool gotoPending;
                    lock (_gate) gotoPending = _pendingGoto.Remove(addedKey);
                    if (gotoPending) SelectAndFrame(addedKey);
                }
                return;
            case NodeChangeKind.VisibilityChanged:
                // A hide the facade did not make (the session's H key): fold it into the
                // hidden bookkeeping, so a later UpdateReference does not undo the user's hide.
                if (!_applyingExternal && reference is { } visibilityKey)
                {
                    lock (_gate)
                    {
                        if (!node.Visible) _hidden.Add(visibilityKey);
                        else _hidden.Remove(visibilityKey);
                    }
                }
                break;
        }
        if (_applyingExternal || reference is not { } editKey) return;
        // Live edit sync: the host writes the state into its record as the drag moves.
        FireReferenceChanged(editKey, StateOf(node), ChangeSource.ViewportEdit);
    }

    private void OnTeleportActivated(TeleportLink link)
    {
        if (RecordKeyParseExtensions.TryParse(link.DoorKey, out var key))
            Dispatch(() => TeleportActivated?.Invoke(key));
    }

    private void OnLandscapeChanged(SkyRender.World.TerrainCell cell) =>
        Dispatch(() => LandscapeChanged?.Invoke(new LandscapeCellEvent(cell.GridX, cell.GridY)));

    private void OnNavmeshChanged(NavmeshChangedEvent e) =>
        Dispatch(() => NavmeshChanged?.Invoke(e));

    private void OnEditCommitted(string label, IReadOnlyList<ulong> nodeIds)
    {
        var keys = new List<RecordKey>(nodeIds.Count);
        foreach (var id in nodeIds)
            if (ReferenceOf(id) is { } key) keys.Add(key);
        Dispatch(() => EditCommitted?.Invoke(new EditCommittedEvent(label, keys)));
    }

    private void OnUpdated(float dt)
    {
        // Throttled camera sync: fire when the pose changed and the cooldown has elapsed.
        _cameraFireCooldown -= dt;
        var snapshot = GetCamera();
        var last = _lastCameraFired;
        bool moved = last is null
            || snapshot.Eye != last.Eye || snapshot.Target != last.Target
            || snapshot.FieldOfViewDegrees != last.FieldOfViewDegrees;
        if (!moved || _cameraFireCooldown > 0f) return;
        _lastCameraFired = snapshot;
        _cameraFireCooldown = 0.1f;
        Dispatch(() => CameraMoved?.Invoke(snapshot));
    }
}

internal static class HostVectorExtensions
{
    public static System.Numerics.Vector3 ToSystem(this Vector3 v) => new(v.X, v.Y, v.Z);
    public static Vector3 ToOpenTK(this System.Numerics.Vector3 v) => new(v.X, v.Y, v.Z);
}

internal static class RecordKeyParseExtensions
{
    public static bool TryParse(string text, out RecordKey key)
    {
        try { key = RecordKey.Parse(text); return true; }
        catch (Exception) { key = default; return false; }
    }
}
