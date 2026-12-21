using Avalonia.Input;
using SkyRender.Viewport;

namespace SkyRender.Avalonia;

/// <summary>Maps Avalonia's input types onto the renderer's UI-agnostic viewport input. The
/// control forwards events through this; nothing above the mapping sees Avalonia types.</summary>
public static class AvaloniaViewportInput
{
    /// <summary>The wheel delta convention: Avalonia sends notches, the renderer's camera
    /// expects 120 per notch (the WPF convention).</summary>
    public const float WheelNotch = 120f;

    public static ViewportKey Map(Key key) => key switch
    {
        Key.A => ViewportKey.A,
        Key.B => ViewportKey.B,
        Key.C => ViewportKey.C,
        Key.D => ViewportKey.D,
        Key.E => ViewportKey.E,
        Key.F => ViewportKey.F,
        Key.G => ViewportKey.G,
        Key.H => ViewportKey.H,
        Key.I => ViewportKey.I,
        Key.J => ViewportKey.J,
        Key.K => ViewportKey.K,
        Key.L => ViewportKey.L,
        Key.M => ViewportKey.M,
        Key.N => ViewportKey.N,
        Key.O => ViewportKey.O,
        Key.P => ViewportKey.P,
        Key.Q => ViewportKey.Q,
        Key.R => ViewportKey.R,
        Key.S => ViewportKey.S,
        Key.T => ViewportKey.T,
        Key.U => ViewportKey.U,
        Key.V => ViewportKey.V,
        Key.W => ViewportKey.W,
        Key.X => ViewportKey.X,
        Key.Y => ViewportKey.Y,
        Key.Z => ViewportKey.Z,
        Key.D0 => ViewportKey.D0,
        Key.D1 => ViewportKey.D1,
        Key.D2 => ViewportKey.D2,
        Key.D3 => ViewportKey.D3,
        Key.D4 => ViewportKey.D4,
        Key.D5 => ViewportKey.D5,
        Key.D6 => ViewportKey.D6,
        Key.D7 => ViewportKey.D7,
        Key.D8 => ViewportKey.D8,
        Key.D9 => ViewportKey.D9,
        Key.LeftShift => ViewportKey.LeftShift,
        Key.RightShift => ViewportKey.RightShift,
        Key.LeftCtrl => ViewportKey.LeftControl,
        Key.RightCtrl => ViewportKey.RightControl,
        Key.LeftAlt => ViewportKey.LeftAlt,
        Key.RightAlt => ViewportKey.RightAlt,
        Key.Space => ViewportKey.Space,
        Key.Enter => ViewportKey.Enter,
        Key.Escape => ViewportKey.Escape,
        Key.Tab => ViewportKey.Tab,
        Key.Back => ViewportKey.Backspace,
        Key.Home => ViewportKey.Home,
        Key.End => ViewportKey.End,
        Key.PageUp => ViewportKey.PageUp,
        Key.PageDown => ViewportKey.PageDown,
        Key.Insert => ViewportKey.Insert,
        Key.Delete => ViewportKey.Delete,
        Key.Up => ViewportKey.Up,
        Key.Down => ViewportKey.Down,
        Key.Left => ViewportKey.Left,
        Key.Right => ViewportKey.Right,
        Key.F1 => ViewportKey.F1,
        Key.F2 => ViewportKey.F2,
        Key.F3 => ViewportKey.F3,
        Key.F4 => ViewportKey.F4,
        Key.F5 => ViewportKey.F5,
        Key.F6 => ViewportKey.F6,
        Key.F7 => ViewportKey.F7,
        Key.F8 => ViewportKey.F8,
        Key.F9 => ViewportKey.F9,
        Key.F10 => ViewportKey.F10,
        Key.F11 => ViewportKey.F11,
        Key.F12 => ViewportKey.F12,
        Key.OemPlus => ViewportKey.Plus,
        Key.OemMinus => ViewportKey.Minus,
        Key.Add => ViewportKey.Plus,
        Key.Subtract => ViewportKey.Minus,
        _ => ViewportKey.None,
    };

    /// <summary>Layout-independent fallback for the +/- keys (main row and numpad) when
    /// the produced key could not be named by <see cref="Map(Key)"/>.</summary>
    public static ViewportKey Map(PhysicalKey key) => key switch
    {
        PhysicalKey.Equal or PhysicalKey.NumPadAdd or PhysicalKey.NumPadEqual => ViewportKey.Plus,
        PhysicalKey.Minus or PhysicalKey.NumPadSubtract => ViewportKey.Minus,
        _ => ViewportKey.None,
    };

    public static ViewportMouseButton MapMouseButton(bool left, bool middle, bool right) =>
        right ? ViewportMouseButton.Right
        : middle ? ViewportMouseButton.Middle
        : left ? ViewportMouseButton.Left
        : ViewportMouseButton.None;
}
