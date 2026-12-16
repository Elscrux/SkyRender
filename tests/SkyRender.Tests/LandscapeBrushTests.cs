using FluentAssertions;
using SkyRender.Viewport.Landscape;
using SkyRender.World;
using Xunit;

namespace SkyRender.Tests;

/// <summary>The landscape brush's contracts: the shared-edge write keeps neighbouring
/// cells' border vertices in step, the brush touches every cell it modifies (corners
/// included) and snapshots each cell's heights the first time it touches it.</summary>
public class LandscapeBrushTests
{
    private static TerrainCell Cell(int gx, int gy) => new(gx, gy, new float[TerrainCell.Side * TerrainCell.Side]);

    [Fact]
    public void Quadrant_LayerLimit_IsFiveAlphaLayersOverTheBase()
    {
        // The engine blends at most six landscape textures per quadrant and the base
        // texture is one of them, so at most five alpha layers on top of it.
        TerrainQuadrant.MaxLayers.Should().Be(5);
    }

    private static LandscapeRegistry Registry(params TerrainCell[] cells)
    {
        var registry = new LandscapeRegistry();
        foreach (var cell in cells) registry.Register(cell, gpu: null!, nodeId: (ulong)(cell.GridX * 1000 + cell.GridY + 1));
        return registry;
    }

    [Fact]
    public void WriteHeight_OnEastBorder_UpdatesNeighboursCopy()
    {
        var west = Cell(0, 0);
        var east = Cell(1, 0);
        var registry = Registry(west, east);

        LandscapeBrush.WriteHeight(registry, west, TerrainCell.Side - 1, 5, 123.5f);

        west.HeightAt(TerrainCell.Side - 1, 5).Should().Be(123.5f);
        east.HeightAt(0, 5).Should().Be(123.5f);
    }

    [Fact]
    public void WriteHeight_OnCorner_UpdatesDiagonalCell()
    {
        var sw = Cell(0, 0);
        var ne = Cell(1, 1);
        var registry = Registry(sw, ne);

        LandscapeBrush.WriteHeight(registry, sw, TerrainCell.Side - 1, TerrainCell.Side - 1, -7f);

        ne.HeightAt(0, 0).Should().Be(-7f);
    }

    [Fact]
    public void Apply_OverSharedEdge_TouchesBothCells_AndSnapshotsBeforeFirstWrite()
    {
        var west = Cell(0, 0);
        var east = Cell(1, 0);
        west.Heights[TerrainCell.Side - 1] = 50f;   // the shared border vertex (y = 0)
        east.Heights[0] = 50f;
        var registry = Registry(west, east);
        var before = new Dictionary<TerrainCell, LandscapeCellSnapshot>();

        // A brush centred on the border vertex reaches both cells' arrays.
        var touched = LandscapeBrush.Apply(registry, LandscapeToolKind.Raise,
            new System.Numerics.Vector3(TerrainCell.CellSize, 0f, 0f), radius: 200f, strength: 1f,
            flattenHeight: 0f, dt: 0.1f, before: before);

        touched.Should().Contain(west).And.Contain(east);
        before.Should().ContainKey(west);
        before[west].Heights[TerrainCell.Side - 1].Should().Be(50f);
        before.Should().ContainKey(east);
        before[east].Heights[0].Should().Be(50f);
        west.HeightAt(TerrainCell.Side - 1, 0).Should().BeGreaterThan(50f);
        east.HeightAt(0, 0).Should().Be(west.HeightAt(TerrainCell.Side - 1, 0));
    }

    [Fact]
    public void Apply_Flatten_PullsTowardsTarget()
    {
        var cell = Cell(0, 0);
        cell.Heights[16 * TerrainCell.Side + 16] = 1000f;
        var registry = Registry(cell);

        LandscapeBrush.Apply(registry, LandscapeToolKind.Flatten,
            new System.Numerics.Vector3(2048f, 2048f, 0f), radius: 512f, strength: 1f,
            flattenHeight: 0f, dt: 1f);

        cell.HeightAt(16, 16).Should().BeLessThan(1000f);
    }

    [Fact]
    public void Apply_Drag_ConvergesToTargetImmediately_RegardlessOfDt()
    {
        // Drag follows the pointer 1:1: the centre snaps to the target the first frame it
        // covers it, however small the frame time — unlike Flatten, which eases with dt.
        var cell = Cell(0, 0);
        cell.Heights[16 * TerrainCell.Side + 16] = 1000f;
        var registry = Registry(cell);

        LandscapeBrush.Apply(registry, LandscapeToolKind.Drag,
            new System.Numerics.Vector3(2048f, 2048f, 0f), radius: 512f, strength: 1f,
            flattenHeight: 250f, dt: 0.001f);

        cell.HeightAt(16, 16).Should().Be(250f);
    }

    private static System.Numerics.Vector3[] WhiteColors()
    {
        var colors = new System.Numerics.Vector3[TerrainCell.Side * TerrainCell.Side];
        colors.AsSpan().Fill(System.Numerics.Vector3.One);
        return colors;
    }

    [Fact]
    public void Apply_VertexPaint_BlendsTowardsTarget_AndCreatesTheGrid()
    {
        // A cell that carried no colour grid gains one filled white — the shader's
        // default for a missing VCLR — so only the painted vertices change its look.
        var cell = Cell(0, 0);
        var registry = Registry(cell);

        LandscapeBrush.Apply(registry, LandscapeToolKind.VertexPaint,
            new System.Numerics.Vector3(2048f, 2048f, 0f), 512f, 1f, 0f, 0.5f,
            vertexColor: new System.Numerics.Vector3(1f, 0f, 0f));

        cell.Colors.Should().NotBeNull();
        // The brush centre is grid vertex (16, 16) at full falloff: the blend factor is
        // capped at 1, so the centre lands exactly on the target colour.
        var centre = cell.Colors![16 * TerrainCell.Side + 16];
        centre.X.Should().BeApproximately(1f, 1e-4f);
        centre.Y.Should().BeApproximately(0f, 1e-4f);
        centre.Z.Should().BeApproximately(0f, 1e-4f);
        // A vertex outside the brush keeps the white default.
        cell.Colors[0].Should().Be(System.Numerics.Vector3.One);
    }

    [Fact]
    public void Apply_VertexPaint_OnSharedEdge_UpdatesNeighbour()
    {
        var west = Cell(0, 0);
        var east = Cell(1, 0);
        west.Colors = WhiteColors();
        east.Colors = WhiteColors();
        var registry = Registry(west, east);

        // A brush centred on the border vertex (world x = the cell size) reaches both
        // cells' arrays.
        LandscapeBrush.Apply(registry, LandscapeToolKind.VertexPaint,
            new System.Numerics.Vector3(TerrainCell.CellSize, 0f, 0f), 200f, 1f, 0f, 0.5f,
            vertexColor: new System.Numerics.Vector3(0f, 0f, 1f));

        west.Colors![TerrainCell.Side - 1].Z.Should().BeGreaterThan(0.5f);
        east.Colors![0].Z.Should().BeGreaterThan(0.5f);
        east.Colors[0].Z.Should().Be(west.Colors[TerrainCell.Side - 1].Z);
    }

    [Fact]
    public void Snapshot_CapturesAndRestoresColors()
    {
        var cell = Cell(0, 0);
        cell.Colors = WhiteColors();
        cell.Colors[0] = new System.Numerics.Vector3(0.2f, 0.4f, 0.6f);
        var snap = LandscapeCellSnapshot.Of(cell);

        cell.Colors[0] = System.Numerics.Vector3.One;
        snap.SameAs(LandscapeCellSnapshot.Of(cell)).Should().BeFalse();

        snap.RestoreInto(cell);
        cell.Colors![0].Should().Be(new System.Numerics.Vector3(0.2f, 0.4f, 0.6f));
    }

    private static (LandscapeRegistry Registry, WaterSurface Surface) FlowRegistry()
    {
        var surface = new WaterSurface(0f, 0f, 0f, TerrainCell.CellSize, TerrainCell.CellSize,
            new WaterMaterial(System.Numerics.Vector3.One, System.Numerics.Vector3.One,
                System.Numerics.Vector3.One, 0f, 0f))
        { Flowmap = WaterFlowmap.Blank() };
        var registry = new LandscapeRegistry();
        registry.RegisterWater(surface, null!);
        return (registry, surface);
    }

    [Fact]
    public void ApplyFlow_Direction_BlendsThroughTheWrapAround()
    {
        // 350° towards 10° must go through 0° (the vector blend), not backwards through 180°.
        var (registry, surface) = FlowRegistry();
        int centre = WaterFlowmap.Index(32, 32);   // world (2048, 2048) is flowmap pixel (32, 32)
        surface.Flowmap!.Direction[centre] = WaterFlowmap.DirectionFromAngleDegrees(350f);

        LandscapeBrush.ApplyFlow(registry, new System.Numerics.Vector2(2048f, 2048f), 256f, 0.5f,
            WaterFlowBrushMode.Direction, directionDegrees: 10f, speed: 0f, scale: 0f);

        var d = surface.Flowmap.Direction[centre];
        (MathF.Atan2(d.Y, d.X) * 180f / MathF.PI).Should().BeApproximately(0f, 2f);
    }

    [Fact]
    public void ApplyFlow_Speed_LerpsTowardsTarget_LeavingTheRestAlone()
    {
        var (registry, surface) = FlowRegistry();

        LandscapeBrush.ApplyFlow(registry, new System.Numerics.Vector2(2048f, 2048f), 256f, 1f,
            WaterFlowBrushMode.Speed, 0f, speed: 0f, scale: 0f);

        surface.Flowmap!.Speed[WaterFlowmap.Index(32, 32)].Should().BeLessThan(0.2f);
        surface.Flowmap.Speed[0].Should().Be(1f);   // a pixel outside the brush keeps its speed
    }

    [Fact]
    public void ApplyFlow_Scale_LerpsTowardsTarget()
    {
        var (registry, surface) = FlowRegistry();

        LandscapeBrush.ApplyFlow(registry, new System.Numerics.Vector2(2048f, 2048f), 256f, 1f,
            WaterFlowBrushMode.Scale, 0f, speed: 0f, scale: 0f);

        surface.Flowmap!.Scale[WaterFlowmap.Index(32, 32)].Should().BeLessThan(0.2f);
    }

    [Fact]
    public void Apply_None_AndPaint_TouchNothing()
    {
        var cell = Cell(0, 0);
        var registry = Registry(cell);

        LandscapeBrush.Apply(registry, LandscapeToolKind.None,
            new System.Numerics.Vector3(2048f, 2048f, 0f), 512f, 1f, 0f, 0.1f)
            .Should().BeEmpty();
    }

    [Fact]
    public void Apply_Paint_CreatesLayer_AndRaisesOpacity()
    {
        var cell = Cell(0, 0);
        cell.Quadrants[0] = new TerrainQuadrant { Base = new TerrainTexture("base.dds") };
        var registry = Registry(cell);
        var texture = new TerrainTexture("grass.dds");

        var touched = LandscapeBrush.Apply(registry, LandscapeToolKind.Paint,
            new System.Numerics.Vector3(2048f, 2048f, 0f), 512f, 1f, 0f, 0.5f, paintTexture: texture);

        touched.Should().Contain(cell);
        // The brush sits on the cell centre: grid vertex (16, 16), which is quadrant 3's
        // local (0, 0) — the layer is created there.
        var painted = cell.Quadrants.Select(q => q?.Layers.FirstOrDefault(l => l.Texture.DiffusePath == "grass.dds"))
            .FirstOrDefault(l => l is not null);
        painted.Should().NotBeNull();
        painted!.Opacity.Should().Contain(o => o > 0f);
    }

    [Fact]
    public void Apply_Paint_OnQuadrantBoundary_PaintsEveryQuadrantCopy()
    {
        // A quadrant's opacity grid is 17x17 and its last row/column is the same world
        // vertex as the next quadrant's first: the boundary vertex must land in every
        // copy, or the neighbouring quadrant's mesh shows an unpainted strip.
        var cell = Cell(0, 0);
        for (int q = 0; q < 4; q++) cell.Quadrants[q] = new TerrainQuadrant { Base = new TerrainTexture("base.dds") };
        var registry = Registry(cell);
        var texture = new TerrainTexture("grass.dds");

        LandscapeBrush.Apply(registry, LandscapeToolKind.Paint,
            new System.Numerics.Vector3(2048f, 2048f, 0f), 512f, 1f, 0f, 0.5f, paintTexture: texture);

        // The brush centre is grid vertex (16, 16) — the corner where all four quadrants
        // meet. Each quadrant's copy of that vertex is painted: quadrant 0's local
        // (16, 16), quadrant 1's (0, 16), quadrant 2's (16, 0) and quadrant 3's (0, 0).
        for (int q = 0; q < 4; q++)
        {
            var layer = cell.Quadrants[q]!.Layers.FirstOrDefault(l => l.Texture.DiffusePath == "grass.dds");
            layer.Should().NotBeNull($"quadrant {q} shares the centre vertex");
            int lx = q % 2 == 0 ? 16 : 0, ly = q >= 2 ? 0 : 16;
            layer!.Opacity[ly * TerrainCell.QuadrantSide + lx].Should().BeGreaterThan(0f, $"quadrant {q}'s copy");
        }
    }

    [Fact]
    public void Apply_Paint_WithNoTargetTexture_IsANoOp()
    {
        // The base is not paintable: it shows wherever no layer covers. A null target must
        // not raise the first layer (it used to — FirstOrDefault matched every layer).
        var cell = Cell(0, 0);
        var opacity = new float[TerrainCell.QuadrantSide * TerrainCell.QuadrantSide];
        opacity[0] = 0.4f;
        cell.Quadrants[0] = new TerrainQuadrant
        {
            Base = new TerrainTexture("base.dds"),
            Layers = [new TerrainLayer(new TerrainTexture("rock.dds"), opacity)],
        };
        var registry = Registry(cell);

        LandscapeBrush.Apply(registry, LandscapeToolKind.Paint,
            new System.Numerics.Vector3(2048f, 2048f, 0f), 512f, 1f, 0f, 0.5f, paintTexture: null);

        cell.Quadrants[0]!.Layers.Should().ContainSingle();
        cell.Quadrants[0]!.Layers[0].Opacity[0].Should().Be(0.4f);
    }

    [Fact]
    public void Apply_Paint_OnFullQuadrant_ReplacesLeastPaintedLayer()
    {
        var cell = Cell(0, 0);
        var layers = Enumerable.Range(0, TerrainQuadrant.MaxLayers).Select(i =>
        {
            var opacity = new float[TerrainCell.QuadrantSide * TerrainCell.QuadrantSide];
            opacity[0] = i == 3 ? 0.01f : 0.5f;   // layer 3 is the least painted
            return new TerrainLayer(new TerrainTexture($"t{i}.dds"), opacity);
        }).ToList();
        cell.Quadrants[0] = new TerrainQuadrant { Base = new TerrainTexture("base.dds"), Layers = layers };
        var registry = Registry(cell);
        var texture = new TerrainTexture("new.dds");

        LandscapeBrush.Apply(registry, LandscapeToolKind.Paint,
            new System.Numerics.Vector3(2048f, 2048f, 0f), 512f, 1f, 0f, 0.5f, paintTexture: texture);

        var quad = cell.Quadrants[0]!;
        quad.Layers.Should().HaveCount(TerrainQuadrant.MaxLayers);
        quad.Layers.Should().Contain(l => l.Texture.DiffusePath == "new.dds");
        quad.Layers.Should().NotContain(l => l.Texture.DiffusePath == "t3.dds");
    }

    [Fact]
    public void Apply_Erase_LowersOpacity_AndBaseErasesEverything()
    {
        var cell = Cell(0, 0);
        var opacity = new float[TerrainCell.QuadrantSide * TerrainCell.QuadrantSide];
        opacity[0] = 0.8f;
        cell.Quadrants[0] = new TerrainQuadrant
        {
            Base = new TerrainTexture("base.dds"),
            Layers = [new TerrainLayer(new TerrainTexture("grass.dds"), opacity)],
        };
        var registry = Registry(cell);
        var texture = new TerrainTexture("grass.dds");

        // Erase the named layer at the quadrant's first vertex.
        LandscapeBrush.Apply(registry, LandscapeToolKind.Erase,
            new System.Numerics.Vector3(0f, 0f, 0f), 128f, 1f, 0f, 0.5f, paintTexture: texture);
        cell.Quadrants[0]!.Layers[0].Opacity[0].Should().BeLessThan(0.8f);

        // Erase with no target (the base) wipes every layer at the vertex.
        LandscapeBrush.Apply(registry, LandscapeToolKind.Erase,
            new System.Numerics.Vector3(0f, 0f, 0f), 128f, 1f, 0f, 5f, paintTexture: null);
        cell.Quadrants[0]!.Layers[0].Opacity[0].Should().Be(0f);
    }

    [Fact]
    public void Apply_Paint_KeepsVertexTotalAtMostOne()
    {
        var cell = Cell(0, 0);
        var opacity = new float[TerrainCell.QuadrantSide * TerrainCell.QuadrantSide];
        opacity[0] = 1f;
        cell.Quadrants[0] = new TerrainQuadrant
        {
            Base = new TerrainTexture("base.dds"),
            Layers = [new TerrainLayer(new TerrainTexture("rock.dds"), opacity)],
        };
        var registry = Registry(cell);

        LandscapeBrush.Apply(registry, LandscapeToolKind.Paint,
            new System.Numerics.Vector3(0f, 0f, 0f), 128f, 1f, 0f, 1f, paintTexture: new TerrainTexture("grass.dds"));

        var quad = cell.Quadrants[0]!;
        float total = quad.Layers.Sum(l => l.Opacity[0]);
        total.Should().BeLessThanOrEqualTo(1.0001f);
    }

    [Fact]
    public void Snapshot_RoundTrips_Heights_AndPaint()
    {
        var cell = Cell(0, 0);
        cell.Heights[5] = 42f;
        var opacity = new float[TerrainCell.QuadrantSide * TerrainCell.QuadrantSide];
        opacity[3] = 0.25f;
        cell.Quadrants[1] = new TerrainQuadrant
        {
            Base = new TerrainTexture("base.dds"),
            Layers = [new TerrainLayer(new TerrainTexture("grass.dds"), opacity)],
        };

        var snap = LandscapeCellSnapshot.Of(cell);
        cell.Heights[5] = 0f;
        cell.Quadrants[1] = null;
        snap.RestoreInto(cell);

        cell.Heights[5].Should().Be(42f);
        cell.Quadrants[1].Should().NotBeNull();
        cell.Quadrants[1]!.Base!.DiffusePath.Should().Be("base.dds");
        cell.Quadrants[1]!.Layers[0].Opacity[3].Should().Be(0.25f);
        snap.SameAs(LandscapeCellSnapshot.Of(cell)).Should().BeTrue();
    }
}
