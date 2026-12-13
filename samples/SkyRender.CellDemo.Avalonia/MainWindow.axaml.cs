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

    public MainWindow()
    {
        InitializeComponent();
        _log.Attach(action => Dispatcher.UIThread.Post(action), line => Overlay.Text = line is { Length: > 160 } ? line[..160] : line);
        StreamBox.IsChecked = _options.Stream;
        RadiusBox.SelectedItem = RadiusBox.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => item.Content?.ToString() == _options.StreamRadius.ToString()) ?? RadiusBox.Items[2];
        Opened += async (_, _) => await OpenGameAsync(_options.DataFolder);
        Closed += (_, _) =>
        {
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
        viewport.SessionReady += session => Dispatcher.UIThread.Post(() =>
            KeybindGuide.Text = string.Join('\n', session.Keybinds().Select(r => $"{r.Action}: {r.Keys}")));
        ViewportHost.Children.Add(viewport);
    }

    private System.Numerics.Vector3? _pendingFocus;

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
