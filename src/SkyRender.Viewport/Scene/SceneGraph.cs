using OpenTK.Mathematics;
using SkyRender;
namespace SkyRender.Viewport.Scene;

/// <summary>What kind of thing a scene node represents. The scene graph is a bookkeeping layer
/// over the renderer's meshes, not a new renderer structure; the kind lets a host's tree or
/// inspector group them.</summary>
public enum NodeKind
{
    /// <summary>A placed reference that draws a model (one or more meshes).</summary>
    Model,
    Terrain,
    Water,
    Grass,
    /// <summary>Distant LOD blocks.</summary>
    Lod,
    /// <summary>Editor markers (furniture markers, xMarkers, ...) once their phase lands.</summary>
    Marker,
    /// <summary>Anything else a host tracks.</summary>
    Custom,
}

public enum NodeChangeKind
{
    Added,
    Removed,
    TransformChanged,
    VisibilityChanged,
    /// <summary>A trigger box's half extents changed (<see cref="SceneNode.SetBounds"/>).</summary>
    BoundsChanged,
}

public sealed record NodeChangedEventArgs(SceneNode Node, NodeChangeKind Kind);

/// <summary>A placed thing's placement in Skyrim world terms: the position (Z-up world units),
/// the rotation (radians, the record's three angles) and the uniform scale. The scene node
/// keeps the last placement set on it (<see cref="SceneNode.SetPlacement"/>) so an editor can
/// read back what it last pushed and the gizmo can edit from it.</summary>
public sealed record NodePlacement(System.Numerics.Vector3 Position, System.Numerics.Vector3 RotationRadians, float Scale);

/// <summary>The link an incoming-teleport marker carries back to the door it leads from: the
/// door's FormKey and label, the cell it stands in (its FormKey for navigation, its display
/// text for UI) and the door's position in that cell (what a host frames the camera on). The
/// cell walk sets it as the marker node's <see cref="SceneNode.Tag"/>; the session raises
/// <see cref="Session.ViewportSession.TeleportMarkerActivated"/> when the marker is
/// clicked.</summary>
public sealed record TeleportLink(string DoorKey, string DoorLabel, string CellKey, string CellDisplay,
    System.Numerics.Vector3 DoorPosition);

/// <summary>One placed thing in the scene: a stable, host-assigned identity (a record's FormKey
/// in the IDE, an index in a demo), a label for UI and logs, its transform and visibility
/// (written through to the meshes it owns), its shapes, and a host payload. The graph is the
/// one implementation in SkyRender so hosts don't reinvent instance tracking; the
/// <see cref="Tag"/> and the change events are the extension points for hosts with special
/// needs.</summary>
public sealed class SceneNode
{
    private readonly List<SceneShape> _shapes = new();
    private Matrix4 _transform = Matrix4.Identity;
    private bool _visible = true;

    internal SceneNode(ulong id, string label, NodeKind kind, object? tag)
    {
        Id = id;
        Label = label;
        Kind = kind;
        Tag = tag;
    }

    /// <summary>Stable, host-assigned identity.</summary>
    public ulong Id { get; }
    /// <summary>Editor ID or base label, for UI and logs. Renamed through
    /// <see cref="SceneGraph.SetNodeLabel"/>.</summary>
    public string Label { get; private set; }
    public NodeKind Kind { get; }
    /// <summary>Host payload (a Mutagen record, a view-model object, ...). Never read by the renderer.</summary>
    public object? Tag { get; set; }

    internal void Rename(string label) => Label = label;

    /// <summary>Whether picking and hover may return this node. The selection feature's
    /// kind filter (<see cref="Selection.SelectionOptions.SelectableKinds"/>) applies on
    /// top; a host sets this false for individual nodes it never wants picked.</summary>
    public bool Selectable { get; set; } = true;

    /// <summary>Writes through to every owned mesh's <see cref="GlMesh.ModelTransform"/>,
    /// composed with each shape's own animation delta (a NIF animation moves only the
    /// shapes under its animated nodes; see <see cref="SceneShape.SetAnimationDelta"/>).</summary>
    public Matrix4 Transform
    {
        get => _transform;
        set
        {
            if (_transform == value) return;
            _transform = value;
            foreach (var shape in _shapes) shape.ReapplyTransform(value);
            Changed?.Invoke(this, new NodeChangedEventArgs(this, NodeChangeKind.TransformChanged));
        }
    }

    /// <summary>The last placement set on this node, or null before the first
    /// <see cref="SetPlacement"/>. The gizmo edits from it and a host reads back what it last
    /// pushed; the transform write-through below is the mesh-space view of the same thing.</summary>
    public NodePlacement? Placement { get; private set; }

    private Matrix4? _modelRoot;

    /// <summary>The model root transform a placement is composed against (null for a placed
    /// reference, which does not take the model's root transform).</summary>
    internal Matrix4? ModelRoot => _modelRoot;

    /// <summary>The animation player attached to this node, or null. The session advances
    /// it once per frame; the player applies its poses back through the shapes it targets
    /// (a NIF animation moves only the shapes under its animated nodes). The installer
    /// attaches one when the node's model carries NIF animation clips.</summary>
    public SkyRender.Viewport.Animation.IAnimationPlayer? Player { get; set; }

    private List<NifAnimationClip>? _animations;

    /// <summary>The NIF animation clips the model carries (the installer sets them from the
    /// parsed NIF; see <see cref="SetAnimations"/>). Empty for a model without animation.</summary>
    public IReadOnlyList<NifAnimationClip> Animations => _animations ?? [];

    /// <summary>The clip currently playing, or null (none attached, or stopped).</summary>
    public string? CurrentAnimation { get; private set; }

    /// <summary>Installs the model's parsed animation clips (the installer calls this as it
    /// installs the node's shapes, after setting each shape's
    /// <see cref="SceneShape.AnimationChain"/>). Replaces any previous list; the current
    /// animation keeps playing.</summary>
    public void SetAnimations(IReadOnlyList<NifAnimationClip> clips) =>
        _animations = clips?.ToList();

    /// <summary>Plays the named clip on this node: the shapes whose animation chain the clip
    /// animates become the player's targets and move with their own chain's delta; shapes
    /// the clip does not reach stay put. Stops the current animation first. False when the
    /// node has no clip of that name or the clip animates none of the node's chains (the
    /// previous animation is stopped either way). <paramref name="clipName"/> null stops
    /// the current animation and always returns true. GL thread (it writes the shapes'
    /// mesh transforms); a host thread validates with <see cref="CanPlay"/> and posts.</summary>
    public bool PlayAnimation(string? clipName)
    {
        StopAnimation();
        if (clipName is null) return true;
        if (FindTargets(clipName) is not { } targets) return false;
        Player = new SkyRender.Viewport.Animation.NodeAnimation(targets.Clip, targets.Targets);
        CurrentAnimation = targets.Clip.Name;
        return true;
    }

    /// <summary>Whether <see cref="PlayAnimation"/> would accept the clip: it exists on this
    /// node and animates one of its chains. A pure check — safe from a host thread to
    /// validate before posting the play.</summary>
    public bool CanPlay(string? clipName) =>
        clipName is not null && FindTargets(clipName) is not null;

    private (NifAnimationClip Clip, List<(SceneShape Shape, IReadOnlyList<(string Name, NifNodePose Pose)> Chain)> Targets)? FindTargets(string clipName)
    {
        var clip = _animations?.FirstOrDefault(c =>
            string.Equals(c.Name, clipName, StringComparison.OrdinalIgnoreCase));
        if (clip is null) return null;
        var targets = _shapes
            .Where(s => s.AnimationChain is { } chain && clip.Tracks.Any(t =>
                chain.Any(n => string.Equals(n.Name, t.NodeName, StringComparison.OrdinalIgnoreCase))))
            .Select(s => (s, s.AnimationChain!))
            .ToList();
        return targets.Count == 0 ? null : (clip, targets);
    }

    /// <summary>Stops the current animation and clears its shape deltas (the shapes snap
    /// back to the node's placement).</summary>
    public void StopAnimation()
    {
        (Player as SkyRender.Viewport.Animation.NodeAnimation)?.Stop();
        Player = null;
        CurrentAnimation = null;
    }

    private void ReapplyTransform()
    {
        Transform = SkyRender.World.ReferencePlacement.ModelTransform(
            Placement?.Position ?? System.Numerics.Vector3.Zero,
            Placement?.RotationRadians ?? System.Numerics.Vector3.Zero,
            Placement?.Scale ?? 1f,
            _modelRoot);
    }

    /// <summary>Sets the node's placement (Skyrim world position, rotation in radians, uniform
    /// scale) and writes the mesh-space transform through to every owned mesh — the two-way
    /// edit point: a host pushes record changes here, and the
    /// <see cref="NodeChangeKind.TransformChanged"/> event (fired by the transform write)
    /// carries them back out for the host to sync into records. <paramref name="modelRoot"/>
    /// is the model's root-node transform to undo (a placed reference does not take it); give
    /// it on the first call and later edits reuse the stored one.</summary>
    public void SetPlacement(NodePlacement placement, Matrix4? modelRoot = null)
    {
        if (modelRoot is { } root) _modelRoot = root;
        Placement = placement;
        ReapplyTransform();
    }

    /// <summary>The node's trigger-box half extents in Z-up world axes (the XPRM primitive's
    /// bounds), or null for nodes without an editable box. The gizmo's face handles edit
    /// from it; a host reads it back to sync the record's bounds.</summary>
    public System.Numerics.Vector3? Bounds { get; private set; }

    /// <summary>Sets the node's trigger-box half extents (Z-up world axes) and fires
    /// <see cref="NodeChangeKind.BoundsChanged"/> — the two-way edit point for bounds: a host
    /// pushes record changes here, the event carries them back out. The visual rebuild is the
    /// host's (its box meshes are its own); the session's face handles read the new extents
    /// on the next frame.</summary>
    public void SetBounds(System.Numerics.Vector3 halfExtents)
    {
        Bounds = halfExtents;
        Changed?.Invoke(this, new NodeChangedEventArgs(this, NodeChangeKind.BoundsChanged));
    }

    /// <summary>Writes through to every owned mesh's <see cref="GlMesh.IsHiddenByHost"/>.</summary>
    public bool Visible
    {
        get => _visible;
        set
        {
            if (_visible == value) return;
            _visible = value;
            foreach (var shape in _shapes) shape.Mesh.IsHiddenByHost = !value;
            Changed?.Invoke(this, new NodeChangedEventArgs(this, NodeChangeKind.VisibilityChanged));
        }
    }

    /// <summary>The meshes this node draws, one per shape (a reference can draw several).
    /// Partition slots stay on the mesh for hosts that want subshape granularity.</summary>
    public IReadOnlyList<SceneShape> Shapes => _shapes;

    /// <summary>Raised on the thread that made the change (the GL thread for session-driven
    /// changes); the host marshals to its UI thread.</summary>
    public event Action<SceneNode, NodeChangedEventArgs>? Changed;

    /// <summary>Stops reporting changes (the node left the graph); a host that kept the node
    /// must not keep firing into the graph.</summary>
    internal void Detach() => Changed = null;

    /// <summary>Attaches a mesh this node draws, with its subshape label (the model's shape
    /// name) when known. The installer calls this as it creates the meshes. Returns the
    /// shape so the caller can set <see cref="SceneShape.Pickable"/>.</summary>
    public SceneShape AddShape(GlMesh mesh, string? label)
    {
        // The installer may have set the model's transform already; the node's identity
        // transform must not clobber it.
        mesh.ModelTransform ??= _transform;
        mesh.IsHiddenByHost = !_visible;
        var shape = new SceneShape(mesh, label) { Node = this };
        _shapes.Add(shape);
        return shape;
    }

    internal void RemoveShapes(GlRenderer renderer)
    {
        foreach (var shape in _shapes) renderer.RemoveMesh(shape.Mesh);
        _shapes.Clear();
    }

    /// <summary>Removes and frees this node's meshes from the renderer and empties the
    /// node's shape list, so a host can swap the node's geometry in place (a grass rebuild
    /// after a landscape edit). The node itself stays in the graph.</summary>
    public void ClearShapes(GlRenderer renderer) => RemoveShapes(renderer);
}

/// <summary>One mesh a node draws, with its subshape label (the model's shape name) when known.
/// <see cref="Pickable"/> marks shapes the selection feature must ignore (an effect-shader
/// mist, say) while the shape keeps rendering.</summary>
public sealed class SceneShape
{
    private Matrix4? _animationDelta;

    internal SceneShape(GlMesh mesh, string? label)
    {
        Mesh = mesh;
        Label = label;
    }

    public GlMesh Mesh { get; }
    public string? Label { get; }

    /// <summary>The node drawing this shape (set by <see cref="SceneNode.AddShape"/>).</summary>
    internal SceneNode? Node { get; set; }

    /// <summary>The shape's ancestor chain from the NIF (root first, each node's static
    /// pose), which an animation player composes this shape's delta against. The installer
    /// sets it from the built mesh; null for a shape without a chain (a static prop).</summary>
    public IReadOnlyList<(string Name, NifNodePose Pose)>? AnimationChain { get; set; }

    /// <summary>Whether picking and hover may hit this shape. False for shapes that render
    /// but must not disturb selection — the installer sets this on a model's effect-shader
    /// shapes (<c>BSEffectShaderProperty</c>: mist, fog, glow). The selection highlight
    /// applies only to pickable shapes, so selecting a reference doesn't outline its effect
    /// geometry.</summary>
    public bool Pickable { get; set; } = true;

    /// <summary>Whether this shape is picked as a wireframe outline instead of by its
    /// triangles: a ray hits it only near one of its box edges — the twelve edges of its CPU
    /// bounds, within <see cref="ViewportPicker.EdgePickTolerancePx"/> screen pixels — and an
    /// area pick when a projected edge overlaps the rectangle. A bounds box's empty interior
    /// therefore never swallows clicks on the geometry inside or behind the box face: the
    /// box is clickable exactly where its outline is drawn, in the same depth order as
    /// everything else.</summary>
    public bool PickEdges { get; set; }

    /// <summary>Sets this shape's animation delta — the matrix an animation player composes
    /// in front of the node's transform (the movement of the NIF nodes this shape hangs
    /// under, in the model's root space; see <see cref="SkyRender.NifAnimation.ChainDelta"/>).
    /// A NIF animation drives one node's local transform per controlled block, so only the
    /// shapes under the animated nodes move — the rest of the model stays put. Null clears
    /// it. Fires nothing: an animation frame is a renderer-level visual, not a record edit.</summary>
    public void SetAnimationDelta(Matrix4? delta)
    {
        if (_animationDelta == delta) return;
        _animationDelta = delta;
        ReapplyTransform(Node?.Transform ?? Matrix4.Identity);
    }

    internal void ReapplyTransform(Matrix4 nodeTransform) =>
        Mesh.ModelTransform = _animationDelta is { } delta ? delta * nodeTransform : nodeTransform;
}

/// <summary>Tracks the placed things in the scene and maps them to the meshes they draw. The
/// session's scene-graph feature owns one; hosts add, move, hide and remove nodes, and the
/// graph applies the existing renderer primitives (<see cref="GlMesh.ModelTransform"/>,
/// <see cref="GlMesh.IsHiddenByHost"/>, <see cref="GlRenderer.RemoveMesh"/>) — no new renderer
/// capability needed.</summary>
public sealed class SceneGraph
{
    private readonly Dictionary<ulong, SceneNode> _nodes = new();
    private readonly GlRenderer _renderer;

    internal SceneGraph(GlRenderer renderer) => _renderer = renderer;

    public IEnumerable<SceneNode> Nodes => _nodes.Values;
    public int Count => _nodes.Count;
    public SceneNode? Find(ulong id) => _nodes.TryGetValue(id, out var node) ? node : null;

    /// <summary>Adds a node. The id must be free; the node starts with no shapes — the host
    /// (or the scene installer) attaches the meshes it creates for it.</summary>
    public SceneNode AddNode(ulong id, string label, NodeKind kind = NodeKind.Model, object? tag = null)
    {
        if (_nodes.ContainsKey(id)) throw new ArgumentException($"Scene node {id} ('{label}') already exists.");
        var node = new SceneNode(id, label, kind, tag);
        node.Changed += (_, args) => NodeChanged?.Invoke(args);
        _nodes[id] = node;
        NodeChanged?.Invoke(new NodeChangedEventArgs(node, NodeChangeKind.Added));
        return node;
    }

    /// <summary>Removes a node and its meshes from the renderer. False when the id is unknown.</summary>
    public bool RemoveNode(ulong id)
    {
        if (!_nodes.Remove(id, out var node)) return false;
        node.RemoveShapes(_renderer);
        node.Detach();
        NodeChanged?.Invoke(new NodeChangedEventArgs(node, NodeChangeKind.Removed));
        return true;
    }

    /// <summary>Renames a node (an external change renamed the record). Fires nothing —
    /// the label rides along on the next state event the node fires, and the host API's
    /// state sync reads it back there.</summary>
    public void SetNodeLabel(ulong id, string label)
    {
        if (!_nodes.TryGetValue(id, out var node)) return;
        node.Rename(label);
    }

    /// <summary>Puts a previously removed node back (an undo of a delete). The caller must
    /// have re-attached the node's meshes to the renderer and the node first — the meshes
    /// survive a remove, only the graph entry and the shape list go. Fires Added, so a host
    /// syncs the record's return like a fresh install.</summary>
    public void RestoreNode(SceneNode node)
    {
        _nodes[node.Id] = node;
        // RemoveNode detached the node's change handler; re-attach it so a restored node's
        // later edits still reach the graph and the host.
        node.Changed += (_, args) => NodeChanged?.Invoke(args);
        NodeChanged?.Invoke(new NodeChangedEventArgs(node, NodeChangeKind.Added));
    }

    /// <summary>Removes every node and its meshes.</summary>
    public void Clear()
    {
        foreach (var node in _nodes.Values)
        {
            node.RemoveShapes(_renderer);
            node.Detach();
        }
        _nodes.Clear();
    }

    /// <summary>Raised for adds, removes, transform and visibility changes.</summary>
    public event Action<NodeChangedEventArgs>? NodeChanged;
}
