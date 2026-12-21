using OpenTK.Mathematics;
using SkyRender.World;
using SkyRender.Viewport.Editing;
using SkyRender.Viewport.Host;
using SkyRender.Viewport.Input;
using SkyRender.Viewport.Landscape;
using SkyRender.Viewport.Selection;
using SkyRender.Viewport.Session;
using NVec3 = System.Numerics.Vector3;

namespace SkyRender.Viewport.Navmesh;

/// <summary>A navmesh's editable geometry changed: a viewport edit/undo/redo
/// (<see cref="ChangeSource.ViewportEdit"/>) or the echo of an external push
/// (<see cref="ChangeSource.ExternalUpdate"/>). Carries the complete new geometry.</summary>
public sealed record NavmeshChangedEvent(RecordKey Navmesh, NavmeshState State, ChangeSource Source);

/// <summary>The session's navmesh editing mode: selection of navmesh triangles/vertices/edges,
/// vertex dragging (grid-snap aware), topology operations and undo integration. The editor is
/// active only while <see cref="EditMode"/> is on; outside it the session's scene selection,
/// transform gizmo and landscape tool run normally. All edits are undoable through the
/// session's undo stack and raise <see cref="Changed"/> with the complete new state.</summary>
public sealed class NavmeshEditor
{
    private readonly ViewportSession _session;
    private bool _editMode;
    private RecordKey? _selectedNavmesh;
    private readonly HashSet<int> _selectedTriangles = [];
    private readonly List<int> _selectedVertices = [];
    private readonly List<NavmeshPick> _selectedEdges = [];
    private int? _tabTriangle;
    private NavmeshPick? _hovered;
    private bool _selectVertices = true;
    private bool _selectEdges = true;
    private bool _selectTriangles = true;

    private PendingPress? _pendingPress;
    private VertexDrag? _drag;

    private sealed record PendingPress(
        NavmeshPick? Pick, float StartX, float StartY, ViewportModifiers Modifiers,
        bool SuppressedNavigation, bool Area, bool AppliedOnPress);

    private sealed class VertexDrag
    {
        public required NavmeshDocument Document;
        public required List<(int Index, NVec3 Start)> Vertices;
        public required NavmeshState Before;
        public required int AnchorVertex;
        public required Ray LastRay;
        public NVec3 Offset;
        public bool Moved;
    }

    internal NavmeshEditor(ViewportSession session) => _session = session;

    /// <summary>Raised when a navmesh's editable geometry changed (viewport edit/undo/redo or
    /// external update). GL thread; the host API dispatches it to the host thread.</summary>
    public event Action<NavmeshChangedEvent>? Changed;

    /// <summary>Whether navmesh editing is active. Turning it on shows the navmesh overlay,
    /// ends any transform-gizmo/landscape stroke and stands down scene selection and the
    /// transform gizmo; turning it off restores normal scene interaction.</summary>
    public bool EditMode
    {
        get => _editMode;
        set
        {
            if (_editMode == value) return;
            if (!value)
            {
                EndDrag(commit: true);
                _pendingPress = null;
            }
            _editMode = value;
            if (!value) Hovered = null;
            _session.OnNavmeshEditModeChanged(value);
        }
    }

    /// <summary>The navmesh the current element selection belongs to, or null.</summary>
    public RecordKey? SelectedNavmesh => _selectedNavmesh;
    public IReadOnlySet<int> SelectedTriangles => _selectedTriangles;
    /// <summary>Selected vertex indices in selection order: the first entry is the merge
    /// anchor and Tab cycling keeps this pair order.</summary>
    public IReadOnlyList<int> SelectedVertices => _selectedVertices;
    /// <summary>Selected edges (deduplicated by shared vertex pair) in selection order.</summary>
    public IReadOnlyList<NavmeshPick> SelectedEdges => _selectedEdges;
    /// <summary>The first selected edge (the triangle and edge slot of an edge click), or null.</summary>
    public NavmeshPick? SelectedEdge => _selectedEdges.Count > 0 ? _selectedEdges[0] : null;

    /// <summary>Whether clicks and rectangle selection may pick vertices.</summary>
    public bool SelectVertices
    {
        get => _selectVertices;
        set => _selectVertices = value;
    }

    /// <summary>Whether clicks and rectangle selection may pick edges.</summary>
    public bool SelectEdges
    {
        get => _selectEdges;
        set => _selectEdges = value;
    }

    /// <summary>Whether clicks and rectangle selection may pick triangles.</summary>
    public bool SelectTriangles
    {
        get => _selectTriangles;
        set => _selectTriangles = value;
    }

    /// <summary>The navmesh element currently under the pointer while edit mode is on.</summary>
    public NavmeshPick? Hovered
    {
        get => _hovered;
        private set => _hovered = value;
    }

    /// <summary>The screen rectangle of an in-progress Ctrl+drag box selection, or null.
    /// Coordinates are control-relative pixels; the overlay draws the four edges while it is
    /// set.</summary>
    public (float FromX, float FromY, float ToX, float ToY)? AreaSelectionRectangle =>
        _pendingPress is { Area: true } pending && _session.InputState.HasMouse
            ? (pending.StartX, pending.StartY, _session.InputState.MouseX, _session.InputState.MouseY)
            : null;

    /// <summary>Starts or ends grid-snap-aware vertex interaction for a frame; called by the
    /// session before navigation.</summary>
    public void Update(int viewportWidth, int viewportHeight)
    {
        if (!_editMode)
        {
            Hovered = null;
            return;
        }
        if (!_session.Options.ShowNavmesh || _session.LandscapeTool.Kind != LandscapeToolKind.None)
        {
            EditMode = false;
            return;
        }

        ClampSelection();
        var state = _session.InputState;
        if (_pendingPress is null && _drag is null)
            ProcessTriggers(state, viewportWidth, viewportHeight);
        if (!state.HasMouse)
        {
            Hovered = null;
            return;
        }

        // Finish a press in flight.
        if (_pendingPress is { } pending)
        {
            if (pending.Area)
            {
                bool areaStillDown = state.IsDown(PendingButton(_session.Input, ViewportAction.SelectArea));
                if (!areaStillDown)
                {
                    float areaTravel = MathF.Abs(state.MouseX - pending.StartX) + MathF.Abs(state.MouseY - pending.StartY);
                    if (areaTravel <= 6f)
                        ApplyClick(PickAt(state.MouseX, state.MouseY, viewportWidth, viewportHeight), pending.Modifiers);
                    else
                        ApplyAreaSelection(pending.StartX, pending.StartY, state.MouseX, state.MouseY,
                            viewportWidth, viewportHeight);
                    if (pending.SuppressedNavigation) _session.SetNavigationDragSuppressed(false);
                    _pendingPress = null;
                }
                Hovered = null;
                return;
            }

            if (_drag is { } drag)
                UpdateDrag(drag, state, viewportWidth, viewportHeight);

            bool stillDown = state.IsDown(PendingButton(_session.Input, ViewportAction.Select));
            if (!stillDown)
            {
                if (_drag is { } activeDrag)
                {
                    EndDrag(commit: true);
                }
                else if (!pending.AppliedOnPress)
                {
                    float travel = MathF.Abs(state.MouseX - pending.StartX) + MathF.Abs(state.MouseY - pending.StartY);
                    if (travel <= 6f) ApplyClick(pending.Pick, pending.Modifiers);
                }
                if (pending.SuppressedNavigation) _session.SetNavigationDragSuppressed(false);
                _pendingPress = null;
            }
            if (_drag is null && _pendingPress is { } stillPending)
            {
                // No drag (edge/empty press): update hover only when free.
                if (stillPending.Pick is null)
                    Hovered = PickAt(state.MouseX, state.MouseY, viewportWidth, viewportHeight);
            }
            return;
        }

        var left = PendingButton(_session.Input, ViewportAction.Select);

        // Ctrl+Left: rubber-band area selection (a clean release toggles the clicked element).
        if (state.HeldButtons.Contains(left) && _session.ConsumeTrigger(ViewportAction.SelectArea))
        {
            _pendingPress = new PendingPress(null, state.MouseX, state.MouseY, state.Modifiers,
                SuppressedNavigation: true, Area: true, AppliedOnPress: false);
            _session.SetNavigationDragSuppressed(true);
            Hovered = null;
            return;
        }

        // A fresh press on the Select button.
        if (state.HeldButtons.Contains(left) && _session.ConsumeTrigger(ViewportAction.Select))
        {
            var pick = PickAt(state.MouseX, state.MouseY, viewportWidth, viewportHeight);
            if (pick is null)
            {
                // Empty space: let navigation orbit/pan; a clean release clears the selection.
                _pendingPress = new PendingPress(null, state.MouseX, state.MouseY, state.Modifiers,
                    SuppressedNavigation: false, Area: false, AppliedOnPress: false);
                return;
            }
            _session.SetNavigationDragSuppressed(true);
            bool control = state.Modifiers.HasFlag(ViewportModifiers.Control);
            if (pick.Value.Kind == NavmeshElementKind.Vertex)
            {
                bool alreadySelected = SelectedNavmesh == pick.Value.Navmesh && _selectedVertices.Contains(pick.Value.Vertex);
                if (control)
                {
                    ApplyClick(pick, state.Modifiers);
                }
                else if (alreadySelected)
                {
                    // Dragging one of a multi-vertex selection keeps the vertices and drops
                    // the other element kinds so the drag owns one clean selection.
                    _selectedTriangles.Clear();
                    _selectedEdges.Clear();
                }
                else
                {
                    ApplyClick(pick, ViewportModifiers.None);
                }

                bool nowSelected = SelectedNavmesh == pick.Value.Navmesh && _selectedVertices.Contains(pick.Value.Vertex);
                if (nowSelected && _session.Navmesh.Find(pick.Value.Navmesh) is { } doc)
                {
                    var indices = CollectSelectedVertices(doc, pick.Value);
                    if (indices.Count == 0) indices.Add(pick.Value.Vertex);
                    StartDrag(doc, indices, pick.Value.Vertex, state, viewportWidth, viewportHeight);
                }
                _pendingPress = new PendingPress(pick, state.MouseX, state.MouseY, state.Modifiers,
                    SuppressedNavigation: true, Area: false, AppliedOnPress: true);
            }
            else if (pick.Value.Kind == NavmeshElementKind.Triangle)
            {
                bool alreadySelected = SelectedNavmesh == pick.Value.Navmesh &&
                                       _selectedTriangles.Contains(pick.Value.Triangle);
                if (control)
                {
                    ApplyClick(pick, state.Modifiers);
                }
                else if (!alreadySelected)
                {
                    ApplyClick(pick, ViewportModifiers.None);
                }

                bool nowSelected = SelectedNavmesh == pick.Value.Navmesh &&
                                   _selectedTriangles.Contains(pick.Value.Triangle);
                if (!control && nowSelected && _session.Navmesh.Find(pick.Value.Navmesh) is { } doc &&
                    doc.IsLive(pick.Value.Triangle))
                {
                    var indices = CollectSelectedVertices(doc, pick.Value);
                    if (indices.Count > 0)
                    {
                        int anchor = doc.Triangles[pick.Value.Triangle].Vertex0;
                        StartDrag(doc, indices, anchor, state, viewportWidth, viewportHeight);
                    }
                }
                _pendingPress = new PendingPress(pick, state.MouseX, state.MouseY, state.Modifiers,
                    SuppressedNavigation: true, Area: false, AppliedOnPress: true);
            }
            else
            {
                _pendingPress = new PendingPress(pick, state.MouseX, state.MouseY, state.Modifiers,
                    SuppressedNavigation: true, Area: false, AppliedOnPress: false);
            }
            Hovered = pick;
            return;
        }

        // Hover while no button is held.
        if (state.HeldButtons.Count == 0)
            Hovered = PickAt(state.MouseX, state.MouseY, viewportWidth, viewportHeight);
        else
            Hovered = null;
    }

    private void ProcessTriggers(ViewportInputState state, int viewportWidth, int viewportHeight)
    {
        if (_session.ConsumeTrigger(ViewportAction.NavmeshSplitEdge)) SplitEdgeAtCursor();
        if (_session.ConsumeTrigger(ViewportAction.NavmeshCreateTriangle)) CreateTriangleFromSelectedVertices();
        if (_session.ConsumeTrigger(ViewportAction.NavmeshAddVertex) && state.HasMouse)
            AddVertexAtCursor(state.MouseX, state.MouseY, viewportWidth, viewportHeight);
        if (_session.ConsumeTrigger(ViewportAction.NavmeshRemoveVertex)) RemoveSelectedFreeVertices();
        if (_session.ConsumeTrigger(ViewportAction.NavmeshMergeVertices)) MergeSelectedVertices();
        if (_session.ConsumeTrigger(ViewportAction.NavmeshCycleVertices)) CycleSelectedVertices();
        if (_session.ConsumeTrigger(ViewportAction.NavmeshTogglePreferred)) ToggleSelectedFlag(NavmeshTriangleFlags.Preferred);
        if (_session.ConsumeTrigger(ViewportAction.NavmeshToggleWater)) ToggleSelectedFlag(NavmeshTriangleFlags.Water);
    }

    private NavmeshPick? PickAt(float x, float y, int width, int height) =>
        NavmeshPicker.Pick(_session.Navmesh, _session.Camera, x, y, width, height,
            includeVertices: SelectVertices, includeEdges: SelectEdges, includeTriangles: SelectTriangles);

    private static ViewportMouseButton PendingButton(InputMap input, ViewportAction action)
    {
        foreach (var binding in input.Bindings(action))
            if (binding.IsButton) return binding.Button;
        return ViewportMouseButton.None;
    }

    // ---- selection ----

    private void ApplyClick(NavmeshPick? pick, ViewportModifiers modifiers)
    {
        bool additive = modifiers.HasFlag(ViewportModifiers.Control);
        if (pick is null)
        {
            if (!additive) ClearSelection();
            return;
        }
        var p = pick.Value;
        if (additive)
        {
            if (_selectedNavmesh != p.Navmesh)
            {
                ClearSelection();
                _selectedNavmesh = p.Navmesh;
            }
        }
        else
        {
            ClearSelection();
            _selectedNavmesh = p.Navmesh;
        }
        switch (p.Kind)
        {
            case NavmeshElementKind.Vertex:
                if (additive)
                {
                    int existing = _selectedVertices.IndexOf(p.Vertex);
                    if (existing >= 0) _selectedVertices.RemoveAt(existing);
                    else _selectedVertices.Add(p.Vertex);
                }
                else
                {
                    _selectedVertices.Add(p.Vertex);
                }
                break;
            case NavmeshElementKind.Edge:
                if (additive) ToggleEdge(p);
                else _selectedEdges.Add(p);
                break;
            case NavmeshElementKind.Triangle:
                if (additive)
                {
                    if (!_selectedTriangles.Remove(p.Triangle)) _selectedTriangles.Add(p.Triangle);
                }
                else
                {
                    _selectedTriangles.Add(p.Triangle);
                }
                break;
        }
        _tabTriangle = null;
        ClampSelection();
    }

    private void ToggleEdge(NavmeshPick pick)
    {
        if (_selectedNavmesh is not { } key || _session.Navmesh.Find(key) is not { } doc)
        {
            _selectedEdges.Add(pick);
            return;
        }
        var targetKey = EdgeKey(doc, pick);
        if (targetKey is not null)
        {
            int existing = _selectedEdges.FindIndex(e => EdgeKey(doc, e) == targetKey);
            if (existing >= 0)
            {
                _selectedEdges.RemoveAt(existing);
                return;
            }
        }
        _selectedEdges.Add(pick);
    }

    private static (int Low, int High)? EdgeKey(NavmeshDocument doc, NavmeshPick pick)
    {
        if (pick.Kind != NavmeshElementKind.Edge || !doc.IsLive(pick.Triangle) ||
            pick.Edge is < 0 or >= NavmeshTopology.EdgeCount)
            return null;
        var (a, b) = NavmeshTopology.EdgeVertices(doc.Triangles[pick.Triangle], pick.Edge);
        if (a == b) return null;
        return a < b ? (a, b) : (b, a);
    }

    private void ApplyAreaSelection(float fromX, float fromY, float toX, float toY,
        int viewportWidth, int viewportHeight)
    {
        RecordKey? only = _selectedNavmesh is { } key && _session.Navmesh.Find(key) is not null ? key : null;
        var area = NavmeshPicker.PickArea(_session.Navmesh, _session.Camera, fromX, fromY, toX, toY,
            viewportWidth, viewportHeight,
            includeVertices: SelectVertices, includeEdges: SelectEdges, includeTriangles: SelectTriangles,
            onlyNavmesh: only);
        ClearSelection();
        if (area is null || area.Count == 0) return;
        _selectedNavmesh = area.Navmesh;
        _selectedVertices.AddRange(area.Vertices);
        _selectedTriangles.UnionWith(area.Triangles);
        _selectedEdges.AddRange(area.Edges);
        ClampSelection();
    }

    public void ClearSelection()
    {
        _selectedNavmesh = null;
        _selectedTriangles.Clear();
        _selectedVertices.Clear();
        _selectedEdges.Clear();
        _tabTriangle = null;
    }

    /// <summary>Drops selection entries that no longer exist (deleted triangles, removed
    /// vertices, an unregistered navmesh).</summary>
    private void ClampSelection()
    {
        if (_selectedNavmesh is not { } key || _session.Navmesh.Find(key) is not { } doc)
        {
            if (_selectedNavmesh is not null) ClearSelection();
            return;
        }
        _selectedTriangles.RemoveWhere(i => !doc.IsLive(i));
        _selectedVertices.RemoveAll(i => i < 0 || i >= doc.Vertices.Count);
        _selectedEdges.RemoveAll(edge =>
            edge.Navmesh != key || !doc.IsLive(edge.Triangle) ||
            edge.Edge is < 0 or >= NavmeshTopology.EdgeCount);
        if (_selectedVertices.Count != 2) _tabTriangle = null;
        if (_selectedTriangles.Count == 0 && _selectedVertices.Count == 0 && _selectedEdges.Count == 0)
        {
            _selectedNavmesh = null;
            _tabTriangle = null;
        }
    }

    // ---- dragging ----

    private List<int> CollectSelectedVertices(NavmeshDocument doc, NavmeshPick pick)
    {
        var result = new List<int>();
        var seen = new HashSet<int>();

        void Add(int index)
        {
            if (index < 0 || index >= doc.Vertices.Count || !seen.Add(index)) return;
            result.Add(index);
        }

        if (SelectedNavmesh == doc.Key)
        {
            foreach (int vertex in _selectedVertices) Add(vertex);
            foreach (int triangle in _selectedTriangles.OrderBy(i => i))
            {
                if (!doc.IsLive(triangle)) continue;
                var t = doc.Triangles[triangle];
                Add(t.Vertex0);
                Add(t.Vertex1);
                Add(t.Vertex2);
            }
            foreach (var edge in _selectedEdges)
            {
                if (edge.Navmesh != doc.Key || !doc.IsLive(edge.Triangle) ||
                    edge.Edge is < 0 or >= NavmeshTopology.EdgeCount)
                    continue;
                var (a, b) = NavmeshTopology.EdgeVertices(doc.Triangles[edge.Triangle], edge.Edge);
                Add(a);
                Add(b);
            }
        }
        else
        {
            switch (pick.Kind)
            {
                case NavmeshElementKind.Vertex:
                    Add(pick.Vertex);
                    break;
                case NavmeshElementKind.Edge when doc.IsLive(pick.Triangle) &&
                    pick.Edge is >= 0 and < NavmeshTopology.EdgeCount:
                    var (a, b) = NavmeshTopology.EdgeVertices(doc.Triangles[pick.Triangle], pick.Edge);
                    Add(a);
                    Add(b);
                    break;
                case NavmeshElementKind.Triangle when doc.IsLive(pick.Triangle):
                    var t = doc.Triangles[pick.Triangle];
                    Add(t.Vertex0);
                    Add(t.Vertex1);
                    Add(t.Vertex2);
                    break;
            }
        }
        return result;
    }

    private void StartDrag(NavmeshDocument doc, List<int> vertexIndices, int anchorVertex,
        ViewportInputState state, int viewportWidth, int viewportHeight)
    {
        if (anchorVertex < 0 || anchorVertex >= doc.Vertices.Count) return;
        var ray = ViewportPicker.RayFromScreen(_session.Camera, state.MouseX, state.MouseY, viewportWidth, viewportHeight);
        var vertices = vertexIndices.Distinct()
            .Where(i => i >= 0 && i < doc.Vertices.Count)
            .Select(i => (Index: i, Start: doc.Vertices[i]))
            .ToList();
        if (vertices.Count == 0) return;
        _drag = new VertexDrag
        {
            Document = doc,
            Vertices = vertices,
            Before = doc.Snapshot(),
            AnchorVertex = anchorVertex,
            LastRay = ray,
        };
    }

    private NVec3? HeldAxis(ViewportInputState state)
    {
        if (_session.Input.IsActive(ViewportAction.NavmeshAxisZ, state)) return new NVec3(0, 0, 1);
        if (_session.Input.IsActive(ViewportAction.NavmeshAxisY, state)) return new NVec3(0, 1, 0);
        if (_session.Input.IsActive(ViewportAction.NavmeshAxisX, state)) return new NVec3(1, 0, 0);
        return null;
    }

    private void UpdateDrag(VertexDrag drag, ViewportInputState state, int viewportWidth, int viewportHeight)
    {
        if (!ReferenceEquals(_session.Navmesh.Find(drag.Document.Key), drag.Document) ||
            drag.AnchorVertex < 0 || drag.AnchorVertex >= drag.Document.Vertices.Count)
        {
            EndDrag(commit: false);
            return;
        }
        var ray = ViewportPicker.RayFromScreen(_session.Camera, state.MouseX, state.MouseY, viewportWidth, viewportHeight);
        var axis = HeldAxis(state);
        var anchor = drag.Document.Vertices[drag.AnchorVertex];
        NVec3 step;
        if (axis is { } worldAxis)
        {
            // Constrain to a world axis: project the last and current pointer rays onto the
            // line through the anchor's current position parallel to that axis. Taking the
            // per-frame difference keeps the accumulated position when the constraint changes.
            var axisMesh = ReferencePlacement.ToMeshSpace(worldAxis);
            var anchorMesh = ReferencePlacement.ToMeshSpace(anchor);
            var previousPoint = TransformGizmo.ClosestPointOnAxis(drag.LastRay, anchorMesh, axisMesh);
            var currentPoint = TransformGizmo.ClosestPointOnAxis(ray, anchorMesh, axisMesh);
            var previousWorld = ReferencePlacement.ToWorldSpace(previousPoint);
            var currentWorld = ReferencePlacement.ToWorldSpace(currentPoint);
            float amount = NVec3.Dot(currentWorld - previousWorld, worldAxis);
            step = worldAxis * amount;
        }
        else
        {
            // Free movement follows the pointer in a horizontal plane through the anchor's
            // current Z, so a previous vertical move is kept and XY dragging continues there.
            var normal = new NVec3(0, 0, 1);
            if (!TryWorldRay(ray, out var origin, out var direction) ||
                !TryWorldRay(drag.LastRay, out var previousOrigin, out var previousDirection) ||
                !RayPlane(origin, direction, anchor, normal, out var currentHit) ||
                !RayPlane(previousOrigin, previousDirection, anchor, normal, out var previousHit))
                return;
            step = currentHit - previousHit;
            step.Z = 0f;
        }
        drag.Offset += step;
        var offset = drag.Offset;
        if (_session.Gizmo.GridSnapEnabled && _session.Gizmo.GridSnapStep > 0f)
        {
            float snap = _session.Gizmo.GridSnapStep;
            offset = new NVec3(
                MathF.Round(offset.X / snap, MidpointRounding.AwayFromZero) * snap,
                MathF.Round(offset.Y / snap, MidpointRounding.AwayFromZero) * snap,
                MathF.Round(offset.Z / snap, MidpointRounding.AwayFromZero) * snap);
        }
        var vertices = drag.Document.MutableVertices;
        bool moved = false;
        foreach (var (index, start) in drag.Vertices)
        {
            if (index < 0 || index >= vertices.Count) continue;
            var position = start + offset;
            if (vertices[index] != position)
            {
                vertices[index] = position;
                moved = true;
            }
        }
        drag.Moved |= moved;
        drag.LastRay = ray;
    }

    private static bool TryWorldRay(Ray ray, out NVec3 origin, out NVec3 direction)
    {
        origin = ReferencePlacement.ToWorldSpace(new Vector3(ray.Origin.X, ray.Origin.Y, ray.Origin.Z));
        direction = ReferencePlacement.ToWorldSpace(new Vector3(ray.Direction.X, ray.Direction.Y, ray.Direction.Z));
        if (direction.LengthSquared() < 1e-10f)
        {
            direction = default;
            return false;
        }
        direction = NVec3.Normalize(direction);
        return true;
    }

    private void EndDrag(bool commit)
    {
        if (_drag is not { } drag) return;
        _drag = null;
        _session.SetNavigationDragSuppressed(false);
        bool docAlive = ReferenceEquals(_session.Navmesh.Find(drag.Document.Key), drag.Document);
        if (!commit || !drag.Moved || !docAlive) return;
        Commit(drag.Document, drag.Before, drag.Vertices.Count == 1 ? "Move navmesh vertex" : "Move navmesh vertices");
    }

    private static bool RayPlane(NVec3 origin, NVec3 direction, NVec3 planePoint, NVec3 normal, out NVec3 hit)
    {
        hit = default;
        float denom = NVec3.Dot(direction, normal);
        if (MathF.Abs(denom) < 1e-6f) return false;
        float t = NVec3.Dot(planePoint - origin, normal) / denom;
        if (t < 0f) return false;
        hit = origin + direction * t;
        return true;
    }

    // ---- operations ----

    private bool TryActiveDocument(out NavmeshDocument document)
    {
        document = null!;
        if (_selectedNavmesh is not { } key || _session.Navmesh.Find(key) is not { } doc) return false;
        document = doc;
        return true;
    }

    /// <summary>Deletes the selected live triangles (sets their Deleted flag, keeping their
    /// indices stable for door/edge references). Undoable.</summary>
    public bool DeleteSelectedTriangles()
    {
        if (!TryActiveDocument(out var doc) || _selectedTriangles.Count == 0) return false;
        var before = doc.Snapshot();
        if (NavmeshTopology.DeleteTriangles(doc, _selectedTriangles) == 0) return false;
        bool changed = Commit(doc, before, _selectedTriangles.Count == 1 ? "Delete navmesh triangle" : "Delete navmesh triangles");
        ClampSelection();
        return changed;
    }

    /// <summary>Toggles Preferred or Water on the selected live triangles. Undoable.</summary>
    public bool ToggleSelectedFlag(NavmeshTriangleFlags flag)
    {
        if (!TryActiveDocument(out var doc) || _selectedTriangles.Count == 0) return false;
        var before = doc.Snapshot();
        if (NavmeshTopology.ToggleFlag(doc, _selectedTriangles, flag) == 0) return false;
        return Commit(doc, before, flag == NavmeshTriangleFlags.Water ? "Toggle navmesh water" : "Toggle navmesh preferred");
    }

    /// <summary>Splits the selected edge, or the edge under the pointer, at the picked point
    /// (midpoint when the edge was clicked). Undoable.</summary>
    public bool SplitEdgeAtCursor()
    {
        if (SelectedEdgeTarget() is not { } target) return false;
        var doc = target.Document;
        var before = doc.Snapshot();
        var point = target.Point;
        if (NavmeshTopology.SplitEdge(doc, target.Triangle, target.Edge, point) is null) return false;
        bool changed = Commit(doc, before, "Split navmesh edge");
        ClampSelection();
        return changed;
    }

    private (NavmeshDocument Document, int Triangle, int Edge, NVec3? Point)? SelectedEdgeTarget()
    {
        if (_selectedEdges.Count > 0 && _session.Navmesh.Find(_selectedEdges[0].Navmesh) is { } selectedDoc)
        {
            var selected = _selectedEdges[0];
            NVec3? point = null;
            if (_hovered is { Kind: NavmeshElementKind.Edge } hover && hover.Navmesh == selected.Navmesh)
            {
                var hoverKey = EdgeKey(selectedDoc, hover);
                if (hoverKey is not null && _selectedEdges.Any(e => EdgeKey(selectedDoc, e) == hoverKey))
                    point = hover.WorldPoint;
            }
            return (selectedDoc, selected.Triangle, selected.Edge, point);
        }
        if (_hovered is { Kind: NavmeshElementKind.Edge } hovered &&
            _session.Navmesh.Find(hovered.Navmesh) is { } hoveredDoc)
            return (hoveredDoc, hovered.Triangle, hovered.Edge, hovered.WorldPoint);
        return null;
    }

    /// <summary>Creates a triangle from the three selected vertices (wound upward, default
    /// flags, links/overlaps recomputed) and selects it. Undoable.</summary>
    public bool CreateTriangleFromSelectedVertices()
    {
        if (!TryActiveDocument(out var doc) || _selectedVertices.Count != 3) return false;
        var verts = _selectedVertices.ToList();
        var before = doc.Snapshot();
        int? created = NavmeshTopology.CreateTriangle(doc, verts[0], verts[1], verts[2]);
        if (created is null) return false;
        bool changed = Commit(doc, before, "Create navmesh triangle");
        _selectedVertices.Clear();
        _selectedEdges.Clear();
        _selectedTriangles.Clear();
        _selectedTriangles.Add(created.Value);
        _tabTriangle = null;
        return changed;
    }

    /// <summary>Merges the ordered selected vertices onto the first-selected vertex, removing
    /// the others, compacting/remapping and deleting collapsed triangles. The anchor stays
    /// selected. Undoable.</summary>
    public bool MergeSelectedVertices()
    {
        if (!TryActiveDocument(out var doc) || _selectedVertices.Count < 2) return false;
        var ordered = _selectedVertices.ToList();
        var before = doc.Snapshot();
        int? anchor = NavmeshTopology.MergeVertices(doc, ordered);
        if (anchor is null) return false;
        bool changed = Commit(doc, before, "Merge navmesh vertices");
        _selectedNavmesh = doc.Key;
        _selectedVertices.Clear();
        _selectedVertices.Add(anchor.Value);
        _selectedTriangles.Clear();
        _selectedEdges.Clear();
        _tabTriangle = null;
        ClampSelection();
        return changed;
    }

    /// <summary>Tab cycling: with exactly two selected vertices, rotates the selected pair
    /// through the triangle containing them <c>(A,B) → (B,C) → (C,A)</c>, remembering the same
    /// triangle across repeated presses.</summary>
    public bool CycleSelectedVertices()
    {
        if (_selectedVertices.Count != 2 || _selectedNavmesh is not { } key ||
            _session.Navmesh.Find(key) is not { } doc)
            return false;
        int first = _selectedVertices[0];
        int second = _selectedVertices[1];
        int triangle = FindTriangleContainingPair(doc, first, second);
        if (triangle < 0) return false;
        var t = doc.Triangles[triangle];
        int third = t.Vertex0 != first && t.Vertex0 != second ? t.Vertex0
            : t.Vertex1 != first && t.Vertex1 != second ? t.Vertex1
            : t.Vertex2;
        if (third == first || third == second) return false;
        _selectedVertices.Clear();
        _selectedVertices.Add(second);
        _selectedVertices.Add(third);
        _tabTriangle = triangle;
        ClampSelection();
        return true;
    }

    private int FindTriangleContainingPair(NavmeshDocument doc, int first, int second)
    {
        if (_tabTriangle is { } cached && ContainsPair(doc, cached, first, second)) return cached;
        if (_hovered is { Kind: NavmeshElementKind.Triangle } hover &&
            hover.Navmesh == doc.Key && ContainsPair(doc, hover.Triangle, first, second))
            return hover.Triangle;
        foreach (int selected in _selectedTriangles.OrderBy(i => i))
            if (ContainsPair(doc, selected, first, second)) return selected;
        for (int i = 0; i < doc.Triangles.Count; i++)
            if (ContainsPair(doc, i, first, second)) return i;
        return -1;
    }

    private static bool ContainsPair(NavmeshDocument doc, int triangle, int first, int second)
    {
        if (!doc.IsLive(triangle) || first == second) return false;
        var t = doc.Triangles[triangle];
        int count = 0;
        for (int slot = 0; slot < 3; slot++)
        {
            int v = t.Vertex(slot);
            if (v == first || v == second) count++;
        }
        return count >= 2;
    }

    /// <summary>F's context action: snaps selected vertices to the nearest surface below them
    /// when any are selected; otherwise flood-selects the connected triangle component of
    /// the selected (or hovered) triangle.</summary>
    public bool SnapToGroundOrSelectConnected()
    {
        if (_selectedVertices.Count > 0) return SnapSelectedVerticesToGround();
        return SelectConnectedTriangles();
    }

    /// <summary>Snaps every selected vertex straight down to the nearest surface (terrain or
    /// pickable non-marker/non-effect/non-water scene geometry). Undoable.</summary>
    public bool SnapSelectedVerticesToGround()
    {
        if (!TryActiveDocument(out var doc) || _selectedVertices.Count == 0) return false;
        var before = doc.Snapshot();
        var vertices = doc.MutableVertices;
        bool changed = false;
        foreach (int index in _selectedVertices.Distinct())
        {
            if (index < 0 || index >= vertices.Count) continue;
            var start = vertices[index];
            var origin = ReferencePlacement.ToMeshSpace(start + new NVec3(0, 0, 0.5f));
            var down = ReferencePlacement.ToMeshSpace(new NVec3(0, 0, -1f));
            var ray = new Selection.Ray(origin, down);
            if (!TryRaycastSurface(ray, _session.ViewportHeight, out var hit, out _)) continue;
            if (hit != start)
            {
                vertices[index] = hit;
                changed = true;
            }
        }
        if (!changed) return false;
        bool committed = Commit(doc, before,
            _selectedVertices.Count == 1 ? "Snap navmesh vertex to ground" : "Snap navmesh vertices to ground");
        ClampSelection();
        return committed;
    }

    /// <summary>Flood-selects every live triangle connected by shared edges to the selected
    /// triangles, or to the hovered triangle when none are selected.</summary>
    public bool SelectConnectedTriangles()
    {
        NavmeshDocument? doc = null;
        List<int>? seeds = null;
        if (_selectedTriangles.Count > 0 && TryActiveDocument(out var selectedDoc))
        {
            var live = _selectedTriangles.Where(selectedDoc.IsLive).ToList();
            if (live.Count > 0)
            {
                doc = selectedDoc;
                seeds = live;
            }
        }
        if (doc is null && _hovered is { Kind: NavmeshElementKind.Triangle } hover &&
            _session.Navmesh.Find(hover.Navmesh) is { } hoverDoc && hoverDoc.IsLive(hover.Triangle))
        {
            doc = hoverDoc;
            seeds = [hover.Triangle];
        }
        if (doc is null || seeds is null) return false;
        var component = NavmeshTopology.ConnectedTriangles(doc, seeds);
        if (component.Count == 0) return false;
        _selectedNavmesh = doc.Key;
        _selectedTriangles.Clear();
        _selectedTriangles.UnionWith(component);
        _selectedVertices.Clear();
        _selectedEdges.Clear();
        _tabTriangle = null;
        return true;
    }

    /// <summary>Adds a free vertex at the cursor: the nearest non-marker/non-effect/non-water
    /// scene surface or terrain under the pointer, falling back to the horizontal plane through
    /// the camera target. The target navmesh is the selected one, else the one under the
    /// pointer, else the only loaded one. The new vertex becomes selected. Undoable.</summary>
    public bool AddVertexAtCursor(float mouseX, float mouseY, int viewportWidth, int viewportHeight)
    {
        NavmeshDocument? doc = null;
        if (_selectedNavmesh is { } selectedKey) doc = _session.Navmesh.Find(selectedKey);
        var pick = NavmeshPicker.Pick(_session.Navmesh, _session.Camera, mouseX, mouseY, viewportWidth, viewportHeight);
        doc ??= pick is { } p ? _session.Navmesh.Find(p.Navmesh) : null;
        if (doc is null)
        {
            using var enumerator = _session.Navmesh.Documents.GetEnumerator();
            if (enumerator.MoveNext()) doc = enumerator.Current;
            if (doc is not null && enumerator.MoveNext()) doc = null;
        }
        if (doc is null) return false;

        var ray = ViewportPicker.RayFromScreen(_session.Camera, mouseX, mouseY, viewportWidth, viewportHeight);
        if (!TryWorldPointOnSceneOrTargetPlane(ray, viewportHeight, out var point)) return false;

        var before = doc.Snapshot();
        int vertex = NavmeshTopology.AddFreeVertex(doc, point);
        bool changed = Commit(doc, before, "Add navmesh vertex");
        _selectedNavmesh = doc.Key;
        _selectedTriangles.Clear();
        _selectedEdges.Clear();
        _selectedVertices.Clear();
        _selectedVertices.Add(vertex);
        _tabTriangle = null;
        return changed;
    }

    private bool TryWorldPointOnSceneOrTargetPlane(SkyRender.Viewport.Selection.Ray ray, int viewportHeight, out NVec3 worldPoint)
    {
        if (TryRaycastSurface(ray, viewportHeight, out worldPoint, out _)) return true;
        var origin = ReferencePlacement.ToWorldSpace(new OpenTK.Mathematics.Vector3(ray.Origin.X, ray.Origin.Y, ray.Origin.Z));
        var dir = ReferencePlacement.ToWorldSpace(new OpenTK.Mathematics.Vector3(ray.Direction.X, ray.Direction.Y, ray.Direction.Z));
        if (dir.LengthSquared() < 1e-10f) return false;
        dir = NVec3.Normalize(dir);
        var target = ReferencePlacement.ToWorldSpace(new OpenTK.Mathematics.Vector3(
            _session.Camera.Target.X, _session.Camera.Target.Y, _session.Camera.Target.Z));
        if (MathF.Abs(dir.Z) < 1e-5f)
        {
            worldPoint = target;
            return true;
        }
        float t = (target.Z - origin.Z) / dir.Z;
        worldPoint = t <= 0f ? target : origin + dir * t;
        return true;
    }

    private bool TryRaycastSurface(Selection.Ray ray, int viewportHeight, out NVec3 worldPoint, out float distance)
    {
        worldPoint = default;
        distance = float.MaxValue;
        bool hit = false;
        if (_session.Scene is { } scene)
        {
            float pixelScale = ViewportPicker.PixelScale(_session.Camera.FieldOfView, Math.Max(viewportHeight, 1));
            var pick = ViewportPicker.PickSurface(scene, ray, _session.Options.ShowDisabledRefs, pixelScale);
            if (pick is not null)
            {
                worldPoint = ReferencePlacement.ToWorldSpace(pick.Point);
                distance = pick.Distance;
                hit = true;
            }
        }
        if (LandscapePicking.RayTerrain(_session.Landscape, ray) is { } terrain &&
            (!hit || terrain.Distance < distance))
        {
            worldPoint = terrain.WorldPoint;
            distance = terrain.Distance;
            hit = true;
        }
        return hit;
    }

    /// <summary>Removes the selected vertices that no triangle references (compacting and
    /// remapping the vertex list). Vertices used by a triangle are left untouched. Undoable.</summary>
    public bool RemoveSelectedFreeVertices()
    {
        if (!TryActiveDocument(out var doc) || _selectedVertices.Count == 0) return false;
        var before = doc.Snapshot();
        if (NavmeshTopology.RemoveFreeVertices(doc, _selectedVertices) == 0) return false;
        bool changed = Commit(doc, before, "Remove navmesh vertex");
        _selectedVertices.Clear();
        _tabTriangle = null;
        ClampSelection();
        return changed;
    }

    // ---- edit plumbing ----

    private bool Commit(NavmeshDocument doc, NavmeshState before, string label)
    {
        var after = doc.Snapshot();
        if (before.GeometryEquals(after)) return false;
        _session.PushEdit(new NavmeshEdit(doc.Key, before, after, label));
        RaiseChanged(doc, ChangeSource.ViewportEdit);
        return true;
    }

    private void RaiseChanged(NavmeshDocument doc, ChangeSource source) =>
        Changed?.Invoke(new NavmeshChangedEvent(doc.Key, doc.Snapshot(), source));

    /// <summary>Applies an undo/redo state: replaces the live document and raises the change
    /// event (source <see cref="ChangeSource.ViewportEdit"/>).</summary>
    internal void ApplyEditState(NavmeshState state)
    {
        var doc = _session.Navmesh.Register(state);
        ClampSelection();
        RaiseChanged(doc, ChangeSource.ViewportEdit);
    }

    /// <summary>Replaces a loaded navmesh from outside (host record write-back / external edit),
    /// clamps the selection and raises the echo event with
    /// <see cref="ChangeSource.ExternalUpdate"/>.</summary>
    internal void ApplyExternalState(NavmeshState state)
    {
        var doc = _session.Navmesh.Register(state);
        ClampSelection();
        RaiseChanged(doc, ChangeSource.ExternalUpdate);
    }
}
