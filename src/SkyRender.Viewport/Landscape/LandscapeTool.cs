using System;
using System.Collections.Generic;
using System.Linq;
using OpenTK.Mathematics;
using SkyRender.Viewport.Editing;
using SkyRender.Viewport.Session;
using SkyRender.World;

namespace SkyRender.Viewport.Landscape;

/// <summary>What the landscape tool does while engaged.</summary>
public enum LandscapeToolKind
{
    /// <summary>The tool is off: the left button is navigation and selection again.</summary>
    None,
    Raise,
    Lower,
    /// <summary>Drags the terrain towards the height sampled where the stroke started.</summary>
    Flatten,
    /// <summary>Blends each vertex towards the average of its neighbours.</summary>
    Smooth,
    /// <summary>Paints the selected texture's alpha layer up (paint-tools phase).</summary>
    Paint,
    /// <summary>Paints the selected texture's alpha layer down (paint-tools phase).</summary>
    Erase,
}

/// <summary>The landscape tool's live settings and cursor state. A host UI (the demo's
/// ImGui window) writes the settings; the session fills <see cref="Cursor"/> and
/// <see cref="StrokeActive"/> every frame while a tool is engaged.</summary>
public sealed class LandscapeToolState
{
    public LandscapeToolKind Kind { get; set; } = LandscapeToolKind.None;

    /// <summary>The brush radius in world units (a vertex spacing is 128).</summary>
    public float Radius { get; set; } = 256f;

    /// <summary>How hard the brush works, 0..1.</summary>
    public float Strength { get; set; } = 0.5f;

    /// <summary>The height <see cref="LandscapeToolKind.Flatten"/> drags towards, sampled
    /// where the stroke started (the session writes it; a host may overwrite it mid-stroke).</summary>
    public float FlattenHeight { get; set; }

    /// <summary>Which texture the paint brushes work on: the index into a quadrant's texture
    /// list (0 = the base texture, 1..8 = the alpha layers), as the demo's texture picker
    /// presents them.</summary>
    public int PaintTexture { get; set; }

    /// <summary>Where the brush sits on the terrain (Z-up world units), or null when the
    /// pointer is off the terrain or no tool is engaged. Updated every frame.</summary>
    public System.Numerics.Vector3? Cursor { get; internal set; }

    /// <summary>True while a stroke is in progress (the left button is down over terrain).</summary>
    public bool StrokeActive { get; internal set; }
}

/// <summary>The landscape brush: applies a tool to every vertex under its circle, with a
/// smoothstep falloff from the centre. Height writes go through
/// <see cref="WriteHeight"/>, which keeps the shared edge vertices of neighbouring cells
/// in step (vertex 32 of a cell is vertex 0 of its neighbour), and reports every cell it
/// touched so the caller re-uploads the right quadrant meshes.</summary>
public static class LandscapeBrush
{
    /// <summary>Height change per second at full strength and falloff, in world units.</summary>
    public const float SculptRate = 2000f;
    /// <summary>How fast Flatten and Smooth close the gap to their target per second at
    /// full strength (an exponential approach: 8 ≈ half the gap every ~87 ms).</summary>
    public const float BlendRate = 8f;

    /// <summary>Applies one brush step. Returns the cells whose heights changed this call
    /// (the caller re-uploads their quadrant meshes and, at stroke end, snapshots them for
    /// undo). <paramref name="before"/> collects each cell's untouched heights the first
    /// time the brush modifies it — pass the stroke's snapshot dictionary.</summary>
    public static HashSet<TerrainCell> Apply(LandscapeRegistry registry, LandscapeToolKind kind,
        System.Numerics.Vector3 centre, float radius, float strength, float flattenHeight, float dt,
        Dictionary<TerrainCell, float[]>? before = null)
    {
        var touched = new HashSet<TerrainCell>();
        if (kind is LandscapeToolKind.None or LandscapeToolKind.Paint or LandscapeToolKind.Erase) return touched;
        if (radius <= 0f || strength <= 0f || dt <= 0f) return touched;

        var candidates = registry.Under(new System.Numerics.Vector2(centre.X, centre.Y), radius).ToList();

        // Snapshot every candidate cell before the first write: a shared-edge write from a
        // neighbour's pass would otherwise be captured as the cell's "before".
        if (before is not null)
            foreach (var entry in candidates)
                if (!before.ContainsKey(entry.Cell)) before[entry.Cell] = (float[])entry.Cell.Heights.Clone();

        foreach (var entry in candidates)
        {
            var cell = entry.Cell;
            bool changed = false;
            for (int y = 0; y < TerrainCell.Side; y++)
            {
                for (int x = 0; x < TerrainCell.Side; x++)
                {
                    var vertex = cell.VertexPosition(x, y);
                    float dx = vertex.X - centre.X, dy = vertex.Y - centre.Y;
                    float d = MathF.Sqrt(dx * dx + dy * dy);
                    if (d >= radius) continue;
                    float t = 1f - d / radius;
                    float falloff = t * t * (3f - 2f * t);   // smoothstep: flat centre, zero rim

                    float h = cell.Heights[y * TerrainCell.Side + x];
                    float target = kind switch
                    {
                        LandscapeToolKind.Raise => h + strength * falloff * SculptRate * dt,
                        LandscapeToolKind.Lower => h - strength * falloff * SculptRate * dt,
                        LandscapeToolKind.Flatten => h + (flattenHeight - h) * MathF.Min(1f, strength * falloff * BlendRate * dt),
                        LandscapeToolKind.Smooth => h + (NeighbourAverage(cell, x, y) - h) * MathF.Min(1f, strength * falloff * BlendRate * dt),
                        _ => h,
                    };
                    if (MathF.Abs(target - h) < 1e-4f) continue;
                    WriteHeight(registry, cell, x, y, target);
                    changed = true;
                }
            }
            if (changed) touched.Add(cell);
        }
        return touched;
    }

    /// <summary>The average of the vertex's in-grid neighbours (clamped at the cell's
    /// border — cross-cell smoothing would need the neighbour's arrays and is not worth
    /// the seam it would still leave).</summary>
    private static float NeighbourAverage(TerrainCell cell, int x, int y)
    {
        float sum = 0f;
        int count = 0;
        for (int ny = Math.Max(0, y - 1); ny <= Math.Min(TerrainCell.Side - 1, y + 1); ny++)
            for (int nx = Math.Max(0, x - 1); nx <= Math.Min(TerrainCell.Side - 1, x + 1); nx++)
            {
                if (nx == x && ny == y) continue;
                sum += cell.Heights[ny * TerrainCell.Side + nx];
                count++;
            }
        return count > 0 ? sum / count : cell.Heights[y * TerrainCell.Side + x];
    }

    /// <summary>Writes one vertex's height into every cell that shares it. A cell's border
    /// vertices are its neighbours' border vertices (vertex 32 is the +x neighbour's 0),
    /// so an edit near a border must land in both arrays or the seam shows; corners touch
    /// the diagonal cell too. Cells written this way are added to <paramref name="touched"/>
    /// so the caller re-uploads them.</summary>
    public static void WriteHeight(LandscapeRegistry registry, TerrainCell cell, int x, int y, float value,
        HashSet<TerrainCell>? touched = null)
    {
        void Write(TerrainCell? target, int lx, int ly)
        {
            if (target is null) return;
            target.Heights[ly * TerrainCell.Side + lx] = value;
            touched?.Add(target);
        }

        int last = TerrainCell.Side - 1;
        Write(cell, x, y);
        if (x == last) Write(registry.At(cell.GridX + 1, cell.GridY)?.Cell, 0, y);
        if (x == 0) Write(registry.At(cell.GridX - 1, cell.GridY)?.Cell, last, y);
        if (y == last) Write(registry.At(cell.GridX, cell.GridY + 1)?.Cell, x, 0);
        if (y == 0) Write(registry.At(cell.GridX, cell.GridY - 1)?.Cell, x, last);
        if (x == last && y == last) Write(registry.At(cell.GridX + 1, cell.GridY + 1)?.Cell, 0, 0);
        if (x == 0 && y == last) Write(registry.At(cell.GridX - 1, cell.GridY + 1)?.Cell, last, 0);
        if (x == last && y == 0) Write(registry.At(cell.GridX + 1, cell.GridY - 1)?.Cell, 0, last);
        if (x == 0 && y == 0) Write(registry.At(cell.GridX - 1, cell.GridY - 1)?.Cell, last, last);
    }
}

/// <summary>A finished landscape stroke: every touched cell's heights before and after.
/// Undo and redo write the snapshots back and re-upload the touched cells' quadrant
/// meshes, so the reversal is visible immediately and the host's record sync (which reads
/// the cell's arrays through the landscape API) sees the same data either way.</summary>
public sealed class LandscapeEdit : IViewportEdit
{
    private sealed class Entry
    {
        public required TerrainCell Cell;
        public required GlTerrainCell Gpu;
        public required float[] Before;
        public required float[] After;
    }

    private readonly List<Entry> _entries;

    public LandscapeEdit(List<(TerrainCell Cell, GlTerrainCell Gpu, float[] Before, float[] After)> entries) =>
        _entries = entries.Select(e => new Entry { Cell = e.Cell, Gpu = e.Gpu, Before = e.Before, After = e.After }).ToList();

    public string Label => _entries.Count == 1 ? $"Sculpt terrain {_entries[0].Cell.GridX}, {_entries[0].Cell.GridY}"
        : $"Sculpt terrain ({_entries.Count} cells)";

    public void Undo(ViewportSession session)
    {
        foreach (var e in _entries) Restore(session, e, e.Before);
    }

    public void Redo(ViewportSession session)
    {
        foreach (var e in _entries) Restore(session, e, e.After);
    }

    private static void Restore(ViewportSession session, Entry e, float[] heights)
    {
        Array.Copy(heights, e.Cell.Heights, heights.Length);
        for (int q = 0; q < 4; q++) GlWorldFactory.UpdateTerrainQuadrant(e.Gpu, q);
        session.RaiseLandscapeChanged(e.Cell);
    }
}
