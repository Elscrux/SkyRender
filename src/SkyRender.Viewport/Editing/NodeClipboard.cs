using OpenTK.Mathematics;
using SkyRender;
using SkyRender.Viewport.Scene;

namespace SkyRender.Viewport.Editing;

/// <summary>One node snapshot on the session's clipboard: the node's type and label, its
/// offset from the copied group's origin (Z-up world units), its rotation and scale, and a
/// template clone of every shape so each paste gets fresh meshes. Snapshots are owned by the
/// session's clipboard or by a one-shot duplicate and are disposed when no longer needed.</summary>
internal sealed class ClipboardNode
{
    public sealed class Shape
    {
        public required GlMesh Template { get; init; }
        public string? Label { get; init; }
        public bool Pickable { get; init; }
        public bool PickEdges { get; init; }
        public IReadOnlyList<(string Name, NifNodePose Pose)>? AnimationChain { get; init; }
    }

    public required string Label { get; init; }
    public required NodeKind Kind { get; init; }
    public required System.Numerics.Vector3 Offset { get; init; }
    public required System.Numerics.Vector3 RotationRadians { get; init; }
    public required float Scale { get; init; }
    public System.Numerics.Vector3? Bounds { get; init; }
    public bool Visible { get; init; } = true;
    public bool Selectable { get; init; } = true;
    public object? Tag { get; init; }
    public Matrix4? ModelRoot { get; init; }
    public IReadOnlyList<NifAnimationClip> Animations { get; init; } = [];
    public string? CurrentAnimation { get; init; }
    public required List<Shape> Shapes { get; init; }

    public void Dispose()
    {
        foreach (var shape in Shapes) shape.Template.Dispose();
    }
}
