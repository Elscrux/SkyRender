using System.IO;
using System.Numerics;
using FluentAssertions;
using NiflySharp;
using NiflySharp.Blocks;
using Xunit;

namespace SkyRender.Tests;

/// <summary><see cref="NifCollision"/>: the bhk shapes a NIF carries, read back as drawable
/// geometry in the model's Y-up root space — built from a synthetic NIF so the test does not
/// touch the game install.</summary>
public class NifCollisionTests
{
    /// <summary>A NIF with one child node carrying a collision object whose body's shape is
    /// the given bhk shape, saved to memory and loaded back (the round trip the game files
    /// take).</summary>
    private static LoadedNif NifWith(bhkShape shape)
    {
        var nif = new NifFile(NiVersion.GetSSE(), withRootNode: true);
        var root = nif.GetRootNode();
        var child = new NiNode();
        nif.AddBlock(child);
        root.Children.AddBlockRef(nif.GetBlockIndex(child, out int childIndex) ? childIndex : 0);
        nif.AddBlock(shape);
        var body = new bhkRigidBody();
        nif.AddBlock(body);
        body.Shape = new NiBlockRef<bhkShape>(nif.GetBlockIndex(shape, out int shapeIndex) ? shapeIndex : 0);
        var collision = new bhkCollisionObject();
        nif.AddBlock(collision);
        collision.Body = new NiBlockRef<bhkWorldObject>(nif.GetBlockIndex(body, out int bodyIndex) ? bodyIndex : 0);
        child.CollisionObject = new NiBlockRef<NiCollisionObject>(nif.GetBlockIndex(collision, out int collisionIndex) ? collisionIndex : 0);

        using var stream = new MemoryStream();
        nif.Save(stream, new NifFileSaveOptions());
        var bytes = stream.ToArray();
        return NifAccess.Load(bytes)!;
    }

    private static (Vector3 Min, Vector3 Max) Bounds(CollisionShape shape)
    {
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var p in shape.Positions)
        {
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        return (min, max);
    }

    [Fact]
    public void BoxShape_ComesOutAsABoxInTheNodesPlace()
    {
        var loaded = NifWith(new bhkBoxShape { Dimensions = new Vector3(10f, 20f, 30f) });
        var shapes = NifCollision.Extract(loaded);

        shapes.Should().HaveCount(1);
        var (min, max) = Bounds(shapes[0]);
        shapes[0].Name.Should().StartWith("bhkBoxShape:");
        // Half extents (10, 20, 30) in NIF Z-up → Y-up render space: (10, 30, 20).
        min.X.Should().BeApproximately(-10f, 1e-3f);
        max.X.Should().BeApproximately(10f, 1e-3f);
        min.Y.Should().BeApproximately(-30f, 1e-3f);
        max.Y.Should().BeApproximately(30f, 1e-3f);
        min.Z.Should().BeApproximately(-20f, 1e-3f);
        max.Z.Should().BeApproximately(20f, 1e-3f);
    }

    [Fact]
    public void SphereShape_ComesOutAsASphereOfItsRadius()
    {
        var loaded = NifWith(new bhkSphereShape { Radius = 5f });
        var shapes = NifCollision.Extract(loaded);

        shapes.Should().HaveCount(1);
        shapes[0].Name.Should().StartWith("bhkSphereShape:");
        var (min, max) = Bounds(shapes[0]);
        (max - min).X.Should().BeApproximately(10f, 0.2f, "the sphere spans its diameter on every axis");
        (max - min).Y.Should().BeApproximately(10f, 0.2f);
        (max - min).Z.Should().BeApproximately(10f, 0.2f);
    }

    [Fact]
    public void ListShape_YieldsEveryChild()
    {
        var list = new bhkListShape();
        var loaded = NifWith(list);
        // Rebuild with two children: the round-trip helper wires one shape; extend the list
        // before saving by building the NIF directly here.
        var nif = new NifFile(NiVersion.GetSSE(), withRootNode: true);
        var root = nif.GetRootNode();
        var child = new NiNode();
        nif.AddBlock(child);
        root.Children.AddBlockRef(nif.GetBlockIndex(child, out int childIndex) ? childIndex : 0);
        var box = new bhkBoxShape { Dimensions = new Vector3(1f, 1f, 1f) };
        nif.AddBlock(box);
        var sphere = new bhkSphereShape { Radius = 2f };
        nif.AddBlock(sphere);
        list.SubShapes.Resize(2);
        list.SubShapes.SetBlockRef(0, nif.GetBlockIndex(box, out int boxIndex) ? boxIndex : 0);
        list.SubShapes.SetBlockRef(1, nif.GetBlockIndex(sphere, out int sphereIndex) ? sphereIndex : 0);
        nif.AddBlock(list);
        var body = new bhkRigidBody();
        nif.AddBlock(body);
        body.Shape = new NiBlockRef<bhkShape>(nif.GetBlockIndex(list, out int listIndex) ? listIndex : 0);
        var collision = new bhkCollisionObject();
        nif.AddBlock(collision);
        collision.Body = new NiBlockRef<bhkWorldObject>(nif.GetBlockIndex(body, out int bodyIndex) ? bodyIndex : 0);
        child.CollisionObject = new NiBlockRef<NiCollisionObject>(nif.GetBlockIndex(collision, out int collisionIndex) ? collisionIndex : 0);
        using var stream = new MemoryStream();
        nif.Save(stream, new NifFileSaveOptions());
        var reloaded = NifAccess.Load(stream.ToArray())!;

        var shapes = NifCollision.Extract(reloaded);
        shapes.Should().HaveCount(2, "the list's children each come out as their own shape");
        shapes.Should().Contain(s => s.Name.StartsWith("bhkBoxShape:"));
        shapes.Should().Contain(s => s.Name.StartsWith("bhkSphereShape:"));
    }

    [Fact]
    public void NifWithoutCollision_YieldsNothing()
    {
        var nif = new NifFile(NiVersion.GetSSE(), withRootNode: true);
        using var stream = new MemoryStream();
        nif.Save(stream, new NifFileSaveOptions());
        var loaded = NifAccess.Load(stream.ToArray())!;
        NifCollision.Extract(loaded).Should().BeEmpty();
    }
}
