namespace SkyRender.Viewport;

/// <summary>Modifier keys for modifier-aware bindings: an action bound to
/// <c>Left + Control</c> fires only while exactly that modifier set is held, so area selection
/// never interferes with plain-drag navigation (orbit, pan).</summary>
[Flags]
public enum ViewportModifiers
{
    None = 0,
    Shift = 1,
    Control = 2,
    Alt = 4,
}
