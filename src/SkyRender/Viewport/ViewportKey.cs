namespace SkyRender.Viewport;

/// <summary>UI-agnostic key for viewport input. Host controls map their framework's keys onto
/// these (Avalonia, WPF, ...), so the input map and the camera controllers never see UI types.
/// Only the keys a viewport plausibly binds are listed; unmapped keys simply never arrive.</summary>
public enum ViewportKey
{
    None = 0,

    A, B, C, D, E, F, G, H, I, J, K, L, M, N, O, P, Q, R, S, T, U, V, W, X, Y, Z,

    D0, D1, D2, D3, D4, D5, D6, D7, D8, D9,

    LeftShift, RightShift,
    LeftControl, RightControl,
    LeftAlt, RightAlt,

    Space, Enter, Escape, Tab, Backspace,

    Home, End, PageUp, PageDown, Insert, Delete,

    Up, Down, Left, Right,

    F1, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,

    Plus, Minus,
}

/// <summary>UI-agnostic mouse button for viewport input.</summary>
public enum ViewportMouseButton
{
    None = 0,
    Left,
    Middle,
    Right,
}
