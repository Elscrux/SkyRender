using FluentAssertions;
using OpenTK.Mathematics;
using SkyRender.Viewport;
using SkyRender.Viewport.Editing;
using SkyRender.Viewport.Input;
using SkyRender.Viewport.Scene;
using SkyRender.Viewport.Session;
using Xunit;

namespace SkyRender.Tests;

/// <summary>Editor action contracts: the grid-snap / top-view / grass / water keys and the
/// copy / paste / duplicate clipboard flow — all without a GL context (CPU-only meshes).</summary>
public class ViewportEditActionsTests
{
    private const int Width = 800;
    private const int Height = 600;

    private static ViewportSession NewSession()
    {
        var session = ViewportSession.Wrap(new GlRenderer())
            .WithSceneGraph()
            .WithSelection()
            .WithDebugDraw()
            .Build();
        session.Camera.Target = Vector3.Zero;
        session.Camera.Azimuth = 0f;
        session.Camera.Elevation = 0f;
        session.Camera.Distance = 100f;
        return session;
    }

    private static IViewportInputSink Sink(ViewportSession session) => session;

    private static void Press(ViewportSession session, ViewportKey key, ViewportKey? modifier = null, float dt = 0.016f)
    {
        var sink = Sink(session);
        if (modifier is { } mod) sink.KeyDown(mod);
        sink.KeyDown(key);
        session.Update(dt, Width, Height);
        sink.KeyUp(key);
        if (modifier is { } m) sink.KeyUp(m);
        session.Update(dt, Width, Height);
    }

    private static SceneNode AddPlacedNode(SceneGraph graph, ulong id,
        System.Numerics.Vector3 position, System.Numerics.Vector3? rotation = null, float scale = 1f)
    {
        var node = graph.AddNode(id, $"node{id}");
        node.AddShape(ViewportSelectionTests.TriangleMesh(), $"shape{id}");
        node.SetPlacement(new NodePlacement(position, rotation ?? System.Numerics.Vector3.Zero, scale));
        return node;
    }

    // ---- key toggles ----

    [Fact]
    public void Session_ControlQ_TogglesGridSnapWithoutFlyingDown()
    {
        var session = NewSession();
        var targetBefore = session.Camera.Target;
        session.Gizmo.GridSnapEnabled.Should().BeFalse();

        Press(session, ViewportKey.Q, ViewportKey.LeftControl, dt: 0.25f);
        session.Gizmo.GridSnapEnabled.Should().BeTrue("Ctrl+Q toggles grid snapping");
        session.Camera.Target.Should().Be(targetBefore, "Q's fly-down stands down while Ctrl is held");

        Press(session, ViewportKey.Q, ViewportKey.LeftControl, dt: 0.25f);
        session.Gizmo.GridSnapEnabled.Should().BeFalse("Ctrl+Q toggles back");
        session.Dispose();
    }

    [Fact]
    public void Session_ControlT_TogglesTopViewAndPlainTStaysScale()
    {
        var session = NewSession();
        session.Camera.Azimuth = 35f;
        session.Camera.Elevation = 22f;
        session.Camera.Distance = 150f;
        var target = new Vector3(1f, 2f, 3f);
        session.Camera.Target = target;
        session.TransformMode = TransformMode.Rotate;

        Press(session, ViewportKey.T, ViewportKey.LeftControl);
        session.TopViewActive.Should().BeTrue();
        session.Camera.Azimuth.Should().Be(0f, "top view looks north-up");
        session.Camera.Elevation.Should().BeApproximately(ViewportNavigation.TopViewElevation, 0.001f);
        session.Camera.Distance.Should().Be(150f, "top view keeps the distance");
        session.Camera.Target.Should().Be(target, "top view keeps the target");
        session.TransformMode.Should().Be(TransformMode.Rotate, "Ctrl+T does not switch to scale");

        Press(session, ViewportKey.T, ViewportKey.LeftControl);
        session.TopViewActive.Should().BeFalse();
        session.Camera.Azimuth.Should().Be(35f, "toggling back restores the previous angle");
        session.Camera.Elevation.Should().Be(22f);

        Press(session, ViewportKey.T);
        session.TransformMode.Should().Be(TransformMode.Scale, "plain T stays the scale mode");
        session.Dispose();
    }

    [Fact]
    public void Session_TopView_FromFirstPerson_ReturnsToOrbitAndRestoresTheAngle()
    {
        var session = NewSession();
        session.Camera.Azimuth = 120f;
        session.Camera.Elevation = 10f;
        session.NavigationMode = NavigationMode.FirstPerson;

        Press(session, ViewportKey.T, ViewportKey.LeftControl);
        session.NavigationMode.Should().Be(NavigationMode.Orbit);
        session.TopViewActive.Should().BeTrue();

        Press(session, ViewportKey.T, ViewportKey.LeftControl);
        session.TopViewActive.Should().BeFalse();
        session.Camera.Azimuth.Should().Be(120f);
        session.Camera.Elevation.Should().Be(10f);
        session.Dispose();
    }

    // ---- copy / paste / duplicate ----

    [Fact]
    public void CopyPaste_CtrlCThenCtrlV_PastesAtTheNewAnchorKeepingLocalOffsetsAndTransform()
    {
        var session = NewSession();
        var scene = session.Scene!;
        var a = AddPlacedNode(scene, 1, new System.Numerics.Vector3(0f, 0f, 0f));
        var b = AddPlacedNode(scene, 2, new System.Numerics.Vector3(20f, 0f, 0f),
            new System.Numerics.Vector3(0f, 0f, 0.75f), 2.5f);
        var c = AddPlacedNode(scene, 3, new System.Numerics.Vector3(100f, 50f, 10f));

        // Copy the pair A+B (their group origin is (10, 0, 0)).
        session.Selection!.Replace([a.Id, b.Id]);
        Press(session, ViewportKey.C, ViewportKey.LeftControl);
        session.ClipboardCount.Should().Be(2);
        scene.Count.Should().Be(3, "copy creates no nodes");
        session.CanUndo.Should().Be(0, "copy is not an undo step");

        // Select C and paste: the group is anchored at C's pivot (100, 50, 10).
        session.Selection.Replace([c.Id]);
        Press(session, ViewportKey.V, ViewportKey.LeftControl);

        scene.Count.Should().Be(5);
        var created = scene.Nodes.Where(n => n.Id is not (1 or 2 or 3)).OrderBy(n => n.Placement!.Position.X).ToList();
        created.Should().HaveCount(2);
        created[0].Placement!.Position.Should().Be(new System.Numerics.Vector3(90f, 50f, 10f), "A keeps its -10 offset from the group origin");
        created[1].Placement!.Position.Should().Be(new System.Numerics.Vector3(110f, 50f, 10f), "B keeps its +10 offset from the group origin");
        created[1].Placement!.RotationRadians.Should().Be(new System.Numerics.Vector3(0f, 0f, 0.75f));
        created[1].Placement!.Scale.Should().Be(2.5f);
        created[0].Label.Should().Be("node1");
        created[0].Shapes[0].Label.Should().Be("shape1");

        session.Selection!.Nodes.Should().BeEquivalentTo(created.Select(n => n.Id), "the pasted nodes become the selection");
        session.CanUndo.Should().Be(1);

        session.Undo();
        scene.Count.Should().Be(3, "undo removes the pasted nodes");
        session.Redo();
        scene.Count.Should().Be(5, "redo puts them back");
        session.Dispose();
    }

    [Fact]
    public void CopyPaste_ClonesTheMeshesSoEditsDoNotLeakBetweenCopies()
    {
        var session = NewSession();
        var scene = session.Scene!;
        var node = AddPlacedNode(scene, 1, new System.Numerics.Vector3(5f, 6f, 7f));
        session.Selection!.Add(node.Id);

        Press(session, ViewportKey.C, ViewportKey.LeftControl);
        Press(session, ViewportKey.V, ViewportKey.LeftControl);

        var pasted = scene.Nodes.Single(n => n.Id != node.Id);
        pasted.Placement!.Position.Should().Be(node.Placement!.Position, "a single object pastes at the selection anchor");
        var originalMesh = node.Shapes[0].Mesh;
        var pastedMesh = pasted.Shapes[0].Mesh;
        ReferenceEquals(originalMesh, pastedMesh).Should().BeFalse("the paste gets its own mesh");
        pastedMesh.CpuPositions!.Should().NotBeSameAs(originalMesh.CpuPositions);
        pastedMesh.CpuPositions![0].Should().Be(originalMesh.CpuPositions![0]);
        pastedMesh.ShowOutline.Should().BeTrue("the pasted copy is selected and outlined");
        originalMesh.ShowOutline.Should().BeFalse("the original lost selection when the paste replaced it");

        pastedMesh.CpuPositions[0] = new System.Numerics.Vector3(99f, 99f, 99f);
        originalMesh.CpuPositions![0].Should().NotBe(new System.Numerics.Vector3(99f, 99f, 99f));
        session.Dispose();
    }

    [Fact]
    public void CopyPaste_WithNothingSelected_FallsBackToTheCameraTarget()
    {
        var session = NewSession();
        var scene = session.Scene!;
        var node = AddPlacedNode(scene, 1, new System.Numerics.Vector3(4f, 5f, 6f));
        session.Selection!.Add(node.Id);
        Press(session, ViewportKey.C, ViewportKey.LeftControl);

        // Clear the selection; with no orbit anchor the camera target is the paste anchor.
        session.Selection.Clear();
        var meshTarget = new Vector3(1f, 10f, 2f);
        session.Camera.Target = meshTarget;
        Press(session, ViewportKey.V, ViewportKey.LeftControl);

        var pasted = scene.Nodes.Single(n => n.Id != node.Id);
        var expected = SkyRender.World.ReferencePlacement.ToWorldSpace(meshTarget);
        pasted.Placement!.Position.Should().Be(expected, "with no selection the paste anchors at the camera target");
        session.Dispose();
    }

    [Fact]
    public void Duplicate_CtrlD_CopiesInPlaceAndUndoRedoRewiresTheNodeEvents()
    {
        var session = NewSession();
        var scene = session.Scene!;
        var rotation = new System.Numerics.Vector3(0.1f, 0.2f, 0.3f);
        var node = AddPlacedNode(scene, 1, new System.Numerics.Vector3(12f, 34f, 56f), rotation, 1.75f);
        session.Selection!.Add(node.Id);

        Press(session, ViewportKey.D, ViewportKey.LeftControl);
        scene.Count.Should().Be(2);
        session.CanUndo.Should().Be(1);
        session.ClipboardCount.Should().Be(0, "duplicate does not touch the clipboard");
        var copy = scene.Nodes.Single(n => n.Id != node.Id);
        copy.Placement.Should().Be(node.Placement, "duplicate copies rotation and scale too");
        copy.Shapes[0].Mesh.Should().NotBeSameAs(node.Shapes[0].Mesh);
        session.Selection!.Nodes.Should().Equal(copy.Id);

        session.Undo();
        scene.Count.Should().Be(1);
        session.Redo();
        scene.Count.Should().Be(2);

        // RemoveNode detached the restored node's handler; redo must have re-attached it.
        NodeChangeKind? kind = null;
        scene.NodeChanged += args => kind = args.Kind;
        var restored = scene.Find(copy.Id)!;
        restored.SetPlacement(restored.Placement! with { Scale = 3f });
        kind.Should().Be(NodeChangeKind.TransformChanged, "a restored node still reports changes to the graph");
        session.Dispose();
    }

    [Fact]
    public void CopyPaste_EmptyClipboard_IsANoOp()
    {
        var session = NewSession();
        var scene = session.Scene!;
        AddPlacedNode(scene, 1, System.Numerics.Vector3.Zero);

        Press(session, ViewportKey.V, ViewportKey.LeftControl);
        scene.Count.Should().Be(1);
        session.CanUndo.Should().Be(0);
        session.Dispose();
    }
}
