using System.Collections.Immutable;
using System.IO;
using SkyRender.Viewport.Session;
namespace SkyRender.Viewport.Input;

/// <summary>Binds raw input (keys, buttons, with optional modifiers) to
/// <see cref="ViewportAction"/>s. The session's camera controllers ask it what is active each
/// frame; hosts rebind through <see cref="InputOptions"/> at build time or
/// <see cref="ViewportSession.ApplyInput"/> later. No UI types here — the host control maps its
/// framework's keys onto <see cref="ViewportKey"/> before anything in this project sees them.</summary>
public sealed class InputMap
{
    private readonly Dictionary<ViewportAction, List<ViewportBinding>> _bindings = new();

    /// <summary>Bumped on every binding change — what a host watches to refresh tutorial
    /// text that names hotkeys after a rebind.</summary>
    public int Revision { get; private set; }

    /// <summary>The cell demo's scheme: left-drag orbits, middle-drag pans, right-drag looks,
    /// the wheel zooms, W A S D Q E fly (Shift: fast), Home re-frames, Ctrl+Left-drag is the
    /// area-selection rectangle.</summary>
    public static InputMap Defaults() => new InputOptions().Create();

    public void Bind(ViewportAction action, ViewportKey key, ViewportModifiers modifiers = ViewportModifiers.None)
    {
        if (key == ViewportKey.None) return;
        ListFor(action).Add(new ViewportBinding(key, ViewportMouseButton.None, modifiers));
        Revision++;
    }

    public void Bind(ViewportAction action, ViewportMouseButton button, ViewportModifiers modifiers = ViewportModifiers.None)
    {
        if (button == ViewportMouseButton.None) return;
        ListFor(action).Add(new ViewportBinding(ViewportKey.None, button, modifiers));
        Revision++;
    }

    public void Unbind(ViewportAction action, ViewportKey key, ViewportModifiers modifiers = ViewportModifiers.None)
    {
        ListFor(action).RemoveAll(b => b.IsKey && b.Key == key && b.Modifiers == modifiers);
        Revision++;
    }

    public void Unbind(ViewportAction action, ViewportMouseButton button, ViewportModifiers modifiers = ViewportModifiers.None)
    {
        ListFor(action).RemoveAll(b => b.IsButton && b.Button == button && b.Modifiers == modifiers);
        Revision++;
    }

    public void Clear(ViewportAction action)
    {
        _bindings.Remove(action);
        Revision++;
    }

    public IReadOnlyList<ViewportBinding> Bindings(ViewportAction action) =>
        _bindings.TryGetValue(action, out var list) ? list : [];

    /// <summary>Writes every binding to <paramref name="target"/> as text, one per line:
    /// <c>Action=Key+Ctrl+Shift</c> for keys, <c>Action=Button:Left+Ctrl</c> for mouse
    /// buttons (the enum names, so a file round-trips). A host persists its users' rebinds
    /// with this and restores them with <see cref="LoadBindings"/>.</summary>
    public void SaveBindings(Stream target)
    {
        using var writer = new StreamWriter(target, leaveOpen: true);
        foreach (var (action, bindings) in _bindings.OrderBy(kv => kv.Key))
            foreach (var binding in bindings)
                writer.WriteLine($"{action}={Serialize(binding)}");
    }

    /// <summary>Replaces this map's bindings with the ones read from <paramref name="source"/>
    /// (the <see cref="SaveBindings"/> format). Unknown actions, keys, buttons or modifiers
    /// are skipped, so a file from an older or newer version loads what it can.</summary>
    public void LoadBindings(Stream source)
    {
        _bindings.Clear();
        Revision++;
        foreach (var line in ReadLines(source))
        {
            var at = line.IndexOf('=');
            if (at <= 0) continue;
            if (!Enum.TryParse(line[..at].Trim(), ignoreCase: true, out ViewportAction action)
                || action == ViewportAction.None) continue;
            if (ParseBinding(line[(at + 1)..].Trim()) is not { } binding) continue;
            if (binding.IsKey) Bind(action, binding.Key, binding.Modifiers);
            else Bind(action, binding.Button, binding.Modifiers);
        }
    }

    private static string Serialize(ViewportBinding binding)
    {
        var text = binding.IsKey ? binding.Key.ToString() : $"Button:{binding.Button}";
        if (binding.Modifiers.HasFlag(ViewportModifiers.Control)) text += "+Ctrl";
        if (binding.Modifiers.HasFlag(ViewportModifiers.Shift)) text += "+Shift";
        if (binding.Modifiers.HasFlag(ViewportModifiers.Alt)) text += "+Alt";
        return text;
    }

    private static ViewportBinding? ParseBinding(string text)
    {
        var parts = text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        var modifiers = ViewportModifiers.None;
        for (int i = 1; i < parts.Length; i++)
            modifiers |= parts[i] switch
            {
                "Ctrl" or "Control" => ViewportModifiers.Control,
                "Shift" => ViewportModifiers.Shift,
                "Alt" => ViewportModifiers.Alt,
                _ => ViewportModifiers.None,
            };
        var head = parts[0];
        if (head.StartsWith("Button:", StringComparison.OrdinalIgnoreCase))
        {
            return Enum.TryParse(head["Button:".Length..], ignoreCase: true, out ViewportMouseButton button)
                && button != ViewportMouseButton.None
                ? new ViewportBinding(ViewportKey.None, button, modifiers) : null;
        }
        return Enum.TryParse(head, ignoreCase: true, out ViewportKey key) && key != ViewportKey.None
            ? new ViewportBinding(key, ViewportMouseButton.None, modifiers) : null;
    }

    private static IEnumerable<string> ReadLines(Stream source)
    {
        using var reader = new StreamReader(source, leaveOpen: true);
        while (reader.ReadLine() is { } line)
            if (line.Trim().Length > 0) yield return line.Trim();
    }

    /// <summary>True while any binding for the action wins its input: the binding's key or
    /// button is held, all of its modifiers are held, and no competing binding for the same
    /// input matches with more modifier flags. An unmodified binding is therefore the
    /// fallback for every modifier combination, and a more specific binding (Ctrl+Left)
    /// takes over from it (plain Left) while its modifiers are held.</summary>
    public bool IsActive(ViewportAction action, ViewportInputState state)
    {
        foreach (var b in Bindings(action))
            if (b.Matches(state) && IsBestMatch(b, state)) return true;
        return false;
    }

    /// <summary>True when a binding for the action went down this frame and wins its input
    /// (one-shot actions such as <see cref="ViewportAction.Reframe"/>; held keys do not
    /// re-trigger). Resolution is the same as <see cref="IsActive"/>.</summary>
    public bool WasTriggered(ViewportAction action, ViewportInputState state)
    {
        foreach (var b in Bindings(action))
            if (b.PressedThisFrame(state) && IsBestMatch(b, state)) return true;
        return false;
    }

    /// <summary>True when no other binding for the same key or button matches the current
    /// state with a more specific modifier set. Ties (same input, same modifiers, different
    /// actions) all stay active.</summary>
    private bool IsBestMatch(ViewportBinding binding, ViewportInputState state)
    {
        foreach (var list in _bindings.Values)
            foreach (var other in list)
                if (other.SameInput(binding) && other.Matches(state) && other.Score > binding.Score)
                    return false;
        return true;
    }

    private List<ViewportBinding> ListFor(ViewportAction action)
    {
        if (!_bindings.TryGetValue(action, out var list)) _bindings[action] = list = [];
        return list;
    }
}

/// <summary>One binding: a key or a button, plus the modifiers that must be held for it to
/// fire. A binding matches when all of its modifiers are held (an unmodified binding matches
/// with any modifiers); among the bindings matching the same input, the one with the most
/// modifier flags wins.</summary>
public readonly record struct ViewportBinding(ViewportKey Key, ViewportMouseButton Button, ViewportModifiers Modifiers)
{
    public bool IsKey => Key != ViewportKey.None;
    public bool IsButton => Button != ViewportMouseButton.None;

    /// <summary>How specific the binding's modifier set is — the resolution score.</summary>
    internal int Score => System.Numerics.BitOperations.PopCount((uint)Modifiers);

    public bool Matches(ViewportInputState state) =>
        (state.Modifiers & Modifiers) == Modifiers &&
        (IsKey ? state.IsDown(Key) : IsButton && state.IsDown(Button));

    public bool PressedThisFrame(ViewportInputState state) =>
        (state.Modifiers & Modifiers) == Modifiers &&
        (IsKey ? state.WasPressed(Key) : IsButton && state.WasPressed(Button));

    internal bool SameInput(ViewportBinding other) =>
        IsKey == other.IsKey && (IsKey ? Key == other.Key : Button == other.Button);
}

/// <summary>The input map's configuration: which bindings to start from and what to change.
/// Passed to the builder's <c>WithInput</c> and to <see cref="ViewportSession.ApplyInput"/>;
/// the same validated object works for both.
///
/// <para>A record: the fluent <c>Bind</c>/<c>Unbind</c> helpers return changed copies (so
/// existing chains keep working), and a <c>with</c> expression can replace the binding lists
/// outright — e.g. <c>WithInput(o => o with { Defaults = false })</c>.</para></summary>
public sealed record InputOptions
{
    public static InputOptions Default => new();

    /// <summary>Start from the default scheme before applying the changes (default on).</summary>
    public bool Defaults { get; init; } = true;

    public ImmutableArray<KeyBinding> KeyBindings { get; init; } = [];
    public ImmutableArray<ButtonBinding> ButtonBindings { get; init; } = [];
    public ImmutableArray<KeyBinding> UnboundKeys { get; init; } = [];
    public ImmutableArray<ButtonBinding> UnboundButtons { get; init; } = [];

    /// <summary>Start from an empty map instead of the defaults.</summary>
    public InputOptions WithoutDefaults() => this with { Defaults = false };

    public InputOptions Bind(ViewportAction action, ViewportKey key, ViewportModifiers modifiers = ViewportModifiers.None) =>
        this with { KeyBindings = KeyBindings.Add(new KeyBinding(action, key, modifiers)) };

    public InputOptions Bind(ViewportAction action, ViewportMouseButton button, ViewportModifiers modifiers = ViewportModifiers.None) =>
        this with { ButtonBindings = ButtonBindings.Add(new ButtonBinding(action, button, modifiers)) };

    public InputOptions Unbind(ViewportAction action, ViewportKey key, ViewportModifiers modifiers = ViewportModifiers.None) =>
        this with { UnboundKeys = UnboundKeys.Add(new KeyBinding(action, key, modifiers)) };

    public InputOptions Unbind(ViewportAction action, ViewportMouseButton button, ViewportModifiers modifiers = ViewportModifiers.None) =>
        this with { UnboundButtons = UnboundButtons.Add(new ButtonBinding(action, button, modifiers)) };

    internal InputMap Create()
    {
        var map = new InputMap();
        if (Defaults) ApplyDefaults(map);
        foreach (var binding in KeyBindings) map.Bind(binding.Action, binding.Key, binding.Modifiers);
        foreach (var binding in ButtonBindings) map.Bind(binding.Action, binding.Button, binding.Modifiers);
        foreach (var binding in UnboundKeys) map.Unbind(binding.Action, binding.Key, binding.Modifiers);
        foreach (var binding in UnboundButtons) map.Unbind(binding.Action, binding.Button, binding.Modifiers);
        return map;
    }

    internal static void ApplyDefaults(InputMap map)
    {
        map.Bind(ViewportAction.Orbit, ViewportMouseButton.Left);
        map.Bind(ViewportAction.Pan, ViewportMouseButton.Middle);
        map.Bind(ViewportAction.Look, ViewportMouseButton.Right);
        map.Bind(ViewportAction.FlyForward, ViewportKey.W);
        map.Bind(ViewportAction.FlyBackward, ViewportKey.S);
        map.Bind(ViewportAction.FlyLeft, ViewportKey.A);
        map.Bind(ViewportAction.FlyRight, ViewportKey.D);
        map.Bind(ViewportAction.FlyUp, ViewportKey.E);
        map.Bind(ViewportAction.FlyDown, ViewportKey.Q);
        map.Bind(ViewportAction.FlyFast, ViewportKey.LeftShift);
        map.Bind(ViewportAction.FlyFast, ViewportKey.RightShift);
        map.Bind(ViewportAction.Reframe, ViewportKey.Home);
        // M: show or hide the editor marker shapes (the Creation Kit's pick handles).
        map.Bind(ViewportAction.ToggleEditorMarkers, ViewportKey.M);
        // N: show or hide the references the game would not enable at start.
        map.Bind(ViewportAction.ToggleDisabledRefs, ViewportKey.N);
        // B: show or hide the room bounds (placed RoomMarker / PortalMarker boxes).
        map.Bind(ViewportAction.ToggleRoomBounds, ViewportKey.B);
        // Shift+N / Ctrl+E: navmesh show/edit mode (one mode); Ctrl+W: cycle navmesh draw
        // mode. The Ctrl bindings win over plain-E fly-up and plain-W fly-forward.
        map.Bind(ViewportAction.ToggleNavmesh, ViewportKey.N, ViewportModifiers.Shift);
        map.Bind(ViewportAction.ToggleNavmesh, ViewportKey.E, ViewportModifiers.Control);
        map.Bind(ViewportAction.CycleNavmeshDrawMode, ViewportKey.W, ViewportModifiers.Control);
        // Navmesh edit-mode operations (context-active while edit mode is on).
        map.Bind(ViewportAction.NavmeshSplitEdge, ViewportKey.X);
        map.Bind(ViewportAction.NavmeshCreateTriangle, ViewportKey.C);
        map.Bind(ViewportAction.NavmeshAddVertex, ViewportKey.V);
        map.Bind(ViewportAction.NavmeshRemoveVertex, ViewportKey.V, ViewportModifiers.Shift);
        map.Bind(ViewportAction.NavmeshMergeVertices, ViewportKey.Q);
        map.Bind(ViewportAction.NavmeshCycleVertices, ViewportKey.Tab);
        map.Bind(ViewportAction.NavmeshTogglePreferred, ViewportKey.P);
        map.Bind(ViewportAction.NavmeshToggleWater, ViewportKey.U);
        map.Bind(ViewportAction.NavmeshAxisX, ViewportKey.X);
        map.Bind(ViewportAction.NavmeshAxisY, ViewportKey.Y);
        map.Bind(ViewportAction.NavmeshAxisZ, ViewportKey.Z);
        // Ctrl+Shift+G / Ctrl+Shift+W / L: grass, water and lighting render toggles.
        map.Bind(ViewportAction.ToggleGrass, ViewportKey.G, ViewportModifiers.Control | ViewportModifiers.Shift);
        map.Bind(ViewportAction.ToggleWater, ViewportKey.W, ViewportModifiers.Control | ViewportModifiers.Shift);
        map.Bind(ViewportAction.ToggleLighting, ViewportKey.L);
        // G / R / T: the transform gizmo's move, rotate and scale modes.
        map.Bind(ViewportAction.TransformTranslate, ViewportKey.G);
        map.Bind(ViewportAction.TransformRotate, ViewportKey.R);
        map.Bind(ViewportAction.TransformScale, ViewportKey.T);
        // Ctrl+T / Ctrl+Q: top view (plain T stays scale) and grid-snap toggle (plain Q
        // stays fly-down); the more specific modifier binding wins while Ctrl is held.
        map.Bind(ViewportAction.TopView, ViewportKey.T, ViewportModifiers.Control);
        map.Bind(ViewportAction.ToggleGridSnap, ViewportKey.Q, ViewportModifiers.Control);
        // Ctrl+C / Ctrl+V / Ctrl+D: copy, paste and duplicate the selection.
        map.Bind(ViewportAction.CopySelection, ViewportKey.C, ViewportModifiers.Control);
        map.Bind(ViewportAction.Paste, ViewportKey.V, ViewportModifiers.Control);
        map.Bind(ViewportAction.DuplicateSelection, ViewportKey.D, ViewportModifiers.Control);
        // H / Ctrl+H / Delete / F / Ctrl+Z / Ctrl+Y: toggle the selection's hidden state,
        // unhide everything, delete the selection, snap it to the ground, undo, redo.
        map.Bind(ViewportAction.ToggleSelectionHidden, ViewportKey.H);
        map.Bind(ViewportAction.UnhideAll, ViewportKey.H, ViewportModifiers.Control);
        map.Bind(ViewportAction.DeleteSelection, ViewportKey.Delete);
        map.Bind(ViewportAction.SnapToGround, ViewportKey.F);
        map.Bind(ViewportAction.Undo, ViewportKey.Z, ViewportModifiers.Control);
        map.Bind(ViewportAction.Redo, ViewportKey.Y, ViewportModifiers.Control);
        // Minus / Plus: the landscape brush's radius, smaller and larger (hold to repeat).
        map.Bind(ViewportAction.LandscapeBrushSmaller, ViewportKey.Minus);
        map.Bind(ViewportAction.LandscapeBrushLarger, ViewportKey.Plus);
        // Shift+V / Shift+L / Shift+H: jump to the vertex-colour and texture paint brushes,
        // and cycle the heightmap sculpt brushes. Shift+V stays the navmesh free-vertex
        // removal while a navmesh is being edited; the session gates the landscape one.
        map.Bind(ViewportAction.LandscapeVertexPaint, ViewportKey.V, ViewportModifiers.Shift);
        map.Bind(ViewportAction.LandscapeTexturePaint, ViewportKey.L, ViewportModifiers.Shift);
        map.Bind(ViewportAction.LandscapeCycleHeight, ViewportKey.H, ViewportModifiers.Shift);
        // Click-to-select shares the left button with orbit: the session commits a pick on
        // release only when the pointer stayed put, so drags stay navigation.
        map.Bind(ViewportAction.Select, ViewportMouseButton.Left);
        // Area selection takes over plain-drag orbit while Ctrl is held: the more specific
        // binding (Ctrl+Left) wins over the unmodified one (Left).
        map.Bind(ViewportAction.SelectArea, ViewportMouseButton.Left, ViewportModifiers.Control);
    }
}

/// <summary>One key binding to add or remove: the action, the key and the modifiers.</summary>
public sealed record KeyBinding(ViewportAction Action, ViewportKey Key, ViewportModifiers Modifiers);

/// <summary>One mouse-button binding to add or remove: the action, the button and the modifiers.</summary>
public sealed record ButtonBinding(ViewportAction Action, ViewportMouseButton Button, ViewportModifiers Modifiers);
