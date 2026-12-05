using System;
using Avalonia;
using Avalonia.OpenGL;
using SkyRender.CellDemo;

namespace SkyRender.CellDemo.Avalonia;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // The scene install reads the options statically; parse before anything builds a scene.
        StartupOptions.Current = StartupOptions.Parse(args);
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<App>().UsePlatformDetect();
        if (OperatingSystem.IsWindows())
        {
            builder = builder.With(new Win32PlatformOptions
            {
                RenderingMode = [Win32RenderingMode.Wgl],
                WglProfiles =
                [
                    new GlVersion(GlProfileType.OpenGL, 4, 6),
                    new GlVersion(GlProfileType.OpenGL, 3, 3),
                ],
            });
        }
        return builder.LogToTrace();
    }
}
