using OpenTK.Mathematics;
using SkyRender.Viewport.Debug;
using SkyRender.Viewport.Scene;
using SkyRender.Viewport.Selection;

namespace SkyRender.Viewport.Editing;

/// <summary>What the transform gizmo currently does.</summary>
public enum TransformMode
{
    /// <summary>Drag an axis arrow to move the selection along that axis.</summary>
    Translate,
    /// <summary>Drag horizontally to turn the selection about the world's up axis through the
    /// pivot (the heading edit placed objects usually get).</summary>
    Rotate,
    /// <summary>Drag away from or towards the pivot to scale the selection uniformly.</summary>
    Scale,
}

/// <summary>One axis of the gizmo.</summary>
public enum GizmoAxis
{
    None = 0,
    X,
    Y,
    Z,
}

/// <summary>One face of an editable box (a trigger's bounds): the axis the face faces along
/// and which side of the box (+1 / -1).</summary>
public readonly record struct BoxFaceHandle(GizmoAxis Axis, float Sign);

/// <summary>What a gizmo handle is: an axis (translate along it, or scale the bounds along it
/// for a box), a plane (translate in two axes at once), or the centre (uniform scale).</summary>
public enum GizmoPartKind
{
    None = 0,
    /// <summary>One axis: translate along it, or — in scale mode on a box — scale that
    /// dimension of the bounds.</summary>
    Axis,
    /// <summary>Two axes: translate in their plane at once (the XY / YZ / XZ squares).</summary>
    Plane,
    /// <summary>The gizmo's centre: uniform scale (all three dimensions; a box's bounds
    /// scale with it).</summary>
    Center,
}

/// <summary>A picked gizmo handle: what was grabbed and which axis (or axis pair) it acts
/// on. <see cref="Axis2"/> is only set for planes.</summary>
public readonly record struct GizmoPart(GizmoPartKind Kind, GizmoAxis Axis, GizmoAxis Axis2)
{
    public static GizmoPart None => default;
    public static GizmoPart AxisPart(GizmoAxis axis) => new(GizmoPartKind.Axis, axis, GizmoAxis.None);
    public static GizmoPart PlanePart(GizmoAxis a, GizmoAxis b) => new(GizmoPartKind.Plane, a, b);
    public static readonly GizmoPart Center = new(GizmoPartKind.Center, GizmoAxis.None, GizmoAxis.None);
}

/// <summary>The transform gizmo: three axis arrows at the selection's pivot, one behaviour per
/// mode. The session owns the interaction (press on an axis starts a drag, moving updates the
/// selected nodes' placements, release ends it); this class carries the mode, the axis
/// picking and the drag maths, and draws through <see cref="DebugDraw"/>. All maths is in the
/// scene's mesh space (Y up); placement deltas convert back to Skyrim's Z-up world through
/// <see cref="SkyRender.World.ReferencePlacement.ToWorldSpace"/>. The scale and rotate
/// gizmos take an orientation frame (the object's rotation, so a rotated trigger box's
/// handles sit on its own edges and its circles turn it about its own axes); translate stays
/// world-aligned.</summary>
public sealed class TransformGizmo
{
    /// <summary>The axis arrows' length in pixels, measured at the pivot's depth along the
    /// view axis. Sizing from the depth (not the eye-to-pivot distance) keeps the gizmo at
    /// one size on screen even when the camera orbits an anchor away from the pivot — the
    /// distance to the pivot then swings with the orbit angle while the depth barely moves,
    /// and a distance-sized gizmo visibly breathes.</summary>
    public float AxisLengthPx { get; set; } = 200f;
    /// <summary>How close (as a fraction of the axis length) the pointer ray must pass to an
    /// axis to grab it.</summary>
    public float PickRadiusFraction { get; set; } = 0.194f;
    /// <summary>Rotate: radians per pixel of horizontal drag.</summary>
    public float RotateRadiansPerPixel { get; set; } = 0.01f;
    /// <summary>How close (pixels) the pointer must be to a box face's centre handle to grab
    /// it for a bounds drag.</summary>
    public float HandlePickRadiusPx { get; set; } = 12f;
    /// <summary>How close (pixels) the pointer must be to a plane square or the centre
    /// handle to grab it.</summary>
    public float PartPickRadiusPx { get; set; } = 20f;
    /// <summary>Gizmo tube width in pixels (tubes are world-space cylinders sized from the
    /// screen width at draw time, so they read as 3D tubes at every distance).</summary>
    public float LineWidth { get; set; } = 8f;
    /// <summary>How strongly a uniform-scale drag responds: the scale factor is
    /// exp(ScaleDragSensitivity × the pointer's signed relative displacement from its grab
    /// distance) — dragging away grows, dragging towards shrinks, continuously, with no
    /// origin point to find.</summary>
    public float ScaleDragSensitivity { get; set; } = 0.5f;

    /// <summary>Snap translate drags to the grid: each dragged node's position moves in whole
    /// steps of <see cref="GridSnapStep"/> along each world axis, anchored at the position it
    /// started the drag at (a node starting at 1 with a 256 step lands on 1, 257, 513...).</summary>
    public bool GridSnapEnabled { get; set; }

    /// <summary>The grid step for <see cref="GridSnapEnabled"/>: world units along X, Y and Z
    /// (one step for all three axes). Ignored when zero or negative.</summary>
    public float GridSnapStep { get; set; } = 256f;

    public TransformMode Mode { get; set; } = TransformMode.Translate;

    /// <summary>The colors of the X, Y and Z axis arrows (red, green, blue).</summary>
    public static Vector3 AxisColor(GizmoAxis axis) => axis switch
    {
        GizmoAxis.X => new(1f, 0.25f, 0.25f),
        GizmoAxis.Y => new(0.25f, 1f, 0.35f),
        GizmoAxis.Z => new(0.3f, 0.5f, 1f),
        _ => new(1f, 1f, 1f),
    };

    /// <summary>The axis direction in mesh space.</summary>
    public static Vector3 AxisDirection(GizmoAxis axis) => axis switch
    {
        GizmoAxis.X => Vector3.UnitX,
        GizmoAxis.Y => Vector3.UnitY,
        GizmoAxis.Z => Vector3.UnitZ,
        _ => Vector3.Zero,
    };

    /// <summary>The axis direction in mesh space, turned by the gizmo's orientation frame
    /// (the object's rotation for the scale and rotate gizmos, so a rotated trigger box's
    /// handles sit on its own edges). Identity keeps the world axes.</summary>
    public static Vector3 AxisDirection(GizmoAxis axis, Matrix4 frame) =>
        Vector3.Normalize(Vector3.TransformNormal(AxisDirection(axis), frame));

    /// <summary>Which axis the pointer ray passes near, at the given pivot.</summary>
    public GizmoAxis PickAxis(OrbitCamera camera, float mouseX, float mouseY, int width, int height, Vector3 pivot,
        Matrix4? frame = null)
    {
        var f = frame ?? Matrix4.Identity;
        var ray = ViewportPicker.RayFromScreen(camera, mouseX, mouseY, width, height);
        float axisLength = AxisLength(camera, pivot, height);
        float pickRadius = axisLength * PickRadiusFraction;
        GizmoAxis best = GizmoAxis.None;
        float bestDistance = pickRadius;
        foreach (var axis in new[] { GizmoAxis.X, GizmoAxis.Y, GizmoAxis.Z })
        {
            float distance = RaySegmentDistance(ray, pivot, pivot + AxisDirection(axis, f) * axisLength, out _);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = axis;
            }
        }
        return best;
    }

    /// <summary>Which gizmo handle the pointer is over, for the given mode. Planes and the
    /// centre pick by screen distance to their projected centres; axes by ray-segment
    /// distance (a line has no screen centre). The centre wins first (it sits where the
    /// axes start), then planes (they sit between the axes), then axes. The
    /// <paramref name="frame"/> turns every axis direction (the object's rotation for the
    /// scale and rotate gizmos; identity for translate).</summary>
    public GizmoPart PickPart(OrbitCamera camera, float mouseX, float mouseY, int width, int height,
        Vector3 pivot, TransformMode mode, bool hasBounds, Matrix4? frame = null)
    {
        var f = frame ?? Matrix4.Identity;
        float length = AxisLength(camera, pivot, height);
        var viewProj = camera.GetViewMatrix() * camera.GetProjectionMatrix(width / (float)height);

        if (mode == TransformMode.Scale)
        {
            if (ScreenDistance(viewProj, width, height, pivot, mouseX, mouseY) <= PartPickRadiusPx)
                return GizmoPart.Center;
            // The axis tips exist only on a box (a trigger): a plain model is uniformly
            // scalable, so the centre cube alone.
            if (hasBounds)
                foreach (var axis in new[] { GizmoAxis.X, GizmoAxis.Y, GizmoAxis.Z })
                    if (ScreenDistance(viewProj, width, height, pivot + AxisDirection(axis, f) * length,
                            mouseX, mouseY) <= PartPickRadiusPx)
                        return GizmoPart.AxisPart(axis);
            return GizmoPart.None;
        }

        if (mode == TransformMode.Translate)
        {
            // A plane square the pointer is over wins first: its whole projected region is
            // the grab target, from either side (the projection has no facing). Only then
            // do the axes get a turn — a plane seen edge-on projects onto the axis lines,
            // and its drag degenerates there (the pointer ray lies in the plane), so an
            // edge-on square must not steal the axis grab.
            GizmoAxis bestA = GizmoAxis.None, bestB = GizmoAxis.None;
            float bestPlane = PartPickRadiusPx;
            bool bestSolid = false;
            foreach (var (a, b) in new[] { (GizmoAxis.X, GizmoAxis.Y), (GizmoAxis.Y, GizmoAxis.Z), (GizmoAxis.X, GizmoAxis.Z) })
            {
                var center = pivot + (AxisDirection(a, f) + AxisDirection(b, f)) * (length * PlaneOffsetFraction);
                var distance = ProjectedQuadDistance(viewProj, width, height, center,
                    AxisDirection(a, f) * length * PlaneSizeFraction,
                    AxisDirection(b, f) * length * PlaneSizeFraction,
                    mouseX, mouseY, out bool solid);
                if (distance < bestPlane)
                {
                    bestPlane = distance;
                    bestA = a;
                    bestB = b;
                    bestSolid = solid;
                }
            }
            // A solid (non-degenerate) square the pointer is over wins outright — its whole
            // projected region is the grab target, from either side. A degenerate one (seen
            // edge-on) competes by distance only, after the axes: its drag is degenerate
            // there anyway (the pointer ray lies in the plane).
            if (bestA != GizmoAxis.None && bestSolid && bestPlane <= 0f) return GizmoPart.PlanePart(bestA, bestB);
            var axisPick = PickAxis(camera, mouseX, mouseY, width, height, pivot, f);
            if (axisPick != GizmoAxis.None) return GizmoPart.AxisPart(axisPick);
            if (bestA != GizmoAxis.None) return GizmoPart.PlanePart(bestA, bestB);
            return GizmoPart.None;
        }

        // Rotate: pick the circle whose sampled ring passes nearest the pointer (screen
        // space), so each axis's circle is grabbable where it is actually visible.
        float rotateRadius = length * 0.85f;
        GizmoAxis bestCircle = GizmoAxis.None;
        float bestDistance = PartPickRadiusPx;
        foreach (var axis in new[] { GizmoAxis.X, GizmoAxis.Y, GizmoAxis.Z })
        {
            var normal = AxisDirection(axis, f);
            var helper = MathF.Abs(normal.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            var u = Vector3.Normalize(Vector3.Cross(normal, helper));
            var v = Vector3.Cross(normal, u);
            for (int i = 0; i < 24; i++)
            {
                var angle = i * MathF.Tau / 24;
                var point = pivot + (u * MathF.Cos(angle) + v * MathF.Sin(angle)) * rotateRadius;
                float distance = ScreenDistance(viewProj, width, height, point, mouseX, mouseY);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    bestCircle = axis;
                }
            }
        }
        return bestCircle == GizmoAxis.None ? GizmoPart.None : GizmoPart.AxisPart(bestCircle);
    }

    /// <summary>The plane squares sit this fraction of the axis length out along the diagonal
    /// of their two axes.</summary>
    public float PlaneOffsetFraction { get; set; } = 0.45f;
    /// <summary>The plane squares' half size, as a fraction of the axis length.</summary>
    public float PlaneSizeFraction { get; set; } = 0.16f;

    /// <summary>A world point's screen position (pixels, top-left origin), or null behind
    /// the camera.</summary>
    public static Vector2? ProjectToScreen(OrbitCamera camera, Vector3 point, int width, int height)
    {
        var viewProj = camera.GetViewMatrix() * camera.GetProjectionMatrix(width / (float)height);
        var clip = Vector4.TransformRow(new Vector4(point, 1f), viewProj);
        if (clip.W <= 0f) return null;
        var ndc = new Vector2(clip.X / clip.W, clip.Y / clip.W);
        return new Vector2((ndc.X + 1f) * 0.5f * width, (1f - ndc.Y) * 0.5f * height);
    }

    /// <summary>Screen-space distance from the pointer to a world point's projection, or
    /// infinity when the point is behind the camera.</summary>
    private static float ScreenDistance(Matrix4 viewProj, int width, int height, Vector3 point, float mx, float my)
    {
        var clip = Vector4.TransformRow(new Vector4(point, 1f), viewProj);
        if (clip.W <= 0f) return float.PositiveInfinity;
        var ndc = new Vector2(clip.X / clip.W, clip.Y / clip.W);
        var screen = new Vector2((ndc.X + 1f) * 0.5f * width, (1f - ndc.Y) * 0.5f * height);
        return Vector2.Distance(screen, new Vector2(mx, my));
    }

    /// <summary>Screen-space distance from the pointer to a world-space square's projection:
    /// 0 inside the projected quad, otherwise the distance to its nearest projected edge.
    /// Built from the four projected corners, so it works from either side (a projection has
    /// no facing). <paramref name="solid"/> reports whether the projection has real area —
    /// a square seen edge-on collapses to a segment (solid false), where "inside" means
    /// nothing and the distance is the segment's.</summary>
    private static float ProjectedQuadDistance(Matrix4 viewProj, int width, int height, Vector3 center,
        Vector3 halfU, Vector3 halfV, float mx, float my, out bool solid)
    {
        solid = false;
        Vector2 Project(Vector3 p)
        {
            var clip = Vector4.TransformRow(new Vector4(p, 1f), viewProj);
            if (clip.W <= 0f) return new Vector2(float.NaN, 0f);
            var ndc = new Vector2(clip.X / clip.W, clip.Y / clip.W);
            return new Vector2((ndc.X + 1f) * 0.5f * width, (1f - ndc.Y) * 0.5f * height);
        }
        var c = Project(center);
        if (float.IsNaN(c.X)) return float.PositiveInfinity;
        var corners = new[]
        {
            Project(center - halfU - halfV), Project(center + halfU - halfV),
            Project(center + halfU + halfV), Project(center - halfU + halfV),
        };
        if (corners.Any(k => float.IsNaN(k.X))) return float.PositiveInfinity;
        var pointer = new Vector2(mx, my);

        // A degenerate projection (the square seen edge-on collapses to a segment) has no
        // inside: only the edge distances mean anything there.
        float area = MathF.Abs(
            (corners[2].X - corners[0].X) * (corners[2].Y - corners[0].Y)
            - (corners[3].X - corners[1].X) * (corners[3].Y - corners[1].Y)) * 0.5f;
        if (area < 1f) return EdgeDistance(corners, pointer);
        solid = true;

        // Inside when the pointer is on the same side of all four edges (the quad may be
        // wound either way on screen, so accept either consistent sign).
        float sign = 0f;
        bool inside = true;
        for (int i = 0; i < 4 && inside; i++)
        {
            var a = corners[i];
            var b = corners[(i + 1) % 4];
            float cross = (b.X - a.X) * (pointer.Y - a.Y) - (b.Y - a.Y) * (pointer.X - a.X);
            if (MathF.Abs(cross) < 1e-6f) return 0f;   // on the edge
            float s = MathF.Sign(cross);
            if (sign == 0f) sign = s;
            else if (s != sign) inside = false;
        }
        if (inside) return 0f;

        return EdgeDistance(corners, pointer);
    }

    /// <summary>The distance from <paramref name="p"/> to the nearest of the quad's four edges.</summary>
    private static float EdgeDistance(Vector2[] corners, Vector2 p)
    {
        float best = float.PositiveInfinity;
        for (int i = 0; i < 4; i++)
            best = MathF.Min(best, SegmentDistance(p, corners[i], corners[(i + 1) % 4]));
        return best;
    }

    /// <summary>The distance from <paramref name="p"/> to the segment <paramref name="a"/>–<paramref name="b"/>.</summary>
    private static float SegmentDistance(Vector2 p, Vector2 a, Vector2 b)
    {
        var ab = b - a;
        float lengthSq = ab.LengthSquared;
        if (lengthSq < 1e-9f) return Vector2.Distance(p, a);
        float t = Math.Clamp(Vector2.Dot(p - a, ab) / lengthSq, 0f, 1f);
        return Vector2.Distance(p, a + ab * t);
    }

    /// <summary>Draws the gizmo at the pivot for the current mode (one frame; call every
    /// frame while the selection lives). The hovered or dragged part draws brighter. The
    /// mode changes what is drawn: arrows with filled cone heads and filled plane squares to
    /// move (the squares read from both sides — the fill is drawn double-sided), three
    /// circles to turn about any axis, filled cubes at the centre and the axis tips to
    /// scale. The <paramref name="frame"/> turns every axis direction (the object's rotation
    /// for the scale and rotate gizmos, so the handles sit on the object's own edges;
    /// identity for translate, which stays world-aligned).</summary>
    public void Draw(DebugDraw draw, OrbitCamera camera, Vector3 pivot, GizmoPart highlighted,
        TransformMode mode, bool hasBounds, int viewportHeight, Matrix4? frame = null)
    {
        var f = frame ?? Matrix4.Identity;
        float length = AxisLength(camera, pivot, viewportHeight);
        switch (mode)
        {
            case TransformMode.Translate:
                foreach (var axis in new[] { GizmoAxis.X, GizmoAxis.Y, GizmoAxis.Z })
                    DrawArrow(draw, pivot, AxisDirection(axis, f), axis, length, highlighted == GizmoPart.AxisPart(axis));
                foreach (var (a, b) in new[] { (GizmoAxis.X, GizmoAxis.Y), (GizmoAxis.Y, GizmoAxis.Z), (GizmoAxis.X, GizmoAxis.Z) })
                    DrawPlaneSquare(draw, pivot, a, b, AxisDirection(a, f), AxisDirection(b, f), length,
                        highlighted == GizmoPart.PlanePart(a, b));
                break;
            case TransformMode.Rotate:
                foreach (var axis in new[] { GizmoAxis.X, GizmoAxis.Y, GizmoAxis.Z })
                {
                    var color = AxisColor(axis) * (highlighted == GizmoPart.AxisPart(axis) ? 1.35f : 0.9f);
                    DrawTubeCircle(draw, pivot, length * 0.85f, AxisDirection(axis, f), color, LineWidth);
                }
                break;
            case TransformMode.Scale:
                // The centre cube scales uniformly; the axis tips appear only on a box (a
                // trigger), where each scales one dimension of the bounds — a plain model is
                // uniformly scalable, so the cube alone.
                DrawCube(draw, pivot, length * 0.12f, new Vector3(1f, 0.9f, 0.4f),
                    highlighted == GizmoPart.Center, fill: true);
                if (hasBounds)
                    foreach (var axis in new[] { GizmoAxis.X, GizmoAxis.Y, GizmoAxis.Z })
                    {
                        var dir = AxisDirection(axis, f);
                        var bright = AxisColor(axis) * (highlighted == GizmoPart.AxisPart(axis) ? 1.35f : 0.85f);
                        var end = pivot + dir * length;
                        draw.Tube(pivot, end, bright, LineWidth);
                        DrawCube(draw, end, length * 0.08f, AxisColor(axis),
                            highlighted == GizmoPart.AxisPart(axis), fill: true);
                    }
                break;
        }
    }

    private void DrawArrow(DebugDraw draw, Vector3 pivot, Vector3 dir, GizmoAxis axis, float length, bool bright)
    {
        var color = AxisColor(axis) * (bright ? 1.35f : 0.85f);
        var end = pivot + dir * length;
        // A 3D tube shaft with a 3D cone head, both lit by the debug shader's fake sun.
        float headLength = length * 0.22f;
        float headRadius = length * 0.09f;
        draw.Tube(pivot, end - dir * headLength * 0.6f, color, LineWidth);
        draw.Cone(end - dir * headLength, end, headRadius, color);
    }

    private static void DrawTubeCircle(DebugDraw draw, Vector3 center, float radius, Vector3 normal,
        Vector3 color, float widthPx)
    {
        var n = Vector3.Normalize(normal);
        var helper = MathF.Abs(n.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        var u = Vector3.Normalize(Vector3.Cross(n, helper));
        var v = Vector3.Cross(n, u);
        const int segments = 48;
        var previous = center + (u * MathF.Cos(0f) + v * MathF.Sin(0f)) * radius;
        for (int i = 1; i <= segments; i++)
        {
            var angle = i * MathF.Tau / segments;
            var point = center + (u * MathF.Cos(angle) + v * MathF.Sin(angle)) * radius;
            draw.Tube(previous, point, color, widthPx);
            previous = point;
        }
    }

    private void DrawPlaneSquare(DebugDraw draw, Vector3 pivot, GizmoAxis a, GizmoAxis b, Vector3 ua, Vector3 ub,
        float length, bool bright)
    {
        var center = pivot + (ua + ub) * (length * PlaneOffsetFraction);
        var half = length * PlaneSizeFraction;
        var color = (AxisColor(a) + AxisColor(b)) * 0.5f;
        // Filled face (double-sided: the flat-triangle path disables culling) plus a tube
        // outline, so the handle reads as a face from both directions.
        draw.Quad(center - ua * half - ub * half, center + ua * half - ub * half,
            center + ua * half + ub * half, center - ua * half + ub * half,
            color, alpha: bright ? 0.55f : 0.3f);
        var outline = color * (bright ? 1.35f : 0.9f);
        draw.Tube(center - ua * half - ub * half, center + ua * half - ub * half, outline, LineWidth);
        draw.Tube(center + ua * half - ub * half, center + ua * half + ub * half, outline, LineWidth);
        draw.Tube(center + ua * half + ub * half, center - ua * half + ub * half, outline, LineWidth);
        draw.Tube(center - ua * half + ub * half, center - ua * half - ub * half, outline, LineWidth);
    }

    /// <summary>A small cube at <paramref name="center"/>: filled (double-sided translucent)
    /// plus tube edges, so the scale handles read as solid handles from every side.</summary>
    private void DrawCube(DebugDraw draw, Vector3 center, float half, Vector3 color, bool bright, bool fill)
    {
        var c = new Vector3[8]
        {
            new(-1, -1, -1), new(1, -1, -1), new(1, 1, -1), new(-1, 1, -1),
            new(-1, -1, 1), new(1, -1, 1), new(1, 1, 1), new(-1, 1, 1),
        };
        for (int i = 0; i < 8; i++) c[i] = center + c[i] * half;
        var tint = color * (bright ? 1.35f : 0.9f);
        if (fill)
        {
            int[] faces = [0, 1, 2, 0, 2, 3, 4, 6, 5, 4, 7, 6, 0, 4, 5, 0, 5, 1, 2, 6, 7, 2, 7, 3, 0, 3, 7, 0, 7, 4, 1, 5, 6, 1, 6, 2];
            for (int i = 0; i < faces.Length; i += 3)
                draw.Triangle(c[faces[i]], c[faces[i + 1]], c[faces[i + 2]], tint, alpha: bright ? 0.75f : 0.5f);
        }
        int[] edges = [0, 1, 1, 2, 2, 3, 3, 0, 4, 5, 5, 6, 6, 7, 7, 4, 0, 4, 1, 5, 2, 6, 3, 7];
        for (int i = 0; i < edges.Length; i += 2)
            draw.Tube(c[edges[i]], c[edges[i + 1]], tint, LineWidth);
    }

    /// <summary>The rotation part of a node transform as a gizmo orientation frame (the
    /// basis rows normalized, so a uniform scale does not skew it), or identity for a
    /// degenerate transform. The session passes the selected node's frame to
    /// <see cref="Draw"/> and <see cref="PickPart"/> for the scale and rotate modes.</summary>
    public static Matrix4 RotationFrame(Matrix4 transform)
    {
        var x = transform.Row0.Xyz;
        var y = transform.Row1.Xyz;
        var z = transform.Row2.Xyz;
        if (x.Length < 1e-6f || y.Length < 1e-6f || z.Length < 1e-6f) return Matrix4.Identity;
        return new Matrix4(
            new Vector4(Vector3.Normalize(x), 0f),
            new Vector4(Vector3.Normalize(y), 0f),
            new Vector4(Vector3.Normalize(z), 0f),
            Vector4.UnitW);
    }

    /// <summary>The gizmo's axis length in world units, so it draws <see cref="AxisLengthPx"/>
    /// pixels long: the pivot's depth along the view axis converts pixels to world units at
    /// the pivot. Depth, not the eye-to-pivot distance — the distance swings as the camera
    /// orbits an anchor away from the pivot, the depth does not, and only the depth decides
    /// on-screen size.</summary>
    internal float AxisLength(OrbitCamera camera, Vector3 pivot, int viewportHeight)
    {
        var eye = camera.GetEyePosition();
        var forward = camera.Target - eye;
        float depth = MathF.Max(Vector3.Dot(pivot - eye, forward) / MathF.Max(forward.Length, 1e-6f), 1e-3f);
        float unitsPerPixel = 2f * depth * MathF.Tan(MathHelper.DegreesToRadians(camera.FieldOfView) * 0.5f)
                              / MathF.Max(viewportHeight, 1);
        return AxisLengthPx * unitsPerPixel;
    }

    /// <summary>The smallest distance between the ray and the segment, and the parameter along
    /// the segment (0..1) of the closest point.</summary>
    internal static float RaySegmentDistance(in Ray ray, Vector3 a, Vector3 b, out float segmentT)
    {
        var ab = b - a;
        var ao = a - ray.Origin;
        var dir = ray.Direction;
        float abab = Vector3.Dot(ab, ab);
        float abdir = Vector3.Dot(ab, dir);
        float dirdir = Vector3.Dot(dir, dir);
        float abao = Vector3.Dot(ab, ao);
        float dirao = Vector3.Dot(dir, ao);
        float denom = abab * dirdir - abdir * abdir;
        float t, s;
        if (MathF.Abs(denom) < 1e-9f)
        {
            // Parallel: the distance to the line is constant along it; project by the ray.
            t = 0f;
            s = -dirao / MathF.Max(dirdir, 1e-9f);
        }
        else
        {
            t = (abdir * dirao - dirdir * abao) / denom;
            s = (abab * dirao - abdir * abao) / denom;
        }
        t = Math.Clamp(t, 0f, 1f);
        s = MathF.Max(s, 0f);
        segmentT = t;
        return (a + ab * t - (ray.Origin + dir * s)).Length;
    }

    /// <summary>The point on the infinite axis line (through <paramref name="pivot"/> along
    /// <paramref name="axis"/>) closest to the pointer ray.</summary>
    public static Vector3 ClosestPointOnAxis(in Ray ray, Vector3 pivot, GizmoAxis axis) =>
        ClosestPointOnAxis(ray, pivot, AxisDirection(axis));

    /// <summary>The point on the infinite line through <paramref name="pivot"/> along
    /// <paramref name="axisDir"/> closest to the pointer ray (the object-aligned gizmo's
    /// drag measure: pass the framed axis direction).</summary>
    public static Vector3 ClosestPointOnAxis(in Ray ray, Vector3 pivot, Vector3 axisDir)
    {
        var dir = axisDir;
        var ao = pivot - ray.Origin;
        float dirdir = Vector3.Dot(dir, dir);
        float dirao = Vector3.Dot(dir, ao);
        float raydir2 = Vector3.Dot(ray.Direction, ray.Direction);
        float rayAo = Vector3.Dot(ray.Direction, ao);
        float rayDir = Vector3.Dot(ray.Direction, dir);
        float denom = dirdir * raydir2 - rayDir * rayDir;
        float t;
        if (MathF.Abs(denom) < 1e-9f) t = 0f;
        else t = (rayDir * rayAo - raydir2 * dirao) / denom;
        return pivot + dir * t;
    }

    // ---- box face handles (bounds editing) ----

    /// <summary>The six face-centre handles of an oriented box: centre, half extents and
    /// rotation all in mesh space (the node's transform supplies the rotation). Each entry
    /// carries the handle's identity, its centre and its outward normal.</summary>
    public static List<(BoxFaceHandle Handle, Vector3 Center, Vector3 Normal)> BoxFaceHandles(
        Vector3 center, Vector3 halfExtents, Matrix4 rotation)
    {
        var handles = new List<(BoxFaceHandle, Vector3, Vector3)>(6);
        foreach (var axis in new[] { GizmoAxis.X, GizmoAxis.Y, GizmoAxis.Z })
        {
            var local = AxisDirection(axis);
            var world = Vector3.Normalize(Vector3.TransformNormal(local, rotation));
            float extent = axis switch
            {
                GizmoAxis.X => halfExtents.X,
                GizmoAxis.Y => halfExtents.Y,
                _ => halfExtents.Z,
            };
            foreach (var sign in new[] { 1f, -1f })
                handles.Add((new BoxFaceHandle(axis, sign), center + world * (sign * extent), world * sign));
        }
        return handles;
    }

    /// <summary>The handle whose centre is nearest the pointer on screen, within
    /// <see cref="HandlePickRadiusPx"/>, or null.</summary>
    public BoxFaceHandle? PickBoxHandle(OrbitCamera camera, float mouseX, float mouseY, int width, int height,
        IReadOnlyList<(BoxFaceHandle Handle, Vector3 Center, Vector3 Normal)> handles)
    {
        var viewProj = camera.GetViewMatrix() * camera.GetProjectionMatrix(width / (float)height);
        BoxFaceHandle? best = null;
        float bestDistance = HandlePickRadiusPx;
        foreach (var (handle, center, _) in handles)
        {
            var clip = Vector4.TransformRow(new Vector4(center, 1f), viewProj);
            if (clip.W <= 0f) continue;
            var ndc = new Vector2(clip.X / clip.W, clip.Y / clip.W);
            var screen = new Vector2((ndc.X + 1f) * 0.5f * width, (1f - ndc.Y) * 0.5f * height);
            float distance = Vector2.Distance(screen, new Vector2(mouseX, mouseY));
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = handle;
            }
        }
        return best;
    }

    /// <summary>Where the ray crosses the plane through <paramref name="point"/> with the
    /// given normal, or null when it never does (parallel or behind).</summary>
    public static Vector3? RayPlaneHit(in Ray ray, Vector3 point, Vector3 normal)
    {
        float denom = Vector3.Dot(ray.Direction, normal);
        if (MathF.Abs(denom) < 1e-8f) return null;
        float t = Vector3.Dot(point - ray.Origin, normal) / denom;
        if (t <= 0f) return null;
        return ray.Origin + ray.Direction * t;
    }

    /// <summary>The angle of <paramref name="hit"/> around <paramref name="pivot"/> in the
    /// plane through the pivot with the given normal (radians, 0 along the plane's first
    /// axis). The rotate drag's measure of where the pointer is on the circle.</summary>
    public static float PlaneAngle(Vector3 pivot, Vector3 normal, Vector3 hit)
    {
        var n = Vector3.Normalize(normal);
        var helper = MathF.Abs(n.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        var u = Vector3.Normalize(Vector3.Cross(n, helper));
        var v = Vector3.Cross(n, u);
        var offset = hit - pivot;
        return MathF.Atan2(Vector3.Dot(offset, v), Vector3.Dot(offset, u));
    }

    /// <summary>Wraps an angle difference into (-π, π], so a drag across the circle's seam
    /// turns the short way.</summary>
    public static float WrapAngle(float delta)
    {
        while (delta > MathF.PI) delta -= MathF.Tau;
        while (delta <= -MathF.PI) delta += MathF.Tau;
        return delta;
    }

    /// <summary>Draws the six face-centre handles of an editable box as small squares lying in
    /// their faces. The hovered or dragged handle draws brighter.</summary>
    public void DrawBoxHandles(DebugDraw draw,
        IReadOnlyList<(BoxFaceHandle Handle, Vector3 Center, Vector3 Normal)> handles, BoxFaceHandle? highlighted,
        float size)
    {
        foreach (var (handle, center, normal) in handles)
        {
            // The square's plane is the face: build two in-face axes from the normal.
            var helper = MathF.Abs(normal.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            var u = Vector3.Normalize(Vector3.Cross(normal, helper));
            var v = Vector3.Cross(normal, u);
            var color = AxisColor(handle.Axis) * (handle == highlighted ? 1.35f : 0.9f);
            var a = center + u * size + v * size;
            var b = center - u * size + v * size;
            var c = center - u * size - v * size;
            var d = center + u * size - v * size;
            draw.Line(a, b, color);
            draw.Line(b, c, color);
            draw.Line(c, d, color);
            draw.Line(d, a, color);
        }
    }
}
