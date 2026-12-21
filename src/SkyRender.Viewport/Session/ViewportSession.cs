using System.Collections.Concurrent;
using System.Diagnostics;
using OpenTK.Mathematics;
using SkyRender.Viewport.Debug;
using SkyRender.Viewport.Editing;
using SkyRender.Viewport.Input;
using SkyRender.Viewport.Landscape;
using SkyRender.Viewport.Navmesh;
using SkyRender.Viewport.Scene;
using SkyRender.Viewport.Selection;
namespace SkyRender.Viewport.Session;

/// <summary>
/// The host-facing viewport session: a facade over an unchanged <see cref="GlRenderer"/> that
/// adds what an interactive host needs — a scene graph, internal navigation (orbit or
/// first-person), an
/// input map, grouped view options and debug draw — with a formal communication model:
///
/// <para><b>Down</b> (host → renderer): thread-safe commands via <see cref="Post"/>, drained
/// at the start of the next frame. <b>Up</b> (renderer → host): events, marshaled to the UI
/// thread by the host. The session implements <see cref="IViewportInputSink"/>: a host control
/// forwards its raw input in (the control never decides what input means), the input map turns
/// it into actions, the camera controller consumes them.</para>
///
/// <para>The session is long-lived and mutable: features are configured at build time through
/// the builder and re-configured later through validated swaps (<see cref="ApplyInput"/>,
/// <see cref="ApplyView"/>, <see cref="ApplySelection"/>) that re-run the same dependency
/// checks. A host that drives the renderer directly keeps doing so — the session is opt-in and
/// never changes the renderer's behavior by itself.</para>
/// </summary>
public sealed class ViewportSession : IViewportInputSink, IDisposable
{
    private readonly GlRenderer _renderer;
    private readonly bool _ownsRenderer;
    private readonly ConcurrentQueue<Action<ViewportFrame>> _commands = new();
    private readonly ViewportInputState _input = new();
    private readonly HashSet<ViewportAction> _triggers = [];
    private ViewOptions? _appliedOptions;
    private readonly NavmeshOverlay _navmeshOverlay;
    private bool _disposed;

    internal ViewportSession(GlRenderer renderer, bool ownsRenderer, bool sceneGraph,
        InputOptions input, ViewOptions view, bool debugDraw, DebugDrawOptions debugOptions,
        bool selection, SelectionOptions selectionOptions,
        Action<Action>? hostDispatcher = null, Host.ICellSceneSource? cellSource = null,
        IAssetProvider? assetProvider = null)
    {
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _ownsRenderer = ownsRenderer;
        Options = view ?? throw new ArgumentNullException(nameof(view));
        _selectionOptions = selectionOptions ?? throw new ArgumentNullException(nameof(selectionOptions));
        Assets = assetProvider;
        NavmeshEditor = new NavmeshEditor(this);
        _navmeshOverlay = new NavmeshOverlay(this);
        renderer.Overlays.Add(_navmeshOverlay);

        if (sceneGraph)
        {
            Scene = new SceneGraph(renderer);
            Scene.NodeChanged += args => NodeChanged?.Invoke(args);
        }
        if (selection)
        {
            if (Scene is null) throw new ArgumentException("Selection needs the scene graph.");
            Selection = new SelectionSet(Scene, selectionOptions);
            Selection.Changed += args => SelectionChanged?.Invoke(args);
            // Reads the options live, so SelectableKinds changes apply without a rebuild.
            _pickFilter = selectionOptions.IsSelectable;
        }
        if (debugDraw)
        {
            Debug = new DebugDraw { MaxShapes = debugOptions.MaxShapes, LineWidth = debugOptions.LineWidth };
            renderer.Overlays.Add(Debug);
        }
        Input = input.Create();
        Host = new Host.ViewportEditorApi(this, hostDispatcher, cellSource);
    }

    /// <summary>Builds a session around a renderer the host created, initialized and keeps
    /// disposing itself (today's lifetime model).</summary>
    public static ViewportSessionBuilder Wrap(GlRenderer renderer) => new(renderer, ownsRenderer: false);

    /// <summary>Builds a session that takes the renderer's lifetime: disposing the session
    /// disposes the renderer.</summary>
    public static ViewportSessionBuilder Own(GlRenderer renderer) => new(renderer, ownsRenderer: true);

    public GlRenderer Renderer => _renderer;
    /// <summary>The scene graph, or null when the feature is off.</summary>
    public SceneGraph? Scene { get; }
    /// <summary>The registry of loaded landscape cells: the installer fills it, the
    /// landscape tool and the host API address terrain through it.</summary>
    public Landscape.LandscapeRegistry Landscape { get; } = new();

    /// <summary>The registry of loaded navmeshes: the host's installer fills it (one entry per
    /// loaded NAVM record), the navmesh editor, overlay and host API read and edit them here.</summary>
    public NavmeshRegistry Navmesh { get; } = new();

    /// <summary>The navmesh editing mode: element selection, grid-snap-aware vertex dragging,
    /// topology operations and undo integration. Active only while
    /// <see cref="NavmeshEditor.EditMode"/> is on.</summary>
    public NavmeshEditor NavmeshEditor { get; }

    /// <summary>The landscape tool's settings and cursor state. A host UI writes the
    /// settings (kind, radius, strength, paint texture); the session fills the cursor and
    /// runs the strokes while a tool is engaged. With <see cref="Landscape.LandscapeToolKind.None"/>
    /// the left button is navigation and selection again.</summary>
    public Landscape.LandscapeToolState LandscapeTool { get; } = new();

    /// <summary>Raised on the GL thread after a stroke (or an undo/redo of one) changed a
    /// cell's heights: the host syncs the LAND record from the cell's live arrays.</summary>
    public event Action<SkyRender.World.TerrainCell>? LandscapeChanged;

    /// <summary>Raises <see cref="LandscapeChanged"/> for edits made outside the session's
    /// own stroke flow (an undo/redo replaying a <see cref="LandscapeEdit"/>).</summary>
    internal void RaiseLandscapeChanged(SkyRender.World.TerrainCell cell) => LandscapeChanged?.Invoke(cell);
    /// <summary>The renderer-facing camera state. In orbit mode the target is the pivot — set
    /// it to a selected object's position to orbit around the selection.</summary>
    public OrbitCamera Camera => _navigation.Camera;
    /// <summary>How the user moves through the view.</summary>
    public NavigationMode NavigationMode { get => _navigation.Mode; set => _navigation.SetMode(value); }
    /// <summary>True while the straight-down top view (Ctrl+T) is active.</summary>
    public bool TopViewActive => _navigation.TopViewActive;
    /// <summary>Fly speed in world units per second (Shift multiplies it while held; the wheel
    /// scales it in first person).</summary>
    public float FlySpeed { get => _navigation.FlySpeed; set => _navigation.FlySpeed = value; }
    public InputMap Input { get; private set; }

    /// <summary>The session's asset source (the builder's <c>WithAssetProvider</c>), or null:
    /// what the host's installers load meshes and textures through.
    /// <see cref="GameAssetResolver"/> is the reference implementation.</summary>
    public IAssetProvider? Assets { get; }

    /// <summary>The grouped render settings. A record: read it freely, change it through
    /// <see cref="ApplyView"/> — the session applies a changed record on the next frame.</summary>
    public ViewOptions Options { get; private set; }
    public DebugDraw? Debug { get; }
    /// <summary>The selection state, or null when the feature is off. Picking runs in the
    /// frame loop: a clean click picks under the cursor, a Ctrl+drag rubber-band picks the
    /// area, moving the pointer hovers.</summary>
    public SelectionSet? Selection { get; }
    /// <summary>The node under the pointer, or null. Only updated when the selection
    /// feature is on and <see cref="SelectionOptions.HoverEnabled"/> is set.</summary>
    public SceneNode? Hovered => Selection?.Hovered is { } id ? Scene?.Find(id) : null;

    /// <summary>The host-facing editor API over this session: commands, queries and events
    /// an IDE host consumes, addressed by record keys. Configure the event dispatch thread
    /// and the cell backend through the builder's <c>WithHostDispatcher</c> /
    /// <c>WithCellSource</c>.</summary>
    public Host.ViewportEditorApi Host { get; }

    /// <summary>The viewport size the last <see cref="Update"/> ran with (queries like the
    /// host API's pick read it).</summary>
    public int ViewportWidth { get; private set; }
    public int ViewportHeight { get; private set; }

    /// <summary>Fired at the end of every <see cref="Update"/> with the frame's delta time —
    /// the hook a per-frame consumer (the host API's throttled camera sync) runs on.</summary>
    public event Action<float>? Updated;

    /// <summary>Raised when the selection changes, on the GL thread.</summary>
    public event Action<SelectionChangedEventArgs>? SelectionChanged;
    /// <summary>Raised when the hovered node changes, on the GL thread.</summary>
    public event Action<SceneNode?>? HoverChanged;
    /// <summary>The input accumulated since the last frame, for hosts that want it directly.</summary>
    public ViewportInputState InputState => _input;

    private readonly ViewportNavigation _navigation = new();
    private SelectionOptions _selectionOptions;
    private Func<SceneNode, bool>? _pickFilter;
    // A click in flight: pressed, waiting for the release to decide pick vs drag. The pick
    // is taken at the press through the same path hover uses (PickAt), so a click commits
    // what was hovered: holding the button down lets the pointer jitter by a pixel or two,
    // which orbits the camera a hair, and re-picking at the release would test the press
    // point against a turned view and land on something else.
    private (ViewportMouseButton Button, float X, float Y, ViewportModifiers Modifiers, ViewportPick? Pick)? _pendingSelect;
    private float _pendingSelectTravel;
    private bool _areaSelecting;
    private (float X, float Y) _areaStart;
    private SceneNode? _hovered;
    private bool _hoverChecked;

    /// <summary>Raised for scene-graph adds, removes, transform and visibility changes, on the
    /// thread that made the change; the host marshals to its UI thread.</summary>
    public event Action<NodeChangedEventArgs>? NodeChanged;

    /// <summary>Raised when the user clicks an incoming-teleport marker (a node whose
    /// <see cref="SceneNode.Tag"/> is a <see cref="TeleportLink"/>), on the GL thread. The
    /// marker is only pickable while the editor markers are shown, so this fires only then.
    /// The host navigates to the link's cell (and frames the door) — the session knows
    /// nothing about cells.</summary>
    public event Action<TeleportLink>? TeleportMarkerActivated;

    // ---- transform editing ----

    /// <summary>The transform gizmo: axis arrows at the selection's pivot; press an axis and
    /// drag to move, turn or scale the selected nodes' placements. Every placement change
    /// fires <see cref="NodeChanged"/> (TransformChanged) so a host syncs records live; a
    /// host pushes record changes back through <see cref="SceneNode.SetPlacement"/>.</summary>
    public TransformGizmo Gizmo { get; } = new();
    /// <summary>What the gizmo does (move, turn, scale). Also settable through the
    /// TransformTranslate / TransformRotate / TransformScale actions (G / R / T).</summary>
    public TransformMode TransformMode
    {
        get => Gizmo.Mode;
        set => Gizmo.Mode = value;
    }

    private Vector3? _gizmoPivot;
    private GizmoPart _gizmoHover;
    private GizmoDrag? _gizmoDrag;
    private List<(SceneNode Node, BoxFaceHandle Handle, Vector3 Center, Vector3 Normal)> _boundsHandles = [];
    private List<(BoxFaceHandle Handle, Vector3 Center, Vector3 Normal)> _boundsHandleViews = [];
    private BoxFaceHandle? _boundsHover;
    private BoundsDrag? _boundsDrag;

    // ---- clipboard (copy / paste / duplicate) ----

    private List<ClipboardNode>? _clipboard;
    private ulong _nextPastedNodeId = 0x8000_0000_0000_0000UL;

    /// <summary>How many nodes the clipboard holds.</summary>
    public int ClipboardCount => _clipboard?.Count ?? 0;

    /// <summary>Snapshots the selected nodes that carry a placement onto the clipboard (no
    /// scene change, no undo step). Each shape is cloned as a template, so later edits to the
    /// originals never reach a paste. Returns the number of nodes copied. GL thread when the
    /// meshes are GPU-backed (cloning reads the GPU buffers).</summary>
    public int CopySelection()
    {
        if (Scene is not { } scene || Selection is not { } selection) return 0;
        var selected = PlacedNodes(scene, selection);
        if (selected.Count == 0) return 0;
        var origin = GroupOrigin(selected);
        var entries = selected.Select(node => SnapshotNode(node, origin)).ToList();
        ClearClipboard();
        _clipboard = entries;
        return entries.Count;
    }

    /// <summary>Adds the clipboard's nodes to the scene at the current anchor — the selection
    /// pivot when something is selected, else the orbit anchor, else the camera target — each
    /// keeping its offset from the copied group's origin, its rotation and its scale. The
    /// pasted nodes become the selection and the edit is undoable. Returns the created nodes
    /// (empty when the clipboard is empty). GL thread when the meshes are GPU-backed.</summary>
    public IReadOnlyList<SceneNode> PasteClipboard()
    {
        if (_clipboard is not { Count: > 0 } entries || Scene is null || Selection is not { } selection)
            return [];
        var anchorWorld = PasteAnchorWorld();
        var created = InstantiateClipboard(entries, anchorWorld);
        if (created.Count == 0) return [];
        PushEdit(new AddNodesEdit(created, created.Count == 1
            ? $"Paste {created[0].Label}"
            : $"Paste {created.Count} objects"));
        selection.Replace(created.Select(n => n.Id));
        _navigation.OrbitAnchor = SelectionPivot(selection);
        return created;
    }

    /// <summary>Adds copies of the selected placed nodes to the scene at the selection's own
    /// pivot, keeping their relative offsets, rotation and scale (so a single object copies in
    /// place, a group keeps its layout). The copies become the selection and the edit is
    /// undoable; the clipboard is untouched. Returns the created nodes. GL thread when the
    /// meshes are GPU-backed.</summary>
    public IReadOnlyList<SceneNode> DuplicateSelection()
    {
        if (Scene is not { } scene || Selection is not { } selection) return [];
        var selected = PlacedNodes(scene, selection);
        if (selected.Count == 0) return [];
        var origin = GroupOrigin(selected);
        var entries = selected.Select(node => SnapshotNode(node, origin)).ToList();
        try
        {
            var created = InstantiateClipboard(entries, origin);
            if (created.Count == 0) return [];
            PushEdit(new AddNodesEdit(created, created.Count == 1
                ? $"Duplicate {created[0].Label}"
                : $"Duplicate {created.Count} objects"));
            selection.Replace(created.Select(n => n.Id));
            _navigation.OrbitAnchor = SelectionPivot(selection);
            return created;
        }
        finally
        {
            foreach (var entry in entries) entry.Dispose();
        }
    }

    private void ClearClipboard()
    {
        if (_clipboard is null) return;
        foreach (var entry in _clipboard) entry.Dispose();
        _clipboard = null;
    }

    private static List<SceneNode> PlacedNodes(SceneGraph scene, SelectionSet selection)
    {
        var nodes = new List<SceneNode>();
        foreach (var id in selection.Nodes)
            if (scene.Find(id) is { Placement: not null } node) nodes.Add(node);
        return nodes;
    }

    private static System.Numerics.Vector3 GroupOrigin(List<SceneNode> nodes)
    {
        var sum = System.Numerics.Vector3.Zero;
        foreach (var node in nodes) sum += node.Placement!.Position;
        return sum / nodes.Count;
    }

    private System.Numerics.Vector3 PasteAnchorWorld()
    {
        Vector3? meshAnchor = Selection is { } selection ? SelectionPivot(selection) : null;
        meshAnchor ??= _navigation.OrbitAnchor ?? Camera.Target;
        return SkyRender.World.ReferencePlacement.ToWorldSpace(meshAnchor.Value);
    }

    private static ClipboardNode SnapshotNode(SceneNode node, System.Numerics.Vector3 origin)
    {
        var placement = node.Placement!;
        return new ClipboardNode
        {
            Label = node.Label,
            Kind = node.Kind,
            Tag = node.Tag,
            Offset = placement.Position - origin,
            RotationRadians = placement.RotationRadians,
            Scale = placement.Scale,
            Bounds = node.Bounds,
            Visible = node.Visible,
            Selectable = node.Selectable,
            ModelRoot = node.ModelRoot,
            Animations = node.Animations.ToList(),
            CurrentAnimation = node.CurrentAnimation,
            Shapes = node.Shapes.Select(s => new ClipboardNode.Shape
            {
                Template = s.Mesh.Clone(),
                Label = s.Label,
                Pickable = s.Pickable,
                PickEdges = s.PickEdges,
                AnimationChain = s.AnimationChain,
            }).ToList(),
        };
    }

    private List<SceneNode> InstantiateClipboard(List<ClipboardNode> entries, System.Numerics.Vector3 anchorWorld)
    {
        var scene = Scene!;
        var created = new List<SceneNode>(entries.Count);
        foreach (var entry in entries)
        {
            ulong id = NextPastedNodeId(scene);
            var node = scene.AddNode(id, entry.Label, entry.Kind, entry.Tag);
            node.Selectable = entry.Selectable;
            if (!entry.Visible) node.Visible = false;
            foreach (var shape in entry.Shapes)
            {
                var mesh = shape.Template.Clone();
                _renderer.AddMesh(mesh);
                var added = node.AddShape(mesh, shape.Label);
                added.Pickable = shape.Pickable;
                added.PickEdges = shape.PickEdges;
                added.AnimationChain = shape.AnimationChain;
            }
            if (entry.Bounds is { } bounds) node.SetBounds(bounds);
            if (entry.Animations.Count > 0) node.SetAnimations(entry.Animations);
            node.SetPlacement(new NodePlacement(entry.Offset + anchorWorld, entry.RotationRadians, entry.Scale), entry.ModelRoot);
            if (entry.CurrentAnimation is { } clip) node.PlayAnimation(clip);
            created.Add(node);
        }
        return created;
    }

    private ulong NextPastedNodeId(SceneGraph scene)
    {
        while (scene.Find(_nextPastedNodeId) is not null) _nextPastedNodeId++;
        return _nextPastedNodeId++;
    }

    // ---- undo / redo ----

    private readonly List<IViewportEdit> _undoStack = [];
    private readonly List<IViewportEdit> _redoStack = [];
    /// <summary>How many editing actions undo still reverses.</summary>
    public int CanUndo => _undoStack.Count;
    /// <summary>How many undone actions redo still reapplies.</summary>
    public int CanRedo => _redoStack.Count;

    /// <summary>Reverses the last editing action (move, rotate, scale, bounds, hide,
    /// delete). The reversal fires the same node events the action fired, so a host syncs
    /// its records through the same path.</summary>
    public void Undo()
    {
        if (_undoStack.Count == 0) return;
        var edit = _undoStack[^1];
        _undoStack.RemoveAt(_undoStack.Count - 1);
        edit.Undo(this);
        _redoStack.Add(edit);
    }

    /// <summary>Reapplies the last undone editing action.</summary>
    public void Redo()
    {
        if (_redoStack.Count == 0) return;
        var edit = _redoStack[^1];
        _redoStack.RemoveAt(_redoStack.Count - 1);
        edit.Redo(this);
        _undoStack.Add(edit);
    }

    /// <summary>Records a completed editing action (a new action clears the redo stack, as
    /// every undo system does) and tells the host API's <see cref="Host"/> about it, so an
    /// IDE keeps its dirty tracking in step.</summary>
    internal void PushEdit(IViewportEdit edit)
    {
        _undoStack.Add(edit);
        _redoStack.Clear();
        EditCommitted?.Invoke(edit.Label, edit.AffectedNodes);
    }

    /// <summary>An editing action was committed: its label and the affected node ids (the
    /// host API maps them to record keys for <see cref="Host.ViewportEditorApi.EditCommitted"/>).</summary>
    public event Action<string, IReadOnlyList<ulong>>? EditCommitted;

    private sealed class GizmoDrag
    {
        public required GizmoPart Part;
        public required Vector3 Pivot;
        /// <summary>The gizmo's orientation frame at grab time (the object's rotation for
        /// scale and rotate, identity for translate); the drag maths measure along the
        /// framed axes.</summary>
        public required Matrix4 Frame;
        public Vector3 StartAxisPoint;      // axis translate / axis bounds-scale
        public float StartAxisT;            // axis bounds-scale (distance along the axis)
        public Vector3 StartPlaneHit;       // plane translate
        public float StartAngle;            // rotate (angle on the grabbed circle)
        public float StartMouseX;           // rotate (heading follows horizontal drag)
        public float StartMouseY;           // centre scale (the drag reads the pointer's movement)
        public float StartPivotDistance;    // axis bounds-scale (radial ratio)
        public float ScaleDirX, ScaleDirY;  // centre scale (the drag's screen direction at grab)
        public required List<(SceneNode Node, NodePlacement Placement)> Starts;
        /// <summary>The selected nodes' bounds at grab time (scale mode: the centre scales
        /// them all, an axis scales its own dimension).</summary>
        public List<(SceneNode Node, System.Numerics.Vector3 Bounds)> BoundStarts = [];

        /// <summary>The grabbed axis's direction in mesh space, in the drag's frame.</summary>
        public Vector3 Axis(GizmoAxis axis) => TransformGizmo.AxisDirection(axis, Frame);
    }

    /// <summary>An in-progress bounds drag: the node's box face being pushed, the screen-aligned
    /// drag plane (through the face centre, along the camera's forward at grab time — both mesh
    /// space), the face's outward normal and the extents at the start (Z-up world axes).</summary>
    private sealed class BoundsDrag
    {
        public required SceneNode Node;
        public required BoxFaceHandle Handle;
        public required System.Numerics.Vector3 StartBounds;
        public required Vector3 PlanePoint;
        public required Vector3 PlaneNormal;
        public required Vector3 FaceNormal;
    }

    private void UpdateTransformGizmo(SelectionSet? selection, int viewportWidth, int viewportHeight)
    {
        var state = _input;
        _gizmoPivot = null;
        _gizmoHover = GizmoPart.None;

        // G / R / T switch what the gizmo does — even before the pointer has moved.
        if (ConsumeTrigger(ViewportAction.TransformTranslate)) Gizmo.Mode = TransformMode.Translate;
        if (ConsumeTrigger(ViewportAction.TransformRotate)) Gizmo.Mode = TransformMode.Rotate;
        if (ConsumeTrigger(ViewportAction.TransformScale)) Gizmo.Mode = TransformMode.Scale;

        if (selection is null || !state.HasMouse) { EndGizmoDrag(); return; }

        var pivot = SelectionPivot(selection);
        if (pivot is not { } p) { EndGizmoDrag(); return; }
        _gizmoPivot = p;
        bool hasBounds = selection.Nodes.Any(id => Scene?.Find(id)?.Bounds is not null);
        Matrix4 frame = GizmoFrame(selection);

        // The selected nodes' editable boxes: face handles for bounds drags (translate mode
        // only — scale mode resizes bounds through its own axis and centre handles).
        _boundsHandles = Gizmo.Mode == TransformMode.Translate ? BoundsHandles(selection) : [];
        _boundsHandleViews = _boundsHandles.Select(h => (h.Handle, h.Center, h.Normal)).ToList();
        _boundsHover = null;

        if (_gizmoDrag is { } drag)
        {
            ApplyGizmoDrag(drag, state, viewportWidth, viewportHeight);
            if (Debug is not null) Gizmo.Draw(Debug, Camera, p, drag.Part, Gizmo.Mode, hasBounds, viewportHeight, drag.Frame);
            if (!state.IsDown(PendingButton(Input, ViewportAction.Select))) EndGizmoDrag();
            return;
        }

        if (_boundsDrag is { } boundsDrag)
        {
            ApplyBoundsDrag(boundsDrag, state, viewportWidth, viewportHeight);
            if (Debug is not null)
            {
                Gizmo.Draw(Debug, Camera, p, GizmoPart.None, Gizmo.Mode, hasBounds, viewportHeight, frame);
                Gizmo.DrawBoxHandles(Debug, _boundsHandleViews, boundsDrag.Handle, HandleSize(boundsDrag.Node));
            }
            if (!state.IsDown(PendingButton(Input, ViewportAction.Select))) EndGizmoDrag();
            return;
        }

        _gizmoHover = Gizmo.PickPart(Camera, state.MouseX, state.MouseY, viewportWidth, viewportHeight,
            p, Gizmo.Mode, hasBounds, frame);

        // A press grabs a drag: the select flow and the orbit stand down. Priority: a box
        // face's centre handle (the most specific bounds intent), then the gizmo's own
        // handles — centre, planes, axes.
        if (_triggers.Contains(ViewportAction.Select)
            && Gizmo.PickBoxHandle(Camera, state.MouseX, state.MouseY, viewportWidth, viewportHeight, _boundsHandleViews)
                is { } handle)
        {
            // A press on a box face's centre handle resizes that face: the select flow and
            // the orbit stand down, the same as an axis grab. The drag plane is the
            // screen-aligned plane through the face centre; the hit's slide along the face's
            // outward normal is the extent change (an edge-on face barely resizes — orbit
            // first, like the CK).
            _triggers.Remove(ViewportAction.Select);
            _navigation.DragSuppressed = true;
            var entry = _boundsHandles.First(h => h.Handle == handle);
            var ray = ViewportPicker.RayFromScreen(Camera, state.MouseX, state.MouseY, viewportWidth, viewportHeight);
            var forward = Camera.GetEyePosition() - Camera.Target;
            _boundsDrag = new BoundsDrag
            {
                Node = entry.Node,
                Handle = handle,
                StartBounds = entry.Node.Bounds!.Value,
                PlanePoint = TransformGizmo.RayPlaneHit(ray, entry.Center, forward) ?? entry.Center,
                PlaneNormal = forward,
                FaceNormal = entry.Normal,
            };
            _boundsHover = handle;
        }
        else if (_triggers.Contains(ViewportAction.Select)
            && _gizmoHover.Kind != GizmoPartKind.None)
        {
            _triggers.Remove(ViewportAction.Select);
            _navigation.DragSuppressed = true;
            var ray = ViewportPicker.RayFromScreen(Camera, state.MouseX, state.MouseY, viewportWidth, viewportHeight);
            var gizmoDrag = new GizmoDrag
            {
                Part = _gizmoHover,
                Pivot = p,
                Frame = frame,
                StartMouseX = state.MouseX,
                StartMouseY = state.MouseY,
                StartPivotDistance = RayPivotDistance(ray, p),
                Starts = selection.Nodes
                    .Select(id => Scene!.Find(id))
                    .Where(n => n is { Placement: not null })
                    .Select(n => (n!, n!.Placement!))
                    .ToList(),
                BoundStarts = selection.Nodes
                    .Select(id => Scene!.Find(id))
                    .Where(n => n is { Bounds: not null })
                    .Select(n => (n!, n!.Bounds!.Value))
                    .ToList(),
            };
            switch (gizmoDrag.Part.Kind)
            {
                case GizmoPartKind.Center:
                case GizmoPartKind.Axis when Gizmo.Mode == TransformMode.Scale:
                    // The uniform-scale drag reads the pointer's movement along the screen
                    // direction from the pivot to the grab point (out = grow, in = shrink).
                    // Grabbed dead on the pivot that direction is undefined — up grows. The
                    // scale axis tips use it too when the selection has no bounds to resize
                    // (a plain model scales uniformly from any handle).
                    if (TransformGizmo.ProjectToScreen(Camera, p, viewportWidth, viewportHeight) is { } pivotScreen)
                    {
                        var dir = new Vector2(state.MouseX - pivotScreen.X, state.MouseY - pivotScreen.Y);
                        if (dir.Length < 2f) dir = new Vector2(0f, -1f);
                        dir /= dir.Length;
                        gizmoDrag.ScaleDirX = dir.X;
                        gizmoDrag.ScaleDirY = dir.Y;
                    }
                    if (gizmoDrag.Part.Kind == GizmoPartKind.Axis)
                    {
                        gizmoDrag.StartAxisPoint = TransformGizmo.ClosestPointOnAxis(ray, p, gizmoDrag.Axis(gizmoDrag.Part.Axis));
                        gizmoDrag.StartAxisT = Vector3.Dot(gizmoDrag.StartAxisPoint - p, gizmoDrag.Axis(gizmoDrag.Part.Axis));
                    }
                    break;
                case GizmoPartKind.Axis:
                    gizmoDrag.StartAxisPoint = TransformGizmo.ClosestPointOnAxis(ray, p, gizmoDrag.Axis(gizmoDrag.Part.Axis));
                    // The axis scale's ratio measures along the axis from the pivot; a grab
                    // at the pivot would divide by zero, so fall back to the radial measure.
                    gizmoDrag.StartAxisT = Vector3.Dot(gizmoDrag.StartAxisPoint - p, gizmoDrag.Axis(gizmoDrag.Part.Axis));
                    if (Gizmo.Mode == TransformMode.Rotate)
                    {
                        // The angle on the grabbed circle at grab time; the drag's delta
                        // turns the selection about that circle's axis.
                        var hit = TransformGizmo.RayPlaneHit(ray, p, gizmoDrag.Axis(gizmoDrag.Part.Axis));
                        gizmoDrag.StartAngle = hit is { } h
                            ? TransformGizmo.PlaneAngle(p, gizmoDrag.Axis(gizmoDrag.Part.Axis), h)
                            : 0f;
                    }
                    break;
                case GizmoPartKind.Plane:
                    var planeNormal = Vector3.Normalize(Vector3.Cross(
                        gizmoDrag.Axis(gizmoDrag.Part.Axis),
                        gizmoDrag.Axis(gizmoDrag.Part.Axis2)));
                    gizmoDrag.StartPlaneHit = TransformGizmo.RayPlaneHit(ray, p, planeNormal) ?? p;
                    break;
            }
            _gizmoDrag = gizmoDrag;
        }
        else if (_boundsHandleViews.Count > 0)
        {
            _boundsHover = Gizmo.PickBoxHandle(Camera, state.MouseX, state.MouseY, viewportWidth, viewportHeight,
                _boundsHandleViews);
        }

        if (Debug is not null)
        {
            Gizmo.Draw(Debug, Camera, p, _gizmoHover, Gizmo.Mode, hasBounds, viewportHeight, frame);
            if (_boundsHandles.Count > 0)
                Gizmo.DrawBoxHandles(Debug, _boundsHandleViews, _boundsHover, HandleSize(null));
        }
    }

    /// <summary>The gizmo's orientation frame: the first selected node's rotation for the
    /// scale and rotate gizmos (the handles align with the object, so a rotated trigger box
    /// scales along its own edges and its circles turn it about its own axes), identity for
    /// translate (which stays world-aligned).</summary>
    private Matrix4 GizmoFrame(SelectionSet selection)
    {
        if (Gizmo.Mode == TransformMode.Translate) return Matrix4.Identity;
        foreach (var id in selection.Nodes)
            if (Scene?.Find(id) is { } node)
                return TransformGizmo.RotationFrame(node.Transform);
        return Matrix4.Identity;
    }

    /// <summary>The face handles of every selected node that carries editable bounds, in mesh
    /// space (the node's transform maps them to the screen).</summary>
    private List<(SceneNode Node, BoxFaceHandle Handle, Vector3 Center, Vector3 Normal)> BoundsHandles(
        SelectionSet selection)
    {
        var handles = new List<(SceneNode, BoxFaceHandle, Vector3, Vector3)>();
        foreach (var id in selection.Nodes)
            if (Scene?.Find(id) is { } node && node.Bounds is { } bounds)
            {
                // Z-up extents to mesh-space axes: (x, y, z) → (x, z, y), the same mapping
                // the trigger box mesh is built with.
                var meshExtents = new Vector3(bounds.X, bounds.Z, bounds.Y);
                foreach (var (handle, center, normal) in TransformGizmo.BoxFaceHandles(
                    node.Transform.ExtractTranslation(), meshExtents, node.Transform))
                    handles.Add((node, handle, center, normal));
            }
        return handles;
    }

    /// <summary>The face-handle square's world size: a fraction of the box's smallest half
    /// extent, clamped so tiny and huge boxes stay readable. Null takes the first handle's
    /// node (the drag frame's node).</summary>
    private float HandleSize(SceneNode? node)
    {
        var bounds = node?.Bounds ?? _boundsHandles.FirstOrDefault(h => h.Node.Bounds is not null).Node.Bounds;
        if (bounds is not { } b) return 0.5f;
        float smallest = MathF.Min(b.X, MathF.Min(b.Y, b.Z));
        return Math.Clamp(smallest * 0.2f, 0.1f, 4f);
    }

    private void ApplyBoundsDrag(BoundsDrag drag, ViewportInputState state, int viewportWidth, int viewportHeight)
    {
        var ray = ViewportPicker.RayFromScreen(Camera, state.MouseX, state.MouseY, viewportWidth, viewportHeight);
        if (TransformGizmo.RayPlaneHit(ray, drag.PlanePoint, drag.PlaneNormal) is not { } hit) return;
        // The hit slides in the screen-aligned plane; its component along the face's outward
        // normal (sign included) is the extent change. The mesh-space axis maps back to the
        // Z-up bounds component (mesh x → x, mesh y → z, mesh z → y).
        float change = Vector3.Dot(hit - drag.PlanePoint, drag.FaceNormal);
        var start = drag.StartBounds;
        var bounds = drag.Handle.Axis switch
        {
            GizmoAxis.X => new System.Numerics.Vector3(MathF.Max(start.X + change, 0.01f), start.Y, start.Z),
            GizmoAxis.Y => new System.Numerics.Vector3(start.X, start.Y, MathF.Max(start.Z + change, 0.01f)),
            _ => new System.Numerics.Vector3(start.X, MathF.Max(start.Y + change, 0.01f), start.Z),
        };
        drag.Node.SetBounds(bounds);
    }

    private void EndGizmoDrag()
    {
        if (_gizmoDrag is { } drag)
        {
            // The drag's placements moved live; record before/after for undo.
            var entries = drag.Starts
                .Select(s => (s.Node, s.Placement, s.Node.Placement ?? s.Placement))
                .Where(e => e.Item2 != e.Item3)
                .ToList();
            if (entries.Count > 0) PushEdit(new TransformEdit(entries));
            _gizmoDrag = null;
            _navigation.DragSuppressed = false;
        }
        if (_boundsDrag is { } boundsDrag)
        {
            var after = boundsDrag.Node.Bounds ?? boundsDrag.StartBounds;
            if (after != boundsDrag.StartBounds)
                PushEdit(new BoundsEdit([(boundsDrag.Node, boundsDrag.StartBounds, after)]));
            _boundsDrag = null;
            _navigation.DragSuppressed = false;
        }
    }

    /// <summary>The selection's pivot: the average world position of the selected nodes'
    /// transforms (mesh space), or null with an empty selection.</summary>
    private Vector3? SelectionPivot(SelectionSet selection)
    {
        Vector3 sum = default;
        int count = 0;
        foreach (var id in selection.Nodes)
            if (Scene?.Find(id) is { } node)
            {
                sum += node.Transform.ExtractTranslation();
                count++;
            }
        return count > 0 ? sum / count : null;
    }

    /// <summary>Snap every selected node to the surface below it: a ray straight down from
    /// each node's origin (its own and the other selected nodes' shapes excluded), the
    /// origin lands on the first hit. Nodes with nothing below stay put. Undoable.</summary>
    private void SnapSelectionToGround(SelectionSet selection, SceneGraph scene)
    {
        var selected = selection.Nodes.Select(id => scene.Find(id)).Where(n => n is not null).Select(n => n!).ToList();
        var excluded = selected.Select(n => n.Id).ToHashSet();
        var entries = new List<(SceneNode, NodePlacement, NodePlacement)>();
        foreach (var node in selected)
        {
            if (node.Placement is not { } start) continue;
            var origin = node.Transform.ExtractTranslation();
            var ray = new Ray(origin, -Vector3.UnitY);   // mesh down is the world's down
            if (ViewportPicker.Pick(scene, ray, n => !excluded.Contains(n.Id)) is not { } pick) continue;
            var hitWorld = SkyRender.World.ReferencePlacement.ToWorldSpace(pick.Point);
            var after = start with { Position = hitWorld };
            if (after == start) continue;
            node.SetPlacement(after);
            entries.Add((node, start, after));
        }
        if (entries.Count > 0) PushEdit(new TransformEdit(entries));
    }

    private void ApplyGizmoDrag(GizmoDrag drag, ViewportInputState state, int viewportWidth, int viewportHeight)
    {
        var ray = ViewportPicker.RayFromScreen(Camera, state.MouseX, state.MouseY, viewportWidth, viewportHeight);
        switch (Gizmo.Mode)
        {
            case TransformMode.Translate when drag.Part.Kind == GizmoPartKind.Axis:
            {
                var delta = TransformGizmo.ClosestPointOnAxis(ray, drag.Pivot, drag.Part.Axis) - drag.StartAxisPoint;
                ApplyPlacementDelta(drag, SkyRender.World.ReferencePlacement.ToWorldSpace(delta));
                break;
            }
            case TransformMode.Translate when drag.Part.Kind == GizmoPartKind.Plane:
            {
                // The hit slides in the two axes' plane; its components along each axis are
                // the movement (both at once).
                var normal = Vector3.Normalize(Vector3.Cross(
                    TransformGizmo.AxisDirection(drag.Part.Axis),
                    TransformGizmo.AxisDirection(drag.Part.Axis2)));
                if (TransformGizmo.RayPlaneHit(ray, drag.Pivot, normal) is not { } hit) return;
                var delta = hit - drag.StartPlaneHit;
                var meshDelta = TransformGizmo.AxisDirection(drag.Part.Axis) * Vector3.Dot(delta, TransformGizmo.AxisDirection(drag.Part.Axis))
                    + TransformGizmo.AxisDirection(drag.Part.Axis2) * Vector3.Dot(delta, TransformGizmo.AxisDirection(drag.Part.Axis2));
                ApplyPlacementDelta(drag, SkyRender.World.ReferencePlacement.ToWorldSpace(meshDelta));
                break;
            }
            case TransformMode.Rotate when drag.Part.Kind == GizmoPartKind.Axis:
            {
                // Turn about the grabbed circle's axis through the pivot: the positions
                // orbit and every node's rotation gains the turn. The circle's plane hit
                // gives the pointer's angle on the circle; the delta from the grab turns.
                // The axis is the gizmo frame's (the object's own axis in rotate mode), so
                // the turn is about a fixed world axis through the pivot: each node's
                // rotation gains the turn (System.Numerics composes q2*q1 as "q1 then q2",
                // so the turn goes on the left) and is re-decomposed to the record's Euler
                // angles — which for a world-aligned frame lands on the one Euler component
                // the world axis maps to, exactly as before.
                var axisDir = drag.Axis(drag.Part.Axis);
                if (TransformGizmo.RayPlaneHit(ray, drag.Pivot, axisDir) is not { } hit) return;
                float angle = TransformGizmo.WrapAngle(
                    TransformGizmo.PlaneAngle(drag.Pivot, axisDir, hit) - drag.StartAngle);
                var worldAxis = SkyRender.World.ReferencePlacement.ToWorldSpace(axisDir);
                var turn = System.Numerics.Quaternion.CreateFromAxisAngle(worldAxis, angle);
                var pivotWorld = SkyRender.World.ReferencePlacement.ToWorldSpace(drag.Pivot);
                foreach (var (node, start) in drag.Starts)
                {
                    var offset = System.Numerics.Vector3.Transform(start.Position - pivotWorld, turn);
                    var euler = SkyRender.World.ReferencePlacement.ToEulerAngles(
                        turn * SkyRender.World.ReferencePlacement.RotationQuaternion(start.RotationRadians));
                    node.SetPlacement(start with { Position = pivotWorld + offset, RotationRadians = euler });
                }
                break;
            }
            case TransformMode.Scale when drag.Part.Kind == GizmoPartKind.Center:
            {
                // Uniform scale from the centre cube: the pointer's movement along the grab's
                // screen direction drives an exponential factor — dragging out grows, in
                // shrinks, continuously. No origin point to find, and crossing the pivot
                // keeps shrinking instead of flipping to growth (the raw radial ratio's
                // failing). 100 px of drag is one sensitivity unit.
                float displacement = ((state.MouseX - drag.StartMouseX) * drag.ScaleDirX
                    + (state.MouseY - drag.StartMouseY) * drag.ScaleDirY) / 100f;
                float factor = Math.Clamp(
                    MathF.Exp(displacement * Gizmo.ScaleDragSensitivity), 1e-3f, 1e3f);
                foreach (var (node, start) in drag.Starts)
                    node.SetPlacement(start with { Scale = start.Scale * factor });
                foreach (var (node, start) in drag.BoundStarts)
                    node.SetBounds(start * factor);
                break;
            }
            case TransformMode.Scale when drag.Part.Kind == GizmoPartKind.Axis:
            {
                // One dimension of a box: the ratio of the pointer's axis distance from the
                // pivot scales that bounds component alone (mesh x → x, mesh y → z, mesh z → y).
                // The axis is the gizmo frame's (the object's own edge), so the measure runs
                // along the edge you see.
                var dir = drag.Axis(drag.Part.Axis);
                float now = Vector3.Dot(TransformGizmo.ClosestPointOnAxis(ray, drag.Pivot, dir) - drag.Pivot, dir);
                float factor = Math.Clamp(now / MathF.Max(MathF.Abs(drag.StartAxisT), 1e-3f), 1e-3f, 1e3f)
                    * MathF.Sign(drag.StartAxisT == 0 ? 1 : drag.StartAxisT);
                foreach (var (node, start) in drag.BoundStarts)
                {
                    var b = start;
                    var bounds = drag.Part.Axis switch
                    {
                        GizmoAxis.X => new System.Numerics.Vector3(MathF.Max(b.X * factor, 0.01f), b.Y, b.Z),
                        GizmoAxis.Y => new System.Numerics.Vector3(b.X, b.Y, MathF.Max(b.Z * factor, 0.01f)),
                        _ => new System.Numerics.Vector3(b.X, MathF.Max(b.Y * factor, 0.01f), b.Z),
                    };
                    node.SetBounds(bounds);
                }
                // A plain model has no bounds to resize: an axis drag scales it uniformly,
                // with the same directional (out grows, in shrinks) measure as the centre.
                if (drag.BoundStarts.Count == 0)
                {
                    float displacement = ((state.MouseX - drag.StartMouseX) * drag.ScaleDirX
                        + (state.MouseY - drag.StartMouseY) * drag.ScaleDirY) / 100f;
                    float uniform = Math.Clamp(
                        MathF.Exp(displacement * Gizmo.ScaleDragSensitivity), 1e-3f, 1e3f);
                    foreach (var (node, start) in drag.Starts)
                        node.SetPlacement(start with { Scale = start.Scale * uniform });
                }
                break;
            }
        }
    }

    /// <summary>Moves every dragged node by <paramref name="deltaWorld"/> (Z-up) from its
    /// grab-time placement. With grid snapping on, the delta is rounded to whole grid steps
    /// per world axis first, so every node lands on its own grab-time coordinate plus a
    /// multiple of the step (anchored at where it started, not at absolute multiples).</summary>
    private void ApplyPlacementDelta(GizmoDrag drag, System.Numerics.Vector3 deltaWorld)
    {
        if (Gizmo.GridSnapEnabled && Gizmo.GridSnapStep > 0f)
        {
            var step = Gizmo.GridSnapStep;
            deltaWorld = new System.Numerics.Vector3(
                MathF.Round(deltaWorld.X / step, MidpointRounding.AwayFromZero) * step,
                MathF.Round(deltaWorld.Y / step, MidpointRounding.AwayFromZero) * step,
                MathF.Round(deltaWorld.Z / step, MidpointRounding.AwayFromZero) * step);
        }
        foreach (var (node, start) in drag.Starts)
            node.SetPlacement(start with { Position = start.Position + deltaWorld });
    }

    /// <summary>The distance from the pointer ray's closest approach to the pivot (mesh
    /// space) — the scale drag's measure of how far the pointer is from the pivot.</summary>
    private static float RayPivotDistance(in Ray ray, Vector3 pivot)
    {
        var toPivot = pivot - ray.Origin;
        float along = Vector3.Dot(toPivot, ray.Direction);
        return (toPivot - ray.Direction * MathF.Max(along, 0f)).Length;
    }

    // ---- landscape tool ----

    /// <summary>One stroke in progress: the cells under the brush when it started (and any
    /// the brush reached later), their untouched state (snapshotted lazily, the first time
    /// the brush runs over each cell), the height Flatten drags towards and the cells
    /// whose layer lists changed (their meshes need the host's material refresh).</summary>
    private sealed class LandscapeStroke
    {
        public readonly Dictionary<SkyRender.World.TerrainCell, LandscapeCellSnapshot> Before = [];
        public readonly HashSet<SkyRender.World.TerrainCell> StructureChanged = [];
        public float FlattenHeight;
        // Drag: the height and pointer Y the stroke started at; the target height follows
        // the pointer's vertical travel from here, scaled to world units at the brush's depth.
        public float DragStartZ;
        public float DragStartMouseY;
        public float DragWorldPerPixel;
        // Flow: the touched surfaces' flowmaps before the stroke, for the undo entry.
        public readonly Dictionary<SkyRender.World.WaterSurface, SkyRender.World.WaterFlowmap> FlowBefore = [];
        public readonly HashSet<SkyRender.World.WaterSurface> FlowTouched = [];
        // Flow direction brush: the cursor's previous world position — the drag movement
        // between it and the current one defines the flow direction (the plugin's canvas
        // does the same; a direction needs a movement, so nothing paints until one exists).
        public System.Numerics.Vector3? FlowLastCursor;
    }

    private LandscapeStroke? _landscapeStroke;

    private static readonly LandscapeToolKind[] HeightmapTools =
    [
        LandscapeToolKind.Raise,
        LandscapeToolKind.Lower,
        LandscapeToolKind.Flatten,
        LandscapeToolKind.Drag,
        LandscapeToolKind.Smooth,
    ];

    private void SelectLandscapeTool(LandscapeToolKind kind)
    {
        // The landscape and navmesh edit modes are mutually exclusive: choosing a
        // landscape brush hides and exits navmesh editing.
        if (Options.ShowNavmesh) ApplyView(options => options with { ShowNavmesh = false });
        if (NavmeshEditor.EditMode) NavmeshEditor.EditMode = false;
        if (LandscapeTool.Kind == kind) return;
        EndLandscapeStroke();
        LandscapeTool.Kind = kind;
    }

    private void CycleLandscapeHeightTool()
    {
        int index = Array.IndexOf(HeightmapTools, LandscapeTool.Kind);
        SelectLandscapeTool(HeightmapTools[(index + 1) % HeightmapTools.Length]);
    }

    /// <summary>Runs the landscape tool for one frame: tracks the brush cursor over the
    /// terrain, draws it, and applies the tool while the left button is held. With no tool
    /// engaged (or the pointer off the terrain) this is a no-op and the left button stays
    /// navigation and selection.</summary>
    private void UpdateLandscapeTool(float dt, int viewportWidth, int viewportHeight)
    {
        var tool = LandscapeTool;
        var state = _input;
        tool.Cursor = null;
        if (NavmeshEditor.EditMode) { EndLandscapeStroke(); return; }
        if (tool.Kind == LandscapeToolKind.None || !state.HasMouse) { EndLandscapeStroke(); return; }

        var ray = ViewportPicker.RayFromScreen(Camera, state.MouseX, state.MouseY, viewportWidth, viewportHeight);
        if (LandscapePicking.RayTerrain(Landscape, ray) is not { } hit) { EndLandscapeStroke(); return; }
        tool.Cursor = hit.WorldPoint;

        if (Debug is { } debug) DrawBrushCursor(debug, hit.WorldPoint, tool.Radius);

        if (_landscapeStroke is { } stroke)
        {
            if (tool.Kind == LandscapeToolKind.Drag)
                stroke.FlattenHeight = stroke.DragStartZ + (stroke.DragStartMouseY - state.MouseY) * stroke.DragWorldPerPixel;
            if (tool.Kind == LandscapeToolKind.WaterFlow) ApplyFlowStroke(stroke, hit.WorldPoint);
            else ApplyBrush(stroke, hit.WorldPoint, dt);
            if (!state.IsDown(PendingButton(Input, ViewportAction.Select))) EndLandscapeStroke();
            return;
        }
        if (_triggers.Contains(ViewportAction.Select))
        {
            // The stroke takes the left button: the select flow and the orbit stand down.
            _triggers.Remove(ViewportAction.Select);
            _navigation.DragSuppressed = true;
            tool.StrokeActive = true;
            tool.FlattenHeight = hit.WorldPoint.Z;
            _landscapeStroke = new LandscapeStroke { FlattenHeight = hit.WorldPoint.Z };
            if (tool.Kind == LandscapeToolKind.Drag)
            {
                _landscapeStroke.DragStartZ = hit.WorldPoint.Z;
                _landscapeStroke.DragStartMouseY = state.MouseY;
                _landscapeStroke.DragWorldPerPixel = WorldPerPixelAt(hit.WorldPoint, viewportHeight);
            }
            if (tool.Kind == LandscapeToolKind.WaterFlow) ApplyFlowStroke(_landscapeStroke, hit.WorldPoint);
            else ApplyBrush(_landscapeStroke, hit.WorldPoint, dt);
        }
    }

    /// <summary>One flow-brush step. The Direction mode takes the flow direction from the
    /// drag: the movement from the cursor's previous position to the current one is the
    /// direction (world space, north = +Y), and the brush paints dabs along that segment
    /// so a fast stroke leaves no gaps — the plugin's canvas overlay does the same. Speed
    /// and Scale paint at the cursor alone. Every touched surface's flowmap refresh is
    /// scheduled (debounced), so the water animates the new flow shortly after the brush
    /// goes quiet.</summary>
    private void ApplyFlowStroke(LandscapeStroke stroke, System.Numerics.Vector3 centre)
    {
        var tool = LandscapeTool;
        var touched = new HashSet<SkyRender.World.WaterSurface>();

        if (tool.FlowMode == WaterFlowBrushMode.Direction)
        {
            if (stroke.FlowLastCursor is { } last)
            {
                float dx = centre.X - last.X, dy = centre.Y - last.Y;
                if (dx * dx + dy * dy > 1e-6f)
                {
                    float degrees = MathF.Atan2(dy, dx) * 180f / MathF.PI;
                    // Dabs along the segment, half a radius apart.
                    float length = MathF.Sqrt(dx * dx + dy * dy);
                    int steps = Math.Max(1, (int)MathF.Ceiling(length / MathF.Max(tool.Radius * 0.5f, 1f)));
                    for (int i = 1; i <= steps; i++)
                    {
                        float t = i / (float)steps;
                        var point = new System.Numerics.Vector3(last.X + dx * t, last.Y + dy * t, centre.Z);
                        PaintFlowDab(stroke, point, degrees, touched);
                    }
                }
            }
        }
        else
        {
            PaintFlowDab(stroke, centre, 0f, touched);
        }

        stroke.FlowLastCursor = centre;
        foreach (var surface in touched)
        {
            stroke.FlowTouched.Add(surface);
            if (Landscape.WaterEntries.FirstOrDefault(w => ReferenceEquals(w.Surface, surface)) is { } entry)
                ScheduleFlowmapRefresh(surface, entry.Mesh);
        }
    }

    private void PaintFlowDab(LandscapeStroke stroke, System.Numerics.Vector3 centre, float directionDegrees,
        HashSet<SkyRender.World.WaterSurface> touched)
    {
        var tool = LandscapeTool;
        var painted = LandscapeBrush.ApplyFlow(Landscape, new System.Numerics.Vector2(centre.X, centre.Y),
            tool.Radius, tool.Strength, tool.FlowMode, directionDegrees, tool.FlowSpeed, tool.FlowScale,
            stroke.FlowBefore);
        foreach (var surface in painted) touched.Add(surface);
    }

    /// <summary>World units one screen pixel spans at the given point's depth — the scale that
    /// makes a drag follow the pointer 1:1.</summary>
    private float WorldPerPixelAt(System.Numerics.Vector3 worldPoint, int viewportHeight)
    {
        if (Camera is SkyRender.TopDownCamera topDown)
            return (topDown.East - topDown.West) / MathF.Max(1, viewportHeight);
        var eye = Camera.GetEyePosition();
        var point = SkyRender.World.WorldMeshBuilder.ToYUp(worldPoint);
        var distance = Vector3.Distance(eye, new Vector3(point.X, point.Y, point.Z));
        var fov = MathHelper.DegreesToRadians(Camera.FieldOfView);
        return 2f * distance * MathF.Tan(fov * 0.5f) / MathF.Max(1, viewportHeight);
    }

    private void ApplyBrush(LandscapeStroke stroke, System.Numerics.Vector3 centre, float dt)
    {
        var tool = LandscapeTool;
        var touched = LandscapeBrush.Apply(Landscape, tool.Kind, centre, tool.Radius, tool.Strength,
            stroke.FlattenHeight, dt, tool.PaintTexture, stroke.Before, stroke.StructureChanged, tool.VertexColor);
        foreach (var cell in touched)
            if (Landscape.Entries.FirstOrDefault(e => e.Cell == cell) is { } entry)
                for (int q = 0; q < 4; q++) SkyRender.World.GlWorldFactory.UpdateTerrainQuadrant(entry.Gpu, q);
        // A paint that created or replaced a layer needs the host's material refresh (new
        // texture handles) — raise now, so the new layer shows while the stroke continues.
        foreach (var cell in stroke.StructureChanged)
            RaiseLandscapeChanged(cell);
        stroke.StructureChanged.Clear();
    }

    private void EndLandscapeStroke()
    {
        if (_landscapeStroke is not { } stroke) { LandscapeTool.StrokeActive = false; return; }
        _landscapeStroke = null;
        LandscapeTool.StrokeActive = false;
        _navigation.DragSuppressed = false;

        var entries = new List<(SkyRender.World.TerrainCell, SkyRender.World.GlTerrainCell, LandscapeCellSnapshot, LandscapeCellSnapshot)>();
        foreach (var (cell, before) in stroke.Before)
        {
            var after = LandscapeCellSnapshot.Of(cell);
            if (after.SameAs(before)) continue;
            if (Landscape.Entries.FirstOrDefault(e => e.Cell == cell) is not { } entry) continue;
            entries.Add((cell, entry.Gpu, before, after));
            RaiseLandscapeChanged(cell);
        }
        if (entries.Count > 0) PushEdit(new LandscapeEdit(entries));

        // Flow: the touched surfaces whose flowmap actually changed, before vs after.
        var flowEntries = new List<(SkyRender.World.WaterSurface, GlMesh, SkyRender.World.WaterFlowmap, SkyRender.World.WaterFlowmap)>();
        foreach (var surface in stroke.FlowTouched)
        {
            if (surface.Flowmap is not { } after) continue;
            if (!stroke.FlowBefore.TryGetValue(surface, out var before) || after.SameAs(before)) continue;
            if (Landscape.WaterEntries.FirstOrDefault(w => ReferenceEquals(w.Surface, surface)) is not { } entry) continue;
            flowEntries.Add((surface, entry.Mesh, before, after.Clone()));
        }
        if (flowEntries.Count > 0) PushEdit(new WaterFlowEdit(flowEntries));
    }

    /// <summary>The host's raw-pixel texture upload, wired to its texture manager: the debounced
    /// flowmap refresh paints into the texture the water mesh already samples. Parameters are
    /// (texture handle, BGRA pixels, width, height).</summary>
    public Action<int, byte[], int, int>? FlowmapUploader { get; set; }

    private sealed class PendingFlowRefresh
    {
        public required SkyRender.World.WaterSurface Surface;
        public required GlMesh Mesh;
        public long DueTicks;
    }

    private readonly List<PendingFlowRefresh> _pendingFlowRefreshes = [];
    private static readonly TimeSpan FlowRefreshDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>Schedules the water mesh's flow texture to re-upload from the surface's
    /// flowmap once the brush has been quiet for <see cref="FlowRefreshDelay"/> — a stroke
    /// touches the texture every frame, so the upload waits out the stroke (and any quick
    /// follow-up) instead of running per frame. A surface already waiting keeps its
    /// deadline: the flush uploads whatever the flowmap holds then, so a continuous stroke
    /// still refreshes the water every <see cref="FlowRefreshDelay"/> instead of starving
    /// until it ends.</summary>
    internal void ScheduleFlowmapRefresh(SkyRender.World.WaterSurface surface, GlMesh mesh)
    {
        long due = Stopwatch.GetTimestamp() + (long)(FlowRefreshDelay.TotalSeconds * Stopwatch.Frequency);
        if (_pendingFlowRefreshes.Any(p => ReferenceEquals(p.Surface, surface))) return;
        _pendingFlowRefreshes.Add(new PendingFlowRefresh { Surface = surface, Mesh = mesh, DueTicks = due });
    }

    /// <summary>Uploads the flowmaps whose debounce has expired. Called once per frame from
    /// <see cref="Update"/>.</summary>
    private void FlushFlowmapRefreshes()
    {
        if (_pendingFlowRefreshes.Count == 0) return;
        long now = Stopwatch.GetTimestamp();
        for (int i = _pendingFlowRefreshes.Count - 1; i >= 0; i--)
        {
            var p = _pendingFlowRefreshes[i];
            if (now < p.DueTicks) continue;
            _pendingFlowRefreshes.RemoveAt(i);
            if (FlowmapUploader is { } upload && p.Mesh.WaterFlowTexture != 0 && p.Surface.Flowmap is { } map)
                upload(p.Mesh.WaterFlowTexture, map.Encode(), SkyRender.World.WaterFlowmap.Size, SkyRender.World.WaterFlowmap.Size);
        }
    }

    /// <summary>The brush cursor: a circle on the terrain surface (each sample projected
    /// onto the heightfield), drawn in the renderer's mesh space.</summary>
    private void DrawBrushCursor(DebugDraw debug, System.Numerics.Vector3 centre, float radius)
    {
        const int segments = 32;
        Vector3? previous = null;
        var color = new Vector3(0.2f, 0.9f, 1f);
        for (int i = 0; i <= segments; i++)
        {
            float a = i * MathF.Tau / segments;
            float x = centre.X + MathF.Cos(a) * radius, y = centre.Y + MathF.Sin(a) * radius;
            if (LandscapePicking.HeightAt(Landscape, x, y) is not { } h) { previous = null; continue; }
            var world = SkyRender.World.ReferencePlacement.ToMeshSpace(new System.Numerics.Vector3(x, y, h));
            var point = new Vector3(world.X, world.Y, world.Z);
            if (previous is { } prev) debug.Line(prev, point, color);
            previous = point;
        }
    }

    // ---- input sink: the host control forwards raw events here ----

    void IViewportInputSink.KeyDown(ViewportKey key) => _input.KeyDown(key);
    void IViewportInputSink.KeyUp(ViewportKey key) => _input.KeyUp(key);
    void IViewportInputSink.PointerMove(float x, float y) => _input.PointerMove(x, y);
    void IViewportInputSink.ButtonDown(ViewportMouseButton button) => _input.ButtonDown(button);
    void IViewportInputSink.ButtonUp(ViewportMouseButton button) => _input.ButtonUp(button);
    void IViewportInputSink.Wheel(float delta) => _input.AddWheel(delta);
    void IViewportInputSink.FocusLost() => _input.FocusLost();

    // ---- commands ----

    /// <summary>Posts a thread-safe command, executed at the start of the next frame on the GL
    /// thread. This is the only way a host touches the renderer through the session.</summary>
    public void Post(Action<ViewportFrame> command) => _commands.Enqueue(command);

    // ---- frame ----

    /// <summary>One frame step, on the GL thread: drains posted commands, applies view-option
    /// changes, runs the camera controller on the accumulated input, ages debug shapes and
    /// records one-shot action triggers. Call before <see cref="Render"/>.</summary>
    public void Update(float dt, int viewportWidth, int viewportHeight)
    {
        ViewportWidth = viewportWidth;
        ViewportHeight = viewportHeight;
        while (_commands.TryDequeue(out var command))
        {
            try { command(new ViewportFrame(_renderer, Scene, Camera, Debug)); }
            catch (Exception ex) { OnCommandError(ex); }
        }

        if (_appliedOptions is null || !Options.Equals(_appliedOptions))
        {
            Options.Apply(_renderer);
            _appliedOptions = Options;
        }

        // One-shot triggers are recorded before the per-frame input state clears.
        _triggers.Clear();
        foreach (ViewportAction action in Enum.GetValues<ViewportAction>())
            if (action != ViewportAction.None && Input.WasTriggered(action, _input))
                _triggers.Add(action);

        // Shift+N / Ctrl+E: navmesh show/edit mode. Showing the navmesh is editing it, so
        // the overlay and the editor toggle together. Handled before the tools so entering
        // the mode stands them down for this frame.
        if (ConsumeTrigger(ViewportAction.ToggleNavmesh))
        {
            bool active = !Options.ShowNavmesh;
            ApplyView(options => options with { ShowNavmesh = active });
            NavmeshEditor.EditMode = active;
        }
        if (ConsumeTrigger(ViewportAction.CycleNavmeshDrawMode))
            ApplyView(options => options with
            {
                NavmeshDrawMode = options.NavmeshDrawMode == NavmeshDrawMode.DepthTested
                    ? NavmeshDrawMode.AlwaysOnTop
                    : NavmeshDrawMode.DepthTested,
            });
        // Keep the one navmesh mode in step when a host changes the overlay option
        // directly: shown means editable, and the landscape tool is mutually exclusive.
        if (Options.ShowNavmesh && LandscapeTool.Kind != LandscapeToolKind.None)
            ApplyView(options => options with { ShowNavmesh = false });
        if (NavmeshEditor.EditMode != Options.ShowNavmesh)
            NavmeshEditor.EditMode = Options.ShowNavmesh;

        // Shift+V / Shift+L / Shift+H: landscape brush shortcuts. Shift+V is also the
        // navmesh free-vertex removal while editing, so the vertex-paint shortcut runs only
        // while the navmesh show/edit mode is off; the other two leave navmesh editing.
        if (!NavmeshEditor.EditMode && ConsumeTrigger(ViewportAction.LandscapeVertexPaint))
            SelectLandscapeTool(LandscapeToolKind.VertexPaint);
        if (ConsumeTrigger(ViewportAction.LandscapeTexturePaint))
            SelectLandscapeTool(LandscapeToolKind.Paint);
        if (ConsumeTrigger(ViewportAction.LandscapeCycleHeight))
            CycleLandscapeHeightTool();

        // The landscape tool: while a tool is engaged and the pointer is over terrain, the
        // left button sculpts instead of orbiting or selecting (the Select trigger is
        // consumed before the gizmo and the navigation see it).
        UpdateLandscapeTool(dt, viewportWidth, viewportHeight);

        // The water flowmaps the brush touched re-upload once the brush has been quiet.
        FlushFlowmapRefreshes();

        // The transform gizmo: press on an axis grabs the drag (before the navigation and the
        // select flow see the press), moving updates the selected nodes' placements, release
        // ends it. Runs before the navigation so a grab can stand the orbit down. In navmesh
        // edit mode the gizmo stands down (passing null still consumes its mode triggers).
        UpdateTransformGizmo(NavmeshEditor.EditMode ? null : Selection, viewportWidth, viewportHeight);

        // Navmesh edit mode consumes the left button when it picks/drags a navmesh element;
        // runs before navigation and selection so they stand down consistently.
        NavmeshEditor.Update(viewportWidth, viewportHeight);

        // Q merges navmesh vertices in edit mode, so it must not also fly down.
        _navigation.FlyDownSuppressed = NavmeshEditor.EditMode;

        // The navigation reads the anchor directly (it persists until the next pick or
        // clear), so nothing to hand over per frame here.
        _navigation.Update(Input, _input, dt, viewportWidth, viewportHeight);

        if (Selection is { } selection)
        {
            if (NavmeshEditor.EditMode)
            {
                if (_hovered is not null) SetHovered(null);
                _pendingSelect = null;
                _areaSelecting = false;
            }
            else
            {
                UpdateSelection(selection, viewportWidth, viewportHeight);
            }
        }

        // Attached animation players advance once per frame (a NIF clip playing on a node
        // applies its poses back through the node's animation delta).
        if (Scene is { } animatedScene)
            foreach (var node in animatedScene.Nodes)
                node.Player?.Advance(dt);

        // M: show or hide the editor markers. The session owns the view options, so the
        // toggle is handled here; a host that wants the trigger for itself can unbind it.
        if (ConsumeTrigger(ViewportAction.ToggleEditorMarkers))
            ApplyView(options => options with { ShowEditorMarkers = !options.ShowEditorMarkers });
        // N: show or hide the initially disabled references, the same way.
        if (ConsumeTrigger(ViewportAction.ToggleDisabledRefs))
            ApplyView(options => options with { ShowDisabledRefs = !options.ShowDisabledRefs });
        // B: show or hide the room bounds (placed RoomMarker / PortalMarker boxes), apart
        // from the editor markers they are placed as.
        if (ConsumeTrigger(ViewportAction.ToggleRoomBounds))
            ApplyView(options => options with { ShowRoomBounds = !options.ShowRoomBounds });
        // Ctrl+Shift+G / Ctrl+Shift+W / L: grass, water and lighting render toggles, the same way.
        if (ConsumeTrigger(ViewportAction.ToggleGrass))
            ApplyView(options => options with { ShowGrass = !options.ShowGrass });
        if (ConsumeTrigger(ViewportAction.ToggleWater))
            ApplyView(options => options with { ShowWater = !options.ShowWater });
        if (ConsumeTrigger(ViewportAction.ToggleLighting))
            ApplyView(options => options with { Lighting = !options.Lighting });
        // Ctrl+Q: grid snapping toggle for the transform gizmo.
        if (ConsumeTrigger(ViewportAction.ToggleGridSnap))
            Gizmo.GridSnapEnabled = !Gizmo.GridSnapEnabled;
        // Ctrl+T: straight-down top view (plain T stays the scale mode).
        if (ConsumeTrigger(ViewportAction.TopView))
            _navigation.ToggleTopView();

        if (NavmeshEditor.EditMode)
        {
            // Navmesh edit mode: the scene selection's editing actions stand down; Delete
            // removes the selected navmesh triangles instead of scene nodes.
            if (ConsumeTrigger(ViewportAction.DeleteSelection)) NavmeshEditor.DeleteSelectedTriangles();
            ConsumeTrigger(ViewportAction.ToggleSelectionHidden);
            ConsumeTrigger(ViewportAction.UnhideAll);
            ConsumeTrigger(ViewportAction.CopySelection);
            ConsumeTrigger(ViewportAction.Paste);
            ConsumeTrigger(ViewportAction.DuplicateSelection);
            if (ConsumeTrigger(ViewportAction.SnapToGround)) NavmeshEditor.SnapToGroundOrSelectConnected();
        }
        else
        {
            // H: toggle the selection's hidden state (hide when visible, unhide when hidden).
            // The selection persists, so pressing H again brings the same nodes back; the host
            // syncs from the VisibilityChanged events.
            if (ConsumeTrigger(ViewportAction.ToggleSelectionHidden) && Selection is { } toggleSelection
                && Scene is { } toggleScene)
            {
                var entries = new List<(SceneNode, bool)>();
                foreach (var id in toggleSelection.Nodes)
                    if (toggleScene.Find(id) is { } node)
                    {
                        entries.Add((node, node.Visible));
                        node.Visible = !node.Visible;
                    }
                if (entries.Count > 0) PushEdit(new VisibilityEdit(entries));
            }
            // Ctrl+H / Shift+H: show every hidden node again.
            if (ConsumeTrigger(ViewportAction.UnhideAll) && Scene is { } scene)
                foreach (var node in scene.Nodes)
                    if (!node.Visible) node.Visible = true;
            // Ctrl+C / Ctrl+V / Ctrl+D: copy, paste and duplicate the selection.
            if (ConsumeTrigger(ViewportAction.CopySelection)) CopySelection();
            if (ConsumeTrigger(ViewportAction.Paste)) PasteClipboard();
            if (ConsumeTrigger(ViewportAction.DuplicateSelection)) DuplicateSelection();
            // Delete: remove the selected nodes and their meshes (the host syncs the record
            // deletion from the Removed event). Undoable.
            if (ConsumeTrigger(ViewportAction.DeleteSelection) && Selection is { } delSelection && Scene is { } delScene)
            {
                var nodes = delSelection.Nodes.Select(id => delScene.Find(id)).Where(n => n is not null).Select(n => n!).ToList();
                if (nodes.Count > 0)
                {
                    PushEdit(new DeleteEdit(nodes));
                    foreach (var node in nodes) delScene.RemoveNode(node.Id);
                    delSelection.Clear();
                }
            }
            // F: snap every selected node to the surface below it (a ray straight down; the
            // node's origin lands on the first hit). Undoable.
            if (ConsumeTrigger(ViewportAction.SnapToGround) && Selection is { } snapSelection && Scene is { } snapScene)
                SnapSelectionToGround(snapSelection, snapScene);
        }
        // Ctrl+Z / Ctrl+Y: undo and redo the editing actions. A press does one step; only
        // holding past the repeat delay starts the fast repeat (every 0.05 s), so a quick
        // click is exactly one step.
        if (ConsumeTrigger(ViewportAction.Undo))
        {
            Undo();
            _undoRepeat = RepeatDelay;
        }
        else if (Input.IsActive(ViewportAction.Undo, _input) && (_undoRepeat -= dt) <= 0f)
        {
            Undo();
            _undoRepeat = RepeatInterval;
        }
        if (ConsumeTrigger(ViewportAction.Redo))
        {
            Redo();
            _redoRepeat = RepeatDelay;
        }
        else if (Input.IsActive(ViewportAction.Redo, _input) && (_redoRepeat -= dt) <= 0f)
        {
            Redo();
            _redoRepeat = RepeatInterval;
        }
        // Minus / Plus: the landscape brush's radius, with the same press-then-repeat feel.
        if (ConsumeTrigger(ViewportAction.LandscapeBrushSmaller))
        {
            LandscapeTool.Radius = MathF.Max(32f, LandscapeTool.Radius / 1.25f);
            _brushRepeat = RepeatDelay;
        }
        else if (Input.IsActive(ViewportAction.LandscapeBrushSmaller, _input) && (_brushRepeat -= dt) <= 0f)
        {
            LandscapeTool.Radius = MathF.Max(32f, LandscapeTool.Radius / 1.25f);
            _brushRepeat = RepeatInterval;
        }
        if (ConsumeTrigger(ViewportAction.LandscapeBrushLarger))
        {
            LandscapeTool.Radius = MathF.Min(4096f, LandscapeTool.Radius * 1.25f);
            _brushRepeat = RepeatDelay;
        }
        else if (Input.IsActive(ViewportAction.LandscapeBrushLarger, _input) && (_brushRepeat -= dt) <= 0f)
        {
            LandscapeTool.Radius = MathF.Min(4096f, LandscapeTool.Radius * 1.25f);
            _brushRepeat = RepeatInterval;
        }

        Debug?.Update(dt);
        _input.EndFrame();
        Updated?.Invoke(dt);
    }

    /// <summary>True once per press of a one-shot action (e.g. <see cref="ViewportAction.Reframe"/>);
    /// consuming removes it. Read after <see cref="Update"/>.</summary>
    public bool ConsumeTrigger(ViewportAction action) => _triggers.Remove(action);

    internal void SetNavigationDragSuppressed(bool suppressed) => _navigation.DragSuppressed = suppressed;

    /// <summary>Stands the other scene tools down when navmesh edit mode turns on (and
    /// restores normal interaction when it turns off): entering turns the overlay on, ends a
    /// landscape stroke and a transform-gizmo drag, cancels a pending scene pick and clears
    /// the scene hover.</summary>
    internal void OnNavmeshEditModeChanged(bool active)
    {
        if (active)
        {
            if (!Options.ShowNavmesh) ApplyView(options => options with { ShowNavmesh = true });
            if (LandscapeTool.Kind != LandscapeToolKind.None)
            {
                EndLandscapeStroke();
                LandscapeTool.Kind = LandscapeToolKind.None;
            }
            EndGizmoDrag();
            _pendingSelect = null;
            _areaSelecting = false;
            _hoverChecked = false;
            if (Selection is not null && _hovered is not null) SetHovered(null);
        }
        else
        {
            _navigation.DragSuppressed = false;
            _hoverChecked = false;
            if (_hovered is not null) SetHovered(null);
        }
    }

    /// <summary>How long a held undo / redo must be held before repeats start, and how long
    /// a held undo / redo waits between repeats once repeating.</summary>
    private const float RepeatDelay = 0.35f;
    private const float RepeatInterval = 0.05f;
    private float _undoRepeat;
    private float _redoRepeat;
    private float _brushRepeat;

    /// <summary>The current keybinds as display rows (action label, keys) — what a host's
    /// on-screen guide shows. Reads the live input map, so rebinds show up.</summary>
    public IReadOnlyList<(string Action, string Keys)> Keybinds() => ViewportKeyNames.Guide(Input);

    // ---- selection ----

    private void UpdateSelection(SelectionSet selection, int viewportWidth, int viewportHeight)
    {
        var state = _input;
        if (!state.HasMouse) return;

        // Click-to-select: the Select action shares its button with the drag actions, so the
        // pick commits on release only when the pointer stayed put (a drag was navigation).
        // "Stayed put" is judged on the total travel while the button was down, not just the
        // net displacement: an orbit drag that happens to end where it started (a small
        // correction, a circling orbit) has a tiny net displacement but a large travel, and
        // committing the pick then would read the navigation gesture as a click on whatever
        // sits under the cursor — silently clearing the selection and the orbit anchor
        // mid-workflow, which throws every later orbit onto the camera's own target.
        if (_pendingSelect is { } pending)
        {
            _pendingSelectTravel += MathF.Abs(state.MouseDX) + MathF.Abs(state.MouseDY);
            if (!state.IsDown(pending.Button))
            {
                _pendingSelect = null;
                var travel = MathF.Abs(state.MouseX - pending.X) + MathF.Abs(state.MouseY - pending.Y);
                if (travel <= _selectionOptions.ClickThresholdPx &&
                    _pendingSelectTravel <= _selectionOptions.ClickThresholdPx * 4f)
                    CommitPick(selection, pending);
            }
        }
        else if (_triggers.Contains(ViewportAction.Select))
        {
            _pendingSelect = (PendingButton(Input, ViewportAction.Select), state.MouseX, state.MouseY, state.Modifiers,
                PickAt(state.MouseX, state.MouseY, viewportWidth, viewportHeight));
            _pendingSelectTravel = 0f;
        }

        // Rubber-band area selection: starts when the action activates, commits on release.
        bool areaActive = Input.IsActive(ViewportAction.SelectArea, state);
        if (areaActive && !_areaSelecting)
        {
            _areaSelecting = true;
            _areaStart = (state.MouseX, state.MouseY);
        }
        else if (!areaActive && _areaSelecting)
        {
            _areaSelecting = false;
            var travel = MathF.Abs(state.MouseX - _areaStart.X) + MathF.Abs(state.MouseY - _areaStart.Y);
            if (travel <= _selectionOptions.ClickThresholdPx)
            {
                // A Ctrl+click: the area action owns the button, so the click arrives here.
                // Pick the one object under the cursor (triangle-precise, the same pick
                // hover uses) and toggle it — the sphere-overlap area test would grab every
                // shape whose bounds cover the point.
                if (PickAt(state.MouseX, state.MouseY, viewportWidth, viewportHeight) is { } hit)
                    selection.Toggle(hit.Node.Id);
            }
            else
            {
                var picks = ViewportPicker.PickArea(Scene!, Camera, _areaStart, (state.MouseX, state.MouseY), viewportWidth, viewportHeight, _pickFilter, Options.ShowEditorMarkers, Options.ShowDisabledRefs, Options.ShowRoomBounds);
                var ids = picks.Select(p => p.Node.Id).Distinct().ToList();
                if (ids.Count > 0)
                {
                    if ((state.Modifiers & ViewportModifiers.Control) != 0)
                        foreach (var id in ids) selection.Add(id);
                    else
                        selection.Replace(ids);
                }
                else if ((state.Modifiers & ViewportModifiers.Control) == 0)
                    selection.Clear();
            }
        }
        else if (_areaSelecting && Debug is { } debug)
        {
            DrawAreaRectangle(debug, _areaStart, (state.MouseX, state.MouseY), viewportWidth, viewportHeight);
        }

        // Hover: only while no button is held (a drag is navigation, not pointing) and the
        // pointer actually moved. With a landscape tool engaged the pointer over the terrain
        // means the brush cursor, not pointing — the hover stands down and any highlight it
        // left is cleared for as long as the tool is up.
        if (LandscapeTool.Kind != LandscapeToolKind.None)
        {
            if (_hovered is { }) SetHovered(null);
            _hoverChecked = false;
        }
        else if (_selectionOptions.HoverEnabled && state.HeldButtons.Count == 0 &&
            (state.MouseDX != 0 || state.MouseDY != 0 || _hovered is null && !_hoverChecked))
        {
            _hoverChecked = true;
            SetHovered(PickAt(state.MouseX, state.MouseY, viewportWidth, viewportHeight)?.Node);
        }
    }

    /// <summary>The single pick a pointer position performs: the viewport's pick filter and
    /// view toggles, and the camera's pixel scale for edge-picked wireframe handles. Hover,
    /// click-to-select (which takes the pick at the press and commits it on release) and
    /// Ctrl+click all go through here, so what hovers is exactly what a click selects.</summary>
    private ViewportPick? PickAt(float x, float y, int viewportWidth, int viewportHeight) =>
        ViewportPicker.Pick(Scene!, RayAt(x, y, viewportWidth, viewportHeight), _pickFilter,
            Options.ShowEditorMarkers, Options.ShowDisabledRefs, PixelScaleAt(viewportHeight), Options.ShowRoomBounds);

    /// <summary>The rubber-band rectangle as four overlay lines, unprojected to a plane at
    /// the pivot's distance so it sits in the scene (the debug-draw feature draws it).</summary>
    private void DrawAreaRectangle(DebugDraw debug, (float X, float Y) from, (float X, float Y) to,
        int viewportWidth, int viewportHeight)
    {
        var eye = Camera.GetEyePosition();
        var depth = MathF.Max(Camera.Distance, 1000f);
        var color = _selectionOptions.AreaColor;

        Vector3 Corner(float x, float y)
        {
            var ray = RayAt(x, y, viewportWidth, viewportHeight);
            return eye + ray.Direction * depth;
        }

        var a = Corner(from.X, from.Y);
        var b = Corner(to.X, from.Y);
        var c = Corner(to.X, to.Y);
        var d = Corner(from.X, to.Y);
        debug.Line(a, b, color);
        debug.Line(b, c, color);
        debug.Line(c, d, color);
        debug.Line(d, a, color);
    }

    private void CommitPick(SelectionSet selection,
        (ViewportMouseButton Button, float X, float Y, ViewportModifiers Modifiers, ViewportPick? Pick) pending)
    {
        // The pick was taken at the press by PickAt — the same call hover makes — so the
        // click commits what the pointer was over when the button went down, not whatever a
        // (possibly orbited-while-held) view would return at the release.
        if (pending.Pick is { } hit)
        {
            if ((pending.Modifiers & ViewportModifiers.Control) != 0) selection.Toggle(hit.Node.Id);
            else selection.Replace([hit.Node.Id]);
            // A teleport marker click is navigation, not just selection: hand the link to
            // the host (which knows about cells) after the selection settles.
            if (hit.Node.Tag is TeleportLink link) TeleportMarkerActivated?.Invoke(link);
            // The selection becomes the orbit's anchor — but the camera does not move or
            // turn here. Every orbit drag then revolves rigidly around the pick (the
            // anchor persists across drags), so selecting is visually a no-op and the
            // camera then revolves around what was picked.
            _navigation.OrbitAnchor = SelectionPivot(selection);
        }
        else
        {
            if ((pending.Modifiers & ViewportModifiers.Control) == 0) selection.Clear();
            // An empty click clears the selection and with it the anchor: orbiting falls
            // back to the camera's own target.
            _navigation.OrbitAnchor = null;
        }
    }

    private Ray RayAt(float x, float y, int width, int height) =>
        ViewportPicker.RayFromScreen(Camera, x, y, width, height);

    /// <summary>The camera's world-per-pixel-per-depth factor, so the picker's edge-picked
    /// wireframe handles get a click tolerance in screen pixels.</summary>
    private float PixelScaleAt(int viewportHeight) =>
        ViewportPicker.PixelScale(Camera.FieldOfView, viewportHeight);

    private static ViewportMouseButton PendingButton(InputMap input, ViewportAction action)
    {
        foreach (var binding in input.Bindings(action))
            if (binding.IsButton) return binding.Button;
        return ViewportMouseButton.None;
    }

    private void SetHovered(SceneNode? node)
    {
        if (Selection is { } selection) selection.Hovered = node?.Id;
        if (!ReferenceEquals(_hovered, node))
        {
            _hovered = node;
            HoverChanged?.Invoke(node);
        }
    }

    /// <summary>Renders the frame with the session's camera. Call after <see cref="Update"/>.</summary>
    public void Render(int viewportWidth, int viewportHeight) =>
        _renderer.Render(Camera, viewportWidth, viewportHeight);

    // ---- swaps ----

    /// <summary>Replaces the input map's bindings (rebind hotkeys at runtime).</summary>
    public void ApplyInput(InputOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Input = options.Create();
    }

    /// <summary>Swaps the view options (re-tune the render settings — live). The session
    /// applies a changed record on the next frame; record equality is the change test.
    /// Configure with a <c>with</c> expression, e.g.
    /// <c>ApplyView(o => o with { Shadows = false })</c>.</summary>
    public void ApplyView(Func<ViewOptions, ViewOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        Options = configure(Options) ?? throw new ArgumentNullException(nameof(configure), "The configure function returned null.");
    }

    /// <summary>Sets the view options outright — the same record a later
    /// <see cref="ApplyView(Func{ViewOptions, ViewOptions})"/> takes.</summary>
    public void ApplyView(ViewOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Options = options;
    }

    /// <summary>Swaps the selection feature's options (re-tune colors, the pick filter,
    /// hover — live). Fails when the feature is off.</summary>
    public void ApplySelection(SelectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (Selection is null) throw new InvalidOperationException("The selection feature is off.");
        _selectionOptions = options;
        _pickFilter = options.IsSelectable;
        Selection.ApplyOptions(options);
    }

    private void OnCommandError(Exception exception)
    {
        // A failing command must not kill the render loop; the host logs via the event.
        CommandError?.Invoke(exception);
    }

    /// <summary>A posted command threw; called once per failure, on the GL thread.</summary>
    public event Action<Exception>? CommandError;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClearClipboard();
        Selection?.RestoreAll();
        _renderer.Overlays.Remove(_navmeshOverlay);
        if (Debug is { } debug) _renderer.Overlays.Remove(debug);
        if (_ownsRenderer) _renderer.Dispose();
    }
}
