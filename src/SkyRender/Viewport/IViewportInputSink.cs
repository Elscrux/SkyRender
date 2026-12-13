namespace SkyRender.Viewport;

/// <summary>Where a host control forwards raw viewport input. Implemented by the viewport
/// session (whose input map turns the accumulated state into actions); a host may also
/// implement it directly. The control only forwards events — it never decides what they mean,
/// and it holds no input policy of its own.</summary>
public interface IViewportInputSink
{
    void KeyDown(ViewportKey key);
    void KeyUp(ViewportKey key);
    /// <summary>The pointer moved to control-relative coordinates.</summary>
    void PointerMove(float x, float y);
    void ButtonDown(ViewportMouseButton button);
    void ButtonUp(ViewportMouseButton button);
    /// <summary>The wheel turned; positive is away from the user (zoom in convention).</summary>
    void Wheel(float delta);
    /// <summary>The control lost keyboard focus; held keys must not stick.</summary>
    void FocusLost();
}
