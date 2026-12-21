using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Mutagen.Bethesda.Plugins;
using SkyRender.CellDemo;
using SkyRender.Viewport.Host;
using SkyRender.Viewport.Input;
using SkyRender.Viewport.Landscape;
using SkyRender.Viewport.Navmesh;
using SkyRender.Viewport.Session;

namespace SkyRender.CellDemo.Avalonia;

public partial class MainWindow : Window
{
    private readonly StartupOptions _options = StartupOptions.Current;
    private readonly CellLog _log = CellLog.Instance;
    private readonly RenderLogGate _logGate = new();
    private GameData? _game;
    private readonly List<GameData> _retiredGames = new();
    private GameAssetResolver? _resolver;
    private AssetCache? _assets;
    private SceneLoader? _loader;
    private CellEntry? _current;
    private bool _suppressSelection;
    private bool _gridSnapEnabled;
    private float _gridSnapStep = 256f;
    private bool _syncingGridSnap;
    private bool _navmeshShown;
    private InputMap? _hotkeyMap;
    private int _hotkeyRevision = -1;
    private bool _hotkeyRefreshPosted;
    private NavmeshDrawMode _navmeshDrawMode = NavmeshDrawMode.DepthTested;
    private bool _navmeshSelectVertices = true;
    private bool _navmeshSelectEdges = true;
    private bool _navmeshSelectTriangles = true;
    private bool _syncingNavmesh;

    public MainWindow()
    {
        InitializeComponent();
        NavmeshShowIcon.Source = NavmeshToolbarIcons.Show;
        NavmeshModeNormalIcon.Source = NavmeshToolbarIcons.Normal;
        NavmeshModeOnTopIcon.Source = NavmeshToolbarIcons.AlwaysOnTop;
        NavmeshVerticesIcon.Source = NavmeshToolbarIcons.Vertices;
        NavmeshEdgesIcon.Source = NavmeshToolbarIcons.Edges;
        NavmeshTrianglesIcon.Source = NavmeshToolbarIcons.Triangles;
        NavmeshSplitIcon.Source = NavmeshToolbarIcons.Split;
        NavmeshMergeIcon.Source = NavmeshToolbarIcons.Merge;
        NavmeshDeleteIcon.Source = NavmeshToolbarIcons.Delete;
        NavmeshPreferredIcon.Source = NavmeshToolbarIcons.Preferred;
        NavmeshWaterIcon.Source = NavmeshToolbarIcons.Water;
        NavmeshExportIcon.Source = NavmeshToolbarIcons.Export;
        _gridSnapEnabled = GridSnapBox.IsChecked == true;
        _gridSnapStep = (float)(GridStepBox.Value ?? 256m);
        _log.Attach(action => Dispatcher.UIThread.Post(action), line => Overlay.Text = line is { Length: > 160 } ? line[..160] : line);
        // The inspector is bound, not shuffled from code: the view model holds the fields,
        // the XAML binds them two-way, and an edit asks for a push through the host API.
        InspectorRoot.DataContext = _inspector;
        _inspector.EditRequested += state =>
        {
            if (_viewportSession is { } session && _inspectedKey is { } key)
                session.Host.UpdateReference(key, state);
        };
        // The landscape toolbar shares the same binding pattern: the view model holds the
        // brush and its settings, and a change is posted to the session (the only
        // host->renderer path).
        ToolbarRoot.DataContext = _landscapeToolbar;
        LandscapeInfoHost.DataContext = _landscapeToolbar;
        _landscapeToolbar.Changed += ApplyToolbarToSession;
        StreamBox.IsChecked = _options.Stream;
        RadiusBox.SelectedItem = RadiusBox.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => item.Content?.ToString() == _options.StreamRadius.ToString()) ?? RadiusBox.Items[2];
        Opened += async (_, _) => await OpenGameAsync(_options.DataFolder);
        Closed += (_, _) =>
        {
            _loader?.LandWriter.Export(System.IO.Path.Combine(AppContext.BaseDirectory, "SkyRender_LandSync.esp"));
            _loader?.NavWriter.Export(System.IO.Path.Combine(AppContext.BaseDirectory, "SkyRender_NavSync.esp"));
            _game?.Dispose();
            foreach (var game in _retiredGames) game.Dispose();
        };
    }

    /// <summary>Opens the game's data (detected, or the --data folder), then puts the viewport up.</summary>
    private async Task OpenGameAsync(string? dataFolder)
    {
        Overlay.Text = dataFolder is null ? "Looking for Skyrim Special Edition and reading its load order..." : "Reading " + dataFolder + "...";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        GameData game;
        try
        {
            game = await Task.Run(() => GameData.Open(dataFolder, _options.LoadOrderFile, _log, CancellationToken.None));
        }
        catch (Exception ex)
        {
            _log.LogError("Could not open the game data", ex);
            Overlay.Text = "Could not read the game: " + ex.Message;
            if (_options.Exit) Close();
            return;
        }
        ViewportHost.Children.Clear();
        if (_game is not null) _retiredGames.Add(_game);
        _game = game;
        DataFolderText.Text = game.DataFolder;
        _log.Info($"{game.Mods.Count} plugin(s), {game.Interiors.Count} interiors, " +
                  $"{game.Worlds.Sum(w => w.Cells.Count)} exterior cells; ready in {clock.Elapsed.TotalSeconds:0.0} s");

        _resolver = new GameAssetResolver(new FixedDataFolder(game.DataFolder),
            new LoadOrderBsaProvider(game.DataFolder, game.Mods.Select(m => m.ModKey)), _logGate, _log,
            extractionDirectory: Path.Combine(Path.GetTempPath(), "SkyRender.CellDemo", "extracted"));
        _assets = new AssetCache(_resolver, _log, _logGate);
        _loader = new SceneLoader(game, _assets, _log);

        // The toolbar's paint-texture picker: every landscape texture (LTEX) in the load
        // order, searchable in the toolbar.
        var loader = _loader;
        _landscapeToolbar.SetTextures(game.LandscapeTextures
            .Select(ltex => (Label: ltex.EditorID ?? ltex.FormKey.ToString(),
                Texture: loader.LandscapeTexture(ltex.FormKey)))
            .OrderBy(c => c.Label, StringComparer.OrdinalIgnoreCase));

        _suppressSelection = true;
        WorldBox.ItemsSource = game.Worlds;
        WorldBox.SelectedItem = game.Worlds.FirstOrDefault(w => string.Equals(w.EditorId, "Tamriel", StringComparison.OrdinalIgnoreCase))
                                ?? game.Worlds.FirstOrDefault();
        InteriorSearch.Text = "";
        ExteriorSearch.Text = "";
        FilterInteriors();
        FilterExteriors();
        _suppressSelection = false;

        var start = FindCell(game, _options.Cell, _options.World, _options.Grid);
        if (start is null && (_options.Cell is not null || _options.World is not null || _options.Grid is not null))
        {
            Overlay.Text = "The requested cell or world/grid was not found in the load order.";
            _log.LogError(Overlay.Text, new ArgumentException(
                $"Cell '{_options.Cell}', world '{_options.World}', grid '{_options.Grid}' was not found."));
            if (_options.Exit) Close();
            return;
        }
        start ??= DefaultExterior(game);
        if (start is null)
        {
            Overlay.Text = "No exterior cells found; pass --cell EDITORID or --world ID --grid X,Y.";
            return;
        }
        if (_options.Stream && start.Value.Cell.IsInterior)
        {
            Overlay.Text = "Exterior streaming requires an exterior cell.";
            _log.LogError(Overlay.Text, new ArgumentException(Overlay.Text));
            if (_options.Exit) Close();
            return;
        }
        _log.Info($"start: {start.Value.Cell.Display}" + (start.Value.World is { } w ? $" in {w.EditorId ?? w.Key.ToString()}" : ""));
        SelectCell(start.Value.Cell, start.Value.World);
    }

    private async void BrowseData_Click(object? sender, RoutedEventArgs e)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select the game's Data folder",
            AllowMultiple = false,
        });
        if (folders.FirstOrDefault()?.Path.LocalPath is { } path)
            await OpenGameAsync(path);
    }

    private void InteriorSearch_Changed(object? sender, TextChangedEventArgs e) => FilterInteriors();
    private void ExteriorSearch_Changed(object? sender, TextChangedEventArgs e) => FilterExteriors();

    private void World_Changed(object? sender, SelectionChangedEventArgs e) => FilterExteriors();

    private void FilterInteriors()
    {
        if (_game is null) return;
        InteriorList.ItemsSource = _game.Interiors.Where(cell => cell.Matches(InteriorSearch.Text?.Trim() ?? "")).ToList();
    }

    private void FilterExteriors()
    {
        if (WorldBox.SelectedItem is not WorldEntry world)
        {
            ExteriorList.ItemsSource = null;
            return;
        }
        ExteriorList.ItemsSource = world.Cells.Where(cell => cell.Matches(ExteriorSearch.Text?.Trim() ?? "")).ToList();
    }

    private void Cell_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection || sender is not ListBox { SelectedItem: CellEntry cell }) return;
        var world = cell.IsInterior ? null : WorldBox.SelectedItem as WorldEntry;
        SelectCell(cell, world);
    }

    private void Stream_Changed(object? sender, RoutedEventArgs e) => ReloadCurrent();
    private void Radius_Changed(object? sender, SelectionChangedEventArgs e) => ReloadCurrent();

    private void ReloadCurrent()
    {
        if (_suppressSelection || _current is null) return;
        SelectCell(_current, _current.IsInterior ? null : WorldBox.SelectedItem as WorldEntry, force: true);
    }

    private void SelectCell(CellEntry cell, WorldEntry? world, bool force = false)
    {
        if (_game is null || _assets is null || _resolver is null || _loader is null) return;
        if (!force && ReferenceEquals(_current, cell)) return;
        _current = cell;
        SelectedText.Text = cell.Display + " — " + (cell.IsInterior ? "interior" : world?.EditorId ?? "exterior");
        ViewportHost.Children.Clear();
        var radius = int.TryParse((RadiusBox.SelectedItem as ComboBoxItem)?.Content?.ToString(), out var r)
            ? r : _options.StreamRadius;
        var focus = _pendingFocus;
        _pendingFocus = null;
        var viewport = new CellViewport(new CellViewport.Session
        {
            Game = _game,
            Assets = _assets,
            Resolver = _resolver,
            Loader = _loader,
            Log = _log,
            Start = (cell, world),
            Stream = StreamBox.IsChecked == true && !cell.IsInterior,
            StreamRadius = radius,
            Focus = focus,
        });
        viewport.Overlay += text => Overlay.Text = text;
        viewport.TeleportActivated += NavigateToTeleport;
        viewport.SessionReady += session => Dispatcher.UIThread.Post(() => WireHost(session));
        ViewportHost.Children.Add(viewport);
    }

    /// <summary>Builds every hotkey-bearing tutorial text, tooltip and the keybind guide
    /// from the session's live input map, so rebinding an action updates them all.</summary>
    private void RefreshHotkeyTexts(ViewportSession session)
    {
        _hotkeyMap = session.Input;
        _hotkeyRevision = session.Input.Revision;
        string Keys(ViewportAction action) => ViewportKeyNames.ActionKeys(session.Input, action);

        ToolTip.SetTip(NavmeshShowBox,
            $"Show and edit the navmesh overlay ({Keys(ViewportAction.ToggleNavmesh)})");
        ToolTip.SetTip(NavmeshSplitButton,
            $"Split the selected/hovered edge ({Keys(ViewportAction.NavmeshSplitEdge)})");
        ToolTip.SetTip(NavmeshMergeButton,
            $"Merge selected vertices onto the first-selected vertex ({Keys(ViewportAction.NavmeshMergeVertices)})");
        ToolTip.SetTip(NavmeshDeleteButton,
            $"Delete the selected triangles ({Keys(ViewportAction.DeleteSelection)})");
        ToolTip.SetTip(NavmeshPreferredButton,
            $"Toggle Preferred on the selected triangles ({Keys(ViewportAction.NavmeshTogglePreferred)})");
        ToolTip.SetTip(NavmeshWaterButton,
            $"Toggle Water on the selected triangles ({Keys(ViewportAction.NavmeshToggleWater)})");

        NavmeshHint.Text =
            $"{Keys(ViewportAction.ToggleNavmesh)} navmesh · " +
            $"{Keys(ViewportAction.CycleNavmeshDrawMode)} mode · " +
            $"{Keys(ViewportAction.Select)} / {Keys(ViewportAction.SelectArea)} select · " +
            $"{Keys(ViewportAction.NavmeshCycleVertices)} cycle vertices · " +
            $"drag with {Keys(ViewportAction.NavmeshAxisX)}/{Keys(ViewportAction.NavmeshAxisY)}/{Keys(ViewportAction.NavmeshAxisZ)} axis lock · " +
            $"{Keys(ViewportAction.SnapToGround)} snap selected vertices / select connected triangles · " +
            $"{Keys(ViewportAction.NavmeshAddVertex)} add vertex · " +
            $"{Keys(ViewportAction.NavmeshMergeVertices)} merge · " +
            $"{Keys(ViewportAction.NavmeshSplitEdge)} split · " +
            $"{Keys(ViewportAction.NavmeshTogglePreferred)} preferred · " +
            $"{Keys(ViewportAction.NavmeshToggleWater)} water";

        string flyKeys = string.Join(" ", new[]
        {
            ViewportAction.FlyForward, ViewportAction.FlyLeft, ViewportAction.FlyBackward,
            ViewportAction.FlyRight, ViewportAction.FlyDown, ViewportAction.FlyUp,
        }.Select(Keys));
        NavigationHint.Text =
            $"{Keys(ViewportAction.Orbit)} orbits; {Keys(ViewportAction.Look)} looks; " +
            $"{Keys(ViewportAction.Pan)} pans; wheel zooms. Click the view and use {flyKeys} to fly, " +
            $"{Keys(ViewportAction.FlyFast)} to move faster, {Keys(ViewportAction.Reframe)} to reset.";

        KeybindGuide.Text = string.Join('\n', session.Keybinds().Select(r => $"{r.Action}: {r.Keys}"));
    }

    private System.Numerics.Vector3? _pendingFocus;

    // ---- host API mock-up ----
    // The demo stands in for an IDE host: it mirrors the viewport's selection and reference
    // state from the facade's events (what a real host writes back into its records), and
    // pushes external edits back in through UpdateReference. The state cache is the
    // stand-in for the IDE's record store.

    private ViewportSession? _viewportSession;
    private readonly Dictionary<RecordKey, ReferenceState> _stateCache = new();
    private readonly List<RecordKey> _selection = new();
    private DateTime _lastCameraLog;
    private RecordKey? _inspectedKey;
    private readonly InspectorViewModel _inspector = new();
    private readonly LandscapeToolbarViewModel _landscapeToolbar = new();

    /// <summary>Wires the facade's events into the demo's event log and state mirror. Runs
    /// on the UI thread (the host dispatcher marshals the events here).</summary>
    private void WireHost(ViewportSession session)
    {
        _viewportSession = session;
        RefreshHotkeyTexts(session);
        _stateCache.Clear();
        _selection.Clear();
        EventLog.Items.Clear();
        var host = session.Host;
        host.SelectionChanged += s =>
        {
            _selection.Clear();
            _selection.AddRange(s.References);
            LogEvent("select: " + (s.References.Count == 0 ? "none" : string.Join(", ", s.References)));
            RefreshInspector();
        };
        host.ReferenceChanged += e =>
        {
            _stateCache[e.Reference] = e.State;
            LogEvent($"{(e.Source == ChangeSource.ViewportEdit ? "viewport" : "external ")}: {e.Reference} {Describe(e.State)}");
            if (e.Reference.Equals(_inspectedKey)) RefreshInspector();
        };
        host.ReferenceRemoved += key =>
        {
            _stateCache.Remove(key);
            LogEvent("removed: " + key);
            if (key.Equals(_inspectedKey)) RefreshInspector();
        };
        host.EditCommitted += e => LogEvent($"edit: {e.Label} ({e.References.Count} ref(s))");
        host.CameraMoved += c =>
        {
            if ((DateTime.UtcNow - _lastCameraLog).TotalSeconds < 1) return;
            _lastCameraLog = DateTime.UtcNow;
            LogEvent($"camera eye=({c.Eye.X:0},{c.Eye.Y:0},{c.Eye.Z:0}) fov={c.FieldOfViewDegrees:0}");
        };
        host.CommandError += ex => LogEvent("error: " + ex.Message);
        host.NavmeshChanged += e =>
            LogEvent($"navmesh {(e.Source == ChangeSource.ViewportEdit ? "edit" : "external")}: {e.Navmesh} " +
                     $"({e.State.Vertices.Count} vert(s), {e.State.Triangles.Count} tri(s))");
        _navmeshShown = session.Options.ShowNavmesh;
        _navmeshDrawMode = session.Options.NavmeshDrawMode;
        _navmeshSelectVertices = session.NavmeshEditor.SelectVertices;
        _navmeshSelectEdges = session.NavmeshEditor.SelectEdges;
        _navmeshSelectTriangles = session.NavmeshEditor.SelectTriangles;
        _syncingNavmesh = true;
        try
        {
            NavmeshShowBox.IsChecked = _navmeshShown;
            NavmeshModeBox.SelectedIndex = _navmeshDrawMode == NavmeshDrawMode.AlwaysOnTop ? 1 : 0;
            NavmeshVerticesBox.IsChecked = _navmeshSelectVertices;
            NavmeshEdgesBox.IsChecked = _navmeshSelectEdges;
            NavmeshTrianglesBox.IsChecked = _navmeshSelectTriangles;
        }
        finally
        {
            _syncingNavmesh = false;
        }

        // The landscape toolbar mirrors the session's live brush and settings: the GL
        // thread samples the Flatten height at a stroke's start and moves the brush
        // cursor, so watch the state there and marshal changes onto the UI thread, where
        // the bindings and the readout follow.
        var lastState = LandscapeToolbarStateOf(session.LandscapeTool);
        _landscapeToolbar.Sync(lastState);
        session.Updated += _ =>
        {
            // A host rebind bumps the map's revision (or swaps the map): refresh every
            // tutorial text/tooltip and the keybind guide on the UI thread.
            if ((!ReferenceEquals(session.Input, _hotkeyMap) || session.Input.Revision != _hotkeyRevision) &&
                !_hotkeyRefreshPosted)
            {
                _hotkeyRefreshPosted = true;
                Dispatcher.UIThread.Post(() =>
                {
                    _hotkeyRefreshPosted = false;
                    RefreshHotkeyTexts(session);
                });
            }
            var state = LandscapeToolbarStateOf(session.LandscapeTool);
            if (state != lastState)
            {
                lastState = state;
                Dispatcher.UIThread.Post(() => _landscapeToolbar.Sync(state));
            }
            // Navmesh show/edit mode and selection filters can also change inside the
            // session: mirror them back into the toolbar controls.
            bool navShow = session.Options.ShowNavmesh;
            var navMode = session.Options.NavmeshDrawMode;
            bool navVertices = session.NavmeshEditor.SelectVertices;
            bool navEdges = session.NavmeshEditor.SelectEdges;
            bool navTriangles = session.NavmeshEditor.SelectTriangles;
            if (navShow != _navmeshShown ||
                navMode != _navmeshDrawMode ||
                navVertices != _navmeshSelectVertices || navEdges != _navmeshSelectEdges ||
                navTriangles != _navmeshSelectTriangles)
            {
                _navmeshShown = navShow;
                _navmeshDrawMode = navMode;
                _navmeshSelectVertices = navVertices;
                _navmeshSelectEdges = navEdges;
                _navmeshSelectTriangles = navTriangles;
                Dispatcher.UIThread.Post(() =>
                {
                    _syncingNavmesh = true;
                    try
                    {
                        NavmeshShowBox.IsChecked = navShow;
                        NavmeshModeBox.SelectedIndex = navMode == NavmeshDrawMode.AlwaysOnTop ? 1 : 0;
                        NavmeshVerticesBox.IsChecked = navVertices;
                        NavmeshEdgesBox.IsChecked = navEdges;
                        NavmeshTrianglesBox.IsChecked = navTriangles;
                    }
                    finally
                    {
                        _syncingNavmesh = false;
                    }
                });
            }
            // Ctrl+Q toggles snapping inside the session: mirror the gizmo's settings back
            // into the toolbar controls (guarded so the write does not echo back a post).
            bool snapEnabled = session.Gizmo.GridSnapEnabled;
            float snapStep = session.Gizmo.GridSnapStep;
            if (snapEnabled == _gridSnapEnabled && MathF.Abs(snapStep - _gridSnapStep) < 1e-3f) return;
            _gridSnapEnabled = snapEnabled;
            _gridSnapStep = snapStep;
            Dispatcher.UIThread.Post(() =>
            {
                _syncingGridSnap = true;
                try
                {
                    GridSnapBox.IsChecked = snapEnabled;
                    GridStepBox.Value = (decimal)snapStep;
                }
                finally
                {
                    _syncingGridSnap = false;
                }
            });
        };

        // A fresh session (each cell gets its own) takes the toolbar's grid snap settings.
        ApplyGridSnapToSession();
        LogEvent("host ready");
    }

    private static string Describe(ReferenceState state) =>
        $"pos=({state.Position.X:0},{state.Position.Y:0},{state.Position.Z:0}) scale={state.Scale:0.00} enabled={state.Enabled}";

    private void LogEvent(string line)
    {
        EventLog.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {line}");
        while (EventLog.Items.Count > 200) EventLog.Items.RemoveAt(EventLog.Items.Count - 1);
    }

    private RecordKey? FirstSelected()
    {
        if (_viewportSession is null) { LogEvent("no viewport yet"); return null; }
        if (_selection.Count == 0) { LogEvent("nothing selected"); return null; }
        return _selection[0];
    }

    // ---- inspector ----

    /// <summary>Fills the inspector's view model from the first selected reference's live
    /// state. Runs on the UI thread (the host dispatcher marshals the events here): a gizmo
    /// drag in the viewport fires ReferenceChanged per frame, so the bound fields track the
    /// renderer in real time. The view model's equality-guarded setters keep the loop
    /// stable — an echo carrying what was just pushed raises nothing, and a field the user
    /// has not committed keeps the live value.</summary>
    private void RefreshInspector()
    {
        var host = _viewportSession?.Host;
        var key = _selection.Count > 0 ? _selection[0] : (RecordKey?)null;
        _inspectedKey = key;
        if (host is null || key is null)
        {
            _inspector.Update(null);
            _inspector.ClearAnimations();
            return;
        }
        _inspector.Update(host.GetReferenceState(key.Value), key.Value.ToString());
        _inspector.SetAnimations(host.GetAnimations(key.Value), host.GetCurrentAnimation(key.Value));
    }

    private void RefreshAnimations()
    {
        if (_viewportSession is null || _inspectedKey is not { } key) return;
        var host = _viewportSession.Host;
        _inspector.SetAnimations(host.GetAnimations(key), host.GetCurrentAnimation(key));
    }

    private void InspectorPlay_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewportSession is null || _inspectedKey is not { } key) return;
        if (_inspector.ChosenAnimation is not string clip) { LogEvent("no clip chosen"); return; }
        if (_viewportSession.Host.PlayAnimation(key, clip))
            LogEvent($"play: {clip}");
        else
            LogEvent($"cannot play: {clip}");
        RefreshAnimations();
    }

    private void InspectorStop_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewportSession is null || _inspectedKey is not { } key) return;
        _viewportSession.Host.PlayAnimation(key, null);
        RefreshAnimations();
    }

    /// <summary>The brush picker's selection: a brush entry becomes the session's live brush
    /// (posted to the GL thread; the flow entries also pick the flow mode); a section
    /// heading is not a brush, so the selection snaps back to the live brush's entry.</summary>
    private void BrushBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox box) return;
        if (box.SelectedItem is LandscapeBrushItem { Kind: not null } item)
            _landscapeToolbar.Select(item);
        else if (box.SelectedItem is LandscapeBrushItem)
            box.SelectedItem = _landscapeToolbar.Selected;
    }

    /// <summary>The texture picker's selection: the landscape texture the paint brushes
    /// work on (null = erase strips every layer back to the base).</summary>
    private void TextureBox_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedItem: LandscapeTextureItem item })
            _landscapeToolbar.SelectedTexture = item;
    }

    /// <summary>Snapshots the session's landscape tool settings into the toolbar's state
    /// (read on the GL thread by the frame watcher).</summary>
    private static LandscapeToolbarState LandscapeToolbarStateOf(LandscapeToolState tool) =>
        new(tool.Kind, tool.Radius, tool.Strength, tool.PaintTexture, tool.FlowMode, tool.FlowSpeed, tool.FlowScale,
            tool.VertexColor, tool.FlattenHeight, tool.Cursor, tool.StrokeActive);

    /// <summary>A toolbar edit: posts the whole snapshot to the session's landscape tool on
    /// the GL thread's next frame. The snapshot is taken here, on the UI thread.</summary>
    private void ApplyToolbarToSession()
    {
        if (_viewportSession is not { } session) return;
        var state = _landscapeToolbar.State;
        session.Post(_ =>
        {
            var tool = session.LandscapeTool;
            tool.Kind = state.Kind;
            tool.Radius = state.Radius;
            tool.Strength = state.Strength;
            tool.FlattenHeight = state.FlattenHeight;
            // The toolbar's Erase brush has no texture setting: it strips every layer under
            // the brush (no target texture), never a hidden paint target from before.
            tool.PaintTexture = state.Kind == LandscapeToolKind.Erase ? null : state.PaintTexture;
            tool.FlowMode = state.FlowMode;
            tool.FlowSpeed = state.FlowSpeed;
            tool.FlowScale = state.FlowScale;
            tool.VertexColor = state.VertexColor;
        });
    }

    /// <summary>A grid snap control changed (enable or step): posts the session's gizmo
    /// snap settings. One step size serves all three axes.</summary>
    private void NavmeshShow_Changed(object? sender, RoutedEventArgs e)
    {
        if (_syncingNavmesh || _viewportSession is not { } session) return;
        bool show = NavmeshShowBox.IsChecked == true;
        session.Post(_ =>
        {
            session.ApplyView(options => options with { ShowNavmesh = show });
            session.NavmeshEditor.EditMode = show;
        });
    }

    private void NavmeshMode_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingNavmesh || _viewportSession is not { } session) return;
        var mode = NavmeshModeBox.SelectedIndex == 1
            ? NavmeshDrawMode.AlwaysOnTop
            : NavmeshDrawMode.DepthTested;
        _navmeshDrawMode = mode;
        session.Post(_ => session.ApplyView(options => options with { NavmeshDrawMode = mode }));
    }

    private void NavmeshSelection_Changed(object? sender, RoutedEventArgs e)
    {
        if (_syncingNavmesh || _viewportSession is not { } session) return;
        bool vertices = NavmeshVerticesBox.IsChecked == true;
        bool edges = NavmeshEdgesBox.IsChecked == true;
        bool triangles = NavmeshTrianglesBox.IsChecked == true;
        _navmeshSelectVertices = vertices;
        _navmeshSelectEdges = edges;
        _navmeshSelectTriangles = triangles;
        session.Post(_ =>
        {
            session.NavmeshEditor.SelectVertices = vertices;
            session.NavmeshEditor.SelectEdges = edges;
            session.NavmeshEditor.SelectTriangles = triangles;
        });
    }

    private void NavmeshEdit(Action<NavmeshEditor> action)
    {
        if (_viewportSession is not { } session) { LogEvent("no viewport yet"); return; }
        session.Post(_ => action(session.NavmeshEditor));
    }

    private void NavmeshSplit_Click(object? sender, RoutedEventArgs e) => NavmeshEdit(editor => editor.SplitEdgeAtCursor());
    private void NavmeshMerge_Click(object? sender, RoutedEventArgs e) => NavmeshEdit(editor => editor.MergeSelectedVertices());
    private void NavmeshDelete_Click(object? sender, RoutedEventArgs e) => NavmeshEdit(editor => editor.DeleteSelectedTriangles());
    private void NavmeshPreferred_Click(object? sender, RoutedEventArgs e) =>
        NavmeshEdit(editor => editor.ToggleSelectedFlag(NavmeshTriangleFlags.Preferred));
    private void NavmeshWater_Click(object? sender, RoutedEventArgs e) =>
        NavmeshEdit(editor => editor.ToggleSelectedFlag(NavmeshTriangleFlags.Water));

    private void NavmeshExport_Click(object? sender, RoutedEventArgs e)
    {
        if (_loader is null) return;
        _loader.NavWriter.Export(Path.Combine(AppContext.BaseDirectory, "SkyRender_NavSync.esp"));
        LogEvent("exported navmesh patch to " + Path.Combine(AppContext.BaseDirectory, "SkyRender_NavSync.esp"));
    }

    private void GridSnap_Changed(object? sender, RoutedEventArgs e)
    {
        if (_syncingGridSnap) return;
        ApplyGridSnapToSession();
    }

    private void GridStep_Changed(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_syncingGridSnap) return;
        ApplyGridSnapToSession();
    }

    /// <summary>Pushes the toolbar's grid snap enable and step into the session's gizmo, on
    /// the GL thread (a new session starts with snapping off).</summary>
    private void ApplyGridSnapToSession()
    {
        if (_viewportSession is not { } session) return;
        bool enabled = GridSnapBox.IsChecked == true;
        float step = (float)(GridStepBox.Value ?? 256m);
        _gridSnapEnabled = enabled;
        _gridSnapStep = step;
        session.Post(_ =>
        {
            session.Gizmo.GridSnapEnabled = enabled;
            session.Gizmo.GridSnapStep = step;
        });
    }

    /// <summary>Exports the water surfaces' painted flowmaps as Flow.gx.gy.dds next to the
    /// demo executable (Textures/Water/&lt;mod&gt;), on the GL thread where the landscape
    /// data lives.</summary>
    private void ExportFlowmaps_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewportSession is not { } session) { LogEvent("no viewport yet"); return; }
        session.Post(_ =>
        {
            int exported = 0;
            foreach (var w in session.Landscape.WaterEntries)
            {
                if (w.Surface.Flowmap is not { } map || w.Surface.FlowmapMod is not { } mod) continue;
                int gx = (int)MathF.Floor((w.Surface.X0 + w.Surface.X1) * 0.5f / 4096f);
                int gy = (int)MathF.Floor((w.Surface.Y0 + w.Surface.Y1) * 0.5f / 4096f);
                var dir = Path.Combine(AppContext.BaseDirectory, "Textures", "Water", mod);
                Directory.CreateDirectory(dir);
                SkyRender.CellCore.FlowmapDds.Write(Path.Combine(dir, $"Flow.{gx}.{gy}.dds"), map);
                exported++;
            }
            _log.LogMessage($"Exported {exported} flowmap(s) to {AppContext.BaseDirectory}\\Textures\\Water");
        });
    }

    private void GoTo_KeyDown(object? sender, global::Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key == global::Avalonia.Input.Key.Enter) GoTo();
    }

    private void GoTo_Click(object? sender, RoutedEventArgs e) => GoTo();

    private void GoTo()
    {
        if (_viewportSession is not { } session) { LogEvent("no viewport yet"); return; }
        var text = GoToBox.Text?.Trim() ?? "";
        RecordKey key;
        try { key = RecordKey.Parse(text); }
        catch (Exception ex) { LogEvent("bad key '" + text + "': " + ex.Message); return; }
        if (!_stateCache.ContainsKey(key))
        {
            LogEvent($"{key}: not in the loaded scene (loading a cell from the API comes later)");
            return;
        }
        session.Host.GoToReference(key);
        LogEvent("go to " + key);
    }

    private void Hide_Click(object? sender, RoutedEventArgs e)
    {
        if (FirstSelected() is not { } key || _viewportSession is not { } session) return;
        session.Host.Hide(key);
    }

    private void Unhide_Click(object? sender, RoutedEventArgs e)
    {
        if (FirstSelected() is not { } key || _viewportSession is not { } session) return;
        session.Host.Unhide(key);
    }

    private void Delete_Click(object? sender, RoutedEventArgs e)
    {
        if (FirstSelected() is not { } key || _viewportSession is not { } session) return;
        session.Host.Delete(key);
    }

    private void Undo_Click(object? sender, RoutedEventArgs e)
    {
        if (_viewportSession is not { } session) return;
        session.Host.Undo();
    }

    /// <summary>The IDE edited the record outside the viewport: push the complete new state
    /// in. The facade applies it and echoes it back as an ExternalUpdate event.</summary>
    private void ExternalMove_Click(object? sender, RoutedEventArgs e)
    {
        if (FirstSelected() is not { } key || _viewportSession is not { } session) return;
        if (!_stateCache.TryGetValue(key, out var state)) { LogEvent("no state for " + key); return; }
        session.Host.UpdateReference(key, state with
        {
            Position = state.Position with { Y = state.Position.Y + 50 },
        });
    }

    private void ExternalToggle_Click(object? sender, RoutedEventArgs e)
    {
        if (FirstSelected() is not { } key || _viewportSession is not { } session) return;
        if (!_stateCache.TryGetValue(key, out var state)) { LogEvent("no state for " + key); return; }
        session.Host.UpdateReference(key, state with { Enabled = !state.Enabled });
    }


    /// <summary>Navigates to a teleport marker's source cell and frames its door. Runs on the
    /// GL thread (the session raises the event there); the cell switch marshals to the UI
    /// thread.</summary>
    private void NavigateToTeleport(SkyRender.Viewport.Scene.TeleportLink link)
    {
        if (_game is null) return;
        if (!TryFormKey(link.CellKey, out var cellKey))
        {
            _log.Info("Teleport link has no readable cell key: " + link.CellKey);
            return;
        }
        var cell = _game.Cell(cellKey);
        if (cell is null)
        {
            _log.Info("Teleport target cell not found: " + link.CellKey);
            return;
        }
        var world = cell.IsInterior ? null : cell.World is { } w ? _game.World(w) : null;
        _log.Info($"Teleport to {cell.Display}" + (world is { } we ? $" in {we.EditorId ?? we.Key.ToString()}" : ""));
        Dispatcher.UIThread.Post(() =>
        {
            _pendingFocus = link.DoorPosition;
            SelectCell(cell, world, force: true);
        });
    }

    /// <summary>Parses a FormKey's <c>Plugin.esp:0xXXXXXX</c> text (what the teleport link
    /// carries) back into a FormKey.</summary>
    private static bool TryFormKey(string text, out FormKey key)
    {
        key = default;
        var at = text.LastIndexOf(':');
        if (at <= 0 || at + 1 >= text.Length) return false;
        if (!ModKey.TryFromFileName(text[..at], out var mod)) return false;
        var id = text[(at + 1)..].StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? text[(at + 2)..] : text[(at + 1)..];
        if (!uint.TryParse(id, System.Globalization.NumberStyles.HexNumber, null, out var raw)) return false;
        key = new FormKey(mod, raw);
        return true;
    }

    /// <summary>A cell by EditorID (interior or exterior), "World@X,Y", or worldspace + grid.</summary>
    private static (CellEntry Cell, WorldEntry? World)? FindCell(GameData game, string? name, string? world, (int X, int Y)? grid)
    {
        if (name is { } n && n.Contains('@'))
        {
            var at = n.IndexOf('@');
            var w = game.Worlds.FirstOrDefault(x => string.Equals(x.EditorId, n[..at], StringComparison.OrdinalIgnoreCase));
            if (w is not null && TryGrid(n[(at + 1)..], out var g) && w.ByGrid.TryGetValue(g, out var c)) return (c, w);
            return null;
        }
        if (name is { } interior)
        {
            var c = game.Interiors.FirstOrDefault(x => x.Matches(interior));
            if (c is not null) return (c, null);
            foreach (var w in game.Worlds)
                if (w.Cells.FirstOrDefault(x => x.Matches(interior)) is { } e) return (e, w);
            return null;
        }
        if (grid is { } gr)
        {
            var w = world is { } wName
                ? game.Worlds.FirstOrDefault(x => string.Equals(x.EditorId, wName, StringComparison.OrdinalIgnoreCase))
                : game.Worlds.FirstOrDefault(x => string.Equals(x.EditorId, "Tamriel", StringComparison.OrdinalIgnoreCase)) ?? game.Worlds.FirstOrDefault();
            if (w is not null && w.ByGrid.TryGetValue(gr, out var c)) return (c, w);
            return null;
        }
        return null;
    }

    private static (CellEntry, WorldEntry)? DefaultExterior(GameData game)
    {
        var tamriel = game.Worlds.FirstOrDefault(w => string.Equals(w.EditorId, "Tamriel", StringComparison.OrdinalIgnoreCase));
        if (tamriel is null) return null;
        if (tamriel.ByGrid.TryGetValue((4, -12), out var riverwood)) return (riverwood, tamriel);
        return tamriel.Cells.Count > 0 ? (tamriel.Cells[0], tamriel) : null;
    }

    private static bool TryGrid(string text, out (int X, int Y) grid)
    {
        grid = default;
        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length == 2 && int.TryParse(parts[0], out int x) && int.TryParse(parts[1], out int y))
        {
            grid = (x, y);
            return true;
        }
        return false;
    }
}
