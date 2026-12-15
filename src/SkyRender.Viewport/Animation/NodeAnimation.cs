using OpenTK.Mathematics;
using SkyRender.Viewport.Scene;

namespace SkyRender.Viewport.Animation;

/// <summary>A per-node animation the session advances once per frame. The installer
/// attaches a player to a <see cref="SceneNode"/> (<see cref="SceneNode.Player"/>); the
/// session calls <see cref="Advance"/> every frame and the player applies its poses back
/// through the shapes it targets (a NIF animation through
/// <see cref="SceneShape.SetAnimationDelta"/>).</summary>
public interface IAnimationPlayer
{
    /// <summary>Advances the animation by <paramref name="dt"/> seconds and applies the
    /// result to the shapes it plays on.</summary>
    void Advance(float dt);
}

/// <summary>Plays one <see cref="NifAnimationClip"/> on a model's shapes: evaluates the
/// clip's tracks each frame and composes each target shape's own chain delta in front of
/// the node's transform.
///
/// <para>A NIF animation drives one node's local transform per controlled block
/// (NiControllerSequence → NiTransformInterpolator → the named NiAVObject), so only the
/// geometry under the animated nodes moves — the rest of the model stays put. Each target
/// is a shape with the node chain it hangs under (the
/// <see cref="NifMeshBuilder.BuiltMesh.NodeChain"/> the builder captured, root first, with
/// each node's static pose from the file); its delta is that chain's
/// <see cref="NifAnimation.ChainDelta"/>. Shapes whose chain the clip does not animate are
/// not targets and never move.</para></summary>
public sealed class NodeAnimation : IAnimationPlayer
{
    /// <summary>The builder bakes NIF geometry (Z-up) into the renderer's Y-up mesh space
    /// with the (x, y, z) → (x, z, −y) swap — RotX(−90°) for row vectors. A chain delta is
    /// computed in the NIF's Z-up root space (the chain poses are raw NIF transforms), so it
    /// must be re-expressed in mesh space before it composes onto the mesh transform:
    /// <c>delta_mesh = RotX(+90°) · delta_zup · RotX(−90°)</c>. Without the conjugation a
    /// door's vertical hinge swing rotates about the mesh's Z axis about a pivot displaced
    /// through the un-swapped translation — the wrong axis and the wrong direction.</summary>
    private static readonly Matrix4 FromMeshSpace = Matrix4.CreateRotationX(MathF.PI / 2f);
    private static readonly Matrix4 ToMeshSpace = Matrix4.CreateRotationX(-MathF.PI / 2f);

    /// <summary>Re-expresses a chain delta from the NIF's Z-up root space in the renderer's
    /// Y-up mesh space (see the class doc).</summary>
    public static Matrix4 ToMeshSpaceDelta(Matrix4 zUpDelta) =>
        FromMeshSpace * zUpDelta * ToMeshSpace;

    private readonly IReadOnlyList<(SceneShape Shape, IReadOnlyList<(string Name, NifNodePose Pose)> Chain)> _targets;
    private readonly NifAnimationPlayer _player;

    public NodeAnimation(NifAnimationClip clip,
        IReadOnlyList<(SceneShape Shape, IReadOnlyList<(string Name, NifNodePose Pose)> Chain)> targets,
        bool loop = true)
    {
        _player = new NifAnimationPlayer(clip, loop);
        _targets = targets ?? throw new ArgumentNullException(nameof(targets));
    }

    /// <summary>The clip player (its clock, its <see cref="NifAnimationPlayer.Finished"/>).</summary>
    public NifAnimationPlayer Player => _player;

    public void Advance(float dt)
    {
        _player.Advance(dt);
        var poses = _player.Evaluate();
        foreach (var (shape, chain) in _targets)
            shape.SetAnimationDelta(ToMeshSpaceDelta(NifAnimation.ChainDelta(chain, poses)));
    }

    /// <summary>Stops the animation and clears every target's delta (the shapes snap back
    /// to the node's placement).</summary>
    public void Stop()
    {
        _player.Restart();
        foreach (var (shape, _) in _targets) shape.SetAnimationDelta(null);
    }
}
