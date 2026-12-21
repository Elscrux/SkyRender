using OpenTK.Mathematics;
using SkyRender.Viewport.Input;
using TK = OpenTK.Mathematics.Vector3;

namespace SkyRender.Viewport.Session;

/// <summary>How the user moves through the view.</summary>
public enum NavigationMode
{
    /// <summary>Orbit around a pivot: left-drag orbits, middle-drag pans the pivot, right-drag
    /// turns the view about the eye, the wheel zooms (moves towards or away from the pivot),
    /// W A S D Q E fly moves the pivot. The pivot is the host's to set — e.g. the selected
    /// object's position.</summary>
    Orbit,
    /// <summary>First-person: right-drag (the look action) turns the view, W A S D Q E fly
    /// moves the eye, the wheel raises or lowers the fly speed.</summary>
    FirstPerson,
}

/// <summary>The session's internal navigation: interprets the input map's actions and writes
/// through to the renderer-facing <see cref="OrbitCamera"/>. Not host-configurable — the
/// bindings define what the inputs mean; this only decides what the actions do. The renderer
/// only knows the orbit camera, so first-person writes through as an orbit camera with zero
/// distance (the eye sits on the target), which keeps the view continuous across mode
/// switches.</summary>
internal sealed class ViewportNavigation
{
    private readonly OrbitCamera _camera = new();
    private bool _dragging;
    private TK _position;
    private float _yaw;
    private float _pitch;
    private float _flySpeedScale = 1f;
    private float _orbitDistance = 200f;

    public NavigationMode Mode { get; private set; } = NavigationMode.Orbit;
    public OrbitCamera Camera => _camera;

    /// <summary>Fly speed in world units per second.</summary>
    public float FlySpeed { get; set; } = 1500f;
    /// <summary>The fly speed multiplier while the FlyFast action is held.</summary>
    public float FlyFastMultiplier { get; set; } = 4f;
    /// <summary>Look: degrees per pixel.</summary>
    public float LookSensitivity { get; set; } = 0.25f;
    /// <summary>Orbit wheel zoom multiplier (1 = OrbitCamera's default ~10% per notch).</summary>
    public float ZoomSpeed { get; set; } = 1f;

    /// <summary>Elevation used by <see cref="ToggleTopView"/>: just short of straight down,
    /// where <see cref="OrbitCamera.GetViewMatrix"/>'s world-up vector degenerates.</summary>
    public const float TopViewElevation = 89.9f;

    /// <summary>True while the top-down view is active (north up on screen).</summary>
    public bool TopViewActive { get; private set; }

    private float _savedAzimuth;
    private float _savedElevation;

    /// <summary>Snaps to a straight-down view (azimuth 0, elevation just below 90° — north up
    /// on screen) keeping the current target and distance; toggling back restores the previous
    /// angle. Switches out of first-person first when needed.</summary>
    public void ToggleTopView()
    {
        if (Mode != NavigationMode.Orbit) SetMode(NavigationMode.Orbit);
        if (!TopViewActive)
        {
            _savedAzimuth = _camera.Azimuth;
            _savedElevation = _camera.Elevation;
            _camera.Azimuth = 0f;
            _camera.Elevation = TopViewElevation;
            TopViewActive = true;
        }
        else
        {
            _camera.Azimuth = _savedAzimuth;
            _camera.Elevation = _savedElevation;
            TopViewActive = false;
        }
    }

    public void SetMode(NavigationMode mode)
    {
        if (Mode == mode) return;
        _gliding = false;
        if (mode == NavigationMode.FirstPerson)
        {
            // Continue from where the orbit left the view: the eye and the view direction stay.
            _orbitDistance = _camera.Distance;
            _position = _camera.GetEyePosition();
            _yaw = _camera.Azimuth;
            _pitch = _camera.Elevation;
            _camera.MinDistance = 0f;
        }
        else
        {
            // Back to orbit: the eye and the view direction stay, the pivot lands where the
            // saved distance puts it, and the zoom clamp returns.
            _camera.Distance = _orbitDistance;
            _camera.Azimuth = _yaw;
            _camera.Elevation = _pitch;
            _camera.Target = _camera.GetEyePosition() - OrbitOffset();
            _camera.MinDistance = 5f;
        }
        Mode = mode;
    }

    public void Update(InputMap input, ViewportInputState state, float dt, int viewportWidth, int viewportHeight)
    {
        if (Mode == NavigationMode.Orbit) UpdateOrbit(input, state, dt, viewportHeight);
        else UpdateFirstPerson(input, state, dt);
    }

    /// <summary>While set, the button-driven navigation (orbit, pan) stands down for the frame
    /// — the transform gizmo owns the drag. Look, wheel and fly keep working.</summary>
    public bool DragSuppressed { get; set; }

    /// <summary>Navmesh edit mode binds Q to merge vertices, so plain Q must not also fly
    /// down while editing.</summary>
    public bool FlyDownSuppressed { get; set; }

    /// <summary>The orbit's anchor: the selection's pivot, set by the session when something
    /// is picked (and cleared when the selection is). Starting an orbit drag glides the
    /// orbit centre onto the anchor: over <see cref="AnchoredGlideSeconds"/> the eye slides
    /// along the view direction — the view never turns, the apparent size is preserved —
    /// until the anchor sits on the view axis at its original distance, and the drag then
    /// orbits classically around the picked object itself. The anchor persists across
    /// drags. Selecting itself never moves or turns the camera.</summary>
    public TK? OrbitAnchor { get; set; }

    /// <summary>How long the anchored orbit's centre glide onto the pick takes, in seconds.</summary>
    public float AnchoredGlideSeconds { get; set; } = 0.15f;

    // ---- orbit ----

    private void UpdateOrbit(InputMap input, ViewportInputState state, float dt, int viewportHeight)
    {
        AdvanceAnchorGlide(dt);

        bool orbit = !DragSuppressed && input.IsActive(ViewportAction.Orbit, state) && state.HasMouse;
        bool pan = !DragSuppressed && !orbit && input.IsActive(ViewportAction.Pan, state) && state.HasMouse;

        if (orbit || pan)
        {
            bool startedDrag = false;
            if (!_dragging)
            {
                if (orbit)
                {
                    // The selection's anchor steers every orbit drag: the orbit centre
                    // glides onto the pick while the eye slides along the view direction.
                    // Nothing moves on the drag-start frame itself — the glide begins on
                    // the next one. The anchor persists until the session picks something
                    // else or clears it.
                    if (OrbitAnchor is { } pivot)
                        BeginAnchoredOrbit(pivot);
                }
                else
                {
                    _gliding = false;   // a pan takes over the centre
                }
                _camera.OnMouseDown(state.MouseX, state.MouseY, leftButton: orbit, middleButton: pan);
                _dragging = true;
                startedDrag = true;
            }
            if (!startedDrag)
            {
                // Same degrees-per-pixel and sign as always: azimuth about world up,
                // elevation about the camera's right — the classic turntable the orbit
                // camera has always applied to its own target. Runs during the glide too:
                // the glide animates only the centre and the distance, with the angles
                // fixed, so live mouse input composes with it.
                _camera.OnMouseMove(state.MouseX, state.MouseY, viewportHeight);
            }
        }
        else if (_dragging)
        {
            _camera.OnMouseUp();
            _dragging = false;
        }

        if (input.IsActive(ViewportAction.Look, state) && state.HasMouse)
        {
            // Turn the view about the eye: the pivot moves, the eye stays.
            var eye = _camera.GetEyePosition();
            _camera.Azimuth -= state.MouseDX * LookSensitivity;
            _camera.Elevation = Math.Clamp(_camera.Elevation + state.MouseDY * LookSensitivity, -89f, 89f);
            _camera.Target = eye - OrbitOffset();
        }

        if (state.Wheel != 0)
        {
            // Zoom moves the eye along the current view direction — it never turns the
            // view, so the pending anchor stays pending for the next orbit.
            _camera.OnMouseWheel(state.Wheel * ZoomSpeed);
        }

        Fly(input, state, dt);
    }

    /// <summary>Captures the anchored orbit's centre glide at the moment a pick-anchored
    /// orbit starts: over <see cref="AnchoredGlideSeconds"/> the camera's target glides onto
    /// the anchor while the distance glides to the eye's current distance to it. The angles
    /// stay fixed throughout, so the eye slides along the view direction — the view never
    /// turns, the apparent size is preserved — and the anchor ends up on the view axis,
    /// centred on screen. Nothing is applied here, so the drag-start frame never moves the
    /// camera; the glide begins on the next frame. (Re-aiming the centre instantly was the
    /// jump; leaving the centre on the view axis at the anchor's distance kept the object
    /// off centre — the glide is the middle ground.)</summary>
    private void BeginAnchoredOrbit(TK pivot)
    {
        var eye = _camera.GetEyePosition();
        var toTarget = _camera.Target - eye;
        float span = toTarget.Length;
        if (span <= 1e-4f) return;   // degenerate (first-person write-through); orbit classically
        var dir = toTarget / span;
        if (Vector3.Dot(pivot - eye, dir) <= 0f) return;   // the anchor is behind the eye
        float anchorDist = (pivot - eye).Length;
        if (anchorDist <= 1e-4f) return;
        _gliding = true;
        _glideT = 0f;
        _glideFromTarget = _camera.Target;
        _glideFromDistance = _camera.Distance;
        _glideToTarget = pivot;
        _glideToDistance = anchorDist;
    }

    /// <summary>Advances the anchored orbit's centre glide. Runs whether or not a drag is
    /// active, so a short drag still finishes centring the pick; cancelled when the
    /// selection (and with it the anchor) goes away.</summary>
    private void AdvanceAnchorGlide(float dt)
    {
        if (!_gliding) return;
        if (OrbitAnchor is null)
        {
            _gliding = false;
            return;
        }
        _glideT = MathF.Min(_glideT + dt / MathF.Max(AnchoredGlideSeconds, 1e-3f), 1f);
        float s = _glideT * _glideT * (3f - 2f * _glideT);   // smoothstep
        _camera.Target = Vector3.Lerp(_glideFromTarget, _glideToTarget, s);
        _camera.Distance = _glideFromDistance + (_glideToDistance - _glideFromDistance) * s;
        if (_glideT >= 1f) _gliding = false;
    }

    private bool _gliding;
    private TK _glideFromTarget;
    private float _glideFromDistance;
    private TK _glideToTarget;
    private float _glideToDistance;
    private float _glideT;

    /// <summary>The eye's offset from the pivot (OrbitCamera's spherical coordinates).</summary>
    private TK OrbitOffset()
    {
        var az = MathHelper.DegreesToRadians(_camera.Azimuth);
        var el = MathHelper.DegreesToRadians(_camera.Elevation);
        return new TK(MathF.Cos(el) * MathF.Sin(az), MathF.Sin(el), MathF.Cos(el) * MathF.Cos(az)) * _camera.Distance;
    }

    // ---- first person ----

    private void UpdateFirstPerson(InputMap input, ViewportInputState state, float dt)
    {
        if (input.IsActive(ViewportAction.Look, state) && state.HasMouse)
        {
            _yaw -= state.MouseDX * LookSensitivity;
            _pitch = Math.Clamp(_pitch + state.MouseDY * LookSensitivity, -89f, 89f);
        }

        if (state.Wheel != 0)
        {
            // No pivot to zoom to; the wheel raises or lowers the fly speed instead.
            _flySpeedScale = Math.Clamp(_flySpeedScale * (1f - state.Wheel / 120f * 0.1f), 0.1f, 10f);
        }

        Fly(input, state, dt);
        WriteThrough();
    }

    // ---- shared ----

    /// <summary>W A S D along the view, Q / E down and up. In orbit mode the pivot moves (the
    /// eye follows); in first person the eye moves.</summary>
    private void Fly(InputMap input, ViewportInputState state, float dt)
    {
        if (dt <= 0f) return;

        var move = TK.Zero;
        var forward = Mode == NavigationMode.Orbit ? -OrbitOffset().Normalized() : FirstPersonForward();
        var right = TK.Cross(forward, TK.UnitY);
        if (right.LengthSquared < 1e-6f) right = TK.UnitX;
        right.Normalize();
        if (input.IsActive(ViewportAction.FlyForward, state)) move += forward;
        if (input.IsActive(ViewportAction.FlyBackward, state)) move -= forward;
        if (input.IsActive(ViewportAction.FlyRight, state)) move += right;
        if (input.IsActive(ViewportAction.FlyLeft, state)) move -= right;
        if (input.IsActive(ViewportAction.FlyUp, state)) move += TK.UnitY;
        if (!FlyDownSuppressed && input.IsActive(ViewportAction.FlyDown, state)) move -= TK.UnitY;
        if (move.LengthSquared < 1e-6f) return;

        var speed = FlySpeed * (Mode == NavigationMode.FirstPerson ? _flySpeedScale : 1f);
        if (input.IsActive(ViewportAction.FlyFast, state)) speed *= FlyFastMultiplier;
        var step = move.Normalized() * speed * dt;
        if (Mode == NavigationMode.Orbit) _camera.Target += step;
        else _position += step;
    }

    /// <summary>The first-person view direction (OrbitCamera's convention: positive pitch looks down).</summary>
    private TK FirstPersonForward()
    {
        var yawRad = MathHelper.DegreesToRadians(_yaw);
        var pitchRad = MathHelper.DegreesToRadians(_pitch);
        return -new TK(
            MathF.Cos(pitchRad) * MathF.Sin(yawRad),
            MathF.Sin(pitchRad),
            MathF.Cos(pitchRad) * MathF.Cos(yawRad));
    }

    private void WriteThrough()
    {
        _camera.Target = _position;
        _camera.Distance = 0f;
        _camera.Azimuth = _yaw;
        _camera.Elevation = _pitch;
    }
}
