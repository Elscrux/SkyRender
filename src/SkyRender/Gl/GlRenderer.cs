using System;
using System.Collections.Generic;
using System.IO;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;

namespace SkyRender;

/// <summary>
/// Which half-space of the section-clip plane gets thrown away. "Front" and "Back"
/// are relative to the camera at the moment the user armed the clip, not to the
/// model's own facing.
/// </summary>
public enum ClipPlaneMode
{
    /// <summary>No clipping; the whole model draws.</summary>
    None = 0,
    /// <summary>Discard everything BETWEEN the camera and the plane, so the plane
    /// becomes the nearest visible surface (cut away the near side to look inside the model).</summary>
    Front = 1,
    /// <summary>Discard everything BEYOND the plane, keeping only what sits between
    /// the camera and it (isolate the near surface from the far side of the model).</summary>
    Back = 2,
}

/// <summary>
/// Core OpenGL renderer: draws NIF meshes (a single model, a character, or a whole scene of
/// placed objects). Manages the shader program,
/// draws all meshes with proper material uniforms, and handles lighting.
/// </summary>
public class GlRenderer : IDisposable
{
    private GlShaderProgram? _shader;
    private GlShaderProgram? _debugShader;
    private GlShaderProgram? _wireframeShader;
    private GlShaderProgram? _outlineShader;
    private GlShaderProgram? _outlineCompositeShader;
    private GlShaderProgram? _cutoutTintShader;
    private GlShaderProgram? _skyShader;
    private GlShaderProgram? _skyCompositeShader;
    private GlShaderProgram? _skyCloudShader;
    private GlShaderProgram? _skyCardShader;
    private GlShaderProgram? _shadowShader;
    private int _debugVao;

    // Shadow-mapping resources (since 2.5.10). Created
    // lazily on first Render() with EnableShadows=true so hosts that don't
    // opt in pay zero GPU memory cost. The depth texture is sampled by
    // basic.frag's sampler2DShadow with hardware-accelerated bilinear PCF
    // plus a 3x3 manual kernel for soft penumbra.
    private const int ShadowMapSize = 2048;
    private int _shadowFbo = -1;
    private int _shadowDepthTex = -1;
    // Point-light shadow cube maps (PointLight.CastsShadow): one depth cube-map array, a layer per
    // shadowed light, rendered face by face through _pointShadowFbo. Created lazily.
    private int _pointShadowFbo = -1;
    private int _pointShadowTex = -1;
    private const int PointShadowSize = 1024;
    private const int PointShadowUnit = 22;
    // The distant-LOD loaded-cell texture (SetLodLoadedCells), sampled by the vertex shaders.
    private const int LodCellUnit = 23;
    private const float PointShadowNear = 1f;
    private Matrix4 _lightViewProj = Matrix4.Identity;

    // SSAO resources (since 2.5.11). The pipeline:
    //   1. Depth + normal prepass: render opaque + alpha-test geometry
    //      with _depthOnlyShader. Writes depth to _depthPrepassDepthTex
    //      and view-space normals (encoded *0.5+0.5 into RGB8) to
    //      _depthPrepassNormalTex. The normal G-buffer is what avoids
    //      faceting - reconstructing the normal via cross(dFdx, dFdy)
    //      yields a flat per-triangle normal and the triangulation
    //      pops on smooth surfaces.
    //   2. SSAO compute: full-screen quad reads _depthPrepassDepthTex +
    //      _depthPrepassNormalTex + _ssaoNoiseTex, computes per-pixel
    //      hemispheric occlusion with _ssaoSampleKernel, writes a
    //      single-channel R8 result into _ssaoFbo's color texture.
    //   3. SSAO blur: averages a 4x4 neighborhood to cancel the noise
    //      tile period, writes to _ssaoBlurTex.
    //   4. Main pass: basic.frag samples _ssaoBlurTex via u_ssaoMap and
    //      multiplies into the diffuse + SSS terms.
    // FBOs are sized to the current viewport and re-created when the
    // viewport size changes (matches the host's MSAA FBO lifecycle).
    private GlShaderProgram? _depthOnlyShader;
    private GlShaderProgram? _ssaoShader;
    private GlShaderProgram? _ssaoBlurShader;
    private int _depthPrepassFbo = -1;
    private int _depthPrepassDepthTex = -1;
    private int _depthPrepassNormalTex = -1;
    private int _ssaoFbo = -1;
    private int _ssaoTex = -1;
    private int _ssaoBlurFbo = -1;
    private int _ssaoBlurTex = -1;
    private int _ssaoNoiseTex = -1;
    private int _ssaoFullscreenVao = -1;
    private (int Width, int Height) _ssaoFboSize;
    private Vector3[]? _ssaoSampleKernel;
    private const int SsaoKernelSize = 16;
    private const int SsaoNoiseSize = 4;

    // Bloom post-process (on by default; gated on EnableBloom + tone-mapping).
    // _bloomSceneTex receives the resolved scene color (MSAA-blit from the
    // bound draw FBO); A/B are full-res Rgba8 ping-pong targets for the
    // bright-pass + separable Gaussian. Reuses _ssaoFullscreenVao + the
    // fullscreen.vert oversized-triangle. All lifecycle mirrors the SSAO FBOs.
    private GlShaderProgram? _bloomShader;
    private int _bloomSceneFbo = -1;
    private int _bloomSceneTex = -1;
    private int _bloomFboA = -1;
    private int _bloomTexA = -1;
    private int _bloomFboB = -1;
    private int _bloomTexB = -1;
    private (int Width, int Height) _bloomFboSize;
    // Bright-pass shape (hardcoded; the host exposes the composite intensity
    // via the BloomIntensity property).
    private const float BloomThreshold = 0.55f;
    private const float BloomSoftKnee = 0.35f;
    private int _debugVbo;

    // Vertex-colour overlay pass. A batched, single-upload/single-draw overlay
    // primitive parallel to the solid triangles, but with a per-vertex color
    // attribute (location 2) so each vertex carries its own colour. Uses its own VAO (9-float stride:
    // pos.xyz + normal.xyz + color.rgb) and an unlit shader. See DrawOverlayVertexColorTriangles.
    private GlShaderProgram? _vertexColorShader;
    private int _vertexColorVao;
    private int _vertexColorVbo;

    private readonly List<GlMesh> _meshes = new();

    // Shared VAO/VBO/IBO for plain meshes (GlGeometryPool): one bind per pass
    // instead of one per mesh. Created in Initialize; plain meshes are adopted
    // into it at AddMesh time. Null before Initialize.
    private GlGeometryPool? _geometryPool;

    // Scratch list for the alpha-blend pass: the blended subset of _meshes —
    // non-decals sorted back-to-front each frame, then decals in NIF block
    // order. Reused to avoid per-frame allocation.
    private readonly List<GlMesh> _blendDrawList = new();

    // Phase 1 perf: per-frame culled draw lists. _visibleMain keeps NIF block
    // order (the alpha-blend pass's decal layering depends on it); _visibleSorted
    // is the same set ordered by diffuse texture for the opaque/alpha-test
    // passes, so consecutive meshes share texture binds. _shadowCandidates holds
    // the meshes scoped to one point light's radius before its six face passes.
    private readonly List<GlMesh> _visibleMain = new();
    private readonly List<GlMesh> _visibleSorted = new();
    private readonly List<GlMesh> _shadowCandidates = new();
    // Bumped by AddMesh/RemoveMesh/ClearMeshes; part of the shadow-map dirty signature.
    private int _meshListVersion;

    // Last texture bound per texture unit (0..31), with a target tag so a 2D bind
    // never satisfies a cubemap slot. Reset at the top of every Render(): texture
    // creation outside the draw loops (material binder, FBO setup) can rebind
    // units behind this cache's back, and within-frame reuse is where the win is
    // anyway (15 binds per mesh per pass -> one per unique texture per unit).
    private const int TextureBindCacheUnits = 32;
    private readonly int[] _lastBoundTex = new int[TextureBindCacheUnits];
    // 0 = untracked, 1 = Texture2D, 2 = TextureCubeMap, 3 = TextureCubeMapArray.
    private readonly byte[] _lastBoundTarget = new byte[TextureBindCacheUnits];

    // Water with GlMesh.WaterSceneDepth reads the opaque scene's depth (the SSAO depth prepass,
    // run for it when ambient occlusion is off). True while that texture is bound for this frame.
    private bool _waterDepthBound;
    private void BindTexture(int unit, TextureTarget target, int texture)
    {
        byte tag = target switch
        {
            TextureTarget.Texture2D => 1,
            TextureTarget.TextureCubeMap => 2,
            TextureTarget.TextureCubeMapArray => 3,
            _ => 0,
        };
        if (tag != 0 && unit < TextureBindCacheUnits
            && _lastBoundTarget[unit] == tag && _lastBoundTex[unit] == texture) return;
        GL.ActiveTexture(TextureUnit.Texture0 + unit);
        GL.BindTexture(target, texture);
        if (tag != 0 && unit < TextureBindCacheUnits)
        {
            _lastBoundTarget[unit] = tag;
            _lastBoundTex[unit] = texture;
        }
    }

    private void BindTexture2D(int unit, int texture) => BindTexture(unit, TextureTarget.Texture2D, texture);

    // Currently bound VAO, tracked so a run of pooled meshes costs one bind per
    // pass instead of one per mesh. Reset at the top of Render(); GlMesh and the
    // geometry pool bind VAOs directly outside the tracked region (frame-start
    // partition updates, adoption), which the reset covers.
    private int _currentVao = -1;

    private void BindVao(int vao)
    {
        if (_currentVao == vao) return;
        GL.BindVertexArray(vao);
        _currentVao = vao;
    }

    private void BindMeshVao(GlMesh mesh)
    {
        if (mesh.IsPooled) BindVao(_geometryPool!.Vao);
        else BindVao(mesh.Vao);
    }

    /// <summary>The element-buffer offset a mesh draws at: pooled meshes sit at their
    /// range in the shared IBO (indices rebased at allocation), private meshes at 0.</summary>
    private static IntPtr IndexPointer(GlMesh mesh) =>
        mesh.IsPooled ? (IntPtr)(mesh.IndexOffset * sizeof(int)) : IntPtr.Zero;

    /// <summary>Drops the per-unit bind cache after code outside the draw loops has
    /// created and bound textures (FBO setup, LOD cell upload) — those binds bypass
    /// <see cref="BindTexture"/> and would otherwise leave the cache stale.</summary>
    private void InvalidateTextureBindCache()
    {
        // Null-guarded: the disposal symmetry test drives ForgetResourcesFromDeadContext
        // on an uninitialized renderer whose field initializers never ran.
        if (_lastBoundTex != null) Array.Clear(_lastBoundTex);
        if (_lastBoundTarget != null) Array.Clear(_lastBoundTarget);
    }

    private bool _initialized;
    private bool _disposed;
    // 1x1 black cubemap bound to texture unit 6 whenever the active mesh has
    // no envmap or its envmap is the 2D sphere-map fallback. Keeps unit 6's
    // samplerCube binding "complete" so drivers don't warn about sampling
    // from an incomplete cubemap target even when the shader's
    // has_environment_map / is_env_map_2d gates skip the sample.
    private int _defaultBlackCubemap = -1;

    /// <summary>RGB color used for the wireframe overlay pass. Bright cyan by
    /// default so edges read clearly against both skin and clothing.</summary>
    public Vector3 WireframeColor { get; set; } = new Vector3(0.2f, 1.0f, 0.9f);

    /// <summary>RGB color used for the outline pass on meshes without their own
    /// <see cref="GlMesh.OutlineColor"/>. Warm orange by default so a selection
    /// rim reads clearly against both skin and landscape.</summary>
    public Vector3 OutlineColor { get; set; } = new Vector3(1.0f, 0.6f, 0.1f);

    /// <summary>Color used for shapes flagged as
    /// <see cref="GlMesh.RenderAsWireframeFallback"/> (alpha shapes whose
    /// diffuse couldn't be decoded). Default green — distinct from the
    /// default overlay WireframeColor so the two overlays
    /// don't blur together when both are active on the same scene.</summary>
    public Vector3 MissingTextureWireframeColor { get; set; } = new Vector3(0.0f, 1.0f, 0.0f);

    /// <summary>When true, the fragment shader applies an ACES filmic
    /// tone-mapper plus a mild saturation boost at the end of the pixel
    /// pipeline, and the GL framebuffer is treated as sRGB so the linear
    /// lighting result is gamma-encoded once on write. Compresses HDR
    /// highlights, lifts shadows into perceptual space, and adds the
    /// contrast / warmth that makes the output read as photographic
    /// rather than a flat render. Off: legacy linear-to-display output
    /// (pre-2.5.9 look). Hosts mirror their settings toggle here before
    /// each Render call.</summary>
    public bool EnableToneMapping { get; set; } = false;

    /// <summary>When true, <see cref="Render"/> runs an extra depth-only
    /// pass from the key directional light's POV before the main passes,
    /// then samples the resulting shadow map with PCF in basic.frag to
    /// cast real shadows from brow / nose / hair onto the face. Off:
    /// legacy occlusion-free directional lighting (pre-2.5.10 look).
    /// Hosts mirror their settings toggle here before each Render call.</summary>
    public bool EnableShadows { get; set; } = false;

    // --- Hair-shadow troubleshooting toggles (A/B/C) ---
    // Three independent mitigations for the "brow ridge" artifact bangs cast
    // onto the forehead. Diagnostic knobs a host can expose to compare
    // approaches, so the winning one can be picked by eye; all
    // default OFF (current behavior). Read each frame.

    /// <summary>Strategy A: when true, hair (IsHairTintShader) shapes are
    /// skipped as shadow casters in <see cref="RenderShadowDepthPass"/>, the
    /// same way eyes already are, so bangs no longer cast a hard shadow onto
    /// the forehead. Hair/face contact darkening then falls to SSAO.</summary>
    public bool ExcludeHairShadowCaster { get; set; } = false;

    /// <summary>Strategy B (default ON): when true, basic.frag's PCF lookup
    /// drops the slope-scaled bias (which warps the cast-shadow edge into a
    /// ridge across the curved brow, and over-darkens the neck under the
    /// jaw) for a small constant bias and a wider kernel, softening the
    /// shadow. Paired with <see cref="ShadowPcfRadius"/>.</summary>
    public bool SoftenShadowEdges { get; set; } = true;

    /// <summary>PCF kernel step (in shadow-map texels) used when
    /// <see cref="SoftenShadowEdges"/> is on. Larger = softer / broader.</summary>
    public float ShadowPcfRadius { get; set; } = 1.5f;

    /// <summary>Strategy C: when true, <see cref="ComputeLightViewProj"/>
    /// uses <see cref="ShadowFrustumRadius"/> instead of the default 300,
    /// tightening the light's orthographic depth range so the same NDC bias
    /// resolves to fewer world units and the shadow hugs the caster more
    /// tightly (less peter-panning warp). Risk: too small clips tall
    /// geometry out of the shadow map.</summary>
    public bool TightShadowFrustum { get; set; } = false;

    /// <summary>Light-frustum scene radius (world units, pre-ModelScale)
    /// used when <see cref="TightShadowFrustum"/> is on. Default 300 is the
    /// legacy value; ~100 clearly tightens a close-up of one character.</summary>
    public float ShadowFrustumRadius { get; set; } = 100f;

    /// <summary>When true, <see cref="Render"/> runs a depth pre-pass +
    /// SSAO post-process before the main passes, then samples the AO
    /// texture per-fragment in basic.frag and multiplies into the
    /// diffuse term to darken concave crevices. Off: no AO modulation
    /// (pre-2.5.11 look). Hosts mirror their settings toggle here.</summary>
    public bool EnableAmbientOcclusion { get; set; } = false;

    /// <summary>SSAO sample radius in world units. Read by ComputeSsao
    /// each render so toggling at runtime is effective on the next
    /// frame. Defaults match the hardcoded value from 2.5.11.</summary>
    public float SsaoRadius { get; set; } = 4.0f;
    /// <summary>SSAO depth-comparison bias in world units.</summary>
    public float SsaoBias { get; set; } = 0.05f;
    /// <summary>SSAO power-curve exponent.</summary>
    public float SsaoIntensity { get; set; } = 1.5f;
    /// <summary>Assumed occluder thickness in world units. An occluder only
    /// darkens a fragment when its depth is within ~this distance; geometry
    /// farther behind is treated as a separate surface seen through a gap and
    /// does not occlude. Stops screen-space AO from painting the body behind
    /// thin hair/beard strands onto them, and reduces silhouette haloing. At
    /// Skyrim head scale (head ~22 units) ~2 units rejects the body behind a
    /// beard while keeping sub-unit face-crevice contact shadows. Also drives
    /// the bilateral SSAO blur's depth-similarity threshold. ~1.5 fully
    /// rejects a body ~3 units behind a beard while keeping sub-1.5-unit
    /// face-crevice contact shadows; raise it toward the sample radius for
    /// softer/broader AO, lower it for crevice-only.</summary>
    public float SsaoThickness { get; set; } = 1.5f;

    /// <summary>Max view-space gap (world units) between a hair/beard fragment
    /// and the opaque surface behind it for the screen-space AO to still apply
    /// to the hair. The SSAO depth prepass excludes alpha-tested and
    /// alpha-blended geometry, so the AO texel under a hair fragment always
    /// belongs to whatever opaque surface sits behind the strands (face, neck,
    /// collar). When that surface is close (hairline on the scalp, beard on
    /// the chin) its AO is a fair stand-in for the hair's own; when it is
    /// farther than this gap the AO is background structure (collar edges,
    /// lip lines) that would ghost through the beard, so basic.frag fades it
    /// to unoccluded. Fade is smooth from the gap value to 2x the gap.</summary>
    public float SsaoHairGap { get; set; } = 0.8f;

    /// <summary>Eye catch-light toggle. When true, basic.frag
    /// adds a tight high-glossiness specular spot from the key light
    /// for shapes flagged <see cref="GlMesh.IsEye"/>.</summary>
    public bool EnableEyeCatchlight { get; set; } = false;

    /// <summary>When true (default), dielectric/skin specular is added on
    /// top of the albedo*light term in basic.frag instead of being
    /// multiplied through the base color. Matches NifSkope sk_default.frag
    /// (color = albedo*(diffuse+emissive) + spec) and Community Shaders'
    /// additive specular; off restores the legacy albedo-tinted highlight
    /// for A/B comparison. Read each frame.</summary>
    public bool SpecularAchromatic { get; set; } = true;

    /// <summary>When true (default), the skin soft-lighting / SSS term uses
    /// the NifSkope / Community Shaders wrap formulation at honest material
    /// strength (sqrt(rolloff)); off uses the legacy terminator-delta +
    /// transmission term. Both scale by <see cref="SubsurfaceStrength"/>.
    /// Read each frame.</summary>
    public bool SkinFaithfulSoftLight { get; set; } = true;

    /// <summary>Hair finishing toggle (default ON): when true, hair pixels skip
    /// the fresnel contour darkening and use a gentler exposure pull-down into
    /// the ACES curve, so the brown hair midtone is not crushed by the
    /// skin-tuned finishing chain. Skin is untouched. Read each frame.</summary>
    public bool TonemapHairRelief { get; set; } = true;

    /// <summary>Neutral-white-tint hair albedo compensation strength (default 1.0;
    /// 0 = off). This renderer lights on raw sRGB texels, so a hair whose baked
    /// BSLSP tint is a neutral white keeps its albedo ~3x too bright and clips (a
    /// red wig reads pink). Keyed on tint neutrality, this applies the sRGB->linear
    /// the pipeline skips to near-white-tint hair only, pulling it into range;
    /// colored-tint hair (dark auburn, warm blonde) is exempt. Read each frame.</summary>
    public float HairAlbedoCompensate { get; set; } = 1.0f;

    /// <summary>Toggle (default ON): when true, directional lights are scaled
    /// by <see cref="DaylightBoostIntensity"/> and warmed slightly (ambient
    /// untouched), lifting blonde hair toward its in-game daylight appearance
    /// without hand-tuning the Key light. Composes with active preset/manual
    /// lights. Read each frame.</summary>
    public bool DaylightBoost { get; set; } = true;

    /// <summary>Directional-light gain applied when <see cref="DaylightBoost"/>
    /// is on. 1.0 = warmth only (no brightening); higher brightens. Read each
    /// frame.</summary>
    public float DaylightBoostIntensity { get; set; } = 1.1f;

    /// <summary>Toggle (default ON, needs tone-mapping): when true a bright-pass
    /// + blur bloom is composited over the scene so hair highlights bleed into
    /// the soft glow the engine produces. Post pass in <see cref="Render"/> on
    /// the resolved scene color; affects the whole frame. Read each frame.</summary>
    public bool EnableBloom { get; set; } = true;

    /// <summary>Bloom composite gain applied when <see cref="EnableBloom"/> is
    /// on. 0 = no visible glow; higher = stronger. Read each frame.</summary>
    public float BloomIntensity { get; set; } = 0.7f;

    /// <summary>SSS strength multiplier. 0 disables the
    /// corrected SSS pipeline (matches pre-2.5.14 visual when paired
    /// with the v5 stamped hash). 1.0 = honest SSS at source rolloff
    /// values. Higher = warmer, more pronounced skin look.</summary>
    public float SubsurfaceStrength { get; set; } = 0f;

    /// <summary>Skin-only saturation multiplier applied post-tint,
    /// pre-lighting. 1.0 is no-op. &gt;1 boosts chroma on shapes flagged
    /// <see cref="GlMesh.IsSkinShape"/>; hair, eyes, and brows are
    /// excluded. Compensates for downstream desaturation that washes
    /// race-distinguishing skin character toward neutral.</summary>
    public float SkinSaturationBoost { get; set; } = 1.0f;

    /// <summary>Vignette inner radius in NDC units. The
    /// circular zone of distance &lt;= radius from screen center is
    /// unaffected; falloff smoothsteps from this radius out to the
    /// corner (sqrt(2)). Lower = vignette closes in toward center;
    /// higher = vignette stays wide. Folded under the tone-mapping
    /// path in basic.frag, so the legacy linear pipeline stays
    /// untouched when tone-mapping is off.</summary>
    public float VignetteRadius { get; set; } = 0.7f;

    /// <summary>Vignette darkening strength. 0 = off (no
    /// vignette darkening anywhere); 1.0 = corners go to black. The
    /// pre-2.5.15 hardcoded behavior is approximately reproduced by
    /// Radius=0.7, Intensity=0.3.</summary>
    public float VignetteIntensity { get; set; } = 0f;

    /// <summary>Tone-map exposure multiplier. 1.0 = neutral
    /// (legacy hardcoded look); &gt;1 brightens, &lt;1 darkens. Scales the
    /// linear color into the ACES curve. Folded under the tone-mapping
    /// path in basic.frag, so it only takes effect when tone-mapping is
    /// on; the legacy linear pipeline stays untouched when it is off.</summary>
    public float Exposure { get; set; } = 1.0f;

    // ── Skin-tint debug toggles (interactive, runtime-flippable) ─────
    // Promoted from shader-side const to renderer property so the
    // operator can be flipped at runtime without re-loading the scene
    // or recompiling the shader. Hosts can change the operator at runtime;
    // we push it as a uniform every frame so operators can be flipped and
    // visually compared against in-game / NifSkope.
    /// <summary>When true, ShaderType==4 face shapes also receive the
    /// QNAM tint (currently only ShaderType==5 body shapes do). Useful
    /// for testing the "engine applies QNAM to both face and body"
    /// hypothesis.</summary>
    public bool SkinTintApplyToFace { get; set; } = false;

    /// <summary>Operator used by basic.frag to combine the QNAM tint
    /// with the diffuse:
    /// 0 = multiply (legacy production default),
    /// 1 = overlay,
    /// 2 = linear-space multiply (gamma-decode -&gt; multiply -&gt; re-encode),
    /// 3 = gamma-aware multiply (pow(albedo, 1/tint) approximation),
    /// 4 = lerp(albedo, albedo*tint, <see cref="SkinTintLerpStrength"/>),
    /// 5 = lerp weighted by NIF's per-shape skinTintAlpha (0 in our samples),
    /// 6 = Pegtop soft-light + engine body color-shift constant.
    /// Default 6: matches the engine's GetFacegenRGBTintBaseColor per
    /// Community Shaders' Lighting.hlsl replacement shader.</summary>
    public int SkinTintOperator { get; set; } = 6;

    /// <summary>Strength used by SkinTintOperator == 4 (lerp).
    /// 0 = no tint; 1 = full multiply.</summary>
    public float SkinTintLerpStrength { get; set; } = 0.5f;

    /// <summary>Debug override for the per-shape vertex-color multiply
    /// branch in basic.frag. 0 = auto (use the per-shape
    /// <c>HasVertexColors</c> flag, production behavior); 1 = force ON
    /// (apply the multiply for every shape — note: shapes without vertex
    /// color data upload (1,1,1,1) per vertex, so the multiply is
    /// visually inert on those, useful as a sanity-check on the
    /// (1,1,1,1) fallback); 2 = force OFF (skip the multiply for every
    /// shape — useful for diagnosing whether vanilla NPCs' face vertex
    /// colors are visibly modulating the diffuse).</summary>
    public int VertexColorMultiplyMode { get; set; } = 0;

    /// <summary>FaceTint blend operator selector -- runtime version of
    /// the previous <c>FACE_TINT_MODE</c> shader constant.
    /// 0 = Auto (MSN gets overlay, non-MSN gets multiply,
    /// matches NifSkope's sk_msn / sk_default split);
    /// 1 = Always overlay;
    /// 2 = Always multiply;
    /// 3 = Always skip;
    /// 4 = Pegtop soft-light (engine-faithful per Community Shaders'
    /// GetFacegenBaseColor source).
    /// Default 4: pairs with <see cref="SkinTintOperator"/> = 6 and
    /// <see cref="UseEngineStyleDetailMap"/> = true to reproduce the
    /// engine's face composition pipeline.</summary>
    public int FaceTintMode { get; set; } = 4;

    /// <summary>Experimental: when true, face shapes (ShaderType 4)
    /// whose <c>SLSF1_Facegen_Detail_Map</c> flag is set but whose
    /// BSShaderTextureSet slot 3 is empty are rendered with the FaceTint
    /// operator forced to multiply (overriding <see cref="FaceTintMode"/>
    /// for those specific meshes). Empirically resolves the seam on
    /// modder faces that omit slot 3 (Brynjolf / Aia / Angeline) without
    /// affecting NPCs whose slot 3 is populated. Toggle is reactive —
    /// the per-mesh "empty slot 3" flag is set at load time, the
    /// override decision is made each frame in basic.frag.</summary>
    public bool FaceTintMultiplyOnEmptyDetail { get; set; } = false;

    /// <summary>When true, the slot-3 detail map is applied to face
    /// shapes the way the actual Skyrim engine does (per Community
    /// Shaders' Lighting.hlsl GetFacegenBaseColor): a direct multiply
    /// of the post-FaceTint result by
    /// <c>3.984375 * ((1/255, 0, 1/255) + sampledDetail)</c>, applied AFTER
    /// the FaceTint blend rather than as a Photoshop overlay before it.
    /// Default true: combined with FaceTintMode==4 (Pegtop) and
    /// SkinTintOperator==6 (Pegtop with engine constant), reproduces the
    /// engine's face / body composition math.</summary>
    public bool UseEngineStyleDetailMap { get; set; } = true;

    /// <summary>Experimental: when true, face shapes whose slot 3 is
    /// empty get <c>textures\actors\character\male\BlankDetailmap.dds</c>
    /// substituted at load time, exercising the detail-map blend with
    /// the standard Bethesda CK fallback (mid-grey). Tests whether the
    /// engine substitutes a default detail texture when slot 3 is empty.
    /// Changing this toggle requires a scene reload, because texture binding
    /// is decided at scene-build time.</summary>
    public bool UseBlankDetailFallback { get; set; } = false;

    /// <summary>Whether this context honors glLineWidth &gt; 1 (probed once in <see cref="Initialize"/>).
    /// False on forward-compatible core contexts, where overlay lines fall back to screen-aligned
    /// quads.</summary>
    private bool _wideLinesSupported = true;

    /// <summary>
    /// Host overlays drawn after the scene, the wireframe overlay and the clip-plane visual, and
    /// before the light-direction gizmos. Drawn in list order; each one composes the overlay
    /// primitives below (<see cref="BeginOverlaySurfacePass"/>, <see cref="BeginOverlayLinePass"/>
    /// and the <c>DrawOverlay*</c> methods). Positions handed to the primitives are in the same
    /// pre-<see cref="ModelScale"/> mesh-local space as <see cref="GlMesh.CpuPositions"/>.
    /// </summary>
    public List<IRenderOverlay> Overlays { get; } = new();

    /// <summary>
    /// Sphere (pre-ModelScale centre and radius) the directional shadow map must cover. Null (the
    /// default) suits one human-sized model: centred at Y=85 with radius 300, or
    /// <see cref="ShadowFrustumRadius"/> when <see cref="TightShadowFrustum"/> is on. Set it for
    /// scenes of another size, such as a whole cell.
    /// </summary>
    public (Vector3 Center, float Radius)? ShadowBounds { get; set; }

    // ═══════════════════════════════════════════════════════════════════════
    //  OVERLAY PRIMITIVES
    //
    //  Valid only inside IRenderOverlay.Draw. Two pass kinds share the debug
    //  shader and VAO (position.xyz + normal.xyz): a surface pass (lit, depth
    //  test off, back-face cull on) for markers and triangle patches, and a
    //  line pass (unlit, depth test off) for line segments. Each Begin
    //  returns the GL state to restore at the matching End.
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>GL state saved by a Begin*Pass call and restored by the matching End*Pass.</summary>
    public readonly struct OverlayPassState
    {
        internal OverlayPassState(bool depthWasEnabled, bool cullWasEnabled, bool depthMaskWasEnabled)
        {
            DepthWasEnabled = depthWasEnabled;
            CullWasEnabled = cullWasEnabled;
            DepthMaskWasEnabled = depthMaskWasEnabled;
        }
        internal bool DepthWasEnabled { get; }
        internal bool CullWasEnabled { get; }
        internal bool DepthMaskWasEnabled { get; }
    }

    /// <summary>Whether a surface pass is open (between <see cref="BeginOverlaySurfacePass"/>
    /// and <see cref="EndOverlaySurfacePass"/>). The triangle draws depth-test their solids
    /// against each other only inside a pass — standalone callers keep the old always-on-top
    /// behaviour against the scene's own depth buffer.</summary>
    private bool _inOverlaySurfacePass;

    /// <summary>
    /// Starts a surface pass: debug shader, lit (<c>u_shaded=1</c>), opaque, back-face culling
    /// on. With <paramref name="clearDepth"/> (the gizmo path) the depth buffer is cleared and
    /// the depth test left on: the pass's solids occlude each other — a gizmo's tubes and cones
    /// read as one solid arrow instead of later draws painting over earlier ones regardless of
    /// depth — while still drawing over the scene. Without it (the default) the depth test is
    /// off and everything reads as always-on-top, which overlays that depth-test against the
    /// scene's own depth buffer (the translucent tint) rely on.
    /// Returns false (and draws nothing) before <see cref="Initialize"/>.
    /// </summary>
    public bool BeginOverlaySurfacePass(in OverlayContext ctx, out OverlayPassState state, bool clearDepth = false)
    {
        state = default;
        if (_debugShader == null) return false;

        var view = ctx.View;
        var projection = ctx.Projection;
        _debugShader.Use();
        _debugShader.SetMatrix4("u_view", ref view);
        _debugShader.SetMatrix4("u_projection", ref projection);
        _debugShader.SetFloat("u_shaded", 1f);
        // Opaque. debug.frag gained u_alpha for the clip-plane fill; an unset
        // uniform defaults to 0, so every caller must push it or draw invisible.
        _debugShader.SetFloat("u_alpha", 1f);

        BindVao(_debugVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _debugVbo);

        bool depthMaskWasEnabled = GL.GetBoolean(GetPName.DepthWritemask);
        state = new OverlayPassState(GL.IsEnabled(EnableCap.DepthTest), GL.IsEnabled(EnableCap.CullFace), depthMaskWasEnabled);
        if (clearDepth)
        {
            // A cleared depth buffer: the pass's solids order among themselves but never
            // against the scene, so gizmos and markers stay visible through geometry.
            GL.Clear(ClearBufferMask.DepthBufferBit);
            GL.Enable(EnableCap.DepthTest);
            GL.DepthMask(true);
        }
        else
        {
            GL.Disable(EnableCap.DepthTest);
        }
        GL.Enable(EnableCap.CullFace);
        GL.CullFace(CullFaceMode.Back);
        _inOverlaySurfacePass = true;
        return true;
    }

    /// <summary>Ends a surface pass, restoring the depth and cull state saved at its start.</summary>
    public void EndOverlaySurfacePass(in OverlayPassState state)
    {
        if (state.DepthWasEnabled) GL.Enable(EnableCap.DepthTest);
        else GL.Disable(EnableCap.DepthTest);
        if (!state.CullWasEnabled) GL.Disable(EnableCap.CullFace);
        GL.DepthMask(state.DepthMaskWasEnabled);
        _inOverlaySurfacePass = false;
        BindVao(0);
    }

    /// <summary>Switches the surface pass between lit and flat shading.</summary>
    public void SetOverlayShaded(bool shaded) => _debugShader?.SetFloat("u_shaded", shaded ? 1f : 0f);

    /// <summary>Draws a 6-float (position.xyz + normal.xyz) triangle list as an opaque solid in
    /// <paramref name="color"/>. Surface pass only. Positions are scaled by ModelScale via a scratch
    /// copy so the caller's list is never mutated.</summary>
    public void DrawOverlaySolidTriangles(List<float> triangles, Vector3 color)
    {
        int floats = UploadScaledPosNormal(triangles, ref _overlaySolidScratch);
        if (floats == 0) return;
        _debugShader!.SetVector3("u_color", color.X, color.Y, color.Z);
        GL.DrawArrays(PrimitiveType.Triangles, 0, floats / 6);
    }
    private float[]? _overlaySolidScratch;

    /// <summary>Draws a 6-float triangle list as an unlit, translucent, double-sided fill on
    /// top of the scene: depth test off, back-face cull off (a gizmo's plane handle reads
    /// from both sides), alpha blended. Saves and restores the GL state it touches. Valid
    /// inside <see cref="IRenderOverlay.Draw"/>; sets up the debug shader itself, so it needs
    /// no surrounding pass.</summary>
    public void DrawOverlayFlatTriangles(List<float> triangles, Vector3 color, float alpha)
        => DrawOverlayTriangles(triangles, color, alpha, shaded: false);

    /// <summary>As <see cref="DrawOverlayFlatTriangles"/>, but lit by the debug shader's
    /// fake-sun shading (normals required) — a gizmo's tubes and cones read as 3D.</summary>
    public void DrawOverlayShadedTriangles(List<float> triangles, Vector3 color, float alpha)
        => DrawOverlayTriangles(triangles, color, alpha, shaded: true);

    private void DrawOverlayTriangles(List<float> triangles, Vector3 color, float alpha, bool shaded)
    {
        if (triangles.Count == 0 || _debugShader == null) return;

        // Bind the debug VAO/VBO BEFORE the upload: UploadScaledPosNormal writes through
        // whatever ARRAY_BUFFER is bound, and this entry is standalone (no surrounding
        // pass binds first) — uploading first would land the data in the last mesh's VBO
        // (often the shared geometry pool's), shrinking it under the pooled meshes' index
        // offsets and faulting the next pooled draw.
        BindVao(_debugVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _debugVbo);
        int floats = UploadScaledPosNormal(triangles, ref _overlayFlatScratch);
        if (floats == 0) return;

        bool depthWas = GL.IsEnabled(EnableCap.DepthTest);
        bool cullWas = GL.IsEnabled(EnableCap.CullFace);
        bool blendWas = GL.IsEnabled(EnableCap.Blend);
        bool depthMaskWas = GL.GetBoolean(GetPName.DepthWritemask);
        if (_inOverlaySurfacePass)
        {
            // Inside a surface pass the depth buffer was cleared and holds only this
            // pass's solids: keep the depth test on so the solids occlude each other (a
            // tube in front of a cone hides it) while everything still draws over the
            // scene. A translucent fill tests but never writes depth, so it hides behind
            // the solids without blocking what draws after it.
            GL.Enable(EnableCap.DepthTest);
            GL.DepthMask(alpha >= 0.999f);
        }
        else
        {
            GL.Disable(EnableCap.DepthTest);
        }
        // Opaque geometry culls its back faces: with the depth test off, a tube's far wall
        // would otherwise draw over its near wall and the solid reads as see-through. A
        // translucent fill stays double-sided so a plane handle reads from both directions.
        if (alpha >= 0.999f)
        {
            GL.Enable(EnableCap.CullFace);
            GL.CullFace(CullFaceMode.Back);
        }
        else
        {
            GL.Disable(EnableCap.CullFace);
        }
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        _debugShader.Use();
        _debugShader.SetFloat("u_shaded", shaded ? 1f : 0f);
        _debugShader.SetFloat("u_alpha", alpha);
        _debugShader.SetVector3("u_color", color.X, color.Y, color.Z);
        GL.DrawArrays(PrimitiveType.Triangles, 0, floats / 6);
        if (!blendWas) GL.Disable(EnableCap.Blend);
        if (cullWas) GL.Enable(EnableCap.CullFace);
        if (depthWas) GL.Enable(EnableCap.DepthTest);
        GL.DepthMask(depthMaskWas);
        BindVao(0);
    }
    private float[]? _overlayFlatScratch;

    /// <summary>Draws a 6-float triangle list as a lit, translucent, depth-tested tint, so it shades
    /// only the visible surface. Surface pass only; this draw alone re-enables the depth test with a
    /// small polygon offset (the patch lies exactly on the surface and would z-fight) and blends with
    /// the destination alpha kept at 1, so an offscreen BGRA readback stays opaque. It relies on the
    /// scene FBO's depth buffer still holding the scene, as the wireframe overlay does. Restores
    /// depth-off / opaque / depth-writes-on before returning. When <paramref name="colorRanges"/> is
    /// non-empty, only the listed vertex ranges are drawn, each in its own colour.</summary>
    public void DrawOverlayTranslucentTint(List<float> triangles, Vector3 color, float alpha,
        IReadOnlyList<(int FirstVertex, int VertexCount, Vector3 Color)> colorRanges)
        => DrawOverlayTranslucentTint(triangles, color, alpha, colorRanges, depthTested: true);

    /// <summary>As <see cref="DrawOverlayTranslucentTint(List{float}, Vector3, float, IReadOnlyList{ValueTuple{int, int, Vector3}})"/>,
    /// with the depth test chosen by <paramref name="depthTested"/>. When false the triangles blend at
    /// <paramref name="alpha"/> over everything already drawn, showing through whatever is in front
    /// as the line pass does (same blend, destination alpha kept at 1, no depth writes). When true it
    /// is the depth-tested tint.</summary>
    public void DrawOverlayTranslucentTint(List<float> triangles, Vector3 color, float alpha,
        IReadOnlyList<(int FirstVertex, int VertexCount, Vector3 Color)> colorRanges, bool depthTested)
    {
        int floats = UploadScaledPosNormal(triangles, ref _overlayTintScratch);
        if (floats == 0) return;

        _debugShader!.SetVector3("u_color", color.X, color.Y, color.Z);
        _debugShader.SetFloat("u_alpha", alpha);
        bool blendWasEnabled = GL.IsEnabled(EnableCap.Blend);
        GL.Enable(EnableCap.Blend);
        GL.BlendFuncSeparate(BlendingFactorSrc.SrcAlpha, BlendingFactorDest.OneMinusSrcAlpha,
            BlendingFactorSrc.Zero, BlendingFactorDest.One);
        GL.DepthMask(false);
        if (depthTested)
        {
            GL.Enable(EnableCap.DepthTest);
            GL.Enable(EnableCap.PolygonOffsetFill);
            GL.PolygonOffset(-1.0f, -2.0f);
        }
        else
        {
            GL.Disable(EnableCap.DepthTest);
        }

        int vertexCount = floats / 6;
        if (colorRanges.Count == 0)
        {
            GL.DrawArrays(PrimitiveType.Triangles, 0, vertexCount);
        }
        else
        {
            // One draw per colored range (same uploaded buffer); ranges are clamped to what was uploaded.
            foreach (var (first, count, rangeColor) in colorRanges)
            {
                if (first < 0 || first >= vertexCount) continue;
                int n = Math.Min(count, vertexCount - first);
                n -= n % 3; // whole triangles only
                if (n <= 0) continue;
                _debugShader.SetVector3("u_color", rangeColor.X, rangeColor.Y, rangeColor.Z);
                GL.DrawArrays(PrimitiveType.Triangles, first, n);
            }
        }

        GL.Disable(EnableCap.PolygonOffsetFill);
        GL.Disable(EnableCap.DepthTest);
        GL.DepthMask(true);
        if (!blendWasEnabled) GL.Disable(EnableCap.Blend);
        _debugShader.SetFloat("u_alpha", 1f);
    }
    private float[]? _overlayTintScratch;

    /// <summary>Tints a mesh already in the scene the way <see cref="DrawOverlayTranslucentTint"/>
    /// tints a triangle list (lit, translucent, depth-tested with a small polygon offset, destination
    /// alpha kept at 1), but drawn from the mesh's own buffers, placement and billboard turn, and
    /// with its cut-out applied: the diffuse texture's alpha (times vertex alpha and material alpha,
    /// as the main pass computes it) is tested per fragment, so a leaf, grass or moss card is tinted
    /// only where its leaves are and its transparent part is left alone.
    /// <list type="bullet">
    /// <item>An alpha-test shape (<see cref="GlMesh.UseAlphaTest"/>) discards below its own
    /// <see cref="GlMesh.AlphaThreshold"/>, exactly as the main pass does.</item>
    /// <item>An alpha-blend shape (<see cref="GlMesh.HasAlphaBlend"/>) has no hard edge in the game;
    /// it discards below <paramref name="blendAlphaCutoff"/> (when it is also alpha-tested, below the
    /// larger of the two).</item>
    /// <item>Any other shape, or one with no diffuse texture, is tinted whole.</item>
    /// </list>
    /// Single-sided shapes are back-face culled; double-sided ones tint both faces. Valid only inside
    /// <see cref="IRenderOverlay.Draw"/> (it relies on the scene's depth buffer, as the triangle tint
    /// does); usable in or outside a surface pass. It uses its own shader, and on return rebinds the
    /// debug shader and overlay VAO and restores the blend, depth and cull state it found. Returns
    /// false, drawing nothing, before <see cref="Initialize"/> or for a mesh that is disposed, not
    /// rendering (<see cref="GlMesh.ShouldRender"/>) or instanced grass (<see cref="GlMesh.IsGrass"/>),
    /// which this shader does not draw.</summary>
    /// <param name="mesh">A mesh in <see cref="Meshes"/> (for example a pick result's mesh).</param>
    /// <param name="color">Tint colour.</param>
    /// <param name="alpha">Tint opacity, as for <see cref="DrawOverlayTranslucentTint"/>.</param>
    /// <param name="ctx">The overlay context handed to <see cref="IRenderOverlay.Draw"/>.</param>
    /// <param name="blendAlphaCutoff">Coverage below which an alpha-blend shape counts as cut out.</param>
    public bool DrawOverlayCutoutTint(GlMesh mesh, Vector3 color, float alpha, in OverlayContext ctx,
        float blendAlphaCutoff = 0.5f)
    {
        var shader = _cutoutTintShader;
        if (shader == null || mesh.IsDisposed || !mesh.ShouldRender || mesh.IsGrass || mesh.IndexCount == 0)
            return false;

        bool sample = (mesh.UseAlphaTest || mesh.HasAlphaBlend) && mesh.DiffuseTexture != 0;
        float cutoff = mesh.UseAlphaTest
            ? (mesh.HasAlphaBlend ? Math.Max(mesh.AlphaThreshold, blendAlphaCutoff) : mesh.AlphaThreshold)
            : blendAlphaCutoff;

        var view = ctx.View;
        var projection = ctx.Projection;
        var shared = _frameModel;
        shader.Use();
        shader.SetMatrix4("u_view", ref view);
        shader.SetMatrix4("u_projection", ref projection);
        shader.SetMatrix4("u_model", ref shared);
        if (ReferenceEquals(_modelOverriddenOn, shader)) _modelOverriddenOn = null;
        ApplyMeshModel(shader, mesh, shared);
        shader.SetInt("texture_diffuse", 0);
        shader.SetBool("u_sampleTexture", sample);
        shader.SetBool("u_useVertexAlpha", mesh.HasVertexColors && !mesh.VertexAlphaIsWindWeight);
        shader.SetFloat("material_alpha", mesh.MaterialAlpha);
        shader.SetFloat("u_cutoff", cutoff);
        shader.SetVector3("u_color", color.X, color.Y, color.Z);
        shader.SetFloat("u_alpha", alpha);
        if (sample)
        {
            BindTexture2D(0, mesh.DiffuseTexture);
        }

        bool blendWas = GL.IsEnabled(EnableCap.Blend);
        bool depthWas = GL.IsEnabled(EnableCap.DepthTest);
        bool cullWas = GL.IsEnabled(EnableCap.CullFace);
        GL.Enable(EnableCap.Blend);
        GL.BlendFuncSeparate(BlendingFactorSrc.SrcAlpha, BlendingFactorDest.OneMinusSrcAlpha,
            BlendingFactorSrc.Zero, BlendingFactorDest.One);
        GL.DepthMask(false);
        GL.Enable(EnableCap.DepthTest);
        GL.Enable(EnableCap.PolygonOffsetFill);
        GL.PolygonOffset(-1.0f, -2.0f);
        if (mesh.IsDoubleSided) GL.Disable(EnableCap.CullFace);
        else { GL.Enable(EnableCap.CullFace); GL.CullFace(CullFaceMode.Back); }
        BeginClipPass(shader);

        BindMeshVao(mesh);
        GL.DrawElements(PrimitiveType.Triangles, mesh.IndexCount, DrawElementsType.UnsignedInt, IndexPointer(mesh));

        EndClipPass();
        GL.Disable(EnableCap.PolygonOffsetFill);
        if (!depthWas) GL.Disable(EnableCap.DepthTest);
        GL.DepthMask(true);
        if (!blendWas) GL.Disable(EnableCap.Blend);
        if (cullWas) GL.Enable(EnableCap.CullFace); else GL.Disable(EnableCap.CullFace);

        // Hand the overlay passes back their shader and buffers.
        _debugShader?.Use();
        BindVao(_debugVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _debugVbo);
        return true;
    }

    /// <summary>Copies a 6-float (position + normal) triangle list into <paramref name="scratch"/> with
    /// positions scaled by ModelScale, and uploads it to the bound debug VBO. Returns the float count,
    /// or 0 (nothing uploaded) when the list holds less than one triangle.</summary>
    private int UploadScaledPosNormal(List<float> src, ref float[]? scratch)
    {
        int floats = src.Count;
        if (floats < 18) return 0; // need at least one triangle (3 verts * 6 floats)
        var buf = scratch;
        if (buf == null || buf.Length < floats) buf = scratch = new float[floats];
        float s = ModelScale;
        for (int i = 0; i < floats; i += 6)
        {
            buf[i + 0] = src[i + 0] * s; buf[i + 1] = src[i + 1] * s; buf[i + 2] = src[i + 2] * s; // position
            buf[i + 3] = src[i + 3];     buf[i + 4] = src[i + 4];     buf[i + 5] = src[i + 5];     // normal (unscaled)
        }
        GL.BufferData(BufferTarget.ArrayBuffer, floats * sizeof(float), buf, BufferUsageHint.DynamicDraw);
        return floats;
    }

    /// <summary>Draws a 9-float (position.xyz + normal.xyz + color.rgb) triangle list unlit, coloured
    /// per vertex, through the dedicated vertex-colour shader and VAO. Batched (one BufferData + one
    /// DrawArrays), so it scales to many thousands of vertices. Surface pass only, and it leaves its
    /// own shader bound, so draw it after the pass's debug-shader primitives.</summary>
    public void DrawOverlayVertexColorTriangles(List<float> triangles, in OverlayContext ctx)
    {
        if (_vertexColorShader == null) return;
        int floats = triangles.Count;
        if (floats < 27) return; // need at least one triangle (3 verts * 9 floats)

        var src = triangles;
        var buf = _vertexColorScratch;
        if (buf == null || buf.Length < floats) buf = _vertexColorScratch = new float[floats];
        float s = ModelScale;
        for (int i = 0; i < floats; i += 9)
        {
            buf[i + 0] = src[i + 0] * s; buf[i + 1] = src[i + 1] * s; buf[i + 2] = src[i + 2] * s; // position
            buf[i + 3] = src[i + 3];     buf[i + 4] = src[i + 4];     buf[i + 5] = src[i + 5];     // normal (unscaled)
            buf[i + 6] = src[i + 6];     buf[i + 7] = src[i + 7];     buf[i + 8] = src[i + 8];     // color (per-vertex)
        }

        var view = ctx.View;
        var projection = ctx.Projection;
        _vertexColorShader.Use();
        _vertexColorShader.SetMatrix4("u_view", ref view);
        _vertexColorShader.SetMatrix4("u_projection", ref projection);
        BindVao(_vertexColorVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _vertexColorVbo);
        GL.BufferData(BufferTarget.ArrayBuffer, floats * sizeof(float), buf, BufferUsageHint.DynamicDraw);
        GL.DrawArrays(PrimitiveType.Triangles, 0, floats / 9);
    }
    private float[]? _vertexColorScratch;

    /// <summary>Draws a sphere of <paramref name="radius"/> (pre-ModelScale) at each position.
    /// Surface pass only. Markers whose index is in <paramref name="selectedIndices"/> draw in
    /// <paramref name="selectedColor"/>.</summary>
    public void DrawOverlayMarkers(
        List<Vector3> markers, Vector3 color, float radius,
        HashSet<int>? selectedIndices = null, Vector3 selectedColor = default)
    {
        if (markers.Count == 0) return;

        var unit = GetUnitSphereMesh();
        var scratch = _sphereScratch ??= new float[unit.Length];
        float worldRadius = radius * ModelScale;

        // Set the default color once; swap to the selected color only when a marker's
        // index lands in selectedIndices, and only emit the uniform update on transition.
        _debugShader!.SetVector3("u_color", color.X, color.Y, color.Z);
        bool currentlySelected = false;

        for (int i = 0; i < markers.Count; i++)
        {
            bool markerSelected = selectedIndices != null && selectedIndices.Contains(i);
            if (markerSelected != currentlySelected)
            {
                var c = markerSelected ? selectedColor : color;
                _debugShader.SetVector3("u_color", c.X, c.Y, c.Z);
                currentlySelected = markerSelected;
            }

            var worldCenter = markers[i] * ModelScale;
            for (int v = 0; v < unit.Length; v += 6)
            {
                scratch[v + 0] = worldCenter.X + unit[v + 0] * worldRadius;
                scratch[v + 1] = worldCenter.Y + unit[v + 1] * worldRadius;
                scratch[v + 2] = worldCenter.Z + unit[v + 2] * worldRadius;
                scratch[v + 3] = unit[v + 3];
                scratch[v + 4] = unit[v + 4];
                scratch[v + 5] = unit[v + 5];
            }
            GL.BufferData(BufferTarget.ArrayBuffer,
                scratch.Length * sizeof(float), scratch, BufferUsageHint.DynamicDraw);
            GL.DrawArrays(PrimitiveType.Triangles, 0, scratch.Length / 6);
        }
    }

    /// <summary>
    /// Starts a line pass: debug shader, flat (<c>u_shaded=0</c>) so lighting doesn't tint the
    /// colour, depth test off so segments stay visible through the scene. Returns false (and
    /// draws nothing) before <see cref="Initialize"/>.
    /// </summary>
    public bool BeginOverlayLinePass(in OverlayContext ctx, out OverlayPassState state)
    {
        state = default;
        if (_debugShader == null) return false;

        var view = ctx.View;
        var projection = ctx.Projection;
        _debugShader.Use();
        _debugShader.SetMatrix4("u_view", ref view);
        _debugShader.SetMatrix4("u_projection", ref projection);
        _debugShader.SetFloat("u_shaded", 0f);
        _debugShader.SetFloat("u_alpha", 1f);

        BindVao(_debugVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _debugVbo);

        state = new OverlayPassState(GL.IsEnabled(EnableCap.DepthTest), cullWasEnabled: false,
            depthMaskWasEnabled: GL.GetBoolean(GetPName.DepthWritemask));
        GL.Disable(EnableCap.DepthTest);

        // Six verts (two triangles) per segment: every width above 1 px goes through the quad
        // expansion (core-profile drivers clamp wide GL lines to 1 px), so size for that.
        _lineScratch = new float[36];
        return true;
    }

    /// <summary>Ends a line pass, restoring line width and the depth state saved at its start.</summary>
    public void EndOverlayLinePass(in OverlayPassState state)
    {
        if (_wideLinesSupported) GL.LineWidth(1.0f);
        if (state.DepthWasEnabled) GL.Enable(EnableCap.DepthTest);
        BindVao(0);
    }

    /// <summary>Draws each segment <paramref name="widthPixels"/> wide. Line pass only.
    /// Always on top: the overlay pass turns the depth test off, so the lines draw over
    /// everything in the scene.
    /// <para>When the context rejects wide lines (a forward-compatible core context such as the
    /// offscreen renderer's), each segment is instead expanded on the CPU into a screen-aligned
    /// quad <paramref name="widthPixels"/> wide, emitted directly in NDC with identity
    /// view/projection. Without this the overlay silently draws at 1 px, which vanishes in a
    /// scaled-down thumbnail.</para></summary>
    public void DrawOverlayLines(List<OverlayLineSegment> lines, float widthPixels, in OverlayContext ctx) =>
        DrawOverlayLines(lines, widthPixels, ctx, depthTested: false);

    /// <summary>As <see cref="DrawOverlayLines"/>, but depth-tested against the scene's own
    /// depth buffer: segments behind already-drawn geometry are hidden, so the lines take part
    /// in the scene's natural visibility order instead of drawing over everything. The
    /// width &gt; 1 px quad expansion carries each endpoint's projected depth (not the
    /// always-on-top path's pinned z=0), so wide lines depth-test correctly too. Lines never
    /// write depth, and the depth state is restored before returning. Valid inside
    /// <see cref="IRenderOverlay.Draw"/> — and only while the scene's depth buffer is still
    /// intact: an overlay registered before this one that clears depth (the debug overlay's
    /// gizmo surface pass does) leaves nothing to test against, so register a depth-tested
    /// overlay ahead of it in <see cref="Overlays"/>.</summary>
    public void DrawOverlayLinesDepthTested(List<OverlayLineSegment> lines, float widthPixels, in OverlayContext ctx) =>
        DrawOverlayLines(lines, widthPixels, ctx, depthTested: true);

    private void DrawOverlayLines(List<OverlayLineSegment> lines, float widthPixels, in OverlayContext ctx, bool depthTested)
    {
        if (lines.Count == 0 || _lineScratch == null) return;
        var buf = _lineScratch;
        // The debug shader's u_alpha defaults to 0 (invisible); every use must push the
        // full uniform set — matrices included, a previous pass's may be stale. The debug
        // VAO/VBO must be bound too: nothing before this in the frame leaves them bound.
        var view = ctx.View;
        var projection = ctx.Projection;
        _debugShader!.Use();
        _debugShader.SetMatrix4("u_view", ref view);
        _debugShader.SetMatrix4("u_projection", ref projection);
        _debugShader.SetFloat("u_shaded", 0f);
        _debugShader.SetFloat("u_alpha", 1f);
        BindVao(_debugVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _debugVbo);

        bool depthWasEnabled = GL.IsEnabled(EnableCap.DepthTest);
        bool depthMaskWasEnabled = GL.GetBoolean(GetPName.DepthWritemask);
        if (depthTested)
        {
            // Test against the scene's depth buffer (the overlay pass switches the test off
            // for the always-on-top overlays); the lines themselves never write depth.
            GL.Enable(EnableCap.DepthTest);
            GL.DepthMask(false);
        }

        // Wide GL lines are not trustworthy: a core-profile driver may accept glLineWidth > 1
        // without error yet still clamp the draw to 1 px (the spec only guarantees 1.0), which
        // left the gizmo's shafts and circles hairline-thin on such drivers. Any requested
        // width above 1 px goes through the CPU quad expansion, which is exact everywhere.
        if (widthPixels > 1f)
        {
            var viewProj = ctx.View * ctx.Projection;
            DrawOverlayLinesAsQuads(lines, buf, widthPixels, ref viewProj, ctx.ViewportWidth, ctx.ViewportHeight, depthTested);
        }
        else
        {
            GL.LineWidth(widthPixels);
            for (int i = 0; i < lines.Count; i++)
            {
                var seg = lines[i];
                var a = seg.A * ModelScale;
                var b = seg.B * ModelScale;

                buf[0] = a.X; buf[1] = a.Y; buf[2] = a.Z; buf[3] = 0f; buf[4] = 0f; buf[5] = 0f;
                buf[6] = b.X; buf[7] = b.Y; buf[8] = b.Z; buf[9] = 0f; buf[10] = 0f; buf[11] = 0f;

                _debugShader!.SetVector3("u_color", seg.Color.X, seg.Color.Y, seg.Color.Z);
                GL.BufferData(BufferTarget.ArrayBuffer, 12 * sizeof(float), buf, BufferUsageHint.DynamicDraw);
                GL.DrawArrays(PrimitiveType.Lines, 0, 2);
            }
        }

        if (depthTested)
        {
            GL.DepthMask(depthMaskWasEnabled);
            if (!depthWasEnabled) GL.Disable(EnableCap.DepthTest);
        }
        BindVao(0);
    }
    private float[]? _lineScratch;

    /// <summary>Quad fallback for <see cref="DrawOverlayLines"/>: projects both endpoints to NDC,
    /// offsets them by half of <paramref name="widthPixels"/> perpendicular to the segment in pixel
    /// space, and draws two triangles with identity view/projection (restored afterwards). For a
    /// depth-tested draw each vertex carries its endpoint's projected depth so the quad tests
    /// against the scene exactly where the 3D line would; the always-on-top path pins z to 0 --
    /// depth test is off for it, and z=0 keeps the quad inside the near/far clip range. Segments
    /// with an endpoint behind the camera (w &lt;= 0) are skipped; that only happens with the
    /// camera inside the mesh.</summary>
    private void DrawOverlayLinesAsQuads(List<OverlayLineSegment> lines, float[] buf, float widthPixels,
        ref Matrix4 viewProj, int viewportWidth, int viewportHeight, bool depthTested)
    {
        if (viewportWidth <= 0 || viewportHeight <= 0) return;

        var identity = Matrix4.Identity;
        _debugShader!.SetMatrix4("u_view", ref identity);
        _debugShader.SetMatrix4("u_projection", ref identity);

        // Quad winding follows the segment's screen direction, so either face may point at the camera.
        bool cullWasEnabled = GL.IsEnabled(EnableCap.CullFace);
        GL.Disable(EnableCap.CullFace);

        float halfWidth = MathF.Max(widthPixels, 1f) * 0.5f;
        for (int i = 0; i < lines.Count; i++)
        {
            var seg = lines[i];
            var ca = new Vector4(seg.A * ModelScale, 1f) * viewProj;
            var cb = new Vector4(seg.B * ModelScale, 1f) * viewProj;
            if (ca.W <= 1e-6f || cb.W <= 1e-6f) continue;

            var na = ca.Xy / ca.W;
            var nb = cb.Xy / cb.W;
            // Direction in pixel space, so the perpendicular offset is a true pixel width even when
            // the viewport isn't square.
            var dirPx = new Vector2((nb.X - na.X) * viewportWidth, (nb.Y - na.Y) * viewportHeight);
            float len = dirPx.Length;
            Vector2 perpPx = len > 1e-6f
                ? new Vector2(-dirPx.Y, dirPx.X) / len * halfWidth
                : new Vector2(0f, halfWidth); // zero-length: a small square dot
            var off = new Vector2(perpPx.X * 2f / viewportWidth, perpPx.Y * 2f / viewportHeight);
            if (len <= 1e-6f)
            {
                var along = new Vector2(halfWidth * 2f / viewportWidth, 0f);
                na -= along;
                nb += along;
            }

            var p0 = na + off; var p1 = na - off; var p2 = nb + off; var p3 = nb - off;
            float za = depthTested ? ca.Z / ca.W : 0f;
            float zb = depthTested ? cb.Z / cb.W : 0f;
            int k = 0;
            void Put(Vector2 p, float z)
            {
                buf[k++] = p.X; buf[k++] = p.Y; buf[k++] = z;
                buf[k++] = 0f; buf[k++] = 0f; buf[k++] = 0f;
            }
            Put(p0, za); Put(p1, za); Put(p2, zb);
            Put(p2, zb); Put(p1, za); Put(p3, zb);

            _debugShader.SetVector3("u_color", seg.Color.X, seg.Color.Y, seg.Color.Z);
            GL.BufferData(BufferTarget.ArrayBuffer, 36 * sizeof(float), buf, BufferUsageHint.DynamicDraw);
            GL.DrawArrays(PrimitiveType.Triangles, 0, 6);
        }

        BindVao(0);
        if (cullWasEnabled) GL.Enable(EnableCap.CullFace);
    }

    /// <summary>When true, renders arrow gizmos showing each directional light's shining
    /// direction (from source to model) and magnitude. Arrow tips anchor at
    /// <c>OrbitCamera.Target</c> and lengths scale with <c>OrbitCamera.Distance</c>
    /// so the gizmos stay framed regardless of close-up vs. wide camera setups.</summary>
    public bool ShowKeyLightVisualization { get; set; } = false;

    /// <summary>Index of the light currently selected for editing (1=key, 2=fill, 3=rim,
    /// 0=none). Selected arrows render with a highlighted appearance.</summary>
    public int SelectedLightIndex { get; set; } = 0;

    // Cached world-space arrow segments for picking. Indexed by light slot.
    private struct ArrowSegment { public Vector3 Tail; public Vector3 Tip; public float Radius; public bool Valid; }
    private readonly ArrowSegment[] _arrowSegments = new ArrowSegment[5];

    /// <summary>Retrieves the last rendered arrow's world-space tail/tip/radius for picking.</summary>
    public bool TryGetArrowSegment(int slot, out Vector3 tail, out Vector3 tip, out float radius)
    {
        tail = tip = Vector3.Zero; radius = 0f;
        if (slot < 0 || slot >= _arrowSegments.Length) return false;
        var s = _arrowSegments[slot];
        if (!s.Valid) return false;
        tail = s.Tail; tip = s.Tip; radius = s.Radius;
        return true;
    }

    // Lighting state — up to 5 lights
    public struct LightData
    {
        public int Type;       // 0=disabled, 1=ambient, 2=directional
        // Surface-to-light vector in WORLD space. Transformed to view space
        // once per frame (see Render) before upload to the shader, so lights
        // stay anchored to world coordinates while the orbit camera moves.
        public Vector3 Direction;
        public Vector3 Color;
        public float Intensity;
    }
    public LightData[] Lights { get; } = new LightData[5];

    // Cached view-space light directions (P5). Each frame we'd otherwise
    // multiply Lights[i].Direction by the view rotation and normalize for all
    // 5 slots. Static cameras with static lights make that work redundant —
    // we only recompute when either the view matrix or a light's world-space
    // direction/type changes.
    private readonly Vector3[] _cachedViewSpaceLightDirs = new Vector3[5];
    private Matrix4 _cachedLightUploadView;
    private readonly Vector3[] _cachedLightWorldDirs = new Vector3[5];
    private readonly int[] _cachedLightTypes = new int[5];
    private bool _hasCachedLightDirs;

    // Per-light arrow colors for the visualization gizmo (key=yellow, fill=cyan, rim=magenta).
    private static readonly Vector3[] _arrowColors =
    {
        new(0.2f, 0.2f, 0.2f),  // 0 ambient (unused for arrows)
        new(1.0f, 0.9f, 0.2f),  // 1 key   — yellow
        new(0.3f, 0.9f, 1.0f),  // 2 fill  — cyan
        new(1.0f, 0.3f, 0.9f),  // 3 rim   — magenta
        new(0.6f, 1.0f, 0.4f),  // 4 extra — green
    };

    /// <summary>Backlight color for hair rimlight.</summary>
    public Vector3 BacklightColor { get; set; } = new Vector3(0.6f, 0.5f, 0.4f);

    /// <summary>Background clear color (RGB 0-1).</summary>
    public Vector3 ClearColor { get; set; } = new Vector3(0.41f, 0.41f, 0.41f); // DimGray

    /// <summary>
    /// Draw over a transparent background instead of <see cref="ClearColor"/>, leaving coverage in
    /// the framebuffer's alpha: the frame is cleared to (0, 0, 0, 0), shapes drawn without blending
    /// write alpha 1 whatever their texture's alpha, and blended shapes add their alpha to what is
    /// under them. The colour that results is premultiplied by that alpha (an antialiased edge and a
    /// blended surface over nothing are both mixed with black). Off by default. The offscreen
    /// renderer sets it from <c>OffscreenRenderRequest.TransparentBackground</c> and returns straight
    /// alpha; a host drawing into its own framebuffer needs one with an alpha channel.
    /// <see cref="ClearColor"/> keeps its other meaning, the sky colour water reflects.
    /// </summary>
    public bool TransparentBackground { get; set; }

    /// <summary>Colour water surfaces reflect (times their water type's reflection colour). Null
    /// (the default) uses <see cref="ClearColor"/>, the scene's sky.</summary>
    public Vector3? SkyColor { get; set; }

    /// <summary>The sky's colour by elevation, for what sky-reflecting water reflects, or null (the
    /// default) for the single <see cref="SkyColor"/>. When set, such water reflects the gradient at
    /// the elevation of the reflected view ray, per pixel. See <see cref="SkyRender.SkyGradient"/>
    /// and RENDERING_PIPELINE.md, "Water".</summary>
    public SkyGradient? SkyGradient { get; set; }

    /// <summary>Point lights over every lit surface (diffuse only), or empty (the default). The
    /// shader takes the first <see cref="MaxPointLights"/>; a host orders them (for example nearest
    /// first). The engine gives each object its own few nearest lights; here every light reaches
    /// every surface within its radius. See RENDERING_PIPELINE.md, "Point lights".</summary>
    public List<PointLight> PointLights { get; } = new();

    /// <summary>The most point lights the shader reads.</summary>
    public const int MaxPointLights = 32;

    /// <summary>The most point lights that cast shadows (PointLight.CastsShadow) in one frame.</summary>
    public const int MaxShadowedPointLights = 4;

    /// <summary>Turn shapes under an <c>NiBillboardNode</c> toward the camera every draw, as the
    /// engine does (only meshes carrying <see cref="GlMesh.BillboardFrame"/>, which the effect-shader
    /// binding sets). On by default; off draws them in their authored pose. See RENDERING_PIPELINE.md,
    /// "Billboards".</summary>
    public bool Billboards { get; set; } = true;

    /// <summary>Distance fog over every lit surface, or null (the default) for none. A host
    /// supplies it from its scene (for Skyrim exteriors, the weather's fog colours and distances).
    /// See RENDERING_PIPELINE.md, "Distance fog".</summary>
    public DistanceFog? Fog { get; set; }

    /// <summary>The engine's image-space finish (HDR tone map and cinematic grade) over every lit
    /// surface and the clear colour, or null (the default) for the renderer's own path. When set it
    /// replaces the ACES tone map, the sRGB framebuffer encode and bloom, since the engine's output
    /// is already display-ready. A host supplies it from its scene (for Skyrim, the weather's or
    /// cell's IMGS). See RENDERING_PIPELINE.md, "Image space".</summary>
    public ImageSpaceFinish? ImageSpace { get; set; }

    // Texture units for terrain layers 0-7: the 2D units of samplers a terrain draw never reads
    // (skin, specular, face tint, detail, env mask, 2D env, glow), then 13. basic.frag declares
    // texture_layer0..7 to match.
    private static readonly int[] TerrainLayerUnits = { 2, 3, 4, 5, 7, 10, 12, 13 };
    private const int TerrainLayerNormalFirstUnit = 14;
    // A count, not a GL handle (byte keeps it out of the GL-handle disposal checks).
    private byte _terrainLayerNormalSlots;

    /// <summary>Uniform scale applied to the world-space mesh geometry via the
    /// model matrix — 1.0 is identity; 1.1 makes the scene 10% larger (the
    /// character tier uses it for NPC height). Meshes are already in world space, so this
    /// is applied in the model matrix rather than per-mesh.</summary>
    public float ModelScale { get; set; } = 1.0f;

    /// <summary>Seconds since the renderer's first frame — drives the water flow animation
    /// (the wave normal's UV scroll). Read by the shader as <c>u_time</c>.</summary>
    public float TimeSeconds { get; private set; }
    private System.Diagnostics.Stopwatch? _clock;

    // ===================================================================
    //  SECTION CLIP PLANE
    // ===================================================================

    /// <summary>
    /// The world-space section-clip plane, packed as (normal.xyz, -distance): a
    /// vertex survives when <c>dot(worldPos, normal) - distance &gt;= 0</c>. The
    /// identity value <c>(0,0,0,1)</c> is a constant +1 for every vertex, i.e. clip
    /// nothing, and is what <see cref="ClipEnabled"/>=false leaves in the uniform.
    ///
    /// <para>Composed by the host, not here: the axis is chosen once when the user arms Clip F / Clip B and then
    /// stays locked while the camera orbits, which is a UI decision the renderer has no
    /// business re-deriving per frame.</para>
    /// </summary>
    public Vector4 ClipPlane { get; set; } = new Vector4(0f, 0f, 0f, 1f);

    /// <summary>
    /// Whether <see cref="ClipPlane"/> is applied to scene geometry. Gates
    /// <c>GL_CLIP_DISTANCE0</c> around the four geometry passes (main, wireframe
    /// overlay, SSAO depth prepass, shadow depth) and nothing else.
    ///
    /// <para>Overlay gizmos — host overlay markers, lines and light arrows —
    /// are deliberately never clipped, so a pick you made
    /// on a now-hidden surface stays visible. They already draw with depth-test off
    /// for the same reason.</para>
    /// </summary>
    public bool ClipEnabled { get; set; }

    /// <summary>Draws the translucent quad + border marking where
    /// <see cref="ClipPlane"/> cuts. Purely cosmetic: clipping itself is driven by
    /// <see cref="ClipEnabled"/> and works with this off.</summary>
    public bool ShowClipPlaneVisual { get; set; }

    /// <summary>Fill / border color of the clip-plane visualization.</summary>
    public Vector3 ClipPlaneVisualColor { get; set; } = new Vector3(0.20f, 0.85f, 1.0f);

    /// <summary>Scratch buffer for the clip-plane quad (6 verts x 6 floats) and its
    /// 4-segment border, reused each frame to keep the render loop allocation-free.</summary>
    private readonly float[] _clipQuadScratch = new float[36];

    /// <summary>
    /// Enables GL_CLIP_DISTANCE0 for a geometry pass and pushes the plane onto the
    /// pass's shader. Every vertex shader reached between this and
    /// <see cref="EndClipPass"/> MUST write <c>gl_ClipDistance[0]</c> — a shader that
    /// leaves it unwritten while the clip distance is enabled yields an undefined
    /// clip result, not an unclipped one. Currently that means basic.vert,
    /// wireframe.vert, depth_only.vert, shadow_depth.vert and overlay_cutout_tint.vert.
    /// </summary>
    private void BeginClipPass(GlShaderProgram shader)
    {
        shader.SetVector4("u_clipPlane", ClipEnabled ? ClipPlane : new Vector4(0f, 0f, 0f, 1f));
        if (ClipEnabled) GL.Enable(EnableCap.ClipDistance0);
    }

    /// <summary>Disables GL_CLIP_DISTANCE0 after a geometry pass, so the overlay and
    /// full-screen post-process shaders (debug.vert, vertexcolor_unlit.vert, fullscreen.vert)
    /// — none of which write gl_ClipDistance — are never reached with it on.</summary>
    private void EndClipPass()
    {
        GL.Disable(EnableCap.ClipDistance0);
    }

    /// <summary>
    /// Creates a renderer set up for <paramref name="profile"/>. <see cref="RenderProfile.Scene"/>
    /// (the default) draws at full detail and starts from <see cref="SceneEnvironment.VanillaClearDay"/>
    /// (sky gradient, sun, ambient, distance fog and image space), which a host's own values
    /// override; <see cref="RenderProfile.Character"/> keeps the studio rig the character tier
    /// uses. See RENDERING_PIPELINE.md, "Scene defaults".
    /// </summary>
    public GlRenderer(RenderProfile profile = RenderProfile.Scene)
    {
        Profile = profile;
        // Default lighting: ambient + key + fill + rim
        Lights[0] = new LightData { Type = 1, Color = Vector3.One, Intensity = 0.2f };
        Lights[1] = new LightData { Type = 2, Direction = new Vector3(-0.4f, -0.7f, 0.6f), Color = Vector3.One, Intensity = 1.0f };
        Lights[2] = new LightData { Type = 2, Direction = new Vector3(0.5f, 0.3f, 1.0f), Color = Vector3.One, Intensity = 0.38f };
        Lights[3] = new LightData { Type = 2, Direction = new Vector3(0f, 0.5f, -1.0f), Color = Vector3.One, Intensity = 0.25f };
        if (profile == RenderProfile.Scene)
        {
            ApplyEnvironment(SceneEnvironment.VanillaClearDay);
            // The engine's lighting shader takes one directional light, the sun, with no studio
            // gain: a scene has no rim light and no daylight boost (RENDERING_PIPELINE.md, "Scene
            // defaults", for the in-game comparison). A host can turn either back on.
            Lights[3].Type = 0;
            DaylightBoost = false;
        }
    }

    /// <summary>The profile this renderer was created for (see <see cref="RenderProfile"/>).</summary>
    public RenderProfile Profile { get; }

    /// <summary>
    /// Sets the scene-supplied parts of the frame from <paramref name="environment"/>: the clear
    /// colour, the sky colour and gradient water reflects, the sun (key light: direction, colour x
    /// intensity), the ambient (colour, intensity 1), distance fog and the image-space finish. The
    /// fill light is turned off (the engine has none); the rim slot is left as it is. Any of these
    /// can be set again afterwards, one property at a time.
    /// </summary>
    public void ApplyEnvironment(SceneEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ClearColor = environment.Background;
        SkyColor = environment.SkyColor;
        SkyGradient = environment.SkyGradient;
        Lights[0].Color = environment.AmbientColor;
        Lights[0].Intensity = 1f;
        SetKeyLight(environment.SunAzimuthDegrees, environment.SunElevationDegrees, environment.SunIntensity, environment.SunColor);
        SetFillLight(315f, 20f, 0f, Vector3.One);
        Fog = environment.Fog;
        ImageSpace = environment.ImageSpace;
    }

    /// <summary>
    /// Initializes OpenGL state and compiles shaders. Must be called after GL context is available.
    /// </summary>
    public void Initialize(string? shaderDirectory)
    {
        if (_initialized) return;

        GlCapabilities.Refresh();
        GlShaderProgram.ResetCurrentProgram();   // fresh context: the current-program tracker is stale
        _geometryPool = new GlGeometryPool();
        _currentVao = -1;

        // SHADER EDITING WARNING: basic.vert/basic.frag must be pure ASCII,
        // even inside comments. Non-ASCII bytes (em-dash —, curly quotes “ ”,
        // ellipsis …, NBSP, etc.) make the GLSL compiler emit a misleading
        // "unexpected $end at token <EOF>" with no line number. See
        // GlShaderProgram class remarks. Keep this note across refactors.
        _shader = GlShaderProgram.Load(shaderDirectory, "basic.vert", "basic.frag");

        // Set texture unit bindings (these don't change)
        _shader.Use();
        SetupBasicShaderUnits(_shader);

        // The MDI variant of the same shader: the per-draw model matrix comes from a
        // shader storage buffer indexed by gl_BaseInstance + gl_DrawID instead of the
        // u_model uniform, so a whole material batch is one glMultiDrawElementsIndirect.
        // Compiled only when the context supports every piece (GL 4.3 core or the
        // extensions; gl_BaseInstance is 4.6 core / ARB_shader_base_instance).
        bool mdi = GlCapabilities.IsAtLeast43 && GlCapabilities.HasMultiDrawIndirect
            && GlCapabilities.HasShaderDrawParameters && GlCapabilities.HasShaderBaseInstance
            && GlCapabilities.HasShaderStorageBuffers;
        if (mdi)
        {
            // gl_DrawID / gl_BaseInstance are 4.6-core: NVIDIA's compiler rejects them
            // under #version 330 even with the extension directives, so the variant
            // compiles as 460 where the context has it, 430 + extensions otherwise.
            // A compile failure (driver quirk) falls back to the per-mesh path rather
            // than taking the renderer down.
            try
            {
                string version = GlCapabilities.IsAtLeast46 ? "#version 460 core" : "#version 430 core";
                string extensions = GlCapabilities.IsAtLeast46 ? "" :
                    "#extension GL_ARB_shader_draw_parameters : require\n" +
                    "#extension GL_ARB_shader_base_instance : require\n";
                _shaderMdi = GlShaderProgram.LoadWithDefines(shaderDirectory, "basic.vert", "basic.frag",
                    version, extensions + "#define USE_MDI 1\n");
                _shaderMdi.Use();
                SetupBasicShaderUnits(_shaderMdi);
            }
            catch (Exception)
            {
                _shaderMdi?.Dispose();
                _shaderMdi = null;
            }
        }

        GL.Enable(EnableCap.DepthTest);
        // LEQUAL, not the GL default LESS: hair ships as two coincident copies
        // of the same strand geometry — an aggressive alpha-TEST pass that
        // writes depth (the opaque core) and an alpha-BLEND pass drawn after it
        // that supplies the color and soft edges. The blend twin sits at
        // exactly the depth its test twin wrote, so under LESS every interior
        // fragment z-rejects and only the sub-threshold edge strands survive —
        // observed as a hair NIF whose two twins carried different baked tints
        // rendering the test twin's color with edge-only highlights of the
        // blend twin's, while in-game showed the blend twin's color throughout.
        // LEQUAL lets the later pass repaint its own prepass, matching the
        // engine and NifSkope. Within each pass, later coincident draws win —
        // NIF block order, the author-intended layering.
        GL.DepthFunc(DepthFunction.Lequal);
        GL.Enable(EnableCap.CullFace);
        GL.CullFace(CullFaceMode.Back);

        // Smooth filtering across cubemap face seams. Implicit on most modern
        // drivers in core 3.2+, but enable explicitly so the cubemap edge
        // interpolation is consistent across vendors.
        GL.Enable(EnableCap.TextureCubeMapSeamless);

        // 1x1 opaque-black fallback cubemap. Bound to unit 6 whenever the
        // active mesh has no real cubemap envmap, so the samplerCube uniform
        // is always backed by a complete cube target.
        _defaultBlackCubemap = GL.GenTexture();
        GL.BindTexture(TextureTarget.TextureCubeMap, _defaultBlackCubemap);
        byte[] blackPixel = { 0, 0, 0, 255 };
        var faceTargets = new[]
        {
            TextureTarget.TextureCubeMapPositiveX,
            TextureTarget.TextureCubeMapNegativeX,
            TextureTarget.TextureCubeMapPositiveY,
            TextureTarget.TextureCubeMapNegativeY,
            TextureTarget.TextureCubeMapPositiveZ,
            TextureTarget.TextureCubeMapNegativeZ,
        };
        foreach (var target in faceTargets)
        {
            GL.TexImage2D(target, 0, PixelInternalFormat.Rgba8,
                1, 1, 0, PixelFormat.Bgra, PixelType.UnsignedByte, blackPixel);
        }
        GL.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureMinFilter,
            (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureMagFilter,
            (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureWrapS,
            (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureWrapT,
            (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.TextureCubeMap, TextureParameterName.TextureWrapR,
            (int)TextureWrapMode.ClampToEdge);

        // Debug (line-based) shader for the key-light arrow gizmo
        _debugShader = GlShaderProgram.Load(shaderDirectory, "debug.vert", "debug.frag");

        // Vertex-colour overlay shader — reads position + normal + per-vertex color
        // (locations 0/1/2) from the dedicated VAO and paints each vertex by its
        // color unlit (see DrawOverlayVertexColorTriangles / vertexcolor_unlit.frag).
        _vertexColorShader = GlShaderProgram.Load(shaderDirectory, "vertexcolor_unlit.vert", "vertexcolor_unlit.frag");

        // Wireframe shader — reads position (location 0) from the standard mesh
        // VAO and draws a flat-colored edge overlay on top of the solid mesh.
        _wireframeShader = GlShaderProgram.Load(shaderDirectory, "wireframe.vert", "wireframe.frag");
        _outlineShader = GlShaderProgram.Load(shaderDirectory, "outline.vert", "outline.frag");
        _outlineCompositeShader = GlShaderProgram.Load(shaderDirectory, "fullscreen.vert", "outline_composite.frag");

        // Cut-out-aware overlay tint: reads position, normal, texcoord and vertex colour from the
        // standard mesh VAO and discards what the shape's alpha test / blend would cut out (see
        // DrawOverlayCutoutTint).
        _cutoutTintShader = GlShaderProgram.Load(shaderDirectory, "overlay_cutout_tint.vert", "overlay_cutout_tint.frag");

        // Sky (GlRenderer.Sky): the dome pass into the sky buffer, then the composite into the frame.
        _skyShader = GlShaderProgram.Load(shaderDirectory, "fullscreen.vert", "sky.frag");
        _skyCompositeShader = GlShaderProgram.Load(shaderDirectory, "fullscreen.vert", "sky_composite.frag");
        _skyCloudShader = GlShaderProgram.Load(shaderDirectory, "fullscreen.vert", "sky_cloud.frag");
        _skyCardShader = GlShaderProgram.Load(shaderDirectory, "sky_cloud_card.vert", "sky_cloud_card.frag");

        // Shadow-depth shader — reads position + texcoords (locations 0, 2)
        // from the standard mesh VAO, transforms by u_lightViewProj, and
        // emits depth-only output (no color attachment on the shadow FBO).
        // Alpha-test path samples the diffuse texture and discards
        // transparent texels so hair / brow strands cast strand-shaped
        // shadows instead of solid card-shaped occluders.
        _shadowShader = GlShaderProgram.Load(shaderDirectory, "shadow_depth.vert", "shadow_depth.frag");
        _shadowShader.Use();
        _shadowShader.SetInt("texture_diffuse", 0);

        // Depth-only shader for the SSAO depth pre-pass. Same alpha-test
        // logic as shadow_depth but renders from the camera's POV
        // (separate u_view + u_projection uniforms instead of a
        // pre-multiplied light view-proj matrix).
        _depthOnlyShader = GlShaderProgram.Load(shaderDirectory, "depth_only.vert", "depth_only.frag");
        _depthOnlyShader.Use();
        _depthOnlyShader.SetInt("texture_diffuse", 0);

        // SSAO post-process shader. Reads u_depthTex (unit 0) +
        // u_normalTex (unit 1) + u_noiseTex (unit 2), writes per-pixel
        // occlusion factor. The normal G-buffer comes from the depth
        // prepass so the hemisphere orients off smooth interpolated
        // vertex normals (not faceted dFdx/dFdy reconstruction).
        _ssaoShader = GlShaderProgram.Load(shaderDirectory, "fullscreen.vert", "ssao.frag");
        _ssaoShader.Use();
        _ssaoShader.SetInt("u_depthTex", 0);
        _ssaoShader.SetInt("u_normalTex", 1);
        _ssaoShader.SetInt("u_noiseTex", 2);

        // SSAO blur post-pass. Reads the raw SSAO texture (unit 0),
        // averages a 4x4 neighborhood per pixel to cancel the noise
        // tile pattern, writes the smoothed result. Always runs
        // between ComputeSsao and the main pass when SSAO is on.
        _ssaoBlurShader = GlShaderProgram.Load(shaderDirectory, "fullscreen.vert", "ssao_blur.frag");
        _ssaoBlurShader.Use();
        _ssaoBlurShader.SetInt("u_ssaoTex", 0);
        _ssaoBlurShader.SetInt("u_depthTex", 1);

        // Bloom post-process shader (bright-pass + separable blur + composite
        // scale, selected by u_pass). Single sampler on unit 0.
        _bloomShader = GlShaderProgram.Load(shaderDirectory, "fullscreen.vert", "bloom.frag");
        _bloomShader.Use();
        _bloomShader.SetInt("u_tex", 0);

        // basic.frag samples the AO map via texture unit 9 (8 is the
        // shadow map, 0..7 are the standard material slots, 10 is the 2D
        // envmap). Unit 11 carries the prepass depth so hair fragments can
        // measure the gap to the opaque surface behind them and fade out
        // background AO (see SsaoHairGap).
        _shader.Use();
        _shader.SetInt("u_ssaoMap", 9);
        _shader.SetInt("u_ssaoDepthTex", 11);

        // Pre-compute the hemispheric sample kernel + a 4x4 noise tile.
        // Done once at init since neither depends on the scene.
        BuildSsaoKernel();
        BuildSsaoNoiseTexture();

        _debugVao = GL.GenVertexArray();
        _debugVbo = GL.GenBuffer();
        BindVao(_debugVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _debugVbo);
        // Vertex layout: position(3) + normal(3) = 6 floats per vertex.
        int stride = 6 * sizeof(float);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, 0);
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, stride, 3 * sizeof(float));
        GL.EnableVertexAttribArray(1);
        BindVao(0);

        // Wide-line capability probe. A forward-compatible core context (the offscreen renderer's
        // GameWindow) rejects glLineWidth > 1 with GL_INVALID_VALUE and keeps drawing 1 px lines, so
        // overlay lines switch to CPU-expanded quads there (see DrawOverlayLines).
        while (GL.GetError() != ErrorCode.NoError) { }
        GL.LineWidth(2.0f);
        _wideLinesSupported = GL.GetError() != ErrorCode.InvalidValue;
        GL.LineWidth(1.0f);
        // DrawOverlayLines' scratch buffer: sized for the quad expansion (6 verts per segment),
        // which every width above 1 px now takes. Allocated here rather than only in
        // BeginOverlayLinePass, which overlay implementors need not call.
        _lineScratch = new float[36];

        // Vertex-colour VAO: position(3) + normal(3) + color(3) = 9 floats per vertex.
        // The normal is carried for layout parity with the debug VAO/emit path even
        // though vertexcolor_unlit.frag is unlit, so a later lit variant needs no re-plumbing.
        _vertexColorVao = GL.GenVertexArray();
        _vertexColorVbo = GL.GenBuffer();
        BindVao(_vertexColorVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _vertexColorVbo);
        int vertexColorStride = 9 * sizeof(float);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, vertexColorStride, 0);
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, vertexColorStride, 3 * sizeof(float));
        GL.EnableVertexAttribArray(1);
        GL.VertexAttribPointer(2, 3, VertexAttribPointerType.Float, false, vertexColorStride, 6 * sizeof(float));
        GL.EnableVertexAttribArray(2);
        BindVao(0);

        // Fullscreen-quad VAO for post-process passes (SSAO etc.). The
        // fullscreen.vert generates positions from gl_VertexID alone, so
        // no VBO is needed - we just need a non-zero VAO bound for the
        // glDrawArrays(TRIANGLES, 0, 3) call to be valid in core profile.
        _ssaoFullscreenVao = GL.GenVertexArray();

        // Distant-LOD loaded-cell cut: the three vertex shaders that draw LOD sample the cell texture.
        _lodCutAvailable = GL.GetInteger(GetPName.MaxCombinedTextureImageUnits) > LodCellUnit;
        foreach (var program in new[] { _shader, _shadowShader, _depthOnlyShader })
        {
            if (program is null) continue;
            program.Use();
            program.SetInt("u_lodCells", LodCellUnit);
            program.SetInt("u_lodCut", 0);
        }
        lock (_lodCellsLock) _lodCellsDirty = true;   // (re)upload the current set on this context

        _initialized = true;
        _currentVao = -1;
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  DISTANT LOD: LOADED-CELL CUT AT DRAW TIME
    // ═══════════════════════════════════════════════════════════════════════

    private int _lodCellTex = -1;
    private Vector4 _lodCellRect;               // south-west cell xy, size zw (0 size: none loaded)
    private (int X, int Y)[] _lodCells = [];
    private bool _lodCellsDirty;
    private bool _lodCutAvailable;
    private readonly object _lodCellsLock = new();

    /// <summary>
    /// The exterior cells drawn at full detail, under which distant LOD built without a baked cut
    /// (<see cref="World.LodMeshPart.LiveCut"/>, <see cref="GlMesh.LodCut"/>) is hidden at draw time:
    /// terrain LOD vertices strictly inside the loaded area are lowered by 230 model units, as the
    /// engine's LOD landscape vertex shader does, and LOD triangles (terrain lying in one cell, object,
    /// tree and water triangles by their owner cell) in a loaded cell are dropped. Nothing is rebuilt or
    /// re-uploaded but a one-byte-per-cell texture over the set's bounding box. Callable from any thread
    /// at any time; it takes effect at the next <see cref="Render"/>. Add a cell's full terrain before
    /// listing it here, or the area shows a hole for the frames between. Empty: nothing is cut.
    /// </summary>
    public void SetLodLoadedCells(IEnumerable<(int X, int Y)> cells)
    {
        var copy = new HashSet<(int X, int Y)>(cells).ToArray();
        lock (_lodCellsLock) { _lodCells = copy; _lodCellsDirty = true; }
    }

    /// <summary>
    /// The distant LOD kinds drawn (<see cref="GlMesh.DistantLod"/>): terrain, objects, trees, water.
    /// A mesh of a kind left out is skipped by every pass, with nothing rebuilt. Settable from any
    /// thread at any time; it takes effect at the next <see cref="Render"/>. Default: all.
    /// </summary>
    public World.LodKinds LodVisibleKinds
    {
        get => _lodVisibleKinds;
        set => _lodVisibleKinds = value;
    }
    private volatile World.LodKinds _lodVisibleKinds = World.LodKinds.All;

    /// <summary>The cells last passed to <see cref="SetLodLoadedCells"/>.</summary>
    public IReadOnlyList<(int X, int Y)> LodLoadedCells { get { lock (_lodCellsLock) return _lodCells; } }

    // GL thread, start of Render: upload a changed cell set and bind the texture for the frame.
    private void ApplyLodLoadedCells()
    {
        if (!_lodCutAvailable) return;
        (int X, int Y)[]? cells = null;
        lock (_lodCellsLock) if (_lodCellsDirty) { cells = _lodCells; _lodCellsDirty = false; }
        if (cells is not null)
        {
            if (cells.Length == 0) _lodCellRect = Vector4.Zero;
            else
            {
                int x0 = int.MaxValue, y0 = int.MaxValue, x1 = int.MinValue, y1 = int.MinValue;
                foreach (var (x, y) in cells) { x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x); y1 = Math.Max(y1, y); }
                int w = x1 - x0 + 1, h = y1 - y0 + 1;
                var bytes = new byte[w * h];
                foreach (var (x, y) in cells) bytes[(y - y0) * w + (x - x0)] = 255;
                if (_lodCellTex == -1)
                {
                    _lodCellTex = GL.GenTexture();
                    InvalidateTextureBindCache();
                    GL.BindTexture(TextureTarget.Texture2D, _lodCellTex);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
                    GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
                }
                GL.BindTexture(TextureTarget.Texture2D, _lodCellTex);
                GL.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
                GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.R8, w, h, 0, PixelFormat.Red, PixelType.UnsignedByte, bytes);
                GL.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
                _lodCellRect = new Vector4(x0, y0, w, h);
            }
        }
        if (_lodCellTex != -1)
        {
            BindTexture2D(LodCellUnit, _lodCellTex);
        }
    }

    // Per draw, in each pass whose vertex shader carries the cut: the mesh's mode, or off.
    private void SetLodCutUniforms(GlShaderProgram shader, GlMesh mesh)
    {
        bool on = _lodCutAvailable && mesh.LodCut != LodCutMode.None && mesh.LodCellVbo != 0 && _lodCellRect.Z > 0;
        shader.SetInt("u_lodCut", on ? (int)mesh.LodCut : 0);
        if (!on) return;
        shader.SetFloat("u_lodSink", mesh.LodTerrainSink);
        shader.SetVector4("u_lodCellRect", _lodCellRect);
    }

    // ---- Phase 1 performance instrumentation ----
    // Per-frame draw-call and culling counters, reset at the top of Render() and
    // valid after it returns. DrawCallsMain counts the four solid passes (opaque,
    // alpha-test, alpha-blend, hidden-surface tint); the shadow counters count
    // sun + point-face depth draws; DrawCallsDepthPrepass counts the SSAO/water
    // depth prepass. CulledMain / CulledShadow count meshes skipped by frustum or
    // light-radius tests before any GL work.
    public int DrawCallsMain { get; private set; }
    public int DrawCallsShadowSun { get; private set; }
    public int DrawCallsShadowPoint { get; private set; }
    public int DrawCallsDepthPrepass { get; private set; }
    public int CulledMain { get; private set; }
    public int CulledShadow { get; private set; }
    /// <summary>CPU time of the last <see cref="Render"/> call (issuing the GL
    /// calls), in milliseconds. GPU time is the host's <see cref="Viewing.FrameStats"/> job.</summary>
    public double LastRenderCpuMs { get; private set; }

    /// <summary>Forces the sun and point-light shadow maps to re-render every frame,
    /// bypassing the dirty-flag check. Escape hatch for hosts that mutate mesh render
    /// state the shadow signature cannot see, and for parity testing.</summary>
    public bool AlwaysRenderShadows { get; set; }

    /// <summary>The texture-unit bindings and terrain slot setup both basic-shader
    /// variants share (the plain program and the MDI variant).</summary>
    private void SetupBasicShaderUnits(GlShaderProgram shader)
    {
        shader.SetInt("texture_diffuse", 0);
        shader.SetInt("texture_normal", 1);
        shader.SetInt("texture_skin", 2);
        shader.SetInt("texture_specular", 3);
        shader.SetInt("texture_face_tint", 4);
        shader.SetInt("texture_detail", 5);
        // Unit 6 carries the cubemap environment map (samplerCube). Unit 10
        // carries the 2D sphere-map fallback (sampler2D) used for mod-shipped
        // panoramic envmaps that aren't packaged as DDS cubemaps. The shader
        // chooses between them per-mesh via the is_env_map_2d flag.
        shader.SetInt("texture_envmap", 6);
        shader.SetInt("texture_envmap_2d", 10);
        shader.SetInt("texture_envmask", 7);
        shader.SetInt("u_shadowMap", 8);
        shader.SetInt("u_pointShadowMaps", PointShadowUnit);
        // Unit 12: glow map (units 8/9/11 are shadow / SSAO blur / depth prepass).
        shader.SetInt("texture_glow", 12);
        // Terrain layer diffuses reuse the 2D units terrain never samples, plus unit 13.
        for (int i = 0; i < TerrainLayerUnits.Length; i++)
            shader.SetInt("texture_layer" + i, TerrainLayerUnits[i]);
        // Terrain layer normal maps on units 14-21, as many as the context has (GL 3.3 guarantees
        // only 16; most GPUs report 32). Layers past the limit draw with the base normal only.
        int maxUnits = GL.GetInteger(GetPName.MaxTextureImageUnits);
        _terrainLayerNormalSlots = (byte)Math.Clamp(maxUnits - TerrainLayerNormalFirstUnit, 0, World.TerrainQuadrant.MaxLayers);
        for (int i = 0; i < World.TerrainQuadrant.MaxLayers; i++)
            shader.SetInt("texture_layer_normal" + i, i < _terrainLayerNormalSlots ? TerrainLayerNormalFirstUnit + i : 0);
    }

    /// <summary>Frustum-culls the main passes and the depth prepass against the camera
    /// (Phase 1). Off restores the submit-everything path — the fallback for hosts that
    /// mutate mesh state the bounds cannot see, and for isolating culling artifacts.</summary>
    public bool EnableFrustumCulling { get; set; } = true;

    /// <summary>Batches the opaque and alpha-test passes' pooled meshes by material and
    /// draws each batch with one glMultiDrawElementsIndirect (GL 4.3+; the per-mesh path
    /// stays for everything else and as the fallback). Default true; effective only when
    /// the context supports every piece (checked at Initialize).</summary>
    public bool EnableMultiDrawIndirect { get; set; } = true;

    /// <summary>Draws editor marker shapes (<see cref="GlMesh.IsEditorMarker"/> — the
    /// Creation Kit's pick handles, which the game never draws). Default false: the
    /// game-accurate view. The shapes stay registered and pickable either way; this toggle
    /// only decides whether they render, so a host can reveal them (an editor's "show
    /// markers" mode) without touching the meshes.</summary>
    public bool ShowEditorMarkers { get; set; }

    /// <summary>Draws the shapes of references the game would not enable at start
    /// (<see cref="GlMesh.IsInitiallyDisabled"/> — the initially disabled flag, or an
    /// enable-parent chain that resolves disabled). Default false: the game-accurate view.
    /// While off the shapes are also unpickable and cast no shadows, like hidden markers;
    /// an editor's "show disabled references" mode turns them on without a reload.</summary>
    public bool ShowDisabledRefs { get; set; }

    /// <summary>Draws the water surfaces (<see cref="GlMesh.IsWater"/> — the cell's water
    /// quads and the LOD water). Default true: the game-accurate view. While off the water
    /// meshes stay registered (and pickable, so an editor can still select a water node);
    /// this toggle only decides whether they render.</summary>
    public bool ShowWater { get; set; } = true;

    /// <summary>Draws the grass (instanced grass meshes, <see cref="GlMesh.IsGrass"/>).
    /// Default true: the game-accurate view. While off grass meshes stay registered (so a
    /// host can still toggle them back) and simply do not render.</summary>
    public bool ShowGrass { get; set; } = true;

    /// <summary>Light the scene (ambient, directional, point lights, environment maps).
    /// Default true. Off renders every mesh fullbright — the finished albedo with no light
    /// shading — so an editor can read the geometry without the lighting.</summary>
    public bool EnableLighting { get; set; } = true;

    // ---- MDI batching state ----
    private GlShaderProgram? _shaderMdi;
    private int _mdiMatrixBuffer = -1;
    private int _mdiCommandBuffer = -1;
    private float[] _mdiMatrices = [];
    private uint[] _mdiCommands = [];
    private int _mdiCapacity;
    // Material-key interning (context lifetime) and the per-frame batch grouping.
    private readonly Dictionary<GlDrawBatching.KeyEntry, int> _materialKeys = new();
    private readonly Dictionary<int, List<GlMesh>> _mdiBatches = new();
    private readonly List<int> _mdiUsedBatches = new();
    /// <summary>Material batches the last frame's MDI passes drew (diagnostic: the
    /// draw-call reduction is visible as batches ≪ meshes).</summary>
    public int MdiBatchesLastFrame { get; private set; }

    private bool MdiActive => EnableMultiDrawIndirect && _shaderMdi != null && _geometryPool != null;

    // Shadow-map dirty tracking: a hash over everything the shadow depth passes
    // read (lights, mesh set, per-mesh transforms and caster-relevant state,
    // ModelScale, clip plane). When it matches the previous frame the depth maps
    // are still valid and both shadow passes are skipped entirely. Reset by
    // ForgetResourcesFromDeadContext (context death invalidates the textures too).
    private ulong _shadowSignature;
    private bool _hasShadowSignature;
    private System.Diagnostics.Stopwatch? _renderStopwatch;

    public void AddMesh(GlMesh mesh)
    {
        _meshes.Add(mesh);
        _meshListVersion++;
        AdoptIntoPool(mesh);
    }

    /// <summary>Moves a plain mesh's buffers into the shared geometry pool: one VAO
    /// bind per pass instead of one per mesh, and thousands of buffer objects become
    /// ranges in two shared ones. Meshes with extra per-mesh attribute streams
    /// (terrain layer weights, LOD cells, grass instances) keep their own VAO — their
    /// streams are uploaded before the mesh reaches the renderer, so adoption here
    /// never races them. The one-time readback is paid at scene install.</summary>
    private void AdoptIntoPool(GlMesh mesh)
    {
        if (_geometryPool == null || mesh.IsDisposed || mesh.IsPooled) return;
        if (mesh.LayerWeightVbo != 0 || mesh.InstanceVbo != 0 || mesh.LodCellVbo != 0) return;
        mesh.AdoptIntoPool(_geometryPool);
    }

    public void RemoveMesh(GlMesh mesh)
    {
        _meshes.Remove(mesh);
        _meshListVersion++;
    }

    public void ClearMeshes()
    {
        foreach (var mesh in _meshes)
            mesh.Dispose();
        _meshes.Clear();
        _meshListVersion++;
    }

    public IReadOnlyList<GlMesh> Meshes => _meshes;

    /// <summary>The shared geometry pool plain meshes upload into (null before
    /// <see cref="Initialize"/>). Pass it to <see cref="GlMeshFactory.Create"/> so meshes
    /// upload straight into the pool — no private buffers and no adoption readback at
    /// AddMesh time. Meshes that will gain terrain layer weights, LOD cells or grass
    /// instances must not use it.</summary>
    public GlGeometryPool? GeometryPool => _geometryPool;

    /// <summary>Optional diagnostic sink for one-shot GL-state dumps emitted at
    /// the top of <see cref="Render"/>. Hosts wire this to their per-render
    /// capture file so renderer-side state (GL_FRAMEBUFFER_SRGB, viewport,
    /// bound FBO, color-attachment format) lands alongside the host-side
    /// resolver / lighting / material trace. Null = no emission.
    /// Re-binding the sink (new capture session) re-arms the one-shot dumps so
    /// each capture file gets its own GL-state + draw-list trace.</summary>
    public Action<string>? DiagnosticLog
    {
        get => _diagnosticLog;
        set
        {
            _diagnosticLog = value;
            _glStateLogged = false;
            _drawListLogged = false;
        }
    }
    private Action<string>? _diagnosticLog;

    /// <summary>
    /// Renders all meshes with the given camera matrices.
    /// </summary>
    public void Render(OrbitCamera camera, int viewportWidth, int viewportHeight)
    {
        if (!_initialized || _shader == null) return;
        if (viewportWidth <= 0 || viewportHeight <= 0) return;
        _clock ??= System.Diagnostics.Stopwatch.StartNew();
        TimeSeconds = (float)_clock.Elapsed.TotalSeconds;
        // The scene arms depth test, cull face and the LEQUAL depth function once at init
        // and every pass relies on them staying set. A host overlay that draws between
        // frames (a native toolbar) can leak a disable; re-arm here so one leaked frame can
        // never turn into every later frame rendering without depth.
        GL.Enable(EnableCap.DepthTest);
        GL.DepthFunc(DepthFunction.Lequal);
        GL.Enable(EnableCap.CullFace);
        GL.CullFace(CullFaceMode.Back);

        // Phase 1 perf: reset the per-frame counters and the texture-bind cache.
        // The cache reset is deliberate every frame: texture creation outside the
        // draw loops (material binder, FBO setup between frames) can rebind units
        // without going through BindTexture, and the win we care about is within
        // a frame anyway.
        DrawCallsMain = 0;
        DrawCallsShadowSun = 0;
        DrawCallsShadowPoint = 0;
        DrawCallsDepthPrepass = 0;
        MdiBatchesLastFrame = 0;
        CulledMain = 0;
        CulledShadow = 0;
        InvalidateTextureBindCache();
        _currentVao = -1;
        (_renderStopwatch ??= new System.Diagnostics.Stopwatch()).Restart();

        // Host partition hiding (GlMesh.HiddenPartitionSlots) is applied here, on the GL thread,
        // before any pass draws. A no-op for every mesh whose mask did not change.
        var lodKinds = LodVisibleKinds;
        foreach (var mesh in _meshes)
        {
            mesh.ApplyHiddenPartitionSlots();
            mesh.LodKindHidden = mesh.DistantLod is { } kind && (lodKinds & (World.LodKinds)(1 << (int)kind)) == 0;
        }
        ApplyLodLoadedCells();

        EmitGlStateDiagnostic(viewportWidth, viewportHeight);
        EmitDrawListDiagnostic();

        // Camera matrices (computed up here so the pre-passes share them
        // with the main pass below).
        var modelMat = Matrix4.CreateScale(ModelScale);
        float aspectPre = (float)viewportWidth / viewportHeight;
        var viewMatPre = camera.GetViewMatrix();
        var projMatPre = camera.GetProjectionMatrix(aspectPre);
        // The camera's position and axes for billboards: rows of the inverse view matrix (OpenTK
        // row vectors; the camera looks down its -Z).
        try
        {
            var camToWorld = viewMatPre.Inverted();
            _billboardEye = camToWorld.Row3.Xyz;
            _billboardUp = camToWorld.Row1.Xyz;
            _billboardBack = camToWorld.Row2.Xyz;
        }
        catch (InvalidOperationException) { }

        // Phase 1 perf: one frustum + culled draw list per frame, shared by the
        // main passes and the depth prepass. _visibleMain keeps NIF block order
        // (the blend pass's decal layering reads it); _visibleSorted reorders by
        // diffuse texture for the opaque/alpha-test passes only.
        _frameModel = modelMat;
        var cameraFrustum = Frustum.Extract(viewMatPre * projMatPre);
        BuildVisibleLists(cameraFrustum);

        // Pre-passes (shadow + SSAO) run BEFORE the main FBO is rebound,
        // so we capture the host's bound FBO once and restore at the end.
        // Per-pixel water depth (GlMesh.WaterSceneDepth) needs the opaque scene's depth: the
        // ambient-occlusion depth prepass provides it, so run that prepass for water too.
        bool waterDepth = false;
        foreach (var m in _meshes)
            if (m.IsWater && m.WaterSceneDepth && ShowWater && m.ShouldRender) { waterDepth = true; break; }
        bool pointShadows = false;
        for (int i = 0; i < Math.Min(PointLights.Count, MaxPointLights); i++)
            if (PointLights[i].CastsShadow) { pointShadows = true; break; }
        bool needsHostFboRestore = EnableShadows || EnableAmbientOcclusion || waterDepth || pointShadows;
        int hostFbo = 0;
        if (needsHostFboRestore)
        {
            GL.GetInteger(GetPName.DrawFramebufferBinding, out hostFbo);
        }

        // Shadow depth pre-pass. Both shadow passes are skipped entirely when
        // nothing that feeds them changed since the last frame (lights, mesh
        // set, transforms, caster state, clip plane) - the depth maps from the
        // previous frame are still valid. AlwaysRenderShadows bypasses this.
        ulong shadowSig = ComputeShadowSignature();
        bool shadowsDirty = AlwaysRenderShadows || !_hasShadowSignature || shadowSig != _shadowSignature;
        _shadowSignature = shadowSig;
        _hasShadowSignature = true;
        if (EnableShadows)
        {
            ComputeLightViewProj();
            if (shadowsDirty) RenderShadowDepthPass(ref modelMat);
        }
        // Point-light shadow cube maps (PointLight.CastsShadow).
        if (shadowsDirty) RenderPointShadowPasses(ref modelMat);

        // SSAO depth pre-pass + post-process. Two passes: first renders
        // depth from the camera POV (so basic.frag's screen-space SSAO
        // sample matches the visible silhouette), then runs the SSAO
        // shader to compute the per-pixel occlusion factor.
        if (EnableAmbientOcclusion)
        {
            RenderDepthPrepass(ref modelMat, ref viewMatPre, ref projMatPre,
                viewportWidth, viewportHeight, cameraFrustum);
            ComputeSsao(ref projMatPre, viewportWidth, viewportHeight);
            BlurSsao(ref projMatPre, viewportWidth, viewportHeight);
        }
        else if (waterDepth)
        {
            // Alpha-tested shapes count here: a cutout rock or riverbed under the water is what the
            // water's depth is measured to (the SSAO prepass leaves them out for its own reasons).
            RenderDepthPrepass(ref modelMat, ref viewMatPre, ref projMatPre,
                viewportWidth, viewportHeight, cameraFrustum, includeAlphaTest: true);
        }

        if (needsHostFboRestore)
        {
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, hostFbo);
        }

        // Toggle sRGB framebuffer encoding alongside the tone-map shader
        // path. The tone-mapper outputs values in linear space; with
        // FRAMEBUFFER_SRGB enabled the GL driver gamma-encodes them on
        // write. Without the framebuffer flag the linear output would
        // display too dark (mid-tones crushed). Pairing must be
        // deterministic - never enable one without the other.
        if (EnableToneMapping && ImageSpace is null) GL.Enable(EnableCap.FramebufferSrgb);
        else GL.Disable(EnableCap.FramebufferSrgb);

        GL.Viewport(0, 0, viewportWidth, viewportHeight);
        // The image space finishes the whole frame in the engine, the sky included.
        var clear = ImageSpace?.Apply(ClearColor) ?? ClearColor;
        if (TransparentBackground) GL.ClearColor(0f, 0f, 0f, 0f);
        else GL.ClearColor(clear.X, clear.Y, clear.Z, 1f);
        GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
        if (Sky is { } sky && !TransparentBackground)
            DrawSky(sky, viewMatPre, projMatPre, viewportWidth, viewportHeight);

        // Camera matrices
        float aspect = (float)viewportWidth / viewportHeight;
        var view = camera.GetViewMatrix();
        var projection = camera.GetProjectionMatrix(aspect);
        // modelMat was already computed at the top of Render() so the
        // shadow pass could share it.
        ref var model = ref modelMat;

        // The frame-level uniforms both basic-shader variants need. The MDI variant
        // is a separate program object, so it gets the same push (its per-draw model
        // matrix comes from the SSBO instead of u_model, which stays identity there).
        var camPos = camera.GetEyePosition();
        void PushFrameUniforms(GlShaderProgram shader, ref Matrix4 model)
        {
        shader.Use();
        shader.SetBool("u_enableToneMapping", EnableToneMapping);
        shader.SetBool("u_imageSpaceEnabled", ImageSpace is not null);
        if (ImageSpace is { } isf)
        {
            shader.SetVector4("u_isParam", isf.ReinhardCoefficient, isf.ExposureRatio, isf.AdaptedLuminance, isf.OutputExponent);
            shader.SetVector4("u_isCinematic", isf.Saturation, isf.Brightness, isf.Contrast, 0f);
            shader.SetVector4("u_isTint", isf.TintColor.X, isf.TintColor.Y, isf.TintColor.Z, isf.TintAmount);
        }
        shader.SetBool("u_fogEnabled", Fog is not null);
        if (Fog is { } fog)
        {
            shader.SetVector3("u_fogNearColor", fog.NearColor.X, fog.NearColor.Y, fog.NearColor.Z);
            shader.SetVector3("u_fogFarColor", fog.FarColor.X, fog.FarColor.Y, fog.FarColor.Z);
            // The engine's FogParam: x = near / (far - near), y = 1 / (far - near), z = power, w = max.
            float range = MathF.Max(fog.Far - fog.Near, 1e-3f);
            shader.SetVector4("u_fogParam", fog.Near / range, 1f / range, fog.Power, fog.Max);
        }
        shader.SetBool("u_enableShadows", EnableShadows);
        shader.SetBool("u_unlit", !EnableLighting);
        shader.SetBool("u_softenShadowEdges", SoftenShadowEdges);
        shader.SetFloat("u_shadowPcfRadius", ShadowPcfRadius);
        shader.SetBool("u_enableAO", EnableAmbientOcclusion);
        shader.SetBool("u_enableEyeCatchlight", EnableEyeCatchlight);
        shader.SetBool("u_specularAchromatic", SpecularAchromatic);
        shader.SetBool("u_skinFaithfulSoftLight", SkinFaithfulSoftLight);
        shader.SetBool("u_tonemapHairRelief", TonemapHairRelief);
        shader.SetFloat("u_hairAlbedoCompensate", HairAlbedoCompensate);
        shader.SetBool("u_daylightBoost", DaylightBoost);
        shader.SetFloat("u_daylightBoostIntensity", DaylightBoostIntensity);
        shader.SetFloat("u_subsurfaceStrength", SubsurfaceStrength);
        shader.SetFloat("u_skinSaturationBoost", SkinSaturationBoost);
        // u_screenSize is consumed by both the SSAO sample lookup AND
        // the tone-mapping vignette, so push it on every
        // frame regardless of which toggles are on.
        shader.SetVector2("u_screenSize",
            (float)viewportWidth, (float)viewportHeight);
        shader.SetFloat("u_vignetteRadius", VignetteRadius);
        shader.SetFloat("u_vignetteIntensity", VignetteIntensity);
        shader.SetFloat("u_exposure", Exposure);
        shader.SetBool("u_skinTintApplyToFace", SkinTintApplyToFace);
        shader.SetInt("u_skinTintOperator", SkinTintOperator);
        shader.SetFloat("u_skinTintLerpStrength", SkinTintLerpStrength);
        shader.SetInt("u_vertexColorMode", VertexColorMultiplyMode);
        shader.SetInt("u_faceTintMode", FaceTintMode);
        shader.SetBool("u_faceTintMultiplyOnEmptyDetail", FaceTintMultiplyOnEmptyDetail);
        shader.SetBool("u_detailMapEngineStyle", UseEngineStyleDetailMap);
        if (EnableShadows && _shadowDepthTex != -1)
        {
            shader.SetMatrix4("u_lightViewProj", ref _lightViewProj);
            BindTexture2D(8, _shadowDepthTex);
        }
        if (EnableAmbientOcclusion && _ssaoBlurTex != -1)
        {
            // Bind the BLURRED AO map (not the raw _ssaoTex) so the main
            // shader doesn't see the noise-tile pattern.
            BindTexture2D(9, _ssaoBlurTex);
            // Prepass depth for the hair AO gap test in basic.frag.
            BindTexture2D(11, _depthPrepassDepthTex);
            shader.SetFloat("u_ssaoHairGap", SsaoHairGap);
        }
        _waterDepthBound = waterDepth && _depthPrepassDepthTex != -1;
        if (_waterDepthBound && !EnableAmbientOcclusion)
        {
            BindTexture2D(11, _depthPrepassDepthTex);
        }


        shader.SetMatrix4("u_model", ref model);
        _frameModel = model;
        shader.SetMatrix4("u_view", ref view);
        // World up (+Y) in view space, for the sky gradient's elevation (row 1 of the row-vector view matrix).
        var skyUpView = Vector3.Normalize(new Vector3(view.M21, view.M22, view.M23));
        shader.SetVector3("u_skyUpView", skyUpView.X, skyUpView.Y, skyUpView.Z);
        // Point lights (PointLights): view-space positions, once per frame.
        int pointCount = Math.Min(PointLights.Count, MaxPointLights);
        shader.SetInt("u_pointLightCount", pointCount);
        if (pointCount > 0)
        {
            var modelView = model * view;
            for (int i = 0; i < pointCount; i++)
            {
                var pl = PointLights[i];
                var pv = Vector3.TransformPosition(pl.Position, modelView);
                shader.SetVector4($"u_pointLightPos[{i}]", pv.X, pv.Y, pv.Z, pl.Radius * ModelScale);
                shader.SetVector3($"u_pointLightColor[{i}]", pl.Color.X, pl.Color.Y, pl.Color.Z);
                // Shadow cube layer (RenderPointShadowPasses), or -1; xyz = the light in world space.
                var pw = Vector3.TransformPosition(pl.Position, model);
                shader.SetVector4($"u_pointLightShadow[{i}]", pw.X, pw.Y, pw.Z, _pointShadowLayer[i]);
            }
        }
        if (_pointShadowTex != -1 && _pointShadowCount > 0)
        {
            BindTexture(PointShadowUnit, TextureTarget.TextureCubeMapArray, _pointShadowTex);
        }
        shader.SetMatrix4("u_projection", ref projection);
        // Inverse projection reconstructs view-space depth from the prepass
        // depth texture for the hair AO gap test (u_ssaoDepthTex, unit 11).
        var invProjMain = projection.Inverted();
        shader.SetMatrix4("u_invProjection", ref invProjMain);

        // World-space camera position for the cubemap-envmap reflection
        // direction (reflect(-(cameraPos - worldPos), worldNormal)). Pushed
        // once per frame; the orbit camera already exposes this so we don't
        // need to invert the view matrix. (camPos is declared above the local
        // function: the blend pass's distance sort uses it too.)
        shader.SetVector3("u_cameraPos", camPos.X, camPos.Y, camPos.Z);

        // Set light uniforms — transform directions to view space
        EnsureViewSpaceLightDirs(ref view);
        for (int i = 0; i < 5; i++)
        {
            string prefix = "lights[" + i + "].";
            shader.SetInt(prefix + "type", Lights[i].Type);
            if (Lights[i].Type == 2)
            {
                var viewDir = _cachedViewSpaceLightDirs[i];
                shader.SetVector3(prefix + "direction", viewDir.X, viewDir.Y, viewDir.Z);
            }
            shader.SetVector3(prefix + "color", Lights[i].Color.X, Lights[i].Color.Y, Lights[i].Color.Z);
            shader.SetFloat(prefix + "intensity", Lights[i].Intensity);
        }

        shader.SetVector3("u_backlightColor", BacklightColor.X, BacklightColor.Y, BacklightColor.Z);
        }
        PushFrameUniforms(_shader, ref model);
        if (_shaderMdi is { } mdiShader) PushFrameUniforms(mdiShader, ref model);


        // Arm the section-clip plane for the three geometry passes below. Cleared
        // again after pass 2, before the bloom post-process and the overlay gizmos.
        BeginClipPass(_shader);
        if (_shaderMdi is { } mdiClipShader) BeginClipPass(mdiClipShader);

        // Pass 0: Opaque meshes (no alpha test or blend)
        // Over a transparent background, passes 0 and 1 write alpha 1 (coverage).
        // Draws from _visibleSorted: the frustum-culled set ordered by diffuse
        // texture, so consecutive draws share texture binds.
        _shader.SetBool("u_opaqueAlpha", TransparentBackground);
        _shaderMdi?.SetBool("u_opaqueAlpha", TransparentBackground);
        GL.Disable(EnableCap.Blend);
        GL.DepthMask(true);
        foreach (var mesh in _visibleSorted)
        {
            if (!mesh.ShouldRender) continue;
            if (mesh.RenderAsWireframeFallback) continue;
            if (mesh.UseAlphaTest || mesh.HasAlphaBlend) continue;
            if (MdiActive && mesh.IsPooled && !IsBillboarded(mesh)) { AddToMdiBatch(mesh); continue; }
            DrawMesh(mesh);
        }
        FlushMdiBatches();

        // Pass 1: Alpha-tested-only meshes (discard in shader, depth writes ON,
        // no blend). Cutout shapes whose NiAlphaProperty has the alpha-test bit
        // but NOT the alpha-blend bit. Smooth edges come from MSAA on the
        // private FBO (4× samples) — no SAMPLE_ALPHA_TO_COVERAGE here, since
        // it interprets sub-1.0 diffuse alpha as partial coverage and would
        // wash out shapes whose alpha encodes non-cutout data (e.g. vanilla
        // Khajiit / Argonian heads have alpha < 1 across the whole face).
        foreach (var mesh in _visibleSorted)
        {
            if (!mesh.ShouldRender) continue;
            if (mesh.RenderAsWireframeFallback) continue;
            if (!mesh.UseAlphaTest || mesh.HasAlphaBlend) continue;
            if (MdiActive && mesh.IsPooled && !IsBillboarded(mesh)) { AddToMdiBatch(mesh); continue; }
            DrawMesh(mesh);
        }
        FlushMdiBatches();

        // Pass 2: Alpha-blended meshes (transparency). Shapes with the
        // alpha-blend bit come here regardless of whether the alpha-test bit is
        // also set — the per-shape `use_alpha_test` uniform (set in DrawMesh)
        // handles any sub-threshold discard. This matches Portrait Creator's
        // classification ("alphaBlend wins"), and gives hair / beard / brow
        // edges the soft fade that comes from blending raw alpha values with
        // the surface beneath, instead of a hard cutout.
        //
        // Depth-write is decided PER SHAPE, not disabled wholesale, matching
        // NifSkope (renderer.cpp: `if (!depthWrite || translucent)
        // glDepthMask(GL_FALSE)`). Solid blended geometry — e.g. an SMP beard,
        // which carries SLSF2_ZBuffer_Write and an opaque material alpha — keeps
        // depth-write ON so it occludes the neck/body behind it; the blend only
        // softens its cutout edges. Overlay decals (brows, eyelashes, face
        // marks: ZBuffer_Write clear) and genuinely translucent materials
        // (material alpha < 1) keep depth-write OFF so they composite over what's
        // beneath without writing depth. Disabling depth-write for ALL blended
        // shapes (the prior behavior) made solid blended beards render
        // see-through.
        GL.Enable(EnableCap.Blend);
        _shader.SetBool("u_opaqueAlpha", false);

        // Collect the blended NON-DECAL subset and sort it back-to-front by
        // camera distance, so overlapping transparent surfaces composite in the
        // right order once depth-write is re-enabled for the solid ones.
        // (NifSkope's secondPass.alphaSort.) All shapes share the single
        // u_model matrix, so a world-space center distance gives a correct
        // global ordering. Iterates _visibleMain (NIF order): the decal pass
        // below depends on that order, and the distance sort re-orders the
        // non-decals anyway.
        _blendDrawList.Clear();
        foreach (var mesh in _visibleMain)
        {
            if (!mesh.ShouldRender) continue;
            if (mesh.RenderAsWireframeFallback) continue;
            if (!mesh.HasAlphaBlend) continue;
            if (mesh.IsDecal) continue;
            _blendDrawList.Add(mesh);
        }
        var modelForSort = model;
        var camForSort = camPos;
        _blendDrawList.Sort((a, b) =>
            CameraDistanceSq(b, modelForSort, camForSort)
                .CompareTo(CameraDistanceSq(a, modelForSort, camForSort)));

        // Blended DECAL shapes (hairline shells, brows, face overlays) are
        // appended after the distance-sorted set, in _meshes order — i.e. NIF
        // block order. Camera distance is meaningless between interpenetrating
        // shells hugging the same scalp: their near-coincident centroids make
        // the sort order flip with small rotations, and since "over" blending
        // is not commutative for partial alpha, each flip visibly pops the
        // brightness of the region where two decals overlap (hairline fade vs
        // fringe). NIF block order is the author-intended layering and is
        // rotation-stable; drawing decals last is safe because they never
        // write depth and sit on opaque geometry that already did.
        foreach (var mesh in _visibleMain)
        {
            if (!mesh.ShouldRender) continue;
            if (mesh.RenderAsWireframeFallback) continue;
            if (!mesh.HasAlphaBlend) continue;
            if (!mesh.IsDecal) continue;
            _blendDrawList.Add(mesh);
        }

        // Per-mesh src/dst blend factors honored from NiAlphaProperty.
        // The vast majority of alpha-blended actor shapes use SRC_ALPHA /
        // INV_SRC_ALPHA (standard "over" transparency), but some authored
        // overlays -- notably the replacer-style wet-eye outer cornea -- ship
        // with SRC_ALPHA / ONE (additive), so a near-black diffuse adds
        // nothing to the iris underneath while bright catchlight pixels
        // add brightness. Honoring per-mesh factors removes the need for
        // any special-case shader hack to handle the cornea.
        int curSrc = -1, curDst = -1;
        // Depth mask currently TRUE (left by passes 0/1); track so we only
        // flip GL state when a shape actually differs.
        bool curDepthWrite = true;
        foreach (var mesh in _blendDrawList)
        {
            if (mesh.SrcBlendIndex != curSrc || mesh.DstBlendIndex != curDst)
            {
                // Over a transparent background the alpha channel accumulates coverage
                // (a + dst * (1 - a)) whatever the colour factors are.
                if (TransparentBackground)
                    GL.BlendFuncSeparate(
                        (BlendingFactorSrc)MapBethesdaBlendFactor(mesh.SrcBlendIndex),
                        (BlendingFactorDest)MapBethesdaBlendFactor(mesh.DstBlendIndex),
                        BlendingFactorSrc.One, BlendingFactorDest.OneMinusSrcAlpha);
                else
                    GL.BlendFunc(MapBethesdaBlendFactor(mesh.SrcBlendIndex),
                                 MapBethesdaBlendFactor(mesh.DstBlendIndex));
                curSrc = mesh.SrcBlendIndex;
                curDst = mesh.DstBlendIndex;
            }

            // Write depth only for solid, opaque-material blended shapes.
            // Decal geometry (SLSF1_Decal/Dynamic_Decal — hairline shells, face
            // overlays) never writes depth even when ZBuffer_Write is set: it
            // hugs an opaque surface that already wrote depth, and its fully
            // transparent fragments writing depth would z-reject whichever
            // overlapping blended shape the centroid sort puts after it,
            // cutting rotation-dependent holes at triangle boundaries.
            bool writeDepth = mesh.DepthWrite && mesh.MaterialAlpha >= 1f && !mesh.IsDecal;
            if (writeDepth != curDepthWrite)
            {
                GL.DepthMask(writeDepth);
                curDepthWrite = writeDepth;
            }

            DrawMesh(mesh);
        }

        // Pass 3: hidden-surface ("x-ray") tint. Meshes with HiddenSurfaceTint are drawn
        // again with depth test GREATER and no depth writes, so only their fragments that
        // lie BEHIND the depth already written (the opaque primary model) survive -- painted
        // in that flat tint, blended over the model. Back faces stay culled, so it is the
        // mesh's own near surface that shows, not its far side.
        // A host can use this to show where one mesh lies inside another;
        // HiddenSurfaceDepthBias (pulled toward the camera) is its match tolerance,
        // keeping coincident surfaces from speckling.
        bool anyHiddenTint = false;
        foreach (var mesh in _visibleMain)
        {
            if (mesh.ShouldRender && !mesh.RenderAsWireframeFallback && mesh.HiddenSurfaceTint.HasValue) { anyHiddenTint = true; break; }
        }
        if (anyHiddenTint)
        {
            GL.DepthMask(false);
            GL.DepthFunc(DepthFunction.Greater);
            GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            foreach (var mesh in _visibleMain)
            {
                if (!mesh.ShouldRender || mesh.RenderAsWireframeFallback || mesh.HiddenSurfaceTint is not { } hiddenTint) continue;

                var (tint, hasTint, alpha, bias) = (mesh.TintColor, mesh.HasTintColor, mesh.MaterialAlpha, mesh.DepthBias);
                mesh.TintColor = hiddenTint;
                mesh.HasTintColor = true;
                mesh.MaterialAlpha = mesh.HiddenSurfaceAlpha;
                mesh.DepthBias = mesh.HiddenSurfaceDepthBias;
                DrawMesh(mesh);
                (mesh.TintColor, mesh.HasTintColor, mesh.MaterialAlpha, mesh.DepthBias) = (tint, hasTint, alpha, bias);
            }
            GL.DepthFunc(DepthFunction.Lequal);
        }

        GL.Disable(EnableCap.Blend);
        GL.DepthMask(true);
        // Geometry passes done. Clear the clip distance before the full-screen
        // bloom quad and the overlay gizmos, which use shaders that never write
        // gl_ClipDistance[0]; DrawWireframeOverlay re-arms it for itself.
        EndClipPass();

        // Bloom post-process (on by default; needs tone-mapping for a
        // meaningful glow). Runs on the fully composited character scene but
        // BEFORE the gizmo / marker / light-arrow overlays, so those stay
        // crisp. RenderBloom restores the bound FBO + depth/blend/sRGB state
        // for the overlay draws that follow.
        if (EnableBloom && EnableToneMapping && ImageSpace is null)
            RenderBloom(viewportWidth, viewportHeight);

        // Wireframe overlay: drawn after alpha-blend so its lines layer on top
        // of the solid surface. Uses glPolygonOffset to avoid z-fighting.
        DrawWireframeOverlay(ref model, ref view, ref projection);

        // Outline pass: silhouette rims for meshes flagged ShowOutline (the
        // selection highlight). Stencil-tested in a private depth+stencil
        // framebuffer, depth-tested against the scene so rims hide behind geometry
        // in front of them.
        DrawOutlinePass(ref model, ref view, ref projection,
            2f * MathF.Tan(MathHelper.DegreesToRadians(camera.FieldOfView) * 0.5f) / viewportHeight,
            viewportWidth, viewportHeight);

        // Section-clip plane visualization. Drawn after the geometry it cuts but
        // before the marker/line gizmos, which are depth-test-off and so stay on
        // top of it.
        DrawClipPlaneVisual(camera, ref view, ref projection);

        // Host overlays (markers, surface patches, line segments). Depth test off so they
        // stay visible through the model (the quad fallback's NDC pinning assumes it);
        // blended so the debug shader's u_alpha means something.
        if (Overlays.Count > 0)
        {
            bool depthWasOn = GL.IsEnabled(EnableCap.DepthTest);
            bool blendWasOn = GL.IsEnabled(EnableCap.Blend);
            GL.Disable(EnableCap.DepthTest);
            GL.Enable(EnableCap.Blend);
            GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            var overlayContext = new OverlayContext(view, projection, viewportWidth, viewportHeight);
            foreach (var overlay in Overlays)
                overlay.Draw(this, overlayContext);
            if (depthWasOn) GL.Enable(EnableCap.DepthTest);
            if (!blendWasOn) GL.Disable(EnableCap.Blend);
        }

        // Overlay: directional-light direction arrows. Drawn last with depth test off
        // so they behave like gizmos (always visible through the model).
        if (ShowKeyLightVisualization)
            DrawDirectionalLightArrows(camera, ref view, ref projection);

        // Leave no mesh VAO bound for the host (the pre-pool contract).
        BindVao(0);
        LastRenderCpuMs = _renderStopwatch!.Elapsed.TotalMilliseconds;
        EmitCullingDiagnostic();
    }

    /// <summary>
    /// Draws the section-clip plane as a translucent quad with a bright border and a
    /// faint interior grid, so the user can see where the cut sits and which way the
    /// wheel is about to push it. Cosmetic only - <see cref="ClipEnabled"/> alone does
    /// the actual clipping, and this can be turned off independently.
    ///
    /// <para>The quad is centred on the camera target's perpendicular projection onto
    /// the plane and sized from the camera's distance and vertical FOV, so it always
    /// spans the viewport without the renderer needing scene bounds. The fill is
    /// depth-tested so it composites against the model like a pane of glass, but never
    /// writes depth (it would otherwise z-reject the overlay gizmos drawn after
    /// it); the border and grid draw with depth test off so the
    /// plane stays locatable even when the model is in front of it.</para>
    /// </summary>
    private void DrawClipPlaneVisual(OrbitCamera camera, ref Matrix4 view, ref Matrix4 projection)
    {
        if (_debugShader == null) return;
        if (!ClipEnabled || !ShowClipPlaneVisual) return;

        // Plane is dot(p, n) + w = 0. The disabled/identity value (0,0,0,1) has a
        // zero-length normal and no geometric meaning, so bail rather than divide.
        var n = new Vector3(ClipPlane.X, ClipPlane.Y, ClipPlane.Z);
        float nLen = n.Length;
        if (nLen < 1e-6f) return;
        n /= nLen;
        float w = ClipPlane.W / nLen;

        var target = camera.Target;
        var center = target - n * (Vector3.Dot(target, n) + w);

        // In-plane basis. n is axis-aligned in practice (the VM locks it to X, Y or
        // Z), but the helper-vector construction stays correct for any normal.
        var helper = MathF.Abs(n.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        var u = Vector3.Normalize(Vector3.Cross(helper, n));
        var v = Vector3.Cross(n, u);

        float halfExtent = MathF.Max(10f, camera.Distance
            * MathF.Tan(MathHelper.DegreesToRadians(camera.FieldOfView) * 0.5f) * 1.8f);
        var du = u * halfExtent;
        var dv = v * halfExtent;

        _debugShader.Use();
        _debugShader.SetMatrix4("u_view", ref view);
        _debugShader.SetMatrix4("u_projection", ref projection);
        _debugShader.SetFloat("u_shaded", 0f);
        _debugShader.SetVector3("u_color",
            ClipPlaneVisualColor.X, ClipPlaneVisualColor.Y, ClipPlaneVisualColor.Z);

        BindVao(_debugVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _debugVbo);

        bool depthWasEnabled = GL.IsEnabled(EnableCap.DepthTest);
        bool cullWasEnabled = GL.IsEnabled(EnableCap.CullFace);
        bool blendWasEnabled = GL.IsEnabled(EnableCap.Blend);

        GL.Disable(EnableCap.CullFace); // the plane is looked at from both sides
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        GL.DepthMask(false);

        // ---- Translucent fill, depth-tested ----
        GL.Enable(EnableCap.DepthTest);
        var c00 = center - du - dv;
        var c10 = center + du - dv;
        var c11 = center + du + dv;
        var c01 = center - du + dv;
        int k = 0;
        WriteVert(_clipQuadScratch, ref k, c00);
        WriteVert(_clipQuadScratch, ref k, c10);
        WriteVert(_clipQuadScratch, ref k, c11);
        WriteVert(_clipQuadScratch, ref k, c00);
        WriteVert(_clipQuadScratch, ref k, c11);
        WriteVert(_clipQuadScratch, ref k, c01);
        _debugShader.SetFloat("u_alpha", 0.13f);
        GL.BufferData(BufferTarget.ArrayBuffer, _clipQuadScratch.Length * sizeof(float),
            _clipQuadScratch, BufferUsageHint.DynamicDraw);
        GL.DrawArrays(PrimitiveType.Triangles, 0, 6);

        // ---- Interior grid then border, depth test off ----
        GL.Disable(EnableCap.DepthTest);

        const int Divisions = 6;
        _debugShader.SetFloat("u_alpha", 0.30f);
        GL.LineWidth(1.0f);
        for (int i = 1; i < Divisions; i++)
        {
            float t = (i / (float)Divisions) * 2f - 1f; // -1..+1 across the quad
            DrawSeg(center + du * t - dv, center + du * t + dv);
            DrawSeg(center - du + dv * t, center + du + dv * t);
        }

        _debugShader.SetFloat("u_alpha", 0.95f);
        GL.LineWidth(2.0f);
        DrawSeg(c00, c10);
        DrawSeg(c10, c11);
        DrawSeg(c11, c01);
        DrawSeg(c01, c00);
        GL.LineWidth(1.0f);

        // Restore whatever the caller had. u_alpha is left where this method put it,
        // so every other debug-shader caller pushes its own (they all do).
        GL.DepthMask(true);
        if (depthWasEnabled) GL.Enable(EnableCap.DepthTest); else GL.Disable(EnableCap.DepthTest);
        if (cullWasEnabled) GL.Enable(EnableCap.CullFace); else GL.Disable(EnableCap.CullFace);
        if (blendWasEnabled) GL.Enable(EnableCap.Blend); else GL.Disable(EnableCap.Blend);
        BindVao(0);

        // Uploads one world-space segment through the already-bound debug VAO/VBO,
        // reusing the head of the quad scratch buffer to stay allocation-free.
        void DrawSeg(Vector3 a, Vector3 b)
        {
            int j = 0;
            WriteVert(_clipQuadScratch, ref j, a);
            WriteVert(_clipQuadScratch, ref j, b);
            GL.BufferData(BufferTarget.ArrayBuffer, 12 * sizeof(float),
                _clipQuadScratch, BufferUsageHint.DynamicDraw);
            GL.DrawArrays(PrimitiveType.Lines, 0, 2);
        }

        // pos.xyz + normal.xyz; the normal is unused at u_shaded = 0.
        static void WriteVert(float[] buf, ref int w, Vector3 p)
        {
            buf[w++] = p.X; buf[w++] = p.Y; buf[w++] = p.Z;
            buf[w++] = 0f;  buf[w++] = 0f;  buf[w++] = 0f;
        }
    }

    /// <summary>Cached unit-sphere vertex data (pos.xyz + normal.xyz per vert;
    /// for a unit sphere the position equals the normal). Built once from a
    /// 2x-subdivided octahedron = 128 triangles.</summary>
    private static float[]? _unitSphereMesh;

    /// <summary>Reused per-marker scratch buffer for the scaled + translated
    /// sphere mesh, to avoid per-frame allocation in the render loop.</summary>
    private float[]? _sphereScratch;

    /// <summary>
    /// Returns the cached unit-sphere vertex array (128 CCW-from-outside triangles,
    /// 4608 floats = 128 * 3 * 6). Built lazily from a 2x-subdivided octahedron so
    /// each vertex lies on the unit sphere and its outward normal equals its position.
    /// </summary>
    private static float[] GetUnitSphereMesh()
    {
        if (_unitSphereMesh != null) return _unitSphereMesh;

        var top = new Vector3(0f,  1f, 0f);
        var bot = new Vector3(0f, -1f, 0f);
        var xp  = new Vector3( 1f, 0f,  0f);
        var xn  = new Vector3(-1f, 0f,  0f);
        var zp  = new Vector3( 0f, 0f,  1f);
        var zn  = new Vector3( 0f, 0f, -1f);

        // Seed octahedron: 8 triangles, wound CCW-from-outside so the Lambert
        // term in the debug shader lights the outside surface.
        var tris = new List<(Vector3 a, Vector3 b, Vector3 c)>(8)
        {
            (top, zp, xp), (top, xp, zn), (top, zn, xn), (top, xn, zp),
            (bot, xp, zp), (bot, zn, xp), (bot, xn, zn), (bot, zp, xn),
        };

        // Two levels of midpoint subdivision: 8 -> 32 -> 128 triangles.
        // Each new midpoint is re-normalized so it sits on the unit sphere.
        for (int s = 0; s < 2; s++)
        {
            var next = new List<(Vector3, Vector3, Vector3)>(tris.Count * 4);
            foreach (var (a, b, c) in tris)
            {
                var mab = Vector3.Normalize((a + b) * 0.5f);
                var mbc = Vector3.Normalize((b + c) * 0.5f);
                var mca = Vector3.Normalize((c + a) * 0.5f);
                next.Add((a, mab, mca));
                next.Add((mab, b, mbc));
                next.Add((mca, mbc, c));
                next.Add((mab, mbc, mca));
            }
            tris = next;
        }

        var data = new float[tris.Count * 3 * 6];
        int w = 0;
        foreach (var (a, b, c) in tris)
        {
            Write(data, ref w, a);
            Write(data, ref w, b);
            Write(data, ref w, c);
        }
        _unitSphereMesh = data;
        return data;

        static void Write(float[] buf, ref int w, Vector3 v)
        {
            buf[w++] = v.X; buf[w++] = v.Y; buf[w++] = v.Z;
            buf[w++] = v.X; buf[w++] = v.Y; buf[w++] = v.Z;
        }
    }

    /// <summary>Lazily creates the shadow FBO + depth texture sized
    /// <see cref="ShadowMapSize"/>. The depth texture is configured for
    /// hardware PCF: COMPARE_REF_TO_TEXTURE mode, LINEAR filter (gives
    /// 4-tap bilinear PCF on top of the manual 3x3 kernel in basic.frag
    /// for 36 effective samples). Border-clamped to 1.0 so any sample
    /// outside the shadow frustum reads as fully lit (avoids the dark
    /// halo around the shadow region).</summary>
    private void EnsureShadowFbo()
    {
        if (_shadowFbo != -1) return;
        InvalidateTextureBindCache();

        _shadowDepthTex = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, _shadowDepthTex);
        GL.TexImage2D(TextureTarget.Texture2D, 0,
            PixelInternalFormat.DepthComponent24,
            ShadowMapSize, ShadowMapSize, 0,
            PixelFormat.DepthComponent, PixelType.Float, IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToBorder);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToBorder);
        var border = new[] { 1f, 1f, 1f, 1f };
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureBorderColor, border);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureCompareMode, (int)TextureCompareMode.CompareRefToTexture);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureCompareFunc, (int)All.Lequal);

        _shadowFbo = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _shadowFbo);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.DepthAttachment,
            TextureTarget.Texture2D, _shadowDepthTex, 0);
        // Depth-only FBO: no color attachments. Tell the driver explicitly
        // so it doesn't fail FBO completeness on drivers that require it.
        GL.DrawBuffer(DrawBufferMode.None);
        GL.ReadBuffer(ReadBufferMode.None);

        var status = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != FramebufferErrorCode.FramebufferComplete)
        {
            throw new InvalidOperationException(
                "Shadow FBO incomplete: " + status + " (size=" + ShadowMapSize + ")");
        }
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
    }

    // Per point light (index into PointLights): its shadow cube layer, or -1.
    private readonly float[] _pointShadowLayer = Enumerable.Repeat(-1f, MaxPointLights).ToArray();
    // A count, not a GL handle (byte keeps it out of the GL-handle disposal checks).
    private byte _pointShadowCount;

    private void EnsurePointShadowFbo()
    {
        if (_pointShadowFbo != -1) return;
        InvalidateTextureBindCache();
        _pointShadowTex = GL.GenTexture();
        GL.BindTexture(TextureTarget.TextureCubeMapArray, _pointShadowTex);
        GL.TexImage3D(TextureTarget.TextureCubeMapArray, 0, PixelInternalFormat.DepthComponent24,
            PointShadowSize, PointShadowSize, 6 * MaxShadowedPointLights, 0,
            PixelFormat.DepthComponent, PixelType.Float, IntPtr.Zero);
        GL.TexParameter(TextureTarget.TextureCubeMapArray, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.TextureCubeMapArray, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.TextureCubeMapArray, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.TextureCubeMapArray, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.TextureCubeMapArray, TextureParameterName.TextureWrapR, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.TextureCubeMapArray, TextureParameterName.TextureCompareMode, (int)TextureCompareMode.CompareRefToTexture);
        GL.TexParameter(TextureTarget.TextureCubeMapArray, TextureParameterName.TextureCompareFunc, (int)All.Lequal);
        _pointShadowFbo = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _pointShadowFbo);
        GL.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, _pointShadowTex, 0, 0);
        GL.DrawBuffer(DrawBufferMode.None);
        GL.ReadBuffer(ReadBufferMode.None);
        var status = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != FramebufferErrorCode.FramebufferComplete)
            throw new InvalidOperationException("Point shadow FBO incomplete: " + status);
    }

    /// <summary>Renders a depth cube map per shadow-casting point light (up to
    /// <see cref="MaxShadowedPointLights"/>): six 90-degree perspective faces from the light, out to
    /// its radius, with the sun shadow's caster rules (<see cref="DrawShadowCasters"/>). The faces
    /// follow the GL cube-map orientation. Caller restores the framebuffer and viewport.</summary>
    private void RenderPointShadowPasses(ref Matrix4 model)
    {
        _pointShadowCount = 0;
        Array.Fill(_pointShadowLayer, -1f);
        if (_shadowShader == null) return;
        int n = Math.Min(PointLights.Count, MaxPointLights);
        bool any = false;
        for (int i = 0; i < n; i++) if (PointLights[i].CastsShadow && PointLights[i].Radius > 0f) { any = true; break; }
        if (!any) return;
        if (GL.GetInteger(GetPName.MaxTextureImageUnits) <= PointShadowUnit) return;   // no unit for the cube array
        EnsurePointShadowFbo();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _pointShadowFbo);
        GL.Viewport(0, 0, PointShadowSize, PointShadowSize);
        var dirs = new[] { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ };
        var ups = new[] { -Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitY, -Vector3.UnitY };
        for (int i = 0; i < n && _pointShadowCount < MaxShadowedPointLights; i++)
        {
            var pl = PointLights[i];
            if (!pl.CastsShadow || pl.Radius <= 0f) continue;
            int layer = _pointShadowCount++;
            _pointShadowLayer[i] = layer;
            var pos = Vector3.TransformPosition(pl.Position, model);
            float radius = MathF.Max(pl.Radius * ModelScale, PointShadowNear * 2f);
            var proj = Matrix4.CreatePerspectiveFieldOfView(MathF.PI / 2f, 1f, PointShadowNear, radius);
            // Phase 1 perf: scope casters to the light's radius sphere once per
            // light. A dungeon light touches a few dozen meshes, not 4,447 - this
            // is what turns 6 faces x N meshes into hundreds of draws per frame.
            // The same caster rules the face passes apply, so a mesh scoped in
            // here is never rejected again by IsShadowCaster.
            _shadowCandidates.Clear();
            float reach = radius;
            foreach (var mesh in _meshes)
            {
                if (!mesh.ShouldRender) continue;
                if (mesh.RenderAsWireframeFallback) continue;
                if (!IsShadowCaster(mesh)) continue;
                if (mesh.CpuPositions is { Length: > 0 })
                {
                    var (c, r) = WorldBoundingSphere(mesh, model);
                    var d = c - pos;
                    if (d.LengthSquared > (reach + r) * (reach + r)) continue;
                }
                _shadowCandidates.Add(mesh);
            }
            for (int f = 0; f < 6; f++)
            {
                GL.FramebufferTextureLayer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, _pointShadowTex, 0, layer * 6 + f);
                GL.Clear(ClearBufferMask.DepthBufferBit);
                var vp = Matrix4.LookAt(pos, pos + dirs[f], ups[f]) * proj;
                var faceFrustum = Frustum.Extract(vp);
                DrawShadowCasters(ref model, ref vp, faceFrustum, _shadowCandidates);
            }
        }
    }

    /// <summary>Computes the orthographic light-space view-projection matrix
    /// for the key directional light. Uses a fixed scene radius (300 world
    /// units around the camera target, or <see cref="ShadowBounds"/> when set). The
    /// default covers one human-sized model with its accessories; avoiding
    /// a per-frame bbox walk keeps the cost negligible. The output is
    /// uploaded to <c>u_lightViewProj</c> on the main shader so
    /// <c>basic.frag</c>'s shadow lookup can transform world positions into
    /// the light's clip space.</summary>
    private void ComputeLightViewProj()
    {
        // Key light = index 1 (0 is ambient). LightData.Direction is the
        // *surface-to-light* vector (per the LightData comment), i.e. it
        // points FROM the surface TOWARD the light source. Photons travel
        // along -Direction. So the light's world-space POSITION is
        // sceneCenter + Direction * distance (NOT - Direction; that would
        // place the shadow camera on the opposite side of the model and
        // every front-facing fragment would read as occluded by the back
        // of the head).
        var lightDir = Vector3.Normalize(Lights[1].Direction);

        // Place the light "eye" along the surface-to-light direction far
        // enough that the whole scene fits inside the orthographic
        // frustum. Center on ShadowBounds when the host set it; otherwise on a
        // human-sized model's chest height (Y=85 pre-scale). Both scale by ModelScale.
        var sceneCenter = ShadowBounds is { } bounds
            ? bounds.Center * ModelScale
            : new Vector3(0f, 85f * ModelScale, 0f);
        // Strategy C: tighten the frustum to shrink the world-units-per-NDC
        // depth range so the bias warps the cast-shadow edge less.
        float radius = (ShadowBounds is { } boundsR ? boundsR.Radius
            : TightShadowFrustum ? ShadowFrustumRadius : 300f) * ModelScale;
        var lightEye = sceneCenter + lightDir * radius * 1.5f;

        // Up vector: world up unless the light is shining straight down.
        var up = MathF.Abs(lightDir.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
        var lightView = Matrix4.LookAt(lightEye, sceneCenter, up);
        var lightProj = Matrix4.CreateOrthographic(
            radius * 2.5f, radius * 2.5f,
            0.1f, radius * 4f);

        // Match the main render's matrix-multiply convention (basic.vert
        // does u_projection * u_view * pos with column-major shader
        // matrices): in OpenTK row-vector C# that's view * proj.
        _lightViewProj = lightView * lightProj;
    }

    /// <summary>Renders the scene's opaque + alpha-test geometry to the
    /// shadow depth texture from the key light's POV. Skips alpha-blend
    /// shapes (transparent geometry doesn't cast meaningful shadows) and
    /// wireframe-fallback shapes (no diffuse to alpha-test against).
    /// Caller must restore the previously bound framebuffer + viewport
    /// after this method returns.</summary>
    private void RenderShadowDepthPass(ref Matrix4 model)
    {
        if (_shadowShader == null) return;
        EnsureShadowFbo();

        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _shadowFbo);
        GL.Viewport(0, 0, ShadowMapSize, ShadowMapSize);
        GL.Clear(ClearBufferMask.DepthBufferBit);
        var lightFrustum = Frustum.Extract(_lightViewProj);
        DrawShadowCasters(ref model, ref _lightViewProj, lightFrustum);
    }

    /// <summary>Draws shadow casters' depth with <paramref name="lightViewProj"/> into the bound
    /// depth target (the sun's map or one point-light cube face). <paramref name="frustum"/>
    /// culls per mesh against this face's light frustum; <paramref name="candidates"/>
    /// replaces the full mesh list when the caller already scoped casters (point lights:
    /// radius-sphere test once per light, then this per-face frustum test).</summary>
    private void DrawShadowCasters(ref Matrix4 model, ref Matrix4 lightViewProj,
        Vector4[]? frustum = null, List<GlMesh>? candidates = null)
    {
        if (_shadowShader == null) return;

        // Front-face culling reduces self-shadowing acne (the back face of
        // the geometry casts the shadow, so the front face's depth is
        // strictly less and the bias has more room to work). Restore the
        // default at the end.
        GL.CullFace(CullFaceMode.Front);

        _shadowShader.Use();
        _shadowShader.SetMatrix4("u_model", ref model);
        _shadowShader.SetMatrix4("u_lightViewProj", ref lightViewProj);
        BeginClipPass(_shadowShader);

        var source = candidates ?? _meshes;
        foreach (var mesh in source)
        {
            if (!mesh.ShouldRender) continue;
            if (mesh.RenderAsWireframeFallback) continue;
            if (!IsShadowCaster(mesh)) continue;
            if (frustum != null)
            {
                var (center, radius) = WorldBoundingSphere(mesh, model);
                if (!Frustum.Contains(frustum, center, radius)) { CulledShadow++; continue; }
            }

            _shadowShader.SetBool("use_alpha_test", mesh.UseAlphaTest);
            _shadowShader.SetFloat("alpha_threshold", mesh.AlphaThreshold);
            _shadowShader.SetFloat("material_alpha", mesh.MaterialAlpha);
            if (mesh.UseAlphaTest)
            {
                BindTexture2D(0, mesh.DiffuseTexture);
            }

            ApplyMeshModel(_shadowShader!, mesh, model);
            SetLodCutUniforms(_shadowShader!, mesh);
            BindMeshVao(mesh);
            GL.DrawElements(PrimitiveType.Triangles, mesh.IndexCount,
                DrawElementsType.UnsignedInt, IndexPointer(mesh));
            if (candidates != null) DrawCallsShadowPoint++;
            else DrawCallsShadowSun++;
        }

        BindVao(0);
        EndClipPass();
        GL.CullFace(CullFaceMode.Back);
    }

    /// <summary>Builds a 16-sample hemispheric kernel of view-space
    /// offsets used by ssao.frag. Each offset is randomly oriented within
    /// the hemisphere centered on the surface normal (TBN reorients in
    /// the shader), with sample distances accelerated toward the origin
    /// (closer samples carry more weight). Computed once at init.</summary>
    private void BuildSsaoKernel()
    {
        var rng = new Random(1337); // Fixed seed: deterministic kernel.
        _ssaoSampleKernel = new Vector3[SsaoKernelSize];
        for (int i = 0; i < SsaoKernelSize; i++)
        {
            // Random vector in upper hemisphere (z >= 0). Normalized to
            // unit length, then rescaled with a quadratic falloff so the
            // first samples cluster near the origin.
            var v = new Vector3(
                (float)(rng.NextDouble() * 2.0 - 1.0),
                (float)(rng.NextDouble() * 2.0 - 1.0),
                (float)rng.NextDouble());
            v = Vector3.Normalize(v);
            v *= (float)rng.NextDouble();
            float scale = (float)i / SsaoKernelSize;
            // Lerp from 0.1 to 1.0 with a quadratic curve.
            scale = 0.1f + scale * scale * (1.0f - 0.1f);
            v *= scale;
            _ssaoSampleKernel[i] = v;
        }
    }

    /// <summary>Builds a small RGB tile of random tangent vectors used by
    /// ssao.frag to rotate the kernel per-pixel. The tile is repeat-tiled
    /// across the screen so neighboring pixels use different rotations,
    /// breaking up the banding a fixed kernel would otherwise produce.
    /// 4x4 is enough for the post-pass to look noisy rather than
    /// patterned; the host's MSAA + the inherent low-frequency nature of
    /// AO smooth the result.</summary>
    private void BuildSsaoNoiseTexture()
    {
        var rng = new Random(2718);
        var noise = new float[SsaoNoiseSize * SsaoNoiseSize * 3];
        for (int i = 0; i < SsaoNoiseSize * SsaoNoiseSize; i++)
        {
            // Tangent-space vector lies in the X-Y plane (z = 0); the
            // shader cross-products with the surface normal to produce
            // a perpendicular tangent.
            noise[i * 3 + 0] = (float)(rng.NextDouble() * 2.0 - 1.0);
            noise[i * 3 + 1] = (float)(rng.NextDouble() * 2.0 - 1.0);
            noise[i * 3 + 2] = 0f;
        }

        _ssaoNoiseTex = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, _ssaoNoiseTex);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgb16f,
            SsaoNoiseSize, SsaoNoiseSize, 0, PixelFormat.Rgb, PixelType.Float, noise);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureWrapS, (int)TextureWrapMode.Repeat);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureWrapT, (int)TextureWrapMode.Repeat);
    }

    /// <summary>Deletes the viewport-sized SSAO / depth-prepass FBOs and their
    /// attachments (the resources EnsureSsaoFbos reallocates on a size change),
    /// resetting each handle to -1. Does NOT touch _ssaoNoiseTex, which is created
    /// once and reused across resizes -- Dispose deletes that separately. Shared by
    /// the resize path and Dispose so the teardown set stays in one place.</summary>
    private void DestroySsaoFbos()
    {
        if (_depthPrepassDepthTex != -1) { GL.DeleteTexture(_depthPrepassDepthTex); _depthPrepassDepthTex = -1; }
        if (_depthPrepassNormalTex != -1) { GL.DeleteTexture(_depthPrepassNormalTex); _depthPrepassNormalTex = -1; }
        if (_depthPrepassFbo != -1) { GL.DeleteFramebuffer(_depthPrepassFbo); _depthPrepassFbo = -1; }
        if (_ssaoTex != -1) { GL.DeleteTexture(_ssaoTex); _ssaoTex = -1; }
        if (_ssaoFbo != -1) { GL.DeleteFramebuffer(_ssaoFbo); _ssaoFbo = -1; }
        if (_ssaoBlurTex != -1) { GL.DeleteTexture(_ssaoBlurTex); _ssaoBlurTex = -1; }
        if (_ssaoBlurFbo != -1) { GL.DeleteFramebuffer(_ssaoBlurFbo); _ssaoBlurFbo = -1; }
    }

    /// <summary>Deletes the viewport-sized bloom FBOs + textures, resetting
    /// each handle to -1. Mirrors <see cref="DestroySsaoFbos"/>; shared by the
    /// resize path and Dispose.</summary>
    // ═══════════════════════════════════════════════════════════════════════
    //  SKY
    // ═══════════════════════════════════════════════════════════════════════

    /// <summary>
    /// The sky drawn behind the scene: the dome's gradient, cloud layers, sun, moons and stars
    /// (<see cref="SkySettings"/>). Null (the default): the frame is cleared to <see cref="ClearColor"/>
    /// exactly as before. The sky is composed in linear colour, then finished by
    /// <see cref="ImageSpace"/> once, as the engine finishes the whole frame. Not drawn with
    /// <see cref="TransparentBackground"/>. Set on the GL thread (or between frames).
    /// </summary>
    public SkySettings? Sky { get; set; }

    /// <summary>Seconds of sky time: cloud layers scroll by their speed times this. Update it per frame.</summary>
    public float SkyTime { get; set; }

    private int _skyFbo = -1, _skyTex = -1;
    private (int W, int H) _skyFboSize;

    // Outline pass target (created lazily by EnsureOutlineFbo): a color buffer for
    // the painted rim plus a depth+stencil attachment. The host surface has no
    // stencil buffer (Avalonia's composition surface reports 0 stencil bits), so the
    // stencil-based silhouette test needs its own framebuffer; the depth attachment
    // is unused (the rim is never occluded) but comes with the packed format.
    private int _outlineFbo = -1, _outlineColorTex = -1, _outlineDepthStencilRbo = -1;
    private (int W, int H) _outlineFboSize;
    // Textures loaded by path through SkySettings.LoadTexture; owned by that loader, never deleted here.
    private readonly Dictionary<string, int> _skyTextures = new(StringComparer.OrdinalIgnoreCase);

    private int SkyTexture(SkySettings sky, string? path)
    {
        if (string.IsNullOrEmpty(path) || sky.LoadTexture is null) return 0;
        if (_skyTextures.TryGetValue(path, out int t)) return t;
        t = sky.LoadTexture(path) ?? 0;
        _skyTextures[path] = t;
        // The loader bound the new texture to the active unit behind the cache's back.
        InvalidateTextureBindCache();
        return t;
    }

    private bool EnsureSkyFbo(int width, int height)
    {
        if (_skyFboSize == (width, height) && _skyFbo != -1) return true;
        DestroySkyFbo();
        InvalidateTextureBindCache();
        _skyTex = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, _skyTex);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba16f, width, height, 0, PixelFormat.Rgba, PixelType.HalfFloat, IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        _skyFbo = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _skyFbo);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _skyTex, 0);
        bool ok = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer) == FramebufferErrorCode.FramebufferComplete;
        if (!ok) { DestroySkyFbo(); return false; }
        _skyFboSize = (width, height);
        return true;
    }

    private void DestroySkyFbo()
    {
        if (_skyTex != -1) { GL.DeleteTexture(_skyTex); _skyTex = -1; }
        if (_skyFbo != -1) { GL.DeleteFramebuffer(_skyFbo); _skyFbo = -1; }
        _skyFboSize = (0, 0);
    }

    /// <summary>
    /// The outline pass's private target: an RGBA8 color buffer for the painted rim
    /// and a DEPTH24_STENCIL8 renderbuffer. The stencil attachment is the point —
    /// the host surface has none (Avalonia's composition surface reports 0 stencil
    /// bits), and the silhouette test that keeps the hull's interior off the mesh
    /// needs one. The color buffer is linear (no sRGB encode on write); the
    /// composite re-enables the host's sRGB encode, so the rim's final color matches
    /// a direct draw.
    /// </summary>
    private bool EnsureOutlineFbo(int width, int height)
    {
        if (_outlineFboSize == (width, height) && _outlineFbo != -1) return true;
        DestroyOutlineFbo();
        InvalidateTextureBindCache();
        _outlineColorTex = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, _outlineColorTex);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, width, height, 0,
            PixelFormat.Rgba, PixelType.UnsignedByte, IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        _outlineDepthStencilRbo = GL.GenRenderbuffer();
        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _outlineDepthStencilRbo);
        GL.RenderbufferStorage(RenderbufferTarget.Renderbuffer,
            RenderbufferStorage.Depth24Stencil8, width, height);
        _outlineFbo = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _outlineFbo);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, _outlineColorTex, 0);
        GL.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthStencilAttachment,
            RenderbufferTarget.Renderbuffer, _outlineDepthStencilRbo);
        bool ok = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer) == FramebufferErrorCode.FramebufferComplete;
        if (!ok) { DestroyOutlineFbo(); return false; }
        _outlineFboSize = (width, height);
        return true;
    }

    private void DestroyOutlineFbo()
    {
        if (_outlineColorTex != -1) { GL.DeleteTexture(_outlineColorTex); _outlineColorTex = -1; }
        if (_outlineDepthStencilRbo != -1) { GL.DeleteRenderbuffer(_outlineDepthStencilRbo); _outlineDepthStencilRbo = -1; }
        if (_outlineFbo != -1) { GL.DeleteFramebuffer(_outlineFbo); _outlineFbo = -1; }
        _outlineFboSize = (0, 0);
    }

    // Composes the sky into the sky buffer and lays it over the cleared frame (depth untouched, so the
    // scene draws over it). Restores the host framebuffer, viewport-wide.
    private void DrawSky(SkySettings sky, Matrix4 view, Matrix4 projection, int width, int height)
    {
        if (_skyShader is null || _skyCompositeShader is null || _ssaoFullscreenVao == -1) return;
        int hostFbo = GL.GetInteger(GetPName.DrawFramebufferBinding);
        bool srgbWas = GL.IsEnabled(EnableCap.FramebufferSrgb);
        if (!EnsureSkyFbo(width, height)) return;
        bool depthWas = GL.IsEnabled(EnableCap.DepthTest), cullWas = GL.IsEnabled(EnableCap.CullFace), blendWas = GL.IsEnabled(EnableCap.Blend);
        GL.Disable(EnableCap.DepthTest);
        GL.Disable(EnableCap.CullFace);
        GL.Disable(EnableCap.FramebufferSrgb);
        GL.DepthMask(false);
        BindVao(_ssaoFullscreenVao);

        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _skyFbo);
        GL.Viewport(0, 0, width, height);
        GL.Disable(EnableCap.Blend);
        _skyShader.Use();
        _skyShader.SetMatrix4("u_view", ref view);
        _skyShader.SetVector2("u_projScale", 1f / projection.M11, 1f / projection.M22);
        var grad = sky.Gradient ?? SkyGradient;
        var keys = grad?.ShaderKeys ?? Array.Empty<SkyGradientKey>();
        for (int i = 0; i < keys.Count; i++)
            _skyShader.SetVector4($"u_skyKeys[{i}]", keys[i].Color.X, keys[i].Color.Y, keys[i].Color.Z, keys[i].ElevationDegrees);
        _skyShader.SetInt("u_skyKeyCount", keys.Count);
        _skyShader.SetVector3("u_skyFlat", ClearColor.X, ClearColor.Y, ClearColor.Z);
        SetSkyBodies(sky, view);
        GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
        DrawSkyClouds(sky, view, projection);

        GL.BindFramebuffer(FramebufferTarget.Framebuffer, hostFbo);
        GL.Viewport(0, 0, width, height);
        GL.Disable(EnableCap.Blend);
        if (srgbWas) GL.Enable(EnableCap.FramebufferSrgb);
        _skyCompositeShader.Use();
        BindTexture2D(0, _skyTex);
        _skyCompositeShader.SetInt("u_sky", 0);
        _skyCompositeShader.SetBool("u_imageSpaceEnabled", ImageSpace is not null);
        if (ImageSpace is { } isf)
        {
            _skyCompositeShader.SetVector4("u_isParam", isf.ReinhardCoefficient, isf.ExposureRatio, isf.AdaptedLuminance, isf.OutputExponent);
            _skyCompositeShader.SetVector4("u_isCinematic", isf.Saturation, isf.Brightness, isf.Contrast, 0f);
            _skyCompositeShader.SetVector4("u_isTint", isf.TintColor.X, isf.TintColor.Y, isf.TintColor.Z, isf.TintAmount);
        }
        GL.DrawArrays(PrimitiveType.Triangles, 0, 3);

        BindVao(0);
        GL.DepthMask(true);
        if (depthWas) GL.Enable(EnableCap.DepthTest);
        if (cullWas) GL.Enable(EnableCap.CullFace);
        if (blendWas) GL.Enable(EnableCap.Blend);
    }

    // The sun, moons and stars of the base pass: uniforms and textures (units 1 and up).
    private void SetSkyBodies(SkySettings sky, Matrix4 view)
    {
        var s = _skyShader!;
        s.SetInt("u_sunDisc", 1);
        s.SetInt("u_sunGlare", 2);
        int disc = 0, glare = 0;
        if (sky.Sun is { } sun)
        {
            disc = SkyTexture(sky, sun.DiscTexturePath);
            glare = SkyTexture(sky, sun.GlareTexturePath);
            var dir = sun.Direction ?? Lights[1].Direction;
            dir = dir.LengthSquared > 1e-12f ? dir.Normalized() : Vector3.UnitY;
            s.SetVector3("u_sunDir", dir.X, dir.Y, dir.Z);
            s.SetVector3("u_sunColor", sun.Color.X, sun.Color.Y, sun.Color.Z);
            s.SetVector2("u_sunSizes", sun.DiscSizeDegrees, sun.GlareSizeDegrees);
        }
        s.SetBool("u_sunOn", sky.Sun is not null && (disc != 0 || glare != 0));
        s.SetBool("u_sunHasDisc", disc != 0);
        s.SetBool("u_sunHasGlare", glare != 0);
        BindSkyUnit(1, disc);
        BindSkyUnit(2, glare);

        int moons = 0;
        foreach (var moon in sky.Moons)
        {
            if (moons == SkySettings.MaxMoons) break;
            int tex = SkyTexture(sky, moon.TexturePath);
            if (tex == 0) continue;
            var d = DirectionFromAzEl(moon.AzimuthDegrees, moon.ElevationDegrees);
            s.SetVector4($"u_moonDirSize[{moons}]", d.X, d.Y, d.Z, moon.SizeDegrees);
            s.SetVector3($"u_moonColor[{moons}]", moon.Color.X, moon.Color.Y, moon.Color.Z);
            s.SetInt($"u_moon{moons}", 3 + moons);
            BindSkyUnit(3 + moons, tex);
            moons++;
        }
        s.SetInt("u_moonCount", moons);

        int stars = sky.Stars is { Visibility: > 0f } st ? SkyTexture(sky, st.TexturePath) : 0;
        s.SetFloat("u_starsVisibility", stars != 0 ? Math.Clamp(sky.Stars!.Visibility, 0f, 1f) : 0f);
        s.SetFloat("u_starsTiling", sky.Stars?.Tiling ?? 1f);
        s.SetInt("u_stars", 7);
        BindSkyUnit(7, stars);
        GL.ActiveTexture(TextureUnit.Texture0);
    }

    private void BindSkyUnit(int unit, int texture) => BindTexture2D(unit, texture);

    // Cloud cards (SkySettings.CloudCards) in one vertex / index buffer: position (3), uv (2), alpha (1).
    private int _skyCardVao = -1, _skyCardVbo = -1, _skyCardEbo = -1;
    private SkyCloudCards? _skyCardSource;
    private (int FirstIndex, int Count)[] _skyCardRanges = [];

    // Uploads the cards once per SkyCloudCards instance. False when they hold no triangle.
    private bool EnsureSkyCards(SkyCloudCards cards)
    {
        if (ReferenceEquals(cards, _skyCardSource) && _skyCardVao != -1) return true;
        var vertices = new List<float>();
        var indices = new List<int>();
        var ranges = new (int, int)[cards.Cards.Count];
        for (int c = 0; c < cards.Cards.Count; c++)
        {
            var card = cards.Cards[c];
            int baseVertex = vertices.Count / 6;
            ranges[c] = (indices.Count, card.Indices.Count);
            foreach (var v in card.Vertices)
            {
                vertices.Add(v.Position.X); vertices.Add(v.Position.Y); vertices.Add(v.Position.Z);
                vertices.Add(v.Uv.X); vertices.Add(v.Uv.Y); vertices.Add(v.Alpha);
            }
            foreach (int i in card.Indices) indices.Add(baseVertex + i);
        }
        if (indices.Count == 0) return false;
        if (_skyCardVao == -1)
        {
            _skyCardVao = GL.GenVertexArray();
            _skyCardVbo = GL.GenBuffer();
            _skyCardEbo = GL.GenBuffer();
        }
        BindVao(_skyCardVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _skyCardVbo);
        GL.BufferData(BufferTarget.ArrayBuffer, vertices.Count * sizeof(float), vertices.ToArray(), BufferUsageHint.StaticDraw);
        GL.BindBuffer(BufferTarget.ElementArrayBuffer, _skyCardEbo);
        GL.BufferData(BufferTarget.ElementArrayBuffer, indices.Count * sizeof(int), indices.ToArray(), BufferUsageHint.StaticDraw);
        const int stride = 6 * sizeof(float);
        GL.EnableVertexAttribArray(0);
        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, 0);
        GL.EnableVertexAttribArray(1);
        GL.VertexAttribPointer(1, 2, VertexAttribPointerType.Float, false, stride, 3 * sizeof(float));
        GL.EnableVertexAttribArray(2);
        GL.VertexAttribPointer(2, 1, VertexAttribPointerType.Float, false, stride, 5 * sizeof(float));
        BindVao(0);
        _skyCardSource = cards;
        _skyCardRanges = ranges;
        return true;
    }

    // The cloud layers, in order, each blended over the sky buffer (destination alpha kept at 1): on its
    // card when it names one the sky's cards hold, else laid over the whole sky.
    private void DrawSkyClouds(SkySettings sky, Matrix4 view, Matrix4 projection)
    {
        if (sky.Clouds.Count == 0) return;
        bool haveCards = _skyCardShader is not null && sky.CloudCards is { } cards && EnsureSkyCards(cards);
        GL.Enable(EnableCap.Blend);
        GL.BlendFuncSeparate(BlendingFactorSrc.SrcAlpha, BlendingFactorDest.OneMinusSrcAlpha, BlendingFactorSrc.Zero, BlendingFactorDest.One);
        GL.ActiveTexture(TextureUnit.Texture0);
        GlShaderProgram? current = null;
        int n = Math.Min(sky.Clouds.Count, SkySettings.MaxCloudLayers);
        for (int i = 0; i < n; i++)
        {
            var layer = sky.Clouds[i];
            int tex = SkyTexture(sky, layer.TexturePath);
            if (tex == 0 || layer.Alpha <= 0f) continue;
            // Wrapped to one repeat, so a long-running clock keeps its float precision.
            float u = layer.Speed.X * SkyTime, v = layer.Speed.Y * SkyTime;
            u -= MathF.Floor(u); v -= MathF.Floor(v);
            if (haveCards && layer.Card is int c && c >= 0 && c < _skyCardRanges.Length)
            {
                var (first, count) = _skyCardRanges[c];
                if (count == 0) continue;
                var s = _skyCardShader!;
                if (current != s)
                {
                    s.Use();
                    s.SetMatrix4("u_view", ref view);
                    s.SetMatrix4("u_projection", ref projection);
                    s.SetInt("u_cloud", 0);
                    BindVao(_skyCardVao);
                    current = s;
                }
                GL.BindTexture(TextureTarget.Texture2D, tex);
                s.SetVector3("u_cloudColor", layer.Color.X, layer.Color.Y, layer.Color.Z);
                s.SetFloat("u_cloudAlpha", layer.Alpha);
                s.SetVector2("u_cloudOffset", u, v);
                GL.DrawElements(PrimitiveType.Triangles, count, DrawElementsType.UnsignedInt, first * sizeof(int));
            }
            else
            {
                if (_skyCloudShader is not { } w) continue;
                if (current != w)
                {
                    w.Use();
                    w.SetMatrix4("u_view", ref view);
                    w.SetVector2("u_projScale", 1f / projection.M11, 1f / projection.M22);
                    w.SetInt("u_cloud", 0);
                    w.SetFloat("u_cloudHorizonFade", MathF.Sin(MathHelper.DegreesToRadians(Math.Clamp(sky.CloudHorizonFadeDegrees, 0.01f, 90f))));
                    BindVao(_ssaoFullscreenVao);
                    current = w;
                }
                GL.BindTexture(TextureTarget.Texture2D, tex);
                w.SetVector3("u_cloudColor", layer.Color.X, layer.Color.Y, layer.Color.Z);
                w.SetFloat("u_cloudAlpha", layer.Alpha);
                w.SetFloat("u_cloudScale", layer.Scale);
                w.SetVector2("u_cloudOffset", u, v);
                GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
            }
        }
        // DrawSky's composite draws with the fullscreen triangle next.
        BindVao(_ssaoFullscreenVao);
        GL.Disable(EnableCap.Blend);
    }

    private void DestroyBloomFbos()
    {
        if (_bloomSceneTex != -1) { GL.DeleteTexture(_bloomSceneTex); _bloomSceneTex = -1; }
        if (_bloomSceneFbo != -1) { GL.DeleteFramebuffer(_bloomSceneFbo); _bloomSceneFbo = -1; }
        if (_bloomTexA != -1) { GL.DeleteTexture(_bloomTexA); _bloomTexA = -1; }
        if (_bloomFboA != -1) { GL.DeleteFramebuffer(_bloomFboA); _bloomFboA = -1; }
        if (_bloomTexB != -1) { GL.DeleteTexture(_bloomTexB); _bloomTexB = -1; }
        if (_bloomFboB != -1) { GL.DeleteFramebuffer(_bloomFboB); _bloomFboB = -1; }
        _bloomFboSize = (0, 0);
    }

    /// <summary>Lazily (re)creates the three full-res Rgba8 bloom FBOs sized to
    /// the viewport. Reused across same-size renders; reallocated on resize.
    /// Returns false if creation fails (bloom is then skipped).</summary>
    private bool EnsureBloomFbos(int width, int height)
    {
        if (_bloomFboSize == (width, height) && _bloomSceneFbo != -1) return true;

        DestroyBloomFbos();
        InvalidateTextureBindCache();

        _bloomSceneFbo = CreateBloomTarget(width, height, out _bloomSceneTex);
        _bloomFboA = CreateBloomTarget(width, height, out _bloomTexA);
        _bloomFboB = CreateBloomTarget(width, height, out _bloomTexB);

        bool ok = _bloomSceneFbo != -1 && _bloomFboA != -1 && _bloomFboB != -1;
        if (!ok) { DestroyBloomFbos(); return false; }

        _bloomFboSize = (width, height);
        return true;
    }

    /// <summary>Creates a single full-res Rgba8 color FBO (linear-filtered,
    /// clamp-to-edge) for a bloom stage. Returns the FBO handle (or -1) and
    /// outputs the color texture handle.</summary>
    private int CreateBloomTarget(int width, int height, out int tex)
    {
        tex = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, tex);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8,
            width, height, 0, PixelFormat.Rgba, PixelType.UnsignedByte, IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);

        int fbo = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, tex, 0);
        if (GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer)
            != FramebufferErrorCode.FramebufferComplete)
        {
            GL.DeleteFramebuffer(fbo);
            GL.DeleteTexture(tex);
            tex = -1;
            return -1;
        }
        return fbo;
    }

    /// <summary>Post-tonemap bloom. Captures the composited scene color from
    /// the currently-bound draw FBO (MSAA-resolved via a blit), runs a
    /// bright-pass + two-iteration separable Gaussian into the ping-pong FBOs,
    /// then additively composites the glow back over the scene. Restores the
    /// bound FBO + viewport + depth/blend/sRGB state on exit so the overlay
    /// draws that follow are unaffected. Only called when EnableBloom +
    /// EnableToneMapping are both on.</summary>
    private void RenderBloom(int width, int height)
    {
        if (_bloomShader == null || _ssaoFullscreenVao == -1) return;
        if (width <= 0 || height <= 0) return;

        // The bound draw FBO is the host's scene target (GLWpfControl's FBO or
        // the offscreen MSAA FBO). Capture it so we can read from / restore it.
        // Captured BEFORE EnsureBloomFbos: (re)creating the bloom FBOs leaves the
        // last one bound, and capturing after that "restored" to a bloom FBO, so the
        // composite and every overlay draw after it (overlay lines, markers)
        // landed off-screen. The live viewer only hit that on its first frame / a
        // resize; the offscreen renderer builds a fresh GlRenderer per render, so
        // every bloom-enabled offscreen image lost both its bloom and its overlay.
        GL.GetInteger(GetPName.DrawFramebufferBinding, out int hostFbo);
        if (!EnsureBloomFbos(width, height))
        {
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, hostFbo);
            return;
        }

        // Add the (display-encoded) glow directly to the (display-encoded)
        // scene: disable sRGB encoding for every bloom stage so no stage
        // re-gamma-encodes. Restored to the post-tone-map state at the end.
        GL.Disable(EnableCap.FramebufferSrgb);
        GL.Disable(EnableCap.DepthTest);
        GL.Disable(EnableCap.Blend);
        GL.Viewport(0, 0, width, height);

        // 1) Resolve the bound (possibly MSAA) scene color into a single-sample
        //    texture. Nearest filter: an MSAA resolve already averages samples
        //    (Linear here would double-blur), and for a non-MSAA source it is a
        //    straight copy.
        GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, hostFbo);
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _bloomSceneFbo);
        GL.BlitFramebuffer(0, 0, width, height, 0, 0, width, height,
            ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);

        _bloomShader.Use();
        BindVao(_ssaoFullscreenVao);
        GL.ActiveTexture(TextureUnit.Texture0);

        // 2) Bright-pass: scene -> A.
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _bloomFboA);
        _bloomShader.SetInt("u_pass", 0);
        _bloomShader.SetFloat("u_threshold", BloomThreshold);
        _bloomShader.SetFloat("u_softKnee", BloomSoftKnee);
        BindTexture2D(0, _bloomSceneTex);
        GL.DrawArrays(PrimitiveType.Triangles, 0, 3);

        // 3) Separable Gaussian, two iterations (H,V,H,V) ping-ponging A<->B.
        float tx = 1f / width, ty = 1f / height;
        _bloomShader.SetInt("u_pass", 1);
        for (int iter = 0; iter < 2; iter++)
        {
            // Horizontal: A -> B
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, _bloomFboB);
            _bloomShader.SetVector2("u_direction", tx, 0f);
            BindTexture2D(0, _bloomTexA);
            GL.DrawArrays(PrimitiveType.Triangles, 0, 3);

            // Vertical: B -> A
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, _bloomFboA);
            _bloomShader.SetVector2("u_direction", 0f, ty);
            BindTexture2D(0, _bloomTexB);
            GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
        }

        // 4) Composite the blurred glow (in A) additively over the scene.
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, hostFbo);
        GL.Viewport(0, 0, width, height);
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.One, BlendingFactor.One);
        _bloomShader.SetInt("u_pass", 2);
        _bloomShader.SetFloat("u_intensity", BloomIntensity);
        BindTexture2D(0, _bloomTexA);
        GL.DrawArrays(PrimitiveType.Triangles, 0, 3);

        // Restore state for the overlay draws that follow (matches the
        // post-alpha-blend state in Render(): depth on, blend off, depth-write
        // on, and sRGB encoding back on since tone-mapping is enabled here).
        BindVao(0);
        BindTexture2D(0, 0);
        GL.Disable(EnableCap.Blend);
        GL.Enable(EnableCap.DepthTest);
        GL.DepthMask(true);
        GL.Enable(EnableCap.FramebufferSrgb);
    }

    /// <summary>Lazily creates / resizes the depth+normal prepass FBO, the
    /// SSAO output FBO and the SSAO blur FBO at the current viewport size.
    /// Same lifecycle as the host's MSAA FBO: re-allocated when the viewport
    /// size changes, otherwise reused across renders.</summary>
    private void EnsureSsaoFbos(int width, int height)
    {
        if (_ssaoFboSize == (width, height) && _ssaoFbo != -1) return;

        // Tear down existing resources before reallocating.
        DestroySsaoFbos();
        InvalidateTextureBindCache();

        // Depth prepass texture: depth-only single-sample so SSAO can
        // sample it with bilinear filtering.
        _depthPrepassDepthTex = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, _depthPrepassDepthTex);
        GL.TexImage2D(TextureTarget.Texture2D, 0,
            PixelInternalFormat.DepthComponent24,
            width, height, 0,
            PixelFormat.DepthComponent, PixelType.Float, IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);

        // Normal G-buffer: RGB8 unsigned, encoded view-space normal
        // (*0.5+0.5 in the shader). Linear filter is fine - neighboring
        // smooth-shaded pixels lerp to a still-valid intermediate normal
        // before renormalization in ssao.frag.
        _depthPrepassNormalTex = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, _depthPrepassNormalTex);
        GL.TexImage2D(TextureTarget.Texture2D, 0,
            PixelInternalFormat.Rgb8,
            width, height, 0,
            PixelFormat.Rgb, PixelType.UnsignedByte, IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);

        _depthPrepassFbo = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _depthPrepassFbo);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.DepthAttachment,
            TextureTarget.Texture2D, _depthPrepassDepthTex, 0);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, _depthPrepassNormalTex, 0);
        GL.DrawBuffer(DrawBufferMode.ColorAttachment0);
        GL.ReadBuffer(ReadBufferMode.None);
        var prepassStatus = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (prepassStatus != FramebufferErrorCode.FramebufferComplete)
        {
            throw new InvalidOperationException(
                "SSAO depth-prepass FBO incomplete: " + prepassStatus);
        }

        // SSAO output FBO: single-channel R8 texture holding the raw,
        // noisy hemisphere-kernel result. The separate blur pass
        // (BlurSsao) smooths it into _ssaoBlurTex, which is what
        // basic.frag samples.
        _ssaoTex = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, _ssaoTex);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.R8,
            width, height, 0, PixelFormat.Red, PixelType.UnsignedByte, IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);

        _ssaoFbo = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _ssaoFbo);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, _ssaoTex, 0);
        var ssaoStatus = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (ssaoStatus != FramebufferErrorCode.FramebufferComplete)
        {
            throw new InvalidOperationException(
                "SSAO output FBO incomplete: " + ssaoStatus);
        }

        // SSAO blur output FBO. Same R8 format / size as the raw SSAO
        // texture; receives the box-blur result. basic.frag samples
        // this (not the raw _ssaoTex) so the noise tile period doesn't
        // bleed through into the final image.
        _ssaoBlurTex = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, _ssaoBlurTex);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.R8,
            width, height, 0, PixelFormat.Red, PixelType.UnsignedByte, IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D,
            TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);

        _ssaoBlurFbo = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _ssaoBlurFbo);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, _ssaoBlurTex, 0);
        var blurStatus = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (blurStatus != FramebufferErrorCode.FramebufferComplete)
        {
            throw new InvalidOperationException(
                "SSAO blur FBO incomplete: " + blurStatus);
        }

        GL.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
        _ssaoFboSize = (width, height);
    }

    /// <summary>Renders the scene's opaque + alpha-test geometry to the
    /// depth pre-pass FBO from the camera's POV. The resulting depth
    /// texture feeds the SSAO post-pass; basic.frag's per-fragment
    /// gl_FragCoord-based sampling matches what was rendered here so
    /// AO is consistent with the visible silhouette. Caller must
    /// restore the previously bound FBO + viewport.</summary>
    private void RenderDepthPrepass(ref Matrix4 model, ref Matrix4 view, ref Matrix4 projection,
        int width, int height, Vector4[]? frustum = null, bool includeAlphaTest = false)
    {
        if (_depthOnlyShader == null) return;
        EnsureSsaoFbos(width, height);

        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _depthPrepassFbo);
        GL.Viewport(0, 0, width, height);
        // Background clear value (0.5, 0.5, 1.0) decodes to (0, 0, +1) in
        // view space - a safe "facing camera" fallback for pixels with no
        // geometry, so ssao.frag's normal sample at the far plane doesn't
        // pull garbage. ssao.frag early-outs on far-plane depth anyway,
        // but defensible default in case the early-out is ever loosened.
        GL.ClearColor(0.5f, 0.5f, 1.0f, 1.0f);
        GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

        // Normal matrix is transpose(inverse(mat3(view * model))). Built
        // once per pass since model / view are uniform across all meshes
        // in this prepass (matches the main render pass - per-mesh local
        // transforms are baked into vertex positions).
        var viewModel = model * view;
        var normalMatrix = new Matrix3(viewModel);
        normalMatrix.Invert();
        normalMatrix.Transpose();

        _depthOnlyShader.Use();
        _depthOnlyShader.SetMatrix4("u_model", ref model);
        _depthOnlyShader.SetMatrix4("u_view", ref view);
        _depthOnlyShader.SetMatrix4("u_projection", ref projection);
        _depthOnlyShader.SetMatrix3("u_normalMatrix", ref normalMatrix);
        BeginClipPass(_depthOnlyShader);

        foreach (var mesh in _meshes)
        {
            if (!mesh.ShouldRender) continue;
            if (mesh.RenderAsWireframeFallback) continue;
            // Effect shapes are not surfaces: they neither occlude ambient light nor give a soft
            // effect a depth to fade against (that depth is what this prepass provides).
            if (mesh.IsEffectShader) continue;
            // Grass draws instanced, which this prepass's shader does not do.
            if (mesh.IsGrass) continue;
            // Skip every transparent mesh (alpha-blend AND alpha-test).
            //
            // Alpha-blend: cumulative transparency makes any depth value misleading.
            //
            // Alpha-test: the per-pixel discard produces a hard binary depth edge
            // wherever the threshold flips. SSAO (ssao.frag) samples this prepass
            // depth with a hemispheric kernel and a smoothstep range check, which
            // reads those edges as nearby occluders and darkens the surface
            // underneath - producing a "mask-like" halo around alpha-tested
            // perimeters (hair fringes, eyelashes, brow cards, lace, fur trim).
            // See basic.frag's is_eye AO gate for the same artifact class gated
            // downstream instead of at the source.
            //
            // Shadow and main color passes still include alpha-test geometry;
            // only this SSAO depth prepass excludes it.
            // (includeAlphaTest: the water-depth prepass keeps alpha-tested shapes, with their discard.)
            if (mesh.HasAlphaBlend || (mesh.UseAlphaTest && !includeAlphaTest)) continue;
            if (frustum != null && !IsMeshInFrustum(mesh, frustum)) continue;

            _depthOnlyShader.SetBool("use_alpha_test", mesh.UseAlphaTest);
            _depthOnlyShader.SetFloat("alpha_threshold", mesh.AlphaThreshold);
            _depthOnlyShader.SetFloat("material_alpha", mesh.MaterialAlpha);
            if (mesh.UseAlphaTest)
            {
                BindTexture2D(0, mesh.DiffuseTexture);
            }

            ApplyMeshModel(_depthOnlyShader!, mesh, model);
            SetLodCutUniforms(_depthOnlyShader!, mesh);
            BindMeshVao(mesh);
            GL.DrawElements(PrimitiveType.Triangles, mesh.IndexCount,
                DrawElementsType.UnsignedInt, IndexPointer(mesh));
            DrawCallsDepthPrepass++;
        }
        BindVao(0);
        // Must be cleared before ComputeSsao / BlurSsao, whose full-screen quad
        // shaders never write gl_ClipDistance[0].
        EndClipPass();
    }

    /// <summary>Runs the SSAO post-process: reads the depth prepass
    /// depth + normal textures and the noise texture, writes per-pixel
    /// occlusion factor to the SSAO FBO. Caller must restore the
    /// previously bound FBO + viewport.</summary>
    private void ComputeSsao(ref Matrix4 projection, int width, int height)
    {
        if (_ssaoShader == null || _ssaoSampleKernel == null) return;

        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _ssaoFbo);
        GL.Viewport(0, 0, width, height);
        // Clear isn't strictly needed (the full-screen quad covers every
        // pixel) but is cheap and avoids surprises if an early-out is
        // added later.
        GL.ClearColor(1f, 1f, 1f, 1f);
        GL.Clear(ClearBufferMask.ColorBufferBit);

        _ssaoShader.Use();

        // Bind depth (unit 0), normal G-buffer (unit 1), noise (unit 2).
        BindTexture2D(0, _depthPrepassDepthTex);
        BindTexture2D(1, _depthPrepassNormalTex);
        BindTexture2D(2, _ssaoNoiseTex);

        var invProj = projection.Inverted();
        _ssaoShader.SetMatrix4("u_projection", ref projection);
        _ssaoShader.SetMatrix4("u_invProjection", ref invProj);
        // Kernel is uploaded as 16 separate vec3 uniforms (one per index)
        // because GlShaderProgram doesn't ship an array uploader. The
        // uniform names match the GLSL declaration "uniform vec3 u_kernel[16]".
        for (int i = 0; i < _ssaoSampleKernel.Length; i++)
        {
            var k = _ssaoSampleKernel[i];
            _ssaoShader.SetVector3("u_kernel[" + i + "]", k.X, k.Y, k.Z);
        }
        _ssaoShader.SetVector2("u_noiseScale",
            (float)width / SsaoNoiseSize, (float)height / SsaoNoiseSize);
        // Radius / bias / intensity all driven from the host-mirrored
        // public properties, so the user's settings sliders take effect
        // on the next render. Sensible-default suggestions: ~4 units
        // for radius, ~0.05 for bias, ~1.5 for intensity at Skyrim NPC
        // head scale (head ~22 units tall).
        _ssaoShader.SetFloat("u_radius", SsaoRadius);
        _ssaoShader.SetFloat("u_bias", SsaoBias);
        _ssaoShader.SetFloat("u_intensity", SsaoIntensity);
        _ssaoShader.SetFloat("u_thickness", SsaoThickness);

        GL.Disable(EnableCap.DepthTest);
        BindVao(_ssaoFullscreenVao);
        GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
        BindVao(0);
        GL.Enable(EnableCap.DepthTest);
    }

    /// <summary>Smooths the raw SSAO texture with a 4x4 box blur to
    /// cancel the noise tile pattern. Reads <see cref="_ssaoTex"/>,
    /// writes to <see cref="_ssaoBlurTex"/> which the main pass binds
    /// instead of the raw output. Caller must restore previously bound
    /// FBO + viewport.</summary>
    private void BlurSsao(ref Matrix4 projection, int width, int height)
    {
        if (_ssaoBlurShader == null) return;

        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _ssaoBlurFbo);
        GL.Viewport(0, 0, width, height);
        GL.ClearColor(1f, 1f, 1f, 1f);
        GL.Clear(ClearBufferMask.ColorBufferBit);

        _ssaoBlurShader.Use();
        _ssaoBlurShader.SetVector2("u_texelSize", 1f / width, 1f / height);
        // Bilateral guard: reconstruct view-space depth (u_invProjection) and
        // reject neighbors more than SsaoThickness units away so AO doesn't
        // average across surfaces (e.g. body-in-gaps onto beard strands).
        var invProj = projection.Inverted();
        _ssaoBlurShader.SetMatrix4("u_invProjection", ref invProj);
        _ssaoBlurShader.SetFloat("u_depthThreshold", SsaoThickness);
        // depth G-buffer on unit 1 for the depth-similarity test.
        BindTexture2D(1, _depthPrepassDepthTex);
        BindTexture2D(0, _ssaoTex);

        GL.Disable(EnableCap.DepthTest);
        BindVao(_ssaoFullscreenVao);
        GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
        BindVao(0);
        GL.Enable(EnableCap.DepthTest);
    }

    /// <summary>
    /// Draws edges for every mesh with <see cref="GlMesh.ShowWireframe"/> set
    /// (host-selected overlay), and for every mesh with
    /// <see cref="GlMesh.RenderAsWireframeFallback"/> set (missing-texture
    /// placeholder — these aren't drawn by the solid passes at all). Uses
    /// polygon-mode Line with a negative polygon offset so explicit overlay
    /// edges sit just in front of the solid surface without z-fighting.
    /// </summary>
    private void DrawWireframeOverlay(ref Matrix4 model, ref Matrix4 view, ref Matrix4 projection)
    {
        if (_wireframeShader == null) return;

        // Early exit if nothing wants wireframe — typical case. Reads the
        // frustum-culled list: off-screen meshes need no wireframe either.
        bool any = false;
        for (int i = 0; i < _visibleMain.Count; i++)
        {
            if (!_visibleMain[i].ShouldRender || _visibleMain[i].IsGrass) continue;
            if (_visibleMain[i].ShowWireframe || _visibleMain[i].RenderAsWireframeFallback)
            { any = true; break; }
        }
        if (!any) return;

        _wireframeShader.Use();
        _wireframeShader.SetMatrix4("u_model", ref model);
        _wireframeShader.SetMatrix4("u_view", ref view);
        _wireframeShader.SetMatrix4("u_projection", ref projection);
        BeginClipPass(_wireframeShader);

        GL.PolygonMode(MaterialFace.FrontAndBack, PolygonMode.Line);
        GL.Enable(EnableCap.PolygonOffsetLine);
        GL.PolygonOffset(-1.0f, -1.0f);
        GL.Disable(EnableCap.CullFace);
        GL.LineWidth(1.0f);

        // Three color sources, in precedence order: the mesh's own
        // WireframeColorOverride, else the missing-texture color for fallback
        // shapes, else the default overlay colour. Tracked as
        // loose floats rather than a Vector3 because GlMesh works in
        // System.Numerics while this file works in OpenTK.Mathematics — the same
        // reason every other per-mesh color reaches the shader component-wise.
        // The uniform is updated only when the color actually changes, so a run
        // of same-colored meshes still costs one SetVector3.
        float curR = WireframeColor.X, curG = WireframeColor.Y, curB = WireframeColor.Z;
        _wireframeShader.SetVector3("u_color", curR, curG, curB);

        foreach (var mesh in _visibleMain)
        {
            if (!mesh.ShouldRender || mesh.IsGrass) continue;   // instanced: not drawn by the wireframe shader
            bool wantFallback = mesh.RenderAsWireframeFallback;
            bool wantOverlay = mesh.ShowWireframe;
            if (!wantFallback && !wantOverlay) continue;

            // Absent an explicit override, fallback shapes ALWAYS draw in the
            // missing-texture color even when ShowWireframe is also true — the
            // missing-texture state is the more important diagnostic.
            float wantR, wantG, wantB;
            if (mesh.WireframeColorOverride is { } ov)
            {
                wantR = ov.X; wantG = ov.Y; wantB = ov.Z;
            }
            else
            {
                var group = wantFallback ? MissingTextureWireframeColor : WireframeColor;
                wantR = group.X; wantG = group.Y; wantB = group.Z;
            }

            if (wantR != curR || wantG != curG || wantB != curB)
            {
                _wireframeShader.SetVector3("u_color", wantR, wantG, wantB);
                curR = wantR; curG = wantG; curB = wantB;
            }

            ApplyMeshModel(_wireframeShader!, mesh, model);
            BindMeshVao(mesh);
            GL.DrawElements(PrimitiveType.Triangles, mesh.IndexCount,
                DrawElementsType.UnsignedInt, IndexPointer(mesh));
        }

        BindVao(0);
        EndClipPass();
        GL.PolygonMode(MaterialFace.FrontAndBack, PolygonMode.Fill);
        GL.Disable(EnableCap.PolygonOffsetLine);
        GL.Enable(EnableCap.CullFace);
    }

    /// <summary>
    /// Outline pass for meshes flagged <see cref="GlMesh.ShowOutline"/> (the
    /// selection highlight), stencil-based. The host surface has no stencil buffer
    /// (Avalonia's composition surface reports 0 stencil bits), so the pass renders
    /// into a private depth+stencil framebuffer (<see cref="EnsureOutlineFbo"/>) and
    /// composites the result over the scene. Two steps: a mark pass draws each
    /// outlined mesh's own (unscaled) geometry writing stencil = 1 over the mesh's
    /// whole projected footprint — alpha-blended meshes (roads) never write depth in
    /// the main pass, but the mark pass draws them regardless, so their footprint is
    /// marked all the same; then the rim pass draws each mesh enlarged around its
    /// bounding-sphere center (uniform scale, sized so the rim keeps a constant
    /// screen width) with the default back-face culling — only the hull's
    /// camera-facing triangles — and the stencil test set to "stencil == 0", so only
    /// the rim where the enlarged silhouette extends past the real one paints. The
    /// stencil test is what makes this work for every mesh: the hull's interior is
    /// rejected wherever the mesh itself is, including through alpha-blended
    /// surfaces, and single-sided meshes (roads, water) are outlined because the
    /// hull draws the camera-facing side (their only surfaces) — from the hidden
    /// side nothing draws, matching the mesh itself being culled there. The depth
    /// test stays off for both steps, so the rim is never occluded: a selected
    /// object's outline shows in front of everything else, including geometry in
    /// front of it (the editor-selection convention). The composite lays the painted
    /// rim over the scene with plain alpha blending; the outline buffer is linear,
    /// so the host's sRGB encode applies on the final write exactly as if the rim
    /// had been drawn there directly.
    /// </summary>
    private void DrawOutlinePass(ref Matrix4 model, ref Matrix4 view, ref Matrix4 projection,
        float pixelScale, int width, int height)
    {
        if (_outlineShader == null || _outlineCompositeShader == null || _ssaoFullscreenVao == -1) return;

        // Early exit if nothing wants an outline — typical case. Scans all meshes, not
        // the frustum-culled list: editor-marker meshes (the pick handles) are excluded
        // from ShouldRender and so from the culled list, yet a selected reference's
        // outline is drawn on its marker. Off-screen hulls cost a clipped-out draw at
        // most — the GPU clips them.
        bool any = false;
        for (int i = 0; i < _meshes.Count; i++)
        {
            if (IsOutlineCandidate(_meshes[i])) { any = true; break; }
        }
        if (!any) return;
        if (width <= 0 || height <= 0) return;

        GL.GetInteger(GetPName.DrawFramebufferBinding, out int hostFbo);
        if (!EnsureOutlineFbo(width, height)) return;
        bool depthWas = GL.IsEnabled(EnableCap.DepthTest);
        bool cullWas = GL.IsEnabled(EnableCap.CullFace);
        bool blendWas = GL.IsEnabled(EnableCap.Blend);
        bool srgbWas = GL.IsEnabled(EnableCap.FramebufferSrgb);

        // Render the rim into the private target. Depth stays off for the whole
        // pass: the rim is never occluded, so a selected object's outline shows in
        // front of everything else.
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, _outlineFbo);
        GL.Viewport(0, 0, width, height);
        GL.ClearColor(0f, 0f, 0f, 0f);
        GL.ClearStencil(0);
        GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.StencilBufferBit);

        _outlineShader.Use();
        _outlineShader.SetMatrix4("u_model", ref model);
        _outlineShader.SetMatrix4("u_view", ref view);
        _outlineShader.SetMatrix4("u_projection", ref projection);
        BeginClipPass(_outlineShader);
        GL.Disable(EnableCap.DepthTest);
        GL.Disable(EnableCap.Blend);
        GL.Disable(EnableCap.FramebufferSrgb);
        GL.Enable(EnableCap.CullFace);
        GL.CullFace(CullFaceMode.Back);
        GL.Enable(EnableCap.StencilTest);

        // Mark pass: stencil = 1 over the mesh's whole projected footprint. With the
        // depth test off this marks the footprint even where other geometry covers
        // the mesh — which is what keeps the rim visible in front of everything.
        GL.ColorMask(false, false, false, false);
        GL.DepthMask(false);
        GL.StencilFunc(StencilFunction.Always, 1, 0xff);
        GL.StencilOp(StencilOp.Keep, StencilOp.Keep, StencilOp.Replace);
        _outlineShader.SetFloat("u_scale", 1f);
        foreach (var mesh in _meshes)
        {
            if (!IsOutlineCandidate(mesh)) continue;
            ApplyMeshModel(_outlineShader!, mesh, model);
            BindMeshVao(mesh);
            GL.DrawElements(PrimitiveType.Triangles, mesh.IndexCount,
                DrawElementsType.UnsignedInt, IndexPointer(mesh));
        }

        // Rim pass: the mesh enlarged around its center, camera-facing hull
        // triangles only, painting only where the stencil is still 0 — outside the
        // mesh's own footprint. The stencil test rejects the hull's interior for
        // every mesh, including alpha-blended ones whose surface never wrote depth.
        // Depth stays off, so the rim paints over anything in front of the mesh.
        GL.ColorMask(true, true, true, true);
        GL.StencilFunc(StencilFunction.Equal, 0, 0xff);
        GL.StencilOp(StencilOp.Keep, StencilOp.Keep, StencilOp.Keep);
        GL.LineWidth(1.0f);

        // Per-mesh color, center and scale, updated only on change (same pattern as
        // the wireframe overlay's color tracking).
        float curR = OutlineColor.X, curG = OutlineColor.Y, curB = OutlineColor.Z;
        float curScale = 1f;
        var curCenter = Vector3.Zero;
        _outlineShader.SetVector3("u_color", curR, curG, curB);

        foreach (var mesh in _meshes)
        {
            if (!IsOutlineCandidate(mesh)) continue;

            float wantR, wantG, wantB;
            if (mesh.OutlineColor is { } oc) { wantR = oc.X; wantG = oc.Y; wantB = oc.Z; }
            else { wantR = OutlineColor.X; wantG = OutlineColor.Y; wantB = OutlineColor.Z; }

            // Rim width in world units at the mesh's distance, converted to a scale
            // factor around the bounding sphere: offset / radius. Meshes without CPU
            // geometry have no bounds — a fixed 2% growth keeps them outlined.
            var (localCenter, localRadius) = mesh.LocalBoundingSphere;
            float scale;
            if (localRadius > 0f)
            {
                var worldCenter = mesh.ModelTransform is { } m
                    ? Vector3.TransformPosition(new Vector3(localCenter.X, localCenter.Y, localCenter.Z), m)
                    : new Vector3(localCenter.X, localCenter.Y, localCenter.Z);
                var worldRadius = localRadius * MeshModelScale(mesh);
                var distance = (worldCenter - _billboardEye).Length;
                var offset = mesh.OutlineThickness * pixelScale * distance;
                scale = 1f + offset / MathF.Max(worldRadius, 1e-3f);
            }
            else
            {
                scale = 1.02f;
            }

            if (wantR != curR || wantG != curG || wantB != curB)
            {
                _outlineShader.SetVector3("u_color", wantR, wantG, wantB);
                curR = wantR; curG = wantG; curB = wantB;
            }
            if (scale != curScale)
            {
                _outlineShader.SetFloat("u_scale", scale);
                curScale = scale;
            }
            var center = new Vector3(localCenter.X, localCenter.Y, localCenter.Z);
            if (center != curCenter)
            {
                _outlineShader.SetVector3("u_center", center.X, center.Y, center.Z);
                curCenter = center;
            }

            ApplyMeshModel(_outlineShader!, mesh, model);
            BindMeshVao(mesh);
            GL.DrawElements(PrimitiveType.Triangles, mesh.IndexCount,
                DrawElementsType.UnsignedInt, IndexPointer(mesh));
        }

        EndClipPass();
        GL.Disable(EnableCap.StencilTest);

        // Composite the painted rim over the scene with plain alpha blending. The
        // outline buffer is linear, so the host's sRGB encode (restored here)
        // applies on the final write, matching a direct draw.
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, hostFbo);
        GL.Viewport(0, 0, width, height);
        if (srgbWas) GL.Enable(EnableCap.FramebufferSrgb);
        GL.Disable(EnableCap.DepthTest);
        GL.Enable(EnableCap.Blend);
        GL.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        BindVao(_ssaoFullscreenVao);
        _outlineCompositeShader.Use();
        BindTexture2D(0, _outlineColorTex);
        _outlineCompositeShader.SetInt("u_outline", 0);
        GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
        BindTexture2D(0, 0);

        // Restore the state the passes after this one expect (depth on, blend off,
        // depth writes on).
        BindVao(0);
        if (depthWas) GL.Enable(EnableCap.DepthTest); else GL.Disable(EnableCap.DepthTest);
        if (!blendWas) GL.Disable(EnableCap.Blend);
        if (cullWas) GL.Enable(EnableCap.CullFace); else GL.Disable(EnableCap.CullFace);
        GL.DepthMask(true);
    }

    /// <summary>Whether the outline pass should consider this mesh: flagged for an
    /// outline, not instanced grass, and either a normally rendered mesh, an editor
    /// marker (never drawn itself, but a selected reference's outline is drawn on its
    /// marker — the pick handle), or a disabled reference while the disabled toggle
    /// shows it (hidden ones outline nothing).</summary>
    private bool IsOutlineCandidate(GlMesh mesh) =>
        !mesh.IsGrass && mesh.ShowOutline
        && (mesh.ShouldRender || mesh.IsEditorMarker || (mesh.IsInitiallyDisabled && ShowDisabledRefs));

    /// <summary>The mesh's model transform's uniform-ish scale (largest basis vector
    /// length), for converting model-local radii to world space.</summary>
    private static float MeshModelScale(GlMesh mesh)
    {
        if (mesh.ModelTransform is not { } m) return 1f;
        return MathF.Max(
            MathF.Max(new Vector3(m.M11, m.M12, m.M13).Length,
                      new Vector3(m.M21, m.M22, m.M23).Length),
            new Vector3(m.M31, m.M32, m.M33).Length);
    }

    /// <summary>
    /// Recomputes view-space light directions only when the view matrix or any
    /// light's world-space direction/type has changed since the last frame.
    /// OpenTK uses row-vector convention (v * M), matching how GLSL interprets
    /// the uploaded matrix. Using M * v here would apply the transpose rotation
    /// and cause the lit side of the mesh to drift as the camera orbits.
    /// </summary>
    private void EnsureViewSpaceLightDirs(ref Matrix4 view)
    {
        bool dirty = !_hasCachedLightDirs || view != _cachedLightUploadView;
        if (!dirty)
        {
            for (int i = 0; i < 5; i++)
            {
                if (Lights[i].Type != _cachedLightTypes[i] ||
                    Lights[i].Direction != _cachedLightWorldDirs[i])
                {
                    dirty = true;
                    break;
                }
            }
        }
        if (!dirty) return;

        var viewMat3 = new Matrix3(view);
        for (int i = 0; i < 5; i++)
        {
            if (Lights[i].Type == 2)
            {
                var viewDir = Lights[i].Direction * viewMat3;
                viewDir.Normalize();
                _cachedViewSpaceLightDirs[i] = viewDir;
            }
            _cachedLightTypes[i] = Lights[i].Type;
            _cachedLightWorldDirs[i] = Lights[i].Direction;
        }
        _cachedLightUploadView = view;
        _hasCachedLightDirs = true;
    }

    /// <summary>
    /// Renders solid 3D arrows (cylinder shaft + cone head) showing each enabled
    /// directional light's shining direction (source → model) and magnitude.
    /// The stored <see cref="LightData.Direction"/> is the surface-to-light
    /// vector, so arrows point along its negation. Selected arrows brighten and
    /// thicken slightly for visual distinction.
    ///
    /// <para>Arrows tip at <paramref name="camera"/>.Target and scale with
    /// <paramref name="camera"/>.Distance so they stay roughly the same
    /// on-screen size regardless of how tightly the host frames the model.
    /// Without this, head-only Auto framing would push fixed-size arrows
    /// (originally sized for full-body framing at distance ≈ 350) clean
    /// out of the viewport.</para>
    /// </summary>
    private void DrawDirectionalLightArrows(OrbitCamera camera, ref Matrix4 view, ref Matrix4 projection)
    {
        if (_debugShader == null) return;

        // Reset cached segments; we repopulate only for lights we draw.
        for (int i = 0; i < _arrowSegments.Length; i++)
            _arrowSegments[i] = default;

        _debugShader.Use();
        _debugShader.SetMatrix4("u_view", ref view);
        _debugShader.SetMatrix4("u_projection", ref projection);
        _debugShader.SetFloat("u_shaded", 1f);
        // Opaque. debug.frag gained u_alpha for the clip-plane fill; an unset
        // uniform defaults to 0, so every caller must push it or draw invisible.
        _debugShader.SetFloat("u_alpha", 1f);

        BindVao(_debugVao);
        GL.BindBuffer(BufferTarget.ArrayBuffer, _debugVbo);

        bool depthWasEnabled = GL.IsEnabled(EnableCap.DepthTest);
        bool cullWasEnabled = GL.IsEnabled(EnableCap.CullFace);
        // Arrow gizmos always draw on top of the model so the user can find them
        // regardless of orbit angle.
        GL.Disable(EnableCap.DepthTest);
        GL.Enable(EnableCap.CullFace);
        GL.CullFace(CullFaceMode.Back);

        // Constant on-screen size: world-space length scales linearly with the
        // camera's orbit distance. Since perspective shrinks objects by
        // 1/cameraDistance, length ∝ cameraDistance keeps the arrow's pixel
        // footprint stable across framings (head close-up vs full-body wide).
        float camDistance = MathF.Max(camera.Distance, camera.MinDistance);

        for (int i = 1; i <= 3; i++)
        {
            if (Lights[i].Type != 2) continue;
            if (Lights[i].Intensity <= 0f) continue;

            var toLight = Lights[i].Direction;
            if (toLight.LengthSquared < 1e-8f) continue;

            var shineDir = -toLight;
            shineDir.Normalize();

            // Length-as-fraction-of-camera-distance, modulated by light intensity
            // so brighter lights still read as longer arrows (preserving the
            // visual cue from the previous fixed-world-units mapping). Above
            // 100% the slope flattens so 300% lights don't dominate the view.
            float intensityVis = MathF.Min(Lights[i].Intensity, 3.0f);
            float lengthFraction =
                  0.05f
                + 0.15f * MathF.Min(intensityVis, 1f)
                + 0.05f * MathF.Max(intensityVis - 1f, 0f);
            float length = camDistance * lengthFraction;

            bool selected = SelectedLightIndex == i;
            float radius = length * (selected ? 0.040f : 0.030f);
            float headLen = length * 0.22f;
            float headRad = length * (selected ? 0.085f : 0.065f);
            float shaftLen = length - headLen;

            // Anchor the tip at the camera's look-at point so arrows track
            // whatever the host framed (a face close-up, a full body, a room)
            // instead of the old fixed chest-height.
            var tip = camera.Target;
            var tail = tip - shineDir * length;
            var shaftEnd = tip - shineDir * headLen;

            _arrowSegments[i] = new ArrowSegment
            {
                Tail = tail, Tip = tip, Radius = headRad, Valid = true,
            };

            // Base color: blend the light's actual color toward a saturated
            // default per-slot hue so arrows remain identifiable even if the
            // user picks a near-white color.
            var baseHue = _arrowColors[Math.Min(i, _arrowColors.Length - 1)];
            var lightCol = Lights[i].Color;
            var c = Vector3.Lerp(baseHue, lightCol, 0.45f);
            if (selected) c *= 1.35f; // boost brightness for selection
            _debugShader.SetVector3("u_color", MathF.Min(c.X, 1.6f), MathF.Min(c.Y, 1.6f), MathF.Min(c.Z, 1.6f));

            var verts = BuildArrowMesh(tail, shaftEnd, tip, shineDir, radius, headRad);
            GL.BufferData(BufferTarget.ArrayBuffer,
                verts.Length * sizeof(float), verts, BufferUsageHint.DynamicDraw);
            GL.DrawArrays(PrimitiveType.Triangles, 0, verts.Length / 6);
        }

        _debugShader.SetFloat("u_shaded", 0f);
        if (depthWasEnabled) GL.Enable(EnableCap.DepthTest);
        if (!cullWasEnabled) GL.Disable(EnableCap.CullFace);
        BindVao(0);
    }

    /// <summary>
    /// Builds a triangle mesh (position + world-space normal, interleaved 6 floats
    /// per vertex) for a single arrow composed of a cylindrical shaft, a disk at
    /// the shaft's far end, and a conical head. All triangles are wound CCW from
    /// outside so back-face culling hides interiors.
    /// </summary>
    private static float[] BuildArrowMesh(Vector3 tail, Vector3 shaftEnd, Vector3 tip,
        Vector3 shineDir, float shaftRadius, float headRadius)
    {
        const int sides = 16;
        // Orthonormal basis perpendicular to shineDir
        var up = MathF.Abs(shineDir.Y) < 0.95f ? Vector3.UnitY : Vector3.UnitX;
        var u = Vector3.Normalize(Vector3.Cross(shineDir, up));
        var v = Vector3.Normalize(Vector3.Cross(shineDir, u));

        // Pre-compute ring offsets and outward normals.
        var ringDirs = new Vector3[sides];
        for (int s = 0; s < sides; s++)
        {
            float t = (s / (float)sides) * MathF.PI * 2f;
            ringDirs[s] = u * MathF.Cos(t) + v * MathF.Sin(t);
        }

        // Triangle count:
        //   Shaft:     sides * 2 quads * 3 verts = sides * 6
        //   Back cap:  sides triangles             = sides * 3
        //   Head ring: sides quads                  = sides * 6  (disk at shaft end)
        //   Cone:      sides triangles              = sides * 3
        // Total:       sides * 18
        var data = new float[sides * 18 * 6];
        int w = 0;

        void AddVert(Vector3 p, Vector3 n)
        {
            data[w++] = p.X; data[w++] = p.Y; data[w++] = p.Z;
            data[w++] = n.X; data[w++] = n.Y; data[w++] = n.Z;
        }

        // --- Shaft (cylinder between tail and shaftEnd) ---
        for (int s = 0; s < sides; s++)
        {
            int s2 = (s + 1) % sides;
            var nA = ringDirs[s];
            var nB = ringDirs[s2];
            var a0 = tail     + nA * shaftRadius;
            var a1 = shaftEnd + nA * shaftRadius;
            var b0 = tail     + nB * shaftRadius;
            var b1 = shaftEnd + nB * shaftRadius;
            // Quad as two triangles, outward-facing.
            AddVert(a0, nA); AddVert(b0, nB); AddVert(a1, nA);
            AddVert(a1, nA); AddVert(b0, nB); AddVert(b1, nB);
        }

        // --- Back cap (disk at tail, facing -shineDir) ---
        var tailNormal = -shineDir;
        for (int s = 0; s < sides; s++)
        {
            int s2 = (s + 1) % sides;
            var p1 = tail + ringDirs[s] * shaftRadius;
            var p2 = tail + ringDirs[s2] * shaftRadius;
            AddVert(tail, tailNormal); AddVert(p2, tailNormal); AddVert(p1, tailNormal);
        }

        // --- Head ring (annular disk between shaft radius and head radius at shaftEnd,
        //     facing -shineDir, so the head's back side is visible). ---
        for (int s = 0; s < sides; s++)
        {
            int s2 = (s + 1) % sides;
            var p1 = shaftEnd + ringDirs[s] * shaftRadius;
            var p2 = shaftEnd + ringDirs[s2] * shaftRadius;
            var q1 = shaftEnd + ringDirs[s] * headRadius;
            var q2 = shaftEnd + ringDirs[s2] * headRadius;
            AddVert(p1, tailNormal); AddVert(p2, tailNormal); AddVert(q1, tailNormal);
            AddVert(q1, tailNormal); AddVert(p2, tailNormal); AddVert(q2, tailNormal);
        }

        // --- Cone head (from ring at shaftEnd (head radius) to tip) ---
        // Compute slanted normals so the cone shades correctly.
        float coneHeight = (tip - shaftEnd).Length;
        float slant = MathF.Sqrt(coneHeight * coneHeight + headRadius * headRadius);
        float nAxial = headRadius / slant;    // component along +shineDir
        float nRadial = coneHeight / slant;   // component radially outward
        for (int s = 0; s < sides; s++)
        {
            int s2 = (s + 1) % sides;
            var p1 = shaftEnd + ringDirs[s] * headRadius;
            var p2 = shaftEnd + ringDirs[s2] * headRadius;
            var n1 = Vector3.Normalize(ringDirs[s] * nRadial + shineDir * nAxial);
            var n2 = Vector3.Normalize(ringDirs[s2] * nRadial + shineDir * nAxial);
            var nTip = Vector3.Normalize((n1 + n2) * 0.5f);
            AddVert(p1, n1); AddVert(p2, n2); AddVert(tip, nTip);
        }

        return data;
    }

    /// <summary>
    /// Sets u_model for one mesh: its <see cref="GlMesh.ModelTransform"/> composed with the pass's
    /// shared model matrix, or the shared matrix again after a placed mesh. Meshes without a
    /// placement cost nothing.
    /// </summary>
    private void ApplyMeshModel(GlShaderProgram shader, GlMesh mesh, Matrix4 shared)
    {
        if (IsBillboarded(mesh))
        {
            var placed = mesh.ModelTransform is { } bp ? bp * shared : shared;
            var m = BillboardTurn(mesh.BillboardFrame!.Value, mesh.BillboardMode, placed, _billboardEye, _billboardUp, _billboardBack) * placed;
            shader.SetMatrix4("u_model", ref m);
            _modelOverriddenOn = shader;
        }
        else if (mesh.ModelTransform is { } placement)
        {
            var m = placement * shared;
            shader.SetMatrix4("u_model", ref m);
            _modelOverriddenOn = shader;
        }
        else if (ReferenceEquals(_modelOverriddenOn, shader))
        {
            shader.SetMatrix4("u_model", ref shared);
            _modelOverriddenOn = null;
        }
    }
    /// <summary>Whether <paramref name="mesh"/> is turned toward the camera this frame: it carries a
    /// billboard node's frame (<see cref="GlMesh.BillboardFrame"/>) and <see cref="Billboards"/> is on.</summary>
    private bool IsBillboarded(GlMesh mesh) => Billboards && mesh.BillboardFrame is not null && mesh.BillboardMode >= 0;

    /// <summary>
    /// The vertex-space matrix that turns a billboarded shape about its node's origin: the node's
    /// authored frame K is replaced by K', the same origin and axis lengths with axes chosen from
    /// the camera, so a vertex goes p -> p K^-1 K'. The camera (its position, up and backward
    /// axes, world space) is taken into the mesh's vertex space through
    /// <paramref name="placed"/>. Gamebryo's convention: the node's local Z faces the camera and
    /// local Y is up (NifSkope draws every billboard with the view rotation reset, so local X, Y,
    /// Z = screen right, up, toward the viewer). Per mode (nif.xml BillboardMode; the roll and
    /// about-up rules follow OpenMW's NiBillboardNode port, components/nifosg/autotransform.cpp):
    /// 0 ALWAYS_FACE_CAMERA: Z against the view direction, Y the authored Y kept as upright as it
    /// can be; 2 RIGID_FACE_CAMERA: Z against the view direction, Y the camera's up; 3 / 4
    /// ALWAYS / RIGID_FACE_CENTER: the same with Z toward the camera's position; 1 / 9
    /// ROTATE_ABOUT_UP: turned about the authored Y only, Z toward the camera's position;
    /// 5 BSROTATE_ABOUT_UP: turned about the authored Z only (nif.xml; vanilla torch sprites lie
    /// in their local XZ plane), with -Y toward the camera's position (the facing sign is not
    /// sourced; it keeps local X on screen right, so the sprite is not mirrored).
    /// </summary>
    internal static Matrix4 BillboardTurn(Matrix4 k, int mode, Matrix4 placed, Vector3 cameraEye, Vector3 cameraUp, Vector3 cameraBack)
    {
        Matrix4 toVertex;
        try { toVertex = placed.Inverted(); }
        catch (InvalidOperationException) { return Matrix4.Identity; }
        var eye = Vector3.TransformPosition(cameraEye, toVertex);
        var camUp = SafeUnit(Vector3.TransformVector(cameraUp, toVertex), Vector3.UnitY);
        var toViewer = SafeUnit(Vector3.TransformVector(cameraBack, toVertex), Vector3.UnitZ);

        var o = k.Row3.Xyz;
        Vector3 ax = k.Row0.Xyz, ay = k.Row1.Xyz, az = k.Row2.Xyz;
        float sx = ax.Length, sy = ay.Length, sz = az.Length;
        if (sx < 1e-8f || sy < 1e-8f || sz < 1e-8f) return Matrix4.Identity;
        Vector3 bx = ax / sx, by = ay / sy, bz = az / sz;
        var toEye = SafeUnit(eye - o, toViewer);

        Vector3 x, y, z;
        switch (mode)
        {
            case 1 or 9:   // ROTATE_ABOUT_UP: about the authored Y
                y = by;
                z = SafeUnit(toEye - Vector3.Dot(toEye, by) * by, bz);
                x = Vector3.Cross(y, z);
                break;
            case 5:        // BSROTATE_ABOUT_UP: about the authored Z, -Y faces the camera
            {
                z = bz;
                var f = SafeUnit(toEye - Vector3.Dot(toEye, bz) * bz, -by);
                y = -f;
                x = Vector3.Cross(y, z);
                break;
            }
            default:       // 0 / 2: view direction; 3 / 4: camera position
            {
                z = mode is 3 or 4 ? toEye : toViewer;
                var upRef = mode is 2 or 4 ? camUp : by;
                y = SafeUnit(upRef - Vector3.Dot(upRef, z) * z, SafeUnit(camUp - Vector3.Dot(camUp, z) * z, bx));
                x = Vector3.Cross(y, z);
                break;
            }
        }
        var turned = new Matrix4(new Vector4(x * sx, 0f), new Vector4(y * sy, 0f), new Vector4(z * sz, 0f), new Vector4(o, 1f));
        Matrix4 kInv;
        try { kInv = k.Inverted(); }
        catch (InvalidOperationException) { return Matrix4.Identity; }
        return kInv * turned;
    }

    private static Vector3 SafeUnit(Vector3 v, Vector3 fallback)
    {
        float l = v.Length;
        return l > 1e-6f ? v / l : fallback;
    }

    // The camera this frame, in world space, for billboards (set at the top of Render()).
    private Vector3 _billboardEye, _billboardUp = Vector3.UnitY, _billboardBack = Vector3.UnitZ;

    // Non-owning marker of which program currently holds a per-mesh u_model (not a GL handle
    // this renderer owns, hence object rather than GlShaderProgram).
    private object? _modelOverriddenOn;
    private Matrix4 _frameModel = Matrix4.Identity;

    /// <summary>World-space bounding sphere of a mesh under the frame's model matrix:
    /// the local sphere's center transformed by <c>ModelTransform * model</c>, with the
    /// radius scaled by the transform's largest basis-vector length (conservative for
    /// non-uniform placement transforms; <paramref name="model"/> is a uniform scale).</summary>
    private static (Vector3 Center, float Radius) WorldBoundingSphere(GlMesh mesh, Matrix4 model)
    {
        var (lc, lr) = mesh.LocalBoundingSphere;
        var effective = mesh.ModelTransform is { } placement ? placement * model : model;
        var center = Vector3.TransformPosition(new Vector3(lc.X, lc.Y, lc.Z), effective);
        var scale = effective.ExtractScale();
        float maxScale = MathF.Max(scale.X, MathF.Max(scale.Y, scale.Z));
        return (center, lr * maxScale);
    }

    /// <summary>Builds the per-frame culled draw lists from the camera frustum.
    /// <see cref="_visibleMain"/> preserves NIF block order (the alpha-blend pass's
    /// decal layering depends on it); <see cref="_visibleSorted"/> is the same set
    /// stably reordered by diffuse texture for the opaque/alpha-test passes, where
    /// draw order is depth-resolved anyway and consecutive same-texture meshes share
    /// binds. Meshes without CPU positions (no bounds known) and instanced grass
    /// (per-instance culling is a later phase) always draw.</summary>
    private void BuildVisibleLists(Vector4[] frustum)
    {
        _visibleMain.Clear();
        _visibleSorted.Clear();
        bool cull = EnableFrustumCulling;
        foreach (var mesh in _meshes)
        {
            // Editor markers render only while the toggle is on; hidden or not, they stay
            // registered and pickable (the picker reads the meshes, not these lists).
            // Initially disabled references render only while their toggle is on too.
            if (mesh.IsEditorMarker && !ShowEditorMarkers) continue;
            if (mesh.IsInitiallyDisabled && !ShowDisabledRefs) continue;
            if (mesh.IsWater && !ShowWater) continue;
            if (mesh.IsGrass && !ShowGrass) continue;
            if (!mesh.ShouldRender) continue;
            if (cull && !IsMeshInFrustum(mesh, frustum)) { CulledMain++; continue; }
            _visibleMain.Add(mesh);
        }
        _visibleSorted.AddRange(_visibleMain);
        // Stable sort: NIF order preserved within one texture.
        _visibleSorted.Sort(static (a, b) => a.DiffuseTexture.CompareTo(b.DiffuseTexture));
    }

    private bool IsMeshInFrustum(GlMesh mesh, Vector4[] frustum)
    {
        if (!EnableFrustumCulling) return true;
        if (mesh.IsGrass) return true;
        if (mesh.CpuPositions is not { Length: > 0 }) return true;
        var (center, radius) = WorldBoundingSphere(mesh, _frameModel);
        return Frustum.Contains(frustum, center, radius);
    }

    /// <summary>The engine's shadow-caster rules, shared by the sun pass and the
    /// point-light cube faces (and by the per-light radius scoping, which must not
    /// admit a mesh the face passes would reject).</summary>
    private bool IsShadowCaster(GlMesh mesh)
    {
        // Pure alpha-blend shapes (no alpha-test bit) don't cast useful
        // shadows; their cast would just be a soft amorphous blob.
        if (mesh.HasAlphaBlend && !mesh.UseAlphaTest) return false;
        // Eyes are inside the head — their cast shadow would always be
        // self-occluding noise. Skip.
        if (mesh.IsEye) return false;
        // Effect shapes (flames, smoke, light shafts) cast no shadow in the engine.
        if (mesh.IsEffectShader) return false;
        // Editor markers (the pick handles and the placed-marker gizmos) are editor
        // geometry — never shadow casters, shown or not.
        if (mesh.IsEditorMarker) return false;
        // A hidden disabled reference casts no shadow; shown, it casts like any mesh.
        if (mesh.IsInitiallyDisabled && !ShowDisabledRefs) return false;
        // Grass receives sun shadows but casts none in the engine.
        if (mesh.IsGrass) return false;
        // Strategy A: optionally drop hair as a caster so bangs don't
        // throw a hard shadow onto the forehead.
        if (ExcludeHairShadowCaster && mesh.IsHairTintShader) return false;
        return true;
    }

    /// <summary>Hashes everything the shadow depth passes read: the mesh set with each
    /// mesh's transform and caster-relevant render state, the sun's parameters, the
    /// shadow frustum settings, the clip plane, and the point lights. A frame whose
    /// hash matches the previous one reuses both shadow maps untouched. O(meshes) with
    /// cheap field reads - microseconds at 4,447 meshes, versus thousands of draw calls
    /// saved.</summary>
    private ulong ComputeShadowSignature()
    {
        ulong h = 14695981039346656037UL;
        h = Mix(h, (ulong)_meshListVersion);
        h = Mix(h, BitConverter.SingleToUInt32Bits(ModelScale));
        h = Mix(h, EnableShadows ? 1UL : 0UL);
        h = Mix(h, ClipEnabled ? 1UL : 0UL);
        h = Mix(h, (ulong)ClipPlane.X.GetHashCode());
        h = Mix(h, (ulong)ClipPlane.Y.GetHashCode());
        h = Mix(h, (ulong)ClipPlane.Z.GetHashCode());
        h = Mix(h, (ulong)ClipPlane.W.GetHashCode());
        var sun = Lights[1];
        h = Mix(h, BitConverter.SingleToUInt32Bits(sun.Direction.X));
        h = Mix(h, BitConverter.SingleToUInt32Bits(sun.Direction.Y));
        h = Mix(h, BitConverter.SingleToUInt32Bits(sun.Direction.Z));
        h = Mix(h, BitConverter.SingleToUInt32Bits(sun.Color.X));
        h = Mix(h, BitConverter.SingleToUInt32Bits(sun.Color.Y));
        h = Mix(h, BitConverter.SingleToUInt32Bits(sun.Color.Z));
        h = Mix(h, BitConverter.SingleToUInt32Bits(sun.Intensity));
        h = Mix(h, ShadowBounds is { } b ? (ulong)b.GetHashCode() : 0UL);
        h = Mix(h, TightShadowFrustum ? 1UL : 0UL);
        h = Mix(h, BitConverter.SingleToUInt32Bits(ShadowFrustumRadius));
        h = Mix(h, ExcludeHairShadowCaster ? 1UL : 0UL);
        foreach (var mesh in _meshes)
        {
            h = Mix(h, (ulong)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(mesh));
            h = Mix(h, (ulong)(mesh.ModelTransform?.GetHashCode() ?? 0));
            // Caster-relevant state the depth passes branch on. Visibility
            // (ShouldRender) matters: hiding a mesh must retire its shadow.
            int bits = (mesh.ShouldRender ? 1 : 0)
                | (mesh.UseAlphaTest ? 2 : 0)
                | (mesh.IsEye ? 4 : 0)
                | (mesh.IsEffectShader ? 8 : 0)
                | (mesh.IsGrass ? 16 : 0)
                | (mesh.RenderAsWireframeFallback ? 32 : 0)
                | (mesh.IsHairTintShader ? 64 : 0);
            h = Mix(h, (ulong)bits);
            h = Mix(h, BitConverter.SingleToUInt32Bits(mesh.AlphaThreshold));
            h = Mix(h, BitConverter.SingleToUInt32Bits(mesh.MaterialAlpha));
        }
        int n = Math.Min(PointLights.Count, MaxPointLights);
        for (int i = 0; i < n; i++)
        {
            var pl = PointLights[i];
            h = Mix(h, BitConverter.SingleToUInt32Bits(pl.Position.X));
            h = Mix(h, BitConverter.SingleToUInt32Bits(pl.Position.Y));
            h = Mix(h, BitConverter.SingleToUInt32Bits(pl.Position.Z));
            h = Mix(h, BitConverter.SingleToUInt32Bits(pl.Radius));
            h = Mix(h, pl.CastsShadow ? 1UL : 0UL);
        }
        return h;
    }

    private static ulong Mix(ulong h, ulong v) => (h ^ v) * 1099511628211UL;

    // Once-per-render-lifetime guard for the culling summary, like the GL-state and
    // draw-list dumps: the live preview's continuous loop would otherwise spam it.
    // Re-armed when the host re-binds DiagnosticLog.
    private bool _cullingLogged;

    /// <summary>One-shot per-capture summary of the Phase 1 counters: draws and culls
    /// per pass family, plus the CPU frame time. Lets a capture file show the draw-call
    /// collapse without a live debugger.</summary>
    private void EmitCullingDiagnostic()
    {
        var sink = DiagnosticLog;
        if (sink == null || _cullingLogged) return;
        _cullingLogged = true;
        sink(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"[GlRenderer] culling: main draws {DrawCallsMain} (culled {CulledMain}), " +
            $"sun shadow draws {DrawCallsShadowSun}, point shadow draws {DrawCallsShadowPoint} " +
            $"(culled {CulledShadow}), depth prepass draws {DrawCallsDepthPrepass}, " +
            $"render CPU {LastRenderCpuMs:0.00} ms, meshes {_meshes.Count}"));
    }

    /// <summary>
    /// World-space squared distance from the camera eye to a mesh's model-local
    /// centroid (transformed by its placement and the shared u_model matrix). Used to sort the
    /// alpha-blend pass back-to-front. Squared distance is enough for ordering.
    /// </summary>
    private static float CameraDistanceSq(GlMesh mesh, Matrix4 model, Vector3 camPos)
    {
        var lc = mesh.LocalCenter; // System.Numerics.Vector3 (model-local)
        var effective = mesh.ModelTransform is { } placement ? placement * model : model;
        var world = Vector3.TransformPosition(new Vector3(lc.X, lc.Y, lc.Z), effective);
        return (world - camPos).LengthSquared;
    }

    /// <summary>
    /// Maps a Bethesda NiAlphaProperty blend-factor enum index (as stored in
    /// flags bits 1-4 / 5-8) to the corresponding OpenTK BlendingFactor.
    /// The Bethesda enum order matches the GL convention 1-to-1 except that
    /// Bethesda reuses an integer-indexed enum (0=ONE, 1=ZERO, ...) instead
    /// of the GL constants directly.
    /// </summary>
    private static BlendingFactor MapBethesdaBlendFactor(int idx) => idx switch
    {
        0 => BlendingFactor.One,
        1 => BlendingFactor.Zero,
        2 => BlendingFactor.SrcColor,
        3 => BlendingFactor.OneMinusSrcColor,
        4 => BlendingFactor.DstColor,
        5 => BlendingFactor.OneMinusDstColor,
        6 => BlendingFactor.SrcAlpha,
        7 => BlendingFactor.OneMinusSrcAlpha,
        8 => BlendingFactor.DstAlpha,
        9 => BlendingFactor.OneMinusDstAlpha,
        10 => BlendingFactor.SrcAlphaSaturate,
        // Indices 11-15 are reserved by the Bethesda enum and shouldn't appear
        // on actor meshes. Conservative fallback: standard "over" blending.
        _ => idx == 0xF ? BlendingFactor.One : BlendingFactor.SrcAlpha,
    };

    private void DrawMesh(GlMesh mesh)
    {
        if (_shader == null) return;
        ApplyMeshMaterial(_shader, mesh);

        // Draw
        ApplyMeshModel(_shader!, mesh, _frameModel);
        SetLodCutUniforms(_shader!, mesh);
        BindMeshVao(mesh);
        // SLSF1_ZBuffer_Test clear (effect shapes only): no depth comparison for this draw.
        bool noDepthTest = mesh.IsEffectShader && !mesh.EffectDepthTest;
        if (mesh.IsGrass && mesh.InstanceVbo != 0)
        {
            if (mesh.InstanceCount > 0)
            {
                GL.DrawElementsInstanced(PrimitiveType.Triangles, mesh.IndexCount,
                    DrawElementsType.UnsignedInt, IndexPointer(mesh), mesh.InstanceCount);
                DrawCallsMain++;
            }
        }
        else
        {
            GL.DrawElements(PrimitiveType.Triangles, mesh.IndexCount,
                DrawElementsType.UnsignedInt, IndexPointer(mesh));
            DrawCallsMain++;
        }
        // No per-draw VAO unbind: the next mesh reuses the bound VAO (one bind per
        // pass for pooled meshes), and Render() unbinds once at the end.

        // Restore culling default
        if (mesh.IsDoubleSided)
            GL.Enable(EnableCap.CullFace);
        if (noDepthTest) GL.Enable(EnableCap.DepthTest);
    }

    /// <summary>Pushes every per-draw material state DrawMesh would push: the texture
    /// binds, material flags and parameters, the effect-shader block and the GL state
    /// toggles (cull face, depth test). Shared by the per-mesh draw path and the MDI
    /// batch path, which pushes it once per batch from the batch's representative mesh
    /// (two meshes can share a batch exactly when this would push the same state for
    /// both - the identity GlDrawBatching.WriteMaterialKey serializes).</summary>
    private void ApplyMeshMaterial(GlShaderProgram shader, GlMesh mesh)
    {
        // Bind textures (through the per-unit cache: a mesh whose textures are
        // already bound - common after the texture sort - costs no GL calls here).
        BindTexture2D(0, mesh.DiffuseTexture);
        BindTexture2D(1, mesh.NormalTexture);
        BindTexture2D(2, mesh.SkinTexture);
        BindTexture2D(3, mesh.SpecularTexture);
        BindTexture2D(4, mesh.FaceTintTexture);
        BindTexture2D(5, mesh.DetailTexture);
        // Envmap dual binding: unit 6 is samplerCube, unit 10 is sampler2D.
        // Whichever path the mesh isn't using gets a neutral binding (default
        // black cubemap or texture 0) so both sampler uniforms stay valid.
        BindTexture(6, TextureTarget.TextureCubeMap,
            mesh.HasEnvironmentMap && !mesh.IsEnvMap2D && mesh.EnvMapTexture != 0
                ? mesh.EnvMapTexture : _defaultBlackCubemap);
        BindTexture2D(7, mesh.EnvMaskTexture);
        BindTexture2D(10,
            mesh.HasEnvironmentMap && mesh.IsEnvMap2D && mesh.EnvMapTexture != 0
                ? mesh.EnvMapTexture : 0);
        // Unit 12 is the glow map, or an effect shape's greyscale palette (never both).
        BindTexture2D(12, mesh.IsEffectShader ? mesh.EffectGreyscaleTexture
                              : mesh.HasGlowMap ? mesh.GlowTexture : 0);
        BindTexture2D(13, 0);

        // Terrain: bind the layer diffuses over the units the terrain draw doesn't otherwise read.
        shader.SetBool("u_isTerrain", mesh.IsTerrain);
        int layerCount = mesh.IsTerrain ? Math.Min(mesh.TerrainLayerCount, TerrainLayerUnits.Length) : 0;
        shader.SetInt("u_terrainLayerCount", layerCount);
        shader.SetInt("u_terrainBlendMode", mesh.IsTerrain ? (int)mesh.TerrainBlend : 0);
        shader.SetBool("u_terrainBaseNormal", mesh.IsTerrain && mesh.TerrainHasBaseNormal);
        int normalMask = 0;
        for (int i = 0; i < Math.Min(layerCount, _terrainLayerNormalSlots); i++)
        {
            int h = mesh.TerrainLayerNormalTextures[i];
            if (h == 0) continue;
            normalMask |= 1 << i;
            BindTexture2D(TerrainLayerNormalFirstUnit + i, h);
        }
        shader.SetInt("u_terrainLayerNormalMask", normalMask);
        for (int i = 0; i < layerCount; i++)
        {
            BindTexture2D(TerrainLayerUnits[i], mesh.TerrainLayerTextures[i]);
        }

        // Water: the per-vertex sky reflection (basic.vert).
        shader.SetBool("u_isWater", mesh.IsWater);
        if (mesh.IsWater)
        {
            var sky = SkyColor ?? ClearColor;
            var refl = mesh.WaterReflectionColor * mesh.WaterReflectivity;
            if (mesh.WaterReflectsSky) shader.SetVector3("u_waterReflected", sky.X, sky.Y, sky.Z);
            else shader.SetVector3("u_waterReflected", refl.X, refl.Y, refl.Z);
            // The sky gradient (GlRenderer.SkyGradient): per pixel in basic.frag, for water that
            // reflects the sky. Keys are (colour, elevation in degrees); u_skyUpView (world up in view
            // space) is set once per frame with the view matrix.
            var grad = mesh.WaterReflectsSky ? SkyGradient : null;
            var keys = grad?.ShaderKeys;
            int keyCount = keys?.Count ?? 0;
            shader.SetInt("u_skyKeyCount", keyCount);
            if (keyCount > 0)
            {
                for (int i = 0; i < keyCount; i++)
                {
                    var kc = keys![i].Color;
                    shader.SetVector4($"u_skyKeys[{i}]", kc.X, kc.Y, kc.Z, keys[i].ElevationDegrees);
                }
            }
            shader.SetFloat("u_waterFresnel", mesh.WaterFresnel);
            shader.SetFloat("u_waterReflectivity", mesh.WaterReflectivity);
            shader.SetFloat("u_waterNoiseFalloff", mesh.WaterNoiseFalloff);
            // The water type's wave normal model (Water.hlsl): per-layer amplitudes, the
            // reflection normal damping and the depth-normals fade.
            shader.SetFloat("u_waterNoiseAmp1", mesh.WaterNoiseAmplitude1);
            shader.SetFloat("u_waterNoiseAmp2", mesh.WaterNoiseAmplitude2);
            shader.SetFloat("u_waterNoiseAmp3", mesh.WaterNoiseAmplitude3);
            shader.SetFloat("u_waterReflectionMagnitude", mesh.WaterReflectionMagnitude);
            shader.SetFloat("u_waterDepthNormals", mesh.WaterDepthNormals);
            // Water flow: the flowmap rides the first terrain layer-normal unit and the water
            // type's second/third noise layers the next two (no water mesh is terrain,
            // projected or LOD-noise, so nothing else samples them on this draw). The shader
            // blends the three wave normals and scrolls them along the flow over time.
            bool flow = mesh.WaterFlowTexture != 0 && _terrainLayerNormalSlots >= 1;
            shader.SetBool("u_waterHasFlow", flow);
            if (flow)
            {
                BindTexture2D(TerrainLayerNormalFirstUnit, mesh.WaterFlowTexture);
                shader.SetFloat("u_time", TimeSeconds);
                shader.SetFloat("u_waterNoiseUvScale", MathF.Max(mesh.WaterNoiseUvScale, 1e-3f));
                bool noise2 = mesh.WaterNoiseTexture2 != 0 && _terrainLayerNormalSlots >= 2;
                bool noise3 = mesh.WaterNoiseTexture3 != 0 && _terrainLayerNormalSlots >= 3;
                shader.SetBool("u_waterHasNoise2", noise2);
                shader.SetBool("u_waterHasNoise3", noise3);
                if (noise2)
                {
                    BindTexture2D(TerrainLayerNormalFirstUnit + 1, mesh.WaterNoiseTexture2);
                    shader.SetFloat("u_waterNoiseUvScale2", MathF.Max(mesh.WaterNoiseUvScale2, 1e-3f));
                }
                if (noise3)
                {
                    BindTexture2D(TerrainLayerNormalFirstUnit + 2, mesh.WaterNoiseTexture3);
                    shader.SetFloat("u_waterNoiseUvScale3", MathF.Max(mesh.WaterNoiseUvScale3, 1e-3f));
                }
            }
            bool sceneDepth = mesh.WaterSceneDepth && _waterDepthBound;
            shader.SetBool("u_waterSceneDepth", sceneDepth);
            if (sceneDepth)
            {
                shader.SetVector3("u_waterShallow", mesh.WaterShallowColor.X, mesh.WaterShallowColor.Y, mesh.WaterShallowColor.Z);
                shader.SetVector3("u_waterDeep", mesh.WaterDeepColor.X, mesh.WaterDeepColor.Y, mesh.WaterDeepColor.Z);
                shader.SetVector3("u_waterFog", mesh.WaterFogNear, mesh.WaterFogFar, mesh.WaterFogAmount);
                shader.SetVector3("u_waterSun", mesh.WaterSunSpecularPower, mesh.WaterSunSpecularMagnitude,
                    mesh.WaterDepthSpecularLighting);
            }
            else if (mesh.DistantLod == World.LodKind.Water)
            {
                // LOD water (GlWorldFactory.ApplyLodWaterMaterial): the body colour's two ends and the
                // sun specular, for the LOD technique's per-pixel terms in basic.frag (u_lodKind 4).
                shader.SetVector3("u_waterShallow", mesh.WaterShallowColor.X, mesh.WaterShallowColor.Y, mesh.WaterShallowColor.Z);
                shader.SetVector3("u_waterDeep", mesh.WaterDeepColor.X, mesh.WaterDeepColor.Y, mesh.WaterDeepColor.Z);
                shader.SetVector3("u_waterSun", mesh.WaterSunSpecularPower, mesh.WaterSunSpecularMagnitude, 0f);
            }
        }
        else shader.SetBool("u_waterSceneDepth", false);

        // Projected material (snow/ash/moss from a host's material object). Its two textures ride
        // the first two terrain layer-normal units, which no non-terrain draw samples, so the
        // shader's sampler count does not grow. Needs those units to exist on this context.
        bool projected = mesh.HasProjectedMaterial && !mesh.IsTerrain && mesh.ProjectedNoiseTexture != 0
                         && _terrainLayerNormalSlots >= 2;
        shader.SetBool("u_hasProjected", projected);
        // Distant LOD: 0 none, 1 terrain, 2 objects, 3 trees, 4 water. Terrain LOD's noise texture rides the
        // projected-noise unit (no LOD mesh is projected or terrain).
        int lodKind = mesh.DistantLod is { } lk ? (int)lk + 1 : 0;
        shader.SetInt("u_lodKind", lodKind);
        // Near-field grass (GlMesh.IsGrass): instanced, with the engine's grass shading and distance fade.
        bool grass = mesh.IsGrass && mesh.InstanceVbo != 0;
        shader.SetBool("u_grass", grass);
        if (grass)
        {
            shader.SetBool("u_grassVertexLit", mesh.GrassVertexLit);
            shader.SetVector2("u_grassFade", mesh.GrassFadeStart, Math.Max(mesh.GrassFadeRange, 1e-3f));
        }
        bool lodNoise = lodKind == 1 && !projected && !mesh.IsTerrain && mesh.LodNoiseTexture != 0 && _terrainLayerNormalSlots >= 1;
        shader.SetBool("u_lodHasNoise", lodNoise);
        if (lodNoise)
        {
            BindTexture2D(TerrainLayerNormalFirstUnit, mesh.LodNoiseTexture);
        }
        if (projected)
        {
            BindTexture2D(TerrainLayerNormalFirstUnit, mesh.ProjectedNoiseTexture);
            BindTexture2D(TerrainLayerNormalFirstUnit + 1, mesh.ProjectedDiffuseTexture);
            var pd = mesh.ProjectedDirection;
            shader.SetVector3("u_projectedDir", pd.X, pd.Y, pd.Z);
            var pp = mesh.ProjectedParams;
            shader.SetVector4("u_projectedParams", pp.X, pp.Y, pp.Z, pp.W);
            var pc = mesh.ProjectedColor;
            shader.SetVector3("u_projectedColor", pc.X, pc.Y, pc.Z);
            shader.SetFloat("u_projectedDiffuseTiling", mesh.ProjectedDiffuseTiling);
            shader.SetBool("u_projectedHasDiffuse", mesh.ProjectedDiffuseTexture != 0);
        }
        GL.ActiveTexture(TextureUnit.Texture0);

        // Set material flags
        shader.SetBool("has_normal_map", mesh.HasNormalMap);
        shader.SetBool("has_skin_map", mesh.HasSkinMap);
        shader.SetBool("has_specular", mesh.HasSpecular);
        shader.SetBool("has_specular_map", mesh.HasSpecularMap);
        shader.SetBool("has_face_tint_map", mesh.HasFaceTintMap);
        shader.SetBool("has_greyscale_to_palette", mesh.HasGreyscaleToPalette);
        shader.SetBool("has_tint_color", mesh.HasTintColor);
        shader.SetBool("has_emissive", mesh.HasEmissive);
        shader.SetBool("has_glow_map", mesh.HasGlowMap);
        shader.SetBool("is_model_space", mesh.IsModelSpace);
        shader.SetBool("has_hair_soft_lighting", mesh.HasHairSoftLighting);
        shader.SetBool("has_soft_lighting", mesh.HasSoftLighting);
        shader.SetBool("has_rim_lighting", mesh.HasRimLighting);
        shader.SetBool("has_vertex_colors", mesh.HasVertexColors);
        shader.SetBool("vertex_alpha_is_wind", mesh.VertexAlphaIsWindWeight);
        shader.SetBool("has_environment_map", mesh.HasEnvironmentMap);
        shader.SetBool("has_env_mask", mesh.HasEnvMask);
        shader.SetBool("is_env_map_2d", mesh.IsEnvMap2D);
        shader.SetBool("has_detail_map", mesh.HasDetailMap);
        shader.SetBool("is_eye", mesh.IsEye);
        shader.SetBool("use_alpha_test", mesh.UseAlphaTest);
        shader.SetBool("is_face_shape", mesh.IsFaceShape);
        shader.SetBool("is_skin", mesh.IsSkinShape);
        shader.SetFloat("skin_tint_alpha", mesh.SkinTintAlpha);
        shader.SetBool("is_face_empty_detail", mesh.IsFaceWithEmptyDetailSlot);
        shader.SetBool("is_hair_tint", mesh.IsHairTintShader);

        // Per-shape texture visibility toggles
        shader.SetBool("u_enableDiffuse", mesh.DiffuseEnabled);
        shader.SetBool("u_enableNormal", mesh.NormalEnabled);
        shader.SetBool("u_enableSkin", mesh.SkinEnabled);
        shader.SetBool("u_enableSpecular", mesh.SpecularEnabled);
        shader.SetBool("u_enableFaceTint", mesh.FaceTintEnabled);
        shader.SetBool("u_enableDetail", mesh.DetailEnabled);
        shader.SetBool("u_enableEnvMap", mesh.EnvMapEnabled);
        shader.SetBool("u_enableEmissive", mesh.EmissiveEnabled);
        shader.SetBool("u_enableTintColor", mesh.TintColorEnabled);

        // Set material properties
        shader.SetFloat("alpha_threshold", mesh.AlphaThreshold);
        shader.SetFloat("material_alpha", mesh.MaterialAlpha);
        shader.SetFloat("u_depthBias", mesh.DepthBias);
        shader.SetFloat("greyscaleToPaletteScale", mesh.GreyscaleToPaletteScale);
        shader.SetVector3("tint_color", mesh.TintColor.X, mesh.TintColor.Y, mesh.TintColor.Z);
        shader.SetFloat("hair_authored_tint_min", mesh.HairAuthoredTintMin);
        shader.SetFloat("materialGlossiness", mesh.MaterialGlossiness);
        shader.SetFloat("materialSpecularStrength", mesh.MaterialSpecularStrength);
        shader.SetVector3("specularColor", mesh.SpecularColor.X, mesh.SpecularColor.Y, mesh.SpecularColor.Z);
        shader.SetFloat("rimlightPower", mesh.RimlightPower);
        shader.SetFloat("subsurfaceRolloff", mesh.SubsurfaceRolloff);
        shader.SetVector3("emissiveColor", mesh.EmissiveColor.X, mesh.EmissiveColor.Y, mesh.EmissiveColor.Z);
        shader.SetFloat("emissiveMultiple", mesh.EmissiveMultiple);
        // Effective cubemap scale, selected host-side by SHADER TYPE (only
        // BSLSP_EYE uses eyeCubemapScale in-engine). Not keyed on is_eye:
        // ENVMAP-typed eyeballs classified IsEye for AO/catchlight purposes
        // still take their authored envMapScale, matching the engine.
        shader.SetFloat("envMapScale",
            mesh.UseEyeCubemapScale ? mesh.EyeCubemapScale : mesh.EnvMapScale);
        shader.SetVector2("u_uvScale", mesh.UvScale.X, mesh.UvScale.Y);
        shader.SetVector2("u_uvOffset", mesh.UvOffset.X, mesh.UvOffset.Y);

        // Effect shader (BSEffectShaderProperty). Pushed for every mesh so the flag never leaks
        // from a previous draw; the rest only for effect shapes.
        shader.SetBool("u_isEffect", mesh.IsEffectShader);
        if (mesh.IsEffectShader)
        {
            var ebc = mesh.EffectBaseColor;
            shader.SetVector4("u_effectBaseColor", ebc.X, ebc.Y, ebc.Z, ebc.W);
            shader.SetFloat("u_effectBaseColorScale", mesh.EffectBaseColorScale);
            shader.SetFloat("u_effectLightingInfluence", mesh.EffectLightingInfluence);
            shader.SetBool("u_effectLit", mesh.EffectLit);
            shader.SetBool("u_effectHasTexture", mesh.EffectHasSourceTexture);
            bool palette = mesh.EffectGreyscaleTexture != 0;
            shader.SetBool("u_effectGreyscaleColor", palette && mesh.EffectGreyscaleToColor);
            shader.SetBool("u_effectGreyscaleAlpha", palette && mesh.EffectGreyscaleToAlpha);
            shader.SetBool("u_effectFalloff", mesh.EffectUseFalloff);
            var efd = mesh.EffectFalloff;
            shader.SetVector4("u_effectFalloffData", efd.X, efd.Y, efd.Z, efd.W);
            shader.SetFloat("u_effectSoftDepth", mesh.EffectSoftFalloffDepth);
            shader.SetBool("u_effectClampS", mesh.EffectClampS);
            shader.SetBool("u_effectClampT", mesh.EffectClampT);
            // A shape really turned toward the camera evaluates its falloff on its own normal.
            shader.SetInt("u_effectBillboard", IsBillboarded(mesh) ? 0 : mesh.EffectBillboard);
        }
        // SLSF1_ZBuffer_Test clear (effect shapes only): no depth comparison for this draw.
        bool noDepthTest = mesh.IsEffectShader && !mesh.EffectDepthTest;
        if (noDepthTest) GL.Disable(EnableCap.DepthTest);

        // Double-sided meshes (brow, eyelash, hair) need face culling disabled, and so does a
        // billboard left in its authored pose (its frame known but Billboards off).
        if (mesh.IsDoubleSided || (mesh.EffectBillboard != 0 && !IsBillboarded(mesh)))
            GL.Disable(EnableCap.CullFace);
        else
            GL.Enable(EnableCap.CullFace);

    }

    // ---- MDI batching (opaque + alpha-test passes; GL 4.3+ only) ----

    /// <summary>Routes a pooled mesh into its material batch. The material key is
    /// computed once per mesh and interned, so the per-frame cost is an int compare
    /// plus a list append.</summary>
    private void AddToMdiBatch(GlMesh mesh)
    {
        if (mesh.MaterialBatchId < 0)
        {
            var bytes = new byte[GlDrawBatching.MaxKeyBytes];
            int len = GlDrawBatching.WriteMaterialKey(mesh, bytes);
            Array.Resize(ref bytes, len);
            ulong hash = GlDrawBatching.Hash(bytes);
            var entry = new GlDrawBatching.KeyEntry(hash, bytes);
            if (!_materialKeys.TryGetValue(entry, out int id))
            {
                id = _materialKeys.Count;
                _materialKeys[entry] = id;
            }
            mesh.MaterialKeyBytes = bytes;
            mesh.MaterialKeyHash = hash;
            mesh.MaterialBatchId = id;
        }
        if (!_mdiBatches.TryGetValue(mesh.MaterialBatchId, out var list))
        {
            list = new List<GlMesh>();
            _mdiBatches[mesh.MaterialBatchId] = list;
        }
        if (list.Count == 0) _mdiUsedBatches.Add(mesh.MaterialBatchId);
        list.Add(mesh);
    }

    /// <summary>Draws the batches accumulated by <see cref="AddToMdiBatch"/>: one
    /// material-state push per batch (from its representative mesh), one upload of the
    /// per-draw model matrices and indirect commands, then one
    /// glMultiDrawElementsIndirect per batch through the pool's VAO. All batched meshes
    /// are pooled, so the whole flush binds one VAO.</summary>
    private void FlushMdiBatches()
    {
        MdiBatchesLastFrame += _mdiUsedBatches.Count;
        if (_mdiUsedBatches.Count == 0) return;
        int draws = 0;
        foreach (var id in _mdiUsedBatches) draws += _mdiBatches[id].Count;
        EnsureMdiCapacity(draws);

        // Per-draw data: the model matrix (ModelTransform composed with the pass's
        // shared model) and the DrawElementsIndirectCommand. baseInstance indexes the
        // matrix slot; the shader reads u_drawModels[gl_BaseInstance + gl_DrawID].
        int drawIndex = 0;
        foreach (var id in _mdiUsedBatches)
        {
            foreach (var mesh in _mdiBatches[id])
            {
                var m = mesh.ModelTransform is { } bp ? bp * _frameModel : _frameModel;
                var dst = _mdiMatrices.AsSpan(drawIndex * 16, 16);
                dst[0] = m.Row0.X; dst[1] = m.Row0.Y; dst[2] = m.Row0.Z; dst[3] = m.Row0.W;
                dst[4] = m.Row1.X; dst[5] = m.Row1.Y; dst[6] = m.Row1.Z; dst[7] = m.Row1.W;
                dst[8] = m.Row2.X; dst[9] = m.Row2.Y; dst[10] = m.Row2.Z; dst[11] = m.Row2.W;
                dst[12] = m.Row3.X; dst[13] = m.Row3.Y; dst[14] = m.Row3.Z; dst[15] = m.Row3.W;
                int c = drawIndex * 5;
                _mdiCommands[c + 0] = (uint)mesh.IndexCount;
                _mdiCommands[c + 1] = 1;                    // instanceCount
                _mdiCommands[c + 2] = (uint)mesh.IndexOffset;
                _mdiCommands[c + 3] = 0;                    // baseVertex (indices are rebased)
                _mdiCommands[c + 4] = 0;                    // baseInstance unused (NVIDIA: not per-command in MDI)
                drawIndex++;
            }
        }
        // Orphan both buffers before the upload: the previous frame's (or this frame's
        // earlier pass's) MultiDrawElementsIndirect may still be in flight reading them,
        // and unlike a WPF host there is no SwapBuffers sync between frames - the next
        // frame's uploads would otherwise clobber data the GPU is still reading, which
        // shows up as random meshes vanishing (their model matrices replaced mid-draw).
        // Orphaning hands the old allocation to the in-flight draw and returns fresh
        // storage for this upload.
        GL.BindBuffer(BufferTarget.ShaderStorageBuffer, _mdiMatrixBuffer);
        GL.BufferData(BufferTarget.ShaderStorageBuffer, new IntPtr(_mdiCapacity * 16 * sizeof(float)),
            IntPtr.Zero, BufferUsageHint.DynamicDraw);
        GL.BufferSubData(BufferTarget.ShaderStorageBuffer, IntPtr.Zero,
            drawIndex * 16 * sizeof(float), _mdiMatrices);
        GL.BindBuffer(BufferTarget.DrawIndirectBuffer, _mdiCommandBuffer);
        GL.BufferData(BufferTarget.DrawIndirectBuffer, new IntPtr(_mdiCapacity * 5 * sizeof(uint)),
            IntPtr.Zero, BufferUsageHint.DynamicDraw);
        GL.BufferSubData(BufferTarget.DrawIndirectBuffer, IntPtr.Zero,
            drawIndex * 5 * sizeof(uint), _mdiCommands);
        GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer, 0, _mdiMatrixBuffer);

        BindVao(_geometryPool!.Vao);
        _shaderMdi!.Use();
        int cmdStart = 0;
        foreach (var id in _mdiUsedBatches)
        {
            var list = _mdiBatches[id];
            ApplyMeshMaterial(_shaderMdi, list[0]);
            _shaderMdi.SetInt("u_batchFirst", cmdStart);
            GL.MultiDrawElementsIndirect(PrimitiveType.Triangles, DrawElementsType.UnsignedInt,
                (IntPtr)(cmdStart * 5 * sizeof(uint)), list.Count, 0);
            DrawCallsMain += list.Count;
            cmdStart += list.Count;
            // Restore the GL state the representative's material push may have cleared,
            // exactly as DrawMesh does after its draw - otherwise a double-sided or
            // no-depth-test batch leaks its state into every later draw.
            var rep = list[0];
            if (rep.IsDoubleSided) GL.Enable(EnableCap.CullFace);
            if (rep.IsEffectShader && !rep.EffectDepthTest) GL.Enable(EnableCap.DepthTest);
            list.Clear();
        }
        _mdiUsedBatches.Clear();
    }

    /// <summary>(Re)allocates the MDI per-draw buffers for <paramref name="draws"/>
    /// slots, doubling past the need.</summary>
    private void EnsureMdiCapacity(int draws)
    {
        if (draws <= _mdiCapacity) return;
        int cap = Math.Max(draws, Math.Max(1024, _mdiCapacity * 2));
        if (_mdiMatrixBuffer != -1) GL.DeleteBuffer(_mdiMatrixBuffer);
        if (_mdiCommandBuffer != -1) GL.DeleteBuffer(_mdiCommandBuffer);
        _mdiMatrixBuffer = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.ShaderStorageBuffer, _mdiMatrixBuffer);
        GL.BufferData(BufferTarget.ShaderStorageBuffer, new IntPtr(cap * 16 * sizeof(float)),
            IntPtr.Zero, BufferUsageHint.DynamicDraw);
        _mdiCommandBuffer = GL.GenBuffer();
        GL.BindBuffer(BufferTarget.DrawIndirectBuffer, _mdiCommandBuffer);
        GL.BufferData(BufferTarget.DrawIndirectBuffer, new IntPtr(cap * 5 * sizeof(uint)),
            IntPtr.Zero, BufferUsageHint.DynamicDraw);
        _mdiCapacity = cap;
        _mdiMatrices = new float[cap * 16];
        _mdiCommands = new uint[cap * 5];
    }

    // Once-per-render-lifetime guard so the diagnostic dump doesn't spam every
    // frame of the live preview's continuous render loop. Reset to false when
    // the host re-binds <see cref="DiagnosticLog"/> (typically per capture session).
    private bool _glStateLogged;
    private bool _drawListLogged;

    /// <summary>One-shot per-capture dump of the actual draw list: for every
    /// mesh, which of the three solid passes it lands in (or whether it's
    /// skipped/hidden or downgraded to wireframe for a missing diffuse), plus
    /// the alpha-mode flags that decide coverage. Lets us see, from the capture
    /// file alone, whether a translucent-looking shape is genuinely going to the
    /// blend pass, whether an expected opaque layer is silently absent, and what
    /// per-shape depth-write the blend pass resolves. Gated like
    /// <see cref="EmitGlStateDiagnostic"/> so the live preview's continuous loop
    /// doesn't spam it.</summary>
    private void EmitDrawListDiagnostic()
    {
        var sink = DiagnosticLog;
        if (sink == null || _drawListLogged) return;
        // The renderer's mesh list is populated later than the first render
        // ticks (the scene-install queue drains in ProcessPendingScene), so on
        // early frames _meshes is still empty. Don't consume the one-shot guard
        // until there's actually a scene to describe, or we'd log nothing.
        if (_meshes.Count == 0) return;
        _drawListLogged = true;
        try
        {
            foreach (var m in _meshes)
            {
                string pass;
                if (!m.ShouldRender) pass = "SKIP(hidden)";
                else if (m.RenderAsWireframeFallback) pass = "WIREFRAME(no-diffuse)";
                else if (!m.UseAlphaTest && !m.HasAlphaBlend) pass = "0-opaque";
                else if (m.UseAlphaTest && !m.HasAlphaBlend) pass = "1-alphaTest";
                else pass = "2-alphaBlend";
                bool effDepthWrite = m.HasAlphaBlend ? (m.DepthWrite && m.MaterialAlpha >= 1f && !m.IsDecal) : true;
                sink($"SkyRender: DRAWLIST '{m.ShapeName}' pass={pass} " +
                    $"aTest={m.UseAlphaTest} thr={m.AlphaThreshold:F2} aBlend={m.HasAlphaBlend} " +
                    $"zWrite={m.DepthWrite} decal={m.IsDecal} matA={m.MaterialAlpha:F2} effDepthWrite={effDepthWrite} " +
                    $"hairTint={m.IsHairTintShader} doubleSided={m.IsDoubleSided}");
            }
        }
        catch { /* swallow; diagnostic is best-effort */ }
    }

    /// <summary>Queries and emits the renderer's current GL state to
    /// <see cref="DiagnosticLog"/> once per assignment of that delegate. The
    /// state captured — GL_FRAMEBUFFER_SRGB, viewport, bound draw-FBO, and
    /// the FBO's color-attachment color-encoding + component-type — surfaces
    /// driver / framebuffer-level info that CPU-side property dumps don't see.
    /// Intended as a general diagnostic for rendering differences
    /// between the offscreen pathway (private Rgba8 resolve FBO +
    /// ReadPixels) and the live-preview pathway (blits to GLWpfControl's
    /// WPF-managed backbuffer, whose format is opaque from this side).
    /// Whether any specific bug is explained by this state depends on the
    /// bug; for the Khajiit-face transparency issue in offscreen renders, traced in late 2026
    /// this query confirmed both pathways had matching MSAA Rgba8 FBOs and
    /// the actual cause was downstream (PNG alpha-channel write-through),
    /// not GL state.</summary>
    private void EmitGlStateDiagnostic(int viewportWidth, int viewportHeight)
    {
        var sink = DiagnosticLog;
        if (sink == null) return;
        if (_glStateLogged) return;
        _glStateLogged = true;
        try
        {
            bool framebufferSrgb = GL.IsEnabled(EnableCap.FramebufferSrgb);
            int[] vp = new int[4];
            GL.GetInteger(GetPName.Viewport, vp);
            GL.GetInteger(GetPName.DrawFramebufferBinding, out int drawFbo);
            int colorEncoding = 0;
            int componentType = 0;
            int redSize = 0;
            int alphaSize = 0;
            try
            {
                GL.GetFramebufferAttachmentParameter(
                    FramebufferTarget.DrawFramebuffer,
                    FramebufferAttachment.ColorAttachment0,
                    FramebufferParameterName.FramebufferAttachmentColorEncoding,
                    out colorEncoding);
                GL.GetFramebufferAttachmentParameter(
                    FramebufferTarget.DrawFramebuffer,
                    FramebufferAttachment.ColorAttachment0,
                    FramebufferParameterName.FramebufferAttachmentComponentType,
                    out componentType);
                GL.GetFramebufferAttachmentParameter(
                    FramebufferTarget.DrawFramebuffer,
                    FramebufferAttachment.ColorAttachment0,
                    FramebufferParameterName.FramebufferAttachmentRedSize,
                    out redSize);
                GL.GetFramebufferAttachmentParameter(
                    FramebufferTarget.DrawFramebuffer,
                    FramebufferAttachment.ColorAttachment0,
                    FramebufferParameterName.FramebufferAttachmentAlphaSize,
                    out alphaSize);
            }
            catch { /* default framebuffer attachment may not support all queries */ }

            // Color-encoding constants: 0x8C40 = GL_SRGB, 0x8DA8 = GL_LINEAR
            // (the GL_FRAMEBUFFER_ATTACHMENT_COLOR_ENCODING enum reuses
            // values from the broader GL constants list). Component-type
            // constants below are the standard GL_BYTE / GL_UNSIGNED_BYTE
            // / etc. enum range starting at 0x1400.
            string encName = colorEncoding switch
            {
                0x8C40 => "SRGB",
                0x8DA8 => "LINEAR",
                _ => "0x" + colorEncoding.ToString("X")
            };
            string typeName = componentType switch
            {
                0x1400 => "BYTE",
                0x1401 => "UNSIGNED_BYTE",
                0x1402 => "SHORT",
                0x1403 => "UNSIGNED_SHORT",
                0x1404 => "INT",
                0x1405 => "UNSIGNED_INT",
                0x1406 => "FLOAT",
                0x8DF4 => "FLOAT_VEC4",
                0x140B => "HALF_FLOAT",
                0x8C17 => "UNSIGNED_NORMALIZED",
                0x8F9C => "SIGNED_NORMALIZED",
                _ => "0x" + componentType.ToString("X")
            };
            sink($"SkyRender: GL-STATE — FramebufferSRGB={framebufferSrgb}, " +
                $"viewport=({vp[0]},{vp[1]},{vp[2]}x{vp[3]}), passedW={viewportWidth}, passedH={viewportHeight}, " +
                $"drawFBO={drawFbo}, color0(encoding={encName}, componentType={typeName}, redBits={redSize}, alphaBits={alphaSize})");
        }
        catch { /* swallow; diagnostic is best-effort */ }
    }

    /// <summary>
    /// Sets the ambient light intensity.
    /// </summary>
    public void SetAmbientIntensity(float intensity01)
    {
        Lights[0].Intensity = intensity01;
    }

    public void SetKeyLightIntensity(float intensity01)
    {
        Lights[1].Intensity = intensity01;
    }

    public void SetKeyLightDirection(float azimuthDeg, float elevationDeg)
    {
        Lights[1].Direction = DirectionFromAzEl(azimuthDeg, elevationDeg);
    }

    /// <summary>Configures the key light (slot 1) in one call.</summary>
    public void SetKeyLight(float azimuthDeg, float elevationDeg, float intensity01, Vector3 color)
    {
        Lights[1].Type = 2;
        Lights[1].Direction = DirectionFromAzEl(azimuthDeg, elevationDeg);
        Lights[1].Intensity = intensity01;
        Lights[1].Color = color;
    }

    /// <summary>Configures the fill light (slot 2) in one call.</summary>
    public void SetFillLight(float azimuthDeg, float elevationDeg, float intensity01, Vector3 color)
    {
        Lights[2].Type = 2;
        Lights[2].Direction = DirectionFromAzEl(azimuthDeg, elevationDeg);
        Lights[2].Intensity = intensity01;
        Lights[2].Color = color;
    }

    /// <summary>Configures the rim light (slot 3) in one call.</summary>
    public void SetRimLight(float azimuthDeg, float elevationDeg, float intensity01, Vector3 color)
    {
        Lights[3].Type = 2;
        Lights[3].Direction = DirectionFromAzEl(azimuthDeg, elevationDeg);
        Lights[3].Intensity = intensity01;
        Lights[3].Color = color;
    }

    /// <summary>Converts azimuth/elevation (degrees) to the surface-to-light vector
    /// convention used by the shader (NdotL = dot(normal, direction)). Models
    /// face world -Z (NIF +Y_nif mapped through R_X(-90) to -Z_yup), and the orbit
    /// camera at az=180 places the eye at -Z (in front of the model). For the light
    /// to share this convention - az=180 puts the light on the camera side (front)
    /// - this formula must match OrbitCamera.GetViewMatrix's offset formula exactly
    /// (no negated Z). A prior version negated the Z term on the mistaken assumption
    /// that models faced +Z, which put all az=180 lights behind the model.</summary>
    private static Vector3 DirectionFromAzEl(float azimuthDeg, float elevationDeg)
    {
        float az = MathHelper.DegreesToRadians(azimuthDeg);
        float el = MathHelper.DegreesToRadians(elevationDeg);
        return new Vector3(
            MathF.Cos(el) * MathF.Sin(az),
            MathF.Sin(el),
            MathF.Cos(el) * MathF.Cos(az));
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            ClearMeshes();
            // The mesh list is gone; reset the shadow dirty tracker with it (the
            // disposal symmetry test requires every _-prefixed int field named here).
            _meshListVersion = 0;
            _geometryPool?.Dispose();
            _geometryPool = null;
            if (_mdiMatrixBuffer != -1) { GL.DeleteBuffer(_mdiMatrixBuffer); _mdiMatrixBuffer = -1; }
            if (_mdiCommandBuffer != -1) { GL.DeleteBuffer(_mdiCommandBuffer); _mdiCommandBuffer = -1; }
            _mdiCapacity = 0;
            _shaderMdi?.Dispose();
            _shaderMdi = null;
            _currentVao = -1;
            _shader?.Dispose();
            _debugShader?.Dispose();
            _vertexColorShader?.Dispose();
            _wireframeShader?.Dispose();
            _outlineShader?.Dispose();
            _cutoutTintShader?.Dispose();
            _skyShader?.Dispose();
            _skyCompositeShader?.Dispose();
            _skyCloudShader?.Dispose();

            // The shadow + SSAO shader programs, the default cubemap, the SSAO
            // fullscreen VAO, and the lazily-created shadow / SSAO FBOs were all
            // created in Initialize()/EnsureShadowFbo()/EnsureSsaoFbos() but were
            // previously NOT deleted here. A fresh GlRenderer is built and disposed
            // for every offscreen render, so each render leaked these GL objects.
            // Driver-side program/texture/FBO memory is unmanaged (invisible to the
            // GC), which is the source of the monotonic native memory climb during
            // batch offscreen rendering. Keep this symmetric with the resource set
            // enumerated in ForgetResourcesFromDeadContext().
            _shadowShader?.Dispose();
            _depthOnlyShader?.Dispose();
            _ssaoShader?.Dispose();
            _ssaoBlurShader?.Dispose();
            _bloomShader?.Dispose();

            if (_debugVbo != 0) GL.DeleteBuffer(_debugVbo);
            if (_debugVao != 0) GL.DeleteVertexArray(_debugVao);
            if (_vertexColorVbo != 0) GL.DeleteBuffer(_vertexColorVbo);
            if (_vertexColorVao != 0) GL.DeleteVertexArray(_vertexColorVao);
            if (_ssaoFullscreenVao != -1) GL.DeleteVertexArray(_ssaoFullscreenVao);
            if (_defaultBlackCubemap != -1) GL.DeleteTexture(_defaultBlackCubemap);

            // Shadow FBO + depth texture (created lazily by EnsureShadowFbo).
            if (_shadowDepthTex != -1) GL.DeleteTexture(_shadowDepthTex);
            if (_shadowFbo != -1) GL.DeleteFramebuffer(_shadowFbo);
            // Point-light shadow cube-map array + its FBO (EnsurePointShadowFbo).
            if (_pointShadowTex != -1) GL.DeleteTexture(_pointShadowTex);
            if (_pointShadowFbo != -1) GL.DeleteFramebuffer(_pointShadowFbo);

            // Viewport-sized SSAO / depth-prepass FBOs + the once-created noise tex.
            DestroySsaoFbos();
            if (_ssaoNoiseTex != -1) GL.DeleteTexture(_ssaoNoiseTex);
            if (_lodCellTex != -1) GL.DeleteTexture(_lodCellTex);

            // Viewport-sized bloom FBOs (created lazily by EnsureBloomFbos).
            DestroyBloomFbos();

            // Viewport-sized sky buffer (created lazily by EnsureSkyFbo).
            if (_skyTex != -1) GL.DeleteTexture(_skyTex);
            if (_skyFbo != -1) GL.DeleteFramebuffer(_skyFbo);

            // Viewport-sized outline target (created lazily by EnsureOutlineFbo).
            _outlineCompositeShader?.Dispose();
            if (_outlineColorTex != -1) GL.DeleteTexture(_outlineColorTex);
            if (_outlineDepthStencilRbo != -1) GL.DeleteRenderbuffer(_outlineDepthStencilRbo);
            if (_outlineFbo != -1) GL.DeleteFramebuffer(_outlineFbo);
            // Cloud card buffers (created lazily by EnsureSkyCards).
            _skyCardShader?.Dispose();
            if (_skyCardVao != -1) GL.DeleteVertexArray(_skyCardVao);
            if (_skyCardVbo != -1) GL.DeleteBuffer(_skyCardVbo);
            if (_skyCardEbo != -1) GL.DeleteBuffer(_skyCardEbo);

            _disposed = true;
        }
    }

    /// <summary>
    /// Drops all GL-resource references without issuing any GL calls. Used when the
    /// host's viewer control is unloaded/recreated: GLWpfControl 4.x creates a new
    /// GL context per control instance, so the shader-program ID, VAO, VBOs, and mesh
    /// buffers stored here belong to the old (now-destroyed) context. Calling
    /// <see cref="GL.DeleteBuffer(int)"/> etc. on those IDs in the new context either
    /// no-ops or emits GL_INVALID_OPERATION; the resources themselves die with their
    /// context. Next <see cref="Initialize"/> rebuilds everything on the fresh context.
    /// </summary>
    public void ForgetResourcesFromDeadContext()
    {
        _meshes.Clear();
        _shader = null;
        _debugShader = null;
        _vertexColorShader = null;
        _wireframeShader = null;
        _outlineShader = null;
        _outlineCompositeShader = null;
        _cutoutTintShader = null;
        _skyShader = null;
        _skyCompositeShader = null;
        _skyCloudShader = null;
        _skyCardShader = null;
        _skyFbo = -1;
        _skyTex = -1;
        _skyFboSize = (0, 0);
        _outlineFbo = -1;
        _outlineColorTex = -1;
        _outlineDepthStencilRbo = -1;
        _outlineFboSize = (0, 0);
        _skyTextures.Clear();
        _skyCardVao = -1;
        _skyCardVbo = -1;
        _skyCardEbo = -1;
        _skyCardSource = null;
        _skyCardRanges = [];
        _shadowShader = null;
        _shadowFbo = -1;
        _shadowDepthTex = -1;
        _pointShadowFbo = -1;
        _pointShadowTex = -1;
        _depthOnlyShader = null;
        _ssaoShader = null;
        _ssaoBlurShader = null;
        _depthPrepassFbo = -1;
        _depthPrepassDepthTex = -1;
        _depthPrepassNormalTex = -1;
        _ssaoFbo = -1;
        _ssaoTex = -1;
        _ssaoBlurFbo = -1;
        _ssaoBlurTex = -1;
        _ssaoNoiseTex = -1;
        _lodCellTex = -1;
        _ssaoFullscreenVao = -1;
        _ssaoFboSize = (0, 0);
        _bloomShader = null;
        _bloomSceneFbo = -1;
        _bloomSceneTex = -1;
        _bloomFboA = -1;
        _bloomTexA = -1;
        _bloomFboB = -1;
        _bloomTexB = -1;
        _bloomFboSize = (0, 0);
        _debugVao = 0;
        _debugVbo = 0;
        _vertexColorVao = 0;
        _vertexColorVbo = 0;
        // Context death invalidates every cached GL-side value: the texture-bind
        // cache (stale names would suppress needed rebinds) and the shadow dirty
        // signature (the depth textures are gone, so the next frame must re-render).
        InvalidateTextureBindCache();
        _hasShadowSignature = false;
        // Not a GL handle, but the mesh set is gone: the next frame must re-render
        // shadows from scratch, and the disposal symmetry test tracks this field too.
        _meshListVersion = 0;
        // The pool's buffers died with the context: drop the handles without GL
        // calls. Host-held pooled meshes freeing their ranges afterwards no-op.
        _geometryPool?.Reset();
        _geometryPool = null;
        _mdiMatrixBuffer = -1;
        _mdiCommandBuffer = -1;
        _mdiCapacity = 0;
        _shaderMdi = null;
        _currentVao = -1;
        // Created once in Initialize() and deleted in Dispose(). It was missing here, so after a
        // context death the field kept a stale texture name: a later Dispose would then issue
        // GL.DeleteTexture on it in the NEW context, destroying whatever texture had been handed
        // that name in the meantime. Every handle Dispose deletes must be forgotten here.
        _defaultBlackCubemap = -1;
        _initialized = false;
        _hasCachedLightDirs = false;
    }
}
