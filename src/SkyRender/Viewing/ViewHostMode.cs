namespace SkyRender;

/// <summary>How a live view puts its frames on screen. Defined in the UI-free core so hosts
/// (the WPF demos, the Avalonia demo) can share one option parser; each UI library maps the
/// mode onto its own backends.</summary>
public enum ViewHostMode
{
    /// <summary>A native child window inside the host window, presented with <c>SwapBuffers</c> and
    /// paced to the desktop compositor. Host content cannot overlap it.</summary>
    NativeWindow,
    /// <summary>A texture shared with the host's compositor (WPF: <c>OpenTK.GLWpfControl</c>,
    /// <c>WGL_NV_DX_interop</c>), drawn on the host's frame tick. Host content can overlap it.</summary>
    WpfTexture,
}
