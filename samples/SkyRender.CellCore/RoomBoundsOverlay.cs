using OpenTK.Mathematics;
using SkyRender.Viewport.Scene;
using SkyRender.Viewport.Selection;
using SkyRender.Viewport.Session;

namespace SkyRender.CellDemo;

/// <summary>Draws the room bounds — the boxes of the cell's placed <c>RoomMarker</c> and
/// <c>PortalMarker</c> references (the editor's rooms-and-portals data) — as wireframe
/// outlines (see <see cref="BoundsWireframeOverlay"/>). They are CPU-only pick handles the
/// installer tags with a <see cref="Handle"/>; the overlay draws them only while the
/// viewport's room-bounds toggle is on, the same gate the picker uses, so a hidden bound
/// cannot swallow a click. A disabled placement's box follows the disabled-references
/// toggle, like every other reference.</summary>
internal sealed class RoomBoundsOverlay : BoundsWireframeOverlay
{
    /// <summary>What the installer puts on a room bound's CPU box mesh
    /// (<see cref="GlMesh.HostData"/>): the colour its outline draws in — the primitive's
    /// own CK colour, or the default for a room (blue) or a portal (amber).</summary>
    internal sealed record Handle(Vector3 Color);

    public RoomBoundsOverlay(ViewportSession session) : base(session) { }

    /// <summary>Room bounds draw over the scene rather than depth-tested: a room's box hugs
    /// (and usually sits inside) its walls, floor and ceiling, so depth testing hides every
    /// edge behind the room's own geometry and the toggle would appear to do nothing — the
    /// editor's room-bounds display is drawn through geometry for the same reason.</summary>
    protected override bool DepthTested => false;

    protected override bool TryGetColor(ViewOptions options, SelectionSet? selection, SceneNode node, GlMesh mesh, out Vector3 color)
    {
        color = default;
        if (mesh.HostData is not Handle handle) return false;
        if (mesh.IsHiddenByHost) return false;
        if (!options.ShowRoomBounds) return false;
        if (mesh.IsInitiallyDisabled && !options.ShowDisabledRefs) return false;
        color = selection is not null && selection.IsSelected(node.Id) ? SelectedColor
            : selection is not null && selection.Hovered == node.Id ? HoverColor
            : handle.Color;
        return true;
    }
}
