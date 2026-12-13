using System.Collections.Generic;

namespace SkyRender.Viewport;

/// <summary>The input accumulated since the last frame, read by the input map and the camera
/// controllers. A host control fills it through <see cref="IViewportInputSink"/> (or directly,
/// for hosts without a control in the loop); the viewport session calls <see cref="EndFrame"/>
/// after the camera controllers have consumed it, so deltas, the wheel and the pressed sets do
/// not accumulate across frames.</summary>
public sealed class ViewportInputState
{
    private readonly HashSet<ViewportKey> _heldKeys = new();
    private readonly HashSet<ViewportMouseButton> _heldButtons = new();
    private readonly HashSet<ViewportKey> _pressedKeys = new();
    private readonly HashSet<ViewportMouseButton> _pressedButtons = new();
    private readonly Dictionary<ViewportMouseButton, (float X, float Y)> _dragStarts = new();

    public IReadOnlyCollection<ViewportKey> HeldKeys => _heldKeys;
    public IReadOnlyCollection<ViewportMouseButton> HeldButtons => _heldButtons;

    /// <summary>Last pointer position, control-relative.</summary>
    public float MouseX { get; internal set; }
    public float MouseY { get; internal set; }
    /// <summary>Pointer movement accumulated since the last frame.</summary>
    public float MouseDX { get; private set; }
    public float MouseDY { get; private set; }
    /// <summary>Wheel movement accumulated since the last frame.</summary>
    public float Wheel { get; private set; }
    /// <summary>True once a pointer position has arrived (deltas are meaningless before it).</summary>
    public bool HasMouse { get; private set; }

    /// <summary>The modifier keys currently held, for modifier-aware bindings (Ctrl+drag for
    /// area selection and the like).</summary>
    public ViewportModifiers Modifiers =>
        (IsDown(ViewportKey.LeftControl) || IsDown(ViewportKey.RightControl) ? ViewportModifiers.Control : 0) |
        (IsDown(ViewportKey.LeftShift) || IsDown(ViewportKey.RightShift) ? ViewportModifiers.Shift : 0) |
        (IsDown(ViewportKey.LeftAlt) || IsDown(ViewportKey.RightAlt) ? ViewportModifiers.Alt : 0);

    public bool IsDown(ViewportKey key) => _heldKeys.Contains(key);
    public bool IsDown(ViewportMouseButton button) => _heldButtons.Contains(button);

    /// <summary>True while the button is held — a drag in progress. Where it started is
    /// <see cref="DragStart"/>; where it is now is <see cref="MouseX"/>/<see cref="MouseY"/>.</summary>
    public bool IsDragging(ViewportMouseButton button) => _heldButtons.Contains(button);

    /// <summary>Where the drag with this button started (the pointer position at press), for
    /// rubber-band selection and the like. Current position when nothing is dragging.</summary>
    public (float X, float Y) DragStart(ViewportMouseButton button) =>
        _dragStarts.TryGetValue(button, out var start) ? start : (MouseX, MouseY);

    /// <summary>True when the key went down this frame (held keys do not re-report; one-shot
    /// actions such as re-frame read this).</summary>
    public bool WasPressed(ViewportKey key) => _pressedKeys.Contains(key);
    public bool WasPressed(ViewportMouseButton button) => _pressedButtons.Contains(button);

    public void KeyDown(ViewportKey key)
    {
        if (key == ViewportKey.None) return;
        // Repeats (the OS auto-repeat firing KeyDown again) must not re-trigger one-shot actions.
        if (_heldKeys.Add(key)) _pressedKeys.Add(key);
    }

    public void KeyUp(ViewportKey key) => _heldKeys.Remove(key);

    public void ButtonDown(ViewportMouseButton button)
    {
        if (button == ViewportMouseButton.None) return;
        if (_heldButtons.Add(button)) _pressedButtons.Add(button);
        _dragStarts[button] = (MouseX, MouseY);
    }

    public void ButtonUp(ViewportMouseButton button)
    {
        _heldButtons.Remove(button);
        _dragStarts.Remove(button);
    }

    public void PointerMove(float x, float y)
    {
        if (HasMouse)
        {
            MouseDX += x - MouseX;
            MouseDY += y - MouseY;
        }
        MouseX = x;
        MouseY = y;
        HasMouse = true;
    }

    /// <summary>The wheel turned; positive is away from the user. Deltas accumulate in the
    /// renderer's 120-per-notch convention.</summary>
    public void AddWheel(float delta) => Wheel += delta;

    /// <summary>The control lost keyboard focus; held keys must not stick.</summary>
    public void FocusLost() => _heldKeys.Clear();

    /// <summary>Clears the per-frame deltas and pressed sets; called by the session after the
    /// controllers ran.</summary>
    public void EndFrame()
    {
        MouseDX = 0;
        MouseDY = 0;
        Wheel = 0;
        _pressedKeys.Clear();
        _pressedButtons.Clear();
    }
}
