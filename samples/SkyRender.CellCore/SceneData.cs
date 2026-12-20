using System.Collections.Generic;
using System.Numerics;
using Mutagen.Bethesda.Plugins;
using SkyRender.Viewport.Navmesh;
using SkyRender.World;

namespace SkyRender.CellDemo;

// What the cell walk (CellWalk.cs) hands to the loader and the GL thread. Plain data: no Mutagen
// types, no GL handles. Positions are Skyrim world units, Z up, unless a name says otherwise.

/// <summary>A snow, ash or moss covering a static's material object (STAT DNAM -> MATO) lays over
/// its model, drawn inside the model's own shader (SkyRender's projected material).</summary>
internal sealed record ProjectedCover(float FalloffScale, float FalloffBias, float NoiseUvScale, Vector3 Color);

/// <summary>One placed reference that draws a model. <see cref="IsMarker"/> marks a
/// marker-flagged reference whose base carries a model (the CK's marker visuals): its node is
/// a <see cref="SkyRender.Viewport.Scene.NodeKind.Marker"/> and its meshes carry
/// <see cref="GlMesh.IsEditorMarker"/> — hidden and unpickable unless the renderer's
/// ShowEditorMarkers toggle is on. <see cref="InitiallyDisabled"/> marks a reference the game
/// would not enable at start (the flag, or an enable-parent chain that resolves disabled): its
/// meshes carry <see cref="GlMesh.IsInitiallyDisabled"/> — hidden and unpickable unless the
/// renderer's ShowDisabledRefs toggle is on.</summary>
internal sealed record PlacedModel(string ModelPath, Vector3 Position, Vector3 Rotation, float Scale,
    string BaseLabel, ProjectedCover? Cover, bool IsMarker = false, bool InitiallyDisabled = false,
    FormKey? Key = null);

/// <summary>One placed reference flagged as an editor marker whose base has no model
/// (COCMarkerHeading and friends): a transform and a marker type. The Creation Kit draws
/// these as coloured gizmos, the game draws nothing; SkyRender draws a small emissive box
/// while the renderer's ShowEditorMarkers toggle is on, and the viewport can pick them only
/// then. <see cref="InitiallyDisabled"/>: see <see cref="PlacedModel"/>.</summary>
internal sealed record PlacedMarker(string Label, Vector3 Position, Vector3 Rotation, bool InitiallyDisabled = false);

/// <summary>One placed reference's trigger box (its XPRM primitive): a wireframe box in the
/// primitive's CK colour, sized by its half extents, drawn while the marker toggle is on.
/// <see cref="InitiallyDisabled"/>: see <see cref="PlacedModel"/>. <see cref="Key"/> is the
/// trigger reference's own FormKey, so the host API can register and address it.</summary>
internal sealed record PlacedTrigger(Vector3 Position, Vector3 Rotation, Vector3 HalfExtents, Vector3 Color, string Label, bool InitiallyDisabled = false, FormKey? Key = null);

/// <summary>One placed room bound: a <c>RoomMarker</c> or <c>PortalMarker</c> reference and
/// its primitive box (XPRM) — the cell's rooms-and-portals data, which the Creation Kit
/// draws and the game never does. <see cref="IsPortal"/> is true for a PortalMarker (a
/// doorway between rooms); <see cref="Color"/> is the primitive's colour when it carries
/// one, else the CK-ish default for the kind. Drawn as a wireframe outline and picked on
/// its edges only, under the viewport's own room-bounds toggle
/// (<see cref="SkyRender.Viewport.Session.ViewOptions.ShowRoomBounds"/>) rather than the
/// editor-markers one. <see cref="InitiallyDisabled"/>: see
/// <see cref="PlacedModel"/>. <see cref="Key"/> is the reference's own FormKey, so the host
/// API can register and address it.</summary>
internal sealed record PlacedRoomBound(Vector3 Position, Vector3 Rotation, Vector3 HalfExtents, Vector3 Color,
    bool IsPortal, string Label, bool InitiallyDisabled = false, FormKey? Key = null);

/// <summary>One incoming teleport, read from the game's teleport index: a load door in another
/// cell whose destination lands in the drawn cell. <see cref="Position"/>/<see cref="Rotation"/>
/// are the arrival point (the XTEL data of the source door); the marker draws there while the
/// marker toggle is on, and carries the link back to the source door so a click can navigate
/// to the cell it leads from.</summary>
internal sealed record PlacedTeleport(Vector3 Position, Vector3 Rotation, string Label,
    string DoorKey, string DoorLabel, string CellKey, string CellDisplay, Vector3 DoorPosition);

/// <summary>One load door's teleport destination, as the teleport index stores it (Mutagen-side
/// data: the cell walk reads it before anything crosses to the GL thread; positions in Skyrim
/// units, Z up).</summary>
internal sealed record TeleportEntry(FormKey SourceDoor, FormKey SourceCell, FormKey DestDoor,
    Vector3 Arrival, Vector3 ArrivalRotation, Vector3 SourceDoorPosition);

/// <summary>One placed light (LIGH reference) as a point light: colour already times its fade.</summary>
internal sealed record PlacedLight(Vector3 Position, Vector3 Color, float Radius, bool CastsShadow, string Label);

/// <summary>One placed decal: a reference whose base is a texture set (TXST). The game projects
/// the set's diffuse onto the surface under the reference; SkyRender draws a ground quad at the
/// reference's position, sized by the decal data's max width/height (the game randomizes
/// between min and max; the editor draws max) and tinted by the decal data's color. <see
/// cref="InitiallyDisabled"/>: see <see cref="PlacedModel"/>.</summary>
internal sealed record PlacedDecal(Vector3 Position, Vector3 Rotation, string DiffusePath,
    float Width, float Height, Vector3 Color, string Label, bool InitiallyDisabled = false);

/// <summary>Where the camera starts: a point to look at and the orbit around it (degrees, units).</summary>
internal sealed record CameraStart(Vector3 Target, float Azimuth, float Elevation, float Distance, float FieldOfView);

/// <summary>Everything one cell selection draws.</summary>
internal sealed class SceneData
{
    public required string Title { get; init; }
    public required bool Interior { get; init; }
    public string WinningPlugin { get; init; } = "";

    public List<PlacedModel> Models { get; } = new();
    public List<PlacedMarker> Markers { get; } = new();
    public List<PlacedTrigger> Triggers { get; } = new();
    public List<PlacedRoomBound> RoomBounds { get; } = new();
    public List<PlacedTeleport> Teleports { get; } = new();
    public List<PlacedDecal> Decals { get; } = new();
    public List<PlacedLight> Lights { get; } = new();
    public List<TerrainCell> Terrain { get; } = new();
    public List<WaterSurface> Water { get; } = new();
    /// <summary>The winning navigation meshes (NAVM) of the drawn cells, in Skyrim Z-up
    /// world units. The GL side registers them with the session's navmesh registry for
    /// display and editing; the record write-back syncs edits into a patch plugin.</summary>
    public List<NavmeshState> Navmeshes { get; } = new();
    /// <summary>Each terrain cell's water height, for the grass water rule.</summary>
    public Dictionary<(int X, int Y), float> WaterHeights { get; } = new();
    public bool Grass { get; set; }

    public required SceneEnvironment Environment { get; set; }
    /// <summary>The sky to draw (--sky), without its texture loader, which the GL side adds; or null.</summary>
    public SkySettings? Sky { get; set; }
    /// <summary>One line naming where the light came from (weather, cell lighting).</summary>
    public string EnvironmentText { get; set; } = "";
    /// <summary>The sun casts shadows (exteriors).</summary>
    public bool SunShadows { get; set; }

    /// <summary>The grid squares drawn at full detail (exteriors), which distant LOD is cut under.</summary>
    public List<(int X, int Y)> LoadedCells { get; } = new();
    /// <summary>The worldspace whose LOD files to read (the parent's when it uses its parent's LOD), or null.</summary>
    public string? LodWorldspace { get; set; }
    /// <summary>The worldspace's LOD water type, or null when LOD water is not drawn.</summary>
    public WaterMaterial? LodWater { get; set; }

    public CameraStart Camera { get; set; } = new(Vector3.Zero, 0f, 30f, 2000f, 50.534f);

    /// <summary>What was left out and why, for the log (disabled references, editor markers, ...).</summary>
    public Dictionary<string, int> Skipped { get; } = new();

    /// <summary>The model the incoming-teleport markers draw (the CK's teleport marker board).</summary>
    public const string TeleportMarkerModel = @"meshes\markerteleport.nif";

    public void Skip(string why)
    {
        Skipped.TryGetValue(why, out int n);
        Skipped[why] = n + 1;
    }
}
