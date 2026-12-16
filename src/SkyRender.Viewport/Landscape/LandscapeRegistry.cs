using System;
using System.Collections.Generic;
using OpenTK.Mathematics;
using SkyRender.World;

namespace SkyRender.Viewport.Landscape;

/// <summary>One registered landscape cell: the host's plain-data <see cref="TerrainCell"/>
/// (what the tools edit), its GPU form (whose quadrant meshes re-upload after an edit) and
/// the scene node that draws it. The installer registers cells as it installs them — the
/// same moment it registers placed references — so the session's landscape tool and the
/// host API can address terrain by grid coordinates or node.</summary>
public sealed record LandscapeEntry(TerrainCell Cell, GlTerrainCell Gpu, ulong NodeId);

/// <summary>One registered water surface: the host's plain-data <see cref="WaterSurface"/>
/// (whose flowmap the flow brush paints) and its GPU mesh (whose flow texture the debounced
/// refresh re-uploads).</summary>
public sealed record WaterEntry(WaterSurface Surface, GlMesh Mesh);

/// <summary>The session's registry of loaded landscape cells. The installer fills it (via
/// <see cref="ViewportSession.Landscape"/>); the landscape tool finds the cells a brush
/// touches through it, and the host API addresses cells by grid coordinates through it.
/// Registration happens on the GL thread, like every installer call.</summary>
public sealed class LandscapeRegistry
{
    private readonly Dictionary<ulong, LandscapeEntry> _byNode = [];
    private readonly Dictionary<(int, int), LandscapeEntry> _byGrid = [];
    private readonly Dictionary<(int, int), WaterEntry> _waterByGrid = [];

    /// <summary>Registers one cell. Re-registering the same node replaces the entry (a cell
    /// reinstalled after a scene swap); registering a node that already carries a different
    /// cell throws — the installer minted the node for one cell.</summary>
    public void Register(TerrainCell cell, GlTerrainCell gpu, ulong nodeId)
    {
        if (_byNode.TryGetValue(nodeId, out var existing) && existing.Cell != cell)
            throw new ArgumentException($"Scene node {nodeId} is already registered for terrain {existing.Cell.GridX}, {existing.Cell.GridY}.");
        _byNode.Remove(nodeId);
        _byGrid.Remove((cell.GridX, cell.GridY));
        var entry = new LandscapeEntry(cell, gpu, nodeId);
        _byNode[nodeId] = entry;
        _byGrid[(cell.GridX, cell.GridY)] = entry;
    }

    /// <summary>Drops a node's entry (the cell left the scene for good).</summary>
    public void Unregister(ulong nodeId)
    {
        if (!_byNode.Remove(nodeId, out var entry)) return;
        _byGrid.Remove((entry.Cell.GridX, entry.Cell.GridY));
    }

    public LandscapeEntry? ByNode(ulong nodeId) => _byNode.GetValueOrDefault(nodeId);

    public LandscapeEntry? At(int gridX, int gridY) => _byGrid.GetValueOrDefault((gridX, gridY));

    /// <summary>Registers one water surface, keyed on the grid square it covers (a surface
    /// spans one cell). Re-registering the square replaces the entry.</summary>
    public void RegisterWater(WaterSurface surface, GlMesh mesh)
    {
        int gx = (int)MathF.Floor((surface.X0 + surface.X1) * 0.5f / TerrainCell.CellSize);
        int gy = (int)MathF.Floor((surface.Y0 + surface.Y1) * 0.5f / TerrainCell.CellSize);
        _waterByGrid[(gx, gy)] = new WaterEntry(surface, mesh);
    }

    /// <summary>The water surface over a world XY, or null when that square has none loaded.</summary>
    public WaterEntry? WaterAt(float x, float y)
    {
        int gx = (int)MathF.Floor(x / TerrainCell.CellSize), gy = (int)MathF.Floor(y / TerrainCell.CellSize);
        return _waterByGrid.GetValueOrDefault((gx, gy));
    }

    /// <summary>Every registered water surface, unordered.</summary>
    public IEnumerable<WaterEntry> WaterEntries => _waterByGrid.Values;

    /// <summary>The water surfaces whose squares a brush circle (world XY centre and radius)
    /// touches.</summary>
    public IEnumerable<WaterEntry> WaterUnder(System.Numerics.Vector2 centre, float radius)
    {
        foreach (var entry in _waterByGrid.Values)
        {
            var origin = new System.Numerics.Vector2(entry.Surface.X0, entry.Surface.Y0);
            var closest = new System.Numerics.Vector2(
                Math.Clamp(centre.X, origin.X, origin.X + TerrainCell.CellSize),
                Math.Clamp(centre.Y, origin.Y, origin.Y + TerrainCell.CellSize));
            var d = closest - centre;
            if (d.LengthSquared() <= radius * radius) yield return entry;
        }
    }

    /// <summary>Every registered cell, unordered.</summary>
    public IEnumerable<LandscapeEntry> Entries => _byNode.Values;

    /// <summary>The cells whose vertex grids a brush circle (world XY centre and radius)
    /// touches. A cell's grid spans its 4096-unit square; a circle overlapping that square
    /// can reach its vertices.</summary>
    public IEnumerable<LandscapeEntry> Under(System.Numerics.Vector2 centre, float radius)
    {
        foreach (var entry in _byGrid.Values)
        {
            var origin = new System.Numerics.Vector2(entry.Cell.GridX * TerrainCell.CellSize,
                entry.Cell.GridY * TerrainCell.CellSize);
            var closest = new System.Numerics.Vector2(
                Math.Clamp(centre.X, origin.X, origin.X + TerrainCell.CellSize),
                Math.Clamp(centre.Y, origin.Y, origin.Y + TerrainCell.CellSize));
            var d = closest - centre;
            if (d.LengthSquared() <= radius * radius) yield return entry;
        }
    }
}

/// <summary>Ray∩terrain picking over the registry's heightfields: the brush centre and the
/// cursor's anchor. Marches the ray against the interpolated heightfield (the same
/// triangles the terrain draws) and bisects the crossing — robust where triangle picking
/// is not (the heightfield is the source of truth, and the ray can start inside a hill).</summary>
public static class LandscapePicking
{
    /// <summary>The first terrain hit along a mesh-space (Y-up) pick ray: the cell, the hit
    /// point in Skyrim Z-up world units and the distance along the ray. Null when the ray
    /// misses every registered cell.</summary>
    public static (LandscapeEntry Entry, System.Numerics.Vector3 WorldPoint, float Distance)? RayTerrain(
        LandscapeRegistry registry, in Selection.Ray ray, float maxDistance = 200000f)
    {
        // The ray into Z-up world space: positions through the swap, directions as directions.
        var origin = ReferencePlacement.ToWorldSpace(new OpenTK.Mathematics.Vector3(ray.Origin));
        var direction = ReferencePlacement.ToWorldSpace(new OpenTK.Mathematics.Vector3(ray.Direction));

        // March: the heightfield is piecewise linear, so a sign change of (y - height) is a
        // crossing; bisect it. Steps are coarse (the terrain's own vertex spacing is 128) and
        // the bisection refines to sub-unit precision.
        const float step = 32f;
        bool? prevAbove = null;
        for (float t = 0f; t < maxDistance; t += step)
        {
            var p = origin + direction * t;
            float? height = HeightAt(registry, p.X, p.Y);
            if (height is not { } h) { prevAbove = null; continue; }
            bool above = p.Z >= h;
            if (prevAbove is { } wasAbove && wasAbove != above)
            {
                float lo = t - step, hi = t;
                for (int i = 0; i < 24; i++)
                {
                    float mid = (lo + hi) * 0.5f;
                    var m = origin + direction * mid;
                    float mh = HeightAt(registry, m.X, m.Y) ?? h;
                    if ((m.Z >= mh) == wasAbove) lo = mid; else hi = mid;
                }
                float hit = (lo + hi) * 0.5f;
                var point = origin + direction * hit;
                var cell = CellAt(registry, point.X, point.Y);
                if (cell is null) continue;
                return (cell, point, hit);
            }
            prevAbove = above;
        }
        return null;
    }

    /// <summary>The interpolated drawn height at a Z-up world XY, or null where no cell is
    /// loaded. Reads the registered cells' live height arrays (an edit shows immediately).</summary>
    public static float? HeightAt(LandscapeRegistry registry, float x, float y)
    {
        int gx = (int)MathF.Floor(x / TerrainCell.CellSize), gy = (int)MathF.Floor(y / TerrainCell.CellSize);
        var entry = registry.At(gx, gy);
        if (entry is null) return null;
        float fx = (x - gx * TerrainCell.CellSize) / TerrainCell.VertexSpacing;
        float fy = (y - gy * TerrainCell.CellSize) / TerrainCell.VertexSpacing;
        int ix = Math.Clamp((int)MathF.Floor(fx), 0, TerrainCell.Side - 2);
        int iy = Math.Clamp((int)MathF.Floor(fy), 0, TerrainCell.Side - 2);
        float u = fx - ix, v = fy - iy;
        var cell = entry.Cell;
        float h00 = cell.HeightAt(ix, iy), h10 = cell.HeightAt(ix + 1, iy);
        float h11 = cell.HeightAt(ix + 1, iy + 1), h01 = cell.HeightAt(ix, iy + 1);
        // The same diagonal split the terrain mesh draws: lower triangle (x,y)-(x+1,y)-(x+1,y+1)
        // when u >= v, upper one otherwise.
        return u >= v ? h00 + (h10 - h00) * u + (h11 - h10) * v
                      : h00 + (h11 - h01) * u + (h01 - h00) * v;
    }

    private static LandscapeEntry? CellAt(LandscapeRegistry registry, float x, float y)
    {
        int gx = (int)MathF.Floor(x / TerrainCell.CellSize), gy = (int)MathF.Floor(y / TerrainCell.CellSize);
        return registry.At(gx, gy);
    }
}
