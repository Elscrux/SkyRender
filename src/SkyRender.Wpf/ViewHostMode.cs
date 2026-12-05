namespace SkyRender.Wpf;

/// <summary>How a WPF view presents its frames. Kept in this namespace for compatibility;
/// the shared UI-free option type is <see cref="SkyRender.ViewHostMode"/>.</summary>
public enum ViewHostMode
{
    /// <summary>A native child window presented with SwapBuffers.</summary>
    NativeWindow,
    /// <summary>A texture shared with the WPF compositor.</summary>
    WpfTexture,
}
