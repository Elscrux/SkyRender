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

/// <summary>Core navmesh contracts: topology maintenance (edge links, overlap, split, weld,
/// create/duplicate/extrude, delete, flags) and CPU picking — all GL-free.</summary>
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

        var copy = NavmeshTopology.DuplicateTriangle(doc, 0);
        copy.Should().NotBeNull();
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
    public void WeldVertices_CollapsesSharedEdgeAndCompactsVertices()
    {
        var doc = MakeDocument(
            new NVec3(0, 0, 0), new NVec3(10, 0, 0), new NVec3(10, 10, 0), new NVec3(0, 10, 0),
            new NVec3(20, 0, 0));
        doc.MutableTriangles.Add(new NavmeshTriangleState(0, 1, 2));
        doc.MutableTriangles.Add(new NavmeshTriangleState(0, 2, 3));
        doc.MutableTriangles.Add(new NavmeshTriangleState(0, 1, 4));

        NavmeshTopology.WeldVertices(doc, [0, 2]).Should().BeTrue();

        doc.Vertices.Count.Should().Be(4, "one of the two welded vertices was removed");
        doc.Vertices[0].Should().Be(new NVec3(5, 5, 0), "the survivor sits at the average of the pair");
        doc.Triangles[0].Flags.Should().HaveFlag(NavmeshTriangleFlags.Deleted, "shared-edge triangles collapse");
        doc.Triangles[1].Flags.Should().HaveFlag(NavmeshTriangleFlags.Deleted);
        doc.Triangles[2].Flags.Should().NotHaveFlag(NavmeshTriangleFlags.Deleted, "a triangle using only one welded vertex survives");
        doc.Triangles[2].Vertex0.Should().Be(0);
        doc.Triangles[2].Vertex1.Should().Be(1);
        doc.Triangles[2].Vertex2.Should().Be(3, "old vertex 4 was remapped to 3 after compaction");
        doc.MutableTriangles.All(t => t.Vertex0 < doc.Vertices.Count && t.Vertex1 < doc.Vertices.Count && t.Vertex2 < doc.Vertices.Count)
            .Should().BeTrue();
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
    public void DuplicateTriangle_CreatesFreshVerticesAndInheritsFlags()
    {
        var doc = QuadWithTwoTriangles();
        doc.MutableTriangles[0] = doc.Triangles[0] with { Flags = NavmeshTriangleFlags.Preferred | NavmeshTriangleFlags.Water };
        int? copyIndex = NavmeshTopology.DuplicateTriangle(doc, 0);
        copyIndex.Should().Be(2);
        doc.Vertices.Count.Should().Be(7, "three fresh vertices are appended");
        var copy = doc.Triangles[2];
        copy.Flags.Should().HaveFlag(NavmeshTriangleFlags.Preferred);
        copy.Flags.Should().HaveFlag(NavmeshTriangleFlags.Water);
        copy.Vertex0.Should().Be(4);
        copy.Vertex1.Should().Be(5);
        copy.Vertex2.Should().Be(6);
    }

    [Fact]
    public void ExtrudeEdge_BoundaryEdgeAddsAdjacentTriangleAndRejectsSharedEdge()
    {
        var doc = MakeDocument(new NVec3(0, 0, 0), new NVec3(10, 0, 0), new NVec3(0, 10, 0));
        doc.MutableTriangles.Add(new NavmeshTriangleState(0, 1, 2,
            Flags: NavmeshTriangleFlags.Preferred, CoverFlags: 3, IsCover: true));

        NavmeshTopology.RecomputeEdgeLinks(doc);
        int? created = NavmeshTopology.ExtrudeEdge(doc, 0, 0);   // edge v0-v1 along +X
        created.Should().Be(1);
        doc.Vertices.Count.Should().Be(4);
        var apex = doc.Vertices[3];
        apex.Y.Should().BeLessThan(0f, "the apex extends outward away from the opposite vertex");
        apex.Y.Should().BeApproximately(-10f, 0.01f);
        var source = doc.Triangles[0];
        var extruded = doc.Triangles[1];
        extruded.Flags.Should().HaveFlag(NavmeshTriangleFlags.Preferred);
        extruded.CoverFlags.Should().Be(3);
        extruded.IsCover.Should().BeTrue();
        var sourceNormal = NavmeshTopology.TriangleNormal(doc.Vertices[source.Vertex0], doc.Vertices[source.Vertex1], doc.Vertices[source.Vertex2]);
        var newNormal = NavmeshTopology.TriangleNormal(doc.Vertices[extruded.Vertex0], doc.Vertices[extruded.Vertex1], doc.Vertices[extruded.Vertex2]);
        NVec3.Dot(NVec3.Normalize(sourceNormal), NVec3.Normalize(newNormal)).Should().BeApproximately(1f, 0.001f);
        source.EdgeLink(0).Should().Be(1);
        extruded.EdgeLink(0).Should().Be(0, "the shared edge links back");

        // Now edge v0-v1 is shared; extruding it again is refused.
        NavmeshTopology.ExtrudeEdge(doc, 0, 0).Should().BeNull();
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

    private static void ClickAt(ViewportSession session, float x, float y, bool control = false)
    {
        var sink = (IViewportInputSink)session;
        sink.PointerMove(x, y);
        session.Update(0.016f, Width, Height);
        if (control) sink.KeyDown(ViewportKey.LeftControl);
        sink.ButtonDown(ViewportMouseButton.Left);
        session.Update(0.016f, Width, Height);
        sink.ButtonUp(ViewportMouseButton.Left);
        if (control) sink.KeyUp(ViewportKey.LeftControl);
        session.Update(0.016f, Width, Height);
    }

    [Fact]
    public void Session_ToggleNavmeshAndEditMode_ShowsOverlayAndStandsSceneToolsDown()
    {
        var session = NewNavSession();
        var state = MakeFloorDocument(
            new NVec3(-80, -80, 0), new NVec3(80, -80, 0), new NVec3(0, 80, 0));
        session.Navmesh.Register(state);
        // A scene node covering the same point: in edit mode the navmesh triangle, not the
        // scene node, is picked.
        var scene = session.Scene!;
        var node = scene.AddNode(1, "floor");
        node.AddShape(ViewportSelectionTests.TriangleMesh(), null);
        session.LandscapeTool.Kind = LandscapeToolKind.Paint;

        session.Options.ShowNavmesh.Should().BeFalse();
        PressKey(session, ViewportKey.N, ViewportKey.LeftShift);
        session.Options.ShowNavmesh.Should().BeTrue("Shift+N shows the navmesh overlay");
        session.NavmeshEditor.EditMode.Should().BeFalse();

        PressKey(session, ViewportKey.N, ViewportKey.LeftControl, ViewportKey.LeftShift);
        session.NavmeshEditor.EditMode.Should().BeTrue("Ctrl+Shift+N enters edit mode");
        session.Options.ShowNavmesh.Should().BeTrue();
        session.LandscapeTool.Kind.Should().Be(LandscapeToolKind.None, "the landscape tool is mutually exclusive");

        var centre = ScreenOf(session.Camera, (state.Vertices[0] + state.Vertices[1] + state.Vertices[2]) / 3f);
        ClickAt(session, centre.X, centre.Y);
        session.NavmeshEditor.SelectedTriangles.Should().Contain(0, "the navmesh pick owns the click in edit mode");
        session.Selection!.Nodes.Should().BeEmpty("scene selection stands down in edit mode");

        // Hiding the overlay while editing exits edit mode too.
        PressKey(session, ViewportKey.N, ViewportKey.LeftShift);
        session.Options.ShowNavmesh.Should().BeFalse();
        session.NavmeshEditor.EditMode.Should().BeFalse();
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
        PressKey(session, ViewportKey.N, ViewportKey.LeftControl, ViewportKey.LeftShift);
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
        PressKey(session, ViewportKey.N, ViewportKey.LeftControl, ViewportKey.LeftShift);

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
        PressKey(session, ViewportKey.N, ViewportKey.LeftControl, ViewportKey.LeftShift);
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

        // Ctrl+D duplicates the selected triangle, selecting the copy.
        PressKey(session, ViewportKey.D, ViewportKey.LeftControl);
        var doc = session.Navmesh.Find(Key)!;
        doc.Triangles.Should().HaveCount(2);
        doc.Triangles[1].Flags.Should().HaveFlag(NavmeshTriangleFlags.Water, "duplicates inherit flags");
        session.NavmeshEditor.SelectedTriangles.Should().Contain(1);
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
        PressKey(session, ViewportKey.N, ViewportKey.LeftControl, ViewportKey.LeftShift);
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
        rows.Should().Contain(r => r.Action == "Toggle navmesh" && r.Keys.Contains("Shift+N"));
        rows.Should().Contain(r => r.Action == "Navmesh edit mode" && r.Keys.Contains("Ctrl+Shift+N"));
        rows.Should().Contain(r => r.Action == "Navmesh: split edge" && r.Keys.Contains("X"));
        rows.Should().Contain(r => r.Action == "Navmesh: toggle water" && r.Keys.Contains("U"));
        session.Dispose();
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
