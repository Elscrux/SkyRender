using FluentAssertions;
using OpenTK.Mathematics;
using Xunit;

namespace SkyRender.Tests;

/// <summary>
/// GL-free math behind Phase 1 culling: frustum plane extraction from a camera's
/// view-projection (OpenTK row-vector convention, so the planes come from the matrix's
/// columns) and conservative sphere-vs-frustum tests, plus GlMesh's local bounding
/// sphere. No GL context needed, so these run on every OS.
/// </summary>
public sealed class FrustumTests
{
    private static OrbitCamera Camera() => new()
    {
        Target = Vector3.Zero, Azimuth = 0f, Elevation = 0f, Distance = 10f,
        NearPlane = 1f, FarPlane = 1000f,
    };

    private static Vector4[] FrustumOf(OrbitCamera camera)
    {
        var view = camera.GetViewMatrix();
        var proj = camera.GetProjectionMatrix(1f);
        return Frustum.Extract(view * proj);
    }

    [Fact]
    public void The_target_in_front_of_the_camera_is_inside()
    {
        var camera = Camera();
        Frustum.Contains(FrustumOf(camera), Vector3.Zero, 0f).Should().BeTrue();
        // Halfway between the target and the eye, still inside.
        Frustum.Contains(FrustumOf(camera), camera.GetEyePosition() * 0.5f, 0f).Should().BeTrue();
    }

    [Fact]
    public void Points_behind_the_camera_and_far_off_axis_are_outside()
    {
        var camera = Camera();
        var eye = camera.GetEyePosition();
        var back = Vector3.Normalize(eye); // target is the origin, so the eye direction is the view's back
        var planes = FrustumOf(camera);

        Frustum.Contains(planes, eye + back * 5f, 0f).Should().BeFalse("behind the near plane");
        Frustum.Contains(planes, new Vector3(500f, 0f, 0f), 0f)
            .Should().BeFalse("far beyond the horizontal field of view");
        Frustum.Contains(planes, new Vector3(0f, 500f, 0f), 0f)
            .Should().BeFalse("far beyond the vertical field of view");
        Frustum.Contains(planes, eye + back * 2000f, 0f).Should().BeFalse("behind the camera, far back");
        Frustum.Contains(planes, new Vector3(0f, 0f, -1100f), 0f).Should().BeFalse("beyond the far plane");
    }

    [Fact]
    public void Rotating_the_camera_moves_the_frustum_with_it()
    {
        // At azimuth 0 the camera sits at (0, 0, 10) looking down -Z, so a point 50
        // units along -X is far outside the horizontal field of view. After a
        // 90-degree orbit the camera sits at (10, 0, 0) looking down -X and that
        // same point is 60 units straight ahead. Catches plane-sign and handedness
        // errors.
        var camera = Camera();
        var ahead = new Vector3(-50f, 0f, 0f);
        Frustum.Contains(FrustumOf(camera), ahead, 0f).Should().BeFalse();

        camera.Azimuth = 90f;
        Frustum.Contains(FrustumOf(camera), ahead, 0f).Should().BeTrue();
    }

    [Fact]
    public void Sphere_tests_are_conservative_at_the_boundaries()
    {
        var camera = Camera();
        var planes = FrustumOf(camera);
        var eye = camera.GetEyePosition();
        var back = Vector3.Normalize(eye);

        // A large sphere centered behind the camera still reaches into the frustum.
        Frustum.Contains(planes, eye + back * 3f, 5f).Should().BeTrue();
        // A small sphere just past the far plane is out; one overlapping it is in.
        Frustum.Contains(planes, new Vector3(0f, 0f, -1100f), 10f).Should().BeFalse();
        Frustum.Contains(planes, new Vector3(0f, 0f, -995f), 10f).Should().BeTrue();
        // A sphere touching a side plane from outside stays in (borderline geometry
        // draws rather than pops). At the default 25-degree FOV the frustum is only
        // ~2.2 units half-width at the target plane, so a center 3 units right is
        // outside while its radius-2 sphere still reaches in.
        Frustum.Contains(planes, new Vector3(3f, 0f, 0f), 2f).Should().BeTrue();
    }

    [Fact]
    public void The_local_bounding_sphere_covers_every_vertex()
    {
        var mesh = new GlMesh();
        // A 10x10 quad in Z=0: centroid at (5,5,0), farthest corner 5*sqrt(2) away.
        mesh.CpuPositions = [
            new(0f, 0f, 0f), new(10f, 0f, 0f), new(10f, 10f, 0f), new(0f, 10f, 0f),
        ];
        var (center, radius) = mesh.LocalBoundingSphere;
        center.Should().Be(new System.Numerics.Vector3(5f, 5f, 0f));
        radius.Should().BeApproximately(5f * MathF.Sqrt(2f), 1e-4f);

        foreach (var p in mesh.CpuPositions)
        {
            var d = p - center;
            d.Length().Should().BeLessThanOrEqualTo(radius + 1e-4f, "the sphere covers every vertex");
        }

        // Invalidation drops the sphere along with the centroid cache.
        mesh.CpuPositions = [
            new(0f, 0f, 0f), new(2f, 0f, 0f), new(2f, 2f, 0f), new(0f, 2f, 0f),
        ];
        mesh.InvalidateLocalCenter();
        var (center2, radius2) = mesh.LocalBoundingSphere;
        center2.Should().Be(new System.Numerics.Vector3(1f, 1f, 0f));
        radius2.Should().BeApproximately(MathF.Sqrt(2f), 1e-4f);
    }

    [Fact]
    public void A_mesh_without_cpu_positions_reports_an_empty_sphere()
    {
        var mesh = new GlMesh();
        var (_, radius) = mesh.LocalBoundingSphere;
        radius.Should().Be(0f, "callers treat a zero-radius sphere with no positions as 'no bounds known'");
    }
}
