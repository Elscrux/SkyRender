using OpenTK.Mathematics;
using SkyRender.Viewport.Scene;

namespace SkyRender.Viewport.Selection;

public sealed record SelectionChangedEventArgs(IReadOnlyCollection<ulong> Added, IReadOnlyCollection<ulong> Removed);

/// <summary>The session's selection state: which scene nodes are selected, which one the
/// pointer hovers, and the highlight write-through to the renderer's outline pass
/// (silhouette rims, not wireframes). Selection is node-level; a node's pickable shapes
/// outline, unless the node carries any editor-marker mesh (a NIF EditorMarker pick
/// handle, a marker gizmo, a marker reference's model, an effect bounds box) — those
/// models stay selectable through their marker but get no outline at all. A trigger box
/// is the exception among the editor-gated meshes: it is the reference's own primitive,
/// so it outlines like any other object.</summary>
public sealed class SelectionSet
{
    private readonly SceneGraph _graph;
    private SelectionOptions _options;
    private readonly HashSet<ulong> _selected = [];
    // What the mesh's overlay state was before the highlight touched it, so deselect
    // restores exactly what the host had.
    private readonly Dictionary<GlMesh,
        (bool Wireframe, System.Numerics.Vector3? WireColor, bool Outline, System.Numerics.Vector3? OutlineColor, float Thickness)> _originals = [];
    private readonly HashSet<GlMesh> _hoverHighlighted = [];
    private ulong? _hovered;

    internal SelectionSet(SceneGraph graph, SelectionOptions options)
    {
        _graph = graph;
        _options = options;
        _graph.NodeChanged += OnNodeChanged;
    }

    /// <summary>Swaps the tuning (the session's <see cref="ViewportSession.ApplySelection"/>);
    /// the next highlight application uses the new colors and thickness.</summary>
    internal void ApplyOptions(SelectionOptions options) => _options = options;

    /// <summary>The selected nodes' ids.</summary>
    public IReadOnlyCollection<ulong> Nodes => _selected;
    public bool IsSelected(ulong id) => _selected.Contains(id);
    /// <summary>The hovered node's id, or null. Set by the session; hosts may set it too
    /// (e.g. from a tree view).</summary>
    public ulong? Hovered
    {
        get => _hovered;
        set => SetHover(value);
    }

    /// <summary>Raised with the added and removed ids whenever the selection changes.</summary>
    public event Action<SelectionChangedEventArgs>? Changed;

    public void Replace(IEnumerable<ulong> ids)
    {
        var keep = new HashSet<ulong>(ids);
        var removed = new List<ulong>();
        foreach (var id in _selected.ToList())
            if (!keep.Contains(id)) { removed.Add(id); _selected.Remove(id); UnhighlightNode(id); }
        var added = new List<ulong>();
        foreach (var id in keep)
            if (_selected.Add(id)) { added.Add(id); HighlightNode(id, _options.HighlightColor); }
        if (added.Count > 0 || removed.Count > 0) Changed?.Invoke(new SelectionChangedEventArgs(added, removed));
    }

    public void Add(ulong id)
    {
        if (!_selected.Add(id)) return;
        HighlightNode(id, _options.HighlightColor);
        Changed?.Invoke(new SelectionChangedEventArgs([id], []));
    }

    public void Remove(ulong id)
    {
        if (!_selected.Remove(id)) return;
        UnhighlightNode(id);
        Changed?.Invoke(new SelectionChangedEventArgs([], [id]));
    }

    public void Toggle(ulong id)
    {
        if (_selected.Contains(id)) Remove(id);
        else Add(id);
    }

    public void Clear()
    {
        if (_selected.Count == 0) return;
        var removed = new List<ulong>(_selected);
        foreach (var id in removed) UnhighlightNode(id);
        _selected.Clear();
        Changed?.Invoke(new SelectionChangedEventArgs([], removed));
    }

    /// <summary>Restores every highlighted mesh's wireframe state (session dispose).</summary>
    internal void RestoreAll()
    {
        foreach (var mesh in _originals.Keys.ToList()) Restore(mesh);
        foreach (var mesh in _hoverHighlighted.ToList()) Restore(mesh);
        _selected.Clear();
        _hovered = null;
    }

    private void SetHover(ulong? id)
    {
        if (_hovered == id) return;
        if (_hovered is { } previous && !_selected.Contains(previous))
            foreach (var shape in ShapesOf(previous))
                if (_hoverHighlighted.Remove(shape.Mesh))
                    Restore(shape.Mesh);
        _hovered = id;
        if (id is { } current && !_selected.Contains(current))
            foreach (var shape in OutlineShapesOf(current))
                if (ApplyHighlight(shape.Mesh, _options.HoverColor))
                    _hoverHighlighted.Add(shape.Mesh);
    }

    private void HighlightNode(ulong id, Vector3 color)
    {
        foreach (var shape in OutlineShapesOf(id)) ApplyHighlight(shape.Mesh, color);
    }

    private void UnhighlightNode(ulong id)
    {
        foreach (var shape in ShapesOf(id))
        {
            _hoverHighlighted.Remove(shape.Mesh);
            Restore(shape.Mesh);
        }
    }

    private bool ApplyHighlight(GlMesh mesh, Vector3 color)
    {
        if (!_originals.TryGetValue(mesh, out var original))
        {
            original = (mesh.ShowWireframe, mesh.WireframeColorOverride,
                mesh.ShowOutline, mesh.OutlineColor, mesh.OutlineThickness);
            _originals[mesh] = original;
        }
        mesh.ShowOutline = true;
        mesh.OutlineColor = new System.Numerics.Vector3(color.X, color.Y, color.Z);
        mesh.OutlineThickness = _options.OutlineThickness;
        return true;
    }

    private void Restore(GlMesh mesh)
    {
        if (!_originals.Remove(mesh, out var original)) return;
        mesh.ShowWireframe = original.Wireframe;
        mesh.WireframeColorOverride = original.WireColor;
        mesh.ShowOutline = original.Outline;
        mesh.OutlineColor = original.OutlineColor;
        mesh.OutlineThickness = original.Thickness;
    }

    private IEnumerable<SceneShape> ShapesOf(ulong id) =>
        _graph.Find(id)?.Shapes ?? [];

    /// <summary>The node's outlined shapes: none when the node carries editor-marker
    /// geometry (<see cref="GlMesh.IsEditorMarker"/> — a NIF EditorMarker pick handle, a
    /// marker gizmo, a marker reference's model, an effect bounds box). Those models are
    /// selected through their marker, and a model with an editor marker in it gets no
    /// selection outline at all — the marker is an editor handle, not the reference's
    /// surface, and outlining the rest of such a model reads as a selection the marker
    /// doesn't own. A trigger box (<see cref="GlMesh.IsTriggerBox"/>) is not marker
    /// geometry: it is the reference's own primitive and outlines like any object, even
    /// though it shares the editor-markers draw gate. Otherwise the node's pickable shapes
    /// outline (the highlight outlines what can be picked, so a reference's non-pickable
    /// effect shapes — cell-spanning mist — stay unoutlined).</summary>
    private IEnumerable<SceneShape> OutlineShapesOf(ulong id)
    {
        var shapes = ShapesOf(id);
        return shapes.Any(s => s.Mesh.IsEditorMarker && !s.Mesh.IsTriggerBox) ? [] : shapes.Where(s => s.Pickable);
    }

    private void OnNodeChanged(NodeChangedEventArgs args)
    {
        if (args.Kind != NodeChangeKind.Removed) return;
        if (_hovered == args.Node.Id) SetHover(null);
        if (_selected.Remove(args.Node.Id))
        {
            foreach (var shape in args.Node.Shapes) { _originals.Remove(shape.Mesh); _hoverHighlighted.Remove(shape.Mesh); }
            Changed?.Invoke(new SelectionChangedEventArgs([], [args.Node.Id]));
        }
    }
}
