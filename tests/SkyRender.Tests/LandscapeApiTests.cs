using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using SkyRender.Viewport.Host;
using SkyRender.Viewport.Session;
using SkyRender.World;
using Xunit;

namespace SkyRender.Tests;

/// <summary>The host API's landscape surface: reading a cell's state, replacing a
/// quadrant's paint, the change event's marshalling and the height-grid validation — all
/// without a GL context (the paint path writes data and raises; only the height path
/// re-uploads, which the demo exercises against real meshes).</summary>
public class LandscapeApiTests
{
    private const int Width = 800;
    private const int Height = 600;

    private static ViewportSession NewSession(out TerrainCell cell)
    {
        var session = ViewportSession.Wrap(new GlRenderer()).WithSceneGraph().Build();
        cell = new TerrainCell(2, 3, new float[TerrainCell.Side * TerrainCell.Side]);
        var gpu = new GlTerrainCell(cell, new List<GlMesh>(), new IReadOnlyList<TerrainLayer>[4]);
        session.Landscape.Register(cell, gpu, nodeId: 77);
        return session;
    }

    [Fact]
    public void GetLandscape_ReturnsTheCellState()
    {
        using var session = NewSession(out var cell);
        cell.Heights[5] = 12.5f;
        var opacity = new float[TerrainCell.QuadrantSide * TerrainCell.QuadrantSide];
        opacity[7] = 0.4f;
        cell.Quadrants[1] = new TerrainQuadrant
        {
            Base = new TerrainTexture("base.dds"),
            Layers = [new TerrainLayer(new TerrainTexture("grass.dds"), opacity)],
        };

        var state = session.Host.GetLandscape(2, 3);

        state.Should().NotBeNull();
        state!.GridX.Should().Be(2);
        state.GridY.Should().Be(3);
        state.Heights[5].Should().Be(12.5f);
        state.Quadrants[1].Should().NotBeNull();
        state.Quadrants[1]!.BaseTexture.Should().Be("base.dds");
        state.Quadrants[1]!.Layers.Should().ContainSingle();
        state.Quadrants[1]!.Layers[0].DiffuseTexture.Should().Be("grass.dds");
        state.Quadrants[1]!.Layers[0].Opacity[7].Should().Be(0.4f);
        state.Quadrants[0].Should().BeNull();
    }

    [Fact]
    public void GetLandscape_UnknownCell_ReturnsNull()
    {
        using var session = NewSession(out _);
        session.Host.GetLandscape(9, 9).Should().BeNull();
    }

    [Fact]
    public void SetLandscapePaint_ReplacesLayers_AndFiresLandscapeChanged()
    {
        using var session = NewSession(out var cell);
        cell.Quadrants[1] = new TerrainQuadrant
        {
            Base = new TerrainTexture("base.dds"),
            Layers = [new TerrainLayer(new TerrainTexture("old.dds"),
                new float[TerrainCell.QuadrantSide * TerrainCell.QuadrantSide])],
        };
        var events = new List<(int X, int Y)>();
        session.Host.LandscapeChanged += e => events.Add((e.GridX, e.GridY));

        var opacity = new float[TerrainCell.QuadrantSide * TerrainCell.QuadrantSide];
        opacity[0] = 1f;
        session.Host.SetLandscapePaint(2, 3, 1, [new LandscapeLayerState("grass.dds", opacity)]);
        for (int i = 0; i < 2; i++) session.Update(0.016f, Width, Height);

        var quad = cell.Quadrants[1]!;
        quad.Base!.DiffusePath.Should().Be("base.dds");
        quad.Layers.Should().ContainSingle().Which.Texture.DiffusePath.Should().Be("grass.dds");
        quad.Layers[0].Opacity[0].Should().Be(1f);
        events.Should().Contain((2, 3));
    }

    [Fact]
    public void SetLandscapeHeights_RejectsWrongLength()
    {
        using var session = NewSession(out _);
        var act = () => session.Host.SetLandscapeHeights(2, 3, [1f, 2f]);
        act.Should().Throw<ArgumentException>();
    }
}
