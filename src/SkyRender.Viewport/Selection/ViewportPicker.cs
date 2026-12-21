using OpenTK.Mathematics;
using SkyRender.Viewport.Editing;
using SkyRender.Viewport.Scene;

namespace SkyRender.Viewport.Selection;

/// <summary>A pick ray in scene space.</summary>
public readonly record struct Ray(Vector3 Origin, Vector3 Direction)
{
    public Vector3 At(float t) => Origin + Direction * t;
}

/// <summary>One hit: the node and shape that were hit, the world-space hit point and the
/// distance along the ray (or the view depth for area picks).</summary>
public sealed record ViewportPick(SceneNode Node, SceneShape Shape, float Distance, Vector3 Point);

/// <summary>CPU picking over the scene graph: a ray through a screen position (clicks,
/// hover) or a screen rectangle (rubber-band area selection). Triangle-precise where the
/// mesh carries CPU geometry (<see cref="GlMesh.CpuPositions"/>), bounding-sphere-only
/// otherwise; wireframe-picked shapes (<see cref="SceneShape.PickEdges"/>) test the box
/// edges of their CPU bounds instead of triangles. Pure math — no GL context needed.</summary>
public static class ViewportPicker
{
    /// <summary>Click tolerance in screen pixels for a shape picked as a wireframe outline
    /// (<see cref="SceneShape.PickEdges"/>): the wireframe is drawn 2-4 px wide, so a click
    /// landing this close to an edge counts as hitting the outline.</summary>
    public const float EdgePickTolerancePx = 5f;

    /// <summary>Fallback pixel scale for <see cref="Pick"/> callers that do not pass one: a
    /// 60-degree vertical field of view at 1080 px.</summary>
    public const float DefaultPixelScale = 0.001069f;

    /// <summary>The world size of one screen pixel at one unit of view depth for a camera —
    /// <c>2 * tan(fov / 2) / viewportHeight</c>. Pass <see cref="Pick"/>'s result as its
    /// <c>pixelWorldAtUnitDepth</c> argument so edge-picked shapes get a pixel-accurate
    /// click tolerance at their own depth.</summary>
    public static float PixelScale(float fieldOfViewDegrees, int viewportHeight) =>
        2f * MathF.Tan(MathHelper.DegreesToRadians(fieldOfViewDegrees) * 0.5f) / MathF.Max(viewportHeight, 1);

    /// <summary>The pick ray through a control-relative screen position.</summary>
    public static Ray RayFromScreen(OrbitCamera camera, float x, float y, int width, int height)
    {
        var ndc = new Vector2(2f * x / width - 1f, 1f - 2f * y / height);
        var viewProj = camera.GetViewMatrix() * camera.GetProjectionMatrix(width / (float)height);
        var inv = Matrix4.Invert(viewProj);
        var near = Unproject(new Vector3(ndc.X, ndc.Y, -1f), inv);
        var far = Unproject(new Vector3(ndc.X, ndc.Y, 1f), inv);
        var direction = far - near;
        direction.Normalize();
        return new Ray(near, direction);
    }

    private static Vector3 Unproject(Vector3 ndc, Matrix4 inv)
    {
        var v = Vector4.TransformRow(new Vector4(ndc, 1f), inv);
        return new Vector3(v.X, v.Y, v.Z) / v.W;
    }

    /// <summary>The nearest hit along the ray, or null when nothing is under it. Nodes the
    /// <paramref name="filter"/> rejects (null = everything) and shapes flagged not
    /// <see cref="SceneShape.Pickable"/> are invisible to the pick. Every pickable shape
    /// competes in the same depth order — the bounds box around an effect-only model is an
    /// ordinary pick handle, tested where it is drawn (<see cref="SceneShape.PickEdges"/>:
    /// its wireframe edges, within <see cref="EdgePickTolerancePx"/> pixels at the edge's
    /// depth, via <paramref name="pixelWorldAtUnitDepth"/>), so the nearest shape along the
    /// ray wins.
    /// Editor-marker shapes (<see cref="GlMesh.IsEditorMarker"/>) are pickable only while
    /// <paramref name="includeEditorMarkers"/> is set, initially-disabled shapes
    /// (<see cref="GlMesh.IsInitiallyDisabled"/>) only while <paramref
    /// name="includeDisabledRefs"/> is set, and room-bound shapes
    /// (<see cref="GlMesh.IsRoomBound"/>) only while <paramref name="includeRoomBounds"/> is
    /// set — the viewport passes its view toggles, so hidden markers, hidden disabled
    /// references and hidden room bounds cannot be picked either.</summary>
    public static ViewportPick? Pick(SceneGraph scene, in Ray ray, Func<SceneNode, bool>? filter = null,
        bool includeEditorMarkers = true, bool includeDisabledRefs = true,
        float pixelWorldAtUnitDepth = DefaultPixelScale, bool includeRoomBounds = true)
    {
        ViewportPick? best = null;
        foreach (var node in scene.Nodes)
        {
            if (!node.Visible || filter is not null && !filter(node)) continue;
            foreach (var shape in node.Shapes)
            {
                if (shape.Mesh.IsHiddenByHost || !shape.Pickable) continue;
                if (!includeEditorMarkers && shape.Mesh.IsEditorMarker) continue;
                if (!includeDisabledRefs && shape.Mesh.IsInitiallyDisabled) continue;
                if (!includeRoomBounds && shape.Mesh.IsRoomBound) continue;
                float distance;
                Vector3 point;
                bool hit = shape.PickEdges
                    ? EdgeHit(shape, ray, pixelWorldAtUnitDepth, out distance, out point)
                    : ShapeHit(shape, ray, out distance, out point);
                if (!hit) continue;
                if (best == null || distance < best.Distance)
                    best = new ViewportPick(node, shape, distance, point);
            }
        }
        return best;
    }

    /// <summary>Ray-casts solid scene surfaces only: effect-shader shapes, water, editor
    /// markers, room bounds and wireframe-only pick handles are skipped (they are not
    /// collision surfaces for ground snapping or placing a navmesh vertex). Returns the
    /// nearest triangle hit among lighting-shader / plain shapes, or null.</summary>
    public static ViewportPick? PickSurface(SceneGraph scene, in Ray ray,
        bool includeDisabledRefs = true, float pixelWorldAtUnitDepth = DefaultPixelScale)
    {
        ViewportPick? best = null;
        foreach (var node in scene.Nodes)
        {
            if (!node.Visible) continue;
            foreach (var shape in node.Shapes)
            {
                if (shape.Mesh.IsHiddenByHost || !shape.Pickable || shape.PickEdges) continue;
                if (shape.Mesh.IsEditorMarker || shape.Mesh.IsRoomBound || shape.Mesh.IsWater || shape.Mesh.IsEffectShader)
                    continue;
                if (!includeDisabledRefs && shape.Mesh.IsInitiallyDisabled) continue;
                if (!ShapeHit(shape, ray, out float distance, out Vector3 point)) continue;
                if (best == null || distance < best.Distance)
                    best = new ViewportPick(node, shape, distance, point);
            }
        }
        return best;
    }

    /// <summary>Every node whose drawn geometry overlaps the screen rectangle, nearest
    /// first. Nodes the <paramref name="filter"/> rejects (null = everything) and shapes
    /// flagged not <see cref="SceneShape.Pickable"/> are invisible to the pick. Shapes with
    /// CPU geometry are tested triangle-precise in screen space —
    /// the projected bounding sphere is only a fast reject, since it is far larger than the
    /// drawn geometry on elongated meshes (roads) and would select things visually outside
    /// the rectangle. Shapes without CPU geometry count as hit when their projected bounding
    /// sphere overlaps the rectangle — there is nothing finer to test. Wireframe-picked
    /// shapes (<see cref="SceneShape.PickEdges"/>) overlap only where a projected box edge
    /// is in (or within <see cref="EdgePickTolerancePx"/> of) the rectangle. Every pickable
    /// shape takes part in the same distance order. The include flags are <see cref="Pick"/>'s:
    /// editor markers, initially-disabled references and room bounds each take part only
    /// while their view toggle is on.</summary>
    public static IReadOnlyList<ViewportPick> PickArea(SceneGraph scene, OrbitCamera camera,
        (float X, float Y) from, (float X, float Y) to, int width, int height, Func<SceneNode, bool>? filter = null,
        bool includeEditorMarkers = true, bool includeDisabledRefs = true, bool includeRoomBounds = true)
    {
        var x0 = MathF.Min(from.X, to.X);
        var x1 = MathF.Max(from.X, to.X);
        var y0 = MathF.Min(from.Y, to.Y);
        var y1 = MathF.Max(from.Y, to.Y);

        var byNode = new Dictionary<ulong, ViewportPick>();
        var viewProj = camera.GetViewMatrix() * camera.GetProjectionMatrix(width / (float)height);
        var tanHalfFov = MathF.Tan(MathHelper.DegreesToRadians(camera.FieldOfView) * 0.5f);

        foreach (var node in scene.Nodes)
        {
            if (!node.Visible || (filter is not null && !filter(node))) continue;
            foreach (var shape in node.Shapes)
            {
                if (shape.Mesh.IsHiddenByHost || !shape.Pickable) continue;
                if (!includeEditorMarkers && shape.Mesh.IsEditorMarker) continue;
                if (!includeDisabledRefs && shape.Mesh.IsInitiallyDisabled) continue;
                if (!includeRoomBounds && shape.Mesh.IsRoomBound) continue;
                var sphere = WorldSphere(shape.Mesh);
                if (sphere.Radius <= 0f) continue;

                var clip = Vector4.TransformRow(new Vector4(sphere.Center, 1f), viewProj);
                if (clip.W <= 0f) continue;
                var screen = new Vector2((clip.X / clip.W + 1f) * 0.5f * width,
                                         (1f - clip.Y / clip.W) * 0.5f * height);
                var screenRadius = sphere.Radius / (clip.W * tanHalfFov) * (height * 0.5f);

                // Fast reject: the sphere's projected circle contains every projected
                // vertex, so no circle overlap means no triangle overlaps either.
                if (!CircleOverlapsRect(screen, screenRadius, x0, y0, x1, y1)) continue;

                // Triangle-precise shapes: keep only shapes whose actual triangles
                // overlap the rectangle in screen space; the distance is the smallest
                // view depth among the overlapping triangles' vertices, for
                // nearest-first ordering. Wireframe-picked shapes test their box edges
                // the same way. Sphere-only shapes keep the view depth of the sphere's
                // center.
                float distance;
                if (shape.PickEdges)
                {
                    if (!EdgesOverlapRect(shape, viewProj, width, height, x0, y0, x1, y1, out distance))
                        continue;
                }
                else if (shape.Mesh.CpuPositions is { Length: >= 3 })
                {
                    if (!TrianglesOverlapRect(shape.Mesh, viewProj, width, height, x0, y0, x1, y1, out distance))
                        continue;
                }
                else
                {
                    distance = clip.W;
                }

                if (!byNode.TryGetValue(node.Id, out var existing) || distance < existing.Distance)
                    byNode[node.Id] = new ViewportPick(node, shape, distance, sphere.Center);
            }
        }

        return byNode.Values.OrderBy(p => p.Distance).ToList();
    }

    /// <summary>Ray test for a wireframe-picked shape (<see cref="SceneShape.PickEdges"/>):
    /// hit when the ray passes within <see cref="EdgePickTolerancePx"/> screen pixels of one
    /// of the box's twelve edges — the edges of the shape's CPU-bounds box, transformed by
    /// the mesh's model transform. The distance is the ray parameter at the closest approach,
    /// so the hit orders against triangle hits by depth. <paramref name="pixelWorldAtUnitDepth"/>
    /// is <see cref="PixelScale"/> for the view's camera: the world width of a pixel per unit
    /// of depth.</summary>
    private static bool EdgeHit(SceneShape shape, in Ray ray, float pixelWorldAtUnitDepth, out float distance, out Vector3 point)
    {
        distance = 0f;
        point = default;
        if (shape.Mesh.CpuPositions is not { Length: > 0 } positions) return false;
        if (!TryBoxCorners(shape, positions, out var corners)) return false;

        var direction = Vector3.Normalize(ray.Direction);
        var origin = ray.Origin;
        float tolerancePerDepth = EdgePickTolerancePx * pixelWorldAtUnitDepth;
        float best = float.MaxValue;
        foreach (var (a, b) in BoxWireframe.Edges)
        {
            float t = RaySegmentDistance(origin, direction, corners[a], corners[b], out float gap);
            if (t <= 0f || gap > tolerancePerDepth * t) continue;
            if (t < best) best = t;
        }
        if (best == float.MaxValue) return false;
        distance = best;
        point = origin + direction * best;
        return true;
    }

    /// <summary>Area-pick test for a wireframe-picked shape: hit when any projected box edge
    /// overlaps the rectangle (padded by <see cref="EdgePickTolerancePx"/> — a rubber band
    /// brushing the drawn line catches it, one over the box's empty face does not). The out
    /// distance is the smallest view depth among the overlapping edges' endpoints.</summary>
    private static bool EdgesOverlapRect(SceneShape shape, in Matrix4 viewProj, int width, int height,
        float x0, float y0, float x1, float y1, out float distance)
    {
        distance = float.MaxValue;
        if (shape.Mesh.CpuPositions is not { Length: > 0 } positions) return false;
        if (!TryBoxCorners(shape, positions, out var corners)) return false;

        Span<float> px = stackalloc float[8];
        Span<float> py = stackalloc float[8];
        Span<float> pw = stackalloc float[8];
        for (int i = 0; i < 8; i++)
        {
            var clip = Vector4.TransformRow(new Vector4(corners[i], 1f), viewProj);
            pw[i] = clip.W;
            if (clip.W <= 0f) continue;
            px[i] = (clip.X / clip.W + 1f) * 0.5f * width;
            py[i] = (1f - clip.Y / clip.W) * 0.5f * height;
        }

        float pad = EdgePickTolerancePx;
        x0 -= pad; y0 -= pad; x1 += pad; y1 += pad;
        bool any = false;
        foreach (var (a, b) in BoxWireframe.Edges)
        {
            if (pw[a] <= 0f || pw[b] <= 0f) continue;
            if (!SegmentOverlapsRect(px[a], py[a], px[b], py[b], x0, y0, x1, y1)) continue;
            any = true;
            distance = MathF.Min(distance, MathF.Min(pw[a], pw[b]));
        }
        if (!any) distance = 0f;
        return any;
    }

    /// <summary>The eight world-space corners of the shape's CPU-bounds box (local min/max
    /// through the mesh's model transform), ordered like <see cref="BoxWireframe.Corners"/>.
    /// False when the positions are degenerate (no extent on any axis).</summary>
    private static bool TryBoxCorners(SceneShape shape, System.Numerics.Vector3[] positions, out Vector3[] corners)
    {
        var min = new System.Numerics.Vector3(float.MaxValue);
        var max = new System.Numerics.Vector3(float.MinValue);
        foreach (var p in positions) { min = System.Numerics.Vector3.Min(min, p); max = System.Numerics.Vector3.Max(max, p); }
        corners = [];
        var size = max - min;
        if (size.X <= 0f && size.Y <= 0f && size.Z <= 0f) return false;
        var local = BoxWireframe.Corners(min, max);
        corners = new Vector3[8];
        var model = shape.Mesh.ModelTransform ?? Matrix4.Identity;
        for (int i = 0; i < 8; i++)
            corners[i] = Vector3.TransformPosition(new Vector3(local[i].X, local[i].Y, local[i].Z), model);
        return true;
    }

    /// <summary>Closest approach between a ray (<paramref name="origin"/> + t * unit
    /// <paramref name="direction"/>, t &gt;= 0) and the segment a-b: returns the ray
    /// parameter t at the closest point and, through <paramref name="gap"/>, the distance
    /// between the two closest points.</summary>
    private static float RaySegmentDistance(Vector3 origin, Vector3 direction, Vector3 a, Vector3 b, out float gap)
    {
        var v = b - a;
        float cc = Vector3.Dot(v, v);
        if (cc < 1e-12f) { gap = float.MaxValue; return 0f; }
        var w0 = origin - a;
        float bb = Vector3.Dot(direction, v);
        float dd = Vector3.Dot(direction, w0);
        float ee = Vector3.Dot(v, w0);
        float denom = cc - bb * bb;     // a = direction.direction = 1
        float s;
        if (MathF.Abs(denom) < 1e-12f)
        {
            s = 0f;                     // ray parallel to the segment: use its start
        }
        else
        {
            float t = (bb * ee - cc * dd) / denom;
            s = Math.Clamp((ee + t * bb) / cc, 0f, 1f);
        }
        float tRay = s * bb - dd;       // t = (s*b - d) / a
        if (tRay < 0f)
        {
            tRay = 0f;
            s = Math.Clamp(ee / cc, 0f, 1f);
        }
        gap = (origin + direction * tRay - (a + v * s)).Length;
        return tRay;
    }

    /// <summary>Whether the screen-space segment a-b overlaps the rectangle (Liang-Barsky).</summary>
    private static bool SegmentOverlapsRect(float ax, float ay, float bx, float by,
        float x0, float y0, float x1, float y1)
    {
        if ((ax >= x0 && ax <= x1 && ay >= y0 && ay <= y1) ||
            (bx >= x0 && bx <= x1 && by >= y0 && by <= y1)) return true;
        float dx = bx - ax, dy = by - ay;
        float t0 = 0f, t1 = 1f;
        bool Clip(float p, float q)
        {
            if (MathF.Abs(p) < 1e-9f) return q >= 0f;
            float r = q / p;
            if (p < 0f) { if (r > t1) return false; if (r > t0) t0 = r; }
            else { if (r < t0) return false; if (r < t1) t1 = r; }
            return true;
        }
        return Clip(-dx, ax - x0) && Clip(dx, x1 - ax) && Clip(-dy, ay - y0) && Clip(dy, y1 - ay);
    }

    /// <summary>Screen-space triangle test for area picks: projects the mesh's CPU
    /// geometry once and reports whether any triangle overlaps the rectangle. The out
    /// distance is the smallest view depth among the overlapping triangles' vertices.
    /// Triangles with a vertex behind the camera are skipped — near-plane clipping is
    /// not worth it for a one-off drag commit, and the sphere pre-test still bounds
    /// the shape.</summary>
    private static bool TrianglesOverlapRect(GlMesh mesh, in Matrix4 viewProj, int width, int height,
        float x0, float y0, float x1, float y1, out float distance)
    {
        distance = float.MaxValue;
        var positions = mesh.CpuPositions!;
        var indices = mesh.CpuIndices;
        var model = mesh.ModelTransform ?? Matrix4.Identity;

        var count = positions.Length;
        var px = new float[count];
        var py = new float[count];
        var pw = new float[count];
        for (int i = 0; i < count; i++)
        {
            var world = Vector3.TransformPosition(
                new Vector3(positions[i].X, positions[i].Y, positions[i].Z), model);
            var clip = Vector4.TransformRow(new Vector4(world, 1f), viewProj);
            pw[i] = clip.W;
            if (clip.W > 0f)
            {
                px[i] = (clip.X / clip.W + 1f) * 0.5f * width;
                py[i] = (1f - clip.Y / clip.W) * 0.5f * height;
            }
        }

        bool any = false;
        var triCount = indices is { Length: >= 3 } ? indices.Length / 3 : positions.Length / 3;
        for (int t = 0; t < triCount; t++)
        {
            int a, b, c;
            if (indices is { Length: >= 3 })
            {
                a = indices[t * 3]; b = indices[t * 3 + 1]; c = indices[t * 3 + 2];
            }
            else
            {
                a = t * 3; b = t * 3 + 1; c = t * 3 + 2;
            }
            if (pw[a] <= 0f || pw[b] <= 0f || pw[c] <= 0f) continue;
            if (!TriangleOverlapsRect(px[a], py[a], px[b], py[b], px[c], py[c], x0, y0, x1, y1)) continue;
            any = true;
            distance = MathF.Min(distance, MathF.Min(pw[a], MathF.Min(pw[b], pw[c])));
        }
        if (!any) distance = 0f;
        return any;
    }

    /// <summary>Whether a screen-space triangle overlaps an axis-aligned rectangle:
    /// the triangle clipped against the rectangle's four half planes (Sutherland-
    /// Hodgman) leaves a non-empty polygon.</summary>
    private static bool TriangleOverlapsRect(float ax, float ay, float bx, float by, float cx, float cy,
        float x0, float y0, float x1, float y1)
    {
        Span<Vector2> src = stackalloc Vector2[8];
        Span<Vector2> dst = stackalloc Vector2[8];
        src[0] = new Vector2(ax, ay);
        src[1] = new Vector2(bx, by);
        src[2] = new Vector2(cx, cy);
        var n = 3;

        for (int edge = 0; edge < 4 && n > 0; edge++)
        {
            var horizontal = edge >= 2;
            var keepGreater = edge is 0 or 2;
            var limit = edge switch { 0 => x0, 1 => x1, 2 => y0, _ => y1 };
            var m = 0;
            for (int i = 0; i < n; i++)
            {
                var cur = src[i];
                var nxt = src[(i + 1) % n];
                var curV = horizontal ? cur.Y : cur.X;
                var nxtV = horizontal ? nxt.Y : nxt.X;
                var curIn = keepGreater ? curV >= limit : curV <= limit;
                var nxtIn = keepGreater ? nxtV >= limit : nxtV <= limit;
                if (curIn) dst[m++] = cur;
                if (curIn != nxtIn)
                {
                    var t = (limit - curV) / (nxtV - curV);
                    dst[m++] = new Vector2(cur.X + (nxt.X - cur.X) * t, cur.Y + (nxt.Y - cur.Y) * t);
                }
            }
            var tmp = src;
            src = dst;
            dst = tmp;
            n = m;
        }
        return n > 0;
    }

    private static bool CircleOverlapsRect(Vector2 center, float radius, float x0, float y0, float x1, float y1)
    {
        var cx = Math.Clamp(center.X, x0, x1);
        var cy = Math.Clamp(center.Y, y0, y1);
        var dx = center.X - cx;
        var dy = center.Y - cy;
        return dx * dx + dy * dy <= radius * radius;
    }

    /// <summary>The mesh's bounding sphere in scene space.</summary>
    private static (Vector3 Center, float Radius) WorldSphere(GlMesh mesh)
    {
        var (center, radius) = mesh.LocalBoundingSphere;
        if (mesh.ModelTransform is not { } model)
            return (new Vector3(center.X, center.Y, center.Z), radius);

        var worldCenter = Vector3.TransformPosition(new Vector3(center.X, center.Y, center.Z), model);
        var scale = MathF.Max(
            MathF.Max(new Vector3(model.M11, model.M12, model.M13).Length,
                      new Vector3(model.M21, model.M22, model.M23).Length),
            new Vector3(model.M31, model.M32, model.M33).Length);
        return (worldCenter, radius * scale);
    }

    private static bool ShapeHit(SceneShape shape, in Ray ray, out float distance, out Vector3 point)
    {
        var mesh = shape.Mesh;
        var (center, radius) = WorldSphere(mesh);
        distance = 0f;
        point = default;

        // Sphere pre-test in scene space; radius 0 means no bounds are known, so take the
        // triangle test's word for it.
        if (radius > 0f && !RaySphere(ray.Origin, ray.Direction, center, radius, out _)) return false;
        if (mesh.CpuPositions is not { Length: >= 3 } positions) return radius > 0f && RaySphere(ray.Origin, ray.Direction, center, radius, out distance);

        // Ray into model space (CpuPositions are model-local); the model-space t converts
        // back to scene space through the direction's scale factor.
        var model = mesh.ModelTransform ?? Matrix4.Identity;
        var inv = Matrix4.Invert(model);
        var origin = Vector3.TransformPosition(ray.Origin, inv);
        var direction = Vector3.TransformNormal(ray.Direction, inv);
        var directionLength = direction.Length;
        if (directionLength < 1e-12f) return false;
        direction /= directionLength;

        var best = float.MaxValue;
        var indices = mesh.CpuIndices;
        if (indices is { Length: >= 3 })
        {
            for (int i = 0; i + 2 < indices.Length; i += 3)
                TriangleHit(origin, direction, positions[indices[i]], positions[indices[i + 1]], positions[indices[i + 2]], ref best);
        }
        else
        {
            for (int i = 0; i + 2 < positions.Length; i += 3)
                TriangleHit(origin, direction, positions[i], positions[i + 1], positions[i + 2], ref best);
        }

        if (best == float.MaxValue) return false;
        distance = best / directionLength;
        point = ray.At(distance);
        return true;
    }

    private static void TriangleHit(Vector3 origin, Vector3 direction,
        System.Numerics.Vector3 aSrc, System.Numerics.Vector3 bSrc, System.Numerics.Vector3 cSrc, ref float best)
    {
        var a = new Vector3(aSrc.X, aSrc.Y, aSrc.Z);
        var b = new Vector3(bSrc.X, bSrc.Y, bSrc.Z);
        var c = new Vector3(cSrc.X, cSrc.Y, cSrc.Z);

        var e1 = b - a;
        var e2 = c - a;
        var p = Vector3.Cross(direction, e2);
        var det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-10f) return;
        var inv = 1f / det;

        var t = origin - a;
        var u = Vector3.Dot(t, p) * inv;
        if (u < 0f || u > 1f) return;

        var q = Vector3.Cross(t, e1);
        var v = Vector3.Dot(direction, q) * inv;
        if (v < 0f || u + v > 1f) return;

        var hit = Vector3.Dot(e2, q) * inv;
        if (hit > 1e-4f && hit < best) best = hit;
    }

    private static bool RaySphere(Vector3 origin, Vector3 direction, Vector3 center, float radius, out float t)
    {
        var oc = origin - center;
        var b = Vector3.Dot(oc, direction);
        var c = Vector3.Dot(oc, oc) - radius * radius;
        var disc = b * b - c;
        t = 0f;
        if (disc < 0f) return false;
        var s = MathF.Sqrt(disc);
        t = -b - s;
        if (t < 0f) t = -b + s;
        return t > 0f;
    }
}
