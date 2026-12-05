# SkyRender docket

Open work worth doing, with how to prove it before changing code. Close an item by moving it to
the CHANGELOG entry that ships it.

Items marked *lead* came from houseCARL's notes on two outside tools, Terrain Inspector 2.1 and
SkyInspector 1.10.19b (handoff `houseCARL/_claude/Handoffs/Tasks/2026-11-16-skyrender-leads-from-outside-tools.md`;
the lead number is in brackets). Those tools have no licence, so take only the fact. Check every
fact against the game or a trusted source (Community Shaders, NifSkope, nif.xml) before acting on
it; the tool's word is not enough.

## Correctness

### 1. Apply vertex colours only when SLSF2_Vertex_Colors is set *(lead 1)*
- **Now:** `NifMeshBuilder` sets `HasVertexColors` whenever the shape carries colour data
  (`Nif/NifMeshBuilder.cs` ~1888). `SLSF2_VertexColors` (bit 5) is declared at line 470 but never
  read. The lighting shader multiplies the colours in, and the effect path copies the same flag
  (`NifMaterialBinder.ApplyEffectMaterial`).
- **Claim:** the engine ignores colour data when the flag is clear. Some fur meshes store other
  data in that channel and come out rainbow-coloured.
- **Test:** scan the corpus with `tools/NifSnapshot` for lighting and effect shapes that have
  colours but the flag clear. Render the worst one against in-game or NifSkope. Check that the
  same flag gates effect shapes too (Community Shaders' effect shader), and that the Tree_Anim
  alpha path still gets its wind weights when the flag is clear.
- **Worth:** high, and the fix is a few lines. Any mesh in this state renders wrong colours
  today.

### 2. Slot 2 on non-glow shapes is the rim/back-light mask *(lead 2)*
- **Now:** slot 2 is bound only as a skin map (shader types 4/5) or a glow map (SLSF2_Glow_Map +
  Own_Emit). For any other shape it is ignored. Rim lighting (`basic.frag` ~1292) has no mask.
  The glow gate does not check shader type 2.
- **Claim:** slot 2 is a glow map only for shader type 2 with Glow_Map. Otherwise it masks rim
  and back lighting.
- **Test:** read Community Shaders `Lighting.hlsl` for the RIM_LIGHTING / BACK_LIGHTING sampling.
  This also settles the conflict with our slot-7 back-light reading (`NifMaterialBinder` line
  ~152). Then render one vanilla creature or armour with Rim_Lighting and a slot-2 texture.
- **Worth:** medium-low. Rim light is subtle, but an unmasked rim over-brightens edges.

### 3. NiSwitchNode / NiLODNode: draw only the active child *(lead 11)*
- **Now:** `NifAccess.Shapes` returns every shape in block order, so every child of a switch or
  LOD node is drawn.
- **Test:** count NiSwitchNode and NiLODNode in vanilla meshes (NifSnapshot or a block-type scan).
  Render one that has them and look for overlapping duplicates. Confirm the active-index field in
  nif.xml (NiSwitchNode Index; for NiLODNode, the first LOD level).
- **Worth:** medium where such nodes occur (the doubled geometry is easy to see), and nothing
  elsewhere. Do the scan first.

### 4. Distance fog when far ≤ near *(lead 19, the renderer's part)*
- **Now:** `GlRenderer` and `DistanceFog.Amount` clamp the range to 1e-3. With far ≤ near,
  everything past `near` gets full fog.
- **Claim:** no fog when far ≤ near. In the engine's own form, a negative range saturates to 0
  past `near`, which agrees.
- **Test:** a `DistanceFogTests` case for far < near, plus one interior whose lighting template
  has far ≤ near, compared in-game.
- **Worth:** small, cheap and contained. It prevents a fully fogged frame from bad or zero data.

### 5. Terrain: more than 8 layers per quadrant; vertex-colour form *(lead 17)*
- **Now:** `TerrainQuadrant.MaxLayers = 8`; later layers are dropped (`GlWorldFactory` ~117). The
  "over" chain, per-quadrant base and 17×17 per-quadrant opacity already match the lead. Vertex
  colour is divided by its brightest channel (`TerrainCell.Colors` doc); the lead says it
  multiplies.
- **Test:** a host-side count of layers per quadrant over Skyrim.esm LAND records (the lead says
  "up to 19" per cell; per-quadrant counts are what matter). If some quadrants exceed 8, render
  one and look for the missing paint. Settle the vertex-colour form with one in-game comparison
  of a strongly tinted VCLR cell.
- **Worth:** depends on the count; raising the cap costs texture units, or a second pass. The
  vertex-colour question is one screenshot.
- *Already checked:* texture repeat stays at 12 per **quadrant** (in-game comparison, recorded in
  `TerrainBuildOptions.TextureRepeat`). The lead's "12 per cell" does not override it.

### 6. Multilayer Parallax (shader type 11) *(lead 3)*
- **Now:** not modelled. Env-map mask fallback (slot 5 → specular → normal alpha) is already
  done.
- **Test:** list type-11 shapes in the corpus; read the inner-layer terms in Community Shaders.
- **Worth:** low. The type is rare (some ice and armour).

### 7. Light at the model's AttachLight node *(lead 14)*
- **Now:** `PointLight` positions come from the host; SkyRender exposes no way to find
  `AttachLight` in a light's model.
- **Change:** a small `NifAccess`/`ReferencePlacement` helper that returns the node's offset, for
  the host to apply.
- **Test:** a torch sconce or candle in-game against a render, light placed with and without the
  offset.
- **Worth:** low-medium. Point-light pools shift by the node's offset, often tens of units.

## Performance

### 8. Dense-scene draw-call reduction — Phase 1 shipped, Phase 2 in progress
- **Shipped (2026-12-04, see CHANGELOG "Unreleased" and `RENDERING_PIPELINE.md` Part 7):** the
  CPU-side half of the dense-scene fix, decided after measuring a dense interior (Alftand01:
  4,447 meshes, 63 lights) at ~3 fps. Every pass submitted every mesh every frame; point-light
  shadows alone cost 4 lights × 6 faces × 4,447 meshes ≈ 107,000 draw calls. Phase 1 adds
  per-mesh bounding spheres, frustum culling in the main passes / depth prepass / shadow passes,
  point-shadow caster scoping to each light's radius, per-location uniform caching, per-unit
  texture-bind caching, diffuse-texture draw ordering, dirty-flagged shadow maps and per-pass
  draw-call counters. MonoGame was disqualified (GL 3.3/DX11 ceiling, HLSL re-port of the
  validated GLSL, no Avalonia embedding); a Silk.NET Vulkan rewrite stays the fallback if
  Phase 2 misses its targets — the framework-independent data layer (Nif/Assets/World) survives
  any later port.
- **Shipped (Phase 2 groundwork, 2026-12-04):** `GlGeometryPool` — one VAO/VBO/IBO for every
  plain mesh, adopted at `AddMesh` (one-time readback), indices rebased so draws need no
  base-vertex on GL 3.3. Thousands of buffer objects become ranges in two buffers and each pass
  binds one VAO. Plus `GlCapabilities`, the version/extension probe the 4.3+/4.4+ paths gate on.
- **Fixed (2026-12-04):** pool VBO capacities are powers of two, never multiples of the
  18-float stride, so the first mesh past every growth boundary started mid-vertex and its
  indices were rebased by the truncated `offset/18` — shifted-by-17-floats geometry, "small
  distorted meshes and missing objects away from the spawn view" (3,226 of Alftand01's 4,447
  meshes; the spawn view happened to show only aligned ones, which made the regression look
  position-dependent). Capacities are now stride-aligned and `Allocate` rejects unaligned
  vertex data. Verified: 24-position sweep on Alftand01, pooled build pixel-identical to the
  Phase 1 build at every position (0.000% diff), cull vs no-cull identical.
- **Shipped (Phase 2, 2026-12-05):** multi-draw indirect per material batch on top of the pool
  (GL 4.3+; see `docs/RENDERING_PIPELINE.md` "Multi-draw indirect batching"). Riverwood 3×3+LOD:
  3,289 draws in 171 batches, render CPU ~14 → ~5 ms on the same 4.6 context. Per-mesh path
  stays as the fallback (`--no-mdi` in CellDemo). Findings recorded along the way:
  - NVIDIA rejects `gl_DrawID`/`gl_BaseInstance` under `#version 330` even with the extension
    directives — the MDI variant compiles as `#version 460 core` (4.6) or `#version 430 core` +
    extensions (4.3).
  - NVIDIA does not refresh `gl_BaseInstance` per command inside a `glMultiDrawElementsIndirect`
    call; the per-draw matrix index is `u_batchFirst + gl_DrawID` instead.
  - `GlShaderProgram.Set*` applied uniforms to whatever program was bound; with the per-mesh and
    MDI programs alive this pushed uniforms to the wrong program (NVIDIA surfaced it as
    `GL_INVALID_OPERATION` "Wrong component type or count" during Initialize, which read like a
    vertex-attrib problem). Every setter now binds its own program first.
  - Parity: 0.0000% vs the per-mesh path at unambiguous depth; at ~11k-unit view distances ~1%
    of pixels differ on depth-quantized coincident alpha-tested surfaces (LEQUAL + draw
    reordering — same class as the Phase 1 texture sort's reordering vs NIF order).
- **Shipped (Phase 2, 2026-12-05):** distant-LOD block builds run in parallel
  (`DistantLodLoader.Load`). The 569 block builds of a Riverwood 3×3+LOD load were strictly
  sequential (BSA extract + parse + mesh build per block, 3–30 ms each, ~3.6 s total); they are
  independent and GL-free, and the asset resolver is thread-safe (per-file extraction locks,
  Mutagen opens a fresh archive stream per read), so they now build on the worker pool and
  merge in block order. LOD phase 3.9 s → 0.76 s; Riverwood load 12.4–14.8 s → ~9 s. Rendered
  output pixel-identical to the sequential build (0.0000%).
- **Shipped (Phase 2, 2026-12-05):** PBO-staged asynchronous texture uploads
  (`Gl/GlPixelTransferRing.cs`; see `docs/RENDERING_PIPELINE.md` "Asynchronous texture
  uploads"). Fence-recycled pixel-unpack ring; the compressed path's per-mip
  `GetTexLevelParameter` sync now runs only for a format's first upload. Upload phase
  ~10% faster on Riverwood (interleaved A/B); rendered output pixel-identical. The upload
  phase's remaining cost is driver-side mipmap generation/format handling and mesh uploads;
  the bigger remaining load-time win is overlapping the 6–9 s read/decode phase with uploads.
- **Open (Phase 2):** bindless textures (4.4+), persistent-mapped per-frame buffers,
  compute-based culling feeding MDI, read/decode–upload overlap (threading). The Phase 1
  per-mesh path stays as the fallback. Targets: dense exterior (3×3 Riverwood + LOD) ≥ 60 fps,
  cell load time measurably down. Compatibility rule: every fast path is runtime-gated per
  feature (version AND extension flags via `GlCapabilities`) and must render pixel-identical
  to the GL 3.3 fallback — a 4.3 card gets MDI but not bindless; older cards keep today's
  path.
- **Observed (2026-12-05, unresolved):** run-to-run lighting nondeterminism at some Alftand01
  cameras: the same build flips between a fully-lit state and a state where large areas render
  pure black (unlit — point-light contribution missing), ~93% of pixels differing. Both the
  Phase 1 and Phase 2 builds flip together, so it is not a regression of the pool work; it does
  not reproduce reliably (8/8 later runs lit) and did not correlate with launch method
  (shell vs subprocess). Suspect the shadow dirty-flag/settle-frame interaction or an
  uninitialized shadow-map sampling path. Revisit with fresh evidence if it reappears during
  MDI validation (which does many back-to-back renders).
- **Test:** `CullingParityTests` (offscreen pixel parity, shadow dirty flags, point-light
  scoping), `FrustumTests` (GL-free math) and `GlGeometryPoolTests` (pool allocation/rebase/
  growth, capability parsing) ship with the work; the offscreen render suite doubles as
  pixel-parity validation of the pooled draw path. For the MDI milestone, validate on CellDemo
  with a dense cell: counters before/after, target ≥ 60 fps + visual parity.

### 9. Optional texture-size cap that reads only the mips it needs *(lead 25)*
- **Now:** there is no resolution cap. Uploads take the full chain from level 0. `DdsMipPolicy`
  only decides whether authored mips are used. Lead 24 (upload blocks as they are) is already the
  default; see "Lead verdicts" below.
- **Sizes (2026-11-27, headers of the 887 2D DDS a Riverwood 3 x 3 + LOD load extracted,
  `%TEMP%\SkyRender.CellDemo\extracted`; that load reported 890 textures):** 568 are BC and
  hold 518 MiB of blocks with their authored mips; 316 are uncompressed terrain LOD tiles
  (135 MiB as RGBA8). The same BC set decoded to RGBA8 with a full chain would be 2,343 MiB on the
  GPU, plus 1,757 MiB of level-0 BGRA in `AssetCache`'s pixel LRU if its budget allows. With a cap
  the BC blocks become 390 MiB at 2048, 232 MiB at 1024 and 86 MiB at 512; bytes read from disk
  drop by the same amount. 63 textures are 2048 or larger and carry most of the saving.
- **Measured (2026-11-27, one run per case under an exclusive machine hold, CellDemo 1280 x 720,
  `C:\hc-runs\2026-11-27-skyrender-texmem\out`):**

  | Case | Texture bytes uploaded | Texture read+parse / upload / decode | Upload stage | Load | Peak private |
  | --- | --- | --- | --- | --- | --- |
  | Bannered Mare, default | 259 + 11 MiB | 111 / 348 / 64 ms | 2.2 s | 3.9 s | 1,916 MiB |
  | Bannered Mare, `decoded` | 1,270 MiB | — / 874 / 1,887 ms | 4.8 s | 6.0 s | 4,191 MiB |
  | Whiterun 5,-2 3 x 3, default | 516 + 15 MiB | 223 / 651 / 34 ms | 4.0 s | 6.0 s | 2,706 MiB |
  | Whiterun 5,-2 3 x 3, `decoded` | 2,560 MiB | — / 1,288 / 3,319 ms | 7.3 s | 9.3 s | 7,566 MiB |

  So the default route uses about 5x less texture memory, 2.2 to 2.8x less peak private memory
  and 1.5x shorter loads than decoding. Each case ran once, in table order, so the first carries
  any cold-cache cost; the memory figures do not depend on that. This is CellDemo only; what
  viewprobe saves is for SkyWright to measure (handoff
  `SkyWright/_claude/Handoffs/Tasks/2026-11-27-skywright-compressed-texture-adoption.md`).
- **Change:** a cap setting; `CompressedDds.ReadCore` seeks past the levels above it, both when
  reading and when uploading (level 0 becomes the first kept level).
- **Test:** `TextureUploadDiagnostic` bytes read and upload time, process peak private bytes and
  `GL_NVX_gpu_memory_info` for the Riverwood load above and a 50-NPC prewarm, capped against
  uncapped, plus pixel comparison of 750 px portraits (should be near-identical) and of one
  CellDemo still at 1280 x 720.
- **Worth:** medium: about 25 % less texture memory and read at 2048, 55 % at 1024, for one cell.
  Small next to lead 24, which the default route already has. A new setting, so default off.

### 9a. Read compressed DDS off the GL thread *(lead 26, adapted)*
- **Now:** `GlTextureManager.LoadTexture` calls `AssetCache.ReadCompressedDds` on the GL thread,
  so each texture's file read and header parse happen in the upload slice. CellDemo's worker only
  resolves and extracts the paths. The Riverwood load above spent 4,785 ms in its upload stage
  for 890 textures (`celldemo.log`, 2026-11-23), against 4,445 ms to find them.
- **Change:** let a host prepare `CompressedDds` payloads on a worker and hand them to the
  manager, which only calls `CompressedTexImage2D`. Bound the queue by bytes so a large cell does
  not hold all its blocks in RAM at once.
- **Measured (2026-11-27, table in item 9):** in the Whiterun 3 x 3 load, texture read+parse took
  223 ms and texture upload 651 ms of a 3,970 ms upload stage; in the Bannered Mare, 111 and
  348 ms of 2,219 ms. Textures are about a fifth of the stage, so the rest (meshes, grass, the
  per-frame slicing) is not attributed: the stage timer counts elapsed time across frame slices,
  so it includes the time between slices as well as mesh and grass uploads.
- **Worth:** low: moving the read saves about 0.1 to 0.2 s a cell. Parked; no CellDemo work
  before SkyWright's release (Piranha, 2026-11-27).

### 9b. Upload uncompressed DDS without Pfim
- **Now:** an uncompressed DDS (316 of the Riverwood load's textures, all terrain LOD tiles)
  takes the decoded route: Pfim, a BGRA copy kept in the pixel LRU, and generated mips.
- **Change:** upload B8G8R8A8 / B8G8R8X8 payloads and their authored mips directly, like the
  block route, and skip the LRU copy.
- **Test:** the same Riverwood load: upload time and private bytes before and after; pixel
  comparison of a `--lod` still.
- **Worth:** small to medium: about 100 MiB of RAM and the decode time for LOD-heavy views.

## Map tiles

From houseCARL's handoff `houseCARL/_claude/Handoffs/Tasks/2026-11-19-skyrender-top-down-map-tiles.md`.
Its needs 1, 3, 4 and 6 are built (CHANGELOG 4.0.0, "Top-down map tiles"); need 2 is met only by
the camera's ceiling. What is left:

### 10. Level of detail by scale *(handoff need 5)*
- **Now:** a tile draws full meshes whatever its scale. At a whole-hold view a tile covers
  hundreds of cells, which is too much to load.
- **Change:** a host-facing way to build a tile's scene from the game's LOD (`DistantLodLoader`
  already reads terrain, object, tree and water LOD) with no loaded cells cut out of it.
- **Test:** one Whiterun-hold tile at 256 units a pixel from LOD against the same from full cells:
  time, and whether roads and roofs still read.
- **Worth:** high for the Workbench: it decides whether a zoomed-out map can be textured at all.

### 11. Draw only what the tile's rectangle holds
- **Now:** `GlRenderer` draws every mesh for every frame. A 512 px tile over 4 of 9 loaded cells
  drew in 15 ms against 4 ms with only its own 4 cells loaded.
- **Change:** skip meshes whose bounds lie outside an orthographic camera's box (the bounds are
  not kept on `GlMesh` today).
- **Test:** `RenderTimings.DrawMs` for one tile inside a 5 x 5 cell scene, with and without.
- **Worth:** medium, and only once hosts keep large scenes loaded.

### 12. A height cut that closes what it cuts *(handoff need 2)*
- **Now:** `TopDownCamera`'s ceiling is the near plane: geometry it passes through is left open
  and its inside shows.
- **Test:** a town under an overhang, ceiling set below the overhang; look for open shells.
- **Worth:** unknown until a real case is tried. The plain ceiling may be enough.

### 13. A faster PNG for tiles
- **Now:** a warm 512 px tile is about 6 ms as BGRA32 and 29 ms as PNG: `PngWriter` compresses at
  `CompressionLevel.Optimal`.
- **Change:** a request setting for the compression level, or `Fastest` for RGBA output.
- **Worth:** small. A host that caches tiles on disk pays it once; one that shows them takes BGRA32.

## Live view host

From houseCARL's handoff `houseCARL/_claude/Handoffs/Tasks/2026-11-19-skyrender-view-host-benchmark.md`.
`SkyRender.Wpf`'s `SkyRenderView` is built and CellDemo runs on it (CHANGELOG 4.0.0, "Live view
host"); the measurements, on a slow and on a healthy compositor, are in
`artifacts/fps/host-bench/RESULT.md`. What is left:

### 14. UI-thread stalls and an orbit hitch in CellDemo's frame logs
- **Now:** on a healthy compositor, 9 of 8,605 native frames waited 16 to 184 ms for the UI
  thread (`queued_ms`) in a scene that draws in 0.1 ms, and most runs of either host show one
  55 to 65 ms interval in the orbit step. Neither is the pacer; neither is explained.
- **Test:** log with the demo's log pane, readout and status text switched off in turn; then the
  same view in an otherwise empty window.
- **Worth:** medium. They are the largest late frames left, and a consumer copying the demo
  would copy their cause.

### 15. Why this machine's compositor goes slow
- **Now:** unexplained. It was slow for the Workbench's stage 2 (2026-11-14: WPF tick 15.5 ms,
  31 ms with a child window, 140 ms with `GLWpfControl` drawing) and for the 2026-11-19 host
  matrix; it was healthy for the Workbench's and the demo's frame logs earlier on 2026-11-19. Every
  slow figure is a whole number of 15.6 ms system timer ticks, so the compositor is on a timer,
  not the display's vertical blank. Candidates not tested: the display asleep, the session locked
  or remote, a driver setting.
- **Test:** `CompositorTiming.MeasureCompositionMs()` with the display on and someone at the
  machine, then with the display asleep, then over a remote session.
- **Worth:** medium. The default host no longer depends on the answer; `WpfTexture` and any
  `GLWpfControl` still do.

### 16. The other samples and the character viewer on `SkyRenderView`
- **Now:** `SkyRender.Demo` and `SkyRender.Character`'s viewer (`UC_CharacterViewer`) host a
  `GLWpfControl` themselves, with WPF's frame tick and no readout or log.
- **Change:** move both onto `SkyRenderView`. The character viewer may need `WpfTexture` if it
  draws WPF content over the view; check before choosing.
- **Worth:** medium. NPC2 and SynthEBD ride on the character viewer, and it is the view most
  people see.

### 17. Conditions not reached
- A display faster than 60 Hz; a second machine; a laptop with two graphics adapters; a remote
  desktop session; a real mouse and keyboard (the bench posts window messages, which skip the
  system's own input queue and its coalescing of mouse moves).
- **Test:** the same `matrix.sh` on each, plus one run by hand with the frame log on.

## CellDemo host

The library leaves record reading to hosts; these are gaps in the sample host, which viewprobe and
the Workbench copy.

### 18. Off-by-default lights *(lead 20)*
- **Now:** `CellWalk` adds every LIGH reference with a radius and fade (`CellWalk.cs` ~602). It
  reads the negative and shadow flags, not whether the light starts off.
- **Test:** find the LIGH flag for "off by default" in Mutagen's `Light.Flag` and UESP, count
  Skyrim.esm lights that set it, and compare one such interior with the game.
- **Worth:** small; a light that is off in game shows as a lit pool.

### 19. Alternate textures on placed objects *(lead 16)*
- **Now:** `CellWalk` ignores a base object's MODS, so a static with alternate textures draws
  its NIF's own. SkyRender.Character has `AlternateTextureMatching` for actors.
- **Test:** count Skyrim.esm STAT/ACTI/FURN records with alternate textures; render one cell
  that places several.
- **Worth:** low-medium, depending on the count. The lead's grouping bug does not apply until
  this exists; when it does, key meshes by (model, alternate-texture set).

## Lead verdicts (2026-11-27)

Every lead in the handoff, checked against the source at `5250674`. *Docket* means an item above.

| Lead | Verdict | Where |
| --- | --- | --- |
| 1 vertex colours gated on SLSF2 | not done | docket 1 |
| 2 slot-2 glow vs rim mask | not done (glow gate lacks type 2) | docket 2 |
| 3 env map, MLP | done (mask fallback); MLP not done | `basic.frag` ~1459; docket 6 |
| 4 model-space normals, alpha mask | done | `NifMeshBuilder` `SLSF1_ModelSpaceNormals`; `basic.frag` ~1267 |
| 5 palette clamp, no mips | done for effect palettes (clamped, `textureLod` 0) | `basic.frag` `effectPalette` |
| 6 UV scale/offset | done, both shaders | `NifMaterialBinder` ~183; `GlRenderer` ~3399 |
| 7 soft falloff depth | done | `NifMaterialBinder.ApplyEffectMaterial` |
| 8 flame UV controllers | not done, parked (stills are static) | Parked |
| 9 fxglowENB black | unverified, parked | Parked |
| 10 root transform ignored | done | `ReferencePlacement.ReadRootTransform` |
| 11 NiSwitchNode / NiLODNode | not done | docket 3 |
| 12 NiTriShapeData order, strips | moot: Nifly reads it | `NifAccess` |
| 13 skin bind | done differently: bone world × inverse bind, cached, mesh-NIF bone fallback, checked on the NPC corpus | RENDERING_PIPELINE "Skinning"; CHARACTER_PIPELINE ~114 |
| 14 AttachLight | not done | docket 7 |
| 15 static collection parts | not applicable as far as checked: CellDemo reads no SCOL; Skyrim SE ships few or none. Revisit if a mod needs it | — |
| 16 MODS draw groups | not done (MODS ignored for placed objects) | docket 19 |
| 17 terrain layers, vertex colour | over-chain and per-quadrant base done; 8-layer cap and VCLR form open | docket 5 |
| 18 repeat 12 per cell | done differently: 12 per quadrant, checked in game | `TerrainBuildOptions.TextureRepeat` |
| 19 interior template, int32 rotation, fog | template and per-field inherit done in CellDemo via Mutagen (typed fields, so no byte offsets); far ≤ near open | `CellWalk` ~543; docket 4 |
| 20 LIGH falloff, flags, XRDS | falloff 1 − (d/r)², negative, XRDS done; off-by-default open; flicker/pulse not for stills | `basic.frag` ~48; `CellWalk` ~602; docket 18 |
| 21 water chain, DNAM | cell → worldspace done; then a built-in default colour, not DefaultWater; placed water activators not checked | `CellWalk` ~379 |
| 22 still weather | done differently: region weather by chance, then climate by chance, then SkyrimClear | `CellWalk` ~449 |
| 23 particles | not done, parked (particle systems dropped) | Parked |
| 24 upload BC as is | **done**, default since 2026-10-25: BC1–5 and BC7 with authored mips | `GlCompressedTexture`; RENDERING_PIPELINE "DDS upload policy" |
| 25 read only needed mips | not done | docket 9 |
| 26 BSA extraction cost | partly: extraction on a worker, served from memory since 3.1.0; DDS read still on the GL thread | docket 9a |
| 27 shadow update rate | not done; proposed as a cache key, not a timer | docket 8 |
| 28 particle budgets | not done, parked with 23 | Parked |
| 29 refuted guesses | noted; nothing to do | — |

## Parked

- **Particle systems** *(leads 23, 28)*: `NifAccess.Shapes` drops `NiParticleSystem` entirely.
  Drawing them (alpha from NiAlphaProperty, atlas frames from Subtexture Offsets, then culling
  and budgets) is a feature of its own. Revisit if fire and smoke matter for stills.
- **UV / effect controllers** *(lead 8)*: the effect path is static by design (`basic.frag` ~639).
  It matters only for animation.
- **Missing effect source texture** *(lead 9)*: confirm what `u_effectHasTexture = false` draws.
  It should not be a visible white or glow quad where the game shows nothing.
