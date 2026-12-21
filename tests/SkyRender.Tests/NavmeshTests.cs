using FluentAssertions;
using OpenTK.Mathematics;
using SkyRender.World;
using SkyRender.Viewport;
using SkyRender.Viewport.Host;
using SkyRender.Viewport.Input;
using SkyRender.Viewport.Landscape;
using SkyRender.Viewport.Navmesh;
using SkyRender.Viewport.Scene;
using SkyRender.Viewport.Selection;
using SkyRender.Viewport.Session;
using Xunit;
using NVec3 = System.Numerics.Vector3;
using TKV2 = OpenTK.Mathematics.Vector2;
using TKNVec4 = OpenTK.Mathematics.Vector4;

namespace SkyRender.Tests;

/// <summary>Core navmesh contracts: topology maintenance (edge links, overlap, split, merge,
/// connected triangles, delete, flags), CPU picking and the editor's selection/drag/snap
/// workflows — all GL-free.</summary>
public class NavmeshTests
{
    private const int Width = 800;
    private const int Height = 600;
    private static readonly RecordKey Key = new("Test.esp", 0x800);

    private static NavmeshDocument MakeDocument(params NVec3[] vertices)
    {
        var state = new NavmeshState(Key, null, vertices, []);
        return state.ToDocument();
    }

    private static NavmeshDocument QuadWithTwoTriangles()
    {
        var doc = MakeDocument(
            new NVec3(0, 0, 0), new NVec3(10, 0, 0), new NVec3(10, 10, 0), new NVec3(0, 10, 0));
        doc.MutableTriangles.Add(new NavmeshTriangleState(0, 1, 2));
        doc.MutableTriangles.Add(new NavmeshTriangleState(0, 2, 3));
        NavmeshTopology.RecomputeEdgeLinks(doc);
        NavmeshTopology.RecomputeOverlaps(doc);
        return doc;
    }

    [Fact]
    public void RecomputeEdgeLinks_LinksAdjacentTrianglesWithFlagBits()
    {
        var doc = QuadWithTwoTriangles();

        var a = doc.Triangles[0];
        var b = doc.Triangles[1];
        a.EdgeLink2.Should().Be(1, "edge 2 of A (v2-v0) is shared with B");
        b.EdgeLink0.Should().Be(0, "edge 0 of B (v0-v2) is shared with A");
        a.Flags.Should().HaveFlag(NavmeshTriangleFlags.EdgeLink_2_0);
        b.Flags.Should().HaveFlag(NavmeshTriangleFlags.EdgeLink_0_1);
        a.Flags.Should().NotHaveFlag(NavmeshTriangleFlags.EdgeLink_0_1);
        a.EdgeLink0.Should().Be(-1);
        a.EdgeLink1.Should().Be(-1);
        b.EdgeLink1.Should().Be(-1);
        b.EdgeLink2.Should().Be(-1);
    }

    [Fact]
    public void RecomputeOverlaps_MarksDuplicateTrianglesButNotAdjacentOnes()
    {
        var doc = QuadWithTwoTriangles();
        doc.Triangles.Should().OnlyContain(t => !t.Flags.HasFlag(NavmeshTriangleFlags.Overlapping));

        doc.MutableTriangles.Add(new NavmeshTriangleState(0, 1, 2));
        NavmeshTopology.RecomputeEdgeLinks(doc);
        NavmeshTopology.RecomputeOverlaps(doc);
        doc.Triangles[0].Flags.Should().HaveFlag(NavmeshTriangleFlags.Overlapping);
        doc.Triangles[^1].Flags.Should().HaveFlag(NavmeshTriangleFlags.Overlapping);
        doc.Triangles[1].Flags.Should().NotHaveFlag(NavmeshTriangleFlags.Overlapping, "the neighbour only shares an edge");
    }

    [Fact]
    public void DeleteTriangles_SetsDeletedAndClearsNeighbourLink()
    {
        var doc = QuadWithTwoTriangles();
        NavmeshTopology.DeleteTriangles(doc, [1]).Should().Be(1);

        doc.Triangles[1].Flags.Should().HaveFlag(NavmeshTriangleFlags.Deleted);
        doc.Triangles[1].EdgeLink0.Should().Be(-1);
        doc.Triangles[0].EdgeLink2.Should().Be(-1, "the deleted neighbour no longer links");
        doc.Triangles[0].Flags.Should().NotHaveFlag(NavmeshTriangleFlags.EdgeLink_2_0);
        doc.Triangles.Count.Should().Be(2, "the deleted triangle stays for stable indices");
        NavmeshTopology.DeleteTriangles(doc, [1]).Should().Be(0, "deleting twice is a no-op");
    }

    [Fact]
    public void SplitEdge_SharedEdgeSplitsBothTrianglesIntoFourInheritingFlags()
    {
        var doc = QuadWithTwoTriangles();
        var preferred = NavmeshTriangleFlags.Preferred | NavmeshTriangleFlags.NoLargeCreatures;
        var door = NavmeshTriangleFlags.Door | NavmeshTriangleFlags.Water;
        doc.MutableTriangles[0] = doc.Triangles[0] with { Flags = preferred, CoverFlags = 7, IsCover = true };
        doc.MutableTriangles[1] = doc.Triangles[1] with { Flags = door };

        int? newVertex = NavmeshTopology.SplitEdge(doc, 0, 2);
        newVertex.Should().Be(4);
        doc.Vertices.Count.Should().Be(5);
        doc.Vertices[4].Should().Be(new NVec3(5, 5, 0), "the midpoint of the shared diagonal");
        doc.Triangles.Count.Should().Be(4);

        doc.Triangles[0].Flags.Should().HaveFlag(NavmeshTriangleFlags.Preferred);
        doc.Triangles[0].Flags.Should().HaveFlag(NavmeshTriangleFlags.NoLargeCreatures);
        doc.Triangles[0].CoverFlags.Should().Be(7);
        doc.Triangles[0].IsCover.Should().BeTrue();
        doc.Triangles[2].Flags.Should().HaveFlag(NavmeshTriangleFlags.Preferred);
        doc.Triangles[2].CoverFlags.Should().Be(7);
        doc.Triangles[1].Flags.Should().HaveFlag(NavmeshTriangleFlags.Door);
        doc.Triangles[1].Flags.Should().HaveFlag(NavmeshTriangleFlags.Water);
        doc.Triangles[3].Flags.Should().HaveFlag(NavmeshTriangleFlags.Door);
        doc.Triangles.Should().OnlyContain(t => t.IsLive);
        // Every live triangle must be linked on shared edges and no edge is unlinked on both sides.
        doc.Triangles.Count(t => t.EdgeLink0 >= 0 || t.EdgeLink1 >= 0 || t.EdgeLink2 >= 0).Should().Be(4);
    }

    [Fact]
    public void SplitEdge_BoundaryEdgeSplitsOneTriangle()
    {
        var doc = QuadWithTwoTriangles();
        int? newVertex = NavmeshTopology.SplitEdge(doc, 0, 0);   // boundary edge v0-v1
        newVertex.Should().Be(4);
        doc.Vertices[4].Should().Be(new NVec3(5, 0, 0));
        doc.Triangles.Count.Should().Be(3);
        doc.Triangles[0].IsLive.Should().BeTrue();
        doc.Triangles[2].IsLive.Should().BeTrue();
    }

    [Fact]
    public void MergeVertices_UsesFirstSelectedAsAnchorAndCompactsVertices()
    {
        var doc = MakeDocument(
            new NVec3(0, 0, 0), new NVec3(10, 0, 0), new NVec3(10, 10, 0), new NVec3(0, 10, 0),
            new NVec3(20, 0, 0));
        doc.MutableTriangles.Add(new NavmeshTriangleState(0, 1, 2));
        doc.MutableTriangles.Add(new NavmeshTriangleState(0, 2, 3));
        doc.MutableTriangles.Add(new NavmeshTriangleState(0, 1, 4));

        int? anchor = NavmeshTopology.MergeVertices(doc, [2, 0]);
        anchor.Should().Be(1, "old vertex 2 compacts to index 1 after old vertex 0 is removed");

        doc.Vertices.Count.Should().Be(4, "the later selected vertex was removed");
        doc.Vertices[anchor!.Value].Should().Be(new NVec3(10, 10, 0), "the first-selected anchor keeps its position");
        doc.Triangles[0].Flags.Should().HaveFlag(NavmeshTriangleFlags.Deleted, "shared-edge triangles collapse");
        doc.Triangles[1].Flags.Should().HaveFlag(NavmeshTriangleFlags.Deleted);
        doc.Triangles[2].Flags.Should().NotHaveFlag(NavmeshTriangleFlags.Deleted, "a triangle using only one merged vertex survives");
        doc.Triangles[2].Vertex0.Should().Be(1, "old vertex 0 moved onto the anchor");
        doc.Triangles[2].Vertex1.Should().Be(0, "old vertex 1 compacted to 0");
        doc.Triangles[2].Vertex2.Should().Be(3, "old vertex 4 compacted to 3");
        doc.MutableTriangles.All(t => t.Vertex0 < doc.Vertices.Count && t.Vertex1 < doc.Vertices.Count && t.Vertex2 < doc.Vertices.Count)
            .Should().BeTrue();
    }

    [Fact]
    public void ConnectedTriangles_FloodFillsSharedEdgesAndIgnoresDeletedTriangles()
    {
        var doc = MakeDocument(
            new NVec3(0, 0, 0), new NVec3(10, 0, 0), new NVec3(10, 10, 0), new NVec3(0, 10, 0),
            new NVec3(30, 0, 0), new NVec3(40, 0, 0), new NVec3(35, 10, 0));
        doc.MutableTriangles.Add(new NavmeshTriangleState(0, 1, 2));
        doc.MutableTriangles.Add(new NavmeshTriangleState(0, 2, 3));
        doc.MutableTriangles.Add(new NavmeshTriangleState(4, 5, 6));

        NavmeshTopology.ConnectedTriangles(doc, [0]).Should().BeEquivalentTo([0, 1]);
        NavmeshTopology.ConnectedTriangles(doc, [2]).Should().BeEquivalentTo([2]);

        NavmeshTopology.DeleteTriangles(doc, [1]);
        NavmeshTopology.ConnectedTriangles(doc, [0]).Should().BeEquivalentTo([0]);
    }

    [Fact]
    public void CreateTriangle_AutoOrientsUpwardAndLinksNeighbours()
    {
        var doc = QuadWithTwoTriangles();
        NavmeshTopology.AddFreeVertex(doc, new NVec3(10, 20, 0));
        // v1=(10,0), v3=(0,10), v4=(10,20): clockwise when viewed from +Z.
        int? created = NavmeshTopology.CreateTriangle(doc, 1, 3, 4);
        created.Should().Be(2);
        var tri = doc.Triangles[2];
        tri.IsLive.Should().BeTrue();
        var p0 = doc.Vertices[tri.Vertex0];
        var p1 = doc.Vertices[tri.Vertex1];
        var p2 = doc.Vertices[tri.Vertex2];
        NavmeshTopology.TriangleNormal(p0, p1, p2).Z.Should().BePositive("new triangles wind upward");
        tri.Flags.Should().NotHaveFlag(NavmeshTriangleFlags.Deleted);

        NavmeshTopology.CreateTriangle(doc, 0, 0, 1).Should().BeNull("duplicate indices are rejected");
        NavmeshTopology.CreateTriangle(doc, 0, 1, 99).Should().BeNull("an out-of-range vertex is rejected");
    }

    [Fact]
    public void Picker_RespectsEnabledElementKinds()
    {
        var registry = new NavmeshRegistry();
        var doc = registry.Register(MakeFloorDocument(new NVec3(-100, -100, 0), new NVec3(100, -100, 0), new NVec3(0, 100, 0)));
        var camera = FloorCamera();
        var vertexScreen = ScreenOf(camera, doc.Vertices[0]);
        var centroid = ScreenOf(camera, (doc.Vertices[0] + doc.Vertices[1] + doc.Vertices[2]) / 3f);

        var edge = NavmeshPicker.Pick(registry, camera, vertexScreen.X, vertexScreen.Y, Width, Height,
            includeVertices: false);
        edge.Should().NotBeNull();
        edge!.Value.Kind.Should().Be(NavmeshElementKind.Edge, "with vertices disabled the vertex handle's edge wins");

        var triangle = NavmeshPicker.Pick(registry, camera, centroid.X, centroid.Y, Width, Height,
            includeVertices: false, includeEdges: false, includeTriangles: true);
        triangle.Should().NotBeNull();
        triangle!.Value.Kind.Should().Be(NavmeshElementKind.Triangle);

        var interior = NavmeshPicker.Pick(registry, camera, centroid.X, centroid.Y, Width, Height,
            includeTriangles: false);
        interior.Should().BeNull("with triangles disabled the interior picks nothing");
    }

    [Fact]
    public void ToggleFlag_SetsAllThenClearsAllAndPreservesOtherFlags()
    {
        var doc = QuadWithTwoTriangles();
        doc.MutableTriangles[0] = doc.Triangles[0] with { Flags = NavmeshTriangleFlags.Door };
        NavmeshTopology.ToggleFlag(doc, [0, 1], NavmeshTriangleFlags.Preferred).Should().Be(2);
        doc.Triangles.Should().OnlyContain(t => t.Flags.HasFlag(NavmeshTriangleFlags.Preferred));
        doc.Triangles[0].Flags.Should().HaveFlag(NavmeshTriangleFlags.Door);

        NavmeshTopology.ToggleFlag(doc, [0, 1], NavmeshTriangleFlags.Preferred).Should().Be(2);
        doc.Triangles.Should().OnlyContain(t => !t.Flags.HasFlag(NavmeshTriangleFlags.Preferred));
        doc.Triangles[0].Flags.Should().HaveFlag(NavmeshTriangleFlags.Door);
    }

    [Fact]
    public void AddAndRemoveFreeVertex_RefusesUsedVertexAndRemapsIndices()
    {
        var doc = MakeDocument(new NVec3(99, 99, 99), new NVec3(0, 0, 0), new NVec3(10, 0, 0), new NVec3(0, 10, 0));
        doc.MutableTriangles.Add(new NavmeshTriangleState(1, 2, 3));
        int added = NavmeshTopology.AddFreeVertex(doc, new NVec3(20, 20, 0));
        added.Should().Be(4);
        NavmeshTopology.RemoveFreeVertex(doc, 1).Should().BeFalse("vertex 1 is used by a triangle");
        NavmeshTopology.RemoveFreeVertex(doc, 4).Should().BeTrue();
        doc.Vertices.Count.Should().Be(4);

        NavmeshTopology.RemoveFreeVertex(doc, 0).Should().BeTrue("vertex 0 is unreferenced");
        doc.Triangles[0].Vertex0.Should().Be(0);
        doc.Triangles[0].Vertex1.Should().Be(1);
        doc.Triangles[0].Vertex2.Should().Be(2);
    }

    [Fact]
    public void Picker_PicksTriangleFromItsInterior()
    {
        var registry = new NavmeshRegistry();
        var doc = registry.Register(MakeFloorDocument(new NVec3(-100, -100, 0), new NVec3(100, -100, 0), new NVec3(0, 100, 0)));
        var camera = FloorCamera();

        var pick = NavmeshPicker.Pick(registry, camera, Width / 2f, Height / 2f, Width, Height);
        pick.Should().NotBeNull();
        pick!.Value.Kind.Should().Be(NavmeshElementKind.Triangle);
        pick.Value.Navmesh.Should().Be(Key);
        pick.Value.Triangle.Should().Be(0);
    }

    [Fact]
    public void Picker_PrefersVertexThenEdgeOverTriangle()
    {
        var registry = new NavmeshRegistry();
        var doc = registry.Register(MakeFloorDocument(new NVec3(-100, -100, 0), new NVec3(100, -100, 0), new NVec3(0, 100, 0)));
        var camera = FloorCamera();
        var screenCenter = new TKV2(Width / 2f, Height / 2f);

        var vertexScreen = ScreenOf(camera, doc.Vertices[0]);
        var atVertex = NavmeshPicker.Pick(registry, camera, vertexScreen.X, vertexScreen.Y, Width, Height);
        atVertex.Should().NotBeNull();
        atVertex!.Value.Kind.Should().Be(NavmeshElementKind.Vertex);
        atVertex.Value.Vertex.Should().Be(0);

        var edgeMid = ScreenOf(camera, (doc.Vertices[0] + doc.Vertices[1]) * 0.5f);
        var atEdge = NavmeshPicker.Pick(registry, camera, edgeMid.X, edgeMid.Y, Width, Height);
        atEdge.Should().NotBeNull();
        atEdge!.Value.Kind.Should().Be(NavmeshElementKind.Edge);
        atEdge.Value.Triangle.Should().Be(0);
        atEdge.Value.Edge.Should().Be(0);

        // Deep inside the triangle (centroid), no handle is near: the triangle wins.
        var centroid = ScreenOf(camera, (doc.Vertices[0] + doc.Vertices[1] + doc.Vertices[2]) / 3f);
        var interior = NavmeshPicker.Pick(registry, camera, centroid.X, centroid.Y, Width, Height);
        interior.Should().NotBeNull();
        interior!.Value.Kind.Should().Be(NavmeshElementKind.Triangle);
        _ = screenCenter;
    }

    [Fact]
    public void Picker_SkipsDeletedTrianglesAndReturnsNullWhenEmpty()
    {
        var registry = new NavmeshRegistry();
        registry.Register(MakeFloorDocument(new NVec3(-100, -100, 0), new NVec3(100, -100, 0), new NVec3(0, 100, 0)));
        var camera = FloorCamera();
        var doc = registry.Documents.Single();
        NavmeshTopology.DeleteTriangles(doc, [0]);

        NavmeshPicker.Pick(registry, camera, Width / 2f, Height / 2f, Width, Height).Should().BeNull();
    }

    // ---- session / editor / host API ----

    private static ViewportSession NewNavSession()
    {
        var session = ViewportSession.Wrap(new GlRenderer())
            .WithSceneGraph()
            .WithSelection()
            .WithDebugDraw()
            .Build();
        session.Camera.Target = OpenTK.Mathematics.Vector3.Zero;
        session.Camera.Azimuth = 0f;
        session.Camera.Elevation = 80f;
        session.Camera.Distance = 400f;
        return session;
    }

    private static void PressKey(ViewportSession session, ViewportKey key, params ViewportKey[] modifiers)
    {
        var sink = (IViewportInputSink)session;
        foreach (var mod in modifiers) sink.KeyDown(mod);
        sink.KeyDown(key);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(key);
        foreach (var mod in modifiers) sink.KeyUp(mod);
        session.Update(0.016f, Width, Height);
    }

    private static void ClickAt(ViewportSession session, float x, float y, bool control = false, bool shift = false)
    {
        var sink = (IViewportInputSink)session;
        sink.PointerMove(x, y);
        session.Update(0.016f, Width, Height);
        if (control) sink.KeyDown(ViewportKey.LeftControl);
        if (shift) sink.KeyDown(ViewportKey.LeftShift);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        if (shift) sink.KeyUp(ViewportKey.LeftShift);
        if (control) sink.KeyUp(ViewportKey.LeftControl);
        session.Update(0.016f, Width, Height);
    }

    [Fact]
    public void Session_ToggleNavmesh_ShowsAndEditsTogetherAndStandsSceneToolsDown()
    {
        var session = NewNavSession();
        var state = MakeFloorDocument(
            new NVec3(-80, -80, 0), new NVec3(80, -80, 0), new NVec3(0, 80, 0));
        session.Navmesh.Register(state);
        // A scene node covering the same point: while the navmesh is shown (and therefore
        // editable) the navmesh triangle, not the scene node, is picked.
        var scene = session.Scene!;
        var node = scene.AddNode(1, "floor");
        node.AddShape(ViewportSelectionTests.TriangleMesh(), null);
        session.LandscapeTool.Kind = LandscapeToolKind.Paint;

        session.Options.ShowNavmesh.Should().BeFalse();
        PressKey(session, ViewportKey.N, ViewportKey.LeftShift);
        session.Options.ShowNavmesh.Should().BeTrue("Shift+N shows the navmesh overlay");
        session.NavmeshEditor.EditMode.Should().BeTrue("showing the navmesh is the edit mode");
        session.LandscapeTool.Kind.Should().Be(LandscapeToolKind.None, "the landscape tool is mutually exclusive");

        var centre = ScreenOf(session.Camera, (state.Vertices[0] + state.Vertices[1] + state.Vertices[2]) / 3f);
        ClickAt(session, centre.X, centre.Y);
        session.NavmeshEditor.SelectedTriangles.Should().Contain(0, "the navmesh pick owns the click while editing");
        session.Selection!.Nodes.Should().BeEmpty("scene selection stands down while editing");

        // Ctrl+E is the same one-mode toggle: hiding also exits editing.
        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);
        session.Options.ShowNavmesh.Should().BeFalse();
        session.NavmeshEditor.EditMode.Should().BeFalse();

        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);
        session.Options.ShowNavmesh.Should().BeTrue("Ctrl+E shows the navmesh");
        session.NavmeshEditor.EditMode.Should().BeTrue();

        // A host setting the view option directly keeps the same invariant.
        session.ApplyView(options => options with { ShowNavmesh = false });
        session.Update(0.016f, Width, Height);
        session.NavmeshEditor.EditMode.Should().BeFalse("hiding the navmesh exits editing");
        session.ApplyView(options => options with { ShowNavmesh = true });
        session.Update(0.016f, Width, Height);
        session.NavmeshEditor.EditMode.Should().BeTrue("showing the navmesh enters editing");
        session.Dispose();
    }

    [Fact]
    public void Session_VertexDrag_SnapsWithGridAndCommitsOneUndoableEvent()
    {
        var session = NewNavSession();
        var state = MakeFloorDocument(
            new NVec3(-80, -80, 0), new NVec3(80, -80, 0), new NVec3(0, 80, 0));
        session.Navmesh.Register(state);
        session.Gizmo.GridSnapEnabled = true;
        session.Gizmo.GridSnapStep = 10f;
        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);
        session.NavmeshEditor.EditMode.Should().BeTrue();

        var changed = new List<NavmeshChangedEvent>();
        session.NavmeshEditor.Changed += e => changed.Add(e);
        var sink = (IViewportInputSink)session;
        var start = ScreenOf(session.Camera, state.Vertices[0]);
        sink.PointerMove(start.X, start.Y);
        session.Update(0.016f, Width, Height);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        session.NavmeshEditor.Hovered.Should().NotBeNull();
        session.NavmeshEditor.Hovered!.Value.Kind.Should().Be(NavmeshElementKind.Vertex);

        sink.PointerMove(start.X + 120f, start.Y - 40f);
        session.Update(0.016f, Width, Height);
        changed.Should().BeEmpty("a drag commits on release, not while moving");
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        changed.Should().ContainSingle();
        changed[0].Source.Should().Be(ChangeSource.ViewportEdit);
        var moved = changed[0].State.Vertices[0];
        moved.Should().NotBe(state.Vertices[0], "the pointer drag moved the vertex");
        (moved.X / 10f).Should().BeApproximately(MathF.Round(moved.X / 10f), 1e-4f, "snapped on X");
        (moved.Y / 10f).Should().BeApproximately(MathF.Round(moved.Y / 10f), 1e-4f, "snapped on Y");
        (moved.Z / 10f).Should().BeApproximately(MathF.Round(moved.Z / 10f), 1e-4f, "snapped on Z");
        session.CanUndo.Should().Be(1);
        session.Scene!.Nodes.Should().BeEmpty("the drag edited the navmesh, not the scene");

        session.Undo();
        session.Navmesh.Find(Key)!.Vertices[0].Should().Be(state.Vertices[0], "undo restores the vertex");
        session.Redo();
        session.Navmesh.Find(Key)!.Vertices[0].Should().Be(moved, "redo reapplies the move");
        session.Dispose();
    }

    [Fact]
    public void Session_DeleteKey_InEditModeDeletesTriangleNotSceneNode()
    {
        var session = NewNavSession();
        var state = MakeFloorDocument(
            new NVec3(-80, -80, 0), new NVec3(80, -80, 0), new NVec3(0, 80, 0));
        session.Navmesh.Register(state);
        var scene = session.Scene!;
        scene.AddNode(1, "floor").AddShape(ViewportSelectionTests.TriangleMesh(), null);
        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);

        var centroid = ScreenOf(session.Camera, (state.Vertices[0] + state.Vertices[1] + state.Vertices[2]) / 3f);
        ClickAt(session, centroid.X, centroid.Y);
        session.NavmeshEditor.SelectedTriangles.Should().Contain(0);

        PressKey(session, ViewportKey.Delete);
        session.Navmesh.Find(Key)!.Triangles[0].IsLive.Should().BeFalse("Delete deletes the selected navmesh triangle");
        scene.Nodes.Should().ContainSingle("scene nodes are untouched in navmesh edit mode");
        session.NavmeshEditor.SelectedTriangles.Should().BeEmpty();

        session.Undo();
        session.Navmesh.Find(Key)!.Triangles[0].IsLive.Should().BeTrue("undo restores the triangle");
        session.Dispose();
    }

    [Fact]
    public void Session_EditMode_FlagToggleAndOperationsRouteThroughUndoAndEvents()
    {
        var session = NewNavSession();
        var state = MakeFloorDocument(
            new NVec3(-80, -80, 0), new NVec3(80, -80, 0), new NVec3(0, 80, 0));
        session.Navmesh.Register(state);
        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);
        var centroid = ScreenOf(session.Camera, (state.Vertices[0] + state.Vertices[1] + state.Vertices[2]) / 3f);
        ClickAt(session, centroid.X, centroid.Y);
        session.NavmeshEditor.SelectedTriangles.Should().Contain(0);

        PressKey(session, ViewportKey.P);
        var preferred = session.Navmesh.Find(Key)!.Triangles[0];
        preferred.Flags.Should().HaveFlag(NavmeshTriangleFlags.Preferred);
        PressKey(session, ViewportKey.P);
        session.Navmesh.Find(Key)!.Triangles[0].Flags.Should().NotHaveFlag(NavmeshTriangleFlags.Preferred);
        PressKey(session, ViewportKey.U);
        session.Navmesh.Find(Key)!.Triangles[0].Flags.Should().HaveFlag(NavmeshTriangleFlags.Water);
        session.Dispose();
    }

    [Fact]
    public void Host_UpdateNavmesh_EchoesExternalUpdateAndClampsSelection()
    {
        var session = NewNavSession();
        var cell = new RecordKey("Cell.esp", 0x100);
        var state = MakeFloorDocument(
            new NVec3(-80, -80, 0), new NVec3(80, -80, 0), new NVec3(0, 80, 0));
        session.Navmesh.Register(state with { Cell = cell });
        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);
        var centroid = ScreenOf(session.Camera, (state.Vertices[0] + state.Vertices[1] + state.Vertices[2]) / 3f);
        ClickAt(session, centroid.X, centroid.Y);
        session.NavmeshEditor.SelectedTriangles.Should().Contain(0);

        var events = new List<NavmeshChangedEvent>();
        session.Host.NavmeshChanged += e => events.Add(e);
        var cleared = state with { Cell = cell, Vertices = [], Triangles = [] };
        session.Host.UpdateNavmesh(cleared);
        session.Update(0.016f, Width, Height);

        events.Should().ContainSingle();
        events[0].Source.Should().Be(ChangeSource.ExternalUpdate);
        events[0].State.Triangles.Should().BeEmpty();
        session.Host.GetNavmesh(Key)!.Triangles.Should().BeEmpty("the external update replaced the live document");
        session.Host.GetNavmeshes(cell).Should().ContainSingle("cell query finds the navmesh");
        session.NavmeshEditor.SelectedTriangles.Should().BeEmpty("selection is clamped after an external update");
        session.CanUndo.Should().Be(0, "an external update is not undoable");
        session.Dispose();
    }

    [Fact]
    public void Session_Keybinds_IncludeNavmeshActions()
    {
        var session = NewNavSession();
        var rows = session.Keybinds();
        rows.Should().Contain(r => r.Action == "Toggle navmesh" &&
            r.Keys.Contains("Shift+N") && r.Keys.Contains("Ctrl+E"));
        ViewportKeyNames.ActionKeys(session.Input, ViewportAction.ToggleNavmesh)
            .Should().Be("Shift+N, Ctrl+E", "inline tutorial text lists every bound hotkey");
        rows.Should().Contain(r => r.Action == "Cycle navmesh draw mode" && r.Keys.Contains("Ctrl+W"));
        rows.Should().NotContain(r => r.Action == "Navmesh edit mode");
        rows.Should().Contain(r => r.Action == "Landscape: vertex paint brush" && r.Keys.Contains("Shift+V"));
        rows.Should().Contain(r => r.Action == "Landscape: texture paint brush" && r.Keys.Contains("Shift+L"));
        rows.Should().Contain(r => r.Action == "Landscape: cycle heightmap brushes" && r.Keys.Contains("Shift+H"));
        rows.Should().Contain(r => r.Action == "Navmesh: split edge" && r.Keys.Contains("X"));
        rows.Should().Contain(r => r.Action == "Navmesh: merge vertices" && r.Keys.Contains("Q"));
        rows.Should().Contain(r => r.Action == "Navmesh: cycle vertices" && r.Keys.Contains("Tab"));
        rows.Should().Contain(r => r.Action == "Navmesh: toggle water" && r.Keys.Contains("U"));
        rows.Should().NotContain(r => r.Action.Contains("extrude", StringComparison.OrdinalIgnoreCase));
        rows.Should().NotContain(r => r.Action.Contains("duplicate triangle", StringComparison.OrdinalIgnoreCase));
        session.Dispose();
    }

    [Fact]
    public void Picker_PickArea_SelectsOnlyFullyCoveredElements()
    {
        var registry = new NavmeshRegistry();
        var doc = registry.Register(MakeFloorDocument(
            new NVec3(-100, -100, 0), new NVec3(100, -100, 0), new NVec3(0, 100, 0)));
        var camera = FloorCamera();
        var v0 = ScreenOf(camera, doc.Vertices[0]);
        var v1 = ScreenOf(camera, doc.Vertices[1]);
        var v2 = ScreenOf(camera, doc.Vertices[2]);

        var aroundV0 = NavmeshPicker.PickArea(registry, camera,
            v0.X - 12, v0.Y - 12, v0.X + 12, v0.Y + 12, Width, Height);
        aroundV0.Should().NotBeNull();
        aroundV0!.Vertices.Should().BeEquivalentTo([0]);
        aroundV0.Edges.Should().BeEmpty("edges are not fully inside the rectangle");
        aroundV0.Triangles.Should().BeEmpty("only one corner of the triangle is covered");

        var aroundEdge01 = NavmeshPicker.PickArea(registry, camera,
            MathF.Min(v0.X, v1.X) - 12, MathF.Min(v0.Y, v1.Y) - 12,
            MathF.Max(v0.X, v1.X) + 12, MathF.Max(v0.Y, v1.Y) + 12, Width, Height);
        aroundEdge01.Should().NotBeNull();
        aroundEdge01!.Vertices.Should().BeEquivalentTo([0, 1]);
        aroundEdge01.Edges.Should().ContainSingle("both endpoints of edge 0-1 are covered");
        aroundEdge01.Triangles.Should().BeEmpty("the third vertex is outside");

        float minX = MathF.Min(v0.X, MathF.Min(v1.X, v2.X));
        float maxX = MathF.Max(v0.X, MathF.Max(v1.X, v2.X));
        float minY = MathF.Min(v0.Y, MathF.Min(v1.Y, v2.Y));
        float maxY = MathF.Max(v0.Y, MathF.Max(v1.Y, v2.Y));
        var full = NavmeshPicker.PickArea(registry, camera, minX - 5, minY - 5, maxX + 5, maxY + 5,
            Width, Height);
        full.Should().NotBeNull();
        full!.Vertices.Should().BeEquivalentTo([0, 1, 2]);
        full.Edges.Should().HaveCount(3);
        full.Triangles.Should().BeEquivalentTo([0]);
    }

    [Fact]
    public void Picker_PickArea_IntersectsEnabledElementsAndDeduplicatesEdges()
    {
        var registry = new NavmeshRegistry();
        var doc = registry.Register(LargeQuadState());
        var camera = FloorCamera();
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        foreach (var v in doc.Vertices)
        {
            var s = ScreenOf(camera, v);
            minX = MathF.Min(minX, s.X); maxX = MathF.Max(maxX, s.X);
            minY = MathF.Min(minY, s.Y); maxY = MathF.Max(maxY, s.Y);
        }

        var area = NavmeshPicker.PickArea(registry, camera, minX - 20, minY - 20, maxX + 20, maxY + 20, Width, Height);
        area.Should().NotBeNull();
        area!.Navmesh.Should().Be(Key);
        area.Vertices.Should().BeEquivalentTo([0, 1, 2, 3]);
        area.Triangles.Should().BeEquivalentTo([0, 1]);
        area.Edges.Should().HaveCount(5, "the shared diagonal is only one edge");
        area.Edges.Should().OnlyContain(e => e.Kind == NavmeshElementKind.Edge);

        var edgesOnly = NavmeshPicker.PickArea(registry, camera, minX - 20, minY - 20, maxX + 20, maxY + 20,
            Width, Height, includeVertices: false, includeEdges: true, includeTriangles: false);
        edgesOnly.Should().NotBeNull();
        edgesOnly!.Vertices.Should().BeEmpty();
        edgesOnly.Triangles.Should().BeEmpty();
        edgesOnly.Edges.Should().HaveCount(5);
    }

    [Fact]
    public void Session_SelectionMix_CtrlClickTogglesAndShiftReplaces()
    {
        var session = NewNavSession();
        var state = LargeQuadState();
        session.Navmesh.Register(state);
        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);

        var tri0 = ScreenOf(session.Camera, (state.Vertices[0] + state.Vertices[1] + state.Vertices[2]) / 3f);
        var tri1 = ScreenOf(session.Camera, (state.Vertices[0] + state.Vertices[2] + state.Vertices[3]) / 3f);
        var v0 = ScreenOf(session.Camera, state.Vertices[0]);
        var v1 = ScreenOf(session.Camera, state.Vertices[1]);
        var v2 = ScreenOf(session.Camera, state.Vertices[2]);

        ClickAt(session, tri0.X, tri0.Y);
        session.NavmeshEditor.SelectedTriangles.Should().BeEquivalentTo([0]);
        ClickAt(session, tri1.X, tri1.Y, control: true);
        session.NavmeshEditor.SelectedTriangles.Should().BeEquivalentTo([0, 1]);
        ClickAt(session, tri1.X, tri1.Y, control: true);
        session.NavmeshEditor.SelectedTriangles.Should().BeEquivalentTo([0]);

        ClickAt(session, tri1.X, tri1.Y, shift: true);
        session.NavmeshEditor.SelectedTriangles.Should().BeEquivalentTo([1], "Shift is not additive");

        ClickAt(session, v0.X, v0.Y);
        session.NavmeshEditor.SelectedVertices.Should().Equal(0);
        session.NavmeshEditor.SelectedTriangles.Should().BeEmpty();
        ClickAt(session, v1.X, v1.Y, control: true);
        session.NavmeshEditor.SelectedVertices.Should().Equal(0, 1);
        ClickAt(session, v0.X, v0.Y, control: true);
        session.NavmeshEditor.SelectedVertices.Should().Equal(1);
        ClickAt(session, tri0.X, tri0.Y, control: true);
        session.NavmeshEditor.SelectedTriangles.Should().Contain(0);
        session.NavmeshEditor.SelectedVertices.Should().Equal([1]); // mixed selection keeps both kinds

        ClickAt(session, v2.X, v2.Y);
        session.NavmeshEditor.SelectedVertices.Should().Equal(2);
        session.NavmeshEditor.SelectedTriangles.Should().BeEmpty();
        session.Dispose();
    }

    [Fact]
    public void Session_CtrlDragRectangle_ReplacesSelectionWithAllEnabledIntersectingElements()
    {
        var session = NewNavSession();
        var state = LargeQuadState();
        session.Navmesh.Register(state);
        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);
        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        foreach (var v in state.Vertices)
        {
            var s = ScreenOf(session.Camera, v);
            minX = MathF.Min(minX, s.X); maxX = MathF.Max(maxX, s.X);
            minY = MathF.Min(minY, s.Y); maxY = MathF.Max(maxY, s.Y);
        }

        void DragRect()
        {
            var sink = (IViewportInputSink)session;
            sink.PointerMove(minX - 20, minY - 20);
            session.Update(0.016f, Width, Height);
            sink.KeyDown(ViewportKey.LeftControl);
            sink.ButtonDown(ViewportMouseButton.Left);
            session.Update(0.016f, Width, Height);
            sink.PointerMove(maxX + 20, maxY + 20);
            session.Update(0.016f, Width, Height);
            sink.ButtonUp(ViewportMouseButton.Left);
            session.Update(0.016f, Width, Height);
            sink.KeyUp(ViewportKey.LeftControl);
            session.Update(0.016f, Width, Height);
        }

        DragRect();
        session.NavmeshEditor.SelectedVertices.Should().BeEquivalentTo([0, 1, 2, 3]);
        session.NavmeshEditor.SelectedTriangles.Should().BeEquivalentTo([0, 1]);
        session.NavmeshEditor.SelectedEdges.Should().HaveCount(5);

        session.NavmeshEditor.SelectTriangles = false;
        DragRect();
        session.NavmeshEditor.SelectedVertices.Should().BeEquivalentTo([0, 1, 2, 3], "rectangle replaces the selection");
        session.NavmeshEditor.SelectedTriangles.Should().BeEmpty("disabled triangles are excluded");
        session.NavmeshEditor.SelectedEdges.Should().HaveCount(5);
        session.Dispose();
    }

    [Fact]
    public void Session_CtrlDrag_ExposesAreaRectangleForOverlay()
    {
        var session = NewNavSession();
        session.Navmesh.Register(LargeQuadState());
        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);
        var sink = (IViewportInputSink)session;
        sink.PointerMove(200, 220);
        session.Update(0.016f, Width, Height);
        sink.KeyDown(ViewportKey.LeftControl);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(520, 470);
        session.Update(0.016f, Width, Height);

        var rect = session.NavmeshEditor.AreaSelectionRectangle;
        rect.Should().NotBeNull();
        rect!.Value.FromX.Should().Be(200);
        rect.Value.FromY.Should().Be(220);
        rect.Value.ToX.Should().Be(520);
        rect.Value.ToY.Should().Be(470);

        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.LeftControl);
        session.Update(0.016f, Width, Height);
        session.NavmeshEditor.AreaSelectionRectangle.Should().BeNull();
        session.Dispose();
    }

    [Fact]
    public void Session_TabCyclesTwoSelectedVerticesAroundSameTriangle()
    {
        var session = NewNavSession();
        var state = MakeFloorDocument(
            new NVec3(-80, -80, 0), new NVec3(80, -80, 0), new NVec3(0, 80, 0));
        session.Navmesh.Register(state);
        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);
        var v0 = ScreenOf(session.Camera, state.Vertices[0]);
        var v1 = ScreenOf(session.Camera, state.Vertices[1]);
        ClickAt(session, v0.X, v0.Y);
        ClickAt(session, v1.X, v1.Y, control: true);
        session.NavmeshEditor.SelectedVertices.Should().Equal(0, 1);

        PressKey(session, ViewportKey.Tab);
        session.NavmeshEditor.SelectedVertices.Should().Equal(1, 2);
        PressKey(session, ViewportKey.Tab);
        session.NavmeshEditor.SelectedVertices.Should().Equal(2, 0);
        PressKey(session, ViewportKey.Tab);
        session.NavmeshEditor.SelectedVertices.Should().Equal(0, 1);
        session.Dispose();
    }

    [Fact]
    public void Session_AxisConstrainedDrag_MovesOnlyAlongHeldAxis()
    {
        var session = NewNavSession();
        var state = MakeFloorDocument(
            new NVec3(-80, -80, 0), new NVec3(80, -80, 0), new NVec3(0, 80, 0));
        session.Navmesh.Register(state);
        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);
        var changed = new List<NavmeshChangedEvent>();
        session.NavmeshEditor.Changed += e => changed.Add(e);

        void DragHeld(ViewportKey axis)
        {
            var sink = (IViewportInputSink)session;
            var start = ScreenOf(session.Camera, session.Navmesh.Find(Key)!.Vertices[0]);
            sink.PointerMove(start.X, start.Y);
            session.Update(0.016f, Width, Height);
            sink.ButtonDown(ViewportMouseButton.Left);
            session.Update(0.016f, Width, Height);
            sink.KeyDown(axis);
            sink.PointerMove(start.X + 100f, start.Y - 100f);
            session.Update(0.016f, Width, Height);
            sink.ButtonUp(ViewportMouseButton.Left);
            session.Update(0.016f, Width, Height);
            sink.KeyUp(axis);
            session.Update(0.016f, Width, Height);
        }

        DragHeld(ViewportKey.Z);
        changed.Should().ContainSingle();
        var zMoved = session.Navmesh.Find(Key)!.Vertices[0];
        zMoved.X.Should().Be(state.Vertices[0].X, "Z constraint keeps X locked");
        zMoved.Y.Should().Be(state.Vertices[0].Y, "Z constraint keeps Y locked");
        zMoved.Z.Should().NotBe(state.Vertices[0].Z, "Z constraint moves along world up");

        session.Undo();
        changed.Clear();
        DragHeld(ViewportKey.X);
        changed.Should().ContainSingle();
        var xMoved = session.Navmesh.Find(Key)!.Vertices[0];
        xMoved.Y.Should().Be(state.Vertices[0].Y, "X constraint keeps Y locked");
        xMoved.Z.Should().Be(state.Vertices[0].Z, "X constraint keeps Z locked");
        xMoved.X.Should().NotBe(state.Vertices[0].X, "X constraint moves along world X");
        session.Dispose();
    }

    [Fact]
    public void Session_F_SnapsSelectedVerticesToGround()
    {
        var session = NewNavSession();
        var floor = new GlMesh
        {
            CpuPositions =
            [
                MeshPosition(new NVec3(-500, -500, 0)),
                MeshPosition(new NVec3(500, -500, 0)),
                MeshPosition(new NVec3(0, 500, 0)),
            ],
        };
        session.Scene!.AddNode(1, "floor").AddShape(floor, null);
        var state = MakeFloorDocument(
            new NVec3(-80, -80, 20), new NVec3(80, -80, 20), new NVec3(0, 80, 20));
        session.Navmesh.Register(state);
        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);
        var v0 = ScreenOf(session.Camera, state.Vertices[0]);
        ClickAt(session, v0.X, v0.Y);
        session.NavmeshEditor.SelectedVertices.Should().Equal(0);

        PressKey(session, ViewportKey.F);
        var snapped = session.Navmesh.Find(Key)!.Vertices[0];
        snapped.X.Should().BeApproximately(state.Vertices[0].X, 1e-3f);
        snapped.Y.Should().BeApproximately(state.Vertices[0].Y, 1e-3f);
        snapped.Z.Should().BeApproximately(0f, 1e-3f, "the vertex dropped onto the floor mesh");
        session.CanUndo.Should().Be(1);
        session.Dispose();
    }

    [Fact]
    public void Session_F_SelectsConnectedTrianglesFromClickedTriangle()
    {
        var session = NewNavSession();
        var doc = MakeDocument(
            new NVec3(-100, -100, 0), new NVec3(0, -100, 0), new NVec3(0, 0, 0), new NVec3(-100, 0, 0),
            new NVec3(50, -100, 0), new NVec3(100, -100, 0), new NVec3(75, -50, 0));
        doc.MutableTriangles.Add(new NavmeshTriangleState(0, 1, 2));
        doc.MutableTriangles.Add(new NavmeshTriangleState(0, 2, 3));
        doc.MutableTriangles.Add(new NavmeshTriangleState(4, 5, 6));
        NavmeshTopology.RecomputeEdgeLinks(doc);
        NavmeshTopology.RecomputeOverlaps(doc);
        var state = doc.Snapshot();
        session.Navmesh.Register(state);
        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);

        var seed = ScreenOf(session.Camera, (state.Vertices[0] + state.Vertices[1] + state.Vertices[2]) / 3f);
        ClickAt(session, seed.X, seed.Y);
        session.NavmeshEditor.SelectedTriangles.Should().Contain(0);
        PressKey(session, ViewportKey.F);
        session.NavmeshEditor.SelectedTriangles.Should().BeEquivalentTo([0, 1],
            "F flood-fills the component connected through shared edges only");
        session.CanUndo.Should().Be(0, "connected selection is not a geometry edit");
        session.Dispose();
    }

    [Fact]
    public void Session_V_AddsVertexAtPointerOnSurface()
    {
        var session = NewNavSession();
        var floor = new GlMesh
        {
            CpuPositions =
            [
                MeshPosition(new NVec3(-2000, -2000, 0)),
                MeshPosition(new NVec3(2000, -2000, 0)),
                MeshPosition(new NVec3(0, 2000, 0)),
            ],
        };
        session.Scene!.AddNode(1, "floor").AddShape(floor, null);
        session.Navmesh.Register(NavmeshState.Empty(Key));
        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);

        const float px = 455f, py = 265f;
        var ray = ViewportPicker.RayFromScreen(session.Camera, px, py, Width, Height);
        var origin = ReferencePlacement.ToWorldSpace(new OpenTK.Mathematics.Vector3(ray.Origin.X, ray.Origin.Y, ray.Origin.Z));
        var dir = ReferencePlacement.ToWorldSpace(new OpenTK.Mathematics.Vector3(ray.Direction.X, ray.Direction.Y, ray.Direction.Z));
        dir = NVec3.Normalize(dir);
        var t = -origin.Z / dir.Z;
        var expected = origin + dir * t;

        var sink = (IViewportInputSink)session;
        sink.PointerMove(px, py);
        session.Update(0.016f, Width, Height);
        PressKey(session, ViewportKey.V);

        var doc = session.Navmesh.Find(Key)!;
        doc.Vertices.Should().ContainSingle("V places a free vertex at the pointer");
        doc.Vertices[0].X.Should().BeApproximately(expected.X, 0.5f);
        doc.Vertices[0].Y.Should().BeApproximately(expected.Y, 0.5f);
        doc.Vertices[0].Z.Should().BeApproximately(0f, 0.5f);
        session.NavmeshEditor.SelectedVertices.Should().Equal(0);
        session.Dispose();
    }

    [Fact]
    public void Session_Q_MergesVerticesAndDoesNotFlyDown()
    {
        var session = NewNavSession();
        var state = MakeFloorDocument(
            new NVec3(-80, -80, 0), new NVec3(80, -80, 0), new NVec3(0, 80, 0));
        session.Navmesh.Register(state);
        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);
        var v0 = ScreenOf(session.Camera, state.Vertices[0]);
        var v1 = ScreenOf(session.Camera, state.Vertices[1]);
        ClickAt(session, v0.X, v0.Y);
        ClickAt(session, v1.X, v1.Y, control: true);
        session.NavmeshEditor.SelectedVertices.Should().Equal(0, 1);
        var targetBefore = session.Camera.Target;

        PressKey(session, ViewportKey.Q);
        var doc = session.Navmesh.Find(Key)!;
        doc.Vertices.Should().HaveCount(2, "the later selected vertex is removed and indices compact");
        doc.Vertices[0].Should().Be(state.Vertices[0], "the first-selected anchor keeps its position");
        doc.Triangles[0].IsLive.Should().BeFalse("the collapsed triangle is deleted");
        session.NavmeshEditor.SelectedVertices.Should().Equal(0);
        session.Camera.Target.Should().Be(targetBefore, "Q merges instead of flying down in edit mode");
        session.CanUndo.Should().Be(1);

        session.Undo();
        session.Navmesh.Find(Key)!.Vertices.Should().HaveCount(3);
        session.Dispose();
    }

    [Fact]
    public void NavmeshDrawMode_DefaultsToDepthTestedAndUpdatesThroughViewOptions()
    {
        using var session = NewNavSession();
        session.Options.NavmeshDrawMode.Should().Be(NavmeshDrawMode.DepthTested);
        NavmeshVisuals.UsesDepthTest(NavmeshDrawMode.DepthTested).Should().BeTrue();
        NavmeshVisuals.UsesDepthTest(NavmeshDrawMode.AlwaysOnTop).Should().BeFalse();

        session.ApplyView(options => options with { NavmeshDrawMode = NavmeshDrawMode.AlwaysOnTop });
        session.Options.NavmeshDrawMode.Should().Be(NavmeshDrawMode.AlwaysOnTop);

        session.ApplyView(options => options with { ShowNavmesh = true });
        session.Options.NavmeshDrawMode.Should().Be(NavmeshDrawMode.AlwaysOnTop,
            "other view-option changes preserve the selected draw mode");
    }

    [Fact]
    public void Picker_PicksAndAreaSelectsFreeVertices()
    {
        var registry = new NavmeshRegistry();
        var doc = registry.Register(new NavmeshState(Key, null, [new NVec3(-50, 0, 0)], []));
        var camera = FloorCamera();
        var screen = ScreenOf(camera, doc.Vertices[0]);

        var pick = NavmeshPicker.Pick(registry, camera, screen.X, screen.Y, Width, Height);
        pick.Should().NotBeNull("a free vertex has a handle even before any triangle uses it");
        pick!.Value.Kind.Should().Be(NavmeshElementKind.Vertex);
        pick.Value.Vertex.Should().Be(0);

        var area = NavmeshPicker.PickArea(registry, camera,
            screen.X - 12, screen.Y - 12, screen.X + 12, screen.Y + 12, Width, Height);
        area.Should().NotBeNull();
        area!.Vertices.Should().BeEquivalentTo([0]);
        area.Triangles.Should().BeEmpty();
        area.Edges.Should().BeEmpty();
    }

    [Fact]
    public void Session_VAndShiftV_AddAndRemoveFreeVertexAndShiftVSelectsLandscapeBrushWhenNotEditing()
    {
        var session = NewNavSession();
        session.Navmesh.Register(NavmeshState.Empty(Key));
        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);
        session.NavmeshEditor.EditMode.Should().BeTrue();

        const float px = 455f, py = 265f;
        var sink = (IViewportInputSink)session;
        sink.PointerMove(px, py);
        session.Update(0.016f, Width, Height);
        PressKey(session, ViewportKey.V);

        var doc = session.Navmesh.Find(Key)!;
        doc.Vertices.Should().ContainSingle("V places a free vertex");
        session.NavmeshEditor.SelectedVertices.Should().Equal(0);
        var pick = NavmeshPicker.Pick(session.Navmesh, session.Camera, px, py, Width, Height);
        pick.Should().NotBeNull("the newly added free vertex is pickable");
        pick!.Value.Kind.Should().Be(NavmeshElementKind.Vertex);
        pick.Value.Vertex.Should().Be(0);

        PressKey(session, ViewportKey.V, ViewportKey.LeftShift);
        session.Navmesh.Find(Key)!.Vertices.Should().BeEmpty("Shift+V removes the selected free vertex while editing");
        session.LandscapeTool.Kind.Should().Be(LandscapeToolKind.None,
            "Shift+V stays the navmesh action while a navmesh is being edited");

        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);
        session.NavmeshEditor.EditMode.Should().BeFalse();
        PressKey(session, ViewportKey.V, ViewportKey.LeftShift);
        session.LandscapeTool.Kind.Should().Be(LandscapeToolKind.VertexPaint,
            "outside navmesh editing Shift+V jumps to vertex paint");
        session.Dispose();
    }

    [Fact]
    public void Session_PlusMinus_AdjustLandscapeBrushRadiusAndHoldRepeats()
    {
        var session = NewNavSession();
        session.LandscapeTool.Kind = LandscapeToolKind.Raise;
        float start = session.LandscapeTool.Radius;

        PressKey(session, ViewportKey.Minus);
        session.LandscapeTool.Radius.Should().BeApproximately(start / 1.25f, 0.01f);
        PressKey(session, ViewportKey.Plus);
        session.LandscapeTool.Radius.Should().BeApproximately(start, 0.01f);
        PressKey(session, ViewportKey.Plus, ViewportKey.LeftShift);
        session.LandscapeTool.Radius.Should().BeApproximately(start * 1.25f, 0.01f,
            "Shift is held for the + key on most layouts");

        var sink = (IViewportInputSink)session;
        sink.KeyDown(ViewportKey.Plus);
        session.Update(0.016f, Width, Height);
        float first = session.LandscapeTool.Radius;
        first.Should().BeApproximately(start * 1.25f * 1.25f, 0.01f);
        for (int i = 0; i < 40; i++) session.Update(0.016f, Width, Height);
        session.LandscapeTool.Radius.Should().BeGreaterThan(first, "holding the key repeats the adjustment");
        sink.KeyUp(ViewportKey.Plus);
        session.Update(0.016f, Width, Height);
        session.Dispose();
    }

    [Fact]
    public void Session_LandscapeShortcuts_SelectTextureAndCycleHeightmapBrushes()
    {
        var session = NewNavSession();
        session.LandscapeTool.Kind.Should().Be(LandscapeToolKind.None);

        PressKey(session, ViewportKey.L, ViewportKey.LeftShift);
        session.LandscapeTool.Kind.Should().Be(LandscapeToolKind.Paint, "Shift+L selects texture painting");

        PressKey(session, ViewportKey.H, ViewportKey.LeftShift);
        session.LandscapeTool.Kind.Should().Be(LandscapeToolKind.Raise, "Shift+H enters the heightmap tools");
        foreach (var expected in new[]
                 {
                     LandscapeToolKind.Lower, LandscapeToolKind.Flatten,
                     LandscapeToolKind.Drag, LandscapeToolKind.Smooth,
                 })
        {
            PressKey(session, ViewportKey.H, ViewportKey.LeftShift);
            session.LandscapeTool.Kind.Should().Be(expected);
        }
        PressKey(session, ViewportKey.H, ViewportKey.LeftShift);
        session.LandscapeTool.Kind.Should().Be(LandscapeToolKind.Raise, "the heightmap cycle wraps");

        PressKey(session, ViewportKey.V, ViewportKey.LeftShift);
        session.LandscapeTool.Kind.Should().Be(LandscapeToolKind.VertexPaint, "Shift+V selects vertex painting");

        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);
        session.NavmeshEditor.EditMode.Should().BeTrue();
        PressKey(session, ViewportKey.H, ViewportKey.LeftShift);
        session.Options.ShowNavmesh.Should().BeFalse("choosing a landscape brush exits navmesh editing");
        session.NavmeshEditor.EditMode.Should().BeFalse();
        session.LandscapeTool.Kind.Should().Be(LandscapeToolKind.Raise);
        session.Dispose();
    }

    [Fact]
    public void NavmeshVisuals_UseCreationKitColoursAndBlendSelectionHalfway()
    {
        NavmeshVisuals.BaseTriangleColor(NavmeshTriangleFlags.None).Should().Be(NavmeshVisuals.NormalColor);
        NavmeshVisuals.BaseTriangleColor(NavmeshTriangleFlags.Preferred).Should().Be(NavmeshVisuals.PreferredColor);
        NavmeshVisuals.BaseTriangleColor(NavmeshTriangleFlags.Water).Should().Be(NavmeshVisuals.WaterColor);
        NavmeshVisuals.BaseTriangleColor(NavmeshTriangleFlags.Water | NavmeshTriangleFlags.Preferred |
            NavmeshTriangleFlags.Overlapping).Should().Be(NavmeshVisuals.OverlappingColor);

        NavmeshVisuals.NormalColor.X.Should().BeGreaterThan(NavmeshVisuals.NormalColor.Y, "normal triangles are red");
        NavmeshVisuals.PreferredColor.X.Should().BeGreaterThan(0.8f);
        NavmeshVisuals.PreferredColor.Y.Should().BeGreaterThan(0.7f);
        NavmeshVisuals.PreferredColor.Z.Should().BeLessThan(0.5f);
        NavmeshVisuals.WaterColor.Z.Should().BeGreaterThan(NavmeshVisuals.WaterColor.X, "water stays blue");

        var selected = NavmeshVisuals.TriangleColor(NavmeshTriangleFlags.Preferred, selected: true);
        var baseColor = NavmeshVisuals.PreferredColor;
        var orange = NavmeshVisuals.SelectionColor;
        selected.X.Should().BeApproximately((baseColor.X + orange.X) * 0.5f, 1e-5f);
        selected.Y.Should().BeApproximately((baseColor.Y + orange.Y) * 0.5f, 1e-5f);
        selected.Z.Should().BeApproximately((baseColor.Z + orange.Z) * 0.5f, 1e-5f);
        selected.Should().NotBe(baseColor);
        selected.Should().NotBe(orange);
    }

    [Fact]
    public void Session_NormalVertexDrag_FollowsCursorInWorldXYPlane()
    {
        var session = NewNavSession();
        session.Camera.Target = OpenTK.Mathematics.Vector3.Zero;
        session.Camera.Azimuth = 25f;
        session.Camera.Elevation = 35f;
        session.Camera.Distance = 400f;
        var state = MakeFloorDocument(
            new NVec3(-80, -80, 5), new NVec3(80, -80, 5), new NVec3(0, 80, 5));
        session.Navmesh.Register(state);
        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);

        var sink = (IViewportInputSink)session;
        var start = ScreenOf(session.Camera, state.Vertices[0]);
        var endX = start.X + 140f;
        var endY = start.Y - 70f;
        var pressHit = PlaneHit(session.Camera, start.X, start.Y, state.Vertices[0].Z);
        var endHit = PlaneHit(session.Camera, endX, endY, state.Vertices[0].Z);
        var expected = state.Vertices[0] + (endHit - pressHit);

        sink.PointerMove(start.X, start.Y);
        session.Update(0.016f, Width, Height);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(endX, endY);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        var moved = session.Navmesh.Find(Key)!.Vertices[0];
        moved.X.Should().BeApproximately(expected.X, 1e-2f, "the vertex follows the cursor on X");
        moved.Y.Should().BeApproximately(expected.Y, 1e-2f, "the vertex follows the cursor on Y");
        moved.Z.Should().Be(state.Vertices[0].Z, "a normal drag stays in the world XY plane");
        session.Dispose();
    }

    [Fact]
    public void Session_DraggingTriangle_MovesAllItsVerticesInWorldXYPlane()
    {
        var session = NewNavSession();
        session.Camera.Target = OpenTK.Mathematics.Vector3.Zero;
        session.Camera.Azimuth = 25f;
        session.Camera.Elevation = 35f;
        session.Camera.Distance = 400f;
        var state = LargeQuadState();
        session.Navmesh.Register(state);
        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);
        var changed = new List<NavmeshChangedEvent>();
        session.NavmeshEditor.Changed += e => changed.Add(e);

        var sink = (IViewportInputSink)session;
        var centre = ScreenOf(session.Camera, (state.Vertices[0] + state.Vertices[1] + state.Vertices[2]) / 3f);
        var endX = centre.X + 120f;
        var endY = centre.Y - 60f;
        var pressHit = PlaneHit(session.Camera, centre.X, centre.Y, state.Vertices[0].Z);
        var endHit = PlaneHit(session.Camera, endX, endY, state.Vertices[0].Z);
        var delta = endHit - pressHit;

        sink.PointerMove(centre.X, centre.Y);
        session.Update(0.016f, Width, Height);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        session.NavmeshEditor.SelectedTriangles.Should().BeEquivalentTo([0]);
        sink.PointerMove(endX, endY);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);

        changed.Should().ContainSingle("one drag commit covers the whole triangle");
        var doc = session.Navmesh.Find(Key)!;
        for (int i = 0; i < 3; i++)
        {
            doc.Vertices[i].X.Should().BeApproximately(state.Vertices[i].X + delta.X, 1e-2f);
            doc.Vertices[i].Y.Should().BeApproximately(state.Vertices[i].Y + delta.Y, 1e-2f);
            doc.Vertices[i].Z.Should().Be(state.Vertices[i].Z, "the drag stays in the world XY plane");
        }
        doc.Vertices[3].Should().Be(state.Vertices[3], "vertices outside the selected triangle do not move");
        session.CanUndo.Should().Be(1);

        session.Undo();
        session.Navmesh.Find(Key)!.Vertices.Should().Equal(state.Vertices, "undo restores the whole triangle");
        session.Dispose();
    }

    [Fact]
    public void Session_AxisConstraintChange_PreservesPositionAndContinuesAtNewZ()
    {
        var session = NewNavSession();
        session.Camera.Target = OpenTK.Mathematics.Vector3.Zero;
        session.Camera.Azimuth = 25f;
        session.Camera.Elevation = 35f;
        session.Camera.Distance = 400f;
        var state = MakeFloorDocument(
            new NVec3(-80, -80, 0), new NVec3(80, -80, 0), new NVec3(0, 80, 0));
        session.Navmesh.Register(state);
        PressKey(session, ViewportKey.E, ViewportKey.LeftControl);

        var sink = (IViewportInputSink)session;
        var start = ScreenOf(session.Camera, state.Vertices[0]);
        var p1 = new TKV2(start.X + 60f, start.Y - 30f);
        var p2 = new TKV2(p1.X + 10f, p1.Y - 120f);
        var p3 = new TKV2(p2.X + 120f, p2.Y - 40f);

        sink.PointerMove(start.X, start.Y);
        session.Update(0.016f, Width, Height);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.PointerMove(p1.X, p1.Y);
        session.Update(0.016f, Width, Height);
        var afterPlane = session.Navmesh.Find(Key)!.Vertices[0];
        afterPlane.Should().NotBe(state.Vertices[0]);

        // Pressing Z mid-drag keeps the current XY and changes only Z.
        sink.KeyDown(ViewportKey.Z);
        sink.PointerMove(p2.X, p2.Y);
        session.Update(0.016f, Width, Height);
        var afterZ = session.Navmesh.Find(Key)!.Vertices[0];
        afterZ.Z.Should().NotBe(afterPlane.Z);
        afterZ.X.Should().BeApproximately(afterPlane.X, 1e-2f, "the Z constraint keeps X");
        afterZ.Y.Should().BeApproximately(afterPlane.Y, 1e-2f, "the Z constraint keeps Y");

        // Releasing Z keeps the vertex where it is instead of snapping back to the old XY/Z.
        sink.KeyUp(ViewportKey.Z);
        session.Update(0.016f, Width, Height);
        session.Navmesh.Find(Key)!.Vertices[0].Should().Be(afterZ, "releasing the axis key keeps the current position");

        // Free movement now follows the pointer on the XY plane at the new Z.
        var p2Hit = PlaneHit(session.Camera, p2.X, p2.Y, afterZ.Z);
        var p3Hit = PlaneHit(session.Camera, p3.X, p3.Y, afterZ.Z);
        var expected = afterZ + (p3Hit - p2Hit);
        sink.PointerMove(p3.X, p3.Y);
        session.Update(0.016f, Width, Height);
        var afterPlane2 = session.Navmesh.Find(Key)!.Vertices[0];
        afterPlane2.X.Should().BeApproximately(expected.X, 1e-2f);
        afterPlane2.Y.Should().BeApproximately(expected.Y, 1e-2f);
        afterPlane2.Z.Should().Be(afterZ.Z, "XY movement stays on the plane at the current Z");

        sink.ButtonUp(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        session.Dispose();
    }

    [Fact]
    public void Session_CtrlW_CyclesNavmeshDrawModeWithoutFlyingOrTogglingWater()
    {
        using var session = NewNavSession();
        var targetBefore = session.Camera.Target;
        var waterBefore = session.Options.ShowWater;
        session.Options.NavmeshDrawMode.Should().Be(NavmeshDrawMode.DepthTested);

        PressKey(session, ViewportKey.W, ViewportKey.LeftControl);
        session.Options.NavmeshDrawMode.Should().Be(NavmeshDrawMode.AlwaysOnTop);
        session.Options.ShowWater.Should().Be(waterBefore, "Ctrl+W does not toggle water");
        session.Camera.Target.Should().Be(targetBefore, "Ctrl+W is consumed instead of flying forward");

        PressKey(session, ViewportKey.W, ViewportKey.LeftControl);
        session.Options.NavmeshDrawMode.Should().Be(NavmeshDrawMode.DepthTested);
        session.Camera.Target.Should().Be(targetBefore);
    }

    private static NVec3 PlaneHit(OrbitCamera camera, float x, float y, float planeZ)
    {
        var ray = ViewportPicker.RayFromScreen(camera, x, y, Width, Height);
        var origin = ReferencePlacement.ToWorldSpace(
            new Vector3(ray.Origin.X, ray.Origin.Y, ray.Origin.Z));
        var direction = ReferencePlacement.ToWorldSpace(
            new Vector3(ray.Direction.X, ray.Direction.Y, ray.Direction.Z));
        var t = (planeZ - origin.Z) / direction.Z;
        return origin + direction * t;
    }

    private static NVec3 MeshPosition(NVec3 world) => new(world.X, world.Z, -world.Y);

    private static NavmeshState LargeQuadState()
    {
        var doc = MakeDocument(
            new NVec3(-100, -100, 0), new NVec3(100, -100, 0), new NVec3(100, 100, 0), new NVec3(-100, 100, 0));
        doc.MutableTriangles.Add(new NavmeshTriangleState(0, 1, 2));
        doc.MutableTriangles.Add(new NavmeshTriangleState(0, 2, 3));
        NavmeshTopology.RecomputeEdgeLinks(doc);
        NavmeshTopology.RecomputeOverlaps(doc);
        return doc.Snapshot();
    }

    private static NavmeshState MakeFloorDocument(params NVec3[] vertices)
    {
        var doc = MakeDocument(vertices);
        doc.MutableTriangles.Add(new NavmeshTriangleState(0, 1, 2));
        NavmeshTopology.RecomputeEdgeLinks(doc);
        NavmeshTopology.RecomputeOverlaps(doc);
        return doc.Snapshot();
    }

    private static OrbitCamera FloorCamera() => new()
    {
        Target = OpenTK.Mathematics.Vector3.Zero,
        Azimuth = 0f,
        Elevation = 80f,
        Distance = 400f,
    };

    private static TKV2 ScreenOf(OrbitCamera camera, NVec3 world)
    {
        var mesh = ReferencePlacement.ToMeshSpace(world);
        var viewProj = camera.GetViewMatrix() * camera.GetProjectionMatrix(Width / (float)Height);
        var clip = TKNVec4.TransformRow(new TKNVec4(mesh.X, mesh.Y, mesh.Z, 1f), viewProj);
        return new TKV2((clip.X / clip.W + 1f) * 0.5f * Width, (1f - clip.Y / clip.W) * 0.5f * Height);
    }
}
