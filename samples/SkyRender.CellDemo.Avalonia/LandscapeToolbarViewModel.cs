using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia.Media;
using SkyRender.Viewport.Landscape;
using SkyRender.World;

namespace SkyRender.CellDemo.Avalonia;

/// <summary>One landscape texture in the toolbar's paint picker: its display label and the
/// texture the brush paints.</summary>
public sealed class LandscapeTextureItem(string label, TerrainTexture texture)
{
    public string Label { get; } = label;
    public TerrainTexture Texture { get; } = texture;
    public string DiffusePath => Texture.DiffusePath;
}

/// <summary>A snapshot of the session's landscape tool settings — what the toolbar mirrors
/// and posts. A record: value equality tells the frame watcher when anything changed. The
/// cursor and stroke fields are the session's live readout (written on the GL thread).</summary>
public readonly record struct LandscapeToolbarState(
    LandscapeToolKind Kind,
    float Radius,
    float Strength,
    TerrainTexture? PaintTexture,
    WaterFlowBrushMode FlowMode,
    float FlowSpeed,
    float FlowScale,
    System.Numerics.Vector3 VertexColor,
    float FlattenHeight,
    System.Numerics.Vector3? Cursor,
    bool StrokeActive);

/// <summary>
/// The landscape toolbar's state, bound from the XAML: the brush picker
/// (<see cref="BrushItems"/>, <see cref="Selected"/> — one icon+label entry per
/// <see cref="LandscapeToolKind"/> under section headings) and the active brush's settings
/// (<see cref="RadiusScale"/>/<see cref="Radius"/>, <see cref="Strength"/>, the searchable
/// texture picker, the Flatten brush's height, and the flow brush's <see cref="FlowMode"/>
/// with its speed/scale sliders), plus the read-only cursor / stroke readout under the
/// viewport. The Show* flags drive which settings the XAML shows for the active brush.
///
/// <para>Every user change raises <see cref="Changed"/> (the window posts the whole
/// <see cref="State"/> to the session); a change made on the GL thread — the session
/// samples the Flatten height at a stroke's start and moves the brush cursor — arrives
/// through <see cref="Sync"/>, which mirrors it without raising <see cref="Changed"/>.</para>
/// </summary>
public sealed class LandscapeToolbarViewModel : INotifyPropertyChanged
{
    // The radius slider is logarithmic: 0 -> 32, 1 -> 4096 world units, so the small
    // brush sizes get half the track.
    private const double MinRadius = 32.0;
    private const double MaxRadius = 4096.0;
    private const double MinStrength = 0.01;

    private readonly Dictionary<(LandscapeToolKind Kind, WaterFlowBrushMode Mode), LandscapeBrushItem> _options = new();
    private LandscapeToolKind _kind = LandscapeToolKind.None;
    private LandscapeBrushItem _selected;
    private double _radius = 256.0;
    private double _radiusScale = RadiusToScale(256.0);
    private double _strength = 0.5;
    private WaterFlowBrushMode _flowMode = WaterFlowBrushMode.Direction;
    private double _flowSpeed = 1.0;
    private double _flowScale = 1.0;
    private double _flattenHeight;
    private string _cursorText = "Cursor: off terrain";
    private bool _strokeActive;
    private Color _vertexColor = Colors.White;
    private List<LandscapeTextureItem> _allTextures = [];
    private IReadOnlyList<LandscapeTextureItem> _textureItems = [];
    private LandscapeTextureItem? _selectedTexture;
    private string _textureSearch = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The user changed the brush or a setting: the window posts <see cref="State"/>
    /// to the session's landscape tool.</summary>
    public event Action? Changed;

    /// <summary>The picker's entries: section headings ("Heightmap", "Landscape texturing",
    /// "Water flowmaps") interleaved with the brush entries — one per brush, and one per
    /// flow mode (direction, speed, scale) under Water flowmaps.</summary>
    public IReadOnlyList<LandscapeBrushItem> BrushItems { get; }

    /// <summary>The live brush.</summary>
    public LandscapeToolKind Kind => _kind;

    /// <summary>The brush entry for the live brush (never a heading): the picker's selection.
    /// The flow brush selects its direction/speed/scale entry by <see cref="FlowMode"/>.</summary>
    public LandscapeBrushItem Selected
    {
        get => _selected;
        private set
        {
            if (ReferenceEquals(_selected, value)) return;
            _selected = value;
            Raise(nameof(Selected));
        }
    }

    /// <summary>The option for the brush <paramref name="kind"/> in flow mode
    /// <paramref name="mode"/> (the mode picks one of the flow entries; other brushes
    /// ignore it). Every kind has an option, so the lookup never misses.</summary>
    private LandscapeBrushItem OptionFor(LandscapeToolKind kind, WaterFlowBrushMode mode)
    {
        var key = kind == LandscapeToolKind.WaterFlow ? mode : WaterFlowBrushMode.Direction;
        return _options[(kind, key)];
    }

    // ---- settings ----

    /// <summary>The radius slider's value, 0..1, mapped logarithmically onto
    /// <see cref="Radius"/> (32..4096 world units).</summary>
    public double RadiusScale
    {
        get => _radiusScale;
        set
        {
            var scale = Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(scale - _radiusScale) < 1e-6) return;
            _radiusScale = scale;
            _radius = ScaleToRadius(scale);
            Raise(nameof(RadiusScale));
            Raise(nameof(Radius));
            Changed?.Invoke();
        }
    }

    /// <summary>The brush radius in world units (32..4096), derived from <see cref="RadiusScale"/>.</summary>
    public double Radius => _radius;

    /// <summary>How hard the brush works, 0.01..1.</summary>
    public double Strength
    {
        get => _strength;
        set
        {
            var v = Math.Clamp(value, MinStrength, 1.0);
            if (Math.Abs(v - _strength) < 1e-6) return;
            _strength = v;
            Raise(nameof(Strength));
            Changed?.Invoke();
        }
    }

    /// <summary>The texture search text: the texture picker lists only the textures whose
    /// label contains it (case-insensitive).</summary>
    public string TextureSearch
    {
        get => _textureSearch;
        set
        {
            if (_textureSearch == value) return;
            _textureSearch = value ?? "";
            Raise(nameof(TextureSearch));
            RefreshTextureItems();
        }
    }

    /// <summary>The texture picker's entries, narrowed by <see cref="TextureSearch"/>.</summary>
    public IReadOnlyList<LandscapeTextureItem> TextureItems
    {
        get => _textureItems;
        private set
        {
            if (ReferenceEquals(_textureItems, value)) return;
            _textureItems = value;
            Raise(nameof(TextureItems));
        }
    }

    /// <summary>The landscape texture the paint brushes work on (null: no texture — the
    /// Erase brush strips every layer back to the quadrant's base).</summary>
    public LandscapeTextureItem? SelectedTexture
    {
        get => _selectedTexture;
        set
        {
            if (ReferenceEquals(_selectedTexture, value)) return;
            _selectedTexture = value;
            Raise(nameof(SelectedTexture));
            Changed?.Invoke();
        }
    }

    /// <summary>What the Flow brush paints — the direction (drag), the speed or the scale.
    /// Picked through the flow brush's Direction / Speed / Scale entries in the picker.</summary>
    public WaterFlowBrushMode FlowMode => _flowMode;

    /// <summary>The flow speed the Flow brush's Speed mode paints, 0..1.</summary>
    public double FlowSpeed
    {
        get => _flowSpeed;
        set
        {
            var v = Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(v - _flowSpeed) < 1e-6) return;
            _flowSpeed = v;
            Raise(nameof(FlowSpeed));
            Changed?.Invoke();
        }
    }

    /// <summary>The flow scale the Flow brush's Scale mode paints, 0..1.</summary>
    public double FlowScale
    {
        get => _flowScale;
        set
        {
            var v = Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(v - _flowScale) < 1e-6) return;
            _flowScale = v;
            Raise(nameof(FlowScale));
            Changed?.Invoke();
        }
    }

    /// <summary>The height the Flatten brush drags the terrain towards (sampled at the
    /// stroke's start; editable here to set one before the stroke).</summary>
    public double FlattenHeight
    {
        get => _flattenHeight;
        set
        {
            if (double.IsNaN(value) || Math.Abs(value - _flattenHeight) < 1e-4) return;
            _flattenHeight = value;
            Raise(nameof(FlattenHeight));
            Changed?.Invoke();
        }
    }

    /// <summary>The colour the Colour brush blends the terrain's vertex colours towards.</summary>
    public Color VertexColor
    {
        get => _vertexColor;
        set
        {
            if (_vertexColor == value) return;
            _vertexColor = value;
            Raise(nameof(VertexColor));
            Changed?.Invoke();
        }
    }

    /// <summary>The brush cursor readout: its cell and height on the terrain, or "off
    /// terrain" while the pointer is not over it or no brush is engaged.</summary>
    public string CursorText => _cursorText;

    /// <summary>True while a brush stroke is in progress (the left button is down over
    /// the terrain).</summary>
    public bool StrokeActive => _strokeActive;

    // ---- which settings the active brush shows ----

    public bool ShowOptions => _kind != LandscapeToolKind.None;

    /// <summary>The texture picker is the Paint brush's setting only: the Erase brush has
    /// no texture target (it strips every layer under the brush).</summary>
    public bool ShowTexture => _kind == LandscapeToolKind.Paint;

    public bool ShowFlatten => _kind == LandscapeToolKind.Flatten;
    public bool ShowVertexColor => _kind == LandscapeToolKind.VertexPaint;
    public bool ShowFlowSpeed => _kind == LandscapeToolKind.WaterFlow && _flowMode == WaterFlowBrushMode.Speed;
    public bool ShowFlowScale => _kind == LandscapeToolKind.WaterFlow && _flowMode == WaterFlowBrushMode.Scale;
    public bool ShowFlowDirection => _kind == LandscapeToolKind.WaterFlow && _flowMode == WaterFlowBrushMode.Direction;
    public bool ShowFlowExport => _kind == LandscapeToolKind.WaterFlow;

    /// <summary>The current settings as one snapshot (read on the UI thread, posted to the session).</summary>
    public LandscapeToolbarState State => new(_kind, (float)_radius, (float)_strength,
        _selectedTexture?.Texture, _flowMode, (float)_flowSpeed, (float)_flowScale, ToVector(_vertexColor),
        (float)_flattenHeight, null, false);

    public LandscapeToolbarViewModel()
    {
        LandscapeBrushItem Brush(LandscapeToolKind kind, string label, string icon, bool filled = false,
            WaterFlowBrushMode? flowMode = null)
        {
            var item = LandscapeBrushItem.Brush(kind, label, icon, filled, flowMode);
            _options[(kind, kind == LandscapeToolKind.WaterFlow ? flowMode ?? WaterFlowBrushMode.Direction : WaterFlowBrushMode.Direction)] = item;
            return item;
        }

        // 16x16 line glyphs: up/down/flatten/drag arrows, a wave for smooth, a brush and an
        // eraser for the paint brushes, a droplet for vertex colour, and for the flow
        // brushes an arrow over a wave (direction), double chevrons (speed) and stacked
        // waves (scale).
        _selected = Brush(LandscapeToolKind.None, "Off (navigate)",
            "M8,1.5 A6.5,6.5 0 1 1 7.99,1.5 Z M3.4,3.4 L12.6,12.6");

        var items = new List<LandscapeBrushItem> { _selected };
        items.Add(LandscapeBrushItem.Group("Heightmap"));
        items.Add(Brush(LandscapeToolKind.Raise, "Raise",
            "M8,13.5 L8,2.5 M4.5,6 L8,2.5 L11.5,6"));
        items.Add(Brush(LandscapeToolKind.Lower, "Lower",
            "M8,2.5 L8,13.5 M4.5,10 L8,13.5 L11.5,10"));
        items.Add(Brush(LandscapeToolKind.Flatten, "Flatten",
            "M8,1.5 L8,5.5 M6.2,3.7 L8,5.5 L9.8,3.7 M8,14.5 L8,10.5 M6.2,12.3 L8,10.5 L9.8,12.3 M2,8 L14,8"));
        items.Add(Brush(LandscapeToolKind.Drag, "Drag",
            "M8,1.5 L8,14.5 M4.8,4.5 L8,1.5 L11.2,4.5 M4.8,11.5 L8,14.5 L11.2,11.5"));
        items.Add(Brush(LandscapeToolKind.Smooth, "Smooth",
            "M1.5,8 C3.5,5.5 5.5,5.5 7.5,8 C9.5,10.5 11.5,10.5 13.5,8"));

        items.Add(LandscapeBrushItem.Group("Landscape texturing"));
        items.Add(Brush(LandscapeToolKind.Paint, "Paint",
            "M11.5,2.5 L13.5,4.5 L7,11 L5,9 Z M5,9 L7,11 C6.5,12.5 4.5,13.5 2,13.5 C2,11 3,9.5 5,9 Z"));
        items.Add(Brush(LandscapeToolKind.Erase, "Erase",
            "M3.2,10.2 L9.4,3.6 L13.8,7.8 L7.6,14.4 Z M2,14.4 L13.8,14.4"));
        items.Add(Brush(LandscapeToolKind.VertexPaint, "Colour",
            "M8,1.8 C8,1.8 4.2,6.4 4.2,10 C4.2,12.2 5.9,13.9 8,13.9 C10.1,13.9 11.8,12.2 11.8,10 C11.8,6.4 8,1.8 8,1.8 Z"));

        items.Add(LandscapeBrushItem.Group("Water flowmaps"));
        items.Add(Brush(LandscapeToolKind.WaterFlow, "Flow direction",
            "M2,6 L11,6 M8,3 L11,6 L8,9 M2,11.5 C4,9.7 6,9.7 8,11.5 C10,13.3 12,13.3 14,11.5",
            flowMode: WaterFlowBrushMode.Direction));
        items.Add(Brush(LandscapeToolKind.WaterFlow, "Flow speed",
            "M2.5,4 L7.5,8 L2.5,12 M8.5,4 L13.5,8 L8.5,12",
            flowMode: WaterFlowBrushMode.Speed));
        items.Add(Brush(LandscapeToolKind.WaterFlow, "Flow scale",
            "M1.5,4.5 C3.5,2.9 5.5,2.9 7.5,4.5 C9.5,6.1 11.5,6.1 13.5,4.5 " +
            "M1.5,8 C3.5,6.4 5.5,6.4 7.5,8 C9.5,9.6 11.5,9.6 13.5,8 " +
            "M1.5,11.5 C3.5,9.9 5.5,9.9 7.5,11.5 C9.5,13.1 11.5,13.1 13.5,11.5",
            flowMode: WaterFlowBrushMode.Scale));

        BrushItems = items;
    }

    /// <summary>A brush entry was picked in the picker: adopt its kind (and, for a flow
    /// entry, its flow mode) and tell the window to apply the settings.</summary>
    public void Select(LandscapeBrushItem item)
    {
        if (item.Kind is not { } kind) return;
        var mode = item.FlowMode ?? _flowMode;
        if (_kind == kind && _flowMode == mode) return;
        bool kindChanged = _kind != kind;
        bool modeChanged = _flowMode != mode;
        _kind = kind;
        _flowMode = mode;
        Selected = OptionFor(_kind, _flowMode);
        if (kindChanged) Raise(nameof(Kind));
        if (modeChanged)
        {
            Raise(nameof(FlowMode));
            Raise(nameof(ShowFlowSpeed));
            Raise(nameof(ShowFlowScale));
            Raise(nameof(ShowFlowDirection));
        }
        if (kindChanged) RaiseBrushVisibility();
        Changed?.Invoke();
    }

    /// <summary>Sets the paint picker's textures (the load order's landscape textures, built
    /// once when the game data opens) and refreshes the filtered list.</summary>
    public void SetTextures(IEnumerable<(string Label, TerrainTexture Texture)> choices)
    {
        _allTextures = choices.Select(c => new LandscapeTextureItem(c.Label, c.Texture)).ToList();
        RefreshTextureItems();
    }

    /// <summary>Applies the session's live settings and readout (the GL thread owns them:
    /// a stroke samples the Flatten height and the brush cursor tracks the pointer). The
    /// window marshals this onto the UI thread. Raises no <see cref="Changed"/>: these are
    /// already the session's values.</summary>
    public void Sync(LandscapeToolbarState state)
    {
        bool kindChanged = _kind != state.Kind;
        if (kindChanged)
        {
            _kind = state.Kind;
            Raise(nameof(Kind));
        }
        if (state.FlowMode != _flowMode)
        {
            _flowMode = state.FlowMode;
            Raise(nameof(FlowMode));
            Raise(nameof(ShowFlowSpeed));
            Raise(nameof(ShowFlowScale));
            Raise(nameof(ShowFlowDirection));
        }
        Selected = OptionFor(_kind, _flowMode);
        if (kindChanged) RaiseBrushVisibility();

        var radius = Math.Clamp((double)state.Radius, MinRadius, MaxRadius);
        if (Math.Abs(radius - _radius) > 0.01)
        {
            _radius = radius;
            _radiusScale = RadiusToScale(radius);
            Raise(nameof(RadiusScale));
            Raise(nameof(Radius));
        }

        var strength = Math.Clamp((double)state.Strength, MinStrength, 1.0);
        if (Math.Abs(strength - _strength) > 1e-4)
        {
            _strength = strength;
            Raise(nameof(Strength));
        }

        var flowSpeed = Math.Clamp((double)state.FlowSpeed, 0.0, 1.0);
        if (Math.Abs(flowSpeed - _flowSpeed) > 1e-4)
        {
            _flowSpeed = flowSpeed;
            Raise(nameof(FlowSpeed));
        }

        var flowScale = Math.Clamp((double)state.FlowScale, 0.0, 1.0);
        if (Math.Abs(flowScale - _flowScale) > 1e-4)
        {
            _flowScale = flowScale;
            Raise(nameof(FlowScale));
        }

        var vertexColor = ToColor(state.VertexColor);
        if (_vertexColor != vertexColor)
        {
            _vertexColor = vertexColor;
            Raise(nameof(VertexColor));
        }

        if (Math.Abs((double)state.FlattenHeight - _flattenHeight) > 1e-3)
        {
            _flattenHeight = state.FlattenHeight;
            Raise(nameof(FlattenHeight));
        }

        var cursorText = state.Cursor is { } cursor
            ? $"Cursor: cell ({(int)MathF.Floor(cursor.X / 4096f)}, {(int)MathF.Floor(cursor.Y / 4096f)})  z {cursor.Z:0}"
            : "Cursor: off terrain";
        if (_cursorText != cursorText)
        {
            _cursorText = cursorText;
            Raise(nameof(CursorText));
        }

        if (_strokeActive != state.StrokeActive)
        {
            _strokeActive = state.StrokeActive;
            Raise(nameof(StrokeActive));
        }

        // Resolve the session's texture to the matching picker entry (record equality;
        // null when the session has no texture selected). Skipped while the Erase brush is
        // active: it has no texture target (the picker hides), so the paint brush's
        // remembered selection stays untouched.
        if (state.Kind != LandscapeToolKind.Erase)
        {
            var current = _selectedTexture?.Texture;
            if (current != state.PaintTexture)
            {
                _selectedTexture = state.PaintTexture is { } texture
                    ? _allTextures.FirstOrDefault(t => t.Texture == texture)
                    : null;
                Raise(nameof(SelectedTexture));
            }
        }
    }

    private void RefreshTextureItems()
    {
        var search = _textureSearch.Trim();
        TextureItems = string.IsNullOrEmpty(search)
            ? _allTextures
            : _allTextures.Where(t => t.Label.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void RaiseBrushVisibility()
    {
        Raise(nameof(ShowOptions));
        Raise(nameof(ShowTexture));
        Raise(nameof(ShowFlatten));
        Raise(nameof(ShowVertexColor));
        Raise(nameof(ShowFlowSpeed));
        Raise(nameof(ShowFlowScale));
        Raise(nameof(ShowFlowDirection));
        Raise(nameof(ShowFlowExport));
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static double ScaleToRadius(double scale) => MinRadius * Math.Pow(MaxRadius / MinRadius, scale);

    private static double RadiusToScale(double radius) =>
        Math.Clamp(Math.Log(radius / MinRadius) / Math.Log(MaxRadius / MinRadius), 0.0, 1.0);

    private static Color ToColor(System.Numerics.Vector3 v) => Color.FromRgb(
        (byte)Math.Clamp(MathF.Round(v.X * 255f), 0f, 255f),
        (byte)Math.Clamp(MathF.Round(v.Y * 255f), 0f, 255f),
        (byte)Math.Clamp(MathF.Round(v.Z * 255f), 0f, 255f));

    private static System.Numerics.Vector3 ToVector(Color c) => new(c.R / 255f, c.G / 255f, c.B / 255f);
}
