using FluentAssertions;
using OpenTK.Mathematics;
using SkyRender.Viewport.Host;
using SkyRender.Viewport.Scene;
using SkyRender.Viewport.Session;
using Xunit;
using NQuaternion = System.Numerics.Quaternion;
using NVector3 = System.Numerics.Vector3;

namespace SkyRender.Tests;

/// <summary>The per-reference animation surface: a node's clip list, selecting the clip
/// that plays (only the shapes its animated nodes carry move), stopping, and the host
/// API's animation section.</summary>
public class AnimationSelectionTests
{
    private static readonly NVector3 AOffset = new(5f, 0f, 0f);

    private static NifAnimationClip Clip(string name) => new(name, 2f,
    [
        new NifAnimationTrack("A",
            [new NifQuatKey(0f, NQuaternion.Identity), new NifQuatKey(2f, NQuaternion.CreateFromAxisAngle(NVector3.UnitZ, MathF.PI))],
            [new NifVector3Key(0f, AOffset), new NifVector3Key(2f, AOffset + new NVector3(10f, 0f, 0f))],
            []),
    ]);

    private static readonly IReadOnlyList<(string Name, NifNodePose Pose)> ChainA =
    [
        ("root", NifNodePose.Identity),
        ("A", new NifNodePose(AOffset, NQuaternion.Identity, 1f)),
    ];

    private static readonly IReadOnlyList<(string Name, NifNodePose Pose)> ChainStatic =
    [
        ("root", NifNodePose.Identity),
        ("frame", new NifNodePose(new NVector3(0f, 1f, 0f), NQuaternion.Identity, 1f)),
    ];

    private static GlMesh Mesh() => new()
    {
        CpuPositions =
        [
            new System.Numerics.Vector3(-10f, -10f, 0f),
            new System.Numerics.Vector3(10f, -10f, 0f),
            new System.Numerics.Vector3(0f, 10f, 0f),
        ],
    };

    private static (ViewportSession Session, SceneNode Node, SceneShape Animated, SceneShape Static) NewNode()
    {
        var session = ViewportSession.Wrap(new GlRenderer()).WithSceneGraph().Build();
        var node = session.Scene!.AddNode(1, "door");
        var animated = node.AddShape(Mesh(), "leaf");
        animated.AnimationChain = ChainA;
        var frame = node.AddShape(Mesh(), "frame");
        frame.AnimationChain = ChainStatic;
        node.SetAnimations([Clip("Open"), Clip("Close")]);
        return (session, node, animated, frame);
    }

    private static void Drain(ViewportSession session, int frames = 30)
    {
        for (int i = 0; i < frames; i++) session.Update(0.016f, 800, 600);
    }

    [Fact]
    public void PlayAnimation_AttachesThePlayer_AndMovesOnlyTheTargetedShapes()
    {
        var (session, node, animated, frame) = NewNode();
        var staticTransform = frame.Mesh.ModelTransform;

        node.PlayAnimation("Open").Should().BeTrue();
        node.CurrentAnimation.Should().Be("Open");
        node.Player.Should().NotBeNull();

        Drain(session);

        animated.Mesh.ModelTransform.Should().NotBe(staticTransform,
            "the animated leaf swings with its chain's delta");
        frame.Mesh.ModelTransform.Should().Be(staticTransform,
            "the clip does not animate the frame's chain — it stays put");
        session.Dispose();
    }

    [Fact]
    public void PlayAnimation_UnknownClip_ReturnsFalse_AndStopsTheCurrentOne()
    {
        var (session, node, animated, _) = NewNode();
        node.PlayAnimation("Open").Should().BeTrue();
        Drain(session, 5);
        var midSwing = animated.Mesh.ModelTransform;

        node.PlayAnimation("Nope").Should().BeFalse();
        node.CurrentAnimation.Should().BeNull();
        node.Player.Should().BeNull();
        animated.Mesh.ModelTransform.Should().Be(node.Transform,
            "stopping clears the shape's delta — the shape snaps back to the placement");
        midSwing.Should().NotBe(node.Transform);
        session.Dispose();
    }

    [Fact]
    public void PlayAnimation_Null_StopsAndReturnsTrue()
    {
        var (session, node, animated, _) = NewNode();
        node.PlayAnimation("Open").Should().BeTrue();
        Drain(session, 5);

        node.PlayAnimation(null).Should().BeTrue();
        node.CurrentAnimation.Should().BeNull();
        animated.Mesh.ModelTransform.Should().Be(node.Transform);
        session.Dispose();
    }

    [Fact]
    public void CanPlay_ReportsWhatPlayAnimationWouldAccept()
    {
        var (session, node, _, _) = NewNode();
        node.CanPlay("open").Should().BeTrue("clip names match case-insensitively");
        node.CanPlay("Close").Should().BeTrue();
        node.CanPlay("Nope").Should().BeFalse();
        node.CanPlay(null).Should().BeFalse("null is the stop request, not a clip");
        session.Dispose();
    }

    [Fact]
    public void PlayAnimation_ClipThatAnimatesNoChain_ReturnsFalse()
    {
        var session = ViewportSession.Wrap(new GlRenderer()).WithSceneGraph().Build();
        var node = session.Scene!.AddNode(1, "static");
        var shape = node.AddShape(Mesh(), null);
        shape.AnimationChain = ChainStatic;
        node.SetAnimations([Clip("Open")]);
        node.PlayAnimation("Open").Should().BeFalse("the clip animates 'A', which no chain carries");
        node.Player.Should().BeNull();
        session.Dispose();
    }

    // ---- host API ----

    [Fact]
    public void Host_AnimationSection_SpeaksClipNames()
    {
        var (session, node, _, _) = NewNode();
        var key = new RecordKey("Test.esp", 0x800);
        session.Host.RegisterReference(key, node.Id);

        session.Host.GetAnimations(key).Should().BeEquivalentTo(["Open", "Close"]);
        session.Host.GetCurrentAnimation(key).Should().BeNull();

        session.Host.PlayAnimation(key, "Open").Should().BeTrue();
        Drain(session);
        session.Host.GetCurrentAnimation(key).Should().Be("Open",
            "the play is posted to the GL thread; the current clip reads back after a frame");

        session.Host.PlayAnimation(key, "Nope").Should().BeFalse();
        session.Host.GetCurrentAnimation(key).Should().Be("Open",
            "a rejected play leaves the current animation running");

        session.Host.PlayAnimation(key, null).Should().BeTrue();
        Drain(session);
        session.Host.GetCurrentAnimation(key).Should().BeNull();

        var unknown = new RecordKey("Test.esp", 0x999);
        session.Host.GetAnimations(unknown).Should().BeEmpty();
        session.Host.PlayAnimation(unknown, "Open").Should().BeFalse();
        session.Dispose();
    }
}
