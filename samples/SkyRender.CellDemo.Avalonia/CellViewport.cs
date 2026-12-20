using System.Diagnostics;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using ImGuiNET;
using Mutagen.Bethesda.Plugins;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using SkyRender.Avalonia;
using SkyRender.Viewport.Host;
using SkyRender.Viewport.Input;
using SkyRender.Viewport.Landscape;
using SkyRender.Viewport.Scene;
using SkyRender.Viewport.Session;
using SkyRender.World;

namespace SkyRender.CellDemo.Avalonia;

using NVector2 = System.Numerics.Vector2;
using NVector4 = System.Numerics.Vector4;

/// <summary>
/// The 3D view: <see cref="SkyRenderGlControl"/> rendering a cell (or, with
/// <c>--stream</c>, a streamed neighbourhood of cells) through the same
/// <see cref="GlRenderer"/> the WPF demo uses, driven by a <see cref="ViewportSession"/>.
///
/// <para>The control is only the GL surface and the event pump: it forwards raw input to the
/// session's input sink, and the session's input map and camera controller decide what the
/// keys and buttons mean (left-drag orbits, right-drag looks, the wheel zooms, W A S D Q E
/// fly, Home re-frames — all bindings, none of them hardcoded here).</para>
///
/// <para>The GL context is Avalonia's (its version is the platform's choice — the renderer
/// feature-detects, so a 3.3 context draws everything through the per-mesh path). Frames are
/// requested continuously; the scene install is budgeted per frame so the window keeps
/// responding while a large exterior goes in.</para>
/// </summary>
internal sealed class CellViewport : SkyRenderGlControl
{
    private const double InstallBudgetMs = 8;

    /// <summary>Everything the viewport needs, built once the game data is open (worker thread).</summary>
    public sealed class Session
    {
        public required GameData Game { get; init; }
        public required AssetCache Assets { get; init; }
        public required GameAssetResolver Resolver { get; init; }
        public required SceneLoader Loader { get; init; }
        public required CellLog Log { get; init; }
        public required (CellEntry Cell, WorldEntry? World) Start { get; init; }
        public bool Stream { get; init; }
        public int StreamRadius { get; init; } = 2;
        /// <summary>Where to point the camera instead of the cell's start view (a teleport
        /// navigation's door position, in Skyrim units, Z up). Applied once, after the cell's
        /// own framing.</summary>
        public System.Numerics.Vector3? Focus { get; init; }
    }

    private readonly Session _session;
    private readonly StartupOptions _options = StartupOptions.Current;

    private GlRenderer? _renderer;
    private ViewportSession? _viewport;
    private GlScene? _scene;
    private CellStreamer? _streamer;
    private PreparedScene? _pending;
    private readonly Lock _pendingLock = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly ImGuiRenderer _imgui = new();
    private bool _customEyeUsed;
    private bool _streamCameraFramed;
    private int _settleFrames;
    private bool _shotSaved;
    private bool _exitRequested;
    private double _orbitRemaining;
    private long _lastOverlay;    private int _flickerCaptured;
    private byte[]? _flickerPrev;

    /// <summary>Status text for the window's overlay (posted on the UI thread).</summary>
    public event Action<string>? Overlay;

    /// <summary>The viewport session is built (GL thread): the host can read its keybinds,
    /// subscribe to its events and so on.</summary>
    public event Action<SkyRender.Viewport.Session.ViewportSession>? SessionReady;

    public CellViewport(Session session)
    {
        _session = session;
        if (_options.Orbit is { } seconds) _orbitRemaining = seconds;
    }

    protected override void OnGlInitialized()
    {
        _session.Log.LogMessage($"GL version: {GlVersionString}, GLSL: {GL.GetString(StringName.ShadingLanguageVersion)}");
        _renderer = new GlRenderer();
        try { _renderer.Initialize(ModuleResourceLocator.ShaderDirectory); }
        catch (Exception ex)
        {
            _session.Log.LogError("Could not initialize the OpenGL renderer", ex);
            Dispatcher.UIThread.Post(() => Overlay?.Invoke("Could not initialize OpenGL: " + ex.Message));
            _renderer.Dispose();
            _renderer = null;
            return;
        }

        // The session owns the input mapping and the navigation; the control only forwards
        // events. The scene graph tracks what the cells install; debug draw stays available
        // for probes. The host dispatcher marshals the session's host events to the UI
        // thread, so the window can log them straight away.
        _viewport = ViewportSession.Wrap(_renderer)
            .WithSceneGraph()
            .WithHostDispatcher(action => Dispatcher.UIThread.Post(action))
            .WithSelection(options => options with
            {

            })
            .WithDebugDraw(options => options with
            {

            })
            .WithInput(options => options with
            {

            })
            .WithViewOptions(options => options with
            {
                ShowDisabledRefs = true,
                ShowEditorMarkers = true,
                // The demo is also the animation preview: play each NIF-animated model's
                // first clip as it installs (the library default is the game-accurate
                // rest pose).
                PlayNifAnimations = true
            })
            .Build();

        InputSink = _viewport;
        _viewport.TeleportMarkerActivated += link => TeleportActivated?.Invoke(link);
        SessionReady?.Invoke(_viewport);

        // The bounds boxes (effect-only references' pick handles) and the room bounds
        // (placed RoomMarker / PortalMarker boxes) are drawn as wireframe outlines by these
        // overlays — their meshes are CPU-only pick volumes the renderer never draws.
        // Registered FIRST: the session's debug overlay is in the list already, and its
        // surface pass clears the depth buffer (gizmos draw over everything), so the
        // depth-tested bounds overlay after it would find no scene depth left and every box
        // would draw through the world the moment a selection shows the gizmo. First in the
        // list, the scene's depth buffer is still intact. (The room bounds draw over the
        // scene by design — their boxes sit inside walls — but staying ahead of the debug
        // pass costs nothing.)
        _renderer.Overlays.Insert(0, new EffectBoundsOverlay(_viewport));
        _renderer.Overlays.Insert(1, new RoomBoundsOverlay(_viewport));

        // The debounced flowmap refresh paints into the texture the water mesh samples.
        // The texture manager belongs to whichever install path is live (the single-cell
        // scene or the streamer), so resolve it at upload time.
        _viewport.FlowmapUploader = (handle, bgra, w, h) =>
            (_streamer?.Textures ?? _scene?.Textures)?.UploadPixelsInto(handle, bgra, w, h);

        // A landscape edit re-uploads the cell's terrain quadrants (heights and paint
        // weights) and re-places the cell's grass, which grows by height, slope and paint.
        // The record write-back: the cell's LAND override in the patch plugin.
        _viewport.LandscapeChanged += cell =>
        {
            if (_scene is { } scene && _viewport.Landscape.Entries.Any(e => e.Cell == cell))
                scene.RefreshLandscape(cell);
            else
                _streamer?.RefreshLandscape(cell.GridX, cell.GridY);
            _session.Loader.LandWriter.Sync(cell);
        };

        // Dear ImGui: the landscape tool's in-viewport window. Initialized with the scene's
        // context current; rendered after the scene each frame; the input handlers below
        // feed it before the session's sink and keep captured events away from it.
        _imgui.Init();

        // Both install paths (the single-cell scene swapped in OnGlFrame and the streamer)
        // register their placed references through RegisterReference, so the host API can
        // address them and the selection events can name what was picked.
        if (_session.Stream && _session.Start.World is { } world)
        {
            _streamer = new CellStreamer(_renderer, _session.Game, _session.Assets, _session.Resolver,
                _session.Log, _session.Loader, world, _session.StreamRadius, _viewport.Scene,
                referenceInstalled: RegisterReference, landscape: _viewport.Landscape);
            _streamer.Start(_session.Start.Cell);
        }
        else
        {
            var (cell, startWorld) = _session.Start;
            var generation = 0;
            Task.Run(() =>
            {
                try
                {
                    var prepared = _session.Loader.Prepare(cell, startWorld, ring: _options.Ring, lod: _options.Lod,
                        generation, progress: _ => { }, CancellationToken.None);
                    lock (_pendingLock) _pending = prepared;
                }
                catch (Exception ex) { _session.Log.LogError("Could not prepare the scene", ex); }
            });
        }
    }

    /// <summary>Raised when the user clicks an incoming-teleport marker (on the GL thread);
    /// the host navigates to the link's cell. Only fires while the editor markers are shown,
    /// which is when the markers are pickable.</summary>
    public event Action<SkyRender.Viewport.Scene.TeleportLink>? TeleportActivated;

    /// <summary>Every placed reference the cells install registers under its FormKey, so the
    /// host API can address it ("Skyrim.esm:0x0A7AE0" → node) and the selection events can
    /// name what was picked. Both install paths (the single-cell scene swapped in
    /// <see cref="OnGlFrame"/> and the streamer) go through this — without it every pick
    /// resolves to zero references and the host API sees an empty selection.</summary>
    private void RegisterReference(SceneNode node, FormKey? key)
    {
        if (_viewport is not { } viewport || key is not { } k) return;
        viewport.Host.RegisterReference(new RecordKey(k.ModKey.FileName, k.ID), node.Id);
    }

    protected override void OnGlVersionUnsupported(string message)
    {
        _session.Log.LogError(message, new NotSupportedException(message));
        Dispatcher.UIThread.Post(() => Overlay?.Invoke(message));
    }

    protected override void OnRenderError(Exception exception)
    {
        _session.Log.LogError("Render failed", exception);
    }

    protected override void OnGlFrame(float dt)
    {
        if (_renderer is null || _viewport is null) return;
        var viewport = _viewport;
        var camera = viewport.Camera;

        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        int width = Math.Max(1, (int)(Bounds.Width * scaling));
        int height = Math.Max(1, (int)(Bounds.Height * scaling));

        // A prepared scene is swapped in here, on the GL thread: the old scene's meshes and
        // textures are freed before the new one starts installing.
        PreparedScene? pending;
        lock (_pendingLock) { pending = _pending; _pending = null; }
        if (pending is { } ready)
        {
            _scene?.Dispose();
            _scene = new GlScene(_renderer, _session.Assets, _session.Resolver, _session.Log, ready,
                graph: _viewport.Scene, playNifAnimations: _viewport.Options.PlayNifAnimations,
                referenceInstalled: RegisterReference, landscape: _viewport.Landscape);
            FrameCamera(ready.Data);
            SyncOptions(ready.Data);
            if (_options.Shot is not null || _options.Exit || _orbitRemaining > 0) _settleFrames = 20;
        }

        viewport.Update(dt, width, height);

        // Home: re-frame the cell the camera is in (what Reframe means is the host's decision).
        if (viewport.ConsumeTrigger(ViewportAction.Reframe))
        {
            if (_scene is { } scene) FrameCamera(scene.Scene.Data);
            else if (_streamer?.CenterData is { } data) FrameCamera(data);
        }

        var eye = camera.GetEyePosition();
        if (_streamer is { } streamer)
        {
            streamer.Update(CellStreamer.WorldEye(eye), InstallBudgetMs);
            if (!_streamCameraFramed && streamer.CenterData is { } centerData)
            {
                FrameCamera(centerData);
                SyncOptions(centerData);
                _streamCameraFramed = true;
                streamer.FollowCamera();
                if (_options.Shot is not null || _options.Exit || _orbitRemaining > 0) _settleFrames = 20;
            }
        }
        else if (_scene is { } scene)
        {
            scene.Step(InstallBudgetMs);
            scene.UpdateLights(eye);
            if (scene.Scene.Data.SunShadows)
            {
                // The sun's shadow map follows the view: centred on what the camera looks at,
                // wide enough for the view's near ground, capped so it keeps its detail.
                var radius = Math.Clamp(camera.Distance * 1.2f + 1500f, 2500f, 12000f);
                _renderer.ShadowBounds = (camera.Target, radius);
            }
        }

        // --orbit: turn the camera steadily about its target.
        if (_orbitRemaining > 0)
        {
            camera.Azimuth += _options.OrbitSpeed * dt;
            _orbitRemaining -= dt;
        }

        viewport.Render(width, height);

        // The in-viewport tool UI: ImGui over the scene, in the same context. Display size
        // and mouse are DIPs; the framebuffer scale is the render scaling.
        _imgui.NewFrame(dt, (float)Bounds.Width, (float)Bounds.Height, (float)scaling);
        LandscapeWindow();
        _imgui.Render();

        OverlayTick();
        FlickerProbe(width, height);
        ShotAndExit(width, height);
    }

    /// <summary>Syncs the session's view options with what the scene (or the streamer's
    /// environment application) set up, so the session stays authoritative without fighting
    /// the scene install.</summary>
    private void SyncOptions(SceneData data)
    {
        _viewport!.ApplyView(options => options with
        {
            Shadows = data.SunShadows,
            FrustumCulling = !_options.NoCull,
            MultiDrawIndirect = !_options.NoMdi,
        });
        // Interiors are walked at a quarter of the exterior speed.
        _viewport.FlySpeed = data.Interior ? 400f : 1500f;
    }

    // ---- input: ImGui first, the session's sink second ----
    // ImGui's capture flags reflect the last frame's layout, so a drag that started in the
    // viewport must keep reaching the sink even when the pointer crosses an ImGui window:
    // _sinkDragging pins the routing from press to release.

    private bool _sinkDragging;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        _imgui.ForwardKey(e.Key, down: true);
        if (_imgui.WantCaptureKeyboard) { e.Handled = true; return; }
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        _imgui.ForwardKey(e.Key, down: false);
        if (_imgui.WantCaptureKeyboard) { e.Handled = true; return; }
        base.OnKeyUp(e);
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        // ImGui's InputText draws from character events, not key events: without these the
        // tool window's search box accepts Backspace and Enter but never types a letter.
        if (e.Text is { } text)
            foreach (var ch in text)
                _imgui.ForwardCharacter(ch);
        if (_imgui.WantCaptureKeyboard) { e.Handled = true; return; }
        base.OnTextInput(e);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        var p = e.GetPosition(this);
        _imgui.PointerMove((float)p.X, (float)p.Y);
        _imgui.MouseButton(point.Properties.IsLeftButtonPressed, point.Properties.IsMiddleButtonPressed,
            point.Properties.IsRightButtonPressed, down: true);
        if (_imgui.WantCaptureMouse && !_sinkDragging) { e.Handled = true; return; }
        _sinkDragging = true;
        base.OnPointerPressed(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        var p = e.GetPosition(this);
        _imgui.PointerMove((float)p.X, (float)p.Y);
        if (_imgui.WantCaptureMouse && !_sinkDragging) { e.Handled = true; return; }
        base.OnPointerMoved(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        _imgui.MouseButton(point.Properties.IsLeftButtonPressed, point.Properties.IsMiddleButtonPressed,
            point.Properties.IsRightButtonPressed, down: false);
        bool dragging = _sinkDragging;
        _sinkDragging = false;
        if (!dragging && _imgui.WantCaptureMouse) { e.Handled = true; return; }
        base.OnPointerReleased(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        _imgui.Wheel((float)e.Delta.X, (float)e.Delta.Y);
        if (_imgui.WantCaptureMouse) { e.Handled = true; return; }
        base.OnPointerWheelChanged(e);
    }

    /// <summary>The paint texture picker's state: every landscape texture (LTEX) in the load
    /// order, resolved once on first use, plus the search box's text. The dropdown lists the
    /// entries whose label matches the search. The base is not a choice: it is the quadrant's
    /// own base texture (the record's BTXT), and it shows wherever no layer covers.</summary>
    private readonly List<(string Label, TerrainTexture Texture)> _paintChoices = [];
    private string _paintSearch = "";
    private bool _paintChoicesLoaded;

    private void RefreshPaintChoices()
    {
        _paintChoicesLoaded = true;
        _paintChoices.Clear();
        _paintChoices.AddRange(_session.Game.LandscapeTextures
            .Select(ltex => (Label: ltex.EditorID ?? ltex.FormKey.ToString(),
                Texture: _session.Loader.LandscapeTexture(ltex.FormKey)))
            .OrderBy(c => c.Label, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The landscape tool's in-viewport window (Dear ImGui). Reads and writes the
    /// session's landscape tool directly — both run on the GL thread.</summary>
    private void LandscapeWindow()
    {
        if (_viewport is not { } viewport) return;
        var tool = viewport.LandscapeTool;
        ImGui.SetNextWindowSize(new NVector2(300, 0), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("Landscape")) { ImGui.End(); return; }

        // Tool buttons: the engaged one highlights. Paint/Erase arrive with the paint phase.
        void ToolButton(LandscapeToolKind kind, string label)
        {
            bool active = tool.Kind == kind;
            if (active) ImGui.PushStyleColor(ImGuiCol.Button, new NVector4(0.16f, 0.45f, 0.75f, 1f));
            if (ImGui.Button(label, new NVector2(52, 0))) tool.Kind = kind;
            if (active) ImGui.PopStyleColor();
            ImGui.SameLine();
        }
        ToolButton(LandscapeToolKind.None, "Off");
        ToolButton(LandscapeToolKind.Raise, "Raise");
        ToolButton(LandscapeToolKind.Lower, "Lower");
        ImGui.NewLine();
        ToolButton(LandscapeToolKind.Flatten, "Flatten");
        ToolButton(LandscapeToolKind.Drag, "Drag");
        ToolButton(LandscapeToolKind.Smooth, "Smooth");
        ImGui.NewLine();
        ToolButton(LandscapeToolKind.Paint, "Paint");
        ToolButton(LandscapeToolKind.Erase, "Erase");
        ToolButton(LandscapeToolKind.VertexPaint, "Color");
        ToolButton(LandscapeToolKind.WaterFlow, "Flow");
        ImGui.NewLine();

        // The paint target: every landscape texture (LTEX) in the load order, narrowed by
        // the search box. The base is not a choice — it shows wherever no layer covers; the
        // Erase tool with no texture selected strips every layer back to it.
        if (!_paintChoicesLoaded) RefreshPaintChoices();
        ImGui.InputText("Search", ref _paintSearch, 64);
        var search = _paintSearch.Trim();
        var matches = string.IsNullOrEmpty(search)
            ? _paintChoices
            : _paintChoices.Where(c => c.Label.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();
        int matchIndex = matches.FindIndex(c => ReferenceEquals(c.Texture, tool.PaintTexture));
        if (ImGui.Combo("Texture", ref matchIndex, matches.Select(c => c.Label).ToArray(), matches.Count)
            && matchIndex >= 0 && matchIndex < matches.Count)
            tool.PaintTexture = matches[matchIndex].Texture;
        if (tool.PaintTexture is { } painted)
            ImGui.TextDisabled(painted.DiffusePath);
        else
            ImGui.TextDisabled("no texture: erase strips every layer");

        ImGui.Separator();
        float radius = tool.Radius;
        if (ImGui.SliderFloat("Radius", ref radius, 32f, 4096f, "%.0f", ImGuiSliderFlags.Logarithmic))
            tool.Radius = radius;
        float strength = tool.Strength;
        if (ImGui.SliderFloat("Strength", ref strength, 0.01f, 1f, "%.2f")) tool.Strength = strength;
        if (tool.Kind == LandscapeToolKind.Flatten)
        {
            float flatten = tool.FlattenHeight;
            if (ImGui.DragFloat("Flatten height", ref flatten, 5f)) tool.FlattenHeight = flatten;
            ImGui.SameLine();
            ImGui.TextDisabled("(sampled at stroke start)");
        }
        if (tool.Kind == LandscapeToolKind.VertexPaint)
        {
            var color = tool.VertexColor;
            if (ImGui.ColorEdit3("Colour", ref color)) tool.VertexColor = color;
        }
        if (tool.Kind == LandscapeToolKind.WaterFlow)
        {
            int mode = (int)tool.FlowMode;
            if (ImGui.Combo("Paints", ref mode, ["Direction", "Speed", "Scale"], 3))
                tool.FlowMode = (WaterFlowBrushMode)mode;
            if (tool.FlowMode == WaterFlowBrushMode.Direction)
            {
                ImGui.TextDisabled("Drag across the water to set the flow direction:");
                ImGui.TextDisabled("the drag's movement is the direction it flows.");
            }
            if (tool.FlowMode == WaterFlowBrushMode.Speed)
            {
                float speed = tool.FlowSpeed;
                if (ImGui.SliderFloat("Speed", ref speed, 0f, 1f, "%.2f")) tool.FlowSpeed = speed;
            }
            if (tool.FlowMode == WaterFlowBrushMode.Scale)
            {
                float scale = tool.FlowScale;
                if (ImGui.SliderFloat("Scale", ref scale, 0f, 1f, "%.2f")) tool.FlowScale = scale;
            }
            if (ImGui.Button("Export flowmaps"))
            {
                int exported = 0;
                foreach (var w in _viewport.Landscape.WaterEntries)
                {
                    if (w.Surface.Flowmap is not { } map || w.Surface.FlowmapMod is not { } mod) continue;
                    int gx = (int)MathF.Floor((w.Surface.X0 + w.Surface.X1) * 0.5f / 4096f);
                    int gy = (int)MathF.Floor((w.Surface.Y0 + w.Surface.Y1) * 0.5f / 4096f);
                    var dir = System.IO.Path.Combine(AppContext.BaseDirectory, "Textures", "Water", mod);
                    System.IO.Directory.CreateDirectory(dir);
                    SkyRender.CellCore.FlowmapDds.Write(System.IO.Path.Combine(dir, $"Flow.{gx}.{gy}.dds"), map);
                    exported++;
                }
                _session.Log.LogMessage($"Exported {exported} flowmap(s) to {AppContext.BaseDirectory}\\Textures\\Water");
            }
            ImGui.SameLine();
            ImGui.TextDisabled("(next to the demo exe)");
        }

        ImGui.Separator();
        if (tool.Cursor is { } cursor)
        {
            int gx = (int)MathF.Floor(cursor.X / 4096f), gy = (int)MathF.Floor(cursor.Y / 4096f);
            ImGui.Text($"Cursor: cell ({gx}, {gy})  z {cursor.Z:F0}");
        }
        else ImGui.TextDisabled("Cursor: off terrain");
        if (tool.StrokeActive) ImGui.TextColored(new NVector4(0.3f, 0.9f, 0.4f, 1f), "Sculpting…");
        ImGui.TextDisabled("Left-drag on terrain to sculpt. [-] [+] radius.");
        ImGui.End();
    }

    protected override void OnGlDeinitialized()
    {
        _imgui.Dispose();
        _viewport?.Dispose();
        _viewport = null;
        _streamer?.Dispose();
        _streamer = null;
        _scene?.Dispose();
        _scene = null;
        _renderer?.Dispose();
        _renderer = null;
    }

    // ---- scene install / camera ----

    private void FrameCamera(SceneData data)
    {
        var camera = _viewport!.Camera;
        var c = data.Camera;
        camera.Target = ReferencePlacement.ToMeshSpace(c.Target);
        camera.Azimuth = c.Azimuth;
        camera.Elevation = c.Elevation;
        camera.Distance = c.Distance;
        camera.FieldOfView = c.FieldOfView;
        camera.MinDistance = 1f;
        camera.MaxDistance = 400000f;
        // The game's near plane (fNearDistance 15); the far plane reaches the LOD when it is drawn.
        camera.NearPlane = data.Interior ? 5f : 15f;
        camera.FarPlane = data.Interior ? 60000f : _options.Lod ? SceneLoader.LodReach : 131072f;

        // A navigation focus (a teleport marker's door): look at the door from a moderate
        // distance instead of the cell's start view.
        if (_session.Focus is { } focus)
        {
            camera.Target = ReferencePlacement.ToMeshSpace(focus);
            camera.Distance = 300f;
            camera.Elevation = 25f;
        }

        // A scripted camera (--eye / --yaw / --pitch): only for the first cell.
        if (_options.Eye is { } eye && !_customEyeUsed)
        {
            _customEyeUsed = true;
            float yaw = MathHelper.DegreesToRadians(_options.Yaw), pitch = MathHelper.DegreesToRadians(_options.Pitch);
            var forward = new System.Numerics.Vector3(MathF.Sin(yaw) * MathF.Cos(pitch), MathF.Cos(yaw) * MathF.Cos(pitch), -MathF.Sin(pitch));
            const float d = 100f;
            var target = ReferencePlacement.ToMeshSpace(eye + forward * d);
            var offset = ReferencePlacement.ToMeshSpace(eye) - target;
            camera.Target = target;
            camera.Distance = d;
            camera.Elevation = Math.Clamp(MathHelper.RadiansToDegrees(MathF.Asin(offset.Y / d)), -89.5f, 89.5f);
            camera.Azimuth = MathHelper.RadiansToDegrees(MathF.Atan2(offset.X, offset.Z));
            if (_options.Fov is { } fov) camera.FieldOfView = fov;
        }
    }

    // ---- scripted runs: --shot / --exit ----

    private void ShotAndExit(int width, int height)
    {
        bool installed = _streamer is { } s ? s.CameraAreaInstalled : _scene is { Installed: true };
        if (!installed) return;
        if (_settleFrames > 0)
        {
            _settleFrames--;
            return;
        }
        if (_options.Shot is { } shot && !_shotSaved)
        {
            _shotSaved = true;
            var buf = new byte[width * height * 4];
            GL.ReadPixels(0, 0, width, height, PixelFormat.Rgba, PixelType.UnsignedByte, buf);
            PngWriter.SaveRgba(Path.GetFullPath(shot), buf, width, height);
            _session.Log.Info($"shot saved: {Path.GetFullPath(shot)} ({width}x{height})");
        }
        if (!_exitRequested && _options.Exit && (_shotSaved || _options.Shot is null) && _orbitRemaining <= 0
            && (_options.Flicker <= 0 || _flickerCaptured >= _options.Flicker))
        {
            _exitRequested = true;   // once
            Dispatcher.UIThread.Post(() => (TopLevel.GetTopLevel(this) as Window)?.Close());
        }
    }

    /// <summary>
    /// --flicker N: after the scene settles, diff each frame's framebuffer against the previous
    /// one and log the changed-pixel count next to the renderer's draw state. A static scene must
    /// report zero changed bytes on every frame after the first; a change with stable draw counts
    /// points at shader/state, a change with moving draw counts at visibility (culling, MDI).
    /// Runs before <see cref="ShotAndExit"/>, which waits for the capture to finish before exiting.
    /// </summary>
    private void FlickerProbe(int width, int height)
    {
        if (_options.Flicker <= 0 || _flickerCaptured >= _options.Flicker) return;
        bool installed = _streamer is { } s ? s.CameraAreaInstalled : _scene is { Installed: true };
        if (!installed || _settleFrames > 0) return;   // ShotAndExit consumes the settle frames

        var buf = new byte[width * height * 4];
        GL.ReadPixels(0, 0, width, height, PixelFormat.Rgba, PixelType.UnsignedByte, buf);
        var r = _renderer!;
        string row = $"flicker f{_flickerCaptured}: draws={r.DrawCallsMain} mdi={r.MdiBatchesLastFrame} " +
                     $"culled={r.CulledMain} meshes={r.Meshes.Count} shadowDraws={r.DrawCallsShadowSun} " +
                     $"pointShadowDraws={r.DrawCallsShadowPoint} cpu={r.LastRenderCpuMs:0.00}ms";
        if (_flickerPrev is { } prev && prev.Length == buf.Length)
        {
            int changed = 0, first = -1, maxDelta = 0;
            for (int i = 0; i < buf.Length; i++)
            {
                int d = Math.Abs(buf[i] - prev[i]);
                if (d == 0) continue;
                changed++;
                if (first < 0) first = i;
                if (d > maxDelta) maxDelta = d;
            }
            // firstByte/4 = pixel index; % (width*4) / 4 = column, / (width*4) = row (GL bottom-up).
            row += changed > 0
                ? $" changed={changed} firstPixel={first / 4} (col {first / 4 % width}, row {height - 1 - first / 4 / width}) maxDelta={maxDelta}"
                : " changed=0";
        }
        _session.Log.LogMessage(row);
        _flickerPrev = buf;
        _flickerCaptured++;
        if (_flickerCaptured >= _options.Flicker)
            _session.Log.LogMessage($"flicker probe done: {_flickerCaptured} frames");
    }

    private void OverlayTick()
    {
        if (_clock.ElapsedMilliseconds - _lastOverlay < 250) return;
        _lastOverlay = _clock.ElapsedMilliseconds;
        var r = _renderer!;
        string text;
        if (_streamer is { } streamer)
        {
            text = $"{streamer.CameraCellTitle}  |  streaming r{streamer.Radius}: {streamer.LoadedCount} loaded, {streamer.PendingCount} pending" +
                   $"  |  {r.Meshes.Count} meshes, {_viewport?.Scene?.Count ?? 0} nodes, {_viewport?.Selection?.Nodes.Count ?? 0} selected, {r.DrawCallsMain} draws, {r.MdiBatchesLastFrame} mdi batches, {r.LastRenderCpuMs:0.00} ms, {Fps:0} fps";
        }
        else
        {
            var title = _scene?.Scene.Data.Title ?? "loading...";
            text = $"{title}  |  {r.Meshes.Count} meshes, {_viewport?.Scene?.Count ?? 0} nodes, {_viewport?.Selection?.Nodes.Count ?? 0} selected, {r.DrawCallsMain} draws, {r.MdiBatchesLastFrame} mdi batches, {r.LastRenderCpuMs:0.00} ms, {Fps:0} fps";
        }
        var overlay = Overlay;
        if (overlay is not null) Dispatcher.UIThread.Post(() => overlay(text));
    }
}

