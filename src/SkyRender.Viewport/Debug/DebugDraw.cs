using OpenTK.Mathematics;
namespace SkyRender.Viewport.Debug;

/// <summary>The friendly overlay API: lines, boxes, spheres, circles and text drawn on top of
/// the scene, backed by the renderer's existing overlay primitives. Shapes with
/// <c>life == 0</c> draw for one frame (call them every frame from a command or the render
/// loop); shapes with a positive life persist that many seconds and age automatically.
/// Selection highlights, gizmos, navmesh and collision visualization all render through this
/// once their phases land.</summary>
public sealed class DebugDraw : IRenderOverlay
{
    private sealed class Shape
    {
        public required List<OverlayLineSegment> Lines;
        public List<float>? Triangles;   // 6 floats per vertex (pos + normal), 3 verts per triangle
        public Vector3? SolidColor;
        public float TriangleAlpha;
        public float LineWidth = 1f;     // captured when the shape was added
        public bool Shaded;              // lit by the debug shader's fake sun (tubes, cones)
        public List<(Vector3 A, Vector3 B, float WidthPx)>? Tubes;  // world-space cylinders, radius from screen width at draw time
        public float Life;   // <= 0: one frame
    }

    private readonly List<Shape> _shapes = [];

    /// <summary>Maximum shapes kept at once; further adds are dropped (a runaway caller must
    /// not grow memory unbounded).</summary>
    public int MaxShapes { get; set; } = 4096;

    /// <summary>Line width in pixels for everything drawn.</summary>
    public float LineWidth { get; set; } = 1f;

    public void Line(Vector3 a, Vector3 b, Vector3? color = null, float life = 0f) =>
        Add([Segment(a, b, color)], life);

    /// <summary>A flat, translucent, double-sided triangle drawn on top of the scene (a
    /// gizmo's plane handle). Unlit; the fill reads from both directions.</summary>
    public void Triangle(Vector3 a, Vector3 b, Vector3 c, Vector3? color = null, float alpha = 0.35f, float life = 0f)
    {
        var n = Vector3.Normalize(Vector3.Cross(b - a, c - a));
        Add([], TrianglesInto(new List<float>(18), a, b, c, n), color, alpha, life);
    }

    /// <summary>A flat, translucent, double-sided quad (two triangles) drawn on top of the
    /// scene.</summary>
    public void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3? color = null, float alpha = 0.35f, float life = 0f)
    {
        var n = Vector3.Normalize(Vector3.Cross(b - a, c - a));
        var tris = TrianglesInto(new List<float>(36), a, b, c, n);
        TrianglesInto(tris, a, c, d, n);
        Add([], tris, color, alpha, life);
    }

    /// <summary>A world-space cylinder from <paramref name="a"/> to <paramref name="b"/>,
    /// lit by the debug shader's fake sun so it reads as a 3D tube. The radius is chosen at
    /// draw time from <paramref name="widthPx"/> and the segment's distance, so the tube
    /// keeps its screen width as the camera moves. Opaque: overlapping segments at a joint
    /// (a circle's polyline) blend invisibly.</summary>
    public void Tube(Vector3 a, Vector3 b, Vector3? color = null, float widthPx = 8f, float life = 0f)
    {
        if (_shapes.Count >= MaxShapes) return;
        _shapes.Add(new Shape
        {
            Lines = [],
            Tubes = [(a, b, widthPx)],
            SolidColor = color ?? DefaultColor,
            TriangleAlpha = 1f,
            Shaded = true,
            Life = life,
        });
    }

    /// <summary>A world-space cone from a base ring to a tip (a gizmo arrow's head), lit
    /// like <see cref="Tube"/>.</summary>
    public void Cone(Vector3 baseCenter, Vector3 tip, float radius, Vector3? color = null, float alpha = 1f, float life = 0f)
    {
        var tris = new List<float>(8 * 18);
        ConeInto(tris, baseCenter, tip, radius);
        if (_shapes.Count >= MaxShapes) return;
        _shapes.Add(new Shape
        {
            Lines = [],
            Triangles = tris,
            SolidColor = color ?? DefaultColor,
            TriangleAlpha = alpha,
            Shaded = true,
            Life = life,
        });
    }

    /// <summary>An axis-aligned wireframe box.</summary>
    public void Box(Vector3 center, Vector3 halfExtents, Vector3? color = null, float life = 0f)
    {
        var lines = new List<OverlayLineSegment>(12);
        BoxEdgesInto(lines, center, halfExtents, System.Numerics.Quaternion.Identity, color);
        Add(lines, life);
    }

    /// <summary>A wireframe box rotated by <paramref name="rotation"/> about its centre — a
    /// trigger box drawn in its own frame, so the edges read as the object's edges. Takes
    /// the host-facing quaternion (<see cref="SkyRender.ReferencePlacement.RotationQuaternion"/>
    /// produces one; OpenTK's converts as <c>new Quaternion(x, y, z, w)</c>).</summary>
    public void WireBox(Vector3 center, Vector3 halfExtents, System.Numerics.Quaternion rotation, Vector3? color = null, float life = 0f)
    {
        var lines = new List<OverlayLineSegment>(12);
        BoxEdgesInto(lines, center, halfExtents, rotation, color);
        Add(lines, life);
    }

    /// <summary>An arrow from <paramref name="from"/> to <paramref name="to"/>: a tube shaft
    /// with a cone head, both lit by the debug shader's fake sun (the gizmo's arrow shape).</summary>
    public void Arrow(Vector3 from, Vector3 to, Vector3? color = null, float widthPx = 8f, float life = 0f)
    {
        var axis = to - from;
        float length = axis.Length;
        if (length < 1e-6f) return;
        axis /= length;
        float headLength = length * 0.22f;
        float headRadius = length * 0.09f;
        Tube(from, to - axis * headLength * 0.6f, color, widthPx, life);
        Cone(to - axis * headLength, to, headRadius, color, life: life);
    }

    /// <summary>A wireframe sphere: three great circles (XY, XZ, YZ planes).</summary>
    public void Sphere(Vector3 center, float radius, Vector3? color = null, int segments = 24, float life = 0f)
    {
        var lines = new List<OverlayLineSegment>(segments * 6);
        CircleInto(lines, center, radius, Vector3.UnitZ, segments, color);   // XY plane
        CircleInto(lines, center, radius, Vector3.UnitY, segments, color);   // XZ plane
        CircleInto(lines, center, radius, Vector3.UnitX, segments, color);   // YZ plane
        Add(lines, life);
    }

    /// <summary>A wireframe circle in the plane through <paramref name="center"/> with the given normal.</summary>
    public void Circle(Vector3 center, float radius, Vector3 normal, Vector3? color = null, int segments = 32, float life = 0f)
    {
        var lines = new List<OverlayLineSegment>(segments);
        CircleInto(lines, center, radius, normal, segments, color);
        Add(lines, life);
    }

    /// <summary>A small crosshair at the position. The label rides on the segment for a future
    /// label pass — the renderer's line pass does not draw labels yet.</summary>
    public void Text(Vector3 position, string text, Vector3? color = null, float life = 0f)
    {
        const float s = 20f;
        var lines = new List<OverlayLineSegment>(3)
        {
            new() { A = position + new Vector3(-s, 0, 0), B = position + new Vector3(s, 0, 0), Color = color ?? DefaultColor, Label = text },
            new() { A = position + new Vector3(0, -s, 0), B = position + new Vector3(0, s, 0), Color = color ?? DefaultColor },
            new() { A = position + new Vector3(0, 0, -s), B = position + new Vector3(0, 0, s), Color = color ?? DefaultColor },
        };
        Add(lines, life);
    }

    /// <summary>Removes every shape, persistent ones included.</summary>
    public void Clear() => _shapes.Clear();

    /// <summary>How many shapes are queued.</summary>
    public int ShapeCount => _shapes.Count;

    /// <summary>Ages persistent shapes; the session calls this once per frame.</summary>
    public void Update(float dt)
    {
        if (dt <= 0) return;
        for (int i = _shapes.Count - 1; i >= 0; i--)
        {
            if (_shapes[i].Life <= 0) continue;
            _shapes[i].Life -= dt;
            if (_shapes[i].Life <= 0) _shapes.RemoveAt(i);
        }
    }

    public void Draw(GlRenderer renderer, in OverlayContext context)
    {
        if (_shapes.Count == 0) return;
        // Opaque surfaces first, then translucent fills, then each shape's lines with the
        // width captured when the shape was added. The width cannot be read here: the gizmo
        // raises LineWidth around its adds and restores it right after, so by render time it
        // is back to 1 — reading it drew every gizmo line as a 1 px hairline no matter the
        // setting. Tubes resolve their world radius here: it depends on the camera, which
        // the add site does not know. The surface pass depth-tests its solids against each
        // other (the pass clears the depth buffer first, so they still draw over the
        // scene), which is why the opaques must draw before the translucent fills: a fill
        // depth-tests against the solids' depth and hides behind them.
        // The view matrix's third COLUMN is the camera's backward axis (unit length): in
        // OpenTK's row-vector convention (v * M) the camera's right/up/backward axes are the
        // matrix columns, so Column2 is backward. Row2 would read (right.Z, up.Z, backward.Z),
        // which equals backward only when the camera looks straight down ±Z — at any other
        // azimuth its X component flips sign and depths go negative. The dot with it is the
        // point's depth along the view axis, negated to a positive distance.
        // Depth, not the eye-to-point distance — the distance swings as the camera orbits
        // an anchor away from the shape, the depth does not, and only the depth decides
        // on-screen size.
        var eye = Matrix4.Invert(context.View).ExtractTranslation();
        var backward = context.View.Column2.Xyz;
        int viewportHeight = Math.Max(context.ViewportHeight, 1);
        float tanHalfFov = MathF.Abs(1f / context.Projection.M22);
        float UnitsPerPixel(Vector3 p)
        {
            float depth = MathF.Max(-Vector3.Dot(p - eye, backward), 1e-3f);
            return 2f * depth * tanHalfFov / viewportHeight;
        }
        var drawn = new List<Shape>(_shapes.Count);
        var tubeScratch = new List<float>(256);
        // The triangle draws go through the debug shader, whose u_view/u_projection are
        // only set by a surface pass — without this wrap they hold whatever the last
        // debug-shader pass left (often zeros), and every tube, cone and fill draws
        // collapsed and invisible. The line pass sets its own matrices.
        if (!renderer.BeginOverlaySurfacePass(in context, out var passState, clearDepth: true)) return;
        for (int i = _shapes.Count - 1; i >= 0; i--)
        {
            var shape = _shapes[i];
            if (shape.Tubes is { } tubes)
            {
                tubeScratch.Clear();
                foreach (var (a, b, widthPx) in tubes)
                {
                    float radius = widthPx * 0.5f * UnitsPerPixel((a + b) / 2f);
                    TubeInto(tubeScratch, a, b, radius);
                }
                renderer.DrawOverlayShadedTriangles(tubeScratch, shape.SolidColor ?? DefaultColor, shape.TriangleAlpha);
            }
            else if (shape.Triangles is { } tris && shape.TriangleAlpha >= 0.999f)
            {
                if (shape.Shaded) renderer.DrawOverlayShadedTriangles(tris, shape.SolidColor ?? DefaultColor, shape.TriangleAlpha);
                else renderer.DrawOverlayFlatTriangles(tris, shape.SolidColor ?? DefaultColor, shape.TriangleAlpha);
            }
            drawn.Add(shape);
            if (shape.Life <= 0) _shapes.RemoveAt(i);   // one-frame shapes draw once
        }
        // Translucent fills after the opaques: a fill depth-tests against the solids' depth
        // (the pass leaves the depth test on), so a handle's fill hides behind its own tube
        // outline instead of painting over it.
        for (int i = drawn.Count - 1; i >= 0; i--)
        {
            var shape = drawn[i];
            if (shape.Triangles is { } tris && shape.TriangleAlpha < 0.999f)
            {
                if (shape.Shaded) renderer.DrawOverlayShadedTriangles(tris, shape.SolidColor ?? DefaultColor, shape.TriangleAlpha);
                else renderer.DrawOverlayFlatTriangles(tris, shape.SolidColor ?? DefaultColor, shape.TriangleAlpha);
            }
        }
        renderer.EndOverlaySurfacePass(in passState);
        foreach (var shape in drawn)
            renderer.DrawOverlayLines(shape.Lines, shape.LineWidth, context);
    }

    public static Vector3 DefaultColor => new(1f, 0.6f, 0.1f);

    private void Add(List<OverlayLineSegment> lines, float life)
    {
        if (_shapes.Count >= MaxShapes) return;
        _shapes.Add(new Shape { Lines = lines, Life = life, LineWidth = LineWidth });
    }

    private void Add(List<OverlayLineSegment> lines, List<float> triangles, Vector3? color, float alpha, float life)
    {
        if (_shapes.Count >= MaxShapes) return;
        _shapes.Add(new Shape { Lines = lines, Triangles = triangles, SolidColor = color, TriangleAlpha = alpha, LineWidth = LineWidth, Life = life });
    }

    private static List<float> TrianglesInto(List<float> into, Vector3 a, Vector3 b, Vector3 c, Vector3 n)
    {
        into.AddRange([a.X, a.Y, a.Z, n.X, n.Y, n.Z, b.X, b.Y, b.Z, n.X, n.Y, n.Z, c.X, c.Y, c.Z, n.X, n.Y, n.Z]);
        return into;
    }

    /// <summary>Appends an 8-sided cylinder from <paramref name="a"/> to <paramref name="b"/>
    /// (side quads plus end caps) with flat side normals, as a 6-floats-per-vertex triangle list.</summary>
    private static void TubeInto(List<float> into, Vector3 a, Vector3 b, float radius)
    {
        var axis = b - a;
        float len = axis.Length;
        if (len < 1e-6f) return;
        axis /= len;
        var helper = MathF.Abs(axis.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        var u = Vector3.Normalize(Vector3.Cross(axis, helper));
        var v = Vector3.Cross(axis, u);
        const int sides = 8;
        for (int i = 0; i < sides; i++)
        {
            float a0 = i * MathF.Tau / sides, a1 = (i + 1) * MathF.Tau / sides;
            var d0 = u * MathF.Cos(a0) + v * MathF.Sin(a0);
            var d1 = u * MathF.Cos(a1) + v * MathF.Sin(a1);
            var pa0 = a + d0 * radius; var pa1 = a + d1 * radius;
            var pb0 = b + d0 * radius; var pb1 = b + d1 * radius;
            TriInto(into, pa0, d0, pa1, d1, pb1, d1);
            TriInto(into, pa0, d0, pb1, d1, pb0, d0);
            TriInto(into, pa0, -axis, a, -axis, pa1, -axis);
            TriInto(into, pb0, axis, pb1, axis, b, axis);
        }
    }

    /// <summary>Appends an 8-sided cone from a base ring to <paramref name="tip"/>, with the
    /// proper slanted side normals, as a 6-floats-per-vertex triangle list.</summary>
    private static void ConeInto(List<float> into, Vector3 baseCenter, Vector3 tip, float radius)
    {
        var axis = tip - baseCenter;
        float height = axis.Length;
        if (height < 1e-6f) return;
        axis /= height;
        var helper = MathF.Abs(axis.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        var u = Vector3.Normalize(Vector3.Cross(axis, helper));
        var v = Vector3.Cross(axis, u);
        const int sides = 8;
        var previous = baseCenter + u * radius;
        var previousNormal = Vector3.Normalize(u * radius + axis * height);
        for (int i = 1; i <= sides; i++)
        {
            float angle = i * MathF.Tau / sides;
            var dir = u * MathF.Cos(angle) + v * MathF.Sin(angle);
            var ring = baseCenter + dir * radius;
            var normal = Vector3.Normalize(dir * radius + axis * height);
            TriInto(into, previous, previousNormal, ring, normal, tip, normal);
            TriInto(into, previous, -axis, baseCenter, -axis, ring, -axis);
            previous = ring;
            previousNormal = normal;
        }
    }

    private static void TriInto(List<float> into, Vector3 p0, Vector3 n0, Vector3 p1, Vector3 n1, Vector3 p2, Vector3 n2)
    {
        into.AddRange([p0.X, p0.Y, p0.Z, n0.X, n0.Y, n0.Z, p1.X, p1.Y, p1.Z, n1.X, n1.Y, n1.Z, p2.X, p2.Y, p2.Z, n2.X, n2.Y, n2.Z]);
    }

    private static void BoxEdgesInto(List<OverlayLineSegment> into, Vector3 center, Vector3 halfExtents,
        System.Numerics.Quaternion rotation, Vector3? color)
    {
        var (x, y, z) = (halfExtents.X, halfExtents.Y, halfExtents.Z);
        var c = new Vector3[8]
        {
            new(-x, -y, -z), new(x, -y, -z), new(x, y, -z), new(-x, y, -z),
            new(-x, -y, z), new(x, -y, z), new(x, y, z), new(-x, y, z),
        };
        int[] edges = [0, 1, 1, 2, 2, 3, 3, 0, 4, 5, 5, 6, 6, 7, 7, 4, 0, 4, 1, 5, 2, 6, 3, 7];
        for (int i = 0; i < edges.Length; i += 2)
        {
            var a = System.Numerics.Vector3.Transform(
                new System.Numerics.Vector3(c[edges[i]].X, c[edges[i]].Y, c[edges[i]].Z), rotation);
            var b = System.Numerics.Vector3.Transform(
                new System.Numerics.Vector3(c[edges[i + 1]].X, c[edges[i + 1]].Y, c[edges[i + 1]].Z), rotation);
            into.Add(Segment(center + new Vector3(a.X, a.Y, a.Z), center + new Vector3(b.X, b.Y, b.Z), color));
        }
    }

    private static OverlayLineSegment Segment(Vector3 a, Vector3 b, Vector3? color) => new()
    {
        A = a,
        B = b,
        Color = color ?? DefaultColor,
    };

    private static void CircleInto(List<OverlayLineSegment> into, Vector3 center, float radius, Vector3 normal, int segments, Vector3? color)
    {
        var n = Vector3.Normalize(normal);
        var helper = MathF.Abs(n.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        var u = Vector3.Normalize(Vector3.Cross(n, helper));
        var v = Vector3.Cross(n, u);
        var previous = center + (u * MathF.Cos(0f) + v * MathF.Sin(0f)) * radius;
        for (int i = 1; i <= segments; i++)
        {
            var angle = i * MathF.Tau / segments;
            var point = center + (u * MathF.Cos(angle) + v * MathF.Sin(angle)) * radius;
            into.Add(Segment(previous, point, color));
            previous = point;
        }
    }
}
