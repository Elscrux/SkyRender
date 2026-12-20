using System.Diagnostics;
using Mutagen.Bethesda.Plugins;
using SkyRender;
using SkyRender.Viewport.Animation;
using SkyRender.Viewport.Host;
using SkyRender.Viewport.Navmesh;
using SkyRender.Viewport.Scene;
using SkyRender.Viewport.Selection;
using SkyRender.World;
using TK = OpenTK.Mathematics.Vector3;

namespace SkyRender.CellDemo;

/// <summary>
/// The GL half of a loaded cell: uploads a <see cref="PreparedScene"/> into the renderer a slice at a
/// time (so the window keeps responding while a large exterior goes in), and owns every GL resource
/// that cell made. <see cref="Dispose"/> removes and frees all of it: the renderer's meshes and this
/// cell's textures. Every call is on the GL thread.
/// </summary>
internal sealed class GlScene : IDisposable
{
    /// <summary>The engine's textures for single-pass projected materials (snow, ash).</summary>
    public const string ProjectedNoise = @"textures\effects\projectednoise.dds";
    public const string ProjectedDiffuse = @"textures\effects\projecteddiffuse.dds";
    /// <summary>The engine default for fProjectedUVDiffuseNormalTilingScale (SkyrimPrefs.ini).</summary>
    private const float ProjectedTiling = 0.5f;

    private readonly GlRenderer _renderer;
    private readonly GameAssetResolver _resolver;
    private readonly AssetCache _assets;
    private readonly IRenderLogger _log;
    private readonly SceneGraph? _graph;
    private readonly ulong _idBase;
    private readonly List<ulong> _nodes = [];
    private readonly IEnumerator<string> _work;
    private readonly List<PointLight> _lights = new();
    // Everything this scene put into the renderer, so Dispose can remove and free exactly
    // its own share (a streaming renderer holds several cells at once — ClearMeshes would
    // take the neighbours down too).
    private readonly List<GlTerrainCell> _terrain = new();
    private readonly List<GlMesh> _water = new();
    private readonly List<GlMesh> _modelMeshes = new();
    private GlGrass? _grass;
    private SceneNode? _grassNode;
    private GlDistantLod? _lod;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly MaterialBindOptions _bind = new() { RenderMissingTextureAsWireframe = false };
    private readonly Action<SceneNode, FormKey?>? _referenceInstalled;
    private readonly SkyRender.Viewport.Landscape.LandscapeRegistry? _landscape;
    private readonly NavmeshRegistry? _navmesh;
    private readonly List<RecordKey> _navmeshKeys = [];
    private readonly bool _playNifAnimations;
    private bool _disposed;

    public GlScene(GlRenderer renderer, AssetCache assets, GameAssetResolver resolver, IRenderLogger log, PreparedScene scene,
        GlTextureManager? sharedTextures = null, bool applyEnvironment = true,
        SceneGraph? graph = null, ulong idBase = 0,
        Action<SceneNode, FormKey?>? referenceInstalled = null, bool playNifAnimations = false,
        SkyRender.Viewport.Landscape.LandscapeRegistry? landscape = null,
        NavmeshRegistry? navmesh = null)
    {
        _renderer = renderer;
        _resolver = resolver;
        _assets = assets;
        _log = log;
        _graph = graph;
        _idBase = idBase;
        _referenceInstalled = referenceInstalled;
        _landscape = landscape;
        _navmesh = navmesh;
        _playNifAnimations = playNifAnimations;
        Scene = scene;
        // An undo of a delete restores trigger nodes (Added); their box-rebuild
        // subscription died with the node's detach, so re-attach it here.
        if (graph is { } g) g.NodeChanged += args =>
        {
            if (args.Kind != NodeChangeKind.Added) return;
            if (_triggerMeshes.TryGetValue(args.Node.Id, out var entry))
                SubscribeTriggerRebuild(args.Node, entry.Mesh, entry.Color);
        };
        // A streaming host shares one texture manager across cells (shared textures upload
        // once and stay resident across unload/reload); a single-scene host gets its own,
        // freed with the scene.
        OwnsTextures = sharedTextures is null;
        Textures = sharedTextures ?? new GlTextureManager(assets, log);
        if (OwnsTextures) Textures.Initialize();

        if (applyEnvironment) ApplyEnvironmentAndSky(renderer, assets, resolver, log, Textures, scene.Data);
        renderer.EnableFrustumCulling = !StartupOptions.Current.NoCull;
        renderer.EnableMultiDrawIndirect = !StartupOptions.Current.NoMdi;
        if (applyEnvironment)
        {
            renderer.EnableShadows = scene.Data.SunShadows;
            renderer.ShadowBounds = null;
            renderer.PointLights.Clear();
        }
        foreach (var l in scene.Data.Lights)
            _lights.Add(new PointLight(ReferencePlacement.ToMeshSpace(l.Position), new TK(l.Color.X, l.Color.Y, l.Color.Z), l.Radius)
            {
                CastsShadow = l.CastsShadow,
            });
        _work = Install().GetEnumerator();
    }

    /// <summary>The cell's light: weather or cell lighting, image space, fog, sky. Global renderer
    /// state — a streaming host calls this for the cell the camera is in, not for every cell.</summary>
    public static void ApplyEnvironmentAndSky(GlRenderer renderer, AssetCache assets, GameAssetResolver resolver,
        IRenderLogger log, GlTextureManager textures, SceneData data)
    {
        renderer.ApplyEnvironment(data.Environment);
        if (data.Sky is { } sky)
        {
            var load = GlWorldFactory.LoaderFor(textures);
            var paths = sky.Clouds.Select(c => c.TexturePath)
                .Concat(sky.Moons.Select(m => m.TexturePath))
                .Concat(new[] { sky.Sun?.DiscTexturePath, sky.Sun?.GlareTexturePath, sky.Stars?.TexturePath })
                .Where(p => p is not null).Distinct();
            foreach (var p in paths)
                if (load(p!) is null) log.LogMessage($"sky texture not found: {p}");
            log.LogMessage($"sky: {sky.Clouds.Count} cloud layer(s), sun {(sky.Sun is null ? "none" : "yes")}, " +
                $"{sky.Moons.Count} moon(s), stars {sky.Stars?.Visibility ?? 0f:0.##}");
            // The cards the game draws cloud layers on; without them each layer covers the whole sky.
            SkyCloudCards? cards = sky.CloudCards;
            if (cards is null && sky.Clouds.Count > 0)
            {
                cards = assets.ResolveAssetPath(SkyCloudCards.GamePath) is { } cardPath
                    && NifFileLoader.TryReadBytes(cardPath, resolver) is { } cardBytes ? SkyCloudCards.FromNif(cardBytes) : null;
                log.LogMessage(cards is null ? $"sky: {SkyCloudCards.GamePath} not loaded; cloud layers cover the whole sky"
                    : $"sky: {cards.Cards.Count} cloud card(s) from {SkyCloudCards.GamePath}");
            }
            foreach (var c in sky.Clouds)
                log.LogMessage($"  cloud {c.TexturePath}: card {(c.Card is int i && cards is not null && i < cards.Cards.Count ? $"{i} {cards.Cards[i].Name}" : "none (whole sky)")}, " +
                    $"colour ({c.Color.X:0.##}, {c.Color.Y:0.##}, {c.Color.Z:0.##}), alpha {c.Alpha:0.##}, speed ({c.Speed.X:0.###}, {c.Speed.Y:0.###})");
            renderer.Sky = sky with { LoadTexture = load, CloudCards = cards };
        }
        else renderer.Sky = null;
    }

    public PreparedScene Scene { get; }
    public GlTextureManager Textures { get; }
    /// <summary>True when this scene created (and owns) its texture manager; a streaming host
    /// shares one across cells and disposes it itself.</summary>
    public bool OwnsTextures { get; }
    /// <summary>The cell's point lights, for a streaming host that aggregates every loaded
    /// cell's lights into the renderer's set.</summary>
    public IReadOnlyList<PointLight> Lights => _lights;
    public bool Installed { get; private set; }
    public int MeshCount { get; private set; }
    public int ShapesSkipped { get; private set; }
    public double InstallMs { get; private set; }
    public string Stage { get; private set; } = "starting";

    /// <summary>Runs installation work for about <paramref name="budgetMs"/>. True once everything is in.</summary>
    public bool Step(double budgetMs)
    {
        if (Installed || _disposed) return Installed;
        var slice = Stopwatch.StartNew();
        while (slice.Elapsed.TotalMilliseconds < budgetMs)
        {
            if (!_work.MoveNext())
            {
                Installed = true;
                InstallMs = _clock.Elapsed.TotalMilliseconds;
                break;
            }
            Stage = _work.Current;
        }
        return Installed;
    }

    /// <summary>The installation, one yield per unit of work.</summary>
    private IEnumerable<string> Install()
    {
        var data = Scene.Data;
        if (_navmesh is { } navmesh)
            foreach (var state in data.Navmeshes)
            {
                navmesh.Register(state);
                _navmeshKeys.Add(state.Key);
            }
        uint terrainIndex = 0;
        foreach (var cell in data.Terrain)
        {
            var terrain = GlWorldFactory.CreateTerrain(cell, Textures);
            terrain.AddTo(_renderer);
            _terrain.Add(terrain);
            if (AddNode(NodeKind.Terrain, $"terrain {cell.GridX}, {cell.GridY}", 0x80000u + terrainIndex++) is { } terrainNode)
            {
                foreach (var m in terrain.Meshes) terrainNode.AddShape(m, null);
                // The landscape tool and the host API address terrain through the session's
                // registry; the cell's plain data is what the tools edit.
                _landscape?.Register(cell, terrain, terrainNode.Id);
            }
            MeshCount += 4;
            yield return "terrain";
        }

        var ground = new TerrainHeightField(data.Terrain);
        uint waterIndex = 0;
        foreach (var surface in data.Water)
        {
            var water = GlWorldFactory.CreateWater(surface, ground, Textures);
            _renderer.AddMesh(water);
            _water.Add(water);
            if (AddNode(NodeKind.Water, "water", 0x90000u + waterIndex++) is { } waterNode)
                waterNode.AddShape(water, null);
            // The flow brush paints the surface's flowmap through the session's registry.
            _landscape?.RegisterWater(surface, water);
            MeshCount++;
            yield return "water";
        }

        int done = 0;
        foreach (var placed in data.Models)
        {
            if (Scene.Models.TryGetValue(placed.ModelPath, out var model)) AddModel(placed, model, done);
            if (++done % 4 == 0) yield return $"objects {done}/{data.Models.Count}";
        }

        int marker = 0;
        foreach (var placed in data.Markers)
        {
            AddMarker(placed, marker);
            if (++marker % 8 == 0) yield return $"markers {marker}/{data.Markers.Count}";
        }

        int trigger = 0;
        foreach (var placed in data.Triggers)
        {
            AddTrigger(placed, trigger);
            if (++trigger % 8 == 0) yield return $"triggers {trigger}/{data.Triggers.Count}";
        }

        int roomBound = 0;
        foreach (var bound in data.RoomBounds)
        {
            AddRoomBound(bound, roomBound);
            if (++roomBound % 8 == 0) yield return $"room bounds {roomBound}/{data.RoomBounds.Count}";
        }

        int teleport = 0;
        foreach (var placed in data.Teleports)
        {
            AddTeleport(placed, teleport);
            if (++teleport % 8 == 0) yield return $"teleports {teleport}/{data.Teleports.Count}";
        }

        int decal = 0;
        foreach (var placed in data.Decals)
        {
            AddDecal(placed, decal);
            if (++decal % 8 == 0) yield return $"decals {decal}/{data.Decals.Count}";
        }

        if (Scene.Grass is { } placement)
        {
            var grass = GlWorldFactory.CreateGrass(placement, CreateGrassShapes);
            grass.AddTo(_renderer);
            _grass = grass;
            if (AddNode(NodeKind.Grass, "grass", 0xA0000u) is { } grassNode)
            {
                _grassNode = grassNode;
                foreach (var m in grass.Meshes) grassNode.AddShape(m, null);
            }
            MeshCount += grass.Meshes.Count;
            GrassInstances = grass.InstancesDrawn;
            yield return "grass";
        }

        if (Scene.Lod is { Problem: null } lod)
        {
            var glLod = GlWorldFactory.CreateDistantLod(lod, Textures, data.LodWater);
            glLod.AddTo(_renderer);
            _lod = glLod;
            if (AddNode(NodeKind.Lod, "distant LOD", 0xB0000u) is { } lodNode)
                foreach (var m in glLod.Meshes) lodNode.AddShape(m, null);
            _renderer.SetLodLoadedCells(SceneLoader.LiveLodCut ? data.LoadedCells : Array.Empty<(int, int)>());
            MeshCount += glLod.Meshes.Count;
            yield return "distant LOD";
        }
    }

    public int GrassInstances { get; private set; }

    /// <summary>Builds one grass type's instanced meshes from the scene's parsed grass models.
    /// A model the scene never read (a texture painted after the scene loaded can bring grass
    /// types the prepare pass never saw) is resolved and parsed here, once, into the scene's
    /// model cache. Returns null when the model can't be provided (the type draws nothing).</summary>
    private IReadOnlyList<GlMesh>? CreateGrassShapes(GrassType type)
    {
        if (!Scene.GrassModels.TryGetValue(type.ModelPath, out var shapes))
        {
            if (_assets.ResolveAssetPath(type.ModelPath) is not { } disk) return null;
            try { Scene.GrassModels[type.ModelPath] = shapes = _assets.MeshBuilder.BuildFromFile(disk, ct: CancellationToken.None); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _log.LogError("Could not read grass model " + type.ModelPath, ex); return null; }
        }
        var meshes = new List<GlMesh>();
        foreach (var b in shapes)
        {
            if (b.Positions.Length == 0 || b.Indices.Length == 0 || b.HasEffectShader) continue;
            var gm = GlMeshFactory.Create(b);
            gm.HasVertexColors = b.VertexColors is { Length: > 0 };
            gm.IsDoubleSided = b.IsDoubleSided;
            gm.DiffuseTexture = b.TexturePaths.TryGetValue(0, out var d) && d.Length > 0 ? Textures.LoadTexture(d) : Textures.WhiteTexture;
            // The NIF's own alpha-test threshold; 128 (the usual cutout reference) when it has none.
            gm.AlphaThreshold = b.HasAlphaTest ? b.AlphaThreshold : 128f / 255f;
            meshes.Add(gm);
        }
        return meshes;
    }

    /// <summary>Re-places and rebuilds the scene's grass after a landscape edit: heights,
    /// slopes and texture shares come from the cells' live data. Call on the GL thread,
    /// after the edited cell's terrain meshes were re-uploaded.</summary>
    public void RefreshGrass()
    {
        if (_disposed || !Installed || Scene.Grass is null || Scene.Data.Terrain.Count == 0) return;
        var placement = GrassPlacer.Place(Scene.Data.Terrain, new GrassSettings(),
            c => Scene.Data.WaterHeights.TryGetValue((c.GridX, c.GridY), out var h) ? h : null);
        _grass?.RemoveFrom(_renderer);
        MeshCount -= _grass?.Meshes.Count ?? 0;
        _grass?.Dispose();
        var grass = GlWorldFactory.CreateGrass(placement, CreateGrassShapes);
        grass.AddTo(_renderer);
        _grass = grass;
        GrassInstances = grass.InstancesDrawn;
        MeshCount += grass.Meshes.Count;
        if (_grassNode is { } node)
        {
            node.ClearShapes(_renderer);
            foreach (var m in grass.Meshes) node.AddShape(m, null);
        }
    }

    /// <summary>Applies a landscape edit to this scene: re-uploads the cell's terrain quadrant
    /// meshes (heights and paint weights) and re-places the grass, which grows by height,
    /// slope and paint. Call on the GL thread. A cell this scene does not carry is a no-op.</summary>
    public void RefreshLandscape(TerrainCell cell)
    {
        if (_disposed) return;
        foreach (var gpu in _terrain)
            if (gpu.Cell == cell)
                GlWorldFactory.RefreshTerrain(gpu, GlWorldFactory.LoaderFor(Textures), Textures.WhiteTexture, Textures.MissingTexture);
        RefreshGrass();
    }

    private void AddModel(PlacedModel placed, PreparedModel model, int modelIndex)
    {
        var transform = ReferencePlacement.ModelTransform(placed.Position, placed.Rotation, placed.Scale, model.Root);
        // The pick rule: the effect-shader shapes (mist, fog, clouds, glow — often
        // cell-spanning) are never pickable; clicks pass through them to the model's
        // lighting shapes, its EditorMarker pick handle, or whatever else lies behind —
        // except on a marker-flagged reference (XMarker, XMarkerHeading, flow markers,
        // ...), whose whole model, effect-shader visuals included, is the marker gizmo
        // and stays pickable with the editor-markers toggle.
        var shapes = new List<(GlMesh Mesh, string ShapeName, bool Pickable, NifMeshBuilder.BuiltMesh Built)>();
        foreach (var b in model.Shapes)
        {
            if (b.Positions.Length == 0 || b.Indices.Length == 0) { ShapesSkipped++; continue; }
            var isEditorMarker = EditorMarkerPickRule.IsEditorMarkerShape(b.ShapeName);
            // A lighting shape with a normal map in its diffuse slot (a heat-shimmer plane, for one)
            // only draws normal-map colours here: the engine refracts through it, SkyRender does not.
            if (!b.HasEffectShader && b.TexturePaths.TryGetValue(0, out var slot0)
                && slot0.EndsWith("_n.dds", StringComparison.OrdinalIgnoreCase)) { ShapesSkipped++; continue; }

            // Straight into the renderer's shared geometry pool: no private VAO/VBO/EBO
            // and no adoption readback at AddMesh. Null before Initialize falls back to
            // the private-buffer path, which AddMesh adoption then pools.
            var mesh = GlMeshFactory.Create(b, _renderer.GeometryPool);
            NifMaterialBinder.Bind(Textures, _resolver, mesh, b, b.TexturePaths, _bind);
            mesh.ModelTransform = transform;
            if (placed.InitiallyDisabled)
            {
                // A reference the game would not enable at start: drawn and pickable only
                // while the renderer's ShowDisabledRefs toggle is on (the viewport's view
                // options toggle it) — the game-accurate default view hides it.
                mesh.IsInitiallyDisabled = true;
            }
            if (isEditorMarker || placed.IsMarker)
            {
                // Editor marker geometry: the NIF's own EditorMarker pick handles and the
                // meshes of marker-flagged references. Registered (lifetime + CPU geometry
                // stay managed) but drawn only while the renderer's ShowEditorMarkers toggle
                // is on — the game hides these shapes. The viewport's picker picks them only
                // then, too.
                mesh.IsEditorMarker = true;
            }
            else if (placed.Cover is { } c && !b.HasEffectShader)
            {
                mesh.HasProjectedMaterial = true;
                mesh.ProjectedDirection = System.Numerics.Vector3.UnitY;
                // Max angle 90: the angle fold under-covers against the game (judged in game).
                mesh.ProjectedParams = GlMesh.ProjectedParamsFor(c.FalloffScale, c.FalloffBias, c.NoiseUvScale, 90f);
                mesh.ProjectedColor = c.Color;
                mesh.ProjectedDiffuseTiling = ProjectedTiling;
                mesh.ProjectedNoiseTexture = Textures.LoadTexture(ProjectedNoise);
                mesh.ProjectedDiffuseTexture = Textures.LoadTexture(ProjectedDiffuse);
            }
            _renderer.AddMesh(mesh);
            _modelMeshes.Add(mesh);
            shapes.Add((mesh, b.ShapeName,
                EditorMarkerPickRule.IsPickable(b.ShapeName, b.HasEffectShader, placed.IsMarker), b));
            MeshCount++;
        }

        if (shapes.Count > 0 && AddNode(placed.IsMarker ? NodeKind.Marker : NodeKind.Model,
                placed.BaseLabel, (uint)modelIndex) is { } node)
        {
            _referenceInstalled?.Invoke(node, placed.Key);
            foreach (var (mesh, shapeName, pickable, built) in shapes)
            {
                var shape = node.AddShape(mesh, shapeName);
                shape.Pickable = pickable;
                if (built.NodeChain is { } chain) shape.AnimationChain = chain;
            }
            // The node's placement: what the gizmo edits and the host reads back. The model's
            // root transform is undone by the placement itself (a placed reference does not
            // take it), so the node stores it for later edits.
            node.SetPlacement(new NodePlacement(placed.Position, placed.Rotation, placed.Scale), model.Root);
            // The model's parsed clips are the node's animation list; the view option (or a
            // host's PlayAnimation call) decides whether one plays.
            node.SetAnimations(model.Clips);
            if (_playNifAnimations) node.PlayAnimation(model.Clips.FirstOrDefault()?.Name);
            // A reference that draws nothing but effect shaders (mist, fog, clouds, glow)
            // has no pickable shape left: give it a bounds box around the model as its pick
            // handle, the same editor-visual treatment as the marker gizmos. The box is
            // drawn as a depth-tested wireframe outline by EffectBoundsOverlay (edges,
            // thicker corners) — never as filled faces, which would tint the whole view on
            // a cell-spanning cloud. Picking matches the drawing: PickEdges makes only the
            // box's wireframe edges clickable (a few pixels wide), so a click through the
            // box's empty interior goes to whatever geometry is visible there, in the same
            // depth order — the box never swallows clicks on the model inside it.
            // Marker-flagged references (XMarker, XMarkerHeading, flow markers, idle
            // markers, ...) never get one: their model is the marker gizmo and its shapes
            // are pickable editor markers (above), so a box around them would just be an
            // outline over the marker.
            if (!placed.IsMarker && shapes.All(s => !s.Pickable))
            {
                var box = EffectBoundsBox(model.Shapes);
                if (box is { } boundsMesh)
                {
                    if (placed.InitiallyDisabled) boundsMesh.IsInitiallyDisabled = true;
                    var boundsShape = node.AddShape(boundsMesh, "bounds");
                    boundsShape.Pickable = true;
                    boundsShape.PickEdges = true;
                    MeshCount++;
                }
            }
        }
    }

    /// <summary>The bounds box around everything a model draws (its shapes' CPU bounds in
    /// model-root space, the same space the shapes' vertices live in), with its geometry
    /// centred on the model's bounds so it moves with the node like any other shape.
    /// CPU-only — the renderer never draws it; EffectBoundsOverlay draws the box's outline
    /// and the shape's PickEdges makes that outline (its edges) the clickable handle, so
    /// the box's interior stays transparent to picks. Null when the shapes carry no CPU
    /// geometry to bound.</summary>
    private static GlMesh? EffectBoundsBox(IReadOnlyList<NifMeshBuilder.BuiltMesh> shapes)
    {
        var min = new OpenTK.Mathematics.Vector3(float.MaxValue);
        var max = new OpenTK.Mathematics.Vector3(float.MinValue);
        bool any = false;
        foreach (var b in shapes)
        {
            foreach (var p in b.Positions)
            {
                any = true;
                min = OpenTK.Mathematics.Vector3.ComponentMin(min, new OpenTK.Mathematics.Vector3(p.X, p.Y, p.Z));
                max = OpenTK.Mathematics.Vector3.ComponentMax(max, new OpenTK.Mathematics.Vector3(p.X, p.Y, p.Z));
            }
        }
        if (!any) return null;
        var center = (min + max) / 2f;
        var halfExtents = OpenTK.Mathematics.Vector3.ComponentMax(max - center, new OpenTK.Mathematics.Vector3(1f));
        var (positions, _, indices) = SkyRender.Viewport.Editing.BoxMeshGeometry.CreateGeometry(
            new System.Numerics.Vector3(halfExtents.X, halfExtents.Y, halfExtents.Z));
        var offset = new System.Numerics.Vector3(center.X, center.Y, center.Z);
        for (int i = 0; i < positions.Length; i++) positions[i] += offset;
        return new GlMesh
        {
            CpuPositions = positions,
            CpuIndices = indices,
            IsEditorMarker = true,
            HostData = EffectBoundsOverlay.BoundsTag,
        };
    }

    /// <summary>Installs one placed editor marker (a marker-flagged reference: COCMarkerHeading,
    /// xMarkers, ...). These references have no model — the Creation Kit draws them as coloured
    /// gizmos, the game draws nothing. SkyRender draws a small tinted box flagged
    /// <see cref="GlMesh.IsEditorMarker"/>: hidden unless the renderer's ShowEditorMarkers
    /// toggle is on (the viewport's M action), pickable either way, so a click selects the
    /// reference through its marker. The node kind is <see cref="NodeKind.Marker"/>.</summary>
    private void AddMarker(PlacedMarker marker, int markerIndex)
    {
        var mesh = MarkerBoxMesh(marker.Label);
        if (marker.InitiallyDisabled) mesh.IsInitiallyDisabled = true;
        mesh.ModelTransform = ReferencePlacement.ModelTransform(marker.Position, marker.Rotation, 1f);
        _renderer.AddMesh(mesh);
        _modelMeshes.Add(mesh);
        if (AddNode(NodeKind.Marker, marker.Label, (uint)(0xC0000u + markerIndex)) is { } node)
        {
            node.AddShape(mesh, marker.Label);
            node.SetPlacement(new NodePlacement(marker.Position, marker.Rotation, 1f));
        }
        MeshCount++;
    }

    /// <summary>The marker gizmo: a 50-unit cube, emissive in the marker colour (green for
    /// the coc entry marker, red for quest xMarkers, amber otherwise — the CK's colour
    /// convention, roughly). Emissive, not tinted: the shader's no-diffuse path leaves the
    /// base colour black, and a tint only multiplies it.</summary>
    private static GlMesh MarkerBoxMesh(string label)
    {
        var tint = label.Contains("COCMarker", StringComparison.OrdinalIgnoreCase) ? new System.Numerics.Vector3(0.3f, 1f, 0.3f)
            : label.Contains("XMarker", StringComparison.OrdinalIgnoreCase) ? new System.Numerics.Vector3(1f, 0.25f, 0.25f)
            : new System.Numerics.Vector3(1f, 0.8f, 0.2f);
        var mesh = BoxMesh(new System.Numerics.Vector3(25f));
        // No diffuse texture: sampling the unbound unit 0 reads black, which kills the
        // emissive term too (it multiplies the albedo). Take the shader's neutral-gray
        // fallback instead so the emissive colour shows.
        mesh.DiffuseEnabled = false;
        mesh.HasEmissive = true;
        mesh.EmissiveColor = tint;
        mesh.EmissiveMultiple = 1f;
        mesh.IsEditorMarker = true;
        return mesh;
    }

    /// <summary>One reference's trigger box (its XPRM primitive): a translucent solid in the
    /// primitive's CK colour, sized by its half extents. Alpha-blended, so it never writes
    /// depth and the scene shows through; the vertex colour carries the primitive's colour and
    /// the emissive term keeps it readable in shadow. Drawn while the marker toggle is on,
    /// pickable then too.</summary>
    private static GlMesh TriggerBoxMesh(PlacedTrigger trigger)
    {
        var color = new System.Numerics.Vector4(trigger.Color.X, trigger.Color.Y, trigger.Color.Z, 1f);
        // The XPRM bounds are the reference's local extents in Z-up axes; the box vertices
        // must be in mesh-space local axes (mesh Y is Z-up Z, mesh Z is -Z-up Y) or the
        // placement transform reads the Y and Z extents swapped and turns the box about the
        // wrong axes. Symmetric extents, so the sign of the last swap is irrelevant.
        var halfExtents = new System.Numerics.Vector3(
            trigger.HalfExtents.X, trigger.HalfExtents.Z, trigger.HalfExtents.Y);
        var mesh = BoxMesh(halfExtents, Enumerable.Repeat(color, 24).ToArray());
        // No diffuse texture: sampling the unbound unit 0 reads black, which kills both the
        // vertex colour and the emissive term (both multiply the albedo). Take the shader's
        // neutral-gray fallback instead so the primitive's colour shows.
        mesh.DiffuseEnabled = false;
        mesh.HasVertexColors = true;
        mesh.HasAlphaBlend = true;
        mesh.MaterialAlpha = 0.3f;
        // Double-sided: the editor camera is often inside a room-sized trigger box, and a
        // single-sided box vanishes the moment the camera crosses a face.
        mesh.IsDoubleSided = true;
        mesh.HasEmissive = true;
        mesh.EmissiveColor = trigger.Color;
        mesh.EmissiveMultiple = 1f;
        mesh.IsEditorMarker = true;
        return mesh;
    }

    /// <summary>Installs one reference's trigger box visual. The node carries the primitive's
    /// half extents (<see cref="SceneNode.Bounds"/>) so the gizmo's face handles can edit
    /// them; a bounds change rebuilds the box's vertices in place and the host syncs the
    /// record from the <see cref="NodeChangeKind.BoundsChanged"/> event.</summary>
    private void AddTrigger(PlacedTrigger trigger, int triggerIndex)
    {
        var mesh = TriggerBoxMesh(trigger);
        if (trigger.InitiallyDisabled) mesh.IsInitiallyDisabled = true;
        mesh.ModelTransform = ReferencePlacement.ModelTransform(trigger.Position, trigger.Rotation, 1f);
        _renderer.AddMesh(mesh);
        _modelMeshes.Add(mesh);
        if (AddNode(NodeKind.Marker, trigger.Label + " trigger", (uint)(0xD0000u + triggerIndex)) is { } node)
        {
            node.AddShape(mesh, "trigger");
            node.SetPlacement(new NodePlacement(trigger.Position, trigger.Rotation, 1f));
            node.SetBounds(trigger.HalfExtents);
            SubscribeTriggerRebuild(node, mesh,
                new System.Numerics.Vector4(trigger.Color.X, trigger.Color.Y, trigger.Color.Z, 1f));
            // The trigger reference registers under its FormKey like a model reference, so
            // picking the box names the reference and the host API can address it (and edit
            // its bounds through UpdateReference).
            _referenceInstalled?.Invoke(node, trigger.Key);
        }
        MeshCount++;
    }

    /// <summary>The trigger box's mesh rebuilds in place when the node's bounds change (a
    /// face-handle or scale drag). Tracked per node so an undo of a delete can re-subscribe
    /// it — the node's event handlers are cleared when the node leaves the graph.</summary>
    private readonly Dictionary<ulong, (GlMesh Mesh, System.Numerics.Vector4 Color)> _triggerMeshes = new();

    private void SubscribeTriggerRebuild(SceneNode node, GlMesh mesh, System.Numerics.Vector4 color)
    {
        _triggerMeshes[node.Id] = (mesh, color);
        node.Changed += (sender, args) =>
        {
            if (args.Kind != NodeChangeKind.BoundsChanged || args.Node.Bounds is not { } bounds) return;
            // The box's vertices are in mesh-space axes: (x, y, z) → (x, z, y).
            SkyRender.Viewport.Editing.BoxMeshGeometry.Resize(mesh,
                new System.Numerics.Vector3(bounds.X, bounds.Z, bounds.Y),
                Enumerable.Repeat(color, 24).ToArray());
        };
    }

    /// <summary>Installs one placed room bound (a <c>RoomMarker</c> or <c>PortalMarker</c>
    /// reference's XPRM box — the cell's rooms-and-portals data). Like the effect bounds box
    /// it is a CPU-only pick handle the renderer never draws: the room-bounds overlay draws
    /// its wireframe outline (edges, thicker corners) and <see cref="SceneShape.PickEdges"/>
    /// makes only that outline clickable, so a room-sized box never swallows clicks inside
    /// it. The node carries the primitive's half extents (<see cref="SceneNode.Bounds"/>), so
    /// the gizmo's face handles can edit them the way a trigger's are; its box rebuilds in
    /// place on a bounds change. The host shows and picks them only under its room-bounds
    /// toggle (<see cref="GlMesh.IsRoomBound"/>).</summary>
    private void AddRoomBound(PlacedRoomBound bound, int boundIndex)
    {
        var mesh = RoomBoundMesh(bound);
        if (bound.InitiallyDisabled) mesh.IsInitiallyDisabled = true;
        mesh.ModelTransform = ReferencePlacement.ModelTransform(bound.Position, bound.Rotation, 1f);
        if (AddNode(NodeKind.Marker, bound.Label + (bound.IsPortal ? " portal bounds" : " room bounds"),
                (uint)(0x100000u + boundIndex)) is { } node)
        {
            var shape = node.AddShape(mesh, "room bounds");
            shape.Pickable = true;
            shape.PickEdges = true;
            node.SetPlacement(new NodePlacement(bound.Position, bound.Rotation, 1f));
            node.SetBounds(bound.HalfExtents);
            SubscribeTriggerRebuild(node, mesh,
                new System.Numerics.Vector4(bound.Color.X, bound.Color.Y, bound.Color.Z, 1f));
            _referenceInstalled?.Invoke(node, bound.Key);
        }
        MeshCount++;
    }

    /// <summary>A room bound's box as a CPU-only handle: corners at ± the primitive's half
    /// extents in mesh-space axes (the same (x, z, y) mapping a trigger box uses), tagged
    /// with the colour the room-bounds overlay draws (<see cref="RoomBoundsOverlay.Handle"/>)
    /// and flagged <see cref="GlMesh.IsRoomBound"/> for the picker's view toggle.</summary>
    private static GlMesh RoomBoundMesh(PlacedRoomBound bound)
    {
        var halfExtents = new System.Numerics.Vector3(bound.HalfExtents.X, bound.HalfExtents.Z, bound.HalfExtents.Y);
        var (positions, _, indices) = SkyRender.Viewport.Editing.BoxMeshGeometry.CreateGeometry(halfExtents);
        return new GlMesh
        {
            CpuPositions = positions,
            CpuIndices = indices,
            IsRoomBound = true,
            HostData = new RoomBoundsOverlay.Handle(
                new OpenTK.Mathematics.Vector3(bound.Color.X, bound.Color.Y, bound.Color.Z)),
        };
    }

    /// <summary>Installs one incoming-teleport marker: a load door elsewhere whose destination
    /// lands in this cell, drawn at the arrival point as the CK's teleport board
    /// (<c>meshes\markerteleport.nif</c>, or the gizmo box when that model is missing). Flagged
    /// <see cref="GlMesh.IsEditorMarker"/>: drawn and pickable only while the marker toggle is
    /// on. The node's <see cref="SceneNode.Tag"/> carries the <see cref="TeleportLink"/> back
    /// to the source door, so a click can navigate to the cell it leads from.</summary>
    private void AddTeleport(PlacedTeleport placed, int teleportIndex)
    {
        var link = new TeleportLink(placed.DoorKey, placed.DoorLabel, placed.CellKey, placed.CellDisplay, placed.DoorPosition);
        if (Scene.Models.TryGetValue(SceneData.TeleportMarkerModel, out var model))
        {
            var transform = ReferencePlacement.ModelTransform(placed.Position, placed.Rotation, 1f);
            var shapes = new List<GlMesh>();
            foreach (var b in model.Shapes)
            {
                if (b.Positions.Length == 0 || b.Indices.Length == 0) { ShapesSkipped++; continue; }
                var mesh = GlMeshFactory.Create(b, _renderer.GeometryPool);
                NifMaterialBinder.Bind(Textures, _resolver, mesh, b, b.TexturePaths, _bind);
                mesh.ModelTransform = transform;
                mesh.IsEditorMarker = true;
                _renderer.AddMesh(mesh);
                _modelMeshes.Add(mesh);
                shapes.Add(mesh);
                MeshCount++;
            }
            if (AddNode(NodeKind.Marker, placed.Label, (uint)(0xE0000u + teleportIndex)) is { } node)
            {
                node.Tag = link;
                foreach (var mesh in shapes) node.AddShape(mesh, null);
                node.SetPlacement(new NodePlacement(placed.Position, placed.Rotation, 1f));
            }
            return;
        }
        // The teleport board model is missing: the gizmo box stands in (cyan, the CK's
        // teleport-marker colour is a green board, but a distinct colour reads better here).
        var box = MarkerBoxMesh("Teleport");
        box.EmissiveColor = new System.Numerics.Vector3(0.2f, 0.9f, 1f);
        box.ModelTransform = ReferencePlacement.ModelTransform(placed.Position, placed.Rotation, 1f);
        _renderer.AddMesh(box);
        _modelMeshes.Add(box);
        if (AddNode(NodeKind.Marker, placed.Label, (uint)(0xE0000u + teleportIndex)) is { } boxNode)
        {
            boxNode.Tag = link;
            boxNode.AddShape(box, null);
            boxNode.SetPlacement(new NodePlacement(placed.Position, placed.Rotation, 1f));
        }
        MeshCount++;
    }

    /// <summary>An axis-aligned box mesh with per-face normals, corners at ±<paramref
    /// name="halfExtents"/>, wound counter-clockwise seen from outside. No material: the
    /// caller sets emissive, vertex-colour or alpha state.</summary>
    private static GlMesh BoxMesh(System.Numerics.Vector3 halfExtents, System.Numerics.Vector4[]? vertexColors = null)
        => SkyRender.Viewport.Editing.BoxMeshGeometry.Create(halfExtents, vertexColors);

    /// <summary>Installs one placed decal (a reference whose base is a texture set): a ground
    /// quad at the reference's position, textured with the set's diffuse, alpha-blended and
    /// drawn in the renderer's decal pass (no depth write, like the NIF decal shapes). Sized
    /// by the decal data's max width/height — the game randomizes between min and max; the
    /// editor draws the max deterministically. Pickable like any model, so a click selects
    /// the reference.</summary>
    private void AddDecal(PlacedDecal decal, int decalIndex)
    {
        var mesh = DecalQuadMesh(decal);
        if (decal.InitiallyDisabled) mesh.IsInitiallyDisabled = true;
        // The quad lies flat on the ground: only the reference's heading turns it. A placed
        // decal's own rotation orients the game's projection axis (a floor decal's ref is
        // often rotated ~90° about X), not the visual plane — the game projects the decal
        // onto the surface along that axis, which for a floor decal lands flat.
        mesh.ModelTransform = ReferencePlacement.ModelTransform(
            decal.Position, new System.Numerics.Vector3(0f, 0f, decal.Rotation.Z), 1f);
        _renderer.AddMesh(mesh);
        _modelMeshes.Add(mesh);
        if (AddNode(NodeKind.Model, decal.Label, (uint)(0xF0000u + decalIndex)) is { } node)
        {
            node.AddShape(mesh, "decal");
            node.SetPlacement(new NodePlacement(decal.Position, decal.Rotation, 1f));
            // The placement keeps the record's rotation (what the host syncs), but the quad
            // stays flat: after every transform edit the mesh transform is rewritten with the
            // heading only, the same subscription pattern the trigger box's rebuild uses.
            node.Changed += (sender, args) =>
            {
                if (args.Kind != NodeChangeKind.TransformChanged || args.Node.Placement is not { } p) return;
                mesh.ModelTransform = ReferencePlacement.ModelTransform(
                    p.Position, new System.Numerics.Vector3(0f, 0f, p.RotationRadians.Z), 1f);
            };
        }
        MeshCount++;
    }

    /// <summary>The decal quad: a horizontal quad in mesh-space axes (normal +Y, the world's
    /// up through <see cref="ReferencePlacement.ModelTransform"/>), spanning width along X and
    /// height along Z, UVs 0..1, wound CCW in the XZ plane seen from above (the same corner
    /// walk as BoxMeshGeometry's faces; the renderer keeps the GL default CCW front face).
    /// Lifted 1 unit along its normal: the reference sits on the surface it decals, and the
    /// quad must win the depth test against that surface (the game projects with a depth
    /// bias; the editor lifts).</summary>
    private GlMesh DecalQuadMesh(PlacedDecal decal)
    {
        const float lift = 1f;
        float hw = decal.Width / 2f, hh = decal.Height / 2f;
        var positions = new System.Numerics.Vector3[4]
        {
            new(-hw, lift, -hh), new(hw, lift, -hh), new(hw, lift, hh), new(-hw, lift, hh),
        };
        var normals = Enumerable.Repeat(new System.Numerics.Vector3(0, 1, 0), 4).ToArray();
        var uvs = new System.Numerics.Vector2[4] { new(0, 0), new(1, 0), new(1, 1), new(0, 1) };
        var tangents = Enumerable.Repeat(new System.Numerics.Vector3(1, 0, 0), 4).ToArray();
        var bitangents = Enumerable.Repeat(new System.Numerics.Vector3(0, 0, 1), 4).ToArray();
        var mesh = new GlMesh();
        var tint = new System.Numerics.Vector4(decal.Color.X, decal.Color.Y, decal.Color.Z, 1f);
        mesh.Upload(GlMeshFactory.Interleave(positions, normals, uvs, tangents, bitangents,
            Enumerable.Repeat(tint, 4).ToArray()), [0, 1, 2, 0, 2, 3]);
        mesh.CpuPositions = positions;
        mesh.CpuIndices = [0, 1, 2, 0, 2, 3];
        mesh.DiffuseTexture = decal.DiffusePath.Length > 0
            ? Textures.LoadTexture(decal.DiffusePath)
            : Textures.WhiteTexture;
        mesh.HasAlphaBlend = true;
        mesh.DepthWrite = false;
        mesh.IsDecal = true;
        return mesh;
    }

    /// <summary>Registers what this cell installed as a scene-graph node (one per placed
    /// reference, plus group nodes for terrain, water, grass and LOD). Null without a graph;
    /// the sub-id keeps the node ids unique within the cell's id range. Shapes are attached
    /// by the caller (group nodes with no labels, models with their shape names).</summary>
    private SceneNode? AddNode(NodeKind kind, string label, uint subId)
    {
        if (_graph is not { } graph) return null;
        var node = graph.AddNode(_idBase + subId, label, kind);
        _nodes.Add(node.Id);
        return node;
    }

    /// <summary>Per frame: the point lights nearest the eye, up to the renderer's limit.</summary>
    public void UpdateLights(TK eye)
    {
        if (_lights.Count == 0) return;
        _renderer.PointLights.Clear();
        if (_lights.Count <= GlRenderer.MaxPointLights) _renderer.PointLights.AddRange(_lights);
        else _renderer.PointLights.AddRange(_lights.OrderBy(l => (l.Position - eye).LengthSquared).Take(GlRenderer.MaxPointLights));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _work.Dispose();
        foreach (var key in _navmeshKeys) _navmesh?.Unregister(key);
        int meshes = MeshCount, textures = OwnsTextures ? Textures.OwnedTextureCount : 0;
        // The scene graph first: removing a node detaches its meshes from the renderer, so the
        // removals below become no-ops for everything this cell registered. The landscape
        // registry's entries go with the nodes (a no-op for non-terrain nodes).
        if (_graph is { } graph)
            foreach (var id in _nodes)
            {
                graph.RemoveNode(id);
                _landscape?.Unregister(id);
            }
        // Remove this cell's meshes from the renderer, then free them: the renderer holds
        // several cells in streaming mode, so ClearMeshes (which takes everything down) is
        // not an option here.
        foreach (var t in _terrain) t.RemoveFrom(_renderer);
        foreach (var w in _water) _renderer.RemoveMesh(w);
        foreach (var m in _modelMeshes) _renderer.RemoveMesh(m);
        _grass?.RemoveFrom(_renderer);
        _lod?.RemoveFrom(_renderer);
        foreach (var t in _terrain) foreach (var m in t.Meshes) m.Dispose();
        foreach (var w in _water) w.Dispose();
        foreach (var m in _modelMeshes) m.Dispose();
        if (_grass is { } g) foreach (var m in g.Meshes) m.Dispose();
        if (_lod is { } l) foreach (var m in l.Meshes) m.Dispose();
        if (OwnsTextures) Textures.Dispose();
        _log.LogMessage($"Released {meshes} mesh(es), {_nodes.Count} scene node(s) and {textures} texture(s) of {Scene.Data.Title}.");
    }
}
