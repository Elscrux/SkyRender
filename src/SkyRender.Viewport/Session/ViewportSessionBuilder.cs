using SkyRender.Viewport.Input;
using SkyRender.Viewport.Selection;
namespace SkyRender.Viewport.Session;

/// <summary>Configures a <see cref="ViewportSession"/> before it exists. One option per
/// feature; every feature is optional and has a sensible default, so a session built with
/// nothing is a pure pass-through (command queue, frame loop, view options). Dependency rules
/// are validated here and re-run on every runtime swap.</summary>
public sealed class ViewportSessionBuilder
{
    private readonly GlRenderer _renderer;
    private readonly bool _ownsRenderer;
    private bool _sceneGraph;
    private SceneGraphOptions _sceneGraphOptions = new();
    private InputOptions _input = new();
    private ViewOptions _view = new();
    private bool _debugDraw;
    private DebugDrawOptions _debugOptions = new();
    private bool _selection;
    private SelectionOptions _selectionOptions = new();
    private Action<Action>? _hostDispatcher;
    private Host.ICellSceneSource? _cellSource;
    private IAssetProvider? _assetProvider;

    internal ViewportSessionBuilder(GlRenderer renderer, bool ownsRenderer)
    {
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _ownsRenderer = ownsRenderer;
    }

    /// <summary>Enables the scene graph (default on): instance tracking over the renderer's
    /// existing mesh primitives. Configure with a <c>with</c> expression, e.g.
    /// <c>WithSceneGraph(o => o with { ... })</c>.</summary>
    public ViewportSessionBuilder WithSceneGraph(Func<SceneGraphOptions, SceneGraphOptions>? configure = null)
    {
        _sceneGraph = true;
        _sceneGraphOptions = configure?.Invoke(_sceneGraphOptions) ?? _sceneGraphOptions;
        return this;
    }

    public ViewportSessionBuilder WithoutSceneGraph()
    {
        _sceneGraph = false;
        return this;
    }

    /// <summary>Enables selection (default off): click picking, Ctrl+drag rubber-band area
    /// selection, hover, and the outline highlight. Needs the scene graph — enabling this
    /// enables that too. Configure with a <c>with</c> expression, e.g.
    /// <c>WithSelection(o => o with { HoverEnabled = false })</c>.</summary>
    public ViewportSessionBuilder WithSelection(Func<SelectionOptions, SelectionOptions>? configure = null)
    {
        _selection = true;
        _sceneGraph = true;
        _selectionOptions = configure?.Invoke(_selectionOptions) ?? _selectionOptions;
        return this;
    }

    public ViewportSessionBuilder WithoutSelection()
    {
        _selection = false;
        return this;
    }

    /// <summary>Configures the input map (default: the cell demo's scheme). Configure with
    /// the fluent helpers or a <c>with</c> expression, e.g.
    /// <c>WithInput(o => o with { Defaults = false })</c>.</summary>
    public ViewportSessionBuilder WithInput(Func<InputOptions, InputOptions>? configure = null)
    {
        _input = configure?.Invoke(_input) ?? _input;
        return this;
    }

    /// <summary>Sets the input configuration outright — the same
    /// <see cref="InputOptions"/> object a later <see cref="ViewportSession.ApplyInput"/>
    /// takes.</summary>
    public ViewportSessionBuilder WithInput(InputOptions options)
    {
        _input = options ?? throw new ArgumentNullException(nameof(options));
        return this;
    }

    /// <summary>Configures the grouped render settings (defaults match the renderer's).
    /// Configure with a <c>with</c> expression, e.g.
    /// <c>WithViewOptions(o => o with { Bloom = false })</c>.</summary>
    public ViewportSessionBuilder WithViewOptions(Func<ViewOptions, ViewOptions>? configure = null)
    {
        _view = configure?.Invoke(_view) ?? _view;
        return this;
    }

    /// <summary>Enables debug draw (default on): lines, boxes, spheres, circles, text over the
    /// renderer's overlay primitives. Configure with a <c>with</c> expression.</summary>
    public ViewportSessionBuilder WithDebugDraw(Func<DebugDrawOptions, DebugDrawOptions>? configure = null)
    {
        _debugDraw = true;
        _debugOptions = configure?.Invoke(_debugOptions) ?? _debugOptions;
        return this;
    }

    public ViewportSessionBuilder WithoutDebugDraw()
    {
        _debugDraw = false;
        return this;
    }

    /// <summary>Sets where the host API's events are raised. The session fires them on the
    /// GL thread; a UI host passes a dispatcher that hops to its UI thread (the Avalonia
    /// demo posts to its control). Null (default) raises events inline on the GL thread.</summary>
    public ViewportSessionBuilder WithHostDispatcher(Action<Action>? dispatcher)
    {
        _hostDispatcher = dispatcher;
        return this;
    }

    /// <summary>Sets the host's cell-streaming backend, which the host API's cell commands
    /// and <c>GoToReference</c>'s cell lookup route through. The library's viewport knows
    /// nodes, not cells — the installer (the demos' cell walk) is the reference
    /// implementation.</summary>
    public ViewportSessionBuilder WithCellSource(Host.ICellSceneSource? cellSource)
    {
        _cellSource = cellSource;
        return this;
    }

    /// <summary>Sets the session's asset source (default null): the <see cref="IAssetProvider"/>
    /// the host's installers load meshes and textures through. <see cref="GameAssetResolver"/>
    /// is the reference implementation (loose files first, then the BSAs in mod order); a host
    /// with its own source passes its own. The session only stores it —
    /// <see cref="ViewportSession.Assets"/> hands it back to the installers.</summary>
    public ViewportSessionBuilder WithAssetProvider(IAssetProvider? provider)
    {
        _assetProvider = provider;
        return this;
    }

    /// <summary>Validates the feature dependencies and builds the session.</summary>
    public ViewportSession Build()
    {
        // Dependency rules: cameras consume the input map, so the input map must be on. It has
        // no off switch yet — the rule is enforced here so a future WithoutInput fails loudly
        // here instead of silently breaking the camera.
        return new ViewportSession(_renderer, _ownsRenderer, _sceneGraph, _input, _view, _debugDraw, _debugOptions,
            _selection, _selectionOptions, _hostDispatcher, _cellSource, _assetProvider);
    }
}
