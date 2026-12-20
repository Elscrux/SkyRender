using OpenTK.Mathematics;
using SkyRender.Viewport.Scene;
using SkyRender.Viewport.Selection;
using SkyRender.Viewport.Session;

namespace SkyRender.CellDemo;

/// <summary>Draws the effect bounds boxes — the pick handles of references whose models draw
/// nothing but effect-shader shapes — as wireframe outlines (see
/// <see cref="BoundsWireframeOverlay"/>). Visibility follows the picker's own gates: the box
/// shows while the editor-marker toggle is on, and a disabled reference's box only while
/// disabled references are shown.</summary>
internal sealed class EffectBoundsOverlay : BoundsWireframeOverlay
{
    /// <summary>Tags the bounds pick mesh the overlay draws (<see cref="GlMesh.HostData"/>):
    /// the installer sets it on the box it builds around an effect-only model.</summary>
    internal static readonly object BoundsTag = new();

    private static readonly Vector3 HandleColor = new(0.3f, 0.9f, 1f);

    public EffectBoundsOverlay(ViewportSession session) : base(session) { }

    protected override bool TryGetColor(ViewOptions options, SelectionSet? selection, SceneNode node, GlMesh mesh, out Vector3 color)
    {
        color = default;
        if (!ReferenceEquals(mesh.HostData, BoundsTag)) return false;
        if (mesh.IsHiddenByHost) return false;
        if (mesh.IsEditorMarker && !options.ShowEditorMarkers) return false;
        if (mesh.IsInitiallyDisabled && !options.ShowDisabledRefs) return false;
        color = selection is not null && selection.IsSelected(node.Id) ? SelectedColor
            : selection is not null && selection.Hovered == node.Id ? HoverColor
            : HandleColor;
        return true;
    }
}
