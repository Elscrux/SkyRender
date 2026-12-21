using Avalonia.Media;

namespace SkyRender.CellDemo.Avalonia;

/// <summary>16x16 geometry glyphs for the navmesh toolbar actions, drawn as DrawingImages
/// through the same helper the landscape brush picker uses (no image assets).</summary>
internal static class NavmeshToolbarIcons
{
    public static IImage Show { get; } = LandscapeBrushIcons.Draw(
        "M1.5,8 C3.4,4.2 12.6,4.2 14.5,8 C12.6,11.8 3.4,11.8 1.5,8 Z M8,5.2 A2.8,2.8 0 1 1 7.99,5.2 Z");
    public static IImage Edit { get; } = LandscapeBrushIcons.Draw(
        "M11.5,2.5 L13.5,4.5 L7,11 L5,9 Z M5,9 L7,11 C6.5,12.5 4.5,13.5 2,13.5 C2,11 3,9.5 5,9 Z");
    public static IImage Normal { get; } = LandscapeBrushIcons.Draw(
        "M8,2 L14,5.5 L8,9 L2,5.5 Z M2,8.5 L8,12 L14,8.5");
    public static IImage AlwaysOnTop { get; } = LandscapeBrushIcons.Draw(
        "M8,1.5 L13.5,4.5 L8,7.5 L2.5,4.5 Z M2.5,7.5 L8,10.5 L13.5,7.5 M2.5,10.5 L8,13.5 L13.5,10.5");
    public static IImage Vertices { get; } = LandscapeBrushIcons.Draw(
        "M3,10.5 L8,2.5 L13,10.5 Z M2,10.5 L4,10.5 L4,12.5 L2,12.5 Z M7,2 L9,2 L9,4 L7,4 Z M12,10.5 L14,10.5 L14,12.5 L12,12.5 Z");
    public static IImage Edges { get; } = LandscapeBrushIcons.Draw(
        "M3,12 L13,4 M2,11 L4,11 L4,13 L2,13 Z M12,3 L14,3 L14,5 L12,5 Z");
    public static IImage Triangles { get; } = LandscapeBrushIcons.Draw(
        "M8,2 L14,13 L2,13 Z");
    public static IImage Split { get; } = LandscapeBrushIcons.Draw(
        "M8,2 L14,13 L2,13 Z M8,2 L8,13");
    public static IImage Merge { get; } = LandscapeBrushIcons.Draw(
        "M2,4 L4,4 L4,6 L2,6 Z M2,10 L4,10 L4,12 L2,12 Z M12,7 L14,7 L14,9 L12,9 Z M4,5 L8,8 M4,11 L8,8 M8,8 L12,8");
    public static IImage Delete { get; } = LandscapeBrushIcons.Draw(
        "M3,4 L13,4 M5,4 L5,2 L11,2 L11,4 M4,4 L5,14 L11,14 L12,4 M7,6 L7,12 M9,6 L9,12");
    public static IImage Preferred { get; } = LandscapeBrushIcons.Draw(
        "M8,1.5 L9.8,6 L14.5,6 L10.6,9 L12.1,13.5 L8,10.8 L3.9,13.5 L5.4,9 L1.5,6 L6.2,6 Z");
    public static IImage Water { get; } = LandscapeBrushIcons.Draw(
        "M8,1.8 C8,1.8 4.2,6.4 4.2,10 C4.2,12.2 5.9,13.9 8,13.9 C10.1,13.9 11.8,12.2 11.8,10 C11.8,6.4 8,1.8 8,1.8 Z");
    public static IImage Export { get; } = LandscapeBrushIcons.Draw(
        "M8,2 L8,10 M5,5 L8,2 L11,5 M2,9 L2,13 L14,13 L14,9");
}
