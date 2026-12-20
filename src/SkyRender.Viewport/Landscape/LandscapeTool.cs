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
    /// <summary>Grabs the terrain under the brush and follows the pointer's vertical
    /// movement: dragging up raises, down lowers, 1:1 with the cursor at the brush's depth.</summary>
    Drag,
    /// <summary>Blends each vertex towards the average of its neighbours.</summary>
    Smooth,
    /// <summary>Paints the selected texture's layer up (the base texture erases every layer).</summary>
    Paint,
    /// <summary>Paints the selected texture's layer down.</summary>
    Erase,
    /// <summary>Blends each vertex's colour towards the tool's colour: tints the terrain
    /// without touching its texture layers (the record's VCLR vertex colours).</summary>
    VertexPaint,
    /// <summary>Paints the water flowmap under the brush: the flow's direction, speed or
    /// scale, which the water shader animates the wave normal along.</summary>
    WaterFlow,
}

/// <summary>What the water flow brush paints.</summary>
public enum WaterFlowBrushMode
{
    /// <summary>The flow's direction (a compass angle; blending wraps 0/360° correctly).</summary>
    Direction,
    /// <summary>The flow's speed, 0..1.</summary>
    Speed,
    /// <summary>The flow's scale, 0..1.</summary>
    Scale,
}

/// <summary>The landscape tool's live settings and cursor state. A host UI (the demo's
/// Avalonia toolbar) writes the settings; the session fills <see cref="Cursor"/> and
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

    /// <summary>The texture the paint brushes work on, as the host's texture picker presents
    /// it. Null paints the base texture: every layer under the brush is erased. Only read
    /// by the paint brushes.</summary>
    public TerrainTexture? PaintTexture { get; set; }

    /// <summary>The colour <see cref="LandscapeToolKind.VertexPaint"/> blends towards,
    /// 0..1 per channel. Only read by the vertex-colour brush.</summary>
    public System.Numerics.Vector3 VertexColor { get; set; } = new(1f, 1f, 1f);

    /// <summary>What the <see cref="LandscapeToolKind.WaterFlow"/> brush paints.</summary>
    public WaterFlowBrushMode FlowMode { get; set; } = WaterFlowBrushMode.Direction;

    /// <summary>The flow speed the brush paints, 0..1. Only read by the flow brush's Speed mode.</summary>
    public float FlowSpeed { get; set; } = 1f;

    /// <summary>The flow scale the brush paints, 0..1. Only read by the flow brush's Scale mode.</summary>
    public float FlowScale { get; set; } = 1f;

    /// <summary>Where the brush sits on the terrain (Z-up world units), or null when the
    /// pointer is off the terrain or no tool is engaged. Updated every frame.</summary>
    public System.Numerics.Vector3? Cursor { get; internal set; }

    /// <summary>True while a stroke is in progress (the left button is down over terrain).</summary>
    public bool StrokeActive { get; internal set; }
}

/// <summary>One cell's editable state, captured for undo: the height grid and, per
/// quadrant, the base texture and the layer list with cloned opacity arrays.</summary>
public sealed class LandscapeCellSnapshot
{
    private readonly (TerrainTexture? Base, TerrainLayer[] Layers)?[] _quadrants = new (TerrainTexture?, TerrainLayer[])?[4];

    /// <summary>The captured height grid (never mutated after capture).</summary>
    public float[] Heights { get; }

    /// <summary>The captured colour grid, or null when the cell carried none.</summary>
    public System.Numerics.Vector3[]? Colors { get; }

    private LandscapeCellSnapshot(float[] heights, System.Numerics.Vector3[]? colors)
    {
        Heights = heights;
        Colors = colors;
    }

    public static LandscapeCellSnapshot Of(TerrainCell cell)
    {
        var snap = new LandscapeCellSnapshot((float[])cell.Heights.Clone(),
            cell.Colors is { } colors ? (System.Numerics.Vector3[])colors.Clone() : null);
        for (int q = 0; q < 4; q++)
        {
            var quad = cell.Quadrants[q];
            if (quad is null) continue;
            snap._quadrants[q] = (quad.Base,
                quad.Layers.Select(l => new TerrainLayer(l.Texture, (float[])l.Opacity.Clone())).ToArray());
        }
        return snap;
    }

    /// <summary>Writes the snapshot back into the cell: heights and, per quadrant, a fresh
    /// <see cref="TerrainQuadrant"/> carrying the captured base and layers (the same
    /// opacity arrays the snapshot cloned, so a restore is exact).</summary>
    public void RestoreInto(TerrainCell cell)
    {
        Array.Copy(Heights, cell.Heights, Heights.Length);
        cell.Colors = Colors is { } colors ? (System.Numerics.Vector3[])colors.Clone() : null;
        for (int q = 0; q < 4; q++)
            cell.Quadrants[q] = _quadrants[q] is { } snap
                ? new TerrainQuadrant { Base = snap.Base, Layers = snap.Layers }
                : null;
    }

    /// <summary>True when the two snapshots carry the same heights and the same paint
    /// (per quadrant: the same base, the same layer textures, the same opacities) — the
    /// stroke-end filter that keeps unchanged cells out of the undo stack.</summary>
    public bool SameAs(LandscapeCellSnapshot other)
    {
        if (other is null) return false;
        if (!Heights.AsSpan().SequenceEqual(other.Heights)) return false;
        if (Colors is { } colors)
        {
            if (other.Colors is not { } otherColors) return false;
            if (!colors.AsSpan().SequenceEqual(otherColors)) return false;
        }
        else if (other.Colors is not null) return false;
        for (int q = 0; q < 4; q++)
        {
            var a = _quadrants[q]; var b = other._quadrants[q];
            if (a is null != b is null) return false;
            if (a is not { } sa) continue;
            var sb = b!.Value;
            if (!ReferenceEquals(sa.Base, sb.Base)) return false;
            if (sa.Layers.Length != sb.Layers.Length) return false;
            for (int li = 0; li < sa.Layers.Length; li++)
            {
                if (!string.Equals(sa.Layers[li].Texture.DiffusePath, sb.Layers[li].Texture.DiffusePath,
                    StringComparison.OrdinalIgnoreCase)) return false;
                if (!sa.Layers[li].Opacity.AsSpan().SequenceEqual(sb.Layers[li].Opacity)) return false;
            }
        }
        return true;
    }
}

/// <summary>The landscape brush: applies a tool to every vertex under its circle, with a
/// smoothstep falloff from the centre. Height writes go through
/// <see cref="WriteHeight"/>, which keeps the shared edge vertices of neighbouring cells
/// in step (vertex 32 of a cell is vertex 0 of its neighbour); paint writes go through the
/// same shared-vertex rule across cells and quadrants. Both report every cell they
/// touched so the caller re-uploads the right meshes.</summary>
public static class LandscapeBrush
{
    /// <summary>Height change per second at full strength and falloff, in world units.</summary>
    public const float SculptRate = 2000f;
    /// <summary>How fast Flatten and Smooth close the gap to their target per second at
    /// full strength (an exponential approach: 8 ≈ half the gap every ~87 ms).</summary>
    public const float BlendRate = 8f;
    /// <summary>Opacity change per second at full strength and falloff.</summary>
    public const float PaintRate = 2.5f;

    /// <summary>Applies one brush step. Returns the cells whose data changed this call
    /// (the caller re-uploads their meshes). <paramref name="before"/> captures each
    /// candidate cell's untouched state the first time the brush runs over it — pass the
    /// stroke's snapshot dictionary. <paramref name="structureChanged"/> collects the cells
    /// whose quadrant layer lists changed (a paint created or replaced a layer): their
    /// meshes need a material refresh, not just a weight re-upload.</summary>
    public static HashSet<TerrainCell> Apply(LandscapeRegistry registry, LandscapeToolKind kind,
        System.Numerics.Vector3 centre, float radius, float strength, float flattenHeight, float dt,
        TerrainTexture? paintTexture = null,
        Dictionary<TerrainCell, LandscapeCellSnapshot>? before = null,
        HashSet<TerrainCell>? structureChanged = null,
        System.Numerics.Vector3? vertexColor = null)
    {
        var touched = new HashSet<TerrainCell>();
        if (kind == LandscapeToolKind.None || radius <= 0f || strength <= 0f || dt <= 0f) return touched;

        var candidates = registry.Under(new System.Numerics.Vector2(centre.X, centre.Y), radius).ToList();

        // Snapshot every candidate cell before the first write: a shared-edge write from a
        // neighbour's pass would otherwise be captured as the cell's "before".
        if (before is not null)
            foreach (var entry in candidates)
                if (!before.ContainsKey(entry.Cell)) before[entry.Cell] = LandscapeCellSnapshot.Of(entry.Cell);

        if (kind is LandscapeToolKind.Paint or LandscapeToolKind.Erase)
        {
            // A world vertex shared by several cells (and quadrants) must be painted once,
            // not once per copy: deduplicate on the vertex's world grid position.
            var painted = new HashSet<(int, int)>();
            foreach (var entry in candidates)
            {
                var cell = entry.Cell;
                for (int y = 0; y < TerrainCell.Side; y++)
                    for (int x = 0; x < TerrainCell.Side; x++)
                    {
                        var vertex = cell.VertexPosition(x, y);
                        float dx = vertex.X - centre.X, dy = vertex.Y - centre.Y;
                        float d = MathF.Sqrt(dx * dx + dy * dy);
                        if (d >= radius) continue;
                        if (!painted.Add(((int)vertex.X, (int)vertex.Y))) continue;
                        float t = 1f - d / radius;
                        float falloff = t * t * (3f - 2f * t);
                        PaintVertex(registry, vertex.X, vertex.Y, kind, paintTexture,
                            strength * falloff * PaintRate * dt, touched, structureChanged);
                    }
            }
            return touched;
        }

        if (kind == LandscapeToolKind.VertexPaint)
        {
            if (vertexColor is not { } target) return touched;
            foreach (var entry in candidates)
            {
                var cell = entry.Cell;
                for (int y = 0; y < TerrainCell.Side; y++)
                    for (int x = 0; x < TerrainCell.Side; x++)
                    {
                        var vertex = cell.VertexPosition(x, y);
                        float dx = vertex.X - centre.X, dy = vertex.Y - centre.Y;
                        float d = MathF.Sqrt(dx * dx + dy * dy);
                        if (d >= radius) continue;
                        float t = 1f - d / radius;
                        float falloff = t * t * (3f - 2f * t);
                        var colors = cell.Colors ??= NewWhiteColors();
                        var c = colors[y * TerrainCell.Side + x];
                        var blended = c + (target - c) * MathF.Min(1f, strength * falloff * BlendRate * dt);
                        if (System.Numerics.Vector3.DistanceSquared(blended, c) < 1e-8f) continue;
                        WriteColor(registry, cell, x, y, blended, touched);
                    }
            }
            return touched;
        }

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
                        // Drag follows the pointer 1:1: the blend factor is the falloff alone
                        // (the centre snaps to the target the first frame it covers it), so
                        // the terrain tracks the cursor instead of easing towards it.
                        LandscapeToolKind.Drag => h + (flattenHeight - h) * MathF.Min(1f, strength * falloff),
                        LandscapeToolKind.Smooth => h + (NeighbourAverage(cell, x, y) - h) * MathF.Min(1f, strength * falloff * BlendRate * dt),
                        _ => h,
                    };
                    if (MathF.Abs(target - h) < 1e-4f) continue;
                    WriteHeight(registry, cell, x, y, target, touched);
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

    /// <summary>Writes one vertex's colour into every cell that shares it — the same
    /// shared-vertex rule as <see cref="WriteHeight"/>. A cell that carried no colour
    /// grid gains one filled white (the shader's default for a missing VCLR), so only
    /// the painted vertex changes its look.</summary>
    public static void WriteColor(LandscapeRegistry registry, TerrainCell cell, int x, int y,
        System.Numerics.Vector3 value, HashSet<TerrainCell>? touched = null)
    {
        void Write(TerrainCell? target, int lx, int ly)
        {
            if (target is null) return;
            target.Colors ??= NewWhiteColors();
            target.Colors[ly * TerrainCell.Side + lx] = value;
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

    private static System.Numerics.Vector3[] NewWhiteColors()
    {
        var colors = new System.Numerics.Vector3[TerrainCell.Side * TerrainCell.Side];
        colors.AsSpan().Fill(System.Numerics.Vector3.One);
        return colors;
    }

    /// <summary>Applies one flow-brush step: paints a circular dab into every water
    /// surface's flowmap the brush circle touches. A flowmap pixel is a 64th of a cell
    /// (64 world units). <paramref name="before"/> captures each touched surface's flowmap
    /// the first time the brush runs over it — pass the stroke's snapshot dictionary.
    /// Returns the surfaces whose flowmap changed this call.</summary>
    public static HashSet<WaterSurface> ApplyFlow(LandscapeRegistry registry, System.Numerics.Vector2 centre,
        float radius, float strength, WaterFlowBrushMode mode, float directionDegrees, float speed, float scale,
        Dictionary<WaterSurface, WaterFlowmap>? before = null)
    {
        var touched = new HashSet<WaterSurface>();
        if (radius <= 0f || strength <= 0f) return touched;
        foreach (var entry in registry.WaterUnder(centre, radius))
        {
            var surface = entry.Surface;
            var map = surface.Flowmap ??= WaterFlowmap.Blank();
            before?.TryAdd(surface, map.Clone());
            float px = (centre.X - surface.X0) / TerrainCell.CellSize * WaterFlowmap.Size;
            float py = (centre.Y - surface.Y0) / TerrainCell.CellSize * WaterFlowmap.Size;
            float pr = radius / TerrainCell.CellSize * WaterFlowmap.Size;
            PaintFlowDab(map, px, py, pr, strength, mode, directionDegrees, speed, scale);
            touched.Add(surface);
        }
        return touched;
    }

    /// <summary>One flow dab: blends the pixels under the circle towards the brush's target
    /// with a smoothstep falloff. Direction blends the underlying vectors, which handles the
    /// 0/360° wrap-around correctly.</summary>
    private static void PaintFlowDab(WaterFlowmap map, float x, float y, float radius, float strength,
        WaterFlowBrushMode mode, float directionDegrees, float speed, float scale)
    {
        radius = MathF.Max(0.5f, radius);
        int minX = Math.Max(0, (int)MathF.Floor(x - radius));
        int maxX = Math.Min(WaterFlowmap.Size - 1, (int)MathF.Ceiling(x + radius));
        int minY = Math.Max(0, (int)MathF.Floor(y - radius));
        int maxY = Math.Min(WaterFlowmap.Size - 1, (int)MathF.Ceiling(y + radius));
        var target = WaterFlowmap.DirectionFromAngleDegrees(directionDegrees);

        for (int py = minY; py <= maxY; py++)
            for (int px = minX; px <= maxX; px++)
            {
                float dx = px + 0.5f - x, dy = py + 0.5f - y;
                float d = MathF.Sqrt(dx * dx + dy * dy);
                if (d > radius) continue;
                float t = 1f - d / radius;
                float blend = strength * (t * t * (3f - 2f * t));
                if (blend <= 0f) continue;

                int i = WaterFlowmap.Index(px, py);
                switch (mode)
                {
                    case WaterFlowBrushMode.Direction:
                    {
                        var c = map.Direction[i];
                        float nx = c.X + (target.X - c.X) * blend;
                        float ny = c.Y + (target.Y - c.Y) * blend;
                        float len = MathF.Sqrt(nx * nx + ny * ny);
                        if (len >= 1e-4f) map.Direction[i] = new System.Numerics.Vector2(nx / len, ny / len);
                        break;
                    }
                    case WaterFlowBrushMode.Speed:
                        map.Speed[i] = float.Lerp(map.Speed[i], speed, blend);
                        break;
                    case WaterFlowBrushMode.Scale:
                        map.Scale[i] = float.Lerp(map.Scale[i], scale, blend);
                        break;
                }
            }
    }

    /// <summary>Paints one world vertex into every cell and quadrant that shares it: the
    /// vertex's own cell's quadrant, plus the border neighbours' matching quadrants (a
    /// cell edge vertex is painted in both cells' LAND data, or the seam shows). A
    /// quadrant's opacity grid is 17×17 and its last row/column is the same world vertex
    /// as the next quadrant's first, so a vertex on a quadrant boundary is painted into
    /// both quadrants' arrays too.</summary>
    private static void PaintVertex(LandscapeRegistry registry, float wx, float wy, LandscapeToolKind kind,
        TerrainTexture? texture, float delta, HashSet<TerrainCell> touched, HashSet<TerrainCell>? structureChanged)
    {
        int gx = (int)MathF.Floor(wx / TerrainCell.CellSize), gy = (int)MathF.Floor(wy / TerrainCell.CellSize);
        int vx = (int)MathF.Round((wx - gx * TerrainCell.CellSize) / TerrainCell.VertexSpacing);
        int vy = (int)MathF.Round((wy - gy * TerrainCell.CellSize) / TerrainCell.VertexSpacing);
        int last = TerrainCell.Side - 1;

        // The quadrants holding grid coordinate v: 0..15 is the first quadrant's local v,
        // 17..31 the second's local v-16, and 16 — the shared boundary vertex — both.
        static IEnumerable<int> Quads(int v)
        {
            if (v <= 16) yield return 0;
            if (v >= 16) yield return 1;
        }

        void Paint(TerrainCell? cell, int x, int y)
        {
            if (cell is null) return;
            foreach (int qx in Quads(x))
                foreach (int qy in Quads(y))
                    PaintQuadrantVertex(cell, qy * 2 + qx, x - qx * 16, y - qy * 16, kind, texture, delta,
                        touched, structureChanged);
        }

        Paint(registry.At(gx, gy)?.Cell, vx, vy);
        if (vx == 0) Paint(registry.At(gx - 1, gy)?.Cell, last, vy);
        if (vx == last) Paint(registry.At(gx + 1, gy)?.Cell, 0, vy);
        if (vy == 0) Paint(registry.At(gx, gy - 1)?.Cell, vx, last);
        if (vy == last) Paint(registry.At(gx, gy + 1)?.Cell, vx, 0);
        if (vx == 0 && vy == 0) Paint(registry.At(gx - 1, gy - 1)?.Cell, last, last);
        if (vx == 0 && vy == last) Paint(registry.At(gx - 1, gy + 1)?.Cell, last, 0);
        if (vx == last && vy == 0) Paint(registry.At(gx + 1, gy - 1)?.Cell, 0, last);
        if (vx == last && vy == last) Paint(registry.At(gx + 1, gy + 1)?.Cell, 0, 0);
    }

    /// <summary>Applies the paint tool to one quadrant-local vertex. Paint raises the
    /// target texture's layer opacity and scales the other layers down so the vertex's
    /// total stays at most 1; a texture with no layer in the quadrant gains one (a fresh
    /// quadrant slot takes it, a full one gives up its least-painted layer). Erase lowers
    /// the target layer's opacity; with no target texture (the base), every layer is
    /// erased — the base texture shows through.</summary>
    private static void PaintQuadrantVertex(TerrainCell cell, int q, int lx, int ly, LandscapeToolKind kind,
        TerrainTexture? texture, float delta, HashSet<TerrainCell> touched, HashSet<TerrainCell>? structureChanged)
    {
        var quad = cell.Quadrants[q];
        if (quad is null) return;
        int i = ly * TerrainCell.QuadrantSide + lx;
        touched.Add(cell);

        bool Matches(TerrainLayer layer) =>
            texture is null || string.Equals(layer.Texture.DiffusePath, texture.DiffusePath, StringComparison.OrdinalIgnoreCase);

        if (kind == LandscapeToolKind.Erase)
        {
            foreach (var layer in quad.Layers)
                if (Matches(layer))
                    layer.Opacity[i] = MathF.Max(0f, layer.Opacity[i] - delta);
            return;
        }

        // Paint: find or create the target texture's layer. The base is not paintable — it
        // is what shows wherever no layer covers — so painting with no target texture is a
        // no-op (use Erase with no target to strip every layer instead).
        if (texture is null) return;
        var target = quad.Layers.FirstOrDefault(Matches);
        if (target is null)
        {
            var layers = quad.Layers.ToList();
            if (layers.Count < TerrainQuadrant.MaxLayers)
            {
                target = new TerrainLayer(texture, new float[TerrainCell.QuadrantSide * TerrainCell.QuadrantSide]);
                layers.Add(target);
            }
            else
            {
                // The quadrant is full: the least-painted layer gives way.
                int victim = 0;
                float lowest = float.MaxValue;
                for (int li = 0; li < layers.Count; li++)
                {
                    float total = layers[li].Opacity.Sum();
                    if (total < lowest) { lowest = total; victim = li; }
                }
                target = new TerrainLayer(texture, new float[TerrainCell.QuadrantSide * TerrainCell.QuadrantSide]);
                layers[victim] = target;
            }
            cell.Quadrants[q] = new TerrainQuadrant { Base = quad.Base, Layers = layers };
            structureChanged?.Add(cell);
        }

        float o = MathF.Min(1f, target.Opacity[i] + delta);
        target.Opacity[i] = o;
        // Keep the vertex's total at most 1: scale the other layers down by what the
        // target's gain crowds out.
        float others = 0f;
        foreach (var layer in cell.Quadrants[q]!.Layers)
            if (!ReferenceEquals(layer, target)) others += layer.Opacity[i];
        float room = 1f - o;
        if (others > room && others > 0f)
        {
            float scale = room / others;
            foreach (var layer in cell.Quadrants[q]!.Layers)
                if (!ReferenceEquals(layer, target)) layer.Opacity[i] *= scale;
        }
    }
}

/// <summary>A finished landscape stroke: every touched cell's state before and after.
/// Undo and redo write the snapshots back, re-upload the touched cells' quadrant meshes
/// (quadrants whose layer list changed are left to the host's landscape-changed handler,
/// which re-resolves layers, materials and weights) and raise the change event, so the
/// host's record sync sees the reversal like any other edit.</summary>
public sealed class LandscapeEdit : IViewportEdit
{
    private sealed class Entry
    {
        public required TerrainCell Cell;
        public required GlTerrainCell Gpu;
        public required LandscapeCellSnapshot Before;
        public required LandscapeCellSnapshot After;
    }

    private readonly List<Entry> _entries;

    public LandscapeEdit(List<(TerrainCell Cell, GlTerrainCell Gpu, LandscapeCellSnapshot Before, LandscapeCellSnapshot After)> entries) =>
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

    private static void Restore(ViewportSession session, Entry e, LandscapeCellSnapshot snap)
    {
        snap.RestoreInto(e.Cell);
        for (int q = 0; q < 4; q++)
        {
            // A quadrant whose layer list no longer matches what its mesh was built with
            // needs the host's refresh (new texture handles); a plain height or opacity
            // change re-uploads in place.
            if (!SameLayers(e.Cell.Quadrants[q], e.Gpu.Layers[q]))
                continue;
            GlWorldFactory.UpdateTerrainQuadrant(e.Gpu, q);
        }
        session.RaiseLandscapeChanged(e.Cell);
    }

    private static bool SameLayers(TerrainQuadrant? quad, IReadOnlyList<TerrainLayer> built)
    {
        if (quad is null) return built.Count == 0;
        if (quad.Layers.Count != built.Count) return false;
        for (int i = 0; i < quad.Layers.Count; i++)
            if (!string.Equals(quad.Layers[i].Texture.DiffusePath, built[i].Texture.DiffusePath, StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }
}

/// <summary>A finished flow stroke: every touched water surface's flowmap before and after.
/// Undo and redo write the snapshot back and schedule the debounced texture refresh, so the
/// water animates the restored flow like any other edit.</summary>
public sealed class WaterFlowEdit : IViewportEdit
{
    private sealed class Entry
    {
        public required WaterSurface Surface;
        public required GlMesh Mesh;
        public required WaterFlowmap Before;
        public required WaterFlowmap After;
    }

    private readonly List<Entry> _entries;

    public WaterFlowEdit(List<(WaterSurface Surface, GlMesh Mesh, WaterFlowmap Before, WaterFlowmap After)> entries) =>
        _entries = entries.Select(e => new Entry { Surface = e.Surface, Mesh = e.Mesh, Before = e.Before, After = e.After }).ToList();

    public string Label => _entries.Count == 1 ? "Paint water flow" : $"Paint water flow ({_entries.Count} cells)";

    public void Undo(ViewportSession session)
    {
        foreach (var e in _entries) Restore(session, e, e.Before);
    }

    public void Redo(ViewportSession session)
    {
        foreach (var e in _entries) Restore(session, e, e.After);
    }

    private static void Restore(ViewportSession session, Entry e, WaterFlowmap map)
    {
        e.Surface.Flowmap = map.Clone();
        session.ScheduleFlowmapRefresh(e.Surface, e.Mesh);
    }
}
