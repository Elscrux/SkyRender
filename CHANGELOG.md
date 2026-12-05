# Changelog

## Unreleased

### Changed (Phase 2: parallel distant-LOD loading)

- Distant-LOD block builds run in parallel (`DistantLodLoader.Load`): the per-block BSA
  extract + parse + mesh build (independent, GL-free, resolver thread-safe) now uses the
  worker pool and merges in block order. LOD phase 3.9 s → 0.76 s on Riverwood 3×3+LOD;
  cell load 12.4–14.8 s → ~9 s. Rendered output pixel-identical to the sequential build.

### Added (Phase 2: asynchronous texture uploads)

- PBO-staged texture uploads (`Gl/GlPixelTransferRing.cs`): a fence-recycled ring of
  pixel-unpack buffers carries upload payloads to the GPU asynchronously, so the loading
  thread reads/decodes the next asset while the transfer completes. The compressed-DDS path
  stages its whole mip chain in one copy and its per-mip driver-retention query (a pipeline
  sync per level) now runs only for a format's first upload. Upload phase ~10% faster on
  Riverwood 3×3+LOD (interleaved A/B); rendered output pixel-identical to the direct path.
  `SKYRENDER_NO_PBO=1` forces the direct path; payloads under 64 KB and PBO allocation
  failures fall back to it automatically.

### Added (Phase 2: multi-draw indirect)

- Multi-draw indirect batching for the opaque and alpha-test passes (GL 4.3+; see
  `docs/RENDERING_PIPELINE.md` "Multi-draw indirect batching"). Meshes sharing full material
  state draw as one `glMultiDrawElementsIndirect` through the geometry pool's VAO, with per-draw
  model matrices in a shader storage buffer: Riverwood 3×3+LOD draws 3,289 meshes in 171
  batches, render CPU ~14 → ~5 ms on the same 4.6 context (GTX 1070 Ti).
  - `Gl/GlDrawBatching.cs`: the material-key serialization + interning that decides batch
    membership (every per-draw datum `ApplyMeshMaterial` pushes except the model matrix).
  - `GlShaderProgram.LoadWithDefines`: the `USE_MDI` shader variant (`#version 460 core` on a
    4.6 context, `#version 430 core` + extensions on 4.3 — NVIDIA rejects `gl_DrawID` under
    `#version 330`); a compile failure falls back to the per-mesh path.
  - `GlShaderProgram.Set*` now binds its own program before applying a uniform: with two
    programs alive, setters applied their location to whatever program was bound, pushing
    uniforms to the wrong program (NVIDIA surfaced this as `GL_INVALID_OPERATION` "Wrong
    component type or count" during Initialize).
  - `GlRenderer.EnableMultiDrawIndirect` (default on) and `MdiBatchesLastFrame`; CellDemo takes
    `--no-mdi` and logs the batch count with every `--shot`. Hosts request a 4.6 context with a
    3.3 fallback (`NativeViewBackend`, `WpfTextureBackend`); the renderer feature-detects and
    gates per feature, so a 3.3 context still renders everything through the per-mesh path.
  - Parity: pixel-identical to the per-mesh path wherever depth resolution is unambiguous
    (0.0000% verified). At ~11k-unit view distances ~1% of pixels can differ on depth-quantized
    coincident alpha-tested surfaces (LEQUAL + draw reordering — the same class of artifact the
    Phase 1 texture sort introduced vs NIF order).

### Added

- Shared geometry pool + context capability probe (Phase 2 groundwork; see
  `docs/RENDERING_PIPELINE.md` Part 7):
  - `Gl/GlGeometryPool.cs`: one VAO/VBO/IBO for every plain mesh. `GlMeshFactory.Create(built,
    pool)` uploads straight into it (CellDemo's placed statics); meshes that uploaded privately
    are adopted at `GlRenderer.AddMesh` (one-time buffer readback). Either way a dense cell's
    thousands of buffer objects become ranges in two shared buffers and each pass binds one VAO
    instead of one per mesh. GL 3.3-compatible (indices rebased by vertex index, no base-vertex
    draws); the MDI path builds on it. Meshes with terrain layer weights, LOD cells or grass
    instances keep their own VAO.
  - `GlRenderer.EnableFrustumCulling`: the Phase 1 culling as a toggle (fallback path for hosts
    that mutate mesh state the bounds cannot see).
  - CellDemo logs the per-pass draw counters with every `--shot` and takes `--no-cull`.
  - `Gl/GlCapabilities.cs`: core-version + extension probe (`ARB_multi_draw_indirect`,
    `ARB_bindless_texture`, `ARB_shader_storage_buffer_object`, `ARB_shader_draw_parameters`)
    via `glGetStringi`, gating the Phase 2 GL 4.3+/4.4+ paths while the 3.3 fallback stays.
  - Tests: `GlGeometryPoolTests` (allocation/rebase/free/growth on a 3.3 context, capability
    parsing); the existing offscreen render tests double as pixel-parity validation of the
    pooled draw path.
  - Fix: every pool VBO capacity is rounded up to a multiple of the 18-float stride and
    `Allocate` rejects unaligned vertex data. Powers-of-two capacities put the first mesh past
    a growth boundary mid-vertex, so its indices were rebased by the truncated `offset/18` and
    the mesh rendered shifted by up to 17 floats — distorted meshes and missing geometry at
    camera positions away from the spawn view (3,226 of Alftand01's 4,447 meshes; the spawn
    view happened to show only aligned ones). Regression test
    `Allocations_stay_stride_aligned_across_growth`.

### Added (Phase 1)

- Frustum culling and point-light shadow scoping (Phase 1 of the dense-scene performance work;
  see `docs/RENDERING_PIPELINE.md` Part 7). A dense interior that submitted ~107,000 point-shadow
  draw calls per frame now submits a few hundred:
  - `Gl/Frustum.cs`: GL-free frustum plane extraction + conservative sphere tests, unit-tested in
    `SkyRender.Core.Tests`.
  - `GlMesh.LocalBoundingSphere`: model-local bounding sphere from the CPU positions, cached with
    `LocalCenter` and dropped by `InvalidateLocalCenter()`.
  - `GlRenderer`: one frustum-culled draw list per frame shared by the main passes and the depth
    prepass; per-face frustum culling in the sun and point-light shadow passes; point-shadow
    casters scoped to each light's radius sphere before its six cube faces.
  - `GlShaderProgram` caches per-location uniform values and skips redundant sets; `GlRenderer`
    caches per-unit texture binds and draws the opaque/alpha-test passes in diffuse-texture order
    (NIF block order is preserved where it matters: blended decals).
  - Sun and point-light shadow maps re-render only when their inputs change (lights, mesh set,
    transforms, clip plane); `GlRenderer.AlwaysRenderShadows` bypasses the check.
  - Per-frame counters on `GlRenderer`: `DrawCallsMain`, `DrawCallsShadowSun`,
    `DrawCallsShadowPoint`, `DrawCallsDepthPrepass`, `CulledMain`, `CulledShadow`,
    `LastRenderCpuMs`, plus a one-shot culling summary through `DiagnosticLog`.
  - Offscreen parity tests (`CullingParityTests`): a scene with off-screen meshes renders
    pixel-identical to the same scene without them; shadow maps skip re-rendering while the
    scene is unchanged; point-light casters are scoped to the light radius.

## 4.2.0

### Added

- Cloud layers drawn on the game's cloud cards. `SkyCloudCards.FromNif(bytes)` reads the cards of
  `meshes\sky\clouds.nif` (`SkyCloudCards.GamePath`); set them as `SkySettings.CloudCards` and give
  each layer its WTHR index as `SkyCloudLayer.Card`. The game draws layer `i` on card `i`: most cards
  cover only part of the sky, tile their texture and fade to nothing at their edges by vertex alpha
  (the Fill layer's card is a band a few degrees high at the horizon). Laid over the whole sky as
  before, a clear weather's 12 thin layers stacked into heavy, dark cloud (`SkyrimClear_A` looked
  as overcast as `SkyrimCloudyTU`). A layer without a `Card`, or a sky without cards, is drawn over
  the whole sky as before. The CellDemo loads the cards and passes each layer's index.
- `RenderTimings` records the context each offscreen render ran in: `GpuVendor` and `GpuRenderer`
  (GL_VENDOR and GL_RENDERER, read once on the render thread and logged), so a slow render on a
  machine with two GPUs shows which one the driver picked, and `TextureBudgetBytes` and
  `TextureResidentBytes`, the resident texture cache's budget and use when the render finished.

## 4.1.0

### Added

- `GlRenderer.DrawOverlayCutoutTint(GlMesh mesh, Vector3 color, float alpha, in OverlayContext ctx,
  float blendAlphaCutoff = 0.5f)` tints a mesh already in the scene with the same depth-tested,
  translucent look as `DrawOverlayTranslucentTint`, but honours its cut-out: alpha-tested shapes
  discard below their own `AlphaThreshold`, alpha-blended ones below `blendAlphaCutoff`, so a
  leaf, grass or moss card is tinted only where its leaves are. Call it from `IRenderOverlay.Draw`.
  Instanced grass is not drawn (it returns false).
- `GlRenderer.DrawOverlayTranslucentTint(triangles, color, alpha, colorRanges, bool depthTested)`:
  with `depthTested: false` the translucent tint blends over everything drawn, showing through
  whatever is in front as the line pass does. The four-argument overload is unchanged (depth-tested).
- Distant LOD on a live scene, with no rebuilds:
  - `GlRenderer.SetLodLoadedCells(IEnumerable<(int X, int Y)> cells)` hides LOD under the loaded
    cells at draw time (any thread, any frame). LOD built without `LoadedCells` is now uncut and
    carries each triangle's owner cell; the vertex shaders drop triangles in loaded cells and lower
    terrain LOD inside the loaded area by 230 model units, as the engine does. LOD built with
    `LoadedCells` keeps its baked cut, as before.
  - `GlRenderer.LodVisibleKinds` shows or hides terrain, object, tree and water LOD per frame.
  - `LiveDistantLod` streams blocks as the camera moves: `Update(eye)` each frame re-selects when
    the eye has moved, builds new blocks on a worker thread, uploads `MaxUploadsPerFrame` blocks a
    frame and retires old blocks only once their replacements are resident. `LodStreamPlan` is its
    GL-free bookkeeping; `DistantLodLoader.ReadSettings` is now public.
  - The CellDemo's `--live-lod` draws LOD through the draw-time cut.
- `GlRenderer.Sky` (`SkySettings`) draws the sky behind the scene: the dome's gradient by ray elevation,
  WTHR cloud layers (`SkyCloudLayer`: texture, colour, alpha, scroll speed; up to 32, scrolled by
  `GlRenderer.SkyTime`), the sun's disc and glare at the key light (`SkySun`), moons (`SkyMoon`, up
  to 4) and stars by a 0..1 night visibility (`SkyStars`). Textures are game paths loaded through
  `SkySettings.LoadTexture`. The sky is composed in linear colour and finished by the image space
  once. `Sky` null (the default) clears to `ClearColor` exactly as before. The CellDemo's `--sky`
  and `--hour` draw a weather's sky.
  Cloud layers fade smoothly to nothing at the horizon over `SkySettings.CloudHorizonFadeDegrees`
  (default 15), as the vanilla cloud cards' vertex alpha does.
- `ResidentTextureCache.KeyFor(diskPath, maximumFinalMipDimension)` and `KeyFor(AssetCache, diskPath)`
  return the key `GlTextureManager.LoadTexture` stores a texture under, so a host can `TryPeek` or
  `TryGet` the entry under a compressed texture policy without restating the library's key format.

## 4.0.0

NIFs are now read with ousnius's managed **Nifly** package instead of niflysharp (SWIG bindings
over the C++ nifly). The core package has no native dependency left, so NIF parsing and mesh
building run on any platform .NET runs on.

Rendering output is unchanged. Every mesh in a 41,740-file corpus (the Skyrim SE archives plus
201 mod folders) builds the same as on 3.1.1, value for value, with these exceptions:
- one vanilla hair NIF with no vertex data is now skipped instead of built as an invisible mesh
  at the origin;
- nine meshes with NaN UVs carry a different NaN bit pattern.

Screenshots of the sample scenes and NPCs match 3.1.1 pixel for pixel.

### Breaking changes

- `NifFileLoader.TryLoad` returns a SkyRender-owned `LoadedNif` instead of `nifly.NifFile`.
  `LoadedNif` is opaque; pass it back to SkyRender. It is still `IDisposable`, so `using` lines
  keep compiling.
- `NifMeshBuilder.BuildFromFile` takes `LoadedNif? skeletonNif` and
  `Func<LoadedNif?>? skeletonProvider`; `BuildFromNif` and `NifDumpApi.DumpToString` take
  `LoadedNif`.
- SkyRender no longer brings `niflysharp` in. A host that used `nifly` types directly, relying on
  SkyRender's dependency, must reference `niflysharp` itself or move to `Nifly`.
- The NIF dump (`NifDumpApi`, verbose logging) lists each block's fields as Nifly names them
  rather than in a hand-written layout.

### Added

- `NifFileLoader.TryReadBytes(path, resolver)`: the bytes behind a resolved path, including an
  archive file served from memory, as the caller's own array. For hosts that parse NIFs with
  their own library.

- Top-down map tiles: a straight-down render of a scene over a world rectangle, with no
  perspective, for a host that draws a map (USAGE.md, "Top-down map tiles").
  - `TopDownCamera`: an `OrbitCamera` built from a rectangle and a height range in Skyrim world
    units. The rectangle fills the image, north up and east right, so tiles of neighbouring
    rectangles join. `TopDownCamera.ImageSize` gives the pixel size for a scale.
    `OrbitCamera.GetViewMatrix`, `GetProjectionMatrix` and `GetEyePosition` are now virtual.
  - `SceneEnvironment.TopDownMap`: a fixed light from the north-west with no fog and no image
    space, the same for every tile.
  - `OffscreenRenderRequest.TransparentBackground` (and `GlRenderer.TransparentBackground`): alpha
    0 where nothing is drawn. The PNG is then RGBA; PNG and BGRA32 carry straight alpha. Off by
    default, and an opaque render is unchanged.
  - CellDemo shows frames a second and frame time over the 3D view, and takes `--orbit SECONDS`
    (a steady camera turn with no hand on the mouse) and `--fps-log FILE.csv` (one row per frame).
  - CellDemo `--tile FILE.png`: renders a tile of `--world` / `--grid` without opening the window
    and writes its cold and warm times beside it.

- Live view host: a new package, `SkyRender.Wpf` (`net8.0-windows`), whose `SkyRenderView` shows a
  scene in a WPF window and paces its frames, so a host no longer writes its own frame loop
  (USAGE.md, "The live view: `SkyRenderView`").
  - Two hosts, chosen when the view is created. `ViewHostMode.NativeWindow` (the default) is a
    native child window presented with `SwapBuffers`. `ViewHostMode.WpfTexture` is
    `OpenTK.GLWpfControl`, a texture shared with WPF, for views that WPF content must overlap.
  - The native host posts one frame per display refresh to the UI thread above input priority.
    It waits for the desktop compositor while that keeps the display's rate and keeps its own
    high-resolution clock when it does not.
  - `ViewRenderMode.OnDemand` (the default) draws only while something changed;
    `SkyRenderView.Invalidate`, `KeepDrawing` and `ViewRenderMode.Continuous` cover the rest.
  - `new SkyRenderView(ViewGlContext)` draws with a GL context the host already has, so a scene
    built on the host's hidden window before the view existed shows in it.
    `ViewGlContext.From(NativeWindow)` takes an OpenTK window, `ViewGlContext.FromHandles(hwnd,
    hglrc)` a bare WGL context. The view takes the window's pixel format, never disposes the
    context, and leaves it current on the hidden window when the view's window goes. Native host
    only.
  - In the core package, namespace `SkyRender.Viewing`: `ViewCameraControls` (orbit, look, pan,
    zoom, and fly keys that move by elapsed time each frame, not per key-repeat message),
    `FrameStats` (the readout and a per-frame CSV log, summed up as median, 1% low, worst and
    counts over 25 and 50 ms), `GpuTimer` and `ViewMotion` (a scripted look or fly, played through
    the view's real input path by `SkyRenderView.PlayMotion`).
  - `CompositorTiming` reads the desktop compositor's pace, to tell a late view from a slow desktop.
  - Measured on one machine (60 Hz display), 8 s each of orbit, mouse-look and held-key fly in a
    sparse and a busy cell, three runs each. With the desktop compositor composing every
    16.7 ms the two hosts were alike: 0.5% of the native host's intervals were over 25 ms and
    0.6% of the WPF texture host's. With the compositor slow (a composition every 46.6 ms) the
    native host held a 16.6 ms median with 1 interval over 25 ms in 8,664 frames, and the WPF
    texture host ran at 96 to 140 ms. That is why the native host is the default
    (`artifacts/fps/host-bench/RESULT.md`).
  - CellDemo runs on `SkyRenderView`. `--host native|wpf` picks the host, `--continuous` the
    render mode, and `--bench DIR` logs still, orbit, look and fly with no hand on the mouse. Its
    `--fps-log` columns are now `FrameStats.CsvHeader`.

### Fixed

- Armor and headgear no longer draw dismember partitions whose slot their ArmorAddon does not
  list, as the game does. A shape made only of such partitions is hidden whole; a multi-slot
  shape hides those triangles. (A leftover BodySlide body in an earring mesh drew over the face.)

### Removed

- The native-vector fast path for in-memory NIFs (`NifFileLoader`'s one-copy fill of
  niflysharp's byte vector). Nifly reads a `MemoryStream` directly.
- Warning MSB3246 in referencing projects: it came from niflysharp's native `niflycpp.dll`.

### Packaging

- `SkyRender.Wpf` is a third package; the release workflow builds and pushes it after the core.
  It depends on `SkyRender` and `OpenTK.GLWpfControl` 4.3.3.

- `SkyRender` depends on `Nifly` with a minimum version of `1.1.0-a`, not `1.1.0`. A host that
  builds its own 1.1.0 prerelease of Nifly (such as houseCARL's `1.1.0-housecarl.N`) keeps it.
  With `>= 1.1.0`, NuGet silently replaced such a build with upstream 1.1.0 from its package
  cache. (Not `1.1.0-0`: nuget.org rejects a prerelease label that does not start with a
  letter.) The range raises NU5104 and NU1603 when packing and restoring, both suppressed in the
  project file.

## 3.1.1

- `OrbitCamera` panning tracks the cursor. The new `OnMouseMove(x, y, viewportHeight)` overload
  scales a pan so the point at the target's depth moves exactly as far as the cursor did;
  `OnMouseMove(x, y)` keeps the old fixed `Distance * 0.002` per pixel.
- Pans now move along the camera's own right and up axes instead of world up, so a vertical drag
  with a pitched camera no longer drifts toward or away from the target. This applies to both
  overloads.
- The samples pass `GlControl.ActualHeight`.

## 3.1.0

- Archive files can be served from memory instead of being extracted to the cache folder. A host
  opts in by implementing the new `IBsaArchiveByteReader` on its BSA provider; providers that
  don't keep extracting, so existing hosts compile and behave as before.
  - `AssetSource.IsInMemory`; `GameAssetResolver.OpenResolvedRead`, `ReadResolvedBytes`,
    `AssetFileExists`, `GetResolvedLength`, `GetResolvedLastWriteTicks`; `NifFileLoader.TryLoad`
    loads a NIF from either kind of path.
  - `GameAssetResolver.ExtractBsaAssetsToDisk` forces extraction even with a reader;
    `InMemoryAssetBudgetBytes` (default 128 MB) bounds the cache of recently read files.
  - `GameAssetResolver.GetBsaAssetStats()` counts reads, re-reads, bytes and time in both modes.
  - `AssetCache.Resolver` exposes the resolver. `DistantLodLoader.Load`, `LodNifReader.Read` and
    `ReferencePlacement.ReadRootTransform` take an optional resolver for in-memory paths.
  - The CharacterDemo sample's provider implements the reader.
  - `NifFileLoader` hands an in-memory NIF to nifly with one copy instead of one interop call per
    byte (4.9 MB: 28 ms to 0.6 ms), falling back to the per-byte route if niflysharp's vector layout
    doesn't check out.

## 3.0.1

Documentation only; the libraries are unchanged.

- USAGE.md has a new Troubleshooting section:
  - NU1202 when installing `SkyRender.Character` into a project with a plain `-windows` target.
    The character tier needs a Windows platform version of at least 10.0.19041 (for example
    `net8.0-windows10.0.19041.0`), because its ReactiveUI.WPF 23.x dependency ships its .NET 8/9/10
    builds only for that platform.
  - Warning MSB3246 ("PE image does not have metadata") in every project that references
    SkyRender. It comes from the native `niflycpp.dll` that niflysharp 1.3.0 places in its `lib`
    folder, is harmless, and can be silenced with `NoWarn` or with a target that drops only that
    file from the compile references.
- The install snippet and the requirements now state the character tier's full target framework.

## 3.0.0

First public release. SkyRender is the renderer previously built from source as
CharacterViewer.Rendering, split into two packages and extended from single models to whole
cells. The sections below describe the release as a whole.

### Packages and core

- Two packages that share one version: `SkyRender` (plain `net8.0`: NIF parsing, Bethesda
  materials and shaders, DDS textures, CPU skinning, the OpenGL renderer, offscreen rendering) and
  `SkyRender.Character` (`net8.0-windows10.0.19041.0`, WPF: NPC assembly and the interactive
  viewer). Neither depends on Mutagen or another game-record library; a host supplies the Data
  folder, archive access and logging through small interfaces (`IDataFolderProvider`,
  `IBsaArchiveProvider`, `IRenderLogger`, `IRenderSettings`).
- `SkyRenderInfo.Version` reads the assembly version, so hosts can check what they loaded.
- Pluggable offscreen scenes (`IOffscreenSceneBuilder`, `OffscreenRendererFactory`), rendering to
  PNG or raw BGRA32 pixels, with a built-in PNG encoder and no image-library dependency.
- Building blocks for a host's own scenes: `GlMeshFactory`, `NifMaterialBinder` with
  `MaterialBindOptions`, per-mesh `ModelTransform`, `ShadowBounds`, the `AssetCache` with public
  cache telemetry, host overlays (`IRenderOverlay` and the renderer's overlay primitives), and
  `GlMesh.HostData` for a host's own per-mesh data.
- DDS textures upload their authored mip chains compressed by default (see
  `DdsMipPolicy` and RENDERING_PIPELINE.md, "DDS upload policy"); `decoded` opts out.
- GLSL shaders are embedded in the assembly and also copied beside it, so a `PackageReference`
  needs no setup and a local build can hot-edit a shader.
- The packages carry the README, the licence text and the third-party notices. The character
  tier's build-time weavers (PropertyChanged.Fody, ReactiveUI.Fody) are private to its build and
  are not package dependencies.

### Character tier

- NPC assembly from host-resolved paths (`ResolvedNpcMeshPaths`): FaceGen heads and face tints,
  body parts, worn meshes with biped-slot occupancy (`MeshOverride`), replacement textures, and a
  skeleton.
- Worn pieces hide each other's dismember partitions per triangle, as the game does: a cuirass's
  own calf partition (38) is not drawn under boots that take slot 38 (`PartitionOcclusion`,
  `BuiltMesh.TrianglePartitionSlots`, `GlMesh.HiddenPartitionSlots`). Checked in game against an
  Imperial soldier in the light cuirass and boots.
- NPC portraits offscreen (`NpcOffscreenRendererFactory`, `NpcRenderRequest`, `CameraFraming`,
  `PrewarmAsync`).
- The interactive viewer view model `VM_CharacterViewer` with two WPF panels
  (`UC_CharacterViewerLightingPanel`, `UC_CharacterViewerRenderPanel`), lighting layouts and
  presets, and a whole-array mesh-deform hook (`IShapeDeformer`,
  `VM_CharacterViewer.ApplyShapeDeformer`).
- Characters use `RenderProfile.Character` (the studio rig, ACES tone map and bloom), so portraits
  keep their look while the scene defaults below change.

### World: terrain, water, grass and distant LOD (`SkyRender.World`)

- Terrain from LAND data: heights, normals, vertex colours and up to eight painted layers per
  quadrant with their normal maps, blended as the engine does. A null `TerrainQuadrant.Base` draws
  white; the game's default landscape texture is the host's fallback.
- Water surfaces following the engine's water shader: the reflection mixed over the lit body by
  `lerp(1, fresnel, distanceFactor)`, sky reflection (`WaterMaterial.ReflectsSky`) along the
  reflected ray from a host-supplied `SkyGradient`, depth fog and refraction weight
  (`WaterDepthFog`), per-pixel view-ray depth against a depth prepass
  (`WaterMaterial.PerPixelDepth`, on by default), and the water type's sun specular.
- Near-field grass: `TerrainTexture.Grasses` (the landscape texture's grass types),
  `GrassPlacer.Place` (GL-free, by the engine's placement rules with repeatable seeded positions),
  and `GlWorldFactory.CreateGrass`, one instanced mesh per grass type and model shape, shaded as the
  engine's grass (one directional light, the sun's plain colour, distance fade before the alpha
  test; receives sun shadows, casts none).
- Distant LOD: `DistantLodLoader.Load` reads a worldspace's terrain, object and tree LOD and its LOD
  water around a camera, cut away under the host's loaded cells; `GlWorldFactory.CreateDistantLod`
  uploads it. Terrain LOD has the engine's noise term and far depth bias, object LOD honours its
  vertex colours, tree LOD draws as crossed planes.
- `ReferencePlacement`: a placed reference's `ModelTransform` from its position, rotation and
  scale with the engine's rotation order, without the model's root-node transform.

### Materials

- Effect shaders (`BSEffectShaderProperty`): the engine's static effect shading, including the
  greyscale palette, base colour scale, falloff, soft depth fade, clamp, depth flags, lighting
  influence and alpha blending (`MaterialBindOptions.ShadeEffectShaders`, on by default).
- Billboards (`GlRenderer.Billboards`, on by default): shapes under an `NiBillboardNode` turn
  toward the camera each draw, per billboard mode.
- Projected materials (`GlMesh.HasProjectedMaterial`): the engine's single-pass projected-UV
  covering (snow on rock) evaluated per pixel against the normal-mapped normal.
- Environment maps looked up in the game's Z-up axes, scaled by the light reaching the surface,
  with glossiness as the mask on shapes without one.
- Tree foliage keeps its leaves: on `SLSF2_Tree_Anim` shapes the vertex alpha is the wind weight,
  not opacity. Glow maps and own-emit colours are applied by the binder.

### Lighting and scene defaults

- `RenderProfile`: `GlRenderer` defaults to `Scene`, which starts from
  `SceneEnvironment.VanillaClearDay` (the vanilla clear-day weather, its image space and the noon
  sun of the default climate): sky gradient, sun, ambient, distance fog and image space, one
  directional light with no fill light, no rim light and no daylight boost. `ApplyEnvironment`
  sets a host's own `SceneEnvironment`; `SkyGradient.FromSkyDome` and
  `SceneEnvironment.SunDirection` build one from a weather and a climate.
- Distance fog (`GlRenderer.Fog`, `DistanceFog`) in the engine's form and parameter packing.
- Image space (`GlRenderer.ImageSpace`, `ImageSpaceFinish`): the engine's HDR tone map and
  cinematic grade in place of the ACES finish.
- Point lights (`GlRenderer.PointLights`): up to 32, the engine's falloff, cube-map shadows for up
  to four.
- RENDERING_PIPELINE.md records each choice and the in-game comparisons behind it, including what
  is not yet matched (bloom, eye adaptation, particles).

### Samples

- `samples/SkyRender.Demo`: a minimal WPF viewer for one NIF with a log pane. It draws with the
  `Character` profile, which suits a single model; **Game daylight** switches to `Scene`.
- `samples/SkyRender.CellDemo`: a WPF viewer for any interior or exterior cell of the installed
  game (terrain, water, grass, weather or cell lighting, statics, effects, placed lights, optional
  distant LOD and neighbouring cells). It reads the game through Mutagen, a dependency of the
  sample only. Its 3D view fills its panel and follows the window's size.
- `samples/SkyRender.CharacterDemo`: a WPF viewer for any NPC of the installed game, drawn with
  their default outfit by the character tier, with a small Mutagen-backed `INpcMeshDataSource`.

### Breaking changes from CharacterViewer.Rendering 2.x

- Namespaces: core types are in `SkyRender` and `SkyRender.Offscreen`; NPC types, the viewer and
  its views are in `SkyRender.Character`, `SkyRender.Character.Offscreen` and
  `SkyRender.Character.Views`.
- Renamed: `CharacterViewerRendering.Version` to `SkyRenderInfo.Version`,
  `CharacterViewerLogGate` to `RenderLogGate`, `ICharacterViewerLogger` to `IRenderLogger`, the
  lighting layout, colour scheme and preset types to `LightingLayout`, `LightingColorScheme` and
  `LightingPresets`, the NPC gender enum to `NpcGender` (`ResolvedNpcMeshPaths.Gender`),
  `GlMesh.HiddenBySlotOccupancy` to `GlMesh.IsHiddenByHost`, and
  `GlRenderer.MeasurementLineSegment` to `OverlayLineSegment`. Slot data moved to `mesh.Npc()`
  (`NpcMeshInfo`, attached through `GlMesh.HostData`). The environment variables and the default
  extraction folder use the `SKYRENDER` / `SkyRenderCache` names; the old variable names are still
  read.
- `ICharacterViewerSettings` keeps its property names; its cache members moved to the base
  interface `IRenderSettings`.
- `VM_CharacterViewer`, `NpcSceneBuilder` and the NPC offscreen factory no longer take mesh
  deformer or morph-file parser arguments; shape deformation is the host's, through
  `IShapeDeformer`. The NPC factory is `NpcOffscreenRendererFactory.Create(previewCache, assets,
  settings, logGate, logger)`.
- `OffscreenRenderRequest` holds only generic settings; NPC renders use `NpcRenderRequest`, which
  carries the mesh paths, overrides, camera framing, `BeforeDraw` and the character tuning
  toggles. `Morphs` / `MorphWeight` are removed.
- Morph-file parsing, mesh deformation and measurement overlays are no longer part of the
  library; hosts implement them on `IShapeDeformer` and `IRenderOverlay`.
- `new GlRenderer()` now draws with the `Scene` profile. A host that relied on the old studio
  look passes `RenderProfile.Character`.

### Fixes

- `VM_CharacterViewer`: when the previous NPC's scene finished uploading while the next NPC was
  still loading, that commit drained the overrides queued for the next NPC (its outfit, texture
  overrides, a shape deformation) into the previous scene, where they were lost with it, and
  dropped the rebuild gate early. Each load now carries a generation; a superseded commit leaves
  the queues and the gate to the newer load, so overrides go in with the scene they were queued
  for. `SceneCommitted` still fires for the superseded scene (`CurrentLoadedIdentityKey` names it).
