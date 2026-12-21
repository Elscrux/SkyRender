using FluentAssertions;
using OpenTK.Mathematics;
using SkyRender.Viewport;
using SkyRender.Viewport.Editing;
using SkyRender.Viewport.Input;
using SkyRender.Viewport.Scene;
using SkyRender.Viewport.Selection;
using SkyRender.Viewport.Session;
using Xunit;

namespace SkyRender.Tests;

/// <summary>The selection feature's contracts: CPU picking math (ray and area), the
/// selection set's state and highlight write-through, and the session's click / drag /
/// hover semantics — all without a GL context.</summary>
public class ViewportSelectionTests
{
    private const int Width = 800;
    private const int Height = 600;

    private static OrbitCamera CameraLookingAtOrigin()
    {
        var camera = new OrbitCamera
        {
            Target = Vector3.Zero,
            Azimuth = 0f,
            Elevation = 0f,
            Distance = 100f,
        };
        return camera;
    }

    /// <summary>A triangle in the XY plane at the given z (scene space, Z up), as a mesh
    /// with CPU geometry.</summary>
    internal static GlMesh TriangleMesh(float z = 0f) => new()
    {
        CpuPositions =
        [
            new System.Numerics.Vector3(-10f, -10f, z),
            new System.Numerics.Vector3(10f, -10f, z),
            new System.Numerics.Vector3(0f, 10f, z),
        ],
    };

    /// <summary>An axis-aligned box's eight corners as CPU-only geometry: enough for an
    /// edge-picked wireframe handle (<see cref="SceneShape.PickEdges"/>), which tests the
    /// box's edges rather than triangles.</summary>
    private static GlMesh BoxCorners(float halfExtent) => new()
    {
        CpuPositions = Enumerable.Range(0, 8).Select(i => new System.Numerics.Vector3(
            (i & 1) != 0 ? halfExtent : -halfExtent,
            (i & 2) != 0 ? halfExtent : -halfExtent,
            (i & 4) != 0 ? halfExtent : -halfExtent)).ToArray(),
    };

    /// <summary>A world point's screen position through the camera (the projection the
    /// picker itself uses).</summary>
    private static Vector2 ScreenOf(OrbitCamera camera, Vector3 world)
    {
        var viewProj = camera.GetViewMatrix() * camera.GetProjectionMatrix(Width / (float)Height);
        var clip = Vector4.TransformRow(new Vector4(world, 1f), viewProj);
        return new Vector2((clip.X / clip.W + 1f) * 0.5f * Width, (1f - clip.Y / clip.W) * 0.5f * Height);
    }

    private static (SceneGraph Graph, SceneNode Node) AddTriangleNode(GlRenderer renderer, ulong id, float z = 0f)
    {
        var graph = new SceneGraph(renderer);
        var node = graph.AddNode(id, $"node{id}");
        node.AddShape(TriangleMesh(z), null);
        return (graph, node);
    }

    // ---- picker ----

    [Fact]
    public void Picker_RayThroughScreenCenter_HitsTheTriangle()
    {
        using var renderer = new GlRenderer();
        var (graph, node) = AddTriangleNode(renderer, 1);
        var camera = CameraLookingAtOrigin();

        var ray = ViewportPicker.RayFromScreen(camera, Width / 2f, Height / 2f, Width, Height);
        var pick = ViewportPicker.Pick(graph, ray);

        pick.Should().NotBeNull();
        pick!.Node.Id.Should().Be(1ul);
        pick.Distance.Should().BeApproximately(100f, 0.5f);
    }

    [Fact]
    public void Picker_ReturnsTheNearestHit()
    {
        using var renderer = new GlRenderer();
        var graph = new SceneGraph(renderer);
        graph.AddNode(1, "far").AddShape(TriangleMesh(0f), null);
        graph.AddNode(2, "near").AddShape(TriangleMesh(50f), null);
        var camera = CameraLookingAtOrigin();

        var ray = ViewportPicker.RayFromScreen(camera, Width / 2f, Height / 2f, Width, Height);
        ViewportPicker.Pick(graph, ray)!.Node.Id.Should().Be(2ul);
    }

    [Fact]
    public void Picker_MissReturnsNull()
    {
        using var renderer = new GlRenderer();
        var (graph, _) = AddTriangleNode(new GlRenderer(), 1);
        var camera = CameraLookingAtOrigin();

        var ray = ViewportPicker.RayFromScreen(camera, 40f, 40f, Width, Height);
        ViewportPicker.Pick(graph, ray).Should().BeNull();
    }

    [Fact]
    public void Picker_SkipsHiddenNodesAndMeshes()
    {
        using var renderer = new GlRenderer();
        var (graph, node) = AddTriangleNode(renderer, 1);
        var camera = CameraLookingAtOrigin();
        var ray = ViewportPicker.RayFromScreen(camera, Width / 2f, Height / 2f, Width, Height);

        node.Visible = false;
        ViewportPicker.Pick(graph, ray).Should().BeNull();

        node.Visible = true;
        node.Shapes[0].Mesh.IsHiddenByHost = true;
        ViewportPicker.Pick(graph, ray).Should().BeNull();
    }

    [Fact]
    public void Picker_PickArea_ReturnsOnlyTheNodesInTheRectangle()
    {
        using var renderer = new GlRenderer();
        var graph = new SceneGraph(renderer);
        graph.AddNode(1, "center").AddShape(TriangleMesh(0f), null);
        var offNode = graph.AddNode(2, "right");
        var offMesh = TriangleMesh(0f);
        offMesh.ModelTransform = Matrix4.CreateTranslation(20f, 0f, 0f);
        offNode.AddShape(offMesh, null);
        var camera = CameraLookingAtOrigin();

        var centerOnly = ViewportPicker.PickArea(graph, camera, (300, 200), (500, 400), Width, Height);
        centerOnly.Select(p => p.Node.Id).Should().Equal([1ul]);

        var both = ViewportPicker.PickArea(graph, camera, (300, 200), (790, 400), Width, Height);
        both.Select(p => p.Node.Id).Should().Equal([1ul, 2ul]);
    }

    [Fact]
    public void Picker_PickArea_IgnoresNodesWhoseBoundingSphereOverlapsButGeometryDoesNot()
    {
        // A long thin spike pointing right: its bounding-sphere disc reaches up over
        // the rectangle, but the drawn sliver stays below it. The sphere is only a
        // fast reject — the triangle test in screen space decides. (With the old
        // sphere-only test this node was selected.)
        using var renderer = new GlRenderer();
        var graph = new SceneGraph(renderer);
        var node = graph.AddNode(1, "spike");
        var mesh = new GlMesh
        {
            CpuPositions =
            [
                new System.Numerics.Vector3(20f, 0f, 0f),
                new System.Numerics.Vector3(80f, 0.5f, 0f),
                new System.Numerics.Vector3(80f, -0.5f, 0f),
            ],
        };
        node.AddShape(mesh, null);
        var camera = CameraLookingAtOrigin();

        ViewportPicker.PickArea(graph, camera, (400, 50), (900, 150), Width, Height)
            .Should().BeEmpty("the sphere's disc overlaps the rectangle but the drawn geometry does not");
    }

    // ---- selection set ----

    [Fact]
    public void SelectionSet_AddRemoveToggle_RaisesEventsAndOutlines()
    {
        using var renderer = new GlRenderer();
        var (graph, node) = AddTriangleNode(renderer, 1);
        var selection = new SelectionSet(graph, new SelectionOptions());
        var events = new List<SelectionChangedEventArgs>();
        selection.Changed += events.Add;
        var mesh = node.Shapes[0].Mesh;

        selection.Add(1);
        selection.IsSelected(1).Should().BeTrue();
        mesh.ShowOutline.Should().BeTrue();
        mesh.OutlineColor.Should().NotBeNull();
        events.Should().ContainSingle(e => e.Added.Count == 1);

        selection.Toggle(1);
        selection.IsSelected(1).Should().BeFalse();
        mesh.ShowOutline.Should().BeFalse();
        mesh.OutlineColor.Should().BeNull();
        events.Should().HaveCount(2);

        selection.Add(1);
        selection.Replace([2]);
        selection.IsSelected(1).Should().BeFalse();
        events.Last().Removed.Should().Contain(1ul);
    }

    [Fact]
    public void SelectionSet_DeselectRestoresTheHostsOverlayState()
    {
        using var renderer = new GlRenderer();
        var (graph, node) = AddTriangleNode(renderer, 1);
        var mesh = node.Shapes[0].Mesh;
        mesh.ShowWireframe = true;
        mesh.WireframeColorOverride = new System.Numerics.Vector3(0f, 1f, 0f);
        mesh.OutlineThickness = 5f;

        var selection = new SelectionSet(graph, new SelectionOptions());
        selection.Add(1);
        mesh.OutlineColor.Should().NotBeNull();
        mesh.OutlineThickness.Should().Be(new SelectionOptions().OutlineThickness);

        selection.Remove(1);
        mesh.ShowWireframe.Should().BeTrue();
        mesh.WireframeColorOverride.Should().Be(new System.Numerics.Vector3(0f, 1f, 0f));
        mesh.ShowOutline.Should().BeFalse();
        mesh.OutlineColor.Should().BeNull();
        mesh.OutlineThickness.Should().Be(5f);
    }

    [Fact]
    public void SelectionSet_RemovedNodeDeselects()
    {
        using var renderer = new GlRenderer();
        var (graph, node) = AddTriangleNode(renderer, 1);
        var selection = new SelectionSet(graph, new SelectionOptions());
        selection.Add(1);

        graph.RemoveNode(1);

        selection.IsSelected(1).Should().BeFalse();
        selection.Nodes.Should().BeEmpty();
    }

    // ---- session ----

    private static ViewportSession NewSelectionSession(out SceneGraph graph, out SceneNode node)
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
        graph = session.Scene!;
        node = graph.AddNode(1, "node");
        node.AddShape(TriangleMesh(0f), null);
        return session;
    }

    private static IViewportInputSink Sink(ViewportSession session) => session;

    // ---- transform editing ----

    [Fact]
    public void SetPlacement_WritesTheTransformThroughAndFiresTheEvent()
    {
        using var renderer = new GlRenderer();
        var (graph, node) = AddTriangleNode(renderer, 1);
        NodeChangeKind? kind = null;
        graph.NodeChanged += args => kind = args.Kind;

        node.SetPlacement(new NodePlacement(
            new System.Numerics.Vector3(10f, 20f, 30f),
            new System.Numerics.Vector3(0f, 0f, 1.5f), 2f));

        node.Placement.Should().NotBeNull();
        node.Placement!.Scale.Should().Be(2f);
        // The mesh-space transform of the Z-up placement: (x, z, -y) of the position.
        var t = node.Shapes[0].Mesh.ModelTransform!.Value;
        t.ExtractTranslation().Should().BeEquivalentTo(new Vector3(10f, 30f, -20f));
        kind.Should().Be(NodeChangeKind.TransformChanged, "a placement edit is a transform change");

        // A later edit without a root reuses the stored one (identity here) and keeps firing.
        kind = null;
        node.SetPlacement(node.Placement! with { Scale = 3f });
        kind.Should().Be(NodeChangeKind.TransformChanged);
        node.Shapes[0].Mesh.ModelTransform!.Value.ExtractScale().X.Should().Be(3f);
    }

    [Fact]
    public void Gizmo_PicksTheAxisThePointerRayPasses()
    {
        var session = NewSelectionSession(out _, out var node);
        node.SetPlacement(new NodePlacement(System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero, 1f));
        session.Selection!.Add(1ul);
        session.Update(0.016f, Width, Height);
        var gizmo = session.Gizmo;
        var pivot = Vector3.Zero;

        // Right of the pivot: the X axis (screen-right at this camera). Above: Y. Far right
        // of the axis end: nothing.
        gizmo.PickAxis(session.Camera, 400 + 120, 300, Width, Height, pivot).Should().Be(GizmoAxis.X);
        gizmo.PickAxis(session.Camera, 400, 300 - 120, Width, Height, pivot).Should().Be(GizmoAxis.Y);
        gizmo.PickAxis(session.Camera, 400 + 400, 300, Width, Height, pivot).Should().Be(GizmoAxis.None);
        session.Dispose();
    }

    [Fact]
    public void Session_GizmoDragMovesTheSelectionAlongTheAxisWithoutOrbiting()
    {
        var session = NewSelectionSession(out _, out var node);
        node.SetPlacement(new NodePlacement(System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero, 1f));
        session.Selection!.Add(1ul);
        var sink = Sink(session);

        // Press on the X axis (right of the pivot) and drag further right.
        sink.PointerMove(520f, 300f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(620f, 300f);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        var placement = node.Placement!;
        // 100 screen pixels at the pivot plane (~0.074 world units a pixel) along world X.
        placement.Position.X.Should().BeGreaterThan(5f, "the drag moved the node along the axis");
        placement.Position.X.Should().BeLessThan(10f);
        placement.Position.Y.Should().Be(0f, "the drag stays on the axis");
        placement.Position.Z.Should().Be(0f);
        session.Camera.Azimuth.Should().Be(0f, "the gizmo drag must not orbit the camera");
        session.Camera.Elevation.Should().Be(0f);
        session.Dispose();
    }

    [Fact]
    public void Session_GridSnapRoundsADragToWholeStepsAnchoredAtEachNodesStart()
    {
        var session = NewSelectionSession(out _, out var node);
        node.SetPlacement(new NodePlacement(new System.Numerics.Vector3(1f, 0f, 0f), System.Numerics.Vector3.Zero, 1f));
        var other = session.Scene!.AddNode(2, "other");
        other.SetPlacement(new NodePlacement(new System.Numerics.Vector3(3f, 0f, 0f), System.Numerics.Vector3.Zero, 1f));
        session.Selection!.Add(1ul);
        session.Selection.Add(2ul);
        session.Gizmo.GridSnapEnabled = true;
        session.Gizmo.GridSnapStep = 5f;
        var sink = Sink(session);

        // Press on the X axis and drag ~7.4 world units right: the nearest whole 5-unit step.
        sink.PointerMove(520f, 300f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(620f, 300f);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        node.Placement!.Position.X.Should().BeApproximately(6f, 0.01f,
            "one 5-unit step from the start at 1, not an absolute multiple of the step");
        other.Placement!.Position.X.Should().BeApproximately(8f, 0.01f,
            "both nodes shift by the same snapped delta, each anchored at its own start");
        node.Placement.Position.Y.Should().Be(0f);
        node.Placement.Position.Z.Should().Be(0f);
        session.Dispose();

        // A drag shorter than half a step rounds to zero steps: the node stays where it started.
        var shortSession = NewSelectionSession(out _, out var still);
        still.SetPlacement(new NodePlacement(new System.Numerics.Vector3(1f, 0f, 0f), System.Numerics.Vector3.Zero, 1f));
        shortSession.Selection!.Add(1ul);
        shortSession.Gizmo.GridSnapEnabled = true;
        shortSession.Gizmo.GridSnapStep = 5f;
        var shortSink = Sink(shortSession);

        shortSink.PointerMove(520f, 300f);
        shortSink.ButtonDown(ViewportMouseButton.Left);
        shortSession.Update(0.016f, Width, Height);
        shortSink.PointerMove(540f, 300f);
        shortSession.Update(0.016f, Width, Height);
        shortSink.ButtonUp(ViewportMouseButton.Left);
        shortSession.Update(0.016f, Width, Height);

        still.Placement!.Position.X.Should().BeApproximately(1f, 0.001f, "a sub-step drag leaves the node at its start");
        shortSession.Dispose();
    }

    [Fact]
    public void Session_GridSnapOffOrNonPositiveStepLeavesTheDragContinuous()
    {
        foreach (var (enabled, step) in new[] { (false, 5f), (true, 0f), (true, -5f) })
        {
            var session = NewSelectionSession(out _, out var node);
            node.SetPlacement(new NodePlacement(new System.Numerics.Vector3(1f, 0f, 0f), System.Numerics.Vector3.Zero, 1f));
            session.Selection!.Add(1ul);
            session.Gizmo.GridSnapEnabled = enabled;
            session.Gizmo.GridSnapStep = step;
            var sink = Sink(session);

            sink.PointerMove(520f, 300f);
            sink.ButtonDown(ViewportMouseButton.Left);
            session.Update(0.016f, Width, Height);
            sink.PointerMove(620f, 300f);
            session.Update(0.016f, Width, Height);
            sink.ButtonUp(ViewportMouseButton.Left);
            session.Update(0.016f, Width, Height);

            node.Placement!.Position.X.Should().BeGreaterThan(5f,
                $"snap off (enabled={enabled}, step={step}) leaves the free drag");
            node.Placement.Position.X.Should().BeLessThan(10f);
            session.Dispose();
        }
    }

    [Fact]
    public void Session_GridSnapRoundsBothAxesOfAPlaneDragFromTheStartPosition()
    {
        var session = NewSelectionSession(out _, out var node);
        session.Camera.Elevation = 30f;
        var start = new System.Numerics.Vector3(3f, 0f, 7f);
        node.SetPlacement(new NodePlacement(start, System.Numerics.Vector3.Zero, 1f));
        session.Selection!.Add(1ul);
        session.Gizmo.GridSnapEnabled = true;
        session.Gizmo.GridSnapStep = 1f;
        var sink = Sink(session);

        var pivot = node.Transform.ExtractTranslation();
        (float px, float py)? press = null;
        for (float y = 0; y < Height && press is null; y += 4)
            for (float x = 0; x < Width && press is null; x += 4)
                if (session.Gizmo.PickPart(session.Camera, x, y, Width, Height, pivot,
                        TransformMode.Translate, hasBounds: false) is { } part
                    && part.Kind == GizmoPartKind.Plane && part.Axis == GizmoAxis.X && part.Axis2 == GizmoAxis.Y)
                    press = (x, y);
        press.Should().NotBeNull("the XY plane square must be on screen at this angle");
        var (sx, sy) = press!.Value;

        sink.PointerMove(sx, sy);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(sx + 60, sy - 40);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        var placement = node.Placement!;
        float dx = placement.Position.X - start.X, dz = placement.Position.Z - start.Z;
        dx.Should().NotBe(0f, "the plane drag moved the node along its first axis");
        dz.Should().NotBe(0f, "the plane drag moved the node along its second axis");
        (dx - MathF.Round(dx)).Should().BeApproximately(0f, 1e-3f, "world X moved in whole steps from the start");
        (dz - MathF.Round(dz)).Should().BeApproximately(0f, 1e-3f, "world Z moved in whole steps from the start");
        placement.Position.Y.Should().Be(0f, "the plane drag stays in the plane");
        session.Dispose();
    }

    [Fact]
    public void Session_GizmoRotateTurnsTheSelectionAboutUp()
    {
        var session = NewSelectionSession(out _, out var nodeA);
        // Two nodes so the pivot (their average) differs from both: rotating must orbit the
        // positions about it and turn both headings.
        nodeA.SetPlacement(new NodePlacement(new System.Numerics.Vector3(8f, 0f, 0f),
            System.Numerics.Vector3.Zero, 1f));
        var nodeB = session.Scene!.AddNode(2, "nodeB");
        nodeB.AddShape(TriangleMesh(0f), null);
        nodeB.SetPlacement(new NodePlacement(new System.Numerics.Vector3(16f, 0f, 0f),
            System.Numerics.Vector3.Zero, 1f));
        session.Selection!.Add(1ul);
        session.Selection.Add(2ul);
        var sink = Sink(session);

        sink.KeyDown(ViewportKey.R);   // rotate mode
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.R);
        session.Update(0.016f, Width, Height);
        session.TransformMode.Should().Be(TransformMode.Rotate);

        // An angled view so the up-axis circle is visible; find a screen point over it.
        session.Camera.Elevation = 30f;
        session.Update(0.016f, Width, Height);
        var pivot = new OpenTK.Mathematics.Vector3(12f, 0f, 0f);
        (float px, float py)? press = null;
        for (float y = 0; y < Height && press is null; y += 4)
            for (float x = 0; x < Width && press is null; x += 4)
                if (session.Gizmo.PickPart(session.Camera, x, y, Width, Height, pivot,
                        TransformMode.Rotate, hasBounds: false) is { } part
                    && part.Kind == GizmoPartKind.Axis && part.Axis == GizmoAxis.Y)
                    press = (x, y);
        press.Should().NotBeNull("the up-axis circle must be on screen at this angle");
        var (sx, sy) = press!.Value;

        sink.PointerMove(sx, sy);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(sx + 60, sy);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        // Both nodes orbited the pivot (12,0,0) and both headings followed the drag.
        nodeA.Placement!.RotationRadians.Z.Should().NotBe(0f, "the heading follows the circle drag");
        nodeB.Placement!.RotationRadians.Z.Should().Be(nodeA.Placement.RotationRadians.Z,
            "both nodes turn by the same angle");
        (nodeA.Placement.Position - new System.Numerics.Vector3(12f, 0f, 0f)).Length()
            .Should().BeApproximately(4f, 0.2f, "the orbit keeps each node's distance to the pivot");
        (nodeB.Placement.Position - new System.Numerics.Vector3(12f, 0f, 0f)).Length()
            .Should().BeApproximately(4f, 0.2f);
        session.Camera.Azimuth.Should().Be(0f, "the rotate drag must not orbit the camera");
        session.Dispose();
    }

    [Fact]
    public void Session_GizmoScaleScalesTheSelectionUniformly()
    {
        var session = NewSelectionSession(out _, out var node);
        node.SetPlacement(new NodePlacement(System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero, 1f));
        session.Selection!.Add(1ul);
        var sink = Sink(session);

        sink.KeyDown(ViewportKey.T);   // scale mode
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.T);
        session.Update(0.016f, Width, Height);
        session.TransformMode.Should().Be(TransformMode.Scale);

        sink.PointerMove(400f, 300f);   // the centre cube (the only scale handle on a plain model)
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(400f, 220f);   // drag up: grow (grabbed on the pivot, up is out)
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        // The factor is exp(sensitivity × the drag's projection on the grab direction):
        // 80 px up lands near 1.5×, damped; dragging down would shrink.
        node.Placement!.Scale.Should().BeInRange(1.2f, 1.8f, "dragging out grows the scale, damped");
        node.Placement!.Position.Should().BeEquivalentTo(System.Numerics.Vector3.Zero, "scaling keeps the position");
        session.Dispose();
    }

    [Fact]
    public void Session_GizmoScaleDragTowardsShrinks()
    {
        var session = NewSelectionSession(out _, out var node);
        node.SetPlacement(new NodePlacement(System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero, 1f));
        session.Selection!.Add(1ul);
        var sink = Sink(session);

        sink.KeyDown(ViewportKey.T);   // scale mode
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.T);
        session.Update(0.016f, Width, Height);

        sink.PointerMove(400f, 300f);   // the centre cube
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(400f, 380f);   // drag down: shrink
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        node.Placement!.Scale.Should().BeLessThan(1f, "dragging in shrinks the scale");
        node.Placement!.Scale.Should().BeGreaterThan(0.05f, "the shrink is continuous, not a collapse");
        session.Dispose();
    }

    [Fact]
    public void Session_GizmoDragFiresTransformChangedForTheHost()
    {
        var session = NewSelectionSession(out _, out var node);
        node.SetPlacement(new NodePlacement(System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero, 1f));
        session.Selection!.Add(1ul);
        var sink = Sink(session);
        int changes = 0;
        session.NodeChanged += args => { if (args.Kind == NodeChangeKind.TransformChanged) changes++; };

        sink.PointerMove(520f, 300f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(620f, 300f);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        changes.Should().BeGreaterThan(0, "the host syncs records from the transform changes");
        session.Dispose();
    }

    // ---- trigger bounds editing ----

    [Fact]
    public void SetBounds_StoresTheExtentsAndFiresTheEvent()
    {
        using var renderer = new GlRenderer();
        var (graph, node) = AddTriangleNode(renderer, 1);
        NodeChangeKind? kind = null;
        graph.NodeChanged += args => kind = args.Kind;

        node.SetBounds(new System.Numerics.Vector3(5f, 6f, 7f));

        node.Bounds.Should().Be(new System.Numerics.Vector3(5f, 6f, 7f));
        kind.Should().Be(NodeChangeKind.BoundsChanged, "the host syncs the record's bounds from the event");
    }

    [Fact]
    public void BoxMeshGeometry_ResizeRewritesTheVerticesInPlace()
    {
        var (positions, normals, indices) = BoxMeshGeometry.CreateGeometry(new System.Numerics.Vector3(2f, 3f, 4f));
        var mesh = new GlMesh { CpuPositions = positions, CpuIndices = indices };
        normals.Should().HaveCount(24);
        indices.Should().HaveCount(36);
        BoxMeshGeometry.Resize(mesh, new System.Numerics.Vector3(5f, 6f, 7f));
        var resized = mesh.CpuPositions!;
        resized.Should().HaveCount(24);
        resized.Max(p => MathF.Abs(p.X)).Should().BeApproximately(5f, 1e-4f);
        resized.Max(p => MathF.Abs(p.Y)).Should().BeApproximately(6f, 1e-4f);
        resized.Max(p => MathF.Abs(p.Z)).Should().BeApproximately(7f, 1e-4f);
    }

    [Fact]
    public void Gizmo_PicksTheBoxFaceHandleUnderTheCursor()
    {
        var camera = CameraLookingAtOrigin();
        camera.Elevation = 30f;   // an angled view so the faces separate on screen
        var handles = TransformGizmo.BoxFaceHandles(Vector3.Zero, new Vector3(5f, 5f, 5f), Matrix4.Identity);
        var gizmo = new TransformGizmo();

        // The +Z face centre (0,0,5) sits below the screen centre at this pitch, the +X face
        // centre (5,0,0) to the right, the -Z face centre above.
        gizmo.PickBoxHandle(camera, 400f, 335f, Width, Height, handles).Should().Be(new BoxFaceHandle(GizmoAxis.Z, 1f));
        gizmo.PickBoxHandle(camera, 468f, 300f, Width, Height, handles).Should().Be(new BoxFaceHandle(GizmoAxis.X, 1f));
        gizmo.PickBoxHandle(camera, 400f, 267f, Width, Height, handles).Should().Be(new BoxFaceHandle(GizmoAxis.Z, -1f));
        gizmo.PickBoxHandle(camera, 700f, 300f, Width, Height, handles).Should().BeNull();
    }

    [Fact]
    public void Session_BoundsDragResizesTheTriggerBox()
    {
        var session = NewSelectionSession(out _, out var node);
        session.Camera.Elevation = 30f;
        node.SetPlacement(new NodePlacement(System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero, 1f));
        node.SetBounds(new System.Numerics.Vector3(5f, 5f, 5f));
        session.Selection!.Add(1ul);
        var sink = Sink(session);
        int changes = 0;
        session.NodeChanged += args => { if (args.Kind == NodeChangeKind.BoundsChanged) changes++; };

        // Press the +Z face's centre handle (below the screen centre at this pitch) and drag
        // up-and-right: the face's outward normal is mesh +Z, so the hit's slide shrinks the
        // Z-up Y extent.
        sink.PointerMove(400f, 335f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(450f, 235f);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        var bounds = node.Bounds!.Value;
        bounds.Y.Should().BeInRange(0.8f, 2.5f, "dragging the +Z face inward shrinks the Z-up Y extent");
        bounds.X.Should().Be(5f, "the other extents stay");
        bounds.Z.Should().Be(5f);
        changes.Should().BeGreaterThan(0, "the host syncs the record's bounds from the event");
        session.Camera.Azimuth.Should().Be(0f, "the bounds drag must not orbit the camera");
        session.Dispose();
    }

    [Fact]
    public void Session_HeldUndo_RepeatsOnlyAfterTheHoldDelay()
    {
        var session = NewSelectionSession(out _, out var node);
        var sink = Sink(session);
        session.Selection!.Add(node.Id);
        // Three undoable edits (toggle the node's hidden state three times).
        for (int i = 0; i < 3; i++)
        {
            sink.KeyDown(ViewportKey.H);
            session.Update(0.016f, Width, Height);
            sink.KeyUp(ViewportKey.H);
            session.Update(0.016f, Width, Height);
        }
        session.CanUndo.Should().Be(3);

        // One press: exactly one undo.
        sink.KeyDown(ViewportKey.LeftControl);
        sink.KeyDown(ViewportKey.Z);
        session.Update(0.016f, Width, Height);
        session.CanUndo.Should().Be(2, "a press is one undo");

        // Held briefly: no repeat yet — the hold delay has not elapsed.
        for (int i = 0; i < 10; i++) session.Update(0.016f, Width, Height);   // 0.16 s held
        session.CanUndo.Should().Be(2, "repeats start only after the hold delay");

        // Held past the delay: repeats every 0.05 s.
        for (int i = 0; i < 40; i++) session.Update(0.016f, Width, Height);   // +0.64 s held
        session.CanUndo.Should().BeLessThan(2, "a held undo repeats");
        sink.KeyUp(ViewportKey.Z);
        sink.KeyUp(ViewportKey.LeftControl);
        session.Dispose();
    }

    [Fact]
    public void Session_ToggleHidden_TogglesTheSelectionAndKeepsIt()
    {
        var session = NewSelectionSession(out _, out var node);
        var sink = Sink(session);
        session.Selection!.Add(node.Id);
        var kinds = new List<NodeChangeKind>();
        session.NodeChanged += args => kinds.Add(args.Kind);

        // H hides the selection; the selection persists so H can bring it back.
        sink.KeyDown(ViewportKey.H);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.H);
        session.Update(0.016f, Width, Height);
        node.Visible.Should().BeFalse("H hides the visible selection");
        session.Selection.Nodes.Should().Contain(node.Id, "the selection persists through the toggle");
        kinds.Should().Contain(NodeChangeKind.VisibilityChanged, "the host syncs the hidden state from the event");

        // H again unhides the same nodes.
        sink.KeyDown(ViewportKey.H);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.H);
        session.Update(0.016f, Width, Height);
        node.Visible.Should().BeTrue("H toggles the hidden state back");
        session.Dispose();
    }

    [Fact]
    public void Session_UnhideAll_ShowsEveryHiddenNode()
    {
        var session = NewSelectionSession(out _, out var node);
        var sink = Sink(session);
        node.Visible = false;

        sink.KeyDown(ViewportKey.LeftControl);
        sink.KeyDown(ViewportKey.H);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.H);
        sink.KeyUp(ViewportKey.LeftControl);
        session.Update(0.016f, Width, Height);

        node.Visible.Should().BeTrue("Ctrl+H unhides everything");
        session.Dispose();
    }

    [Fact]
    public void Session_DeleteSelection_RemovesTheNodesAndFiresRemoved()
    {
        var session = NewSelectionSession(out _, out var node);
        var sink = Sink(session);
        session.Selection!.Add(node.Id);
        NodeChangeKind? kind = null;
        session.NodeChanged += args => kind = args.Kind;

        sink.KeyDown(ViewportKey.Delete);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.Delete);
        session.Update(0.016f, Width, Height);

        session.Scene!.Find(node.Id).Should().BeNull("Delete removes the node from the graph");
        session.Selection.Nodes.Should().BeEmpty();
        kind.Should().Be(NodeChangeKind.Removed, "the host syncs the record deletion from the event");
        session.Dispose();
    }

    [Fact]
    public void Session_DeleteThenUndo_RestoresTheNodeAndItsShapes()
    {
        var session = NewSelectionSession(out _, out var node);
        var sink = Sink(session);
        session.Selection!.Add(node.Id);
        var kinds = new List<NodeChangeKind>();
        session.NodeChanged += args => kinds.Add(args.Kind);

        sink.KeyDown(ViewportKey.Delete);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.Delete);
        session.Update(0.016f, Width, Height);
        session.Scene!.Find(node.Id).Should().BeNull();

        session.CanUndo.Should().Be(1, "the delete is an undoable edit");
        session.Undo();

        session.Scene.Find(node.Id).Should().NotBeNull("undo restores the deleted node");
        session.Scene.Find(node.Id)!.Shapes.Should().HaveCount(1, "undo restores the node's shapes");
        kinds.Should().Contain(NodeChangeKind.Added, "the host re-creates the record from the event");
        session.CanRedo.Should().Be(1);

        session.Redo();
        session.Scene.Find(node.Id).Should().BeNull("redo deletes the node again");
        session.Dispose();
    }

    [Fact]
    public void Session_TransformDragThenUndo_RestoresThePlacement()
    {
        var session = NewSelectionSession(out _, out var node);
        node.SetPlacement(new NodePlacement(System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero, 1f));
        session.Selection!.Add(1ul);
        var sink = Sink(session);

        // Drag the X axis 60 px right (≈0.44 world units at this camera).
        sink.PointerMove(400f, 300f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(460f, 300f);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        var dragged = node.Placement!.Position;
        dragged.X.Should().NotBe(0f);

        session.Undo();
        node.Placement!.Position.Should().Be(System.Numerics.Vector3.Zero, "undo restores the pre-drag placement");
        session.Redo();
        node.Placement!.Position.Should().Be(dragged, "redo reapplies the drag");
        session.Dispose();
    }

    [Fact]
    public void Session_BoundsDragThenUndo_RestoresTheBounds()
    {
        var session = NewSelectionSession(out _, out var node);
        session.Camera.Elevation = 30f;
        node.SetPlacement(new NodePlacement(System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero, 1f));
        node.SetBounds(new System.Numerics.Vector3(5f, 5f, 5f));
        session.Selection!.Add(1ul);
        var sink = Sink(session);

        sink.PointerMove(400f, 335f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(450f, 235f);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        node.Bounds!.Value.Y.Should().NotBe(5f, "the drag resized the bounds");

        session.Undo();
        node.Bounds!.Value.Should().Be(new System.Numerics.Vector3(5f, 5f, 5f), "undo restores the bounds");
        session.Redo();
        node.Bounds!.Value.Y.Should().NotBe(5f, "redo reapplies the resize");
        session.Dispose();
    }

    [Fact]
    public void Session_SnapToGround_MovesTheSelectionToTheFloorBelow()
    {
        var session = NewSelectionSession(out _, out var node);
        node.SetPlacement(new NodePlacement(System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero, 1f));
        // A floor 20 units below the selection: a triangle in the XZ plane at y = -20.
        var floor = session.Scene!.AddNode(2, "floor");
        floor.SetPlacement(new NodePlacement(System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero, 1f));
        floor.AddShape(new GlMesh
        {
            CpuPositions =
            [
                new System.Numerics.Vector3(-10f, -20f, -10f),
                new System.Numerics.Vector3(10f, -20f, -10f),
                new System.Numerics.Vector3(0f, -20f, 10f),
            ],
        }, null);
        session.Selection!.Add(1ul);
        var sink = Sink(session);

        sink.KeyDown(ViewportKey.F);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.F);
        session.Update(0.016f, Width, Height);

        // The ray straight down from the node's origin hits the floor at (0,-20,0) in mesh
        // space; the placement stores the world-space point (mesh Y up → world Z up).
        node.Placement!.Position.Should().Be(new System.Numerics.Vector3(0f, 0f, -20f),
            "F snaps the selection onto the floor below it");
        floor.Placement!.Position.Should().Be(System.Numerics.Vector3.Zero, "the floor itself stays");
        session.CanUndo.Should().Be(1, "the snap is an undoable edit");
        session.Undo();
        node.Placement!.Position.Should().Be(System.Numerics.Vector3.Zero, "undo restores the pre-snap placement");
        session.Dispose();
    }

    [Fact]
    public void Session_ToggleHiddenThenUndo_RestoresTheVisibility()
    {
        var session = NewSelectionSession(out _, out var node);
        var sink = Sink(session);
        session.Selection!.Add(node.Id);

        sink.KeyDown(ViewportKey.H);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.H);
        session.Update(0.016f, Width, Height);
        node.Visible.Should().BeFalse();

        session.Undo();
        node.Visible.Should().BeTrue("undo restores the visibility");
        session.Redo();
        node.Visible.Should().BeFalse("redo hides it again");
        session.Dispose();
    }

    [Fact]
    public void BoxMeshGeometry_EveryFaceIsWoundOutward()
    {
        // A face wound inward is back-facing from outside and disappears under backface
        // culling — the trigger boxes' missing sides. Every face's corner walk must have a
        // geometric normal pointing the way its face faces.
        var (positions, _, indices) = BoxMeshGeometry.CreateGeometry(new System.Numerics.Vector3(2f, 3f, 4f));
        for (int f = 0; f < 6; f++)
        {
            var a = positions[indices[f * 6]];
            var b = positions[indices[f * 6 + 1]];
            var c = positions[indices[f * 6 + 2]];
            var normal = System.Numerics.Vector3.Cross(b - a, c - b);
            var faceCenter = (a + b + c) / 3f;
            (System.Numerics.Vector3.Dot(normal, faceCenter) > 0f)
                .Should().BeTrue($"face {f}'s winding must point away from the box centre");
        }
    }

    [Fact]
    public void Session_PlaneDragMovesTheSelectionInTwoAxes()
    {
        var session = NewSelectionSession(out _, out var node);
        session.Camera.Elevation = 30f;
        node.SetPlacement(new NodePlacement(System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero, 1f));
        session.Selection!.Add(1ul);
        var sink = Sink(session);

        // Find a screen point over the XY plane square (the gizmo's pick, the session's camera).
        var pivot = node.Transform.ExtractTranslation();
        (float px, float py)? press = null;
        for (float y = 0; y < Height && press is null; y += 4)
            for (float x = 0; x < Width && press is null; x += 4)
                if (session.Gizmo.PickPart(session.Camera, x, y, Width, Height, pivot,
                        TransformMode.Translate, hasBounds: false) is { } part
                    && part.Kind == GizmoPartKind.Plane && part.Axis == GizmoAxis.X && part.Axis2 == GizmoAxis.Y)
                    press = (x, y);
        press.Should().NotBeNull("the XY plane square must be on screen at this angle");
        var (sx, sy) = press!.Value;

        sink.PointerMove(sx, sy);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(sx + 60, sy - 40);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        var placement = node.Placement!;
        // Mesh XY maps to world X and Z (up): both moved, the world Y depth axis stayed.
        placement.Position.X.Should().NotBe(0f, "the plane drag moved the node along its first axis");
        placement.Position.Z.Should().NotBe(0f, "the plane drag moved the node along its second axis");
        placement.Position.Y.Should().Be(0f, "the plane drag stays in the plane");
        session.Camera.Azimuth.Should().Be(0f, "the plane drag must not orbit the camera");
        session.Dispose();
    }

    [Fact]
    public void Session_CenterScaleGrowsTheBoundsWithTheReference()
    {
        var session = NewSelectionSession(out _, out var node);
        session.Camera.Elevation = 30f;
        node.SetPlacement(new NodePlacement(System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero, 1f));
        node.SetBounds(new System.Numerics.Vector3(5f, 5f, 5f));
        session.Selection!.Add(1ul);
        var sink = Sink(session);

        sink.KeyDown(ViewportKey.T);   // scale mode
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.T);
        session.Update(0.016f, Width, Height);

        // Press the centre handle (the pivot itself — the fallback drag direction is up)
        // and drag up: uniform growth.
        sink.PointerMove(Width / 2f, Height / 2f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(Width / 2f, Height / 2f - 80f);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        node.Placement!.Scale.Should().BeGreaterThan(1.2f, "dragging away from the centre grows the scale");
        var bounds = node.Bounds!.Value;
        bounds.X.Should().BeGreaterThan(5f, "the bounds grow with the reference");
        bounds.Y.Should().BeGreaterThan(5f);
        bounds.Z.Should().BeGreaterThan(5f);
        session.Dispose();
    }

    [Fact]
    public void Session_AxisScaleResizesOneBoundsDimension()
    {
        var session = NewSelectionSession(out _, out var node);
        session.Camera.Elevation = 30f;
        node.SetPlacement(new NodePlacement(System.Numerics.Vector3.Zero, System.Numerics.Vector3.Zero, 1f));
        node.SetBounds(new System.Numerics.Vector3(5f, 5f, 5f));
        session.Selection!.Add(1ul);
        var sink = Sink(session);

        sink.KeyDown(ViewportKey.T);   // scale mode
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.T);
        session.Update(0.016f, Width, Height);

        // Find a screen point over an axis tip (a bounds selection shows them).
        var pivot = node.Transform.ExtractTranslation();
        (float px, float py)? press = null;
        GizmoAxis picked = GizmoAxis.None;
        for (float y = 0; y < Height && press is null; y += 4)
            for (float x = 0; x < Width && press is null; x += 4)
                if (session.Gizmo.PickPart(session.Camera, x, y, Width, Height, pivot,
                        TransformMode.Scale, hasBounds: true) is { } part
                    && part.Kind == GizmoPartKind.Axis)
                {
                    press = (x, y);
                    picked = part.Axis;
                }
        press.Should().NotBeNull("a bounds selection shows scale axis tips");
        var (sx, sy) = press!.Value;

        sink.PointerMove(sx, sy);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(sx + 50, sy);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        var bounds = node.Bounds!.Value;
        var before = new System.Numerics.Vector3(5f, 5f, 5f);
        switch (picked)
        {
            case GizmoAxis.X:
                bounds.X.Should().NotBe(before.X, "the X tip scales the X extent");
                bounds.Y.Should().Be(before.Y, "the other extents stay");
                bounds.Z.Should().Be(before.Z);
                break;
            case GizmoAxis.Y:
                bounds.Z.Should().NotBe(before.Z, "the Y tip scales the Z extent (mesh Y is Z-up Z)");
                bounds.X.Should().Be(before.X);
                bounds.Y.Should().Be(before.Y);
                break;
            default:
                bounds.Y.Should().NotBe(before.Y, "the Z tip scales the Y extent (mesh Z is Z-up Y)");
                bounds.X.Should().Be(before.X);
                bounds.Z.Should().Be(before.Z);
                break;
        }
        session.Dispose();
    }

    [Fact]
    public void Session_ObjectAlignedScaleTip_SitsOnTheObjectsOwnEdge()
    {
        var session = NewSelectionSession(out _, out var node);
        session.Camera.Elevation = 30f;
        // A quarter-turn heading: the object's own Z edge now points world up (mesh +Y),
        // so its Z tip must sit there — not where the world Z tip (towards the camera) is.
        node.SetPlacement(new NodePlacement(System.Numerics.Vector3.Zero,
            new System.Numerics.Vector3(0f, 0f, MathF.PI / 2f), 1f));
        node.SetBounds(new System.Numerics.Vector3(5f, 5f, 5f));
        session.Selection!.Add(1ul);
        var sink = Sink(session);

        sink.KeyDown(ViewportKey.T);   // scale mode
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.T);
        session.Update(0.016f, Width, Height);

        var pivot = node.Transform.ExtractTranslation();
        var frame = TransformGizmo.RotationFrame(node.Transform);
        float length = session.Gizmo.AxisLength(session.Camera, pivot, Height);
        var framedTip = TransformGizmo.ProjectToScreen(session.Camera,
            pivot + TransformGizmo.AxisDirection(GizmoAxis.Z, frame) * length, Width, Height)!.Value;
        var unframedTip = TransformGizmo.ProjectToScreen(session.Camera,
            pivot + Vector3.UnitZ * length, Width, Height)!.Value;

        (float px, float py)? press = null;
        for (float y = 0; y < Height && press is null; y += 4)
            for (float x = 0; x < Width && press is null; x += 4)
                if (session.Gizmo.PickPart(session.Camera, x, y, Width, Height, pivot,
                        TransformMode.Scale, hasBounds: true, frame) is { } part
                    && part.Kind == GizmoPartKind.Axis && part.Axis == GizmoAxis.Z)
                    press = (x, y);
        press.Should().NotBeNull("the object's own Z edge is on screen after the heading turn");
        var (sx, sy) = press!.Value;
        Vector2.Distance(new Vector2(sx, sy), framedTip).Should().BeLessThan(24f,
            "the Z tip sits on the object's own Z edge");
        Vector2.Distance(new Vector2(sx, sy), unframedTip).Should().BeGreaterThan(60f,
            "the tip no longer sits on the world Z axis");
        session.Dispose();
    }

    [Fact]
    public void Session_ObjectAlignedScaleDrag_ResizesTheDimensionOfTheEdgeYouGrab()
    {
        var session = NewSelectionSession(out _, out var node);
        session.Camera.Elevation = 30f;
        node.SetPlacement(new NodePlacement(System.Numerics.Vector3.Zero,
            new System.Numerics.Vector3(0f, 0f, MathF.PI / 2f), 1f));
        node.SetBounds(new System.Numerics.Vector3(5f, 5f, 5f));
        session.Selection!.Add(1ul);
        var sink = Sink(session);

        sink.KeyDown(ViewportKey.T);   // scale mode
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.T);
        session.Update(0.016f, Width, Height);

        // The object's own Z edge points screen-left after the heading turn (mesh -X);
        // grab its tip and drag left (along the edge) to grow it.
        var pivot = node.Transform.ExtractTranslation();
        var frame = TransformGizmo.RotationFrame(node.Transform);
        (float px, float py)? press = null;
        for (float y = 0; y < Height && press is null; y += 4)
            for (float x = 0; x < Width && press is null; x += 4)
                if (session.Gizmo.PickPart(session.Camera, x, y, Width, Height, pivot,
                        TransformMode.Scale, hasBounds: true, frame) is { } part
                    && part.Kind == GizmoPartKind.Axis && part.Axis == GizmoAxis.Z)
                    press = (x, y);
        press.Should().NotBeNull("the object's own Z edge is on screen");
        var (sx, sy) = press!.Value;

        sink.PointerMove(sx, sy);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(sx - 50f, sy);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        var bounds = node.Bounds!.Value;
        bounds.Y.Should().BeGreaterThan(5f, "the object's Z tip scales the Y extent (mesh Z is Z-up Y)");
        bounds.X.Should().Be(5f, "the other extents stay");
        bounds.Z.Should().Be(5f);
        session.Dispose();
    }

    [Fact]
    public void Session_ObjectAlignedRotate_TurnsAboutTheObjectsOwnAxis()
    {
        var session = NewSelectionSession(out _, out var node);
        session.Camera.Elevation = 30f;
        // A quarter-turn roll: the object's own up (mesh Y) now points towards the camera
        // (mesh +Z), so its Y circle faces the camera and turning it turns the object about
        // its own up — which the turn must preserve.
        node.SetPlacement(new NodePlacement(System.Numerics.Vector3.Zero,
            new System.Numerics.Vector3(MathF.PI / 2f, 0f, 0f), 1f));
        session.Selection!.Add(1ul);
        var sink = Sink(session);

        sink.KeyDown(ViewportKey.R);   // rotate mode
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.R);
        session.Update(0.016f, Width, Height);

        var pivot = node.Transform.ExtractTranslation();
        var frame = TransformGizmo.RotationFrame(node.Transform);
        (float px, float py)? press = null;
        for (float y = 0; y < Height && press is null; y += 4)
            for (float x = 0; x < Width && press is null; x += 4)
                if (session.Gizmo.PickPart(session.Camera, x, y, Width, Height, pivot,
                        TransformMode.Rotate, hasBounds: false, frame) is { } part
                    && part.Kind == GizmoPartKind.Axis && part.Axis == GizmoAxis.Y)
                    press = (x, y);
        press.Should().NotBeNull("the object's own up circle faces the camera after the roll");
        var (sx, sy) = press!.Value;

        sink.PointerMove(sx, sy);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(sx + 60, sy);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        node.Placement!.RotationRadians.Should().NotBeEquivalentTo(
            new System.Numerics.Vector3(MathF.PI / 2f, 0f, 0f),
            "the drag turned the object about its own up axis");
        // Turning about the object's own up preserves that axis: it still points mesh -Z
        // (the roll pointed the object's up away from the camera).
        var upAfter = TransformGizmo.AxisDirection(GizmoAxis.Y,
            TransformGizmo.RotationFrame(node.Transform));
        (upAfter + Vector3.UnitZ).Length.Should().BeLessThan(1e-4f, "the turned-about axis is preserved");
        node.Placement.Position.Should().BeEquivalentTo(System.Numerics.Vector3.Zero,
            "a single node at the pivot does not orbit");
        session.Camera.Azimuth.Should().Be(0f, "the rotate drag must not orbit the camera");
        session.Dispose();
    }

    [Fact]
    public void Session_TranslateStaysWorldAligned_OnARotatedObject()
    {
        var session = NewSelectionSession(out _, out var node);
        // A quarter-turn heading: an object-aligned translate would move along the object's
        // own X (world north); the translate gizmo must keep the world axes.
        node.SetPlacement(new NodePlacement(System.Numerics.Vector3.Zero,
            new System.Numerics.Vector3(0f, 0f, MathF.PI / 2f), 1f));
        session.Selection!.Add(1ul);
        var sink = Sink(session);

        sink.PointerMove(520f, 300f);   // the world X arrow (unrotated frame)
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(620f, 300f);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        var placement = node.Placement!;
        placement.Position.X.Should().BeGreaterThan(5f, "the drag moved the node along the world X axis");
        placement.Position.Y.Should().Be(0f, "the translate gizmo stays world-aligned on a rotated object");
        placement.Position.Z.Should().Be(0f);
        session.Dispose();
    }

    [Fact]
    public void Session_UnhideAll_AlsoBindsToControlH()
    {
        var session = NewSelectionSession(out _, out var node);
        var sink = Sink(session);
        node.Visible = false;

        sink.KeyDown(ViewportKey.LeftControl);
        sink.KeyDown(ViewportKey.H);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.H);
        sink.KeyUp(ViewportKey.LeftControl);
        session.Update(0.016f, Width, Height);

        node.Visible.Should().BeTrue("Ctrl+H unhides everything");
        session.Dispose();
    }

    [Fact]
    public void Keybinds_ListTheBoundActionsForTheGuide()
    {
        var session = NewSelectionSession(out _, out _);
        var rows = session.Keybinds();
        rows.Should().Contain(r => r.Action == "Unhide all" && r.Keys.Contains("Ctrl+H"));
        rows.Should().NotContain(r => r.Action == "Unhide all" && r.Keys.Contains("Shift+H"),
            "Shift+H now cycles the landscape heightmap brushes");
        rows.Should().Contain(r => r.Action == "Move (gizmo)" && r.Keys.Contains("G"));
        rows.Should().Contain(r => r.Action == "Hide / unhide selection" && r.Keys.Contains("H"));
        rows.Should().Contain(r => r.Action == "Snap to ground" && r.Keys.Contains("F"));
        rows.Should().Contain(r => r.Action == "Undo" && r.Keys.Contains("Ctrl+Z"));
        rows.Should().Contain(r => r.Action == "Redo" && r.Keys.Contains("Ctrl+Y"));
        rows.Should().Contain(r => r.Action == "Toggle room bounds" && r.Keys.Contains("B"));
        rows.Should().Contain(r => r.Action == "Toggle water" && r.Keys.Contains("Ctrl+Shift+W"));
        rows.Should().Contain(r => r.Action == "Toggle grass" && r.Keys.Contains("Ctrl+Shift+G"));
        rows.Should().Contain(r => r.Action == "Toggle lighting" && r.Keys.Contains("L"));
        rows.Should().Contain(r => r.Action == "Toggle grid snap" && r.Keys.Contains("Ctrl+Q"));
        rows.Should().Contain(r => r.Action == "Top view" && r.Keys.Contains("Ctrl+T"));
        rows.Should().Contain(r => r.Action == "Scale (gizmo)" && r.Keys.Contains("T"));
        rows.Should().Contain(r => r.Action == "Copy" && r.Keys.Contains("Ctrl+C"));
        rows.Should().Contain(r => r.Action == "Paste" && r.Keys.Contains("Ctrl+V"));
        rows.Should().Contain(r => r.Action == "Duplicate" && r.Keys.Contains("Ctrl+D"));
        session.Dispose();
    }

    [Theory]
    [InlineData(ViewportKey.W, ViewportModifiers.Control | ViewportModifiers.Shift, "ShowWater")]
    [InlineData(ViewportKey.G, ViewportModifiers.Control | ViewportModifiers.Shift, "ShowGrass")]
    [InlineData(ViewportKey.L, ViewportModifiers.None, "Lighting")]
    [InlineData(ViewportKey.B, ViewportModifiers.None, "ShowRoomBounds")]
    public void Session_RenderToggles_FlipTheViewOption(ViewportKey key, ViewportModifiers modifiers, string option)
    {
        var session = NewSelectionSession(out _, out _);
        var sink = Sink(session);
        var before = option switch
        {
            "ShowWater" => session.Options.ShowWater,
            "ShowGrass" => session.Options.ShowGrass,
            "ShowRoomBounds" => session.Options.ShowRoomBounds,
            _ => session.Options.Lighting,
        };
        bool shift = modifiers.HasFlag(ViewportModifiers.Shift);
        bool control = modifiers.HasFlag(ViewportModifiers.Control);
        if (control) sink.KeyDown(ViewportKey.LeftControl);
        if (shift) sink.KeyDown(ViewportKey.LeftShift);
        sink.KeyDown(key);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(key);
        if (shift) sink.KeyUp(ViewportKey.LeftShift);
        if (control) sink.KeyUp(ViewportKey.LeftControl);
        session.Update(0.016f, Width, Height);

        var after = option switch
        {
            "ShowWater" => session.Options.ShowWater,
            "ShowGrass" => session.Options.ShowGrass,
            "ShowRoomBounds" => session.Options.ShowRoomBounds,
            _ => session.Options.Lighting,
        };
        after.Should().Be(!before, $"{key} flips the {option} view option");
        if (option == "ShowGrass") session.Renderer.ShowGrass.Should().BeFalse("the grass toggle gates the grass meshes");
        if (option == "ShowWater") session.Renderer.ShowWater.Should().BeFalse("the water toggle gates the water meshes");
        session.Dispose();
    }

    [Fact]
    public void Session_PlainJ_NoLongerTogglesWater()
    {
        var session = NewSelectionSession(out _, out _);
        var sink = Sink(session);
        bool before = session.Options.ShowWater;

        sink.KeyDown(ViewportKey.J);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.J);
        session.Update(0.016f, Width, Height);

        session.Options.ShowWater.Should().Be(before, "water moved to Shift+W");
        session.Dispose();
    }

    [Fact]
    public void ViewOptions_Apply_ReachesTheRendererToggles()
    {
        using var renderer = new GlRenderer();
        new ViewOptions { ShowWater = false, ShowGrass = false, Lighting = false }.Apply(renderer);
        renderer.ShowWater.Should().BeFalse("the water toggle gates the water meshes");
        renderer.ShowGrass.Should().BeFalse("the grass toggle gates the grass meshes");
        renderer.EnableLighting.Should().BeFalse("the lighting toggle renders fullbright");
    }

    [Fact]
    public void Session_CleanClick_PicksTheNodeUnderTheCursor()
    {
        var session = NewSelectionSession(out _, out var node);
        var sink = Sink(session);

        sink.PointerMove(Width / 2f, Height / 2f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        session.Selection!.IsSelected(node.Id).Should().BeTrue();
        session.Dispose();
    }

    [Fact]
    public void Session_CleanClick_LeavesTheCameraAloneAndOrbitsThePick()
    {
        var session = NewSelectionSession(out _, out var node);
        // Mesh space (8, 0, -30) — 30 units in front of the old target — is world (8, 30, 0).
        node.SetPlacement(new NodePlacement(new System.Numerics.Vector3(8f, 30f, 0f),
            System.Numerics.Vector3.Zero, 1f));
        var sink = Sink(session);
        var eyeBefore = session.Camera.GetEyePosition();
        var targetBefore = session.Camera.Target;
        var azimuthBefore = session.Camera.Azimuth;
        var elevationBefore = session.Camera.Elevation;

        // The node sits at mesh (8,0,-30); with the camera aimed at the origin from (0,0,100)
        // that projects to x ≈ 483, y = 300. Click there.
        sink.PointerMove(483f, 300f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        session.Selection!.IsSelected(node.Id).Should().BeTrue();
        // Selecting changes nothing at all: same eye, target, angles and distance.
        session.Camera.GetEyePosition().Should().Be(eyeBefore,
            "selecting must never move the camera's position");
        session.Camera.Target.Should().Be(targetBefore, "selecting must not move the anchor yet");
        session.Camera.Azimuth.Should().Be(azimuthBefore, "selecting must never turn the camera");
        session.Camera.Elevation.Should().Be(elevationBefore, "selecting must never turn the camera");
        session.Camera.Distance.Should().Be(100f);

        // Orbiting now glides the orbit centre onto the pick: over ~150 ms the eye slides
        // along the view direction — the view never turns, the apparent size is preserved —
        // until the anchor sits on the view axis, centred on screen. The drag starts well
        // clear of the gizmo's handles so the gizmo does not grab it.
        var pivot = new OpenTK.Mathematics.Vector3(8f, 0f, -30f);
        sink.PointerMove(350f, 80f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);   // the drag starts; the glide is captured, not yet applied

        // Starting the drag changes nothing at all: the glide only begins on the next frame.
        session.Camera.GetEyePosition().Should().Be(eyeBefore,
            "starting an anchored orbit must never jump the camera");
        session.Camera.Target.Should().Be(targetBefore);
        session.Camera.Azimuth.Should().Be(azimuthBefore, "starting an anchored orbit must never turn the camera");
        session.Camera.Elevation.Should().Be(elevationBefore);
        session.Camera.Distance.Should().Be(100f);

        // The glide slides the eye along the view direction until the anchor is centred at
        // its original distance.
        for (int i = 0; i < 20; i++) session.Update(0.016f, Width, Height);
        float anchorDist = (pivot - eyeBefore).Length;
        var expectedCentre = pivot;
        var expectedEye = pivot - (targetBefore - eyeBefore).Normalized() * anchorDist;
        session.Camera.Target.X.Should().BeApproximately(expectedCentre.X, 0.05f,
            "the orbit centre lands on the picked object");
        session.Camera.Target.Y.Should().BeApproximately(expectedCentre.Y, 0.05f);
        session.Camera.Target.Z.Should().BeApproximately(expectedCentre.Z, 0.05f);
        session.Camera.Distance.Should().BeApproximately(anchorDist, 0.05f,
            "the glide keeps the current distance to the anchor");
        session.Camera.Azimuth.Should().Be(azimuthBefore, "the glide never turns the view");
        session.Camera.Elevation.Should().Be(elevationBefore);
        var eyeGlided = session.Camera.GetEyePosition();
        eyeGlided.X.Should().BeApproximately(expectedEye.X, 0.05f,
            "the eye slid along the view direction, never turned");
        eyeGlided.Y.Should().BeApproximately(expectedEye.Y, 0.05f);
        eyeGlided.Z.Should().BeApproximately(expectedEye.Z, 0.05f);
        var centred = SkyRender.Viewport.Editing.TransformGizmo.ProjectToScreen(
            session.Camera, pivot, Width, Height);
        centred.Should().NotBeNull();
        centred!.Value.X.Should().BeApproximately(Width / 2f, 0.5f, "the picked object is centred on screen");
        centred.Value.Y.Should().BeApproximately(Height / 2f, 0.5f);

        sink.PointerMove(410f, 80f);
        session.Update(0.016f, Width, Height);   // dx = +60 while the button is held
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        // dx = +60 → azimuth delta −30° about world up, no elevation. The eye orbits the
        // picked object classically: anchor plus the spherical offset at the new azimuth.
        var eyeAfter = session.Camera.GetEyePosition();
        var expectedOrbitEye = pivot + new Vector3(
            MathF.Sin(MathHelper.DegreesToRadians(-30f)), 0f,
            MathF.Cos(MathHelper.DegreesToRadians(-30f))) * anchorDist;
        eyeAfter.X.Should().BeApproximately(expectedOrbitEye.X, 0.05f,
            "the eye orbits the picked object at the anchor's distance");
        eyeAfter.Y.Should().BeApproximately(expectedOrbitEye.Y, 0.05f);
        eyeAfter.Z.Should().BeApproximately(expectedOrbitEye.Z, 0.05f);
        session.Camera.Distance.Should().BeApproximately(anchorDist, 0.05f,
            "the orbit keeps the anchor's distance");
        session.Camera.Elevation.Should().BeApproximately(0f, 0.05f);
        session.Camera.Azimuth.Should().BeApproximately(-30f, 0.05f,
            "the view turned with the orbit instead of snapping to the pivot");
        var pivotScreenAfter = SkyRender.Viewport.Editing.TransformGizmo.ProjectToScreen(
            session.Camera, pivot, Width, Height);
        pivotScreenAfter.Should().NotBeNull();
        pivotScreenAfter!.Value.X.Should().BeApproximately(Width / 2f, 0.5f,
            "the picked object stays centred while the camera orbits it");
        pivotScreenAfter.Value.Y.Should().BeApproximately(Height / 2f, 0.5f);
        session.Dispose();
    }

    [Fact]
    public void Session_ConsecutiveOrbitDrags_KeepRevolvingAroundTheSameAnchor()
    {
        var session = NewSelectionSession(out _, out var node);
        // Mesh space (8, 0, -30) — 30 units in front of the old target — is world (8, 30, 0).
        node.SetPlacement(new NodePlacement(new System.Numerics.Vector3(8f, 30f, 0f),
            System.Numerics.Vector3.Zero, 1f));
        var sink = Sink(session);

        // Select the node (it projects to x ≈ 483, y = 300).
        sink.PointerMove(483f, 300f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        session.Selection!.IsSelected(node.Id).Should().BeTrue();

        var pivot = new Vector3(8f, 0f, -30f);
        float anchorDist = (pivot - session.Camera.GetEyePosition()).Length;

        // Two consecutive orbit drags of +60 px each, the centre glide given time to finish
        // after the first. The anchor persists across drags: both orbit the picked object
        // itself, at its distance, and neither drifts the camera vertically.
        sink.PointerMove(350f, 80f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        for (int i = 0; i < 20; i++) session.Update(0.016f, Width, Height);   // the glide completes
        sink.PointerMove(410f, 80f);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        var eyeAfterFirst = session.Camera.GetEyePosition();
        var expectedFirst = pivot + new Vector3(
            MathF.Sin(MathHelper.DegreesToRadians(-30f)), 0f,
            MathF.Cos(MathHelper.DegreesToRadians(-30f))) * anchorDist;
        eyeAfterFirst.X.Should().BeApproximately(expectedFirst.X, 0.05f,
            "the first drag orbits the picked object");
        eyeAfterFirst.Z.Should().BeApproximately(expectedFirst.Z, 0.05f);

        OrbitDrag(sink, session, 350f, 80f, 60f);

        // The azimuth accumulates (−60° after two drags), the eye stays at the anchor's
        // distance, and a horizontal orbit never moves the eye vertically — the wobble
        // symptom this contract pins down.
        var eye = session.Camera.GetEyePosition();
        var expectedSecond = pivot + new Vector3(
            MathF.Sin(MathHelper.DegreesToRadians(-60f)), 0f,
            MathF.Cos(MathHelper.DegreesToRadians(-60f))) * anchorDist;
        session.Camera.Azimuth.Should().BeApproximately(-60f, 0.05f,
            "consecutive drags keep turning the view around the same centre");
        session.Camera.Elevation.Should().BeApproximately(0f, 0.05f);
        eye.X.Should().BeApproximately(expectedSecond.X, 0.05f,
            "the second drag keeps orbiting the picked object itself");
        eye.Y.Should().BeApproximately(0f, 0.05f,
            "a horizontal orbit never drifts the eye vertically");
        eye.Z.Should().BeApproximately(expectedSecond.Z, 0.05f);
        (pivot - eye).Length.Should().BeApproximately(anchorDist, 0.05f,
            "the orbit stays exactly at the picked object's distance");

        var pivotScreenAfter = TransformGizmo.ProjectToScreen(session.Camera, pivot, Width, Height);
        pivotScreenAfter.Should().NotBeNull();
        pivotScreenAfter!.Value.X.Should().BeApproximately(Width / 2f, 0.5f,
            "the picked object stays centred across consecutive drags");
        pivotScreenAfter.Value.Y.Should().BeApproximately(Height / 2f, 0.5f);
        session.Dispose();
    }

    [Fact]
    public void Session_OrbitDragReturningToItsStart_IsNotMisreadAsAClick()
    {
        var session = NewSelectionSession(out _, out var node);
        // Mesh space (8, 0, -30) — 30 units in front of the old target — is world (8, 30, 0).
        node.SetPlacement(new NodePlacement(new System.Numerics.Vector3(8f, 30f, 0f),
            System.Numerics.Vector3.Zero, 1f));
        var sink = Sink(session);

        // Select the node (it projects to x ≈ 483, y = 300).
        sink.PointerMove(483f, 300f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        session.Selection!.IsSelected(node.Id).Should().BeTrue();

        var pivot = new Vector3(8f, 0f, -30f);

        // An orbit drag that circles the cursor around a point well clear of the gizmo and
        // lands back exactly where it started. Its net displacement is zero — inside the
        // click threshold — but it is a navigation gesture: committing the pick on release
        // would read it as a click on the empty space under the cursor and clear the
        // selection and the orbit anchor mid-workflow.
        sink.PointerMove(200f, 150f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        for (int i = 1; i <= 72; i++)
        {
            float a = i * MathF.Tau / 72f;
            sink.PointerMove(200f + MathF.Cos(a) * 4f, 150f + MathF.Sin(a) * 4f);
            session.Update(0.016f, Width, Height);
        }
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        session.Selection!.IsSelected(node.Id).Should().BeTrue(
            "an orbit drag that returns to its start is navigation, not a click on empty space");

        // The anchor survived, so the next drag still orbits at the picked object's
        // distance, turning the view without drifting the eye vertically.
        var eyeYBefore = session.Camera.GetEyePosition().Y;
        OrbitDrag(sink, session, 350f, 80f, 60f);
        session.Camera.Azimuth.Should().BeApproximately(-32f, 0.5f,
            "the next drag still orbits around the picked object's distance");
        session.Camera.GetEyePosition().Y.Should().BeApproximately(eyeYBefore, 0.1f,
            "a horizontal orbit never drifts the eye vertically");
        session.Dispose();
    }

    [Fact]
    public void Session_ClearingTheSelection_RevertsOrbitToTheCameraTarget()
    {
        var session = NewSelectionSession(out _, out var node);
        node.SetPlacement(new NodePlacement(new System.Numerics.Vector3(8f, 30f, 0f),
            System.Numerics.Vector3.Zero, 1f));
        var sink = Sink(session);

        // Select the node and orbit it once (anchored, at the pick's distance).
        sink.PointerMove(483f, 300f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        OrbitDrag(sink, session, 350f, 80f, 60f);
        session.Camera.Azimuth.Should().BeApproximately(-30f, 0.05f);

        // A click on empty space clears the selection and with it the anchor.
        sink.PointerMove(100f, 100f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        session.Selection!.Nodes.Should().BeEmpty();

        // The next drag orbits the camera's own target classically: the eye lands on the
        // target plus the spherical offset at the new azimuth, not a rotation about the
        // cleared anchor.
        var targetBefore = session.Camera.Target;
        OrbitDrag(sink, session, 350f, 80f, 60f);
        session.Camera.Azimuth.Should().BeApproximately(-60f, 0.05f);
        var expectedEye = targetBefore + new Vector3(
            MathF.Sin(MathHelper.DegreesToRadians(-60f)), 0f,
            MathF.Cos(MathHelper.DegreesToRadians(-60f))) * session.Camera.Distance;
        var eye = session.Camera.GetEyePosition();
        eye.X.Should().BeApproximately(expectedEye.X, 0.05f,
            "with no anchor the orbit revolves around the camera's own target again");
        eye.Y.Should().BeApproximately(expectedEye.Y, 0.05f);
        eye.Z.Should().BeApproximately(expectedEye.Z, 0.05f);
        session.Dispose();
    }

    [Fact]
    public void Gizmo_AxisLength_KeepsItsScreenSizeWhileTheCameraOrbitsAnOffAxisAnchor()
    {
        var gizmo = new TransformGizmo();
        var camera = CameraLookingAtOrigin();
        // A pivot far off the view axis: its depth along the view axis and its eye distance
        // diverge, and the eye distance swings as the camera revolves around the origin —
        // which is what made the old distance-sized gizmo breathe on screen.
        var pivot = new Vector3(80f, 0f, 0f);

        // The true on-screen size: the projected pixel length of the gizmo's Y axis (world
        // up stays perpendicular to the view at every azimuth here, so the projection shows
        // the axis at full length).
        float ScreenAxisPixels(OrbitCamera c)
        {
            var length = gizmo.AxisLength(c, pivot, Height);
            var a = TransformGizmo.ProjectToScreen(c, pivot, Width, Height);
            var b = TransformGizmo.ProjectToScreen(c, pivot + Vector3.UnitY * length, Width, Height);
            return (b!.Value - a!.Value).Length;
        }

        float atZero = ScreenAxisPixels(camera);
        camera.Azimuth = 90f;
        float atQuarter = ScreenAxisPixels(camera);
        camera.Azimuth = 180f;
        float atHalf = ScreenAxisPixels(camera);

        atZero.Should().BeApproximately(gizmo.AxisLengthPx, 1f,
            "the axis draws AxisLengthPx pixels at the pivot's depth");
        atQuarter.Should().BeApproximately(atZero, 1f,
            "revolving the camera 90° about an anchor away from the pivot keeps the gizmo's screen size");
        atHalf.Should().BeApproximately(atZero, 1f,
            "revolving the camera 180° keeps the gizmo's screen size");
    }

    [Fact]
    public void Session_AnchoredOrbit_ElevatesAboutTheCameraRightAxis()
    {
        var session = NewSelectionSession(out _, out var node);
        // The camera at azimuth 90 looks along -X; its right axis is world -Z. The node
        // sits off the view axis at mesh (0, 0, -15) — placement (0, 15, 0) — so the
        // anchor is not on the orbit axis.
        node.SetPlacement(new NodePlacement(new System.Numerics.Vector3(0f, 15f, 0f),
            System.Numerics.Vector3.Zero, 1f));
        session.Camera.Azimuth = 90f;
        var sink = Sink(session);

        // The anchor projects to x ≈ 603, y = 300. Click to select (no gizmo exists yet).
        sink.PointerMove(603f, 300f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        session.Selection!.IsSelected(node.Id).Should().BeTrue();

        var pivot = new Vector3(0f, 0f, -15f);
        var eyeBefore = session.Camera.GetEyePosition();

        // A purely vertical drag: +60 px → elevation +30°. The orbit pitches about the
        // camera's right axis (world -Z) — the view turns down, the azimuth stays.
        // (Elevating about world X instead — the camera's forward here — would turn nothing.)
        sink.PointerMove(150f, 80f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        // Starting the drag changes nothing — the glide only begins on the next frame.
        session.Camera.GetEyePosition().Should().Be(eyeBefore,
            "starting an anchored orbit must never jump the camera");
        sink.PointerMove(150f, 140f);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        for (int i = 0; i < 20; i++) session.Update(0.016f, Width, Height);   // the glide completes

        session.Camera.Elevation.Should().BeApproximately(30f, 0.05f,
            "a vertical drag pitches the view about the camera's right axis");
        session.Camera.Azimuth.Should().BeApproximately(90f, 0.05f,
            "a vertical drag never turns the azimuth");
        // The eye orbits the picked object itself: anchor plus the spherical offset at
        // (azimuth 90, elevation 30) and the anchor's distance.
        float anchorDist = (pivot - eyeBefore).Length;
        var expectedEye = pivot + new Vector3(
            MathF.Cos(MathHelper.DegreesToRadians(30f)) * MathF.Sin(MathHelper.DegreesToRadians(90f)),
            MathF.Sin(MathHelper.DegreesToRadians(30f)),
            MathF.Cos(MathHelper.DegreesToRadians(30f)) * MathF.Cos(MathHelper.DegreesToRadians(90f))
        ) * anchorDist;
        var eye = session.Camera.GetEyePosition();
        eye.X.Should().BeApproximately(expectedEye.X, 0.05f, "the eye orbits the picked object");
        eye.Y.Should().BeApproximately(expectedEye.Y, 0.05f);
        eye.Z.Should().BeApproximately(expectedEye.Z, 0.05f);
        session.Dispose();
    }

    /// <summary>One orbit drag: press at (<paramref name="x"/>, <paramref name="y"/>), move
    /// <paramref name="dx"/> px right, release. Far enough from the gizmo's handles that the
    /// drag is navigation, and long enough that the select flow reads it as a drag, not a
    /// click.</summary>
    private static void OrbitDrag(IViewportInputSink sink, ViewportSession session, float x, float y, float dx)
    {
        sink.PointerMove(x, y);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(x + dx, y);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
    }

    [Fact]
    public void Session_DragIsNavigationAndDoesNotPick()
    {
        var session = NewSelectionSession(out _, out var node);
        var sink = Sink(session);

        sink.PointerMove(Width / 2f, Height / 2f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(Width / 2f + 200f, Height / 2f);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        session.Selection!.IsSelected(node.Id).Should().BeFalse();
        session.Dispose();
    }

    [Fact]
    public void Session_ClickOnEmptySpace_ClearsTheSelection()
    {
        var session = NewSelectionSession(out _, out var node);
        var sink = Sink(session);
        session.Selection!.Add(node.Id);

        sink.PointerMove(40f, 40f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        session.Selection.Nodes.Should().BeEmpty();
        session.Dispose();
    }

    [Fact]
    public void Session_CtrlDrag_AreaSelects()
    {
        var session = NewSelectionSession(out _, out var node);
        var sink = Sink(session);

        sink.PointerMove(Width / 2f, Height / 2f);
        sink.KeyDown(ViewportKey.LeftControl);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(Width / 2f + 100f, Height / 2f + 100f);
        sink.ButtonUp(ViewportMouseButton.Left);
        sink.KeyUp(ViewportKey.LeftControl);
        session.Update(0.016f, Width, Height);

        session.Selection!.IsSelected(node.Id).Should().BeTrue();
        session.Dispose();
    }

    [Fact]
    public void Session_HoverFollowsThePointer()
    {
        var session = NewSelectionSession(out _, out var node);
        var sink = Sink(session);
        SceneNode? hovered = null;
        session.HoverChanged += n => hovered = n;

        sink.PointerMove(Width / 2f, Height / 2f);
        session.Update(0.016f, Width, Height);
        session.Hovered.Should().BeSameAs(node);
        hovered.Should().BeSameAs(node);

        sink.PointerMove(40f, 40f);
        session.Update(0.016f, Width, Height);
        session.Hovered.Should().BeNull();
        hovered.Should().BeNull();
        session.Dispose();
    }

    [Fact]
    public void Builder_WithSelection_EnablesTheSceneGraph()
    {
        using var session = ViewportSession.Wrap(new GlRenderer()).WithSelection().Build();
        session.Scene.Should().NotBeNull();
        session.Selection.Should().NotBeNull();
    }

    // ---- filter ----

    [Fact]
    public void Picker_Filter_ExcludesRejectedNodes()
    {
        using var renderer = new GlRenderer();
        var graph = new SceneGraph(renderer);
        var model = graph.AddNode(1, "model", NodeKind.Model);
        model.AddShape(TriangleMesh(0f), null);
        var water = graph.AddNode(2, "water", NodeKind.Water);
        water.AddShape(TriangleMesh(10f), null);
        var camera = CameraLookingAtOrigin();
        var ray = ViewportPicker.RayFromScreen(camera, Width / 2f, Height / 2f, Width, Height);

        // Unfiltered: the water plane (nearer) wins.
        ViewportPicker.Pick(graph, ray)!.Node.Id.Should().Be(2ul);

        // Default selection filter: only placed models are pickable.
        var options = new SelectionOptions();
        ViewportPicker.Pick(graph, ray, options.IsSelectable)!.Node.Id.Should().Be(1ul);

        // A node marked unselectable is invisible to the pick too.
        model.Selectable = false;
        ViewportPicker.Pick(graph, ray, options.IsSelectable).Should().BeNull();
    }

    [Fact]
    public void Picker_PickArea_RespectsTheFilter()
    {
        using var renderer = new GlRenderer();
        var graph = new SceneGraph(renderer);
        graph.AddNode(1, "model", NodeKind.Model).AddShape(TriangleMesh(0f), null);
        graph.AddNode(2, "terrain", NodeKind.Terrain).AddShape(TriangleMesh(0f), null);
        var camera = CameraLookingAtOrigin();
        var options = new SelectionOptions();

        var picks = ViewportPicker.PickArea(graph, camera, (300, 200), (500, 400), Width, Height, options.IsSelectable);
        picks.Select(p => p.Node.Id).Should().Equal([1ul]);
    }

    [Fact]
    public void Session_CtrlClick_TogglesExactlyTheObjectUnderTheCursor()
    {
        var session = NewSelectionSession(out var graph, out var node);
        var sink = Sink(session);
        // A second node behind the first: its bounding sphere also covers the click point,
        // but the triangle-precise ray pick must not return it.
        var behind = graph.AddNode(2, "behind", NodeKind.Model);
        behind.AddShape(TriangleMesh(-50f), null);

        sink.PointerMove(Width / 2f, Height / 2f);
        sink.KeyDown(ViewportKey.LeftControl);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        sink.KeyUp(ViewportKey.LeftControl);
        session.Update(0.016f, Width, Height);

        session.Selection!.Nodes.Should().Contain(node.Id);
        session.Selection.Nodes.Should().NotContain(behind.Id);
        session.Dispose();
    }

    [Fact]
    public void Session_CtrlDrag_DrawsTheRubberBandRectangle()
    {
        var session = NewSelectionSession(out _, out var node);
        var sink = Sink(session);

        sink.PointerMove(Width / 2f, Height / 2f);
        sink.KeyDown(ViewportKey.LeftControl);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(Width / 2f + 100f, Height / 2f + 100f);
        session.Update(0.016f, Width, Height);

        session.Debug!.ShapeCount.Should().BeGreaterThan(0);
        session.Dispose();
    }

    [Fact]
    public void Session_Hover_SkipsUnselectableNodes()
    {
        var session = NewSelectionSession(out _, out var node);
        var sink = Sink(session);
        var water = session.Scene!.AddNode(2, "water", NodeKind.Water);
        water.AddShape(TriangleMesh(50f), null);

        sink.PointerMove(Width / 2f, Height / 2f);
        session.Update(0.016f, Width, Height);

        // The water plane is nearer, but only placed models are pickable.
        session.Hovered.Should().BeSameAs(node);
        session.Dispose();
    }

    // ---- editor marker pick rule ----

    [Fact]
    public void EditorMarkerPickRule_EffectShapesAreNeverPickable()
    {
        // Effect-shader shapes (mist, fog, clouds, glow) are never pickable — they can span
        // the cell and would swallow every click. The one exception is the Creation Kit's
        // EditorMarker pick handle (the pick handle carries an effect shader of its own and
        // is picked only while markers are shown); lighting-shader shapes stay pickable.
        EditorMarkerPickRule.IsPickable("EditorMarker", hasEffectShader: false).Should().BeTrue();
        EditorMarkerPickRule.IsPickable("EditorMarker", hasEffectShader: true).Should().BeTrue();
        EditorMarkerPickRule.IsPickable("Mist", hasEffectShader: true).Should().BeFalse();
        EditorMarkerPickRule.IsPickable("Glow", hasEffectShader: true).Should().BeFalse();
        EditorMarkerPickRule.IsPickable("Body", hasEffectShader: false).Should().BeTrue();

        // A marker-flagged reference's whole model is the marker gizmo (XMarker's
        // MarkerX:0 and friends carry effect shaders): its shapes stay pickable — the
        // picker gates them on the editor-markers toggle — so it needs no bounds box.
        EditorMarkerPickRule.IsPickable("MarkerX:0", hasEffectShader: true, markerReference: true).Should().BeTrue();
        EditorMarkerPickRule.IsPickable("MarkerX:0", hasEffectShader: true, markerReference: false).Should().BeFalse();
    }

    [Fact]
    public void Picker_WireframeHandleIsHitOnlyNearItsEdges()
    {
        // The bounds box of an effect-only model is picked where it is drawn: clicking the
        // wireframe edge selects the box, clicking its empty face does not.
        using var renderer = new GlRenderer();
        var graph = new SceneGraph(renderer);
        var cloud = graph.AddNode(2, "cloud", NodeKind.Model);
        cloud.AddShape(BoxCorners(10f), "bounds").PickEdges = true;
        var camera = CameraLookingAtOrigin();
        var pixelScale = ViewportPicker.PixelScale(camera.FieldOfView, Height);
        Ray RayAt(Vector2 s) => ViewportPicker.RayFromScreen(camera, s.X, s.Y, Width, Height);

        var centre = ScreenOf(camera, Vector3.Zero);
        ViewportPicker.Pick(graph, RayAt(centre), pixelWorldAtUnitDepth: pixelScale)
            .Should().BeNull("the box's empty interior is not the handle");

        var corner = ScreenOf(camera, new Vector3(10f, 10f, 10f));
        ViewportPicker.Pick(graph, RayAt(corner), pixelWorldAtUnitDepth: pixelScale)!
            .Node.Id.Should().Be(2ul, "a click on the wireframe edge picks the box");
    }

    [Fact]
    public void Picker_WireframeHandleDoesNotSwallowGeometryInsideItsBox()
    {
        // A click through the box's empty face reaches the geometry visible there; only a
        // click on the outline itself takes the box — and then in the normal depth order.
        using var renderer = new GlRenderer();
        var graph = new SceneGraph(renderer);
        var mountain = graph.AddNode(1, "mountain", NodeKind.Model);
        mountain.AddShape(TriangleMesh(0f), "Body");
        var cloud = graph.AddNode(2, "cloud", NodeKind.Model);
        cloud.AddShape(BoxCorners(10f), "bounds").PickEdges = true;
        var camera = CameraLookingAtOrigin();
        var pixelScale = ViewportPicker.PixelScale(camera.FieldOfView, Height);

        var centre = ScreenOf(camera, Vector3.Zero);
        var centreRay = ViewportPicker.RayFromScreen(camera, centre.X, centre.Y, Width, Height);
        ViewportPicker.Pick(graph, centreRay, pixelWorldAtUnitDepth: pixelScale)!
            .Node.Id.Should().Be(1ul, "the mountain behind the box's empty face is picked, not the box");

        var corner = ScreenOf(camera, new Vector3(10f, 10f, 10f));
        var cornerRay = ViewportPicker.RayFromScreen(camera, corner.X, corner.Y, Width, Height);
        ViewportPicker.Pick(graph, cornerRay, pixelWorldAtUnitDepth: pixelScale)!
            .Node.Id.Should().Be(2ul, "the box's near edge is in front of the mountain and wins on its edge");
    }

    [Fact]
    public void PickerArea_WireframeHandleTakesPartOnlyWhereItsOutlineIs()
    {
        using var renderer = new GlRenderer();
        var graph = new SceneGraph(renderer);
        var mountain = graph.AddNode(1, "mountain", NodeKind.Model);
        mountain.AddShape(TriangleMesh(0f), "Body");
        var cloud = graph.AddNode(2, "cloud", NodeKind.Model);
        cloud.AddShape(BoxCorners(10f), "bounds").PickEdges = true;
        var camera = CameraLookingAtOrigin();

        // A rectangle over the middle of the box face doesn't reach any edge: only the
        // mountain inside is caught.
        var centre = ScreenOf(camera, Vector3.Zero);
        var middle = ViewportPicker.PickArea(graph, camera, (centre.X - 2f, centre.Y - 2f), (centre.X + 2f, centre.Y + 2f), Width, Height);
        middle.Select(p => p.Node.Id).Should().Equal([1ul]);

        // A rectangle over the whole box catches its edges too, nearest first: the box's
        // near edge sits in front of the mountain.
        float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
        for (int i = 0; i < 8; i++)
        {
            var s = ScreenOf(camera, new Vector3(
                (i & 1) != 0 ? 10f : -10f, (i & 2) != 0 ? 10f : -10f, (i & 4) != 0 ? 10f : -10f));
            minX = MathF.Min(minX, s.X); maxX = MathF.Max(maxX, s.X);
            minY = MathF.Min(minY, s.Y); maxY = MathF.Max(maxY, s.Y);
        }
        var picks = ViewportPicker.PickArea(graph, camera, (minX - 2f, minY - 2f), (maxX + 2f, maxY + 2f), Width, Height);
        picks.Select(p => p.Node.Id).Should().Equal([2ul, 1ul]);
    }

    [Fact]
    public void Picker_SkipsShapesThatAreNotPickable()
    {
        // One node: a small pickable marker at the origin and a large unpickable
        // effect-shader mesh to its right (the mist that would swallow every click).
        using var renderer = new GlRenderer();
        var graph = new SceneGraph(renderer);
        var node = graph.AddNode(1, "misty", NodeKind.Model);
        node.AddShape(TriangleMesh(0f), "EditorMarker");
        var mist = TriangleMesh(0f);
        mist.ModelTransform = Matrix4.CreateTranslation(20f, 0f, 0f);
        node.AddShape(mist, "Mist").Pickable = false;
        var camera = CameraLookingAtOrigin();

        // A click on the mist's geometry selects nothing.
        var mistRay = ViewportPicker.RayFromScreen(camera, 670f, Height / 2f, Width, Height);
        ViewportPicker.Pick(graph, mistRay).Should().BeNull();

        // A click on the marker selects the node.
        var markerRay = ViewportPicker.RayFromScreen(camera, Width / 2f, Height / 2f, Width, Height);
        ViewportPicker.Pick(graph, markerRay)!.Node.Id.Should().Be(1ul);

        // An area over the whole screen returns the node once (via the marker); the
        // mist's footprint contributes nothing.
        var picks = ViewportPicker.PickArea(graph, camera, (0, 0), (Width, Height), Width, Height);
        picks.Select(p => p.Node.Id).Should().Equal([1ul]);
    }

    [Fact]
    public void Picker_EditorMarkerShapesArePickableOnlyWhenIncluded()
    {
        using var renderer = new GlRenderer();
        var graph = new SceneGraph(renderer);
        var node = graph.AddNode(1, "misty", NodeKind.Model);
        var marker = TriangleMesh(0f);
        node.AddShape(marker, "EditorMarker").Mesh.IsEditorMarker = true;
        var camera = CameraLookingAtOrigin();
        var ray = ViewportPicker.RayFromScreen(camera, Width / 2f, Height / 2f, Width, Height);

        // Markers shown (the default): the marker is the pick handle.
        ViewportPicker.Pick(graph, ray)!.Node.Id.Should().Be(1ul);

        // Markers hidden: the handle is not pickable either.
        ViewportPicker.Pick(graph, ray, includeEditorMarkers: false).Should().BeNull();
        ViewportPicker.PickArea(graph, camera, (0, 0), (Width, Height), Width, Height,
            includeEditorMarkers: false).Should().BeEmpty();
    }

    [Fact]
    public void Session_ClickSelectsTheHoveredWireframeBoxEvenWhenThePointerJittersWhilePressed()
    {
        // A click commits what the pointer was over when the button went down: the pick is
        // taken at the press through the same path hover uses. Holding the button lets a
        // pixel of pointer jitter orbit the camera a hair (the orbit runs half a degree a
        // pixel), so re-picking at the release would test the press point against a turned
        // view and slip off the wireframe's narrow edge onto the geometry behind it.
        var session = NewSelectionSession(out _, out _);
        var sink = Sink(session);
        var behind = session.Scene!.AddNode(2, "behind", NodeKind.Model);
        behind.AddShape(new GlMesh
        {
            CpuPositions =
            [
                new System.Numerics.Vector3(-60f, -60f, -20f),
                new System.Numerics.Vector3(60f, -60f, -20f),
                new System.Numerics.Vector3(0f, 60f, -20f),
            ],
        }, "Body");
        var cloud = session.Scene.AddNode(3, "cloud", NodeKind.Model);
        var boundsMesh = new GlMesh
        {
            CpuPositions = Enumerable.Range(0, 8).Select(i => new System.Numerics.Vector3(
                (i & 1) != 0 ? 5f : -5f,
                (i & 2) != 0 ? 5f : -5f,
                (i & 4) != 0 ? 55f : 45f)).ToArray(),
        };
        cloud.AddShape(boundsMesh, "bounds").PickEdges = true;

        // Hover the middle of the box's near vertical wireframe edge (in front of the
        // geometry behind it, its own face empty at the centre).
        var edge = ScreenOf(session.Camera, new Vector3(5f, 0f, 55f));
        sink.PointerMove(edge.X, edge.Y);
        session.Update(0.016f, Width, Height);
        session.Hovered?.Id.Should().Be(3ul, "the pointer is over the box's wireframe edge");

        // Press, jitter the pointer two pixels while the button is held, then release —
        // still within the click threshold, so this is a click, not an orbit drag.
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(edge.X + 2f, edge.Y);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        session.Selection!.Nodes.Should().Contain(3ul, "the click commits the box hover found");
        session.Selection.Nodes.Should().NotContain(2ul, "the geometry behind the box is not what was clicked");
        session.Dispose();
    }

    [Fact]
    public void Picker_RoomBoundShapesArePickableOnlyWhenIncluded()
    {
        using var renderer = new GlRenderer();
        var graph = new SceneGraph(renderer);
        var node = graph.AddNode(1, "room bounds", NodeKind.Marker);
        node.AddShape(TriangleMesh(0f), "room bounds").Mesh.IsRoomBound = true;
        var camera = CameraLookingAtOrigin();
        var ray = ViewportPicker.RayFromScreen(camera, Width / 2f, Height / 2f, Width, Height);

        // Room bounds shown (the toggle on): the bound is a pick handle.
        ViewportPicker.Pick(graph, ray, includeRoomBounds: true)!.Node.Id.Should().Be(1ul);

        // Hidden (the default): the bound must not swallow clicks either.
        ViewportPicker.Pick(graph, ray, includeRoomBounds: false).Should().BeNull();
        ViewportPicker.PickArea(graph, camera, (0, 0), (Width, Height), Width, Height,
            includeRoomBounds: false).Should().BeEmpty();
    }

    [Fact]
    public void Session_RoomBoundNodesPickOnlyWhileRoomBoundsAreShown()
    {
        var session = NewSelectionSession(out _, out _);
        var sink = Sink(session);
        var bound = session.Scene!.AddNode(9, "RoomMarker", NodeKind.Marker);
        var boundMesh = TriangleMesh(0f);
        boundMesh.ModelTransform = Matrix4.CreateTranslation(20f, 0f, 0f);
        // The installer flags every room-bound mesh IsRoomBound; the pick gate is shape-level.
        bound.AddShape(boundMesh, null).Mesh.IsRoomBound = true;

        // Room bounds hidden (the default): a click on the bound selects nothing.
        sink.PointerMove(670f, Height / 2f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        session.Selection!.Nodes.Should().NotContain(9ul);

        // Room bounds shown (B): the same click selects the bound.
        sink.KeyDown(ViewportKey.B);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.B);
        session.Update(0.016f, Width, Height);
        session.Options.ShowRoomBounds.Should().BeTrue();

        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        session.Selection.Nodes.Should().Contain(9ul);
        session.Dispose();
    }

    [Fact]
    public void Session_MarkerNodesPickOnlyWhileMarkersAreShown()
    {
        var session = NewSelectionSession(out _, out _);
        var sink = Sink(session);
        var marker = session.Scene!.AddNode(9, "XMarkerHeading", NodeKind.Marker);
        var markerMesh = TriangleMesh(0f);
        markerMesh.ModelTransform = Matrix4.CreateTranslation(20f, 0f, 0f);
        // The installer flags every marker mesh IsEditorMarker; the pick gate is shape-level.
        marker.AddShape(markerMesh, null).Mesh.IsEditorMarker = true;

        // Markers hidden (the default): a click on the marker selects nothing.
        sink.PointerMove(670f, Height / 2f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        session.Selection!.Nodes.Should().NotContain(9ul);

        // Markers shown (M): the same click selects the marker.
        sink.KeyDown(ViewportKey.M);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.M);
        session.Update(0.016f, Width, Height);
        session.Options.ShowEditorMarkers.Should().BeTrue();

        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        session.Selection.Nodes.Should().Contain(9ul);
        session.Dispose();
    }

    [Fact]
    public void Picker_InitiallyDisabledShapesArePickableOnlyWhenIncluded()
    {
        using var renderer = new GlRenderer();
        var graph = new SceneGraph(renderer);
        var node = graph.AddNode(1, "disabled thing", NodeKind.Model);
        var shape = TriangleMesh(0f);
        node.AddShape(shape, null).Mesh.IsInitiallyDisabled = true;
        var camera = CameraLookingAtOrigin();
        var ray = ViewportPicker.RayFromScreen(camera, Width / 2f, Height / 2f, Width, Height);

        // Shown (the toggle on): the disabled reference is pickable like any mesh.
        ViewportPicker.Pick(graph, ray, includeDisabledRefs: true)!.Node.Id.Should().Be(1ul);

        // Hidden (the default): it must not swallow the click either.
        ViewportPicker.Pick(graph, ray, includeDisabledRefs: false).Should().BeNull();
        ViewportPicker.PickArea(graph, camera, (0, 0), (Width, Height), Width, Height,
            includeDisabledRefs: false).Should().BeEmpty();
    }

    [Fact]
    public void Session_ToggleDisabledRefs_FlipsTheViewOptionAndTheRenderer()
    {
        var session = NewSelectionSession(out _, out _);
        var sink = Sink(session);
        session.Options.ShowDisabledRefs.Should().BeFalse();
        session.Renderer.ShowDisabledRefs.Should().BeFalse();

        sink.KeyDown(ViewportKey.N);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.N);
        session.Update(0.016f, Width, Height);

        session.Options.ShowDisabledRefs.Should().BeTrue();
        session.Renderer.ShowDisabledRefs.Should().BeTrue();

        sink.KeyDown(ViewportKey.N);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.N);
        session.Update(0.016f, Width, Height);

        session.Options.ShowDisabledRefs.Should().BeFalse();
        session.Renderer.ShowDisabledRefs.Should().BeFalse();
        session.Dispose();
    }

    [Fact]
    public void Session_DisabledNodesPickOnlyWhileShown()
    {
        var session = NewSelectionSession(out _, out _);
        var sink = Sink(session);
        var node = session.Scene!.AddNode(9, "DisabledChest", NodeKind.Model);
        var mesh = TriangleMesh(0f);
        mesh.ModelTransform = Matrix4.CreateTranslation(20f, 0f, 0f);
        // The installer flags every mesh of a disabled reference IsInitiallyDisabled.
        node.AddShape(mesh, null).Mesh.IsInitiallyDisabled = true;

        // Hidden (the default): a click on the disabled reference selects nothing.
        sink.PointerMove(670f, Height / 2f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        session.Selection!.Nodes.Should().NotContain(9ul);

        // Shown (N): the same click selects it.
        sink.KeyDown(ViewportKey.N);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.N);
        session.Update(0.016f, Width, Height);
        session.Options.ShowDisabledRefs.Should().BeTrue();

        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        session.Selection.Nodes.Should().Contain(9ul);
        session.Dispose();
    }

    [Fact]
    public void Session_ClickingATeleportMarker_RaisesTheNavigationEvent()
    {
        var session = NewSelectionSession(out _, out _);
        var sink = Sink(session);
        var node = session.Scene!.AddNode(9, "Teleport: Riverwood", NodeKind.Marker);
        var mesh = TriangleMesh(0f);
        mesh.ModelTransform = Matrix4.CreateTranslation(20f, 0f, 0f);
        // The installer flags the teleport board's meshes IsEditorMarker and hangs the link
        // off the node's Tag.
        node.AddShape(mesh, null).Mesh.IsEditorMarker = true;
        var link = new TeleportLink("Skyrim.esm:0x123456", "BleakFallsBarrowDoor", "Skyrim.esm:0xABCDEF",
            "BleakFallsBarrow", new System.Numerics.Vector3(1f, 2f, 3f));
        node.Tag = link;

        TeleportLink? raised = null;
        session.TeleportMarkerActivated += l => raised = l;

        // Markers hidden (the default): the marker is not pickable, so no navigation.
        sink.PointerMove(670f, Height / 2f);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        raised.Should().BeNull();

        // Markers shown (M): the click selects the marker and raises the navigation event.
        sink.KeyDown(ViewportKey.M);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.M);
        session.Update(0.016f, Width, Height);

        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        raised.Should().BeSameAs(link, "clicking a teleport marker hands its link to the host");
        session.Selection!.Nodes.Should().Contain(9ul);
        session.Dispose();
    }

    [Fact]
    public void SelectionSet_HighlightsOnlyPickableShapes()
    {
        using var renderer = new GlRenderer();
        var (graph, node) = AddTriangleNode(renderer, 1);
        var mist = TriangleMesh(0f);
        mist.ModelTransform = Matrix4.CreateTranslation(20f, 0f, 0f);
        var mistShape = node.AddShape(mist, "Mist");
        mistShape.Pickable = false;
        var selection = new SelectionSet(graph, new SelectionOptions());

        selection.Add(1ul);

        node.Shapes[0].Mesh.ShowOutline.Should().BeTrue();
        mistShape.Mesh.ShowOutline.Should().BeFalse("the highlight outlines what can be picked, not the mist with it");

        selection.Remove(1ul);
        node.Shapes[0].Mesh.ShowOutline.Should().BeFalse();
        mistShape.Mesh.ShowOutline.Should().BeFalse();
    }

    [Fact]
    public void SelectionSet_EditorMarkerShapesOutlineOnHoverAndSelection()
    {
        // Editor markers are pickable shapes like any other: a model carrying an
        // EditorMarker pick handle, or a marker reference's model, outlines on hover and
        // selection — the renderer's outline pass draws the flag on marker meshes too.
        using var renderer = new GlRenderer();
        var (graph, node) = AddTriangleNode(renderer, 1);
        var marker = TriangleMesh(0f);
        marker.IsEditorMarker = true;
        node.AddShape(marker, "EditorMarker");
        var selection = new SelectionSet(graph, new SelectionOptions());

        selection.Add(1ul);

        selection.IsSelected(1ul).Should().BeTrue();
        node.Shapes[0].Mesh.ShowOutline.Should().BeTrue("a selected model outlines its pickable shapes");
        marker.ShowOutline.Should().BeTrue("the editor marker shape outlines with it");

        selection.Clear();
        node.Shapes[0].Mesh.ShowOutline.Should().BeFalse();
        marker.ShowOutline.Should().BeFalse();

        selection.Hovered = 1ul;
        node.Shapes[0].Mesh.ShowOutline.Should().BeTrue("hovering the model outlines it");
        marker.ShowOutline.Should().BeTrue("hovering outlines the editor marker shape too");

        selection.Hovered = null;
        marker.ShowOutline.Should().BeFalse();

        ViewportPicker.Pick(graph, new Ray(new Vector3(0f, 0f, 100f), -Vector3.UnitZ))
            .Should().NotBeNull("the model's shapes are still pickable");
    }

    [Fact]
    public void SelectionSet_TriggerBoxGetsHoverAndSelectionOutline()
    {
        // A trigger box is the reference's own XPRM primitive drawn behind the editor
        // markers gate; it outlines on hover and selection like any other object.
        using var renderer = new GlRenderer();
        var graph = new SceneGraph(renderer);
        var node = graph.AddNode(1, "TriggerBox trigger", NodeKind.Marker);
        var trigger = TriangleMesh(0f);
        trigger.IsEditorMarker = true;
        node.AddShape(trigger, "trigger");
        var selection = new SelectionSet(graph, new SelectionOptions());

        selection.Hovered = 1ul;
        trigger.ShowOutline.Should().BeTrue("hovering a trigger box outlines it");

        selection.Hovered = null;
        trigger.ShowOutline.Should().BeFalse();

        selection.Add(1ul);
        trigger.ShowOutline.Should().BeTrue("selecting a trigger box outlines it");
    }

    [Fact]
    public void SelectionSet_MarkerOnlyNodeOutlinesAndStaysPickable()
    {
        using var renderer = new GlRenderer();
        var graph = new SceneGraph(renderer);
        var node = graph.AddNode(1, "marker");
        var marker = TriangleMesh(0f);
        marker.IsEditorMarker = true;
        node.AddShape(marker, "marker");
        var selection = new SelectionSet(graph, new SelectionOptions());

        selection.Add(1ul);

        selection.IsSelected(1ul).Should().BeTrue();
        marker.ShowOutline.Should().BeTrue("a selected marker gizmo outlines");

        selection.Remove(1ul);
        marker.ShowOutline.Should().BeFalse();

        selection.Hovered = 1ul;
        marker.ShowOutline.Should().BeTrue("hovering a marker gizmo outlines it");

        selection.Hovered = null;
        marker.ShowOutline.Should().BeFalse();

        ViewportPicker.Pick(graph, new Ray(new Vector3(0f, 0f, 100f), -Vector3.UnitZ))
            .Should().NotBeNull("the marker itself is still picked through");
    }

    [Fact]
    public void GlMesh_EditorMarkerPassesShouldRender()
    {
        // The marker is an ordinary mesh visibility-wise; the renderer's
        // ShowEditorMarkers toggle decides whether it draws (the game never draws these
        // shapes, but an editor wants to reveal them).
        var mesh = new GlMesh { IsEditorMarker = true };
        mesh.ShouldRender.Should().BeTrue();
        mesh.IsHiddenByHost = true;
        mesh.ShouldRender.Should().BeFalse();
    }

    [Fact]
    public void Session_ToggleEditorMarkers_FlipsTheViewOptionAndTheRenderer()
    {
        var session = NewSelectionSession(out _, out _);
        var sink = Sink(session);
        session.Options.ShowEditorMarkers.Should().BeFalse();
        session.Renderer.ShowEditorMarkers.Should().BeFalse();

        sink.KeyDown(ViewportKey.M);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.M);
        session.Update(0.016f, Width, Height);

        session.Options.ShowEditorMarkers.Should().BeTrue();
        session.Renderer.ShowEditorMarkers.Should().BeTrue();

        sink.KeyDown(ViewportKey.M);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.M);
        session.Update(0.016f, Width, Height);

        session.Options.ShowEditorMarkers.Should().BeFalse();
        session.Renderer.ShowEditorMarkers.Should().BeFalse();
        session.Dispose();
    }
}
