using System;
using System.IO;
using System.Linq;
using System.Text;
using FluentAssertions;
using OpenTK.Mathematics;
using SkyRender.Viewport;
using SkyRender.Viewport.Debug;
using SkyRender.Viewport.Input;
using SkyRender.Viewport.Scene;
using SkyRender.Viewport.Session;
using Xunit;

namespace SkyRender.Tests;

/// <summary>The viewport session's contracts: builder validation, the input map's semantics,
/// the scene graph's write-through to the renderer's mesh primitives, and the command queue.
/// All without a GL context — the session is a facade over list manipulation and plain state
/// until Render runs.</summary>
public class ViewportSessionTests
{
    private static ViewportSession NewSession() => ViewportSession.Wrap(new GlRenderer())
        .WithSceneGraph()
        .WithDebugDraw()
        .Build();

    // ---- builder ----

    [Fact]
    public void Build_WithDefaults_IsAPurePassThrough()
    {
        using var session = ViewportSession.Wrap(new GlRenderer()).Build();
        session.Scene.Should().BeNull();
        session.Debug.Should().BeNull();
        session.NavigationMode.Should().Be(NavigationMode.Orbit);
        session.Camera.Should().NotBeNull();
        session.Input.Bindings(ViewportAction.FlyForward).Should().Contain(b => b.Key == ViewportKey.W);
    }

    [Fact]
    public void Build_WithSceneGraphAndDebugDraw_CreatesThem()
    {
        using var session = NewSession();
        session.Scene.Should().NotBeNull();
        session.Debug.Should().NotBeNull();
    }

    [Fact]
    public void NavigationMode_SwitchKeepsTheViewState()
    {
        using var session = NewSession();
        var camera = session.Camera;
        camera.Target = new Vector3(10f, 20f, 30f);
        camera.Azimuth = 45f;
        camera.Distance = 500f;
        var eye = camera.GetEyePosition();

        session.NavigationMode = NavigationMode.FirstPerson;

        // The eye and the view direction survive the switch; the orbit target does not (a
        // first-person camera has none — its eye sits on the target).
        session.NavigationMode.Should().Be(NavigationMode.FirstPerson);
        camera.GetEyePosition().Should().Be(eye);
        camera.Azimuth.Should().Be(45f);

        session.NavigationMode = NavigationMode.Orbit;
        camera.GetEyePosition().Should().Be(eye);
        camera.Azimuth.Should().Be(45f);
    }

    // ---- input ----

    [Fact]
    public void InputMap_HeldKey_IsActiveButDoesNotRetrigger()
    {
        var state = new ViewportInputState();
        var map = InputMap.Defaults();

        state.KeyDown(ViewportKey.W);
        map.IsActive(ViewportAction.FlyForward, state).Should().BeTrue();
        map.WasTriggered(ViewportAction.FlyForward, state).Should().BeTrue();

        state.EndFrame();
        // The OS auto-repeat fires KeyDown again while the key is held: still active, no re-trigger.
        state.KeyDown(ViewportKey.W);
        map.IsActive(ViewportAction.FlyForward, state).Should().BeTrue();
        map.WasTriggered(ViewportAction.FlyForward, state).Should().BeFalse();
    }

    [Fact]
    public void InputMap_Reframe_TriggersOncePerPress()
    {
        var state = new ViewportInputState();
        var map = InputMap.Defaults();

        state.KeyDown(ViewportKey.Home);
        map.WasTriggered(ViewportAction.Reframe, state).Should().BeTrue();
        state.EndFrame();

        state.KeyUp(ViewportKey.Home);
        state.EndFrame();
        map.WasTriggered(ViewportAction.Reframe, state).Should().BeFalse();

        state.KeyDown(ViewportKey.Home);
        map.WasTriggered(ViewportAction.Reframe, state).Should().BeTrue();
    }

    [Fact]
    public void InputMap_ModifierBindings_DoNotInterfere()
    {
        var state = new ViewportInputState();
        var map = InputMap.Defaults();

        // Plain left-drag: orbit, never area selection.
        state.ButtonDown(ViewportMouseButton.Left);
        map.IsActive(ViewportAction.Orbit, state).Should().BeTrue();
        map.IsActive(ViewportAction.SelectArea, state).Should().BeFalse();

        // Ctrl+left-drag: area selection wins over the unmodified orbit binding.
        state.KeyDown(ViewportKey.LeftControl);
        map.IsActive(ViewportAction.Orbit, state).Should().BeFalse();
        map.IsActive(ViewportAction.SelectArea, state).Should().BeTrue();

        // Ctrl+Shift+left-drag: still area selection — no Ctrl+Shift binding exists, so the
        // most specific match (Ctrl) keeps handling the input.
        state.KeyDown(ViewportKey.LeftShift);
        map.IsActive(ViewportAction.Orbit, state).Should().BeFalse();
        map.IsActive(ViewportAction.SelectArea, state).Should().BeTrue();
    }

    [Fact]
    public void InputMap_UnmodifiedBinding_IsTheFallbackForAnyModifiers()
    {
        var state = new ViewportInputState();
        var map = InputMap.Defaults();

        // W with Alt held: no Alt+W binding exists, so the unmodified binding is the fallback.
        state.KeyDown(ViewportKey.W);
        state.KeyDown(ViewportKey.LeftAlt);
        map.IsActive(ViewportAction.FlyForward, state).Should().BeTrue();

        // W with Ctrl held: the specific Ctrl+W binding takes over.
        state.KeyUp(ViewportKey.LeftAlt);
        state.KeyDown(ViewportKey.LeftControl);
        map.IsActive(ViewportAction.CycleNavmeshDrawMode, state).Should().BeTrue();
        map.IsActive(ViewportAction.FlyForward, state).Should().BeFalse();

        // A Shift-specific binding does not fire without Shift.
        state.KeyUp(ViewportKey.LeftControl);
        map.IsActive(ViewportAction.FlyFast, state).Should().BeFalse();
        state.KeyDown(ViewportKey.LeftShift);
        map.IsActive(ViewportAction.FlyFast, state).Should().BeTrue();
    }

    [Fact]
    public void InputMap_MostSpecificModifierSetWins()
    {
        var map = new InputMap();
        map.Bind(ViewportAction.Select, ViewportKey.F);
        map.Bind(ViewportAction.Reframe, ViewportKey.F, ViewportModifiers.Shift);
        map.Bind(ViewportAction.Zoom, ViewportKey.F, ViewportModifiers.Shift | ViewportModifiers.Control);

        var state = new ViewportInputState();

        // F alone: the unmodified binding.
        state.KeyDown(ViewportKey.F);
        map.IsActive(ViewportAction.Select, state).Should().BeTrue();
        map.IsActive(ViewportAction.Reframe, state).Should().BeFalse();
        map.IsActive(ViewportAction.Zoom, state).Should().BeFalse();

        // F+Ctrl: still the unmodified binding — Shift is not held, so the Shift bindings
        // do not match and the fallback handles any modifier combination.
        state.KeyDown(ViewportKey.LeftControl);
        map.IsActive(ViewportAction.Select, state).Should().BeTrue();
        map.IsActive(ViewportAction.Reframe, state).Should().BeFalse();
        map.IsActive(ViewportAction.Zoom, state).Should().BeFalse();

        // F+Shift: the Shift binding takes over.
        state.KeyUp(ViewportKey.LeftControl);
        state.KeyDown(ViewportKey.LeftShift);
        map.IsActive(ViewportAction.Select, state).Should().BeFalse();
        map.IsActive(ViewportAction.Reframe, state).Should().BeTrue();
        map.IsActive(ViewportAction.Zoom, state).Should().BeFalse();

        // F+Shift+Ctrl: the Shift+Ctrl binding is the most specific match.
        state.KeyDown(ViewportKey.LeftControl);
        map.IsActive(ViewportAction.Select, state).Should().BeFalse();
        map.IsActive(ViewportAction.Reframe, state).Should().BeFalse();
        map.IsActive(ViewportAction.Zoom, state).Should().BeTrue();
    }

    [Fact]
    public void InputState_DragStart_TracksWhereTheDragBegan()
    {
        var state = new ViewportInputState();
        state.PointerMove(100f, 200f);
        state.ButtonDown(ViewportMouseButton.Left);
        state.PointerMove(150f, 260f);
        state.PointerMove(180f, 300f);

        state.IsDragging(ViewportMouseButton.Left).Should().BeTrue();
        state.DragStart(ViewportMouseButton.Left).Should().Be((100f, 200f));
        state.MouseX.Should().Be(180f);
        state.MouseY.Should().Be(300f);

        // The drag start survives EndFrame (it spans frames) and clears on release.
        state.EndFrame();
        state.DragStart(ViewportMouseButton.Left).Should().Be((100f, 200f));
        state.ButtonUp(ViewportMouseButton.Left);
        state.IsDragging(ViewportMouseButton.Left).Should().BeFalse();
    }

    [Fact]
    public void ApplyInput_RebindsActions()
    {
        using var session = NewSession();
        session.ApplyInput(new InputOptions()
            .Unbind(ViewportAction.FlyForward, ViewportKey.W)
            .Bind(ViewportAction.FlyForward, ViewportKey.Up));

        var state = new ViewportInputState();
        state.KeyDown(ViewportKey.W);
        session.Input.IsActive(ViewportAction.FlyForward, state).Should().BeFalse();
        state.KeyUp(ViewportKey.W);
        state.KeyDown(ViewportKey.Up);
        session.Input.IsActive(ViewportAction.FlyForward, state).Should().BeTrue();
    }

    [Fact]
    public void Update_DrainsPostedCommandsAndRecordsTriggers()
    {
        using var session = NewSession();
        int ran = 0;
        session.Post(_ => ran++);

        session.Update(1f / 60f, 800, 600);
        ran.Should().Be(1);

        session.InputState.KeyDown(ViewportKey.Home);
        session.Update(1f / 60f, 800, 600);
        session.ConsumeTrigger(ViewportAction.Reframe).Should().BeTrue();
        session.ConsumeTrigger(ViewportAction.Reframe).Should().BeFalse();
    }

    // ---- scene graph ----

    [Fact]
    public void SceneGraph_TransformWritesThroughToMeshes()
    {
        using var session = NewSession();
        var graph = session.Scene!;
        var mesh = new GlMesh();
        session.Renderer.AddMesh(mesh);
        var node = graph.AddNode(1, "chest");
        node.AddShape(mesh, "Body");

        var transform = Matrix4.CreateTranslation(5f, 6f, 7f);
        node.Transform = transform;

        mesh.ModelTransform.Should().Be(transform);
    }

    [Fact]
    public void SceneGraph_VisibilityWritesThroughToMeshes()
    {
        using var session = NewSession();
        var mesh = new GlMesh();
        session.Renderer.AddMesh(mesh);
        var node = session.Scene!.AddNode(1, "chest");
        node.AddShape(mesh, null);

        node.Visible = false;
        mesh.IsHiddenByHost.Should().BeTrue();
        node.Visible = true;
        mesh.IsHiddenByHost.Should().BeFalse();
    }

    [Fact]
    public void SceneNode_AddShape_KeepsTheInstallerTransform()
    {
        using var session = NewSession();
        var mesh = new GlMesh { ModelTransform = Matrix4.CreateTranslation(1f, 2f, 3f) };
        var node = session.Scene!.AddNode(1, "chest");
        node.AddShape(mesh, null);

        mesh.ModelTransform.Should().Be(Matrix4.CreateTranslation(1f, 2f, 3f));
    }

    [Fact]
    public void SceneGraph_RemoveNode_DetachesItsMeshes()
    {
        using var session = NewSession();
        var renderer = session.Renderer;
        var mesh = new GlMesh();
        renderer.AddMesh(mesh);
        var node = session.Scene!.AddNode(1, "chest");
        node.AddShape(mesh, null);

        graphRemove(session, 1).Should().BeTrue();
        renderer.Meshes.Should().BeEmpty();
        session.Scene.Find(1).Should().BeNull();

        static bool graphRemove(ViewportSession s, ulong id) => s.Scene!.RemoveNode(id);
    }

    [Fact]
    public void SceneGraph_DuplicateIdThrowsAndUnknownRemoveReturnsFalse()
    {
        using var session = NewSession();
        session.Scene!.AddNode(1, "a");
        var act = () => session.Scene.AddNode(1, "b");
        act.Should().Throw<ArgumentException>();
        session.Scene.RemoveNode(99).Should().BeFalse();
    }

    [Fact]
    public void SceneGraph_RaisesChangeEvents()
    {
        using var session = NewSession();
        NodeChangeKind? seen = null;
        session.NodeChanged += args => seen = args.Kind;

        var node = session.Scene!.AddNode(1, "a");
        seen.Should().Be(NodeChangeKind.Added);

        node.Transform = Matrix4.CreateTranslation(1f, 0, 0);
        seen.Should().Be(NodeChangeKind.TransformChanged);

        node.Visible = false;
        seen.Should().Be(NodeChangeKind.VisibilityChanged);

        session.Scene.RemoveNode(1);
        seen.Should().Be(NodeChangeKind.Removed);
    }

    // ---- view options ----

    [Fact]
    public void ViewOptions_ApplyOnChange_Only()
    {
        using var session = NewSession();
        var renderer = session.Renderer;
        // The session's default (shadows on) differs from the renderer's default (off): the
        // first frame applies it.
        renderer.EnableShadows.Should().BeFalse();

        var mesh = new GlMesh { ShowWireframe = true };
        renderer.AddMesh(mesh);

        session.ApplyView(options => options with { Wireframe = true });
        session.Update(1f / 60f, 800, 600);
        renderer.EnableShadows.Should().BeTrue();     // applied with the change
        mesh.ShowWireframe.Should().BeTrue();

        session.ApplyView(options => options with { Wireframe = false });
        session.Update(1f / 60f, 800, 600);
        mesh.ShowWireframe.Should().BeFalse();

        // No option changed: a host's per-mesh wireframe survives the frame.
        var other = new GlMesh { ShowWireframe = true };
        renderer.AddMesh(other);
        session.Update(1f / 60f, 800, 600);
        other.ShowWireframe.Should().BeTrue();
    }

    [Fact]
    public void ApplyView_SwapsTheOptionsRecord()
    {
        using var session = NewSession();
        session.ApplyView(options => options with { Bloom = false, ToneMapping = true });
        session.Options.Bloom.Should().BeFalse();
        session.Options.ToneMapping.Should().BeTrue();
        session.Options.Shadows.Should().BeTrue("the with expression keeps the untouched options");

        session.Update(1f / 60f, 800, 600);
        session.Renderer.EnableBloom.Should().BeFalse();
        session.Renderer.EnableToneMapping.Should().BeTrue();

        session.ApplyView(new ViewOptions());
        session.Options.Bloom.Should().BeTrue();
    }

    // ---- binding persistence ----

    [Fact]
    public void InputMap_SaveAndLoadBindings_RoundTrips()
    {
        var map = InputMap.Defaults();
        using var file = new MemoryStream();
        map.SaveBindings(file);

        var reloaded = InputMap.Defaults();
        reloaded.Bind(ViewportAction.Reframe, ViewportKey.K);   // a change the file must overwrite
        file.Position = 0;
        reloaded.LoadBindings(file);

        foreach (ViewportAction action in Enum.GetValues<ViewportAction>())
        {
            if (action == ViewportAction.None) continue;
            reloaded.Bindings(action).Should().Equal(map.Bindings(action),
                $"the file carries {action}'s bindings exactly");
        }
    }

    [Fact]
    public void InputMap_LoadBindings_SkipsUnknownEntries()
    {
        var map = new InputMap();
        var text = "Reframe=K\nNotAnAction=K\nReframe=NotAKey\nToggleWater=J+Ctrl\n";
        using var file = new MemoryStream(Encoding.UTF8.GetBytes(text));

        map.LoadBindings(file);

        map.Bindings(ViewportAction.Reframe).Should().ContainSingle()
            .Which.Key.Should().Be(ViewportKey.K);
        map.Bindings(ViewportAction.ToggleWater).Should().ContainSingle()
            .Which.Modifiers.Should().Be(ViewportModifiers.Control);
    }

    [Fact]
    public void InputMap_LoadBindings_RebindsAnAction()
    {
        // A file that rebinds Reframe to K replaces the Home binding: LoadBindings starts
        // from an empty map, so the file is the whole truth.
        var map = InputMap.Defaults();
        using var file = new MemoryStream(Encoding.UTF8.GetBytes("Reframe=K\n"));

        map.LoadBindings(file);

        map.Bindings(ViewportAction.Reframe).Should().ContainSingle()
            .Which.Key.Should().Be(ViewportKey.K);
        var state = new ViewportInputState();
        state.KeyDown(ViewportKey.K);
        map.WasTriggered(ViewportAction.Reframe, state).Should().BeTrue();
        state.KeyUp(ViewportKey.K);
        state.EndFrame();
        state.KeyDown(ViewportKey.Home);
        map.WasTriggered(ViewportAction.Reframe, state).Should().BeFalse();
    }

    // ---- debug draw helpers ----

    [Fact]
    public void DebugDraw_WireBox_DrawsOneTwelveEdgeShape()
    {
        var debug = new DebugDraw();
        var rotation = System.Numerics.Quaternion.CreateFromAxisAngle(System.Numerics.Vector3.UnitZ, MathF.PI / 2f);

        debug.WireBox(new Vector3(1f, 2f, 3f), new Vector3(1f, 2f, 4f), rotation);

        debug.ShapeCount.Should().Be(1);
        debug.Clear();
        debug.ShapeCount.Should().Be(0);
    }

    [Fact]
    public void DebugDraw_Arrow_DrawsShaftAndHead()
    {
        var debug = new DebugDraw();

        debug.Arrow(Vector3.Zero, new Vector3(0f, 0f, 10f));

        debug.ShapeCount.Should().Be(2, "a tube shaft and a cone head");
    }
}
