using Mutagen.Bethesda.Plugins;
using SkyRender.Viewport.Navmesh;
using SkyRender.Viewport.Scene;
using SkyRender.World;
using TK = OpenTK.Mathematics.Vector3;

namespace SkyRender.CellDemo;

/// <summary>
/// Streams an exterior worldspace cell by cell: the cells within a grid radius of the camera's
/// cell are loaded (prepared on a worker, installed on the GL thread within a per-frame budget)
/// and cells that leave the radius are unloaded again. One shared
/// <see cref="GlTextureManager"/> keeps every texture resident across unload/reload, so a cell
/// that comes back into range only re-uploads its meshes.
///
/// <para>Threading: <see cref="Update"/> runs on the GL thread and owns the renderer, the loaded
/// scenes and the install queue. One worker task prepares cells strictly one at a time (the
/// Mutagen overlays are single-threaded here, as in the one-shot loader) and hands
/// <see cref="PreparedScene"/>s over through a lock. Cells are prepared nearest-first; a cell
/// that left the wanted set before its turn is skipped.</para>
///
/// <para>Environment (weather, sky, sun shadows) is global renderer state, so it is applied from
/// the cell the camera is in and re-applied when that cell changes. Point lights are aggregated
/// from every loaded cell, nearest to the eye first, up to the renderer's limit.</para>
/// </summary>
internal sealed class CellStreamer : IDisposable
{
    private readonly GlRenderer _renderer;
    private readonly GameData _game;
    private readonly AssetCache _assets;
    private readonly GameAssetResolver _resolver;
    private readonly IRenderLogger _log;
    private readonly SceneLoader _loader;
    private readonly WorldEntry _world;
    private readonly int _radius;
    private readonly Action<SceneNode, FormKey?>? _referenceInstalled;
    private readonly SkyRender.Viewport.Landscape.LandscapeRegistry? _landscape;
    private readonly NavmeshRegistry? _navmesh;
    private readonly GlTextureManager _textures;
    private readonly SceneGraph? _sceneGraph;

    private readonly Dictionary<(int X, int Y), GlScene> _scenes = new();
    private readonly Dictionary<(int X, int Y), PreparedScene> _prepared = new();
    private readonly HashSet<(int X, int Y)> _preparing = new();
    private readonly List<(int X, int Y)> _queue = new();
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();

    private (int X, int Y) _cameraCell;
    private (int X, int Y) _center;
    private (int X, int Y)? _environmentCell;
    private Task? _worker;
    private bool _disposed;

    public CellStreamer(GlRenderer renderer, GameData game, AssetCache assets, GameAssetResolver resolver,
        IRenderLogger log, SceneLoader loader, WorldEntry world, int radius, SceneGraph? sceneGraph = null,
        Action<SceneNode, FormKey?>? referenceInstalled = null,
        SkyRender.Viewport.Landscape.LandscapeRegistry? landscape = null,
        NavmeshRegistry? navmesh = null)
    {
        _renderer = renderer;
        _game = game;
        _assets = assets;
        _resolver = resolver;
        _log = log;
        _loader = loader;
        _world = world;
        _radius = Math.Max(0, radius);
        _referenceInstalled = referenceInstalled;
        _landscape = landscape;
        _navmesh = navmesh;
        _sceneGraph = sceneGraph;
        _textures = new GlTextureManager(assets, log);
        _textures.Initialize();
    }

    /// <summary>Cells within this grid radius of the camera's cell are loaded.</summary>
    public int Radius => _radius;

    /// <summary>The streamer's own texture manager: every texture stays resident across
    /// unload/reload. The host's flowmap refresh uploads through it.</summary>
    public GlTextureManager Textures => _textures;
    public bool CameraAreaInstalled
    {
        get { lock (_lock) return _scenes.Any(pair => pair.Value.Installed && Within(pair.Key, _radius)); }
    }
    public SceneData? CenterData
    {
        get { lock (_lock) return _scenes.TryGetValue(_center, out var scene) ? scene.Scene.Data : null; }
    }

    /// <summary>Applies a landscape edit to the scene that carries the cell at these grid
    /// coordinates: re-uploads its terrain quadrants and re-places its grass. A cell that is
    /// not loaded (or not yet installed) is a no-op. GL thread.</summary>
    public void RefreshLandscape(int gridX, int gridY)
    {
        GlScene? scene;
        lock (_lock) _scenes.TryGetValue((gridX, gridY), out scene);
        if (scene?.Scene.Data.Terrain.FirstOrDefault(c => c.GridX == gridX && c.GridY == gridY) is { } cell)
            scene.RefreshLandscape(cell);
    }
    private bool _followCamera;
    public int LoadedCount { get { lock (_lock) return _scenes.Count; } }
    public int PendingCount { get { lock (_lock) return _queue.Count + _preparing.Count + _prepared.Count; } }
    public (int X, int Y) CameraCell => _cameraCell;
    /// <summary>The cell the camera is in, as the demo names them ("Riverwood  (4, -12)").</summary>
    public string CameraCellTitle => _world.ByGrid.TryGetValue(_cameraCell, out var cell) ? cell.Display : $"cell {_cameraCell.X}, {_cameraCell.Y}";

    /// <summary>Begins streaming around <paramref name="center"/>: queues its neighbourhood and
    /// starts the prepare worker. GL thread.</summary>
    public void Start(CellEntry center)
    {
        _center = (center.Grid!.Value.X, center.Grid!.Value.Y);
        _cameraCell = _center;
        RefreshQueue();
        _log.LogMessage($"Streaming {_world.EditorId ?? _world.Key.ToString()} around {_center.X}, {_center.Y} with radius {_radius}.");
        _worker = Task.Run(WorkerLoop, _cts.Token);
    }

    /// <summary>Starts following the camera after the initial cell has framed it.</summary>
    public void FollowCamera() => _followCamera = true;

    /// <summary>A cell's node-id range: 16 bits each for the grid coordinates, 20 bits below
    /// for the cell's nodes (models, terrain, water, grass, LOD), so streamed cells never
    /// collide in the scene graph.</summary>
    private static ulong IdBase((int X, int Y) key) =>
        ((ulong)(uint)(key.X + 32768) << 40) | ((ulong)(uint)(key.Y + 32768) << 20);

    /// <summary>Per frame, GL thread: install prepared cells within the budget, unload cells that
    /// left the radius, follow the camera's cell (queue + environment), aggregate the lights.</summary>
    public void Update(TK eyeWorld, double budgetMs)
    {
        if (_disposed) return;

        // The camera's cell: a cell spans [grid*4096, (grid+1)*4096) per axis.
        var cell = ((int)MathF.Floor(eyeWorld.X / TerrainCell.CellSize), (int)MathF.Floor(eyeWorld.Y / TerrainCell.CellSize));
        if (_followCamera && cell != _cameraCell)
        {
            lock (_lock) _cameraCell = cell;
            RefreshQueue();
        }

        // Unload what left the radius (with one cell of hysteresis so pacing along a border
        // does not thrash a cell in and out).
        List<(int X, int Y)>? gone = null;
        lock (_lock)
        {
            foreach (var key in _scenes.Keys)
            {
                if (Within(key, _radius + 1)) continue;
                (gone ??= new()).Add(key);
            }
        }
        if (gone is not null)
        {
            foreach (var key in gone)
            {
                GlScene? scene = null;
                lock (_lock)
                {
                    if (_scenes.TryGetValue(key, out var s) && _scenes.Remove(key)) scene = s;
                }
                scene?.Dispose();
                _log.LogMessage($"Streamed out {key.X}, {key.Y}");
            }
        }

        // Install prepared cells, nearest first, within the budget.
        var slice = System.Diagnostics.Stopwatch.StartNew();
        while (slice.Elapsed.TotalMilliseconds < budgetMs)
        {
            PreparedScene? ready = null;
            (int X, int Y) key = default;
            lock (_lock)
            {
                foreach (var k in _queue)
                {
                    if (_prepared.TryGetValue(k, out ready)) { key = k; _prepared.Remove(k); break; }
                }
            }
            if (ready is null) break;
            lock (_lock) _scenes[key] = new GlScene(_renderer, _assets, _resolver, _log, ready, _textures, applyEnvironment: false,
                graph: _sceneGraph, idBase: IdBase(key), referenceInstalled: _referenceInstalled,
                landscape: _landscape, navmesh: _navmesh);
            _log.LogMessage($"Streamed in {key.X}, {key.Y}");
        }

        // Install one scene at a time, nearest the camera first, within the budget.
        // Splitting the budget across every installing scene leaves all of them
        // half-installed for many seconds, which reads as the whole view flickering;
        // completing one cell at a time reads as a cell arriving.
        lock (_lock)
        {
            GlScene? nearest = null;
            int bestDist = int.MaxValue;
            foreach (var pair in _scenes)
            {
                if (pair.Value.Installed) continue;
                int d = Math.Max(Math.Abs(pair.Key.X - _cameraCell.X), Math.Abs(pair.Key.Y - _cameraCell.Y));
                if (d < bestDist) { bestDist = d; nearest = pair.Value; }
            }
            nearest?.Step(budgetMs);
        }

        // Environment follows the camera's cell (weather, sky, sun shadows are global state).
        if (_environmentCell != _cameraCell && _world.ByGrid.ContainsKey(_cameraCell))
        {
            GlScene? here = null;
            lock (_lock) _scenes.TryGetValue(_cameraCell, out here);
            var data = here?.Scene.Data;
            if (data is not null)
            {
                GlScene.ApplyEnvironmentAndSky(_renderer, _assets, _resolver, _log, _textures, data);
                _renderer.EnableShadows = data.SunShadows;
                _renderer.ShadowBounds = null;
                _environmentCell = _cameraCell;
            }
            else if (_environmentCell is null)
            {
                // Use a neighbour's world-wide environment until the camera's cell is ready.
                lock (_lock) data = _scenes.Values.FirstOrDefault()?.Scene.Data;
                if (data is not null)
                {
                    GlScene.ApplyEnvironmentAndSky(_renderer, _assets, _resolver, _log, _textures, data);
                    _renderer.EnableShadows = data.SunShadows;
                    _renderer.ShadowBounds = null;
                }
            }
        }

        // Lights: every loaded cell's, nearest to the eye first, up to the renderer's limit.
        _renderer.PointLights.Clear();
        List<PointLight>? all = null;
        lock (_lock)
        {
            foreach (var scene in _scenes.Values)
                if (scene.Lights.Count > 0) (all ??= new()).AddRange(scene.Lights);
        }
        if (all is not null)
        {
            if (all.Count <= GlRenderer.MaxPointLights) _renderer.PointLights.AddRange(all);
            else _renderer.PointLights.AddRange(all.OrderBy(l => (l.Position - eyeWorld).LengthSquared).Take(GlRenderer.MaxPointLights));
        }
    }

    /// <summary>The eye's world-space position (Skyrim units, Z up) from the camera's mesh-space eye.</summary>
    public static TK WorldEye(TK meshEye)
    {
        var w = ReferencePlacement.ToWorldSpace(meshEye);
        return new TK(w.X, w.Y, w.Z);
    }

    /// <summary>Recomputes the wanted set around the camera's cell and reorders the queue
    /// nearest-first. GL thread.</summary>
    private void RefreshQueue()
    {
        lock (_lock)
        {
            _queue.Clear();
            for (int dy = -_radius; dy <= _radius; dy++)
                for (int dx = -_radius; dx <= _radius; dx++)
                {
                    var key = (_cameraCell.X + dx, _cameraCell.Y + dy);
                    if (_world.ByGrid.ContainsKey(key) && !_scenes.ContainsKey(key)) _queue.Add(key);
                }
            _queue.Sort((a, b) => Dist(a).CompareTo(Dist(b)));
            // Drop queued entries that are no longer wanted.
            _queue.RemoveAll(key => !Within(key, _radius));
            foreach (var key in _prepared.Keys.Where(key => !Within(key, _radius)).ToArray())
                _prepared.Remove(key);
        }
        int Dist((int X, int Y) key) => Math.Max(Math.Abs(key.X - _cameraCell.X), Math.Abs(key.Y - _cameraCell.Y));
    }

    private bool Within((int X, int Y) key, int radius) =>
        Math.Max(Math.Abs(key.X - _cameraCell.X), Math.Abs(key.Y - _cameraCell.Y)) <= radius;

    /// <summary>The prepare worker: one cell at a time, nearest-first, skipping cells that left
    /// the wanted set before their turn.</summary>
    private void WorkerLoop()
    {
        var ct = _cts.Token;
        while (!ct.IsCancellationRequested && !_disposed)
        {
            (int X, int Y)? next = null;
            lock (_lock)
            {
                for (int i = 0; i < _queue.Count; i++)
                {
                    var candidate = _queue[i];
                    if (_preparing.Contains(candidate) || _prepared.ContainsKey(candidate) || _scenes.ContainsKey(candidate)) continue;
                    next = candidate;
                    _preparing.Add(candidate);
                    break;
                }
            }
            if (next is null)
            {
                Thread.Sleep(50);
                continue;
            }
            var key = next.Value;
            try
            {
                var cell = _world.ByGrid[key];
                _log.LogMessage($"Preparing streamed cell {key.X}, {key.Y} ({cell.EditorId ?? cell.Key.ToString()}).");
                var prepared = _loader.Prepare(cell, _world, ring: false, lod: false, generation: 0,
                    progress: _ => { }, ct);
                lock (_lock)
                {
                    _preparing.Remove(key);
                    if (Within(key, _radius) && !_scenes.ContainsKey(key)) _prepared[key] = prepared;
                }
                _log.LogMessage($"Prepared streamed cell {key.X}, {key.Y} in {prepared.Clock.ElapsedMilliseconds} ms.");
            }
            catch (OperationCanceledException) { lock (_lock) _preparing.Remove(key); }
            catch (Exception ex)
            {
                lock (_lock) _preparing.Remove(key);
                _log.LogError($"Could not prepare cell {key.X}, {key.Y}", ex);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        try { _worker?.Wait(TimeSpan.FromSeconds(5)); } catch { }
        lock (_lock)
        {
            foreach (var scene in _scenes.Values) scene.Dispose();
            _scenes.Clear();
            _prepared.Clear();
        }
        _renderer.PointLights.Clear();
        _textures.Dispose();
        _cts.Dispose();
    }
}
