using System.Collections.Immutable;
using OpenTK.Mathematics;
using SkyRender.Viewport.Scene;

namespace SkyRender.Viewport.Selection;

/// <summary>The selection feature's tuning. Passed to the builder's
/// <c>WithSelection</c> (configure with a <c>with</c> expression) and to
/// <see cref="ViewportSession.ApplySelection"/> later. The session reads it every frame,
/// so a swap applies live.</summary>
public sealed record SelectionOptions
{
    /// <summary>The node kinds a pick may return. Everything else (terrain, water, grass,
    /// LOD — the things that are part of a cell rather than placed in it) is invisible to
    /// picking and hover. Hosts widen or narrow this; a node can also be toggled
    /// individually through <see cref="SceneNode.Selectable"/>.</summary>
    public ImmutableHashSet<NodeKind> SelectableKinds { get; init; } = [NodeKind.Model, NodeKind.Marker];

    /// <summary>Outline color drawn around selected nodes.</summary>
    public Vector3 HighlightColor { get; init; } = new(1f, 0.6f, 0.1f);

    /// <summary>Outline color drawn around the hovered node (nodes that are selected keep
    /// the selection color).</summary>
    public Vector3 HoverColor { get; init; } = new(0.4f, 0.8f, 1f);

    /// <summary>Outline width in screen pixels.</summary>
    public float OutlineThickness { get; init; } = 4f;

    /// <summary>Color of the rubber-band rectangle drawn while a Ctrl+drag is in progress
    /// (through the debug-draw feature; without it no rectangle is drawn).</summary>
    public Vector3 AreaColor { get; init; } = new(1f, 1f, 1f);

    /// <summary>Whether moving the pointer over the scene updates
    /// <see cref="ViewportSession.Hovered"/> (and draws the hover outline).</summary>
    public bool HoverEnabled { get; init; } = true;

    /// <summary>How far (pixels) the pointer may travel between press and release for a
    /// click to still count as a pick rather than a drag.</summary>
    public float ClickThresholdPx { get; init; } = 4f;

    /// <summary>The pick filter the session uses: the node's kind is selectable and the
    /// node itself has not been marked unselectable.</summary>
    internal bool IsSelectable(SceneNode node) =>
        node.Selectable && SelectableKinds.Contains(node.Kind);
}
