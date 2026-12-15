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
        var before = new Dictionary<TerrainCell, float[]>();

        // A brush centred on the border vertex reaches both cells' arrays.
        var touched = LandscapeBrush.Apply(registry, LandscapeToolKind.Raise,
            new System.Numerics.Vector3(TerrainCell.CellSize, 0f, 0f), radius: 200f, strength: 1f,
            flattenHeight: 0f, dt: 0.1f, before);

        touched.Should().Contain(west).And.Contain(east);
        before.Should().ContainKey(west);
        before[west][TerrainCell.Side - 1].Should().Be(50f);
        before.Should().ContainKey(east);
        before[east][0].Should().Be(50f);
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
    public void Apply_None_AndPaint_TouchNothing()
    {
        var cell = Cell(0, 0);
        var registry = Registry(cell);

        LandscapeBrush.Apply(registry, LandscapeToolKind.None,
            new System.Numerics.Vector3(2048f, 2048f, 0f), 512f, 1f, 0f, 0.1f)
            .Should().BeEmpty();
        LandscapeBrush.Apply(registry, LandscapeToolKind.Paint,
            new System.Numerics.Vector3(2048f, 2048f, 0f), 512f, 1f, 0f, 0.1f)
            .Should().BeEmpty();
    }
}
