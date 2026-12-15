using System;
using System.IO;
using System.Linq;
using System.Numerics;
using FluentAssertions;
using NiflySharp;
using NiflySharp.Blocks;
using NiflySharp.Enums;
using NiflySharp.Structs;
using OpenTK.Mathematics;
using Vector3 = System.Numerics.Vector3;
using Quaternion = System.Numerics.Quaternion;
using TKV3 = OpenTK.Mathematics.Vector3;
using Xunit;

namespace SkyRender.Tests;

/// <summary><see cref="NifAnimation"/>: clip extraction from a synthetic NIF, the player's
/// sampling, and the chain delta math — the matrix that moves a baked mesh with its
/// animated node chain.</summary>
public class NifAnimationTests
{
    private static readonly Vector3 AOffset = new(5f, 0f, 0f);

    /// <summary>A NIF: root → node "A" (offset (5,0,0)) → node "B" (offset (0,2,0)), plus a
    /// controller sequence animating the given nodes with translation keys from their
    /// static offset to offset + (10,0,0) over 2 seconds (or, with <paramref name="rotationOnly"/>,
    /// rotation keys only — the channels the clip does not drive must hold the static pose).</summary>
    private static NifFile BuildNif(bool rotationOnly = false, params string[] animatedNodes)
    {
        var nif = new NifFile(NiVersion.GetSSE(), withRootNode: true);
        var root = nif.GetRootNode();
        root.Name = new NiStringRef("root");
        var a = new NiNode { Translation = AOffset, Name = new NiStringRef("A") };
        nif.AddBlock(a);
        root.Children.AddBlockRef(nif.GetBlockIndex(a, out int aIndex) ? aIndex : 0);
        var b = new NiNode { Translation = new Vector3(0f, 2f, 0f), Name = new NiStringRef("B") };
        nif.AddBlock(b);
        a.Children.AddBlockRef(nif.GetBlockIndex(b, out int bIndex) ? bIndex : 0);

        var sequence = new NiControllerSequence();
        nif.AddBlock(sequence);
        sequence.Name = new NiStringRef("open");
        sequence.StopTime = 2f;
        sequence.ControlledBlocks = new List<ControlledBlock>();
        var manager = new NiControllerManager();
        nif.AddBlock(manager);
        root.Controller = new NiBlockRef<NiTimeController>(
            nif.GetBlockIndex(manager, out int managerIndex) ? managerIndex : 0);
        manager.ControllerSequences = new NiBlockRefArray<NiControllerSequence>();
        manager.ControllerSequences.AddBlockRef(
            nif.GetBlockIndex(sequence, out int sequenceIndex) ? sequenceIndex : 0);
        sequence.Manager = new NiBlockPtr<NiControllerManager>(managerIndex);
        foreach (var node in animatedNodes)
        {
            var data = new NiKeyframeData();
            nif.AddBlock(data);
            if (rotationOnly)
            {
                data.RotationType = KeyType.LINEAR_KEY;
                data.QuaternionKeys = new List<QuatKey<Quaternion>>
                {
                    new QuatKey<Quaternion> { Time = 0f, Value = Quaternion.Identity },
                    new QuatKey<Quaternion> { Time = 2f, Value = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI) },
                };
            }
            else
            {
                var translations = data.Translations;
                translations.Interpolation = KeyType.LINEAR_KEY;
                translations.NumKeys = 2;
                translations.Keys = new List<Key<Vector3>>
                {
                    new Key<Vector3> { Time = 0f, Value = Vector3.Zero },
                    new Key<Vector3> { Time = 2f, Value = new Vector3(10f, 0f, 0f) },
                };
                data.Translations = translations;
            }
            var interpolator = new NiTransformInterpolator();
            nif.AddBlock(interpolator);
            interpolator.Data = new NiBlockRef<NiTransformData>(
                nif.GetBlockIndex(data, out int dataIndex) ? dataIndex : 0);
            sequence.ControlledBlocks.Add(new ControlledBlock
            {
                NodeName = new NiStringRef(node),
                Interpolator = new NiBlockRef<NiInterpolator>(
                    nif.GetBlockIndex(interpolator, out int interpIndex) ? interpIndex : 0),
            });
        }

        return nif;
    }

    private static LoadedNif NifWithAnimation(params string[] animatedNodes) =>
        NifWith(rotationOnly: false, animatedNodes);

    private static LoadedNif NifWith(bool rotationOnly, params string[] animatedNodes)
    {
        var nif = BuildNif(rotationOnly, animatedNodes);
        using var stream = new MemoryStream();
        nif.Save(stream, new NifFileSaveOptions());
        return NifAccess.Load(stream.ToArray())!;
    }

    private static (string Name, NifNodePose Pose)[] Chain() =>
    [
        ("root", NifNodePose.Identity),
        ("A", new NifNodePose(AOffset, Quaternion.Identity, 1f)),
        ("B", new NifNodePose(new Vector3(0f, 2f, 0f), Quaternion.Identity, 1f)),
    ];

    // ---- extraction ----

    [Fact]
    public void Extract_ReadsTheClipsTracks()
    {
        using var nif = NifWithAnimation("A");
        var clips = NifAnimation.Extract(nif);

        clips.Should().HaveCount(1);
        var clip = clips[0];
        clip.Name.Should().Be("open");
        clip.Duration.Should().BeApproximately(2f, 1e-4f);
        clip.Tracks.Should().ContainSingle();
        var track = clip.Tracks[0];
        track.NodeName.Should().Be("A");
        track.Translation.Should().HaveCount(2);
        track.Translation[1].Value.Should().Be(new Vector3(10f, 0f, 0f));
    }

    [Fact]
    public void Extract_WithoutAnimation_ReturnsNothing()
    {
        using var nif = NifWithAnimation();
        NifAnimation.Extract(nif).Should().BeEmpty();
    }

    [Fact]
    public void Extract_FillsChannelsTheClipDoesNotDrive_FromTheNodesStaticPose()
    {
        // A rotates (rotation keys only); its translation and scale are not driven, so they
        // must hold the node's static pose — not zero/identity (the engine seeds the
        // evaluated transform from the node's current local transform).
        using var nif = NifWith(rotationOnly: true, "A");
        var clips = NifAnimation.Extract(nif);

        var track = clips.Should().ContainSingle().Which.Tracks.Should().ContainSingle().Which;
        track.Rotation.Should().HaveCount(2);
        track.Translation.Should().ContainSingle();
        track.Translation[0].Value.Should().Be(AOffset);
        track.Scale.Should().ContainSingle();
        track.Scale[0].Value.Should().Be(1f);
    }

    // ---- player ----

    [Fact]
    public void Player_SamplesBetweenKeys()
    {
        using var nif = NifWithAnimation("A");
        var clip = NifAnimation.Extract(nif)[0];
        var player = new NifAnimationPlayer(clip, loop: false);

        player.Evaluate()["A"].Translation.Should().Be(Vector3.Zero);
        player.Advance(1f);
        player.Evaluate()["A"].Translation.Should().Be(new Vector3(5f, 0f, 0f));
        player.Advance(1f);
        player.Evaluate()["A"].Translation.Should().Be(new Vector3(10f, 0f, 0f));
        player.Finished.Should().BeTrue("a clamped clip stops at its end");
        player.Advance(1f);
        player.Evaluate()["A"].Translation.Should().Be(new Vector3(10f, 0f, 0f), "the last frame holds");
    }

    [Fact]
    public void Player_LoopWraps()
    {
        using var nif = NifWithAnimation("A");
        var clip = NifAnimation.Extract(nif)[0];
        var player = new NifAnimationPlayer(clip, loop: true);

        player.Advance(2.5f);
        player.Time.Should().BeApproximately(0.5f, 1e-4f);
        player.Finished.Should().BeFalse();
        player.Evaluate()["A"].Translation.Should().Be(new Vector3(2.5f, 0f, 0f));
    }

    // ---- chain delta ----

    [Fact]
    public void ChainDelta_AnimatedPoseEqualsStatic_IsIdentity()
    {
        var chain = Chain();
        var animated = new Dictionary<string, NifNodePose>
        {
            ["A"] = chain[1].Pose,
        };

        var delta = NifAnimation.ChainDelta(chain, animated);
        var point = new TKV3(3f, 7f, 1f);
        var moved = TKV3.TransformPosition(point, delta);
        (moved - point).Length.Should().BeLessThan(1e-4f, "animating a node to its own pose moves nothing");
    }

    [Fact]
    public void ChainDelta_Translation_MovesEveryPointByTheOffset()
    {
        var chain = Chain();
        var animated = new Dictionary<string, NifNodePose>
        {
            ["A"] = chain[1].Pose with { Translation = AOffset + new Vector3(10f, 0f, 0f) },
        };

        var delta = NifAnimation.ChainDelta(chain, animated);
        var point = new TKV3(3f, 7f, 1f);
        var moved = TKV3.TransformPosition(point, delta);
        (moved - (point + new TKV3(10f, 0f, 0f))).Length.Should().BeLessThan(1e-4f);
    }

    [Fact]
    public void ChainDelta_Rotation_TurnsAboutTheAnimatedNodesPivot()
    {
        // A rotates 90° about Z at its own pivot (5,0,0): the pivot stays, a point 1 unit
        // +Y of it swings to 1 unit −X of it.
        var chain = Chain();
        var quarter = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f);
        var animated = new Dictionary<string, NifNodePose>
        {
            ["A"] = new NifNodePose(AOffset, quarter, 1f),
        };

        var delta = NifAnimation.ChainDelta(chain, animated);
        var pivot = TKV3.TransformPosition(new TKV3(AOffset.X, AOffset.Y, AOffset.Z), delta);
        (pivot - new TKV3(AOffset.X, AOffset.Y, AOffset.Z)).Length.Should().BeLessThan(1e-3f, "the node's own pivot does not move");

        var beside = TKV3.TransformPosition(new TKV3(AOffset.X, AOffset.Y + 1f, AOffset.Z), delta);
        (beside - new TKV3(AOffset.X - 1f, AOffset.Y, AOffset.Z)).Length.Should().BeLessThan(1e-3f);
    }

    [Fact]
    public void ChainDelta_RootAnimated_MovesTheWholeModel()
    {
        // The root itself translates: every point moves, no pivot anywhere.
        var chain = Chain();
        var animated = new Dictionary<string, NifNodePose>
        {
            ["root"] = new NifNodePose(new Vector3(0f, 0f, 4f), Quaternion.Identity, 1f),
        };

        var delta = NifAnimation.ChainDelta(chain, animated);
        var point = TKV3.TransformPosition(new TKV3(3f, 7f, 1f), delta);
        (point - new TKV3(3f, 7f, 5f)).Length.Should().BeLessThan(1e-4f);
    }

    [Fact]
    public void ChainDelta_DeepNodeUnderAnimatedParent_NestsTheDeltas()
    {
        // A translates +10 X and its child B rotates 90° about Z at B's own pivot: a point
        // at B's pivot rides A's translation; a point beside B's pivot also swings.
        var chain = Chain();
        var quarter = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f);
        var animated = new Dictionary<string, NifNodePose>
        {
            ["A"] = chain[1].Pose with { Translation = AOffset + new Vector3(10f, 0f, 0f) },
            ["B"] = new NifNodePose(chain[2].Pose.Translation, quarter, 1f),
        };

        var delta = NifAnimation.ChainDelta(chain, animated);
        // The delta acts on baked vertices (root space): B's pivot bakes to A's offset + B's own.
        var bPivot = new TKV3(AOffset.X, AOffset.Y + 2f, AOffset.Z);
        var movedPivot = TKV3.TransformPosition(bPivot, delta);
        (movedPivot - (bPivot + new TKV3(10f, 0f, 0f))).Length.Should().BeLessThan(1e-3f,
            "B's pivot rides A's translation and does not swing with B's own rotation");

        var beside = TKV3.TransformPosition(bPivot + new TKV3(1f, 0f, 0f), delta);
        (beside - (bPivot + new TKV3(10f, 1f, 0f))).Length.Should().BeLessThan(1e-3f,
            "a point beside B's pivot swings with B's rotation (+X → +Y for a +90° Z turn)");
    }

    [Fact]
    public void ChainDelta_NoAnimatedNode_IsIdentity()
    {
        var delta = NifAnimation.ChainDelta(Chain(), new Dictionary<string, NifNodePose>());
        delta.Should().Be(Matrix4.Identity);
    }

    // ---- mesh-space re-expression ----

    [Fact]
    public void ToMeshSpaceDelta_ReexpressesTheNifVerticalAsTheMeshVertical()
    {
        // The farmhouse door probe: the Open sequence swings the leaf about the NIF's Z
        // (vertical) about the hinge at (48, 4, 88). The builder bakes vertices into Y-up
        // mesh space with (x, y, z) -> (x, z, -y), so the delta must be conjugated through
        // that swap: the NIF's vertical becomes the mesh's +Y, and the hinge lands at
        // (48, 88, -4) — the leaf's edge, mid-height, mid-thickness.
        var pivot = new TKV3(48f, 4f, 88f);
        var zUpDelta = Matrix4.CreateTranslation(-pivot) * Matrix4.CreateRotationZ(MathF.PI / 2f)
                     * Matrix4.CreateTranslation(pivot);

        var meshDelta = SkyRender.Viewport.Animation.NodeAnimation.ToMeshSpaceDelta(zUpDelta);

        // The NIF's vertical (mesh +Y) is the rotation axis: the hinge is fixed. A point on
        // the leaf's width axis (mesh +X from the pivot) swings into the mesh's −Z (the
        // Z-up +Y the Z turn maps to, swapped into mesh space).
        var hinge = TKV3.TransformPosition(new TKV3(48f, 88f, -4f), meshDelta);
        hinge.X.Should().BeApproximately(48f, 1e-3f);
        hinge.Y.Should().BeApproximately(88f, 1e-3f);
        hinge.Z.Should().BeApproximately(-4f, 1e-3f);
        var swung = TKV3.TransformPosition(new TKV3(48f + 10f, 88f, -4f), meshDelta);
        swung.X.Should().BeApproximately(48f, 1e-3f);
        swung.Y.Should().BeApproximately(88f, 1e-3f);
        swung.Z.Should().BeApproximately(-14f, 1e-3f);
    }

    // ---- builder chain capture ----

    [Fact]
    public void Builder_CapturesTheNodeChain()
    {
        using var nif = NifWithAnimation("A");
        // The builder's CaptureNodeChain walks a shape's ancestors root first; B stands in
        // for the shape here, so its chain is its ancestors (root, A) — B itself is the
        // shape's parent in a real file and lands in the chain the same way A does.
        var b = nif.File.Blocks.OfType<NiNode>().First(node => NifAccess.Name(node) == "B");

        var chain = CaptureChain(nif.File, b);
        chain.Should().NotBeNull();
        chain!.Select(c => c.Name).Should().Equal(["root", "A"]);
        chain[1].Pose.Translation.Should().Be(AOffset);
    }

    private static IReadOnlyList<(string Name, NifNodePose Pose)>? CaptureChain(NifFile nif, NiNode node)
    {
        var list = new List<(string, NifNodePose)>();
        var parent = NifAccess.ParentNode(nif, node);
        while (parent is not null)
        {
            var name = NifAccess.Name(parent);
            if (string.IsNullOrEmpty(name)) return null;
            list.Add((name, new NifNodePose(parent.Translation, NifAnimation.QuaternionOf(parent.Rotation), parent.Scale)));
            parent = NifAccess.ParentNode(nif, parent);
        }
        list.Reverse();
        return list;
    }
}




