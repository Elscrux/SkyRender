using OpenTK.Mathematics;

namespace SkyRender;

/// <summary>
/// A view frustum as six outward-facing planes, extracted from a combined view-projection
/// matrix (Gribb-Hartmann). Pure math with no GL calls, so it is unit-testable without a
/// context.
/// </summary>
/// <remarks>
/// OpenTK uses row-vector convention and uploads matrices row-major, which GL reads
/// column-major - so the GL-side combined matrix is the transpose of the OpenTK
/// <c>view * proj</c> the renderer already builds (see ComputeLightViewProj's note).
/// Gribb-Hartmann reads the rows of the GL matrix, which are the <em>columns</em> of the
/// OpenTK matrix. A point is inside plane (a, b, c, d) when a*x + b*y + c*z + d &gt;= 0.
/// </remarks>
public static class Frustum
{
    /// <summary>Six planes as (a, b, c, d), outward-facing. Order: left, right, bottom,
    /// top, near, far.</summary>
    public static Vector4[] Extract(Matrix4 viewProj)
    {
        // Columns of the OpenTK matrix (= rows of the GL column-major matrix).
        var col1 = new Vector4(viewProj.M11, viewProj.M21, viewProj.M31, viewProj.M41);
        var col2 = new Vector4(viewProj.M12, viewProj.M22, viewProj.M32, viewProj.M42);
        var col3 = new Vector4(viewProj.M13, viewProj.M23, viewProj.M33, viewProj.M43);
        var col4 = new Vector4(viewProj.M14, viewProj.M24, viewProj.M34, viewProj.M44);

        return new[]
        {
            Normalize(col4 + col1), // left
            Normalize(col4 - col1), // right
            Normalize(col4 + col2), // bottom
            Normalize(col4 - col2), // top
            Normalize(col4 + col3), // near
            Normalize(col4 - col3), // far
        };
    }

    private static Vector4 Normalize(Vector4 plane)
    {
        float len = MathF.Sqrt(plane.X * plane.X + plane.Y * plane.Y + plane.Z * plane.Z);
        return len > 1e-12f ? plane / len : plane;
    }

    /// <summary>True when the sphere may intersect the frustum. Conservative: a sphere
    /// touching a plane counts as inside, so borderline geometry draws rather than pops
    /// at the screen edge.</summary>
    public static bool Contains(Vector4[] planes, Vector3 center, float radius)
    {
        for (int i = 0; i < planes.Length; i++)
        {
            var p = planes[i];
            if (p.X * center.X + p.Y * center.Y + p.Z * center.Z + p.W < -radius)
                return false;
        }
        return true;
    }
}
