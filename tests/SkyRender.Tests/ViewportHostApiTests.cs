using System.IO;
using FluentAssertions;
using OpenTK.Mathematics;
using SkyRender.Viewport;
using SkyRender.Viewport.Editing;
using SkyRender.Viewport.Host;
using SkyRender.Viewport.Input;
using SkyRender.Viewport.Scene;
using SkyRender.Viewport.Session;
using Xunit;

namespace SkyRender.Tests;

/// <summary>The host API's contracts: key identity, the command queue, full-state sync in
/// both directions, hide-vs-enable, the cell source routing and the throttled camera
/// events — all without a GL context (inline dispatcher, commands drained by Update).</summary>
public class ViewportHostApiTests
{
    private const int Width = 800;
    private const int Height = 600;

    private static readonly RecordKey Key = new("Test.esp", 0x800);
    private static readonly RecordKey Key2 = new("Test.esp", 0x801);

    internal static GlMesh TriangleMesh(float z = 0f) => new()
    {
        CpuPositions =
        [
            new System.Numerics.Vector3(-10f, -10f, z),
            new System.Numerics.Vector3(10f, -10f, z),
            new System.Numerics.Vector3(0f, 10f, z),
        ],
    };

    private static ViewportSession NewSession(out SceneGraph graph, out SceneNode node)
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
        node.SetPlacement(new NodePlacement(new System.Numerics.Vector3(4f, 0f, 0f),
            System.Numerics.Vector3.Zero, 1f));
        session.Host.RegisterReference(Key, node.Id);
        return session;
    }

    private static void Drain(ViewportSession session, int frames = 1)
    {
        for (int i = 0; i < frames; i++) session.Update(0.016f, Width, Height);
    }

    // ---- placement round-trip: gizmo rotate, then an inspector-style full-state push ----

    [Theory]
    [InlineData(0f, 0f, 0f)]
    [InlineData(0f, 0f, 1.5707f)]
    [InlineData(0.3f, 0.7f, 2.1f)]
    [InlineData(-1.2f, 0.4f, -2.8f)]
    public void RotationQuaternion_ToEulerAngles_RoundTrips(float x, float y, float z)
    {
        var e = new System.Numerics.Vector3(x, y, z);
        var back = SkyRender.World.ReferencePlacement.ToEulerAngles(
            SkyRender.World.ReferencePlacement.RotationQuaternion(e));
        back.X.Should().BeApproximately(x, 1e-4f);
        back.Y.Should().BeApproximately(y, 1e-4f);
        back.Z.Should().BeApproximately(z, 1e-4f);
    }

    [Fact]
    public void GizmoRotateThenInspectorScalePush_KeepsTheRotation()
    {
        using var session = NewSession(out var graph, out var node);
        var start = new System.Numerics.Vector3(0.3f, 0.7f, 2.1f);
        node.SetPlacement(new NodePlacement(new System.Numerics.Vector3(4f, 0f, 0f), start, 1f));

        // The rotate drag: a 40° turn about the world's vertical (Z-up Z), composed in
        // quaternion space and re-decomposed to the record's euler angles — what
        // ApplyGizmoDrag's rotate case does.
        var worldAxis = new System.Numerics.Vector3(0f, 0f, 1f);
        var turn = System.Numerics.Quaternion.CreateFromAxisAngle(worldAxis, MathF.PI * 40f / 180f);
        var euler = SkyRender.World.ReferencePlacement.ToEulerAngles(
            turn * SkyRender.World.ReferencePlacement.RotationQuaternion(start));
        node.SetPlacement(new NodePlacement(new System.Numerics.Vector3(4f, 0f, 0f), euler, 1f));
        var rotated = node.Transform;

        // The inspector push: the full live state with only the scale changed — what
        // PushInspectorEdit sends when the user edits the scale field.
        var state = session.Host.GetReferenceState(Key)!;
        state.RotationRadians.Should().BeEquivalentTo(euler);
        session.Host.UpdateReference(Key, state with { Scale = 2f });
        Drain(session);

        var after = session.Host.GetReferenceState(Key)!;
        after.RotationRadians.Should().BeEquivalentTo(euler);
        after.Scale.Should().BeApproximately(2f, 1e-5f);
        // The transform's rotation part must survive the push: same basis lengths and
        // same axis directions, only the uniform scale differs.
        var a = rotated;
        var b = node.Transform;
        float BasisLength(Matrix4 m, int row) =>
            new Vector3(m[row, 0], m[row, 1], m[row, 2]).Length;
        for (int row = 0; row < 3; row++)
            BasisLength(b, row).Should().BeApproximately(BasisLength(a, row) * 2f, 1e-3f);
    }

    // ---- key identity ----

    [Theory]
    [InlineData("000800:Test.esp", "Test.esp", 0x800u)]
    [InlineData("012345:Skyrim.esm", "Skyrim.esm", 0x12345u)]
    [InlineData("000ABC:My Mod.esp", "My Mod.esp", 0xABCu)]
    public void RecordKey_ParsesTheFormKeyHexColonPluginForm(string text, string plugin, uint id)
    {
        var key = RecordKey.Parse(text);
        key.Plugin.Should().Be(plugin);
        key.Id.Should().Be(id);
        key.ToString().Should().Be($"{id:X6}:{plugin}");
    }

    [Fact]
    public void RecordKey_RejectsMalformedText()
    {
        Assert.Throws<FormatException>(() => RecordKey.Parse("no separator"));
        Assert.Throws<FormatException>(() => RecordKey.Parse(":000800"));
        Assert.Throws<FormatException>(() => RecordKey.Parse("000800:"));
        Assert.Throws<FormatException>(() => RecordKey.Parse("zzz:Plugin.esp"));
    }

    [Fact]
    public void Host_Registry_ResolvesBothWays_AndRejectsADoubleRegisteredNode()
    {
        var session = NewSession(out _, out var node);
        session.Host.ReferenceOf(node.Id).Should().Be(Key);
        session.Host.NodeOf(Key).Should().Be(node.Id);

        Assert.Throws<ArgumentException>(() => session.Host.RegisterReference(Key2, node.Id));
        session.Dispose();
    }

    // ---- selection ----

    [Fact]
    public void Host_Select_And_GetSelection_SpeakKeys()
    {
        var session = NewSession(out var graph, out _);
        var node2 = graph.AddNode(2, "node2");
        node2.AddShape(TriangleMesh(0f), null);
        session.Host.RegisterReference(Key2, node2.Id);

        session.Host.Select([Key, Key2]);
        Drain(session);
        session.Host.GetSelection().Should().BeEquivalentTo([Key, Key2]);

        session.Host.RemoveFromSelection([Key]);
        Drain(session);
        session.Host.GetSelection().Should().BeEquivalentTo([Key2]);

        session.Host.ClearSelection();
        Drain(session);
        session.Host.GetSelection().Should().BeEmpty();
        session.Dispose();
    }

    [Fact]
    public void Host_SelectionChanged_CarriesKeys()
    {
        var session = NewSession(out _, out _);
        SelectionSnapshot? snapshot = null;
        session.Host.SelectionChanged += s => snapshot = s;

        session.Host.Select([Key]);
        Drain(session);

        snapshot.Should().NotBeNull();
        snapshot!.References.Should().BeEquivalentTo([Key]);
        session.Dispose();
    }

    // ---- full-state sync ----

    [Fact]
    public void Host_UpdateReference_SyncsTheNode_AndEchoesOneExternalUpdate()
    {
        var session = NewSession(out _, out var node);
        var events = new List<ReferenceChangedEvent>();
        session.Host.ReferenceChanged += e => events.Add(e);

        session.Host.UpdateReference(Key, new ReferenceState("renamed",
            new System.Numerics.Vector3(10f, 20f, 30f), new System.Numerics.Vector3(0f, 0f, 1f), 2f,
            Enabled: true, Bounds: null));
        Drain(session);

        node.Placement!.Position.Should().Be(new System.Numerics.Vector3(10f, 20f, 30f));
        node.Placement.RotationRadians.Z.Should().Be(1f);
        node.Placement.Scale.Should().Be(2f);
        node.Label.Should().Be("renamed");
        events.Should().HaveCount(1, "the external update echoes exactly once");
        events[0].Reference.Should().Be(Key);
        events[0].Source.Should().Be(ChangeSource.ExternalUpdate);
        events[0].State.Position.Should().Be(new System.Numerics.Vector3(10f, 20f, 30f));
        events[0].State.Label.Should().Be("renamed");
        session.Dispose();
    }

    [Fact]
    public void Host_UpdateReference_IgnoresUnknownKeys()
    {
        var session = NewSession(out _, out _);
        var called = false;
        session.Host.ReferenceChanged += _ => called = true;

        session.Host.UpdateReference(Key2, new ReferenceState("x", default, default, 1f, true, null));
        Drain(session);

        called.Should().BeFalse("the reference is not in the scene");
        session.Dispose();
    }

    [Fact]
    public void Host_GizmoDrag_FiresReferenceChangedWithViewportEdit()
    {
        var session = NewSession(out _, out var node);
        session.Host.Select([Key]);
        Drain(session);
        var events = new List<ReferenceChangedEvent>();
        session.Host.ReferenceChanged += e => events.Add(e);
        var sink = (IViewportInputSink)session;

        sink.PointerMove(520f, 300f);   // the world X arrow
        sink.ButtonDown(ViewportMouseButton.Left);
        Drain(session);
        sink.PointerMove(620f, 300f);
        Drain(session);
        sink.ButtonUp(ViewportMouseButton.Left);
        Drain(session);

        events.Should().NotBeEmpty("the drag syncs the record live");
        events.Should().OnlyContain(e => e.Source == ChangeSource.ViewportEdit);
        events[^1].Reference.Should().Be(Key);
        events[^1].State.Position.X.Should().BeGreaterThan(5f, "the drag moved the node along the axis");
        node.Placement!.Position.X.Should().Be(events[^1].State.Position.X,
            "the event carries the node's complete state");
        session.Dispose();
    }

    [Fact]
    public void Host_EditCommitted_CarriesTheLabelAndKeys()
    {
        var session = NewSession(out _, out _);
        session.Host.Select([Key]);
        Drain(session);
        EditCommittedEvent? committed = null;
        session.Host.EditCommitted += e => committed = e;
        var sink = (IViewportInputSink)session;

        sink.PointerMove(520f, 300f);
        sink.ButtonDown(ViewportMouseButton.Left);
        Drain(session);
        sink.PointerMove(620f, 300f);
        Drain(session);
        sink.ButtonUp(ViewportMouseButton.Left);
        Drain(session);

        committed.Should().NotBeNull("the drag's commit reaches the host");
        committed!.Label.Should().Contain("Move");
        committed.References.Should().BeEquivalentTo([Key]);
        session.Dispose();
    }

    // ---- hide vs enable ----

    [Fact]
    public void Host_Hide_And_Unhide_AreViewportOnly()
    {
        var session = NewSession(out _, out var node);
        var sink = (IViewportInputSink)session;

        session.Host.Hide(Key);
        Drain(session);
        node.Visible.Should().BeFalse("the hide stops the drawing");

        // An external update that does not touch Enabled must not undo the hide.
        session.Host.UpdateReference(Key, new ReferenceState("node",
            new System.Numerics.Vector3(4f, 0f, 0f), System.Numerics.Vector3.Zero, 1f, Enabled: true, null));
        Drain(session);
        node.Visible.Should().BeFalse("hiding is viewport state, not record state");

        session.Host.Unhide(Key);
        Drain(session);
        node.Visible.Should().BeTrue();
        session.Dispose();
    }

    [Fact]
    public void Host_UpdateReference_Disabled_StopsTheDrawing_AndTheStateCarriesIt()
    {
        var session = NewSession(out _, out var node);
        ReferenceState? echoed = null;
        session.Host.ReferenceChanged += e => echoed = e.State;

        session.Host.UpdateReference(Key, new ReferenceState("node", default, default, 1f,
            Enabled: false, null));
        Drain(session);

        node.Visible.Should().BeFalse("a disabled reference does not draw");
        echoed!.Enabled.Should().BeFalse("the state carries the record's enable state");
        session.Dispose();
    }

    [Fact]
    public void Host_SessionHideKey_FoldsIntoTheHiddenBookkeeping()
    {
        var session = NewSession(out _, out var node);
        var sink = (IViewportInputSink)session;
        session.Host.Select([Key]);
        Drain(session);

        sink.KeyDown(ViewportKey.H);   // the session's own hide toggle
        session.Update(0.016f, Width, Height);
        sink.KeyUp(ViewportKey.H);
        session.Update(0.016f, Width, Height);
        node.Visible.Should().BeFalse();

        // An external update that leaves Enabled alone must not undo the user's hide.
        session.Host.UpdateReference(Key, new ReferenceState("node", default, default, 1f, Enabled: true, null));
        Drain(session);
        node.Visible.Should().BeFalse("the session's hide survives an external update");

        session.Host.Unhide(Key);
        Drain(session);
        node.Visible.Should().BeTrue();
        session.Dispose();
    }

    // ---- delete ----

    [Fact]
    public void Host_Delete_FiresReferenceRemoved_AndUndoRelinksTheKey()
    {
        var session = NewSession(out var graph, out var node);
        RecordKey? removed = null;
        session.Host.ReferenceRemoved += k => removed = k;

        session.Host.Delete(Key);
        Drain(session);

        graph.Find(node.Id).Should().BeNull();
        removed.Should().Be(Key);
        session.Host.GetSelection().Should().BeEmpty();

        session.Undo();
        Drain(session);
        graph.Find(node.Id).Should().NotBeNull("the undo restores the node");
        session.Host.ReferenceOf(node.Id).Should().Be(Key,
            "the registry survives the removal, so the undo re-links the key");
        session.Dispose();
    }

    // ---- camera ----

    [Fact]
    public void Host_SetCamera_And_GetCamera_RoundTrip()
    {
        var session = NewSession(out _, out _);
        var pose = new CameraSnapshot(new System.Numerics.Vector3(30f, 20f, 40f),
            new System.Numerics.Vector3(5f, 0f, 0f), 60f);

        session.Host.SetCamera(pose);
        Drain(session);
        var read = session.Host.GetCamera();

        read.Target.Should().Be(pose.Target);
        read.FieldOfViewDegrees.Should().Be(60f);
        (read.Eye - pose.Eye).Length().Should().BeLessThan(0.01f, "the pose survives the orbit decomposition");
        session.Dispose();
    }

    [Fact]
    public void Host_CameraMoved_ThrottlesToAboutTenHertz()
    {
        var session = NewSession(out _, out _);
        int fires = 0;
        session.Host.CameraMoved += _ => fires++;

        // 1 second of frames with the camera drifting: about 10 fires, not 60.
        for (int i = 0; i < 60; i++)
        {
            session.Camera.Target = new Vector3(i * 0.01f, 0f, 0f);
            session.Update(1f / 60f, Width, Height);
        }
        fires.Should().BeInRange(8, 13, "the camera sync is throttled to about 10 Hz");
        session.Dispose();
    }

    // ---- cell source ----

    private sealed class FakeCellSource : ICellSceneSource
    {
        public HashSet<RecordKey> Loaded = [];
        public List<RecordKey> LoadCalls = [];
        public Func<RecordKey, RecordKey?>? CellOfImpl;

        public bool IsLoaded(RecordKey cell) => Loaded.Contains(cell);
        public void LoadCell(RecordKey cell) { LoadCalls.Add(cell); Loaded.Add(cell); }
        public void UnloadCell(RecordKey cell) => Loaded.Remove(cell);
        public RecordKey? CellOf(RecordKey reference) => CellOfImpl?.Invoke(reference);
        public IEnumerable<RecordKey> LoadedCells => Loaded;
    }

    [Fact]
    public void Host_GoToReference_LoadsTheCell_ThenSelectsAndFramesTheNode()
    {
        var source = new FakeCellSource();
        var session = ViewportSession.Wrap(new GlRenderer())
            .WithSceneGraph()
            .WithSelection()
            .WithDebugDraw()
            .WithCellSource(source)
            .Build();
        var cell = new RecordKey("Test.esp", 0x1000);
        source.CellOfImpl = _ => cell;

        session.Host.GoToReference(Key);
        source.LoadCalls.Should().Contain(cell, "the cell was not loaded, so the facade loaded it");

        // The installer finishes: the node appears and registers (register first, as the
        // installer does — the node's Added event fires inside AddNode).
        session.Host.RegisterReference(Key, 1ul);
        var node = session.Scene!.AddNode(1, "node");
        node.AddShape(TriangleMesh(0f), null);
        node.SetPlacement(new NodePlacement(new System.Numerics.Vector3(50f, 0f, 0f),
            System.Numerics.Vector3.Zero, 1f));
        Drain(session);

        session.Host.GetSelection().Should().BeEquivalentTo([Key],
            "the pending go-to selected the node once it appeared");
        session.Camera.Target.X.Should().BeApproximately(50f, 0.5f, "the camera framed the node");
        session.Dispose();
    }

    [Fact]
    public void Host_CellCommands_RouteThroughTheSource()
    {
        var source = new FakeCellSource();
        var session = ViewportSession.Wrap(new GlRenderer())
            .WithSceneGraph()
            .WithCellSource(source)
            .Build();
        var cell = new RecordKey("Test.esp", 0x1000);

        session.Host.LoadCell(cell);
        session.Host.IsLoaded(cell).Should().BeTrue();
        session.Host.LoadedCells.Should().BeEquivalentTo([cell]);
        session.Host.UnloadCell(cell);
        session.Host.IsLoaded(cell).Should().BeFalse();
        source.LoadCalls.Should().Contain(cell);
        session.Dispose();
    }

    [Fact]
    public void Host_WithoutCellSource_CellCommandsThrow()
    {
        var session = NewSession(out _, out _);
        Assert.Throws<InvalidOperationException>(() => session.Host.LoadCell(new RecordKey("Test.esp", 1)));
        Assert.Throws<InvalidOperationException>(() => session.Host.UnloadCell(new RecordKey("Test.esp", 1)));
        session.Dispose();
    }

    // ---- state read (the inspector's source) ----

    [Fact]
    public void Host_GetReferenceState_ReadsTheLiveNode()
    {
        var session = NewSession(out _, out var node);
        var state = session.Host.GetReferenceState(Key);
        state.Should().NotBeNull();
        state!.Label.Should().Be("node");
        state.Position.X.Should().BeApproximately(4f, 1e-4f);
        state.Scale.Should().BeApproximately(1f, 1e-4f);
        state.Enabled.Should().BeTrue();
        state.Bounds.Should().BeNull();

        session.Host.GetReferenceState(new RecordKey("Test.esp", 0x999)).Should().BeNull();
        session.Dispose();
    }

    // ---- dispatcher ----

    [Fact]
    public void Host_Events_GoThroughTheDispatcher()
    {
        var hops = new List<int>();
        var session = ViewportSession.Wrap(new GlRenderer())
            .WithSceneGraph()
            .WithSelection()
            .WithHostDispatcher(action => { hops.Add(1); action(); })
            .Build();
        var node = session.Scene!.AddNode(1, "node");
        node.AddShape(TriangleMesh(0f), null);
        session.Host.RegisterReference(Key, node.Id);
        int events = 0;
        session.Host.ReferenceChanged += _ => events++;

        node.SetPlacement(new NodePlacement(new System.Numerics.Vector3(1f, 0f, 0f),
            System.Numerics.Vector3.Zero, 1f));

        events.Should().BeGreaterThan(0, "the event fired");
        hops.Should().HaveCount(events, "every event hopped through the dispatcher");
        session.Dispose();
    }

    // ---- input ----

    [Fact]
    public void Host_Rebind_ReplacesTheActionsBindings()
    {
        using var session = NewSession(out _, out _);
        int revision = session.Input.Revision;
        session.Host.Rebind(ViewportAction.Reframe,
            new ViewportBinding(ViewportKey.K, ViewportMouseButton.None, ViewportModifiers.None));
        Drain(session);

        session.Input.Revision.Should().BeGreaterThan(revision, "a rebind bumps the revision for hotkey text");
        ViewportKeyNames.ActionKeys(session.Input, ViewportAction.Reframe).Should().Be("K");
        session.Host.GetBindings()[ViewportAction.Reframe].Should().ContainSingle()
            .Which.Key.Should().Be(ViewportKey.K);
        session.Input.Bindings(ViewportAction.Reframe).Should().NotContain(b => b.Key == ViewportKey.Home);

        var state = new ViewportInputState();
        state.KeyDown(ViewportKey.K);
        session.Input.WasTriggered(ViewportAction.Reframe, state).Should().BeTrue();
    }

    [Fact]
    public void Host_Unbind_ClearsTheAction()
    {
        using var session = NewSession(out _, out _);
        session.Host.Unbind(ViewportAction.Reframe);
        Drain(session);

        session.Host.GetBindings().Should().NotContainKey(ViewportAction.Reframe);
        session.Input.Bindings(ViewportAction.Reframe).Should().BeEmpty();
    }

    [Fact]
    public void Host_SaveAndLoadBindings_RoundTrips()
    {
        using var session = NewSession(out _, out _);
        session.Host.Rebind(ViewportAction.Reframe,
            new ViewportBinding(ViewportKey.K, ViewportMouseButton.None, ViewportModifiers.None));
        Drain(session);
        using var file = new MemoryStream();
        session.Host.SaveBindings(file);
        Drain(session, frames: 2);   // the save is a queued command too

        using var other = NewSession(out _, out _);
        file.Position = 0;
        other.Host.LoadBindings(file);
        Drain(other);

        other.Input.Bindings(ViewportAction.Reframe).Should().ContainSingle()
            .Which.Key.Should().Be(ViewportKey.K);
    }
}
