using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Rendering;
using OpenTK;
using OpenTK.Graphics.OpenGL4;
using SkyRender.Viewport;

namespace SkyRender.Avalonia;

/// <summary>
/// Base class for Avalonia views that draw a SkyRender scene through Avalonia's
/// <see cref="OpenGlControlBase"/>. Carries only the GL plumbing every host needs so a derived
/// control only implements <see cref="OnGlInitialized"/> and <see cref="OnGlFrame"/>:
///
/// <para>the <see cref="ICustomHitTest"/> fix (OpenGlControlBase renders through a composition
/// child visual and never produces a draw list, so without it the control is invisible to
/// pointer hit testing and receives no mouse input), the OpenTK bindings load, the desktop-GL
/// version check, continuous frame requests with a frame time and an fps readout, the present
/// sync (a <c>GL.Finish</c> before Avalonia's compositor samples the texture through D3D
/// interop — a flush alone still lets it catch the frame mid-draw) and once-per-error logging.
///
/// <para>Deliberately no input policy: what the keys and buttons do is the host's (or, from the
/// viewport API on, the session's) decision, inserted from outside — the control is only the GL
/// surface and the event pump.</para>
/// </summary>
public abstract class SkyRenderGlControl : OpenGlControlBase, ICustomHitTest
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _lastFrame;
    private double _fps;
    private string? _lastError;
    private bool _initialized;

    protected SkyRenderGlControl()
    {
        // Keyboard forwarding needs focus; the input map decides what the keys mean.
        Focusable = true;
        LostFocus += (_, _) => InputSink?.FocusLost();
        // A yanked pointer capture (alt-tab, a click on another window mid-drag) never sends
        // PointerReleased; without this the held-button state latches and every later mouse
        // move keeps orbiting.
        AddHandler(PointerCaptureLostEvent, (_, _) =>
        {
            if (InputSink is not { } sink) return;
            sink.ButtonUp(ViewportMouseButton.Left);
            sink.ButtonUp(ViewportMouseButton.Middle);
            sink.ButtonUp(ViewportMouseButton.Right);
        });
    }

    // OpenGlControlBase renders through a composition child visual and never produces a draw
    // list, so without this the control is invisible to pointer hit testing and receives no
    // mouse input (the same fix the CreationEditor viewport uses).
    public bool HitTest(Point point) => Bounds.Contains(point);

    /// <summary>The GL context's version string, empty before initialization.</summary>
    public string GlVersionString { get; private set; } = "";

    /// <summary>Smoothed frames per second of the render loop.</summary>
    public double Fps => _fps;

    /// <summary>Where raw input is forwarded; set from outside (the viewport session, or a
    /// host handler). The control never decides what input means — when no sink is set, the
    /// events pass through untouched for a derived control to handle itself.</summary>
    public IViewportInputSink? InputSink { get; set; }

    protected override void OnOpenGlInit(GlInterface gl)
    {
        GL.LoadBindings(new GlInterfaceBindingsContext(gl));
        GlVersionString = GL.GetString(StringName.Version) ?? "unknown";
        if (GlVersionString.Contains("OpenGL ES", StringComparison.OrdinalIgnoreCase))
        {
            // Avalonia's GL context version is the platform's choice; the renderer feature-detects,
            // but an ES context cannot run the desktop shaders at all.
            OnGlVersionUnsupported(
                $"SkyRender needs desktop OpenGL 3.3 or newer; Avalonia created {GlVersionString}.");
            return;
        }
        _initialized = true;
        OnGlInitialized();
    }

    protected override void OnOpenGlRender(GlInterface gl, int fb)
    {
        if (!_initialized) return;
        try
        {
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, fb);

            var now = _clock.ElapsedMilliseconds;
            var dt = (float)Math.Min(0.1, (now - _lastFrame) / 1000.0);
            _lastFrame = now;
            if (dt > 0) _fps = 0.9 * _fps + 0.1 / dt;

            OnGlFrame(dt);

            // Avalonia presents the render surface through D3D interop as soon as this method
            // returns; unlike a WPF host there is no SwapBuffers to sync the queue first. A flush
            // alone still let the compositor sample the texture mid-frame (leaves, grass and water
            // popping for single frames), so block until the frame is actually complete before it
            // is handed over.
            GL.Finish();
            _lastError = null;
        }
        catch (Exception ex)
        {
            // Log each distinct failure once rather than every frame.
            if (ex.Message == _lastError) return;
            _lastError = ex.Message;
            OnRenderError(ex);
        }
        finally
        {
            RequestNextFrameRendering();
        }
    }

    protected override void OnOpenGlDeinit(GlInterface gl)
    {
        if (_initialized) OnGlDeinitialized();
        _initialized = false;
    }

    /// <summary>The GL context is ready; create the renderer and the scene here.</summary>
    protected abstract void OnGlInitialized();

    /// <summary>One frame: render the scene. The framebuffer is already bound; the present sync
    /// and the next-frame request happen after this returns.</summary>
    protected abstract void OnGlFrame(float dt);

    /// <summary>The control is being torn down; free the renderer and the scene here.</summary>
    protected virtual void OnGlDeinitialized() { }

    /// <summary>Avalonia created an OpenGL ES context, which cannot run the desktop shaders.</summary>
    protected virtual void OnGlVersionUnsupported(string message) { }

    /// <summary>The frame threw; called once per distinct exception message.</summary>
    protected virtual void OnRenderError(Exception exception) { }

    // ---- input forwarding: raw events only, no policy ----

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (InputSink is { } sink)
        {
            sink.KeyDown(MapKey(e));
            e.Handled = true;
        }
        else base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (InputSink is { } sink)
        {
            sink.KeyUp(MapKey(e));
            e.Handled = true;
        }
        else base.OnKeyUp(e);
    }

    private static ViewportKey MapKey(KeyEventArgs e)
    {
        var key = AvaloniaViewportInput.Map(e.Key);
        return key != ViewportKey.None ? key : AvaloniaViewportInput.Map(e.PhysicalKey);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (InputSink is { } sink)
        {
            Focus();
            var point = e.GetCurrentPoint(this);
            var p = ScaledPosition(e);
            sink.PointerMove(p.X, p.Y);
            sink.ButtonDown(AvaloniaViewportInput.MapMouseButton(
                point.Properties.IsLeftButtonPressed, point.Properties.IsMiddleButtonPressed,
                point.Properties.IsRightButtonPressed));
            e.Pointer.Capture(this);
            e.Handled = true;
        }
        else base.OnPointerPressed(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (InputSink is { } sink)
        {
            var p = ScaledPosition(e);
            sink.PointerMove(p.X, p.Y);
            e.Handled = true;
        }
        else base.OnPointerMoved(e);
    }

    /// <summary>The pointer position in the render's pixel space. The session's pick and
    /// gizmo math runs on the viewport size the host passes to <c>Update</c> — physical
    /// pixels (<c>Bounds * RenderScaling</c>) — while Avalonia's pointer events report
    /// DIPs; forwarding them raw put the pick ray up-left of the cursor by the display
    /// scale, so on a 125%/150% display clicks selected nothing (or the wrong thing).</summary>
    private (float X, float Y) ScaledPosition(PointerEventArgs e)
    {
        var p = e.GetPosition(this);
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        return ((float)(p.X * scaling), (float)(p.Y * scaling));
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (InputSink is { } sink)
        {
            var point = e.GetCurrentPoint(this);
            // Forward up for the released button and for every button the event says is no
            // longer held: a release outside the control (or a lost capture) must never leave
            // a button latched down, or every later mouse move keeps orbiting.
            if (!point.Properties.IsLeftButtonPressed) sink.ButtonUp(ViewportMouseButton.Left);
            if (!point.Properties.IsMiddleButtonPressed) sink.ButtonUp(ViewportMouseButton.Middle);
            if (!point.Properties.IsRightButtonPressed) sink.ButtonUp(ViewportMouseButton.Right);
            e.Pointer.Capture(null);
            e.Handled = true;
        }
        else base.OnPointerReleased(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (InputSink is { } sink)
        {
            sink.Wheel((float)(e.Delta.Y * AvaloniaViewportInput.WheelNotch));
            e.Handled = true;
        }
        else base.OnPointerWheelChanged(e);
    }

    private sealed class GlInterfaceBindingsContext(GlInterface gl) : IBindingsContext
    {
        public IntPtr GetProcAddress(string procName) => gl.GetProcAddress(procName);
    }
}
