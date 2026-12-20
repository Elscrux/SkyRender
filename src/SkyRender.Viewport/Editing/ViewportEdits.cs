using SkyRender;
using SkyRender.Viewport.Host;
using SkyRender.Viewport.Navmesh;
using SkyRender.Viewport.Scene;
using SkyRender.Viewport.Session;

namespace SkyRender.Viewport.Editing;

/// <summary>One reversible editing action the session performed. <see cref="Undo"/> and
/// <see cref="Redo"/> replay it against the session's scene graph; both fire the same node
/// events the original action fired, so a host consuming the library syncs its records
/// through the very same path — an undo is not a special case.</summary>
public interface IViewportEdit
{
    /// <summary>What the edit did, for a host's undo UI.</summary>
    string Label { get; }

    /// <summary>The nodes the edit touched, for the host API's edit event (edits that do
    /// not track them report none).</summary>
    IReadOnlyList<ulong> AffectedNodes => [];

    /// <summary>Reverts the edit.</summary>
    void Undo(ViewportSession session);

    /// <summary>Applies the edit again (after an undo).</summary>
    void Redo(ViewportSession session);
}

/// <summary>A deleted node: the node object and its shapes survive the delete (the meshes
/// stay alive, only removed from the renderer), so the undo re-attaches them and the redo
/// removes them again. Restoring fires Added; deleting fires Removed — the host sees the
/// same events a fresh install and a fresh delete would fire.</summary>
public sealed class DeleteEdit : IViewportEdit
{
    private sealed class CapturedNode
    {
        public required SceneNode Node;
        public required List<(SkyRender.GlMesh Mesh, string? Label)> Shapes;
    }

    private readonly List<CapturedNode> _nodes;

    public DeleteEdit(IEnumerable<SceneNode> nodes)
    {
        _nodes = nodes.Select(n => new CapturedNode
        {
            Node = n,
            Shapes = n.Shapes.Select(s => (s.Mesh, s.Label)).ToList(),
        }).ToList();
    }

    public string Label => _nodes.Count == 1 ? $"Delete {_nodes[0].Node.Label}" : $"Delete {_nodes.Count} objects";

    public IReadOnlyList<ulong> AffectedNodes => _nodes.Select(n => n.Node.Id).ToList();

    public void Undo(ViewportSession session)
    {
        foreach (var captured in _nodes)
        {
            foreach (var (mesh, _) in captured.Shapes) session.Renderer.AddMesh(mesh);
            foreach (var (mesh, label) in captured.Shapes) captured.Node.AddShape(mesh, label);
            session.Scene!.RestoreNode(captured.Node);
        }
    }

    public void Redo(ViewportSession session)
    {
        foreach (var captured in _nodes) session.Scene!.RemoveNode(captured.Node.Id);
    }
}

/// <summary>Nodes created by a paste or duplicate: the nodes and their shapes survive the
/// undo (removed from the graph and the renderer but kept alive), so the redo re-attaches
/// them and the undo removes them again — the same Add/Removed events a fresh add or delete
/// fires. Restoring re-applies each shape's picking flags and animation chain.</summary>
public sealed class AddNodesEdit : IViewportEdit
{
    private sealed class CapturedNode
    {
        public required SceneNode Node;
        public required List<CapturedShape> Shapes;
    }

    private sealed class CapturedShape
    {
        public required SkyRender.GlMesh Mesh;
        public string? Label;
        public bool Pickable;
        public bool PickEdges;
        public IReadOnlyList<(string Name, NifNodePose Pose)>? AnimationChain;
    }

    private readonly List<CapturedNode> _nodes;
    private readonly string _label;

    public AddNodesEdit(IEnumerable<SceneNode> nodes, string label)
    {
        _nodes = nodes.Select(n => new CapturedNode
        {
            Node = n,
            Shapes = n.Shapes.Select(s => new CapturedShape
            {
                Mesh = s.Mesh,
                Label = s.Label,
                Pickable = s.Pickable,
                PickEdges = s.PickEdges,
                AnimationChain = s.AnimationChain,
            }).ToList(),
        }).ToList();
        _label = label;
    }

    public string Label => _label;

    public IReadOnlyList<ulong> AffectedNodes => _nodes.Select(n => n.Node.Id).ToList();

    public void Undo(ViewportSession session)
    {
        foreach (var captured in _nodes) session.Scene!.RemoveNode(captured.Node.Id);
    }

    public void Redo(ViewportSession session)
    {
        foreach (var captured in _nodes)
        {
            foreach (var shape in captured.Shapes) session.Renderer.AddMesh(shape.Mesh);
            foreach (var shape in captured.Shapes)
            {
                var added = captured.Node.AddShape(shape.Mesh, shape.Label);
                added.Pickable = shape.Pickable;
                added.PickEdges = shape.PickEdges;
                added.AnimationChain = shape.AnimationChain;
            }
            session.Scene!.RestoreNode(captured.Node);
        }
    }
}

/// <summary>A navmesh geometry edit (move vertices, delete/split/create/duplicate/extrude
/// triangles, weld/remove vertices, toggle flags): the edited navmesh's full geometry before
/// and after. Undo/redo restore the document and raise the navmesh-changed event, so the host
/// syncs its NAVM record through the same path a fresh edit takes. Views don't reference scene
/// nodes, so <see cref="AffectedNodes"/> is empty.</summary>
public sealed class NavmeshEdit : IViewportEdit
{
    private readonly RecordKey _key;
    private readonly NavmeshState _before;
    private readonly NavmeshState _after;
    private readonly string _label;

    public NavmeshEdit(RecordKey key, NavmeshState before, NavmeshState after, string label)
    {
        _key = key;
        _before = before;
        _after = after;
        _label = label;
    }

    public string Label => _label;

    public void Undo(ViewportSession session) => session.NavmeshEditor.ApplyEditState(_before);

    public void Redo(ViewportSession session) => session.NavmeshEditor.ApplyEditState(_after);
}

/// <summary>A visibility toggle (hide or unhide, one node each with its previous state).</summary>
public sealed class VisibilityEdit : IViewportEdit
{
    private readonly List<(SceneNode Node, bool Visible)> _entries;

    public VisibilityEdit(List<(SceneNode Node, bool Visible)> entries) => _entries = entries;

    public string Label => _entries.Count == 1 ? $"Hide {_entries[0].Node.Label}" : $"Hide {_entries.Count} objects";

    public IReadOnlyList<ulong> AffectedNodes => _entries.Select(e => e.Node.Id).ToList();

    public void Undo(ViewportSession session)
    {
        foreach (var (node, visible) in _entries) node.Visible = visible;
    }

    public void Redo(ViewportSession session)
    {
        foreach (var (node, visible) in _entries) node.Visible = !visible;
    }
}

/// <summary>A placement change (a gizmo drag or a snap to ground): each node's placement
/// before and after. Undo and redo write through <see cref="SceneNode.SetPlacement"/>, so
/// the host's record sync sees the reversal like any other edit.</summary>
public sealed class TransformEdit : IViewportEdit
{
    private readonly List<(SceneNode Node, NodePlacement Before, NodePlacement After)> _entries;

    public TransformEdit(List<(SceneNode Node, NodePlacement Before, NodePlacement After)> entries) => _entries = entries;

    public string Label => _entries.Count == 1 ? $"Move {_entries[0].Node.Label}" : $"Move {_entries.Count} objects";

    public IReadOnlyList<ulong> AffectedNodes => _entries.Select(e => e.Node.Id).ToList();

    public void Undo(ViewportSession session)
    {
        foreach (var (node, before, _) in _entries) node.SetPlacement(before);
    }

    public void Redo(ViewportSession session)
    {
        foreach (var (node, _, after) in _entries) node.SetPlacement(after);
    }
}

/// <summary>A bounds change (a face-handle or scale drag on a trigger box): each node's half
/// extents before and after.</summary>
public sealed class BoundsEdit : IViewportEdit
{
    private readonly List<(SceneNode Node, System.Numerics.Vector3 Before, System.Numerics.Vector3 After)> _entries;

    public BoundsEdit(List<(SceneNode Node, System.Numerics.Vector3 Before, System.Numerics.Vector3 After)> entries) => _entries = entries;

    public string Label => _entries.Count == 1 ? $"Resize {_entries[0].Node.Label}" : $"Resize {_entries.Count} boxes";

    public IReadOnlyList<ulong> AffectedNodes => _entries.Select(e => e.Node.Id).ToList();

    public void Undo(ViewportSession session)
    {
        foreach (var (node, before, _) in _entries) node.SetBounds(before);
    }

    public void Redo(ViewportSession session)
    {
        foreach (var (node, _, after) in _entries) node.SetBounds(after);
    }
}
