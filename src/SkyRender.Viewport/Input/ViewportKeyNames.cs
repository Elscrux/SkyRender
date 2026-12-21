namespace SkyRender.Viewport.Input;

/// <summary>Human-readable names for viewport keys, modifiers and actions — what a host's
/// on-screen keybind guide shows. UI-agnostic: the host renders the strings however it
/// wants.</summary>
public static class ViewportKeyNames
{
    /// <summary>The key's display name ("W", "D1", "Home", "Left Ctrl").</summary>
    public static string Name(ViewportKey key) => key switch
    {
        ViewportKey.None => "",
        ViewportKey.D0 => "0",
        ViewportKey.D1 => "1",
        ViewportKey.D2 => "2",
        ViewportKey.D3 => "3",
        ViewportKey.D4 => "4",
        ViewportKey.D5 => "5",
        ViewportKey.D6 => "6",
        ViewportKey.D7 => "7",
        ViewportKey.D8 => "8",
        ViewportKey.D9 => "9",
        ViewportKey.LeftShift => "Left Shift",
        ViewportKey.RightShift => "Right Shift",
        ViewportKey.LeftControl => "Ctrl",
        ViewportKey.RightControl => "Right Ctrl",
        ViewportKey.LeftAlt => "Alt",
        ViewportKey.RightAlt => "Right Alt",
        ViewportKey.Space => "Space",
        ViewportKey.Enter => "Enter",
        ViewportKey.Escape => "Esc",
        ViewportKey.Tab => "Tab",
        ViewportKey.Backspace => "Backspace",
        ViewportKey.PageUp => "Page Up",
        ViewportKey.PageDown => "Page Down",
        ViewportKey.Up => "Up",
        ViewportKey.Down => "Down",
        ViewportKey.Left => "Left",
        ViewportKey.Right => "Right Arrow",
        _ => key.ToString(),
    };

    /// <summary>A binding's display text: modifiers first ("Ctrl+H", "Shift+Left Mouse").</summary>
    public static string Binding(ViewportBinding binding)
    {
        string modifiers = "";
        if (binding.Modifiers.HasFlag(ViewportModifiers.Control)) modifiers += "Ctrl+";
        if (binding.Modifiers.HasFlag(ViewportModifiers.Shift)) modifiers += "Shift+";
        if (binding.Modifiers.HasFlag(ViewportModifiers.Alt)) modifiers += "Alt+";
        string key = binding.IsKey
            ? Name(binding.Key)
            : binding.Button switch
            {
                ViewportMouseButton.Middle => "Middle Mouse",
                ViewportMouseButton.Right => "Right Mouse",
                _ => "Left Mouse",
            };
        return modifiers + key;
    }

    /// <summary>The display text for every binding of one action, joined ("Shift+N, Ctrl+E")
    /// — for host UI that names an action's hotkey(s) inline and must follow rebinds.</summary>
    public static string ActionKeys(InputMap map, ViewportAction action) =>
        string.Join(", ", map.Bindings(action).Select(Binding));

    /// <summary>Every action the map binds, with its bindings joined ("G, or Middle Mouse").
    /// The order is the guide's reading order: navigation, selection, view toggles, editing.
    /// Actions with no binding are skipped.</summary>
    public static IReadOnlyList<(string Action, string Keys)> Guide(InputMap map)
    {
        var rows = new List<(string, string)>();
        foreach (var (action, label) in Order)
        {
            var bindings = map.Bindings(action);
            if (bindings.Count == 0) continue;
            rows.Add((label, string.Join(", ", bindings.Select(Binding))));
        }
        return rows;
    }

    private static readonly (ViewportAction Action, string Label)[] Order =
    [
        (ViewportAction.Orbit, "Orbit"),
        (ViewportAction.Look, "Look"),
        (ViewportAction.Pan, "Pan"),
        (ViewportAction.Zoom, "Zoom"),
        (ViewportAction.FlyForward, "Fly forward"),
        (ViewportAction.FlyBackward, "Fly backward"),
        (ViewportAction.FlyLeft, "Fly left"),
        (ViewportAction.FlyRight, "Fly right"),
        (ViewportAction.FlyUp, "Fly up"),
        (ViewportAction.FlyDown, "Fly down"),
        (ViewportAction.FlyFast, "Fly faster"),
        (ViewportAction.Reframe, "Reframe view"),
        (ViewportAction.TopView, "Top view"),
        (ViewportAction.Select, "Select"),
        (ViewportAction.SelectArea, "Area select"),
        (ViewportAction.ToggleEditorMarkers, "Toggle markers"),
        (ViewportAction.ToggleDisabledRefs, "Toggle disabled refs"),
        (ViewportAction.ToggleRoomBounds, "Toggle room bounds"),
        (ViewportAction.ToggleNavmesh, "Toggle navmesh"),
        (ViewportAction.CycleNavmeshDrawMode, "Cycle navmesh draw mode"),
        (ViewportAction.ToggleGrass, "Toggle grass"),
        (ViewportAction.ToggleWater, "Toggle water"),
        (ViewportAction.ToggleLighting, "Toggle lighting"),
        (ViewportAction.ToggleGridSnap, "Toggle grid snap"),
        (ViewportAction.TransformTranslate, "Move (gizmo)"),
        (ViewportAction.TransformRotate, "Rotate (gizmo)"),
        (ViewportAction.TransformScale, "Scale (gizmo)"),
        (ViewportAction.ToggleSelectionHidden, "Hide / unhide selection"),
        (ViewportAction.UnhideAll, "Unhide all"),
        (ViewportAction.CopySelection, "Copy"),
        (ViewportAction.Paste, "Paste"),
        (ViewportAction.DuplicateSelection, "Duplicate"),
        (ViewportAction.DeleteSelection, "Delete selection"),
        (ViewportAction.SnapToGround, "Snap to ground"),
        (ViewportAction.NavmeshSplitEdge, "Navmesh: split edge"),
        (ViewportAction.NavmeshCreateTriangle, "Navmesh: create triangle"),
        (ViewportAction.NavmeshAddVertex, "Navmesh: add vertex"),
        (ViewportAction.NavmeshRemoveVertex, "Navmesh: remove free vertex"),
        (ViewportAction.NavmeshMergeVertices, "Navmesh: merge vertices"),
        (ViewportAction.NavmeshCycleVertices, "Navmesh: cycle vertices"),
        (ViewportAction.NavmeshTogglePreferred, "Navmesh: toggle preferred"),
        (ViewportAction.NavmeshToggleWater, "Navmesh: toggle water"),
        (ViewportAction.NavmeshAxisX, "Navmesh: constrain drag to X"),
        (ViewportAction.NavmeshAxisY, "Navmesh: constrain drag to Y"),
        (ViewportAction.NavmeshAxisZ, "Navmesh: constrain drag to Z"),
        (ViewportAction.Undo, "Undo"),
        (ViewportAction.Redo, "Redo"),
        (ViewportAction.LandscapeBrushSmaller, "Brush smaller"),
        (ViewportAction.LandscapeBrushLarger, "Brush larger"),
        (ViewportAction.LandscapeVertexPaint, "Landscape: vertex paint brush"),
        (ViewportAction.LandscapeTexturePaint, "Landscape: texture paint brush"),
        (ViewportAction.LandscapeCycleHeight, "Landscape: cycle heightmap brushes"),
    ];
}
