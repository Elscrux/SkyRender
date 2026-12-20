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
    private readonly HashSet<int> _selectedVertices = [];
    private NavmeshPick? _selectedEdge;
    private NavmeshPick? _hovered;

    private PendingPress? _pendingPress;
    private VertexDrag? _drag;

    private sealed record PendingPress(
        NavmeshPick? Pick, float StartX, float StartY, ViewportModifiers Modifiers, bool SuppressedNavigation);

    private sealed class VertexDrag
    {
        public required NavmeshDocument Document;
        public required List<(int Index, NVec3 Start)> Vertices;
        public required NVec3 StartHit;
        public required NVec3 PlaneNormal;
        public required NavmeshState Before;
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
            if (!value) EndDrag(commit: true);
            _editMode = value;
            if (!value) Hovered = null;
            _session.OnNavmeshEditModeChanged(value);
        }
    }

    /// <summary>The navmesh the current element selection belongs to, or null.</summary>
    public RecordKey? SelectedNavmesh => _selectedNavmesh;
    public IReadOnlySet<int> SelectedTriangles => _selectedTriangles;
    public IReadOnlySet<int> SelectedVertices => _selectedVertices;
    /// <summary>The selected edge (the triangle and edge slot of an edge click), or null.</summary>
    public NavmeshPick? SelectedEdge => _selectedEdge;
    /// <summary>The navmesh element currently under the pointer while edit mode is on.</summary>
    public NavmeshPick? Hovered
    {
        get => _hovered;
        private set => _hovered = value;
    }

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
        ProcessTriggers(state, viewportWidth, viewportHeight);
        if (!state.HasMouse)
        {
            Hovered = null;
            return;
        }

        // Finish a press in flight.
        if (_pendingPress is { } pending)
        {
            if (_drag is { } drag)
                UpdateDrag(drag, state, viewportWidth, viewportHeight);

            bool stillDown = state.IsDown(PendingButton(_session.Input, ViewportAction.Select));
            if (!stillDown)
            {
                if (_drag is { } activeDrag)
                {
                    EndDrag(commit: true);
                }
                else
                {
                    float travel = MathF.Abs(state.MouseX - pending.StartX) + MathF.Abs(state.MouseY - pending.StartY);
                    if (travel <= 6f) ApplyClick(pending.Pick, pending.Modifiers);
                    if (pending.SuppressedNavigation) _session.SetNavigationDragSuppressed(false);
                }
                _pendingPress = null;
            }
            if (_drag is null && _pendingPress is { } stillPending)
            {
                // No drag (edge/triangle/empty press): update hover only when free.
                if (stillPending.Pick is null)
                    Hovered = PickAt(state.MouseX, state.MouseY, viewportWidth, viewportHeight);
            }
            return;
        }

        // A fresh press on the Select button.
        if (_session.InputState.HeldButtons.Contains(PendingButton(_session.Input, ViewportAction.Select)) &&
            _session.ConsumeTrigger(ViewportAction.Select))
        {
            var pick = PickAt(state.MouseX, state.MouseY, viewportWidth, viewportHeight);
            if (pick is null)
            {
                // Empty space: let navigation orbit/pan; a clean release clears the selection.
                _pendingPress = new PendingPress(null, state.MouseX, state.MouseY, state.Modifiers, SuppressedNavigation: false);
                return;
            }
            _session.SetNavigationDragSuppressed(true);
            if (pick.Value.Kind == NavmeshElementKind.Vertex)
            {
                bool alreadySelected = SelectedNavmesh == pick.Value.Navmesh && _selectedVertices.Contains(pick.Value.Vertex);
                if (alreadySelected && state.Modifiers == ViewportModifiers.None)
                {
                    _selectedTriangles.Clear();
                    _selectedEdge = null;
                }
                else
                {
                    ApplyClick(pick, state.Modifiers);
                }
                if (_session.Navmesh.Find(pick.Value.Navmesh) is { } doc)
                {
                    var indices = SelectedNavmesh == pick.Value.Navmesh && _selectedVertices.Contains(pick.Value.Vertex) && alreadySelected
                        ? _selectedVertices.ToList()
                        : [pick.Value.Vertex];
                    StartDrag(doc, indices, pick.Value.Vertex, state, viewportWidth, viewportHeight);
                }
                _pendingPress = new PendingPress(pick, state.MouseX, state.MouseY, state.Modifiers, SuppressedNavigation: true);
            }
            else
            {
                _pendingPress = new PendingPress(pick, state.MouseX, state.MouseY, state.Modifiers, SuppressedNavigation: true);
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
        if (_session.ConsumeTrigger(ViewportAction.NavmeshDuplicate)) DuplicateSelectedTriangles();
        if (_session.ConsumeTrigger(ViewportAction.NavmeshExtrude)) ExtrudeSelectedEdge();
        if (_session.ConsumeTrigger(ViewportAction.NavmeshWeldVertices)) WeldSelectedVertices();
        if (_session.ConsumeTrigger(ViewportAction.NavmeshTogglePreferred)) ToggleSelectedFlag(NavmeshTriangleFlags.Preferred);
        if (_session.ConsumeTrigger(ViewportAction.NavmeshToggleWater)) ToggleSelectedFlag(NavmeshTriangleFlags.Water);
    }

    private NavmeshPick? PickAt(float x, float y, int width, int height) =>
        NavmeshPicker.Pick(_session.Navmesh, _session.Camera, x, y, width, height);

    private static ViewportMouseButton PendingButton(InputMap input, ViewportAction action)
    {
        foreach (var binding in input.Bindings(action))
            if (binding.IsButton) return binding.Button;
        return ViewportMouseButton.None;
    }

    // ---- selection ----

    private void ApplyClick(NavmeshPick? pick, ViewportModifiers modifiers)
    {
        bool additive = modifiers != ViewportModifiers.None;
        if (pick is null)
        {
            if (!additive) ClearSelection();
            return;
        }
        var p = pick.Value;
        if (_selectedNavmesh != p.Navmesh)
        {
            ClearSelection();
            _selectedNavmesh = p.Navmesh;
        }
        switch (p.Kind)
        {
            case NavmeshElementKind.Vertex:
                if (additive)
                {
                    if (!_selectedVertices.Remove(p.Vertex)) _selectedVertices.Add(p.Vertex);
                }
                else
                {
                    _selectedVertices.Clear();
                    _selectedVertices.Add(p.Vertex);
                }
                _selectedTriangles.Clear();
                _selectedEdge = null;
                break;
            case NavmeshElementKind.Edge:
                _selectedTriangles.Clear();
                _selectedVertices.Clear();
                _selectedEdge = p;
                break;
            case NavmeshElementKind.Triangle:
                if (additive)
                {
                    if (!_selectedTriangles.Remove(p.Triangle)) _selectedTriangles.Add(p.Triangle);
                }
                else
                {
                    _selectedTriangles.Clear();
                    _selectedTriangles.Add(p.Triangle);
                }
                _selectedVertices.Clear();
                _selectedEdge = null;
                break;
        }
        ClampSelection();
    }

    public void ClearSelection()
    {
        _selectedNavmesh = null;
        _selectedTriangles.Clear();
        _selectedVertices.Clear();
        _selectedEdge = null;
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
        _selectedVertices.RemoveWhere(i => i < 0 || i >= doc.Vertices.Count);
        if (_selectedEdge is { } edge)
        {
            if (edge.Navmesh != key || !doc.IsLive(edge.Triangle) || edge.Edge is < 0 or >= NavmeshTopology.EdgeCount)
                _selectedEdge = null;
        }
        if (_selectedTriangles.Count == 0 && _selectedVertices.Count == 0 && _selectedEdge is null)
            _selectedNavmesh = null;
    }

    // ---- dragging ----

    private void StartDrag(NavmeshDocument doc, List<int> vertexIndices, int anchorVertex,
        ViewportInputState state, int viewportWidth, int viewportHeight)
    {
        if (anchorVertex < 0 || anchorVertex >= doc.Vertices.Count) return;
        var ray = ViewportPicker.RayFromScreen(_session.Camera, state.MouseX, state.MouseY, viewportWidth, viewportHeight);
        var origin = ReferencePlacement.ToWorldSpace(new OpenTK.Mathematics.Vector3(ray.Origin.X, ray.Origin.Y, ray.Origin.Z));
        var dir = ReferencePlacement.ToWorldSpace(new OpenTK.Mathematics.Vector3(ray.Direction.X, ray.Direction.Y, ray.Direction.Z));
        if (dir.LengthSquared() < 1e-10f) return;
        dir = NVec3.Normalize(dir);
        var eye = ReferencePlacement.ToWorldSpace(new OpenTK.Mathematics.Vector3(
            _session.Camera.GetEyePosition().X, _session.Camera.GetEyePosition().Y, _session.Camera.GetEyePosition().Z));
        var target = ReferencePlacement.ToWorldSpace(new OpenTK.Mathematics.Vector3(
            _session.Camera.Target.X, _session.Camera.Target.Y, _session.Camera.Target.Z));
        var normal = NVec3.Normalize(target - eye);
        if (normal.LengthSquared() < 1e-8f) return;
        var anchor = doc.Vertices[anchorVertex];
        if (!RayPlane(origin, dir, anchor, normal, out var startHit)) return;
        var vertices = vertexIndices.Distinct()
            .Where(i => i >= 0 && i < doc.Vertices.Count)
            .Select(i => (Index: i, Start: doc.Vertices[i]))
            .ToList();
        if (vertices.Count == 0) return;
        _drag = new VertexDrag
        {
            Document = doc,
            Vertices = vertices,
            StartHit = startHit,
            PlaneNormal = normal,
            Before = doc.Snapshot(),
        };
    }

    private void UpdateDrag(VertexDrag drag, ViewportInputState state, int viewportWidth, int viewportHeight)
    {
        if (!ReferenceEquals(_session.Navmesh.Find(drag.Document.Key), drag.Document))
        {
            EndDrag(commit: false);
            return;
        }
        var ray = ViewportPicker.RayFromScreen(_session.Camera, state.MouseX, state.MouseY, viewportWidth, viewportHeight);
        var origin = ReferencePlacement.ToWorldSpace(new OpenTK.Mathematics.Vector3(ray.Origin.X, ray.Origin.Y, ray.Origin.Z));
        var dir = ReferencePlacement.ToWorldSpace(new OpenTK.Mathematics.Vector3(ray.Direction.X, ray.Direction.Y, ray.Direction.Z));
        if (dir.LengthSquared() < 1e-10f) return;
        dir = NVec3.Normalize(dir);
        var planePoint = drag.Document.Vertices[drag.Vertices[0].Index];
        if (!RayPlane(origin, dir, planePoint, drag.PlaneNormal, out var hit)) return;
        var delta = hit - drag.StartHit;
        if (_session.Gizmo.GridSnapEnabled && _session.Gizmo.GridSnapStep > 0f)
        {
            float step = _session.Gizmo.GridSnapStep;
            delta = new NVec3(
                MathF.Round(delta.X / step, MidpointRounding.AwayFromZero) * step,
                MathF.Round(delta.Y / step, MidpointRounding.AwayFromZero) * step,
                MathF.Round(delta.Z / step, MidpointRounding.AwayFromZero) * step);
        }
        var vertices = drag.Document.MutableVertices;
        bool moved = false;
        foreach (var (index, start) in drag.Vertices)
        {
            if (index < 0 || index >= vertices.Count) continue;
            var position = start + delta;
            if (vertices[index] != position)
            {
                vertices[index] = position;
                moved = true;
            }
        }
        drag.Moved |= moved;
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
        if (_selectedEdge is { Kind: NavmeshElementKind.Edge } selected &&
            _session.Navmesh.Find(selected.Navmesh) is { } selectedDoc)
        {
            NVec3? point = _hovered is { Kind: NavmeshElementKind.Edge } hover &&
                           hover.Navmesh == selected.Navmesh && hover.Triangle == selected.Triangle && hover.Edge == selected.Edge
                ? hover.WorldPoint
                : null;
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
        _selectedEdge = null;
        _selectedTriangles.Clear();
        _selectedTriangles.Add(created.Value);
        return changed;
    }

    /// <summary>Duplicates the selected live triangles (fresh vertices in place, flags
    /// inherited) and selects the copies. Undoable.</summary>
    public bool DuplicateSelectedTriangles()
    {
        if (!TryActiveDocument(out var doc) || _selectedTriangles.Count == 0) return false;
        var sources = _selectedTriangles.Where(doc.IsLive).ToList();
        if (sources.Count == 0) return false;
        var before = doc.Snapshot();
        var created = new List<int>();
        foreach (int source in sources)
            if (NavmeshTopology.DuplicateTriangle(doc, source) is { } index)
                created.Add(index);
        if (created.Count == 0) return false;
        bool changed = Commit(doc, before, created.Count == 1 ? "Duplicate navmesh triangle" : "Duplicate navmesh triangles");
        _selectedVertices.Clear();
        _selectedEdge = null;
        _selectedTriangles.Clear();
        foreach (int index in created) _selectedTriangles.Add(index);
        return changed;
    }

    /// <summary>Extrudes across the selected or hovered boundary edge (new apex one edge-length
    /// outward in the triangle plane, new triangle sharing the edge) and selects it.
    /// Undoable.</summary>
    public bool ExtrudeSelectedEdge()
    {
        if (SelectedEdgeTarget() is not { } target) return false;
        var doc = target.Document;
        var before = doc.Snapshot();
        int? created = NavmeshTopology.ExtrudeEdge(doc, target.Triangle, target.Edge);
        if (created is null) return false;
        bool changed = Commit(doc, before, "Extrude navmesh edge");
        _selectedVertices.Clear();
        _selectedEdge = null;
        _selectedTriangles.Clear();
        _selectedTriangles.Add(created.Value);
        return changed;
    }

    /// <summary>Welds the selected vertices into one at their average position (collapsed
    /// triangles marked Deleted, vertices compacted). Undoable.</summary>
    public bool WeldSelectedVertices()
    {
        if (!TryActiveDocument(out var doc) || _selectedVertices.Count < 2) return false;
        int survivor = _selectedVertices.Min();
        var before = doc.Snapshot();
        if (!NavmeshTopology.WeldVertices(doc, _selectedVertices)) return false;
        bool changed = Commit(doc, before, "Weld navmesh vertices");
        ClampSelection();
        if (survivor >= 0 && survivor < doc.Vertices.Count)
        {
            _selectedNavmesh = doc.Key;
            _selectedVertices.Clear();
            _selectedVertices.Add(survivor);
            _selectedTriangles.Clear();
            _selectedEdge = null;
        }
        return changed;
    }

    /// <summary>Adds a free vertex at the cursor: the scene surface under the pointer when
    /// there is one, else the horizontal plane through the camera target. The target navmesh
    /// is the selected one, else the one under the pointer, else the only loaded one. The new
    /// vertex becomes selected. Undoable.</summary>
    public bool AddVertexAtCursor(float mouseX, float mouseY, int viewportWidth, int viewportHeight)
    {
        NavmeshDocument? doc = null;
        if (_selectedNavmesh is { } selectedKey) doc = _session.Navmesh.Find(selectedKey);
        var pick = PickAt(mouseX, mouseY, viewportWidth, viewportHeight);
        doc ??= pick is { } p ? _session.Navmesh.Find(p.Navmesh) : null;
        if (doc is null)
        {
            using var enumerator = _session.Navmesh.Documents.GetEnumerator();
            if (enumerator.MoveNext()) doc = enumerator.Current;
            if (doc is not null && enumerator.MoveNext()) doc = null;
        }
        if (doc is null) return false;

        var ray = ViewportPicker.RayFromScreen(_session.Camera, mouseX, mouseY, viewportWidth, viewportHeight);
        if (!TryWorldPointOnSceneOrTargetPlane(ray, out var point)) return false;

        var before = doc.Snapshot();
        int vertex = NavmeshTopology.AddFreeVertex(doc, point);
        bool changed = Commit(doc, before, "Add navmesh vertex");
        _selectedNavmesh = doc.Key;
        _selectedTriangles.Clear();
        _selectedEdge = null;
        _selectedVertices.Clear();
        _selectedVertices.Add(vertex);
        return changed;
    }

    private bool TryWorldPointOnSceneOrTargetPlane(SkyRender.Viewport.Selection.Ray ray, out NVec3 worldPoint)
    {
        worldPoint = default;
        if (_session.Scene is { } scene)
        {
            float pixelScale = ViewportPicker.PixelScale(_session.Camera.FieldOfView, _session.ViewportHeight);
            var hit = ViewportPicker.Pick(scene, ray, null,
                _session.Options.ShowEditorMarkers, _session.Options.ShowDisabledRefs,
                pixelScale, _session.Options.ShowRoomBounds);
            if (hit is not null)
            {
                worldPoint = ReferencePlacement.ToWorldSpace(hit.Point);
                return true;
            }
        }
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
        if (t <= 0f)
        {
            worldPoint = target;
            return true;
        }
        worldPoint = origin + dir * t;
        return true;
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
