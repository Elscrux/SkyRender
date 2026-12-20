using System;
using System.Collections.Generic;
using System.Linq;
using Mutagen.Bethesda;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using Noggog;
using SkyRender.Viewport.Host;
using SkyRender.Viewport.Navmesh;

namespace SkyRender.CellDemo;

/// <summary>Writes the demo's navmesh edits back into NAVM records: on every viewport edit
/// (or undo/redo) the touched navmesh's winning NAVM record is copied into a patch plugin
/// and its vertices, triangles (indices, edge links, flags, cover fields) and bounds are
/// replaced with the live document's data. The patch is exported on exit — the demo never
/// modifies the loaded plugins themselves.</summary>
internal sealed class NavWriter
{
    private readonly GameData _game;
    private readonly IRenderLogger _log;
    private readonly object _gate = new();
    private readonly Dictionary<FormKey, (FormKey Cell, FormKey World)> _cellOf = [];
    private readonly Dictionary<FormKey, Cell> _patchCells = [];
    private readonly Dictionary<FormKey, Worldspace> _patchWorlds = [];
    private readonly HashSet<FormKey> _synced = [];
    private ISkyrimMod? _patch;

    public NavWriter(GameData game, IRenderLogger log)
    {
        _game = game;
        _log = log;
    }

    /// <summary>Records which cell (and worldspace, for exteriors) a navmesh record came
    /// from. The walk calls this as it reads each cell's NAVM records.</summary>
    public void TrackNavmesh(FormKey navmesh, FormKey cell, FormKey worldKey)
    {
        lock (_gate) _cellOf[navmesh] = (cell, worldKey);
    }

    /// <summary>Copies the navmesh's winning source record into the patch and rewrites its
    /// vertices, triangles and bounds from <paramref name="state"/>.</summary>
    public void Sync(NavmeshState state)
    {
        lock (_gate) SyncCore(state);
    }

    private void SyncCore(NavmeshState state)
    {
        if (!TryFormKey(state.Key, out var navKey)) return;
        if (!_cellOf.TryGetValue(navKey, out var where))
        {
            if (state.Cell is not { } cellKey || !TryFormKey(cellKey, out var cellOnly)) return;
            where = (cellOnly, FormKey.Null);
            _cellOf[navKey] = where;
        }
        var cellCopies = _game.CellCopies(where.Cell);
        if (cellCopies.Count == 0) return;
        INavigationMeshGetter? source = null;
        foreach (var (_, copy) in cellCopies)
            if (copy.NavigationMeshes is { } navs)
                foreach (var nav in navs)
                    if (nav.FormKey == navKey) source = nav;
        if (source is null) return;

        try
        {
            var patch = Patch();
            var cellOverride = PatchCell(patch, where, cellCopies[^1].Cell);
            if (cellOverride is null) return;

            var navOverride = new NavigationMesh(navKey, SkyrimRelease.SkyrimSE);
            navOverride.DeepCopyIn(source);
            ApplyGeometry(navOverride, state);
            int existing = -1;
            for (int i = 0; i < cellOverride.NavigationMeshes.Count; i++)
                if (cellOverride.NavigationMeshes[i].FormKey == navKey) { existing = i; break; }
            if (existing >= 0) cellOverride.NavigationMeshes[existing] = navOverride;
            else cellOverride.NavigationMeshes.Add(navOverride);
            _synced.Add(navKey);
        }
        catch (Exception ex)
        {
            _log.LogError($"Navmesh sync of {navKey} failed", ex);
        }
    }

    /// <summary>Writes the patch plugin (every synced navmesh override) to
    /// <paramref name="path"/>. Nothing written when no navmesh was synced.</summary>
    public void Export(string path)
    {
        lock (_gate)
        {
            if (_patch is null || _synced.Count == 0) return;
            try
            {
                _patch.WriteToBinary(path);
                _log.LogMessage($"Wrote {_synced.Count} navmesh override(s) to {path}");
            }
            catch (Exception ex)
            {
                _log.LogError("Could not write the navmesh patch", ex);
            }
        }
    }

    private Cell? PatchCell(ISkyrimMod patch, (FormKey Cell, FormKey World) where, ICellGetter winningCell)
    {
        if (_patchCells.TryGetValue(where.Cell, out var cached)) return cached;
        var cellOverride = new Cell(winningCell.FormKey, SkyrimRelease.SkyrimSE);
        // Preserve the cell record's own fields but carry no child records (references or
        // other navmeshes): the patch only overrides the navmeshes it edited.
        var mask = new Cell.TranslationMask(defaultOn: true)
        {
            Persistent = false,
            Temporary = false,
            NavigationMeshes = new NavigationMesh.TranslationMask(defaultOn: false),
        };
        cellOverride.DeepCopyIn(winningCell, mask);
        if (!where.World.IsNull)
        {
            var worlds = _game.WorldCopies(where.World);
            if (worlds.Count == 0) return null;
            if (!_patchWorlds.TryGetValue(where.World, out var ws))
            {
                ws = new Worldspace(where.World, SkyrimRelease.SkyrimSE);
                ws.DeepCopyIn(worlds[^1].World, new Worldspace.TranslationMask(defaultOn: true) { SubCells = false });
                patch.Worldspaces.Set(ws);
                _patchWorlds[where.World] = ws;
            }
            ws.AddCell(cellOverride);
        }
        else
        {
            // Interior cells live under block 0 / sub-block 0 of the top-level CELL group.
            var block = patch.Cells.Records.FirstOrDefault(b => b.BlockNumber == 0);
            if (block is null)
            {
                block = new CellBlock { BlockNumber = 0 };
                patch.Cells.Records.Add(block);
            }
            var sub = block.SubBlocks.FirstOrDefault(s => s.BlockNumber == 0);
            if (sub is null)
            {
                sub = new CellSubBlock { BlockNumber = 0 };
                block.SubBlocks.Add(sub);
            }
            sub.Cells.Add(cellOverride);
        }
        _patchCells[where.Cell] = cellOverride;
        return cellOverride;
    }

    private static void ApplyGeometry(NavigationMesh nav, NavmeshState state)
    {
        var data = nav.Data ??= new NavigationMeshData();
        data.Vertices.Clear();
        float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
        float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
        foreach (var v in state.Vertices)
        {
            data.Vertices.Add(new P3Float(v.X, v.Y, v.Z));
            minX = MathF.Min(minX, v.X); minY = MathF.Min(minY, v.Y); minZ = MathF.Min(minZ, v.Z);
            maxX = MathF.Max(maxX, v.X); maxY = MathF.Max(maxY, v.Y); maxZ = MathF.Max(maxZ, v.Z);
        }
        if (state.Vertices.Count > 0)
        {
            data.Min = new P3Float(minX, minY, minZ);
            data.Max = new P3Float(maxX, maxY, maxZ);
        }

        data.Triangles.Clear();
        foreach (var t in state.Triangles)
        {
            data.Triangles.Add(new NavmeshTriangle
            {
                Vertices = new P3Int16((short)t.Vertex0, (short)t.Vertex1, (short)t.Vertex2),
                EdgeLink_0_1 = (short)t.EdgeLink0,
                EdgeLink_1_2 = (short)t.EdgeLink1,
                EdgeLink_2_0 = (short)t.EdgeLink2,
                Flags = ToMutagenFlags(t.Flags),
                CoverFlags = t.CoverFlags,
                IsCover = t.IsCover,
            });
        }
    }

    private static NavmeshTriangle.Flag ToMutagenFlags(NavmeshTriangleFlags flags)
    {
        var result = default(NavmeshTriangle.Flag);
        if (flags.HasFlag(NavmeshTriangleFlags.EdgeLink_0_1)) result |= NavmeshTriangle.Flag.EdgeLink_0_1;
        if (flags.HasFlag(NavmeshTriangleFlags.EdgeLink_1_2)) result |= NavmeshTriangle.Flag.EdgeLink_1_2;
        if (flags.HasFlag(NavmeshTriangleFlags.EdgeLink_2_0)) result |= NavmeshTriangle.Flag.EdgeLink_2_0;
        if (flags.HasFlag(NavmeshTriangleFlags.Deleted)) result |= NavmeshTriangle.Flag.Deleted;
        if (flags.HasFlag(NavmeshTriangleFlags.NoLargeCreatures)) result |= NavmeshTriangle.Flag.NoLargeCreatures;
        if (flags.HasFlag(NavmeshTriangleFlags.Overlapping)) result |= NavmeshTriangle.Flag.Overlapping;
        if (flags.HasFlag(NavmeshTriangleFlags.Preferred)) result |= NavmeshTriangle.Flag.Preferred;
        if (flags.HasFlag(NavmeshTriangleFlags.Water)) result |= NavmeshTriangle.Flag.Water;
        if (flags.HasFlag(NavmeshTriangleFlags.Door)) result |= NavmeshTriangle.Flag.Door;
        if (flags.HasFlag(NavmeshTriangleFlags.Found)) result |= NavmeshTriangle.Flag.Found;
        return result;
    }

    private ISkyrimMod Patch()
    {
        if (_patch is { } p) return p;
        _patch = new SkyrimMod(ModKey.FromNameAndExtension("SkyRender_NavSync.esp"), SkyrimRelease.SkyrimSE);
        return _patch;
    }

    private static bool TryFormKey(RecordKey key, out FormKey formKey)
    {
        try
        {
            formKey = new FormKey(ModKey.FromNameAndExtension(key.Plugin), key.Id);
            return true;
        }
        catch
        {
            formKey = FormKey.Null;
            return false;
        }
    }
}
