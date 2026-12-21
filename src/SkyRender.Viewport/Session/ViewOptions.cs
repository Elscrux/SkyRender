using SkyRender.Viewport.Navmesh;

namespace SkyRender.Viewport.Session;

/// <summary>The grouped render settings a host toggles at runtime. Every option is a
/// pass-through to an existing renderer toggle — the session applies them to the
/// <see cref="GlRenderer"/> each frame, so meshes added later pick them up too. Options whose
/// feature does not exist yet (markers, navmesh, collision) are deliberately absent until
/// their phase lands.
///
/// <para>A record: configure at build time through the builder's <c>WithViewOptions</c> with a
/// <c>with</c> expression, and change at runtime through <see cref="ViewportSession.ApplyView"/>
/// (the session applies a changed record on the next frame; record equality is the change
/// test). A host's per-mesh wireframe survives frames where no option changed.</para></summary>
public sealed record ViewOptions
{
    /// <summary>Draw every mesh as wireframe (sets <see cref="GlMesh.ShowWireframe"/>).</summary>
    public bool Wireframe { get; init; }

    public bool Shadows { get; init; } = true;
    public bool AmbientOcclusion { get; init; }
    public bool Bloom { get; init; } = true;
    public bool ToneMapping { get; init; }
    public bool FrustumCulling { get; init; } = true;
    public bool MultiDrawIndirect { get; init; } = true;

    /// <summary>Draw the editor marker shapes (the Creation Kit's pick handles, which the
    /// game never draws). Default false — the game-accurate view. While off the markers are
    /// also unpickable, so a click cannot land on a hidden handle. The session's
    /// <see cref="ViewportAction.ToggleEditorMarkers"/> action flips it.</summary>
    public bool ShowEditorMarkers { get; init; }

    /// <summary>Draw the shapes of references the game would not enable at start (the
    /// initially disabled flag, or an enable-parent chain that resolves disabled). Default
    /// false — the game-accurate view. While off they are also unpickable and cast no
    /// shadows. The session's <see cref="ViewportAction.ToggleDisabledRefs"/> action flips
    /// it.</summary>
    public bool ShowDisabledRefs { get; init; }

    /// <summary>Draw the room bounds: the boxes of the cell's placed <c>RoomMarker</c> and
    /// <c>PortalMarker</c> references (the rooms-and-portals data the Creation Kit shows,
    /// which the game never draws). Default false — the game-accurate view. While off they
    /// are also unpickable, so a click cannot land on a hidden room bound. The session's
    /// <see cref="ViewportAction.ToggleRoomBounds"/> action flips it; the host's own overlay
    /// draws the boxes (they are CPU-only pick handles, never renderer meshes).</summary>
    public bool ShowRoomBounds { get; init; }

    /// <summary>Draw the water surfaces (the cell's water quads and the LOD water). Default
    /// true — the game-accurate view. The session's <see cref="ViewportAction.ToggleWater"/>
    /// action flips it.</summary>
    public bool ShowWater { get; init; } = true;

    /// <summary>Draw the loaded navmeshes as an editor overlay (triangles, edges, vertices)
    /// and edit them: showing the navmesh is the navmesh edit mode — the session keeps
    /// <see cref="Navmesh.NavmeshEditor.EditMode"/> in step with this option. Default false
    /// — the game-accurate view. The session's <see cref="ViewportAction.ToggleNavmesh"/>
    /// action flips it.</summary>
    public bool ShowNavmesh { get; init; }

    /// <summary>Whether the navmesh overlay respects scene depth (Normal) or draws over
    /// everything (Always on top). Default <see cref="NavmeshDrawMode.DepthTested"/>.</summary>
    public NavmeshDrawMode NavmeshDrawMode { get; init; } = NavmeshDrawMode.DepthTested;

    /// <summary>Draw the instanced grass (the cell's near-field grass meshes). Default true
    /// — the game-accurate view. The session's <see cref="ViewportAction.ToggleGrass"/>
    /// action flips it.</summary>
    public bool ShowGrass { get; init; } = true;

    /// <summary>Light the scene (ambient, directional, point lights, environment maps).
    /// Default true. Off renders every mesh fullbright — the finished albedo with no light
    /// shading — so geometry reads clearly while editing. The session's
    /// <see cref="ViewportAction.ToggleLighting"/> action flips it.</summary>
    public bool Lighting { get; init; } = true;

    /// <summary>Play each NIF-animated model's first clip as it installs. Default false —
    /// the game-accurate view (props stand in their rest pose until a host plays a clip).
    /// Install-time: models already in the scene keep their current animation state; a host
    /// plays or stops a reference's clips any time through the API's animation section
    /// (<see cref="Host.ViewportEditorApi.PlayAnimation"/>).</summary>
    public bool PlayNifAnimations { get; init; }

    internal void Apply(GlRenderer renderer)
    {
        renderer.EnableShadows = Shadows;
        renderer.EnableAmbientOcclusion = AmbientOcclusion;
        renderer.EnableBloom = Bloom;
        renderer.EnableToneMapping = ToneMapping;
        renderer.EnableFrustumCulling = FrustumCulling;
        renderer.EnableMultiDrawIndirect = MultiDrawIndirect;
        renderer.ShowEditorMarkers = ShowEditorMarkers;
        renderer.ShowDisabledRefs = ShowDisabledRefs;
        renderer.ShowWater = ShowWater;
        renderer.ShowGrass = ShowGrass;
        renderer.EnableLighting = Lighting;
        // Applied together with the other options, so a host's per-mesh wireframe (missing
        // textures) survives as long as no option changes.
        foreach (var mesh in renderer.Meshes) mesh.ShowWireframe = Wireframe;
    }
}
