namespace SkyRender.Viewport.Input;

/// <summary>What the user means, as opposed to which key or button they press. The input map
/// binds raw input to these; the camera controllers and the session consume them. Hosts can
/// rebind freely (the defaults are just the cell demo's scheme).</summary>
public enum ViewportAction
{
    None = 0,

    /// <summary>Left-drag: orbit the camera about its target.</summary>
    Orbit,
    /// <summary>Middle-drag: move the target in the view plane.</summary>
    Pan,
    /// <summary>Right-drag: turn the view about the eye (the target moves, the eye stays).</summary>
    Look,
    /// <summary>Wheel: move towards or away from the target.</summary>
    Zoom,

    FlyForward,
    FlyBackward,
    FlyLeft,
    FlyRight,
    FlyUp,
    FlyDown,
    /// <summary>Held: the fly actions move at a multiple of their base speed.</summary>
    FlyFast,

    /// <summary>One-shot: re-frame the view (what that means — the cell's start camera, the
    /// selection — is the host's or the session's decision, not the input map's).</summary>
    Reframe,

    /// <summary>One-shot: pick whatever is under the cursor (selection phase).</summary>
    Select,
    /// <summary>Held drag: rubber-band area selection. Bound to Ctrl+Left by default; it wins
    /// over the unmodified Orbit binding by modifier specificity while Ctrl is held, and the
    /// drag rectangle runs from <see cref="ViewportInputState.DragStart"/> to the current
    /// pointer position.</summary>
    SelectArea,

    /// <summary>One-shot: show or hide the editor marker shapes (the Creation Kit's pick
    /// handles). The session flips <see cref="Session.ViewOptions.ShowEditorMarkers"/>; the
    /// markers stay pickable either way. Bound to M by default.</summary>
    ToggleEditorMarkers,

    /// <summary>One-shot: show or hide the shapes of references the game would not enable at
    /// start (the initially disabled flag, or an enable-parent chain that resolves
    /// disabled). The session flips <see cref="Session.ViewOptions.ShowDisabledRefs"/>.
    /// Bound to N by default.</summary>
    ToggleDisabledRefs,

    /// <summary>One-shot: show or hide the room bounds (the boxes of the cell's placed
    /// <c>RoomMarker</c> and <c>PortalMarker</c> references — the editor's rooms-and-portals
    /// data). The session flips <see cref="Session.ViewOptions.ShowRoomBounds"/>; the
    /// markers stay pickable only while it is on. Bound to B by default.</summary>
    ToggleRoomBounds,

    /// <summary>One-shot: show or hide the water surfaces. The session flips
    /// <see cref="Session.ViewOptions.ShowWater"/>. Bound to Ctrl+Shift+W by default.</summary>
    ToggleWater,

    /// <summary>One-shot: light the scene or render it fullbright (the finished albedo, no
    /// light shading). The session flips <see cref="Session.ViewOptions.Lighting"/>. Bound
    /// to L by default.</summary>
    ToggleLighting,

    /// <summary>One-shot: the transform gizmo moves the selection along an axis (drag an
    /// arrow). Bound to G by default.</summary>
    TransformTranslate,
    /// <summary>One-shot: the transform gizmo turns the selection about the world's up axis
    /// (drag horizontally). Bound to R by default.</summary>
    TransformRotate,
    /// <summary>One-shot: the transform gizmo scales the selection uniformly (drag away from
    /// or towards the pivot). Bound to T by default.</summary>
    TransformScale,

    /// <summary>One-shot: toggle the selected nodes' hidden state (hide them when visible,
    /// unhide them when hidden — the selection persists, so pressing H again brings them
    /// back). The host syncs the record's hidden state from the VisibilityChanged event.
    /// Bound to H by default.</summary>
    ToggleSelectionHidden,
    /// <summary>One-shot: show every hidden node in the scene again. Bound to Ctrl+H by
    /// default.</summary>
    UnhideAll,
    /// <summary>One-shot: delete the selected nodes (removes them and their meshes from the
    /// scene graph; the host syncs the record deletion from the Removed event). Bound to
    /// Delete by default. Undoable (Ctrl+Z).</summary>
    DeleteSelection,
    /// <summary>One-shot: snap every selected node to the surface below it (a ray straight
    /// down; the node's origin lands on the first hit). Bound to F by default. Undoable.</summary>
    SnapToGround,
    /// <summary>One-shot: undo the last editing action (move, rotate, scale, bounds, hide,
    /// delete). Bound to Ctrl+Z by default.</summary>
    Undo,
    /// <summary>One-shot: redo the last undone editing action. Bound to Ctrl+Y by
    /// default.</summary>
    Redo,

    /// <summary>One-shot: shrink the landscape brush's radius (hold to repeat). Bound to
    /// Minus by default.</summary>
    LandscapeBrushSmaller,
    /// <summary>One-shot: grow the landscape brush's radius (hold to repeat). Bound to
    /// Plus by default.</summary>
    LandscapeBrushLarger,
    /// <summary>One-shot: engage the landscape vertex-colour brush. Bound to Shift+V by
    /// default (while not editing a navmesh, where Shift+V removes the selected free
    /// vertices).</summary>
    LandscapeVertexPaint,
    /// <summary>One-shot: engage the landscape texture paint brush. Bound to Shift+L by
    /// default.</summary>
    LandscapeTexturePaint,
    /// <summary>One-shot: cycle through the heightmap sculpt brushes (Raise, Lower,
    /// Flatten, Drag, Smooth). Bound to Shift+H by default.</summary>
    LandscapeCycleHeight,

    /// <summary>One-shot: snapshot the selected nodes onto the session's clipboard (no scene
    /// change, no undo step). Bound to Ctrl+C by default.</summary>
    CopySelection,
    /// <summary>One-shot: add the clipboard's nodes to the scene at the current anchor
    /// (the selection pivot, else the orbit anchor, else the camera target), keeping each
    /// node's offset from the copied group's origin, rotation and scale. Undoable. Bound to
    /// Ctrl+V by default.</summary>
    Paste,
    /// <summary>One-shot: add copies of the selected nodes to the scene at the selection's
    /// own pivot, keeping their relative offsets, rotation and scale. Undoable. Bound to
    /// Ctrl+D by default.</summary>
    DuplicateSelection,
    /// <summary>One-shot: toggle the transform gizmo's grid snapping. The session flips
    /// <see cref="Editing.TransformGizmo.GridSnapEnabled"/>. Bound to Ctrl+Q by default.</summary>
    ToggleGridSnap,
    /// <summary>One-shot: toggle a straight-down top view of the current target (north up on
    /// screen, same target and distance). Pressing again restores the previous angle. Bound
    /// to Ctrl+T by default (plain T stays <see cref="TransformScale"/>).</summary>
    TopView,
    /// <summary>One-shot: show or hide the instanced grass. The session flips
    /// <see cref="Session.ViewOptions.ShowGrass"/>. Bound to Ctrl+Shift+G by default.</summary>
    ToggleGrass,

    /// <summary>One-shot: toggle the navmesh show/edit mode. Showing the overlay also edits
    /// it; the session flips <see cref="Session.ViewOptions.ShowNavmesh"/> and the navmesh
    /// editor's edit mode together. Bound to Shift+N and Ctrl+E by default.</summary>
    ToggleNavmesh,
    /// <summary>One-shot: cycle the navmesh overlay draw mode between Normal and Always on
    /// top. Bound to Ctrl+W by default.</summary>
    CycleNavmeshDrawMode,
    /// <summary>Navmesh edit mode one-shot: split the selected/hovered edge. Bound to X.</summary>
    NavmeshSplitEdge,
    /// <summary>Navmesh edit mode one-shot: create a triangle from three selected vertices.
    /// Bound to C.</summary>
    NavmeshCreateTriangle,
    /// <summary>Navmesh edit mode one-shot: add a free vertex at the cursor. Bound to V.</summary>
    NavmeshAddVertex,
    /// <summary>Navmesh edit mode one-shot: remove the selected free vertices. Bound to
    /// Shift+V.</summary>
    NavmeshRemoveVertex,
    /// <summary>Navmesh edit mode one-shot: merge the ordered selected vertices onto the
    /// first-selected vertex, removing the others. Bound to Q.</summary>
    NavmeshMergeVertices,
    /// <summary>Navmesh edit mode one-shot: with two vertices selected, cycle the pair to
    /// another edge of the same triangle. Bound to Tab.</summary>
    NavmeshCycleVertices,
    /// <summary>Navmesh edit mode one-shot: toggle Preferred on the selected triangles. Bound
    /// to P.</summary>
    NavmeshTogglePreferred,
    /// <summary>Navmesh edit mode one-shot: toggle Water on the selected triangles. Bound to
    /// U.</summary>
    NavmeshToggleWater,
    /// <summary>Held during a navmesh drag: constrain movement to the world X axis. Bound
    /// to X by default.</summary>
    NavmeshAxisX,
    /// <summary>Held during a navmesh drag: constrain movement to the world Y axis. Bound
    /// to Y by default.</summary>
    NavmeshAxisY,
    /// <summary>Held during a navmesh drag: constrain movement to the world Z axis. Bound
    /// to Z by default.</summary>
    NavmeshAxisZ,
}
