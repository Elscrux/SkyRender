using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Rendering;
using Avalonia.Threading;
using OpenTK;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using SkyRender;
using SkyRender.World;
using TK = OpenTK.Mathematics.Vector3;

namespace SkyRender.CellDemo.Avalonia;

/// <summary>
/// The 3D view: Avalonia's <see cref="OpenGlControlBase"/> rendering a cell (or, with
/// <c>--stream</c>, a streamed neighbourhood of cells) through the same
/// <see cref="GlRenderer"/> the WPF demo uses. Left-drag orbits, right-drag looks, the wheel
/// zooms, W A S D Q E fly (Shift: four times the speed), Home re-frames the cell.
///
/// <para>The GL context is Avalonia's (its version is the platform's choice — the renderer
/// feature-detects, so a 3.3 context draws everything through the per-mesh path). Frames are
/// requested continuously; the scene install is budgeted per frame so the window keeps
/// responding while a large exterior goes in.</para>
/// </summary>
internal sealed class CellViewport : OpenGlControlBase, ICustomHitTest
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
    }

    private readonly Session _session;
    private readonly StartupOptions _options = StartupOptions.Current;

    private GlRenderer? _renderer;
    private GlScene? _scene;
    private CellStreamer? _streamer;
    private PreparedScene? _pending;
    private readonly object _pendingLock = new();
    private readonly OrbitCamera _camera = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _lastFrame;
    private readonly HashSet<Key> _pressedKeys = new();
    private bool _looking;
    private Point _lookFrom;
    private bool _customEyeUsed;
    private bool _streamCameraFramed;
    private int _settleFrames;
    private bool _shotSaved;
    private bool _exitRequested;
    private double _orbitRemaining;
    private string? _lastRenderError;    private long _lastOverlay;
    private double _fps;
    private int _flickerCaptured;
    private byte[]? _flickerPrev;

    /// <summary>Status text for the window's overlay (posted on the UI thread).</summary>
    public event Action<string>? Overlay;

    public CellViewport(Session session)
    {
        _session = session;
        Focusable = true;
        if (_options.Orbit is { } seconds) _orbitRemaining = seconds;
        LostFocus += (_, _) => _pressedKeys.Clear();
    }

    // OpenGlControlBase renders through a composition child visual and never produces a draw
    // list, so without this the control is invisible to pointer hit testing and receives no
    // mouse input (the same fix the CreationEditor viewport uses).
    public bool HitTest(Point point) => Bounds.Contains(point);

    protected override void OnOpenGlInit(GlInterface gl)
    {
        GL.LoadBindings(new AvaloniaBindingsContext(gl));
        var version = GL.GetString(StringName.Version) ?? "unknown";
        _session.Log.LogMessage($"GL version: {version}, GLSL: {GL.GetString(StringName.ShadingLanguageVersion)}");
        if (version.Contains("OpenGL ES", StringComparison.OrdinalIgnoreCase))
        {
            var message = $"SkyRender needs desktop OpenGL 3.3 or newer; Avalonia created {version}.";
            _session.Log.LogError(message, new NotSupportedException(message));
            Dispatcher.UIThread.Post(() => Overlay?.Invoke(message));
            return;
        }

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

        if (_session.Stream && _session.Start.World is { } world)
        {
            _streamer = new CellStreamer(_renderer, _session.Game, _session.Assets, _session.Resolver,
                _session.Log, _session.Loader, world, _session.StreamRadius);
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

    protected override void OnOpenGlRender(GlInterface gl, int fb)
    {
        if (_renderer is null) return;
        try
        {
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, fb);

            // A prepared scene is swapped in here, on the GL thread: the old scene's meshes and
            // textures are freed before the new one starts installing.
            PreparedScene? pending;
            lock (_pendingLock) { pending = _pending; _pending = null; }
            if (pending is { } ready)
            {
                _scene?.Dispose();
                _scene = new GlScene(_renderer, _session.Assets, _session.Resolver, _session.Log, ready);
                FrameCamera(ready.Data);
                if (_options.Shot is not null || _options.Exit || _orbitRemaining > 0) _settleFrames = 20;
            }

            var now = _clock.ElapsedMilliseconds;
            var dt = (float)Math.Min(0.1, (now - _lastFrame) / 1000.0);
            _lastFrame = now;
            if (dt > 0) _fps = 0.9 * _fps + 0.1 / dt;

            Fly(dt);
            var eye = _camera.GetEyePosition();
            if (_streamer is { } streamer)
            {
                streamer.Update(CellStreamer.WorldEye(eye), InstallBudgetMs);
                if (!_streamCameraFramed && streamer.CenterData is { } centerData)
                {
                    FrameCamera(centerData);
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
                    var radius = Math.Clamp(_camera.Distance * 1.2f + 1500f, 2500f, 12000f);
                    _renderer.ShadowBounds = (_camera.Target, radius);
                }
            }

            // --orbit: turn the camera steadily about its target.
            if (_orbitRemaining > 0)
            {
                _camera.Azimuth += (float)(_options.OrbitSpeed * dt);
                _orbitRemaining -= dt;
            }

            var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
            int width = Math.Max(1, (int)(Bounds.Width * scaling));
            int height = Math.Max(1, (int)(Bounds.Height * scaling));
            _renderer.Render(_camera, width, height);
            // Avalonia presents the render surface through D3D interop as soon as this method
            // returns; unlike a WPF host there is no SwapBuffers to sync the queue first. A flush
            // alone still let the compositor sample the texture mid-frame (leaves, grass and water
            // popping for single frames), so block until the frame is actually complete before it
            // is handed over.
            GL.Finish();
            _lastRenderError = null;

            OverlayTick();
            FlickerProbe(width, height);
            ShotAndExit(width, height);
        }
        catch (Exception ex)
        {
            // Log each distinct failure once rather than every frame.
            if (ex.Message == _lastRenderError) return;
            _lastRenderError = ex.Message;
            _session.Log.LogError("Render failed", ex);
        }
        finally
        {
            RequestNextFrameRendering();
        }
    }

    protected override void OnOpenGlDeinit(GlInterface gl)
    {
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
        var c = data.Camera;
        _camera.Target = ReferencePlacement.ToMeshSpace(c.Target);
        _camera.Azimuth = c.Azimuth;
        _camera.Elevation = c.Elevation;
        _camera.Distance = c.Distance;
        _camera.FieldOfView = c.FieldOfView;
        _camera.MinDistance = 1f;
        _camera.MaxDistance = 400000f;
        // The game's near plane (fNearDistance 15); the far plane reaches the LOD when it is drawn.
        _camera.NearPlane = data.Interior ? 5f : 15f;
        _camera.FarPlane = data.Interior ? 60000f : (_options.Lod ? SceneLoader.LodReach : 131072f);

        // A scripted camera (--eye / --yaw / --pitch): only for the first cell.
        if (_options.Eye is { } eye && !_customEyeUsed)
        {
            _customEyeUsed = true;
            float yaw = MathHelper.DegreesToRadians(_options.Yaw), pitch = MathHelper.DegreesToRadians(_options.Pitch);
            var forward = new System.Numerics.Vector3(MathF.Sin(yaw) * MathF.Cos(pitch), MathF.Cos(yaw) * MathF.Cos(pitch), -MathF.Sin(pitch));
            const float d = 100f;
            var target = ReferencePlacement.ToMeshSpace(eye + forward * d);
            var offset = ReferencePlacement.ToMeshSpace(eye) - target;
            _camera.Target = target;
            _camera.Distance = d;
            _camera.Elevation = Math.Clamp(MathHelper.RadiansToDegrees(MathF.Asin(offset.Y / d)), -89.5f, 89.5f);
            _camera.Azimuth = MathHelper.RadiansToDegrees(MathF.Atan2(offset.X, offset.Z));
            if (_options.Fov is { } fov) _camera.FieldOfView = fov;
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
                   $"  |  {r.Meshes.Count} meshes, {r.DrawCallsMain} draws, {r.MdiBatchesLastFrame} mdi batches, {r.LastRenderCpuMs:0.00} ms, {_fps:0} fps";
        }
        else
        {
            var title = _scene?.Scene.Data.Title ?? "loading...";
            text = $"{title}  |  {r.Meshes.Count} meshes, {r.DrawCallsMain} draws, {r.MdiBatchesLastFrame} mdi batches, {r.LastRenderCpuMs:0.00} ms, {_fps:0} fps";
        }
        var overlay = Overlay;
        if (overlay is not null) Dispatcher.UIThread.Post(() => overlay(text));
    }

    // ---- input ----

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        Focus();
        var point = e.GetCurrentPoint(this);
        var p = e.GetPosition(this);
        if (point.Properties.IsRightButtonPressed)
        {
            _looking = true;
            _lookFrom = p;
        }
        else
        {
            _camera.OnMouseDown((float)p.X, (float)p.Y,
                point.Properties.IsLeftButtonPressed, point.Properties.IsMiddleButtonPressed);
        }
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_looking)
        if (_looking)
        {
            // Look around: turn the view about the eye (the orbit's target moves, the eye stays).
            var eye = _camera.GetEyePosition();
            _camera.Azimuth -= (float)(p.X - _lookFrom.X) * 0.25f;
            _camera.Elevation = Math.Clamp(_camera.Elevation + (float)(p.Y - _lookFrom.Y) * 0.25f, -89f, 89f);
            _camera.Target = eye - OrbitOffset();
            _lookFrom = p;
        }
        else
        {
            _camera.OnMouseMove((float)p.X, (float)p.Y, (float)Bounds.Height);
        }
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton == MouseButton.Right) _looking = false;
        else _camera.OnMouseUp();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        _camera.OnMouseWheel((float)(e.Delta.Y * 120));
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Home)
        {
            if (_scene is { } scene) FrameCamera(scene.Scene.Data);
            else if (_streamer?.CenterData is { } data) FrameCamera(data);
        }
        else _pressedKeys.Add(e.Key);
        e.Handled = true;
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        _pressedKeys.Remove(e.Key);
        e.Handled = true;
    }

    /// <summary>The eye's offset from the target (OrbitCamera's spherical coordinates).</summary>
    private TK OrbitOffset()
    {
        var az = MathHelper.DegreesToRadians(_camera.Azimuth);
        var el = MathHelper.DegreesToRadians(_camera.Elevation);
        return new TK(MathF.Cos(el) * MathF.Sin(az), MathF.Sin(el), MathF.Cos(el) * MathF.Cos(az)) * _camera.Distance;
    }

    /// <summary>Fly: W A S D along the view, Q / E down and up; the eye and target move together.</summary>
    private void Fly(float dt)
    {
        if (_pressedKeys.Count == 0 || dt <= 0f) return;

        var move = TK.Zero;
        var forward = -OrbitOffset().Normalized();
        var right = TK.Cross(forward, TK.UnitY);
        if (right.LengthSquared < 1e-6f) right = TK.UnitX;
        right.Normalize();
        if (_pressedKeys.Contains(Key.W)) move += forward;
        if (_pressedKeys.Contains(Key.S)) move -= forward;
        if (_pressedKeys.Contains(Key.D)) move += right;
        if (_pressedKeys.Contains(Key.A)) move -= right;
        if (_pressedKeys.Contains(Key.E)) move += TK.UnitY;
        if (_pressedKeys.Contains(Key.Q)) move -= TK.UnitY;
        if (move.LengthSquared < 1e-6f) return;

        var interior = _streamer is null && _scene?.Scene.Data.Interior is true;
        var speed = interior ? 400f : 1500f;
        if (_pressedKeys.Contains(Key.LeftShift) || _pressedKeys.Contains(Key.RightShift)) speed *= 4f;
        _camera.Target += move.Normalized() * speed * dt;
    }

    private sealed class AvaloniaBindingsContext(GlInterface gl) : IBindingsContext
    {
        public IntPtr GetProcAddress(string procName) => gl.GetProcAddress(procName);
    }
}
