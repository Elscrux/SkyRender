using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Skyrim;
using SkyRender.Viewport.Navmesh;
using SkyRender.World;
using TK = OpenTK.Mathematics.Vector3;

namespace SkyRender.CellDemo;

/// <summary>
/// The cell walk: reads one cell selection out of the load order into a <see cref="SceneData"/>.
/// <list type="bullet">
/// <item><b>References.</b> Every copy of each drawn cell, in load order, contributes the placed
/// objects (REFR) filed in it; a later copy of a reference replaces an earlier one and a deleted copy
/// removes it. For an exterior, the worldspace's persistent references (filed in its persistent cell)
/// join by position. NPCs and creatures (ACHR) are not read. References that start disabled, or
/// whose enable parent hides them, are read and marked <c>InitiallyDisabled</c> (the viewport's
/// ShowDisabledRefs toggle reveals them; the game-accurate default view hides them), as are editor
/// markers.</item>
/// <item><b>Base objects</b> come from the link cache (the winning record): their model, a light's
/// colour and radius, a static's projected material.</item>
/// <item><b>Terrain, water and grass</b> (exteriors): the winning LAND of each drawn cell with its
/// texture layers (LTEX -> TXST) and their grasses (LTEX -> GRAS); the cell's water (its own height
/// and type, else the worldspace's).</item>
/// <item><b>Light.</b> An exterior takes a weather: the most likely one of the cell's region, else of
/// the worldspace's climate, else SkyrimClear, in its day colours and image space, with the sun where
/// the climate puts it at noon. An interior takes its own lighting (XCLL, with what it inherits from
/// its lighting template), its image space and its placed lights.</item>
/// </list>
/// Values are copied out of the records; nothing here holds a Mutagen object after it returns.
/// </summary>
internal sealed class CellWalk
{
    // Record header flags (the CK's names): Deleted 0x20, Initially Disabled 0x800, Is Marker 0x800000.
    private const int InitiallyDisabledFlag = 0x800;
    private const int IsMarkerFlag = 0x00800000;
    /// <summary>The engine's default landscape texture (sDefaultLandDiffuseTexture): what it draws
    /// for a quadrant with no base layer and for a layer whose texture is zero.</summary>
    private const string DefaultLandDiffuse = @"textures\landscape\dirt02.dds";
    /// <summary>The base statics a room's bounds and its portals are placed as (the CK's
    /// rooms-and-portals editor). Their reference carries an XPRM primitive: a box for the
    /// room, a thin doorway box for the portal.</summary>
    private const string RoomMarkerEditorId = "RoomMarker";
    private const string PortalMarkerEditorId = "PortalMarker";
    /// <summary>Room bounds fall back to the colour RoomMarker placements carry in their XPRM
    /// (0, 128, 255 — blue); portal placements carry no colour, so they get the CK-ish amber.</summary>
    private static readonly Vector3 RoomBoundColor = new(0f, 128f / 255f, 1f);
    private static readonly Vector3 PortalBoundColor = new(1f, 0.85f, 0.2f);
    /// <summary>The weather used when neither region nor climate names one.</summary>
    private const string FallbackWeather = "SkyrimClear";
    /// <summary>The hour the sun is placed for; before 5 or from 21 the weather's night colours are used.</summary>
    public float GameHour { get; set; } = 12f;
    /// <summary>Build <see cref="SceneData.Sky"/> from the weather and climate (--sky).</summary>
    public bool BuildSky { get; set; }
    private bool Night => GameHour < 5f || GameHour >= 21f;
    /// <summary>The adapted luminance the image space's contrast pivots on: one frame has no eye
    /// adaptation history, so the value read at SkyrimClear noon stands in (SceneEnvironment).</summary>
    private const float AdaptedLuminance = 0.367f;
    /// <summary>The vertical field of view the game draws with at its default 80 degrees (16:9).</summary>
    public const float GameFieldOfView = 50.534f;

    private readonly GameData _game;
    private readonly IRenderLogger _log;
    // Per worldspace: its persistent references (winner per FormKey), built on first use.
    private readonly Dictionary<FormKey, Dictionary<FormKey, RefCopy>> _persistentByWorld = new();

    /// <summary>A weather (EditorID) to use for every exterior instead of the region's or climate's.</summary>
    public string? WeatherOverride { get; set; }

    /// <summary>The landscape write-back, when the host wired one up: the walk tells it
    /// which cell record each terrain grid came from, so a later edit can find the LAND
    /// record to override.</summary>
    public LandWriter? LandWriter { get; set; }

    /// <summary>The navmesh write-back, when the host wired one up: the walk tells it which
    /// cell (and worldspace) each navmesh record came from, so a later edit can find the
    /// record to override.</summary>
    public NavWriter? NavWriter { get; set; }

    public CellWalk(GameData game, IRenderLogger log)
    {
        _game = game;
        _log = log;
    }

    /// <summary>Decodes a game-relative DDS to BGRA32 pixels for the water flowmaps, or null
    /// when it doesn't resolve. The host wires this to its asset cache.</summary>
    public Func<string, DdsPixels?>? FlowmapLoader { get; set; }

    /// <summary>One placed reference's values as its winning copy states them. The trigger
    /// fields carry the reference's primitive (XPRM) when it has one: the trigger box's half
    /// extents and the CK display colour.</summary>
    private sealed record RefCopy(FormKey Key, FormKey Base, Vector3 Position, Vector3 Rotation, float Scale,
        bool InitiallyDisabled, FormKey? EnableParent, bool OppositeOfParent, float FadeOffset, float RadiusOffset,
        Vector3? TriggerHalfExtents = null, Vector3? TriggerColor = null);

    /// <param name="alsoCells">Exteriors: further grid squares of the worldspace to draw with the
    /// target (a map tile's rectangle), beside the ring.</param>
    public SceneData Build(CellEntry target, WorldEntry? world, bool ring, CancellationToken ct,
        IEnumerable<(int X, int Y)>? alsoCells = null)
    {
        var copies = _game.CellCopies(target.Key);
        if (copies.Count == 0) throw new InvalidOperationException("The cell is not in the load order: " + target.Display);
        var winner = copies[^1].Cell;

        // ---- which cells ---------------------------------------------------------------------
        var cells = new List<CellEntry> { target };
        if (!target.IsInterior && ring && world is not null && target.Grid is { } tg)
            for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    if ((dx != 0 || dy != 0) && world.ByGrid.TryGetValue((tg.X + dx, tg.Y + dy), out var n))
                        cells.Add(n);
        if (!target.IsInterior && world is not null && alsoCells is not null)
            foreach (var g in alsoCells)
                if (world.ByGrid.TryGetValue(g, out var extra) && !cells.Contains(extra))
                    cells.Add(extra);

        var scene = new SceneData
        {
            Title = target.Display,
            Interior = target.IsInterior,
            WinningPlugin = target.WinningPlugin,
            Environment = SceneEnvironment.VanillaClearDay,
        };

        // ---- references ----------------------------------------------------------------------
        var refs = new Dictionary<FormKey, RefCopy>();
        foreach (var cell in cells)
            foreach (var (_, copy) in _game.CellCopies(cell.Key))
            {
                ct.ThrowIfCancellationRequested();
                TakeRefs(copy.Temporary, refs);
                TakeRefs(copy.Persistent, refs);
            }
        if (!target.IsInterior && world is not null)
        {
            var squares = cells.Where(c => c.Grid is not null).Select(c => c.Grid!.Value).ToHashSet();
            foreach (var (key, r) in Persistent(world.Key, ct))
                if (!refs.ContainsKey(key) && squares.Contains(GridOf(r.Position)))
                    refs[key] = r;
            scene.LoadedCells.AddRange(squares);
        }

        var lights = new List<(RefCopy Ref, ILightGetter Light)>();
        (Vector3 Position, float Heading)? entry = null, doorEntry = null;
        var coverCache = new Dictionary<FormKey, ProjectedCover?>();
        foreach (var r in refs.Values)
        {
            ct.ThrowIfCancellationRequested();
            // Disabled at start (the flag, or an enable-parent chain that resolves disabled):
            // loaded and marked, so the viewport's ShowDisabledRefs toggle can reveal them;
            // the game-accurate default view keeps them hidden.
            bool disabled = !IsEnabled(r, refs, 0);
            // Incoming teleports: load doors elsewhere whose destination is this reference.
            // The marker draws at the arrival point while the marker toggle is on and carries
            // the link back to the source door, so a click can navigate to its cell.
            foreach (var t in _game.TeleportsTo(r.Key))
            {
                var sourceCell = _game.Cell(t.SourceCell);
                scene.Teleports.Add(new PlacedTeleport(t.Arrival, t.ArrivalRotation,
                    "Teleport: " + (sourceCell?.Display ?? t.SourceCell.ToString()),
                    t.SourceDoor.ToString(),
                    _game.Resolve<IPlaceableObjectGetter>(t.SourceDoor)?.EditorID ?? t.SourceDoor.ToString(),
                    t.SourceCell.ToString(),
                    sourceCell?.Display ?? t.SourceCell.ToString(),
                    t.SourceDoorPosition));
            }
            var baseRec = _game.Resolve<IPlaceableObjectGetter>(r.Base);
            if (baseRec is null) { scene.Skip("base object not found (or not a placeable object)"); continue; }
            if (baseRec is IAlchemicalApparatusGetter) { scene.Skip("alchemical apparatus is not supported by the game"); continue; }
            var label = baseRec.EditorID ?? baseRec.FormKey.ToString();
            // A reference with a primitive (XPRM) draws its trigger box: a box in
            // the primitive's CK colour, sized by its half extents.
            if (r.TriggerHalfExtents is { } halfExtents)
            {
                // A RoomMarker or PortalMarker placement is the cell's rooms-and-portals
                // data (the room's bounds, or the portal through the wall), not a trigger:
                // the viewport draws and picks it under its own room-bounds toggle, apart
                // from the editor markers the marker toggle covers.
                if (IsRoomBoundBase(label, out bool portal))
                {
                    var color = r.TriggerColor is { } c && c != Vector3.Zero
                        ? c : portal ? PortalBoundColor : RoomBoundColor;
                    scene.RoomBounds.Add(new PlacedRoomBound(r.Position, r.Rotation, halfExtents,
                        color, portal, label, disabled, r.Key));
                    continue;
                }
                scene.Triggers.Add(new PlacedTrigger(r.Position, r.Rotation, halfExtents,
                    r.TriggerColor ?? Vector3.One, label, disabled, r.Key));
            }
            // If not a trigger but a marker, draw the marker's model
            else if ((baseRec.MajorRecordFlagsRaw & IsMarkerFlag) != 0)
            {
                // The marker "coc" puts the player at: the best place to start an interior's view.
                if (string.Equals(baseRec.EditorID, "COCMarkerHeading", StringComparison.OrdinalIgnoreCase)) entry ??= (r.Position, r.Rotation.Z);
                // Markers load their model like any reference when the base carries one (the
                // CK's marker visuals live in the NIF); idle markers fall back to their
                // marker NIF; model-less markers get the synthetic gizmo box. Either way the
                // node is a NodeKind.Marker and its meshes are IsEditorMarker: hidden and
                // unpickable unless the marker toggle is on.
                if (baseRec is IModeledGetter markerModeled && markerModeled.Model?.File.GivenPath is { Length: > 0 } markerModel)
                {
                    scene.Models.Add(new PlacedModel(MeshPath(markerModel), r.Position, r.Rotation, r.Scale, label, null, IsMarker: true, InitiallyDisabled: disabled, Key: r.Key));
                }
                else if (MarkerFallbackModel(baseRec) is { } markerFallback)
                {
                    scene.Models.Add(new PlacedModel(MeshPath(markerFallback), r.Position, r.Rotation, r.Scale, label, null, IsMarker: true, InitiallyDisabled: disabled, Key: r.Key));
                } else
                {
                    scene.Markers.Add(new PlacedMarker(label, r.Position, r.Rotation, disabled));
                }
                continue;
            }
            if (baseRec is IDoorGetter && doorEntry is null && _teleports.Contains(r.Key)) doorEntry = (r.Position, r.Rotation.Z);
            if (baseRec is ILightGetter light) lights.Add((r, light));
            if (baseRec is not IModeledGetter modeled || modeled.Model?.File.GivenPath is not { Length: > 0 } model)
            {
                // No model: the CK still shows these. A bounds placement (its XPRM primitive)
                // draws as its trigger box alone — no fallback visual at all. A placed or
                // leveled NPC draws the creature marker when its appearance comes from the
                // template chain, and nothing when it defines its appearance directly (the
                // character pipeline owns those). Lights get their marker NIF by type,
                // sounds and decals theirs, and anything else the error marker. All hidden
                // and unpickable unless the marker toggle is on.
                if (r.TriggerHalfExtents is not null) continue;
                if (baseRec is ILeveledNpcGetter or INpcGetter)
                {
                    // The creature marker when the appearance comes from the template chain;
                    // nothing at all when the NPC defines its appearance directly (the
                    // character pipeline owns those, not a marker or an error box).
                    if (NpcVisual(baseRec) is { } npcVisual)
                        scene.Models.Add(new PlacedModel(npcVisual.Model, r.Position, r.Rotation, r.Scale,
                            label, null, IsMarker: npcVisual.IsMarker, InitiallyDisabled: disabled, Key: r.Key));
                    continue;
                }
                // A placed texture set (a decal): the game projects the set's diffuse onto the
                // surface under the reference. The decal quad is the real visual, not a marker
                // — drawn and pickable like any model, sized by the decal data's max extents
                // and tinted by the decal data's color.
                if (baseRec is ITextureSetGetter decalSet)
                {
                    var d = decalSet.Decal;
                    var dc = d?.Color ?? default;
                    scene.Decals.Add(new PlacedDecal(r.Position, r.Rotation,
                        decalSet.Diffuse?.GivenPath ?? "",
                        d?.MaxWidth ?? 64f, d?.MaxHeight ?? 64f,
                        new Vector3(dc.R / 255f, dc.G / 255f, dc.B / 255f), label, disabled));
                    continue;
                }

                // A placed armor: the game draws the armor's world model (male or female) at the reference.
                if (baseRec is IArmorGetter armor)
                {
                    if (armor.WorldModel?.Male?.Model?.File.GivenPath is { Length: > 0 } maleModel) {
                        scene.Models.Add(new PlacedModel(MeshPath(maleModel), r.Position, r.Rotation, r.Scale, label, null, IsMarker: true, InitiallyDisabled: disabled, Key: r.Key));
                        continue;
                    } else if (armor.WorldModel?.Female?.Model?.File.GivenPath is { Length: > 0 } femaleModel) {
                        scene.Models.Add(new PlacedModel(MeshPath(femaleModel), r.Position, r.Rotation, r.Scale, label, null, IsMarker: true, InitiallyDisabled: disabled, Key: r.Key));
                        continue;
                    }
                }

                var fallback = MarkerFallbackModel(baseRec) ?? @"meshes\marker_error.nif";
                scene.Models.Add(new PlacedModel(MeshPath(fallback), r.Position, r.Rotation, r.Scale, label, null, IsMarker: true, InitiallyDisabled: disabled, Key: r.Key));
                continue;
            }
            ProjectedCover? cover = null;
            if (baseRec is IStaticGetter stat && !stat.Material.IsNull)
            {
                if (!coverCache.TryGetValue(stat.Material.FormKey, out cover))
                    coverCache[stat.Material.FormKey] = cover = Cover(stat.Material.FormKey);
            }
            scene.Models.Add(new PlacedModel(MeshPath(model), r.Position, r.Rotation, r.Scale,
                baseRec.EditorID ?? baseRec.FormKey.ToString(), cover, InitiallyDisabled: disabled, Key: r.Key));
        }

        if (target.IsInterior)
        {
            InteriorLight(scene, winner, lights);
            scene.Camera = InteriorCamera(scene, entry, doorEntry);
        }
        else if (world is not null)
        {
            var wrld = WinningWorld(world.Key);
            foreach (var cell in cells) Terrain(scene, cell, wrld, ct);
            scene.Grass = wrld is null || !wrld.Flags.HasFlag(Worldspace.Flag.NoGrass);
            ExteriorLight(scene, winner, wrld);
            Lod(scene, world.Key);
            scene.Camera = ExteriorCamera(scene, target, ring);
        }
        // Every drawn cell's winning navigation meshes (interiors and exteriors).
        ReadNavmeshes(scene, cells, target.IsInterior ? FormKey.Null : world?.Key ?? FormKey.Null, ct);
        return scene;
    }

    // ---- navigation meshes ----------------------------------------------------------------------

    /// <summary>Reads the winning NAVM records of each drawn cell (interior or exterior),
    /// converting them into the viewport's Mutagen-free <see cref="NavmeshState"/>: vertices in
    /// Skyrim units (Z up), triangles with their vertex indices, edge links and flags. A later
    /// copy of a NAVM replaces an earlier one; a deleted copy removes it.</summary>
    private void ReadNavmeshes(SceneData scene, List<CellEntry> cells, FormKey worldKey, CancellationToken ct)
    {
        foreach (var cell in cells)
        {
            ct.ThrowIfCancellationRequested();
            var winning = new Dictionary<FormKey, INavigationMeshGetter>();
            try
            {
                foreach (var (_, copy) in _game.CellCopies(cell.Key))
                {
                    if (copy.NavigationMeshes is not { Count: > 0 } navs) continue;
                    foreach (var nav in navs)
                    {
                        if (nav.IsDeleted) winning.Remove(nav.FormKey);
                        else winning[nav.FormKey] = nav;
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogError($"Navigation meshes of cell {cell.Key} could not all be read", ex);
            }
            foreach (var nav in winning.Values)
            {
                if (nav.Data is not { } data) continue;
                var vertices = new List<Vector3>(data.Vertices.Count);
                foreach (var v in data.Vertices)
                    vertices.Add(new Vector3(v.X, v.Y, v.Z));
                var triangles = new List<NavmeshTriangleState>(data.Triangles.Count);
                foreach (var t in data.Triangles)
                {
                    var tvi = t.Vertices;
                    triangles.Add(new NavmeshTriangleState(
                        tvi.X, tvi.Y, tvi.Z,
                        t.EdgeLink_0_1, t.EdgeLink_1_2, t.EdgeLink_2_0,
                        ConvertNavmeshFlags(t.Flags), t.CoverFlags, t.IsCover));
                }
                var state = new NavmeshState(
                    new SkyRender.Viewport.Host.RecordKey(nav.FormKey.ModKey.FileName, nav.FormKey.ID),
                    new SkyRender.Viewport.Host.RecordKey(cell.Key.ModKey.FileName, cell.Key.ID),
                    vertices, triangles);
                scene.Navmeshes.Add(state);
                NavWriter?.TrackNavmesh(nav.FormKey, cell.Key, worldKey);
            }
        }
    }

    /// <summary>Maps Mutagen's NAVM triangle flag enum to the viewport's own bit flags by
    /// member name (the enums' numeric values differ, e.g. Water).</summary>
    private static NavmeshTriangleFlags ConvertNavmeshFlags(NavmeshTriangle.Flag flags)
    {
        var result = NavmeshTriangleFlags.None;
        if (flags.HasFlag(NavmeshTriangle.Flag.EdgeLink_0_1)) result |= NavmeshTriangleFlags.EdgeLink_0_1;
        if (flags.HasFlag(NavmeshTriangle.Flag.EdgeLink_1_2)) result |= NavmeshTriangleFlags.EdgeLink_1_2;
        if (flags.HasFlag(NavmeshTriangle.Flag.EdgeLink_2_0)) result |= NavmeshTriangleFlags.EdgeLink_2_0;
        if (flags.HasFlag(NavmeshTriangle.Flag.Deleted)) result |= NavmeshTriangleFlags.Deleted;
        if (flags.HasFlag(NavmeshTriangle.Flag.NoLargeCreatures)) result |= NavmeshTriangleFlags.NoLargeCreatures;
        if (flags.HasFlag(NavmeshTriangle.Flag.Overlapping)) result |= NavmeshTriangleFlags.Overlapping;
        if (flags.HasFlag(NavmeshTriangle.Flag.Preferred)) result |= NavmeshTriangleFlags.Preferred;
        if (flags.HasFlag(NavmeshTriangle.Flag.Water)) result |= NavmeshTriangleFlags.Water;
        if (flags.HasFlag(NavmeshTriangle.Flag.Door)) result |= NavmeshTriangleFlags.Door;
        if (flags.HasFlag(NavmeshTriangle.Flag.Found)) result |= NavmeshTriangleFlags.Found;
        return result;
    }

    // ---- references -----------------------------------------------------------------------------

    // References that are load doors (they carry a teleport destination), from the copies read.
    private readonly HashSet<FormKey> _teleports = new();

    private void TakeRefs(IReadOnlyList<IPlacedGetter>? list, Dictionary<FormKey, RefCopy> refs)
    {
        if (list is null) return;
        foreach (var placed in list)
        {
            if (placed is not IPlacedObjectGetter po) continue;   // NPCs, hazards, projectiles: not drawn
            if (po.IsDeleted || po.Placement is null || po.Base.FormKeyNullable is not { IsNull: false } baseKey)
            {
                refs.Remove(po.FormKey);
                continue;
            }
            refs[po.FormKey] = Copy(po, baseKey);
            if (po.TeleportDestination is not null) _teleports.Add(po.FormKey);
        }
    }

    private static RefCopy Copy(IPlacedObjectGetter po, FormKey baseKey)
    {
        var p = po.Placement!;
        var parent = po.EnableParent;
        var prim = po.Primitive;
        return new RefCopy(po.FormKey, baseKey,
            new Vector3(p.Position.X, p.Position.Y, p.Position.Z),
            new Vector3(p.Rotation.X, p.Rotation.Y, p.Rotation.Z),
            po.Scale ?? 1f,
            (po.MajorRecordFlagsRaw & InitiallyDisabledFlag) != 0,
            parent is not null && !parent.Reference.IsNull ? parent.Reference.FormKey : null,
            parent is not null && parent.Flags.HasFlag(EnableParent.Flag.SetEnableStateToOppositeOfParent),
            po.LightData?.FadeOffset ?? 0f, po.Radius ?? 0f,
            // XPRM bounds are the primitive's full extents, not half extents.
            prim is null ? null : new Vector3(prim.Bounds.X, prim.Bounds.Y, prim.Bounds.Z) / 2f,
            prim is null ? null : Rgb(prim.Color));
    }

    /// <summary>The worldspace's persistent references (filed in its persistent cell, in any copy),
    /// winner per FormKey. The game loads them with the worldspace; a cell draws the ones that stand
    /// in it.</summary>
    private Dictionary<FormKey, RefCopy> Persistent(FormKey world, CancellationToken ct)
    {
        if (_persistentByWorld.TryGetValue(world, out var cached)) return cached;
        var refs = new Dictionary<FormKey, RefCopy>();
        foreach (var (_, w) in _game.WorldCopies(world))
        {
            ct.ThrowIfCancellationRequested();
            if (w.TopCell is { } top)
            {
                TakeRefs(top.Persistent, refs);
                TakeRefs(top.Temporary, refs);
            }
        }
        _persistentByWorld[world] = refs;
        return refs;
    }

    /// <summary>Whether a reference is enabled when the game starts: not flagged initially disabled,
    /// and its enable parent (when it is one of the references read here) enabled, or disabled for a
    /// reference set to the opposite of its parent. A parent this walk did not read counts as
    /// enabled.</summary>
    private static bool IsEnabled(RefCopy r, Dictionary<FormKey, RefCopy> refs, int depth)
    {
        if (r.InitiallyDisabled) return false;
        if (r.EnableParent is not { } pk || depth > 8 || !refs.TryGetValue(pk, out var parent)) return true;
        bool parentEnabled = IsEnabled(parent, refs, depth + 1);
        return r.OppositeOfParent ? !parentEnabled : parentEnabled;
    }

    private ProjectedCover? Cover(FormKey mato)
    {
        // Only a single-pass material draws in the base shape's own shader; the others are separate
        // passes this sample does not draw.
        var m = _game.Resolve<IMaterialObjectGetter>(mato);
        if (m is null || !m.Flags.HasFlag(MaterialObject.Flag.SinglePass)) return null;
        return new ProjectedCover(m.FalloffScale, m.FalloffBias, m.NoiseUvScale, Rgb(m.SinglePassColor));
    }

    // ---- terrain, water, grass ------------------------------------------------------------------

    private void Terrain(SceneData scene, CellEntry cell, IWorldspaceGetter? world, CancellationToken ct)
    {
        if (cell.Grid is not { } g) return;
        var copies = _game.CellCopies(cell.Key);
        ILandscapeGetter? land = null;
        foreach (var (_, copy) in copies)
        {
            // A copy without LAND keeps the earlier terrain; a LAND that declares no heights removes it.
            if (copy.Landscape is not { } l) continue;
            land = l.VertexHeightMap is null && !(l.Flags ?? 0).HasFlag(Landscape.Flag.VertexNormalsHeightMap) ? null : l;
        }
        var winner = copies[^1].Cell;
        WaterFor(scene, winner, world, g);
        if (land?.VertexHeightMap is not { } vh) return;
        ct.ThrowIfCancellationRequested();

        const int side = TerrainCell.Side;
        var gradients = new sbyte[side * side];
        for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
                gradients[y * side + x] = vh.HeightMap[x, y];
        var terrain = new TerrainCell(g.X, g.Y, LandHeightDecoder.Decode(vh.Offset, gradients))
        {
            Normals = land.VertexNormals is { } vn ? TerrainCell.DecodeNormals(Bytes(vn, p => (sbyte)p.X, p => (sbyte)p.Y, p => (sbyte)p.Z)) : null,
            Colors = land.VertexColors is { } vc ? TerrainCell.DecodeColors(Bytes(vc, p => p.X, p => p.Y, p => p.Z)) : null,
        };

        // Each quadrant: its base layer (BTXT) and its alpha layers (ATXT + VTXT) in layer order.
        var baseTex = new FormKey?[4];
        var hasBase = new bool[4];
        var alpha = new List<(int Quadrant, int Layer, FormKey? Tex, float[] Opacity)>();
        try
        {
            foreach (var layer in land.Layers)
            {
                if (layer.Header is not { } h) continue;
                int q = (int)h.Quadrant;
                if (q is < 0 or > 3) continue;
                FormKey? tex = h.Texture.IsNull ? null : h.Texture.FormKey;
                if (layer is IAlphaLayerGetter al)
                {
                    var op = new float[TerrainCell.QuadrantSide * TerrainCell.QuadrantSide];
                    // An ATXT with no VTXT reads back without data: it paints nothing.
                    foreach (var pt in (IEnumerable<IAlphaLayerDataGetter>?)al.AlphaLayerData ?? Array.Empty<IAlphaLayerDataGetter>())
                        if (pt.Position < op.Length) op[pt.Position] = pt.Opacity;
                    alpha.Add((q, h.LayerNumber, tex, op));
                }
                else if (!hasBase[q])
                {
                    hasBase[q] = true;
                    baseTex[q] = tex;
                }
            }
        }
        catch (Exception ex)
        {
            // A damaged layer changes paint, not ground: keep the layers read before it.
            _log.LogError($"Terrain layers of cell ({g.X}, {g.Y}) could not all be read", ex);
        }

        for (int q = 0; q < 4; q++)
        {
            terrain.Quadrants[q] = new TerrainQuadrant
            {
                Base = Texture(baseTex[q]),
                Layers = alpha.Where(a => a.Quadrant == q).OrderBy(a => a.Layer)
                    .Select(a => new TerrainLayer(Texture(a.Tex), a.Opacity)).ToList(),
            };
        }
        LandWriter?.TrackCell(cell.Key, world?.FormKey ?? FormKey.Null, g.X, g.Y);
        scene.Terrain.Add(terrain);
    }

    private readonly Dictionary<FormKey, TerrainTexture> _landTextures = new();
    private readonly Dictionary<FormKey, GrassType?> _grasses = new();

    /// <summary>The LTEX FormKey a resolved landscape texture came from, or null when the
    /// texture is the engine's default ground (no record behind it). The landscape
    /// write-back needs the key to address the record's layer textures.</summary>
    public FormKey? TextureKey(TerrainTexture texture)
    {
        foreach (var (key, tex) in _landTextures)
            if (ReferenceEquals(tex, texture)) return key;
        return null;
    }

    /// <summary>A landscape texture (LTEX) as its diffuse, normal map and grasses, resolved
    /// through the walk's cache so the paint picker, the brushes and the record write-back
    /// all share one instance per record (the write-back finds the record by the instance).
    /// A missing or zero reference is the engine's default ground.</summary>
    public TerrainTexture Texture(FormKey? ltex)
    {
        if (ltex is not { } key) return new TerrainTexture(DefaultLandDiffuse);
        if (_landTextures.TryGetValue(key, out var cached)) return cached;
        var lt = _game.Resolve<ILandscapeTextureGetter>(key);
        var ts = lt?.TextureSet.FormKeyNullable is { IsNull: false } tk ? _game.Resolve<ITextureSetGetter>(tk) : null;
        string diffuse = TexturePath(ts?.Diffuse?.GivenPath) ?? DefaultLandDiffuse;
        string? normal = TexturePath(ts?.NormalOrGloss?.GivenPath);
        var grasses = new List<GrassType>();
        if (lt is not null)
            foreach (var link in lt.Grasses)
                if (!link.IsNull && Grass(link.FormKey) is { } gt) grasses.Add(gt);
        var tex = new TerrainTexture(diffuse, normal) { Grasses = grasses.Count > 0 ? grasses : null };
        _landTextures[key] = tex;
        return tex;
    }

    private GrassType? Grass(FormKey key)
    {
        if (_grasses.TryGetValue(key, out var cached)) return cached;
        GrassType? type = null;
        if (_game.Resolve<IGrassGetter>(key) is { } g && g.Model?.File.GivenPath is { Length: > 0 } model)
        {
            type = new GrassType
            {
                Id = StableId(key),
                ModelPath = MeshPath(model),
                Density = g.Density,
                MinSlope = g.MinSlope,
                MaxSlope = g.MaxSlope,
                UnitsFromWater = g.UnitsFromWater,
                WaterRule = (GrassWaterRule)(int)g.UnitsFromWaterType,
                PositionRange = g.PositionRange,
                HeightRange = g.HeightRange,
                ColorRange = g.ColorRange,
                WavePeriod = g.WavePeriod,
                Flags = (g.Flags.HasFlag(Mutagen.Bethesda.Skyrim.Grass.Flag.VertexLighting) ? GrassFlags.VertexLighting : 0)
                      | (g.Flags.HasFlag(Mutagen.Bethesda.Skyrim.Grass.Flag.UniformScaling) ? GrassFlags.UniformScaling : 0)
                      | (g.Flags.HasFlag(Mutagen.Bethesda.Skyrim.Grass.Flag.FitToSlope) ? GrassFlags.FitToSlope : 0),
            };
        }
        _grasses[key] = type;
        return type;
    }

    /// <summary>A FormKey as a 32-bit seed for the grass placement: its ID mixed with its plugin's name.</summary>
    private static uint StableId(FormKey k)
    {
        uint h = 2166136261u;
        foreach (char c in k.ModKey.FileName.String.ToLowerInvariant()) { h ^= c; h *= 16777619u; }
        return h ^ k.ID;
    }

    private void WaterFor(SceneData scene, ICellGetter cell, IWorldspaceGetter? world, (int X, int Y) g)
    {
        if (!cell.Flags.HasFlag(Cell.Flag.HasWater)) return;
        float? defaultHeight = world?.LandDefaults?.DefaultWaterHeight;
        if (SurfaceHeight(cell.WaterHeight, defaultHeight) is not { } z) return;
        var waterKey = cell.Water.FormKeyNullable is { IsNull: false } cw ? cw
                     : world?.Water.FormKeyNullable is { IsNull: false } ww ? ww : (FormKey?)null;
        var material = waterKey is { } wk ? WaterMaterialOf(wk) : null;
        material ??= new WaterMaterial(new Vector3(0.14f, 0.25f, 0.25f), new Vector3(0.03f, 0.13f, 0.13f),
            new Vector3(0.3f, 0.3f, 0.3f), 0.4f, 0.07f) { ReflectsSky = true };
        float x0 = g.X * TerrainCell.CellSize, y0 = g.Y * TerrainCell.CellSize;
        scene.Water.Add(new WaterSurface(z, x0, y0, x0 + TerrainCell.CellSize, y0 + TerrainCell.CellSize, material)
        {
            Label = $"water ({g.X}, {g.Y})",
            Flowmap = LoadFlowmap(world, g),
            FlowmapMod = world.FormKey.ModKey.FileName.String,
        });
        scene.WaterHeights[g] = z;
    }

    /// <summary>The cell's water flowmap, read from
    /// <c>Textures\Water\&lt;worldspace mod&gt;\Flow.{x}.{y}.dds</c> (the Creation Kit 2's
    /// convention) through the host's loader. A cell with no file, an unreadable one or a
    /// wrong-sized one gets the blank template flow, so the water still animates and the
    /// flow brush has something to paint on.</summary>
    private WaterFlowmap? LoadFlowmap(IWorldspaceGetter? world, (int X, int Y) g)
    {
        if (FlowmapLoader is null || world is null) return null;
        try
        {
            var path = $"Textures\\Water\\{world.FormKey.ModKey.FileName.String}\\Flow.{g.X}.{g.Y}.dds";
            if (FlowmapLoader(path) is not { } pixels || pixels.Width != WaterFlowmap.Size
                || pixels.Height != WaterFlowmap.Size || pixels.Data.Length != WaterFlowmap.PixelCount * 4)
                return WaterFlowmap.Blank();
            return WaterFlowmap.Decode(pixels.Data);
        }
        catch (Exception ex)
        {
            _log.LogMessage($"Flowmap of cell ({g.X}, {g.Y}) could not be read: {ex.Message}");
            return WaterFlowmap.Blank();
        }
    }

    /// <summary>
    /// The engine's reading of a cell's water height: a real height is used; unset (or the
    /// float-max / wrapped sentinels) defers to the worldspace default; the negative sentinels place
    /// no surface. (Sentinel behaviour measured in game; the CK writes them for "no water height".)
    /// </summary>
    private static float? SurfaceHeight(float? h, float? worldDefault)
    {
        static bool Real(float? v) => v is { } f && !float.IsNaN(f) && MathF.Abs(f) < 100_000f;
        if (Real(h)) return h;
        bool defers = h is null || h == float.MaxValue || h is > 4.0e9f and < 4.3e9f;
        return defers && Real(worldDefault) ? worldDefault : null;
    }

    /// <summary>A water type (WATR) as SkyRender's water material: colours, Fresnel, noise layer one
    /// as the wave normal map, the above-water fog, the sun specular. The sky is reflected.</summary>
    private WaterMaterial? WaterMaterialOf(FormKey key)
    {
        if (_game.Resolve<IWaterGetter>(key) is not { } w) return null;
        return new WaterMaterial(Rgb(w.ShallowColor), Rgb(w.DeepColor), Rgb(w.ReflectionColor), w.WaterReflectivity, w.WaterFresnel)
        {
            NoiseTexturePath = TexturePath(w.NoiseLayerOneTexture?.GivenPath),
            NoiseUvScale = w.NoiseLayerOneUvScale,
            NoiseLayerTwoTexturePath = TexturePath(w.NoiseLayerTwoTexture?.GivenPath),
            NoiseLayerTwoUvScale = w.NoiseLayerTwoUvScale,
            NoiseLayerThreeTexturePath = TexturePath(w.NoiseLayerThreeTexture?.GivenPath),
            NoiseLayerThreeUvScale = w.NoiseLayerThreeUvScale,
            NoiseLayerOneAmplitude = w.NoiseLayerOneAmplitudeScale,
            NoiseLayerTwoAmplitude = w.NoiseLayerTwoAmplitudeScale,
            NoiseLayerThreeAmplitude = w.NoiseLayerThreeAmplitudeScale,
            ReflectionMagnitude = w.WaterReflectionMagnitude,
            DepthNormals = w.DepthNormals,
            ReflectsSky = true,
            NoiseFalloff = w.NoiseFalloff,
            DepthFog = w.FogAboveWaterDistanceFarPlane > 0f
                ? new WaterDepthFog(w.FogAboveWaterDistanceNearPlane, w.FogAboveWaterDistanceFarPlane, w.FogAboveWaterAmount)
                : null,
            SunSpecularPower = w.SpecularSunPower,
            SunSpecularMagnitude = w.SpecularSunSpecularMagnitude,
            DepthSpecularLighting = w.DepthSpecularLighting,
        };
    }

    // ---- light ----------------------------------------------------------------------------------

    private IWorldspaceGetter? WinningWorld(FormKey key) => _game.WorldCopies(key) is { Count: > 0 } c ? c[^1].World : null;

    /// <summary>A worldspace, or its parent when it takes the parent's data of a kind
    /// (<paramref name="flag"/>), followed up to four steps.</summary>
    private IWorldspaceGetter? DataSource(IWorldspaceGetter? w, WorldspaceParent.Flag flag)
    {
        for (int i = 0; i < 4 && w is not null; i++)
        {
            if (w.Parent is { } p && p.Flags.HasFlag(flag) && !p.Worldspace.IsNull
                && WinningWorld(p.Worldspace.FormKey) is { } parent)
            {
                w = parent;
                continue;
            }
            return w;
        }
        return w;
    }

    private void ExteriorLight(SceneData scene, ICellGetter cell, IWorldspaceGetter? world)
    {
        // The weather: the cell's highest-priority region that has weather, its most likely entry;
        // else the climate's most likely weather; else SkyrimClear.
        IWeatherGetter? weather = null;
        string why = "";
        if (WeatherOverride is { } named && _game.Links.TryResolve<IWeatherGetter>(named, out var chosen))
        {
            weather = chosen;
            why = "chosen";
        }
        var region = cell.Regions
            .Select(r => r.IsNull ? null : _game.Resolve<IRegionGetter>(r.FormKey))
            .Where(r => r?.Weather?.Weathers is { Count: > 0 })
            .OrderByDescending(r => r!.Weather!.Priority).FirstOrDefault();
        if (weather is null && region is not null)
            foreach (var e in region.Weather!.Weathers.OrderByDescending(e => e.Chance))
                if (!e.Weather.IsNull && _game.Resolve<IWeatherGetter>(e.Weather.FormKey) is { } wr)
                {
                    weather = wr;
                    why = $"region {region.EditorID}'s most likely weather";
                    break;
                }
        var climateWorld = DataSource(world, WorldspaceParent.Flag.UseClimateData);
        var climate = climateWorld?.Climate.FormKeyNullable is { IsNull: false } ck ? _game.Resolve<IClimateGetter>(ck) : null;
        if (weather is null && climate is not null)
            foreach (var e in climate.WeatherTypes.OrderByDescending(e => e.Chance))
                if (!e.Weather.IsNull && _game.Resolve<IWeatherGetter>(e.Weather.FormKey) is { } wc)
                {
                    weather = wc;
                    why = $"climate {climate.EditorID}'s most likely weather";
                    break;
                }
        if (weather is null && _game.Links.TryResolve<IWeatherGetter>(FallbackWeather, out var fallback))
        {
            weather = fallback;
            why = "the fallback weather";
        }

        (float Azimuth, float Elevation)? sun = null;
        if (climate is not null)
        {
            static float H(TimeOnly t) => t.Hour + t.Minute / 60f;
            sun = SceneEnvironment.SunDirection(H(climate.SunriseBegin), H(climate.SunriseEnd),
                H(climate.SunsetBegin), H(climate.SunsetEnd), GameHour);
        }
        var clear = SceneEnvironment.VanillaClearDay;
        sun ??= (clear.SunAzimuthDegrees, clear.SunElevationDegrees);
        scene.SunShadows = true;
        if (weather is null)
        {
            scene.Environment = clear with { SunAzimuthDegrees = sun.Value.Azimuth, SunElevationDegrees = sun.Value.Elevation };
            scene.EnvironmentText = "no weather found: vanilla clear day";
            return;
        }

        bool night = Night;
        System.Drawing.Color At(IWeatherColorGetter c) => night ? c.Night : c.Day;
        var imageLink = weather.ImageSpaces is { } isp ? (night ? isp.Night : isp.Day) : null;
        var image = imageLink is { IsNull: false } il ? _game.Resolve<IImageSpaceGetter>(il.FormKey) : null;
        float skyScale = image?.Hdr?.SkyScale ?? 0f;
        float fogMax = night ? weather.FogDistanceNightMax : weather.FogDistanceDayMax;
        float fogNear = night ? weather.FogDistanceNightNear : weather.FogDistanceDayNear;
        float fogFar = night ? weather.FogDistanceNightFar : weather.FogDistanceDayFar;
        float fogPower = night ? weather.FogDistanceNightPower : weather.FogDistanceDayPower;
        var gradient = SkyGradient.FromSkyDome(Tk(At(weather.HorizonColor)), Tk(At(weather.SkyLowerColor)),
            Tk(At(weather.SkyUpperColor)), Tk(At(weather.FogFarColor)), fogMax, skyScale);
        // The ambient on an up-facing surface: the directional ambient's Z- colour (the light
        // travelling from the sky down).
        var dalcSet = weather.DirectionalAmbientLightingColors;
        var ambient = (night ? dalcSet?.Night : dalcSet?.Day) is { } dalc ? Tk(dalc.DirectionalZMinus) : clear.AmbientColor;
        scene.Environment = new SceneEnvironment(
            Background: gradient.At(20f),
            SkyColor: Tk(At(weather.SkyUpperColor)),
            SkyGradient: gradient,
            SunAzimuthDegrees: sun.Value.Azimuth,
            SunElevationDegrees: sun.Value.Elevation,
            SunColor: Tk(At(weather.SunlightColor)),
            SunIntensity: image?.Hdr?.SunlightScale ?? 1f,
            AmbientColor: ambient,
            Fog: fogFar > fogNear
                ? new DistanceFog(Tk(At(weather.FogNearColor)), Tk(At(weather.FogFarColor)), fogNear, fogFar, fogPower, fogMax)
                : null,
            ImageSpace: ImageSpaceOf(image));
        if (BuildSky) scene.Sky = SkyOf(weather, climate, gradient, night, sun.Value);
        scene.EnvironmentText = $"weather {weather.EditorID} ({(night ? "night" : "day")}; {why}), image space {image?.EditorID ?? "none"}, " +
            $"sun at azimuth {sun.Value.Azimuth:0.#} elevation {sun.Value.Elevation:0.#}" +
            (climate is null ? " (no climate: the clear-day sun)" : $" ({climate.EditorID} at {GameHour:0}:00)");
    }

    // The weather's cloud layers and the climate's sun and moons, as the sky pass takes them. Moon and
    // star textures are the vanilla ones (one phase); their placement is a fixed stand-in.
    private static SkySettings SkyOf(IWeatherGetter weather, IClimateGetter? climate, SkyGradient gradient, bool night,
        (float Azimuth, float Elevation) sun)
    {
        var clouds = new List<SkyCloudLayer>();
        int n = Math.Min(weather.CloudTextures.Count, weather.Clouds.Count);
        for (int i = 0; i < n; i++)
        {
            var layer = weather.Clouds[i];
            if (TexturePath(weather.CloudTextures[i]?.GivenPath) is not { } tex || layer.Enabled == false) continue;
            var color = layer.Colors is { } lc ? Tk(night ? lc.Night : lc.Day) : TK.One;
            float alpha = layer.Alphas is { } la ? (night ? la.Night : la.Day) : 1f;
            // Layer i is drawn on card i of meshes\sky\clouds.nif (GlScene loads the cards).
            clouds.Add(new SkyCloudLayer(tex, color, alpha, new OpenTK.Mathematics.Vector2(layer.XSpeed ?? 0f, layer.YSpeed ?? 0f)) { Card = i });
        }
        SkySun? skySun = null;
        string? disc = TexturePath(climate?.SunTexture?.GivenPath), glare = TexturePath(climate?.SunGlareTexture?.GivenPath);
        if (disc is not null || glare is not null)
            skySun = new SkySun(disc, glare, Tk(night ? weather.SunColor.Night : weather.SunColor.Day))
                { Direction = SunDir(sun.Azimuth, sun.Elevation) };
        var moons = new List<SkyMoon>();
        if (night && climate is not null)
        {
            if (climate.Moons.HasFlag(Climate.Moon.Masser)) moons.Add(new SkyMoon(@"textures\sky\masser_full.dds", 104f, 25f, 20f));
            if (climate.Moons.HasFlag(Climate.Moon.Secunda)) moons.Add(new SkyMoon(@"textures\sky\secunda_full.dds", 118f, 35f, 8f));
        }
        return new SkySettings
        {
            Gradient = gradient,
            Clouds = clouds,
            Sun = skySun,
            Moons = moons,
            Stars = new SkyStars(@"textures\sky\skystars.dds", night ? 1f : 0f),
        };
    }

    // The key light's direction for an azimuth / elevation (GlRenderer.SetKeyLight's convention).
    private static TK SunDir(float azimuthDeg, float elevationDeg)
    {
        float az = azimuthDeg * MathF.PI / 180f, el = elevationDeg * MathF.PI / 180f;
        return new TK(MathF.Cos(el) * MathF.Sin(az), MathF.Sin(el), MathF.Cos(el) * MathF.Cos(az));
    }

    private static ImageSpaceFinish? ImageSpaceOf(IImageSpaceGetter? i)
    {
        if (i is null) return null;
        var h = i.Hdr; var c = i.Cinematic; var t = i.Tint;
        return new ImageSpaceFinish(h?.White ?? 1f, c?.Saturation ?? 1f, c?.Brightness ?? 1f, c?.Contrast ?? 1f,
            t is null ? TK.One : Tk(t.Color), t?.Amount ?? 0f, AdaptedLuminance);
    }

    /// <summary>One XCLL or lighting template's values.</summary>
    private sealed record Lighting(TK Ambient, TK Directional, int RotXY, int RotZ, float Fade,
        TK FogNear, TK FogFar, float FogNearDistance, float FogFarDistance, float FogPower, float FogMax);

    private void InteriorLight(SceneData scene, ICellGetter cell, List<(RefCopy Ref, ILightGetter Light)> lights)
    {
        var template = cell.LightingTemplate.IsNull ? null : _game.Resolve<ILightingTemplateGetter>(cell.LightingTemplate.FormKey);
        Lighting? t = template is null ? null : new Lighting(Tk(template.AmbientColor), Tk(template.DirectionalColor),
            template.DirectionalRotationXY, template.DirectionalRotationZ, template.DirectionalFade,
            Tk(template.FogNearColor), Tk(template.FogFarColor), template.FogNear, template.FogFar, template.FogPower, template.FogMax);
        Lighting? v = null;
        if (cell.Lighting is { } x)
        {
            v = new Lighting(Tk(x.AmbientColor), Tk(x.DirectionalColor), x.DirectionalRotationXY, x.DirectionalRotationZ,
                x.DirectionalFade, Tk(x.FogNearColor), Tk(x.FogFarColor), x.FogNear, x.FogFar, x.FogPower, x.FogMax);
            if (t is not null)
            {
                // Each value the cell marks as inherited comes from its lighting template.
                var inh = x.Inherits;
                bool I(Mutagen.Bethesda.Skyrim.CellLighting.Inherit f) => inh.HasFlag(f);
                v = v with
                {
                    Ambient = I(Mutagen.Bethesda.Skyrim.CellLighting.Inherit.AmbientColor) ? t.Ambient : v.Ambient,
                    Directional = I(Mutagen.Bethesda.Skyrim.CellLighting.Inherit.DirectionalColor) ? t.Directional : v.Directional,
                    RotXY = I(Mutagen.Bethesda.Skyrim.CellLighting.Inherit.DirectionalRotation) ? t.RotXY : v.RotXY,
                    RotZ = I(Mutagen.Bethesda.Skyrim.CellLighting.Inherit.DirectionalRotation) ? t.RotZ : v.RotZ,
                    Fade = I(Mutagen.Bethesda.Skyrim.CellLighting.Inherit.DirectionalFade) ? t.Fade : v.Fade,
                    FogNear = I(Mutagen.Bethesda.Skyrim.CellLighting.Inherit.FogColor) ? t.FogNear : v.FogNear,
                    FogFar = I(Mutagen.Bethesda.Skyrim.CellLighting.Inherit.FogColor) ? t.FogFar : v.FogFar,
                    FogNearDistance = I(Mutagen.Bethesda.Skyrim.CellLighting.Inherit.FogNear) ? t.FogNearDistance : v.FogNearDistance,
                    FogFarDistance = I(Mutagen.Bethesda.Skyrim.CellLighting.Inherit.FogFar) ? t.FogFarDistance : v.FogFarDistance,
                    FogPower = I(Mutagen.Bethesda.Skyrim.CellLighting.Inherit.FogPower) ? t.FogPower : v.FogPower,
                    FogMax = I(Mutagen.Bethesda.Skyrim.CellLighting.Inherit.FogMax) ? t.FogMax : v.FogMax,
                };
            }
        }
        v ??= t;
        var image = cell.ImageSpace.FormKeyNullable is { IsNull: false } ik ? _game.Resolve<IImageSpaceGetter>(ik) : null;
        if (v is null)
        {
            scene.Environment = new SceneEnvironment(new TK(0.05f), new TK(0.05f), null, 135f, 55f, new TK(0.5f), 0.5f,
                new TK(0.35f), null, ImageSpaceOf(image));
            scene.EnvironmentText = "the cell has no lighting data: a neutral dim light";
        }
        else
        {
            scene.Environment = new SceneEnvironment(
                Background: v.FogFar,
                SkyColor: v.FogFar,
                SkyGradient: null,
                SunAzimuthDegrees: v.RotXY,
                SunElevationDegrees: v.RotZ,
                SunColor: v.Directional,
                SunIntensity: v.Fade,
                AmbientColor: v.Ambient,
                Fog: v.FogFarDistance > v.FogNearDistance
                    ? new DistanceFog(v.FogNear, v.FogFar, v.FogNearDistance, v.FogFarDistance,
                        v.FogPower > 0f ? v.FogPower : 1f, v.FogMax > 0f ? v.FogMax : 1f)
                    : null,
                ImageSpace: ImageSpaceOf(image));
            scene.EnvironmentText = $"cell lighting: ambient {v.Ambient * 255f:0}, directional {v.Directional * 255f:0} x {v.Fade:0.##}" +
                $"{(template is null ? "" : $", template {template.EditorID}")}; image space {image?.EditorID ?? "none"}";
        }

        // Placed lights: the base's colour times its fade (plus the reference's fade offset), its
        // radius plus the reference's radius offset; negative lights subtract.
        foreach (var (r, l) in lights)
        {
            float fade = MathF.Max(l.FadeValue + r.FadeOffset, 0f);
            float radius = MathF.Max(l.Radius + r.RadiusOffset, 0f);
            if (radius <= 0f || fade <= 0f) continue;
            var color = Rgb(l.Color) * fade * (l.Flags.HasFlag(Light.Flag.Negative) ? -1f : 1f);
            bool shadow = (l.Flags & (Light.Flag.ShadowSpotlight | Light.Flag.ShadowHemisphere | Light.Flag.ShadowOmnidirectional)) != 0;
            scene.Lights.Add(new PlacedLight(r.Position, color, radius, shadow, l.EditorID ?? l.FormKey.ToString()));
        }
    }

    // ---- distant LOD ----------------------------------------------------------------------------

    private void Lod(SceneData scene, FormKey worldKey)
    {
        var world = WinningWorld(worldKey);
        var lodWorld = DataSource(world, WorldspaceParent.Flag.UseLodData);
        scene.LodWorldspace = lodWorld?.EditorID;
        if (world is null || world.Flags.HasFlag(Worldspace.Flag.NoLodWater)) return;
        if (lodWorld?.LodWater.FormKeyNullable is { IsNull: false } lw)
            scene.LodWater = WaterMaterialOf(lw) is { } m ? m with { DepthFog = null } : null;
    }

    // ---- camera ---------------------------------------------------------------------------------

    private static CameraStart ExteriorCamera(SceneData scene, CellEntry target, bool ring)
    {
        var g = target.Grid ?? (0, 0);
        float cx = (g.X + 0.5f) * TerrainCell.CellSize, cy = (g.Y + 0.5f) * TerrainCell.CellSize;
        float ground = new TerrainHeightField(scene.Terrain).HeightAt(cx, cy) ?? 0f;
        // A three-quarter view from the south-south-west, the whole cell (or ring) in frame.
        return new CameraStart(new Vector3(cx, cy, ground), 20f, 40f, ring ? 11000f : 6000f, GameFieldOfView);
    }

    private static CameraStart InteriorCamera(SceneData scene, (Vector3 Position, float Heading)? coc, (Vector3 Position, float Heading)? door)
    {
        // Where the player would stand: the coc marker, looking along its heading; else just inside
        // a load door, looking toward the middle of the room (a door's own heading depends on how
        // its model is authored, so it does not say which way the room is).
        if (coc is { } at)
            return FirstPerson(at.Position + new Vector3(0f, 0f, 120f), new Vector3(MathF.Sin(at.Heading), MathF.Cos(at.Heading), 0f), 65f);
        if (door is { } d && scene.Models.Count > 0)
        {
            var middle = Middle(scene);
            var toward = new Vector3(middle.X - d.Position.X, middle.Y - d.Position.Y, 0f);
            if (toward.LengthSquared() > 1f)
            {
                toward = Vector3.Normalize(toward);
                return FirstPerson(d.Position + new Vector3(0f, 0f, 120f) + toward * 120f, toward, 65f);
            }
        }
        if (scene.Models.Count == 0) return new CameraStart(Vector3.Zero, 0f, 10f, 300f, 65f);
        return new CameraStart(Middle(scene), 0f, 15f, 60f, 65f);
    }

    /// <summary>The middle of the placed objects (medians, which a stray far-off object does not
    /// drag), at least eye height above the lowest one.</summary>
    private static Vector3 Middle(SceneData scene)
    {
        static float Median(IEnumerable<float> v) { var s = v.OrderBy(x => x).ToArray(); return s[s.Length / 2]; }
        var p = scene.Models.Select(m => m.Position).ToList();
        float z = p.Min(q => q.Z);
        return new Vector3(Median(p.Select(q => q.X)), Median(p.Select(q => q.Y)), MathF.Max(Median(p.Select(q => q.Z)), z + 120f));
    }

    /// <summary>An orbit that puts the eye at <paramref name="eye"/> looking along <paramref name="forward"/>
    /// (Z-up): the target a short way ahead, the orbit angles from the eye's offset.</summary>
    private static CameraStart FirstPerson(Vector3 eye, Vector3 forward, float fov)
    {
        const float d = 40f;
        var target = eye + Vector3.Normalize(forward) * d;
        var offset = ReferencePlacement.ToMeshSpace(eye) - ReferencePlacement.ToMeshSpace(target);
        float elevation = MathF.Asin(Math.Clamp(offset.Y / d, -1f, 1f)) * 180f / MathF.PI;
        float azimuth = MathF.Atan2(offset.X, offset.Z) * 180f / MathF.PI;
        return new CameraStart(target, azimuth, elevation, d, fov);
    }

    // ---- small helpers --------------------------------------------------------------------------

    private static (int X, int Y) GridOf(Vector3 p)
        => ((int)MathF.Floor(p.X / TerrainCell.CellSize), (int)MathF.Floor(p.Y / TerrainCell.CellSize));

    /// <summary>Whether a base's EditorID is one of the two room-bound statics: a room's
    /// bounds (<c>RoomMarker</c>) or the portal through its wall (<c>PortalMarker</c>).</summary>
    private static bool IsRoomBoundBase(string label, out bool portal)
    {
        portal = string.Equals(label, PortalMarkerEditorId, StringComparison.OrdinalIgnoreCase);
        return portal || string.Equals(label, RoomMarkerEditorId, StringComparison.OrdinalIgnoreCase);
    }

    // ---- editor marker fallbacks -----------------------------------------------------------------

    /// <summary>The Creation Kit's marker NIF for a reference the game draws nothing for:
    /// idle markers, lights (by light type), sound markers, decals (a placed texture set),
    /// and the error marker for anything else without a model. Null only for marker-flagged
    /// references with no better visual than the synthetic gizmo box. Placed and leveled
    /// NPCs are decided by <see cref="NpcVisual"/> instead (their appearance may be their
    /// own), and bounds placements draw as their trigger box alone.</summary>
    private static string? MarkerFallbackModel(IPlaceableObjectGetter baseRec)
    {
        if (baseRec is IIdleMarkerGetter) return @"meshes\marker_idle.nif";
        if (baseRec is ILightGetter light) return LightMarkerModel(light);
        if (baseRec is ISoundMarkerGetter) return @"meshes\marker_sound.nif";
        if (baseRec is ITextureSetGetter) return @"meshes\marker_decal.nif";
        return null;
    }

    /// <summary>What a placed or leveled NPC draws: the creature marker when the NPC's
    /// appearance comes from its template chain (its template flags ask for Traits or
    /// Model/Animation), and null when the NPC defines its appearance directly — that is
    /// the character pipeline's job, not a marker's (and not an error: nothing stands in).
    /// A leveled list resolves through its entries' references — an NPC, or a nested list,
    /// first hit wins; nothing resolvable draws the creature marker.</summary>
    private (string Model, bool IsMarker)? NpcVisual(IPlaceableObjectGetter baseRec)
    {
        var npc = baseRec switch
        {
            INpcGetter direct => direct,
            ILeveledNpcGetter leveled => ResolveLeveledNpc(leveled, 0),
            _ => null,
        };
        if (npc is null) return (@"meshes\marker_creature.nif", true);
        var flags = npc.Configuration?.TemplateFlags ?? default;
        bool fromTemplate = flags.HasFlag(NpcConfiguration.TemplateFlag.Traits)
            || flags.HasFlag(NpcConfiguration.TemplateFlag.ModelAnimation);
        return fromTemplate ? (@"meshes\marker_creature.nif", true) : null;
    }

    /// <summary>The first NPC a leveled list's entries resolve to (through nested lists,
    /// bounded depth), or null.</summary>
    private INpcGetter? ResolveLeveledNpc(ILeveledNpcGetter leveled, int depth)
    {
        if (depth > 8) return null;
        foreach (var entry in leveled.Entries ?? [])
        {
            if (entry.Data?.Reference.FormKey is not { IsNull: false } key) continue;
            if (_game.Resolve<INpcGetter>(key) is { } npc) return npc;
            if (_game.Resolve<ILeveledNpcGetter>(key) is { } nested) return ResolveLeveledNpc(nested, depth + 1);
        }
        return null;
    }

    /// <summary>The light marker NIF by light type: shadow hemisphere, shadow omnidirectional,
    /// spotlight (shadow or not), plain omnidirectional.</summary>
    private static string LightMarkerModel(ILightGetter light)
    {
        var flags = light.Flags;
        if (flags.HasFlag(Light.Flag.ShadowHemisphere)) return @"meshes\marker_halfomni.nif";
        if (flags.HasFlag(Light.Flag.ShadowOmnidirectional)) return @"meshes\marker_lightshadow.nif";
        if (flags.HasFlag(Light.Flag.SpotLight) || flags.HasFlag(Light.Flag.ShadowSpotlight)) return @"meshes\marker_spotlight.nif";
        return @"meshes\marker_light.nif";
    }

    private static Vector3 Rgb(System.Drawing.Color c) => new(c.R / 255f, c.G / 255f, c.B / 255f);
    private static TK Tk(System.Drawing.Color c) => new(c.R / 255f, c.G / 255f, c.B / 255f);

    /// <summary>A record's model path as a game-relative path under meshes\.</summary>
    public static string MeshPath(string given)
    {
        var p = given.Replace('/', '\\').TrimStart('\\');
        return p.StartsWith("meshes\\", StringComparison.OrdinalIgnoreCase) ? p : "meshes\\" + p;
    }

    /// <summary>A record's texture path as a game-relative path under textures\ (records write it
    /// with or without the prefix, and water types with a Data\ prefix too).</summary>
    public static string? TexturePath(string? given)
    {
        if (string.IsNullOrWhiteSpace(given)) return null;
        var p = given.Replace('/', '\\').TrimStart('\\');
        if (p.StartsWith("data\\", StringComparison.OrdinalIgnoreCase)) p = p[5..];
        return p.StartsWith("textures\\", StringComparison.OrdinalIgnoreCase) ? p : "textures\\" + p;
    }

    // A 33x33 VNML / VCLR grid ([x, y], as the height map is read) as x-fastest triples.
    private static T[] Bytes<T>(Noggog.IReadOnlyArray2d<Noggog.P3UInt8> grid, Func<Noggog.P3UInt8, T> x,
        Func<Noggog.P3UInt8, T> y, Func<Noggog.P3UInt8, T> z)
    {
        const int side = TerrainCell.Side;
        var b = new T[side * side * 3];
        for (int gy = 0; gy < side; gy++)
            for (int gx = 0; gx < side; gx++)
            {
                var p = grid[gx, gy];
                int i = (gy * side + gx) * 3;
                b[i] = x(p); b[i + 1] = y(p); b[i + 2] = z(p);
            }
        return b;
    }
}
