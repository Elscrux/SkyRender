using System.Numerics;
using FluentAssertions;
using SkyRender.Viewport.Editing;
using Xunit;

namespace SkyRender.Tests;

/// <summary>The wireframe box handle's geometry: the twelve edges and the corner brackets
/// the bounds overlay draws thicker.</summary>
public class BoxWireframeTests
{
    [Fact]
    public void Corners_IndexBitsSelectTheMaxSidePerAxis()
    {
        var corners = BoxWireframe.Corners(new Vector3(-1f, -2f, -3f), new Vector3(1f, 2f, 3f));

        corners.Should().HaveCount(8);
        corners[0].Should().Be(new Vector3(-1f, -2f, -3f));
        corners[1].Should().Be(new Vector3(1f, -2f, -3f));
        corners[2].Should().Be(new Vector3(-1f, 2f, -3f));
        corners[4].Should().Be(new Vector3(-1f, -2f, 3f));
        corners[7].Should().Be(new Vector3(1f, 2f, 3f));
    }

    [Fact]
    public void Edges_AreTheTwelveBoxEdges_EachCornerHasThree()
    {
        BoxWireframe.Edges.Should().HaveCount(12);
        BoxWireframe.Edges.Should().OnlyHaveUniqueItems();
        for (int corner = 0; corner < 8; corner++)
        {
            int incident = BoxWireframe.Edges.Count(e => e.A == corner || e.B == corner);
            incident.Should().Be(3, "each corner of a box meets three edges");
        }
    }

    [Fact]
    public void Edges_ConnectCornersDifferingOnExactlyOneAxis()
    {
        foreach (var (a, b) in BoxWireframe.Edges)
        {
            int diff = a ^ b;
            new[] { 1, 2, 4 }.Should().Contain(diff, "an edge changes exactly one corner index bit");
        }
    }

    [Fact]
    public void CornerBrackets_TwoPerEdge_EachAFractionOfItsLengthFromTheCorner()
    {
        var corners = BoxWireframe.Corners(new Vector3(-10f, -20f, -30f), new Vector3(10f, 20f, 30f));
        var brackets = new List<(Vector3 A, Vector3 B)>();

        BoxWireframe.CornerBrackets(corners, 0.25f, brackets);

        brackets.Should().HaveCount(24);
        foreach (var (a, b) in brackets)
        {
            // Every bracket starts at a corner and runs a quarter of the way along one edge.
            corners.Should().Contain(a);
            var d = b - a;
            int axes = (d.X != 0f ? 1 : 0) + (d.Y != 0f ? 1 : 0) + (d.Z != 0f ? 1 : 0);
            axes.Should().Be(1, "a bracket lies along one box axis");
            float fullLength = d.X != 0f ? 20f : d.Y != 0f ? 40f : 60f;
            Vector3.Distance(a, b).Should().BeApproximately(fullLength * 0.25f, 1e-4f);
        }
        foreach (var corner in corners)
            brackets.Count(b => b.A == corner).Should().Be(3, "each corner has one bracket per edge");
    }

    [Fact]
    public void CornerBrackets_FractionIsClampedToHalfAnEdge()
    {
        var corners = BoxWireframe.Corners(new Vector3(0f), new Vector3(4f, 4f, 4f));
        var brackets = new List<(Vector3 A, Vector3 B)>();

        BoxWireframe.CornerBrackets(corners, 2f, brackets);

        foreach (var (a, b) in brackets)
            Vector3.Distance(a, b).Should().BeApproximately(2f, 1e-4f);
    }
}
