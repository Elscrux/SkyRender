using System;
using System.Collections.Generic;
using System.Linq;

namespace SkyRender.World;

/// <summary>
/// The GPU form of one <see cref="TerrainCell"/>: one <see cref="GlMesh"/> per quadrant. The host
/// owns it like any mesh: add <see cref="Meshes"/> to a renderer (or call
/// <see cref="GlWorldFactory.AddTo"/>), keep it across frames, dispose it on the GL thread.
/// </summary>
public sealed class GlTerrainCell : IDisposable
{
    internal GlTerrainCell(TerrainCell cell, IReadOnlyList<GlMesh> meshes, IReadOnlyList<TerrainLayer>[] layers)
    {
        Cell = cell;
        Meshes = meshes;
        Layers = layers;
    }

    public TerrainCell Cell { get; }
    public IReadOnlyList<GlMesh> Meshes { get; }

    /// <summary>The alpha layers each quadrant's mesh was built with, in build order (the
    /// same order its layer weights and texture slots use). An edit to the cell's paint
    /// re-uploads the quadrant's weights against this list; a quadrant with no layers
    /// carries an empty list.</summary>
    public IReadOnlyList<TerrainLayer>[] Layers { get; }

    public void Dispose()
    {
        foreach (var m in Meshes) m.Dispose();
    }
}

/// <summary>
/// The GPU form of <see cref="DistantLodData"/>: one <see cref="GlMesh"/> per LOD part. Owned like
/// <see cref="GlTerrainCell"/>: add <see cref="Meshes"/> to a renderer (or call
/// <see cref="GlWorldFactory.AddTo(GlDistantLod, GlRenderer)"/>), dispose it on the GL thread.
/// </summary>
public sealed class GlDistantLod : IDisposable
{
    internal GlDistantLod(DistantLodData data, IReadOnlyList<GlMesh> meshes)
    {
        Data = data;
        Meshes = meshes;
    }

    public DistantLodData Data { get; }
    public IReadOnlyList<GlMesh> Meshes { get; }

    public void Dispose()
    {
        foreach (var m in Meshes) m.Dispose();
    }
}

/// <summary>
/// The GPU form of a <see cref="GrassPlacement"/>: one instanced <see cref="GlMesh"/> per grass type
/// and model shape. Owned like <see cref="GlTerrainCell"/>: add <see cref="Meshes"/> to a renderer (or
/// call <see cref="GlWorldFactory.AddTo(GlGrass, GlRenderer)"/>), dispose it on the GL thread.
/// </summary>
public sealed class GlGrass : IDisposable
{
    internal GlGrass(GrassPlacement placement, IReadOnlyList<GlMesh> meshes, IReadOnlyList<GrassType> missingModels)
    {
        Placement = placement;
        Meshes = meshes;
        MissingModels = missingModels;
    }

    public GrassPlacement Placement { get; }
    public IReadOnlyList<GlMesh> Meshes { get; }
    /// <summary>Grass types with instances whose model the host could not provide (not drawn).</summary>
    public IReadOnlyList<GrassType> MissingModels { get; }
    /// <summary>Instances drawn: each type's instances counted once, however many shapes its model has.</summary>
    public int InstancesDrawn { get; internal set; }

    public void Dispose()
    {
        foreach (var m in Meshes) m.Dispose();
    }
}

/// <summary>
/// Creates terrain and water meshes from <see cref="TerrainCell"/> / <see cref="WaterSurface"/>
/// data. Requires a current GL context. Texture loading goes through the caller's delegate, so a
/// host keeps its own texture caching and accounting; it returns a GL handle, or null when the
/// texture can't be found.
/// </summary>
public static class GlWorldFactory
{
    /// <summary>A loader over a <see cref="GlTextureManager"/>: null when the path ends up in its
    /// missing-texture set.</summary>
    public static Func<string, int?> LoaderFor(GlTextureManager textures) => path =>
    {
        int handle = textures.LoadTexture(path);
        bool missing = textures.MissingTexturePaths.Any(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        return missing || handle == 0 ? null : handle;
    };

    /// <summary>
    /// Builds a cell's four quadrant meshes. A quadrant with no base texture draws on
    /// <paramref name="whiteTexture"/>; a base or alpha layer whose texture can't be found
    /// draws on <paramref name="missingTexture"/> (magenta), so a broken path is visible.
    /// At most <see cref="TerrainQuadrant.MaxLayers"/> are drawn.
    /// </summary>
    public static GlTerrainCell CreateTerrain(TerrainCell cell, Func<string, int?> loadTexture, int whiteTexture,
        int missingTexture, TerrainBuildOptions? options = null)
    {
        var meshes = new List<GlMesh>(4);
        var builtLayers = new IReadOnlyList<TerrainLayer>[4];
        for (int q = 0; q < 4; q++)
        {
            var mesh = new GlMesh();
            builtLayers[q] = BuildQuadrantLayers(cell, q, loadTexture, missingTexture, out int baseHandle, out int? baseNormal,
                out var layerHandles, out var layerNormals);
            var data = WorldMeshBuilder.BuildTerrainQuadrant(cell, (TerrainQuadrantIndex)q, builtLayers[q], options);
            UploadTerrain(mesh, data);
            ApplyTerrainMaterial(mesh, baseHandle == 0 ? whiteTexture : baseHandle, layerHandles,
                options?.Blend ?? TerrainBlendMode.Over, baseNormal, layerNormals);
            meshes.Add(mesh);
        }
        return new GlTerrainCell(cell, meshes, builtLayers);
    }

    /// <summary>Resolves one quadrant's drawable layers from the cell's live quadrant data:
    /// the layers in record order, at most <see cref="TerrainQuadrant.MaxLayers"/>. A layer
    /// whose texture doesn't load is kept and drawn on <paramref name="missingTexture"/>,
    /// so painted ground shows where the path is broken. Returns the list the mesh's
    /// weights and material are built against, and the texture handles for the base and
    /// the layers.</summary>
    private static IReadOnlyList<TerrainLayer> BuildQuadrantLayers(TerrainCell cell, int quadrant,
        Func<string, int?> loadTexture, int missingTexture, out int baseHandle, out int? baseNormal,
        out List<int> layerHandles, out List<int?> layerNormals)
    {
        var quad = cell.Quadrants[quadrant];
        baseHandle = quad?.Base is { } b ? loadTexture(b.DiffusePath) ?? missingTexture : 0;
        baseNormal = quad?.Base?.NormalPath is { Length: > 0 } bn ? loadTexture(bn) : null;

        var layers = new List<TerrainLayer>();
        layerHandles = [];
        layerNormals = [];
        if (quad == null) return layers;
        foreach (var layer in quad.Layers)
        {
            if (layers.Count == TerrainQuadrant.MaxLayers) break;
            layers.Add(layer);
            layerHandles.Add(loadTexture(layer.Texture.DiffusePath) ?? missingTexture);
            layerNormals.Add(layer.Texture.NormalPath is { Length: > 0 } np ? loadTexture(np) : null);
        }
        return layers;
    }

    /// <summary>Re-uploads one quadrant's mesh after an edit to the cell's heights or paint:
    /// rebuilds the quadrant's vertex data (positions, normals, layer weights) from the
    /// cell's live arrays and the layers the mesh was built with, and uploads into the
    /// existing mesh — no new GL objects. The material (textures, blend) is unchanged.
    /// Call on the GL thread. For an edit that changed a quadrant's layer list (a paint
    /// that added or replaced a layer), use <see cref="RefreshTerrain"/> instead: the
    /// weights must rebuild against the new list and the material needs the new texture.</summary>
    public static void UpdateTerrainQuadrant(GlTerrainCell gpu, int quadrant, TerrainBuildOptions? options = null)
    {
        if (quadrant is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(quadrant));
        var mesh = gpu.Meshes[quadrant];
        var data = WorldMeshBuilder.BuildTerrainQuadrant(gpu.Cell, (TerrainQuadrantIndex)quadrant,
            gpu.Layers[quadrant], options);
        mesh.Upload(data.Vertices, data.Indices);
        mesh.UploadLayerWeights(data.LayerWeights ?? new float[data.Positions.Length * TerrainQuadrant.MaxLayers]);
        mesh.CpuPositions = data.Positions;
        mesh.CpuIndices = data.Indices;
        mesh.InvalidateLocalCenter();
    }

    /// <summary>Re-uploads a whole cell after a paint edit that changed its layer lists:
    /// re-resolves each quadrant's drawable layers from the cell's live quadrant data
    /// (loading any texture the quadrant gained), rebuilds and re-uploads every quadrant's
    /// mesh and re-applies its material. Call on the GL thread, with the same texture
    /// loader, white texture and missing texture the cell was built with.</summary>
    public static void RefreshTerrain(GlTerrainCell gpu, Func<string, int?> loadTexture, int whiteTexture,
        int missingTexture, TerrainBuildOptions? options = null)
    {
        for (int q = 0; q < 4; q++)
        {
            var layers = BuildQuadrantLayers(gpu.Cell, q, loadTexture, missingTexture, out int baseHandle, out int? baseNormal,
                out var layerHandles, out var layerNormals);
            gpu.Layers[q] = layers;
            var mesh = gpu.Meshes[q];
            var data = WorldMeshBuilder.BuildTerrainQuadrant(gpu.Cell, (TerrainQuadrantIndex)q, layers, options);
            mesh.Upload(data.Vertices, data.Indices);
            mesh.UploadLayerWeights(data.LayerWeights ?? new float[data.Positions.Length * TerrainQuadrant.MaxLayers]);
            mesh.CpuPositions = data.Positions;
            mesh.CpuIndices = data.Indices;
            mesh.InvalidateLocalCenter();
            ApplyTerrainMaterial(mesh, baseHandle == 0 ? whiteTexture : baseHandle, layerHandles,
                options?.Blend ?? TerrainBlendMode.Over, baseNormal, layerNormals);
        }
    }

    /// <inheritdoc cref="CreateTerrain(TerrainCell, Func{string, int?}, int, int, TerrainBuildOptions?)"/>
    public static GlTerrainCell CreateTerrain(TerrainCell cell, GlTextureManager textures, TerrainBuildOptions? options = null)
        => CreateTerrain(cell, LoaderFor(textures), textures.WhiteTexture, textures.MissingTexture, options);

    /// <summary>
    /// Builds a water surface mesh. Depth for the shallow-to-deep colour comes from
    /// <paramref name="ground"/> (null: everywhere deep). The noise texture, when it resolves, is
    /// the wave normal map. <paramref name="flowTexture"/> (the cell's flowmap, or the default
    /// flow pixel) scrolls that normal over time; 0 draws with no flow animation.
    /// Opaque unless the material's shore alpha is below 1.
    /// </summary>
    public static GlMesh CreateWater(WaterSurface surface, TerrainHeightField? ground, Func<string, int?> loadTexture,
        int whiteTexture, out int submergedVertexCount, int? flowTexture = null)
    {
        var data = WorldMeshBuilder.BuildWater(surface, ground);
        submergedVertexCount = data.SubmergedVertexCount;
        var m = surface.Material;
        var mesh = new GlMesh();
        UploadWater(mesh, data);
        int? noise = m.NoiseTexturePath is { Length: > 0 } path ? loadTexture(path) : null;
        int? noise2 = m.NoiseLayerTwoTexturePath is { Length: > 0 } p2 ? loadTexture(p2) : null;
        int? noise3 = m.NoiseLayerThreeTexturePath is { Length: > 0 } p3 ? loadTexture(p3) : null;
        ApplyWaterMaterial(mesh, m, whiteTexture, noise, noise2, noise3);
        mesh.WaterFlowTexture = flowTexture ?? 0;
        return mesh;
    }

    /// <inheritdoc cref="CreateWater(WaterSurface, TerrainHeightField?, Func{string, int?}, int, out int, int?)"/>
    public static GlMesh CreateWater(WaterSurface surface, TerrainHeightField? ground, GlTextureManager textures)
    {
        // The flow texture: the cell's flowmap, or the default-flow pixel for a cell with
        // none — one shader path for both, and the brush always has a texture to paint into.
        var flowmap = surface.Flowmap ?? WaterFlowmap.Blank();
        int flow = textures.UploadPixels(flowmap.Encode(), WaterFlowmap.Size, WaterFlowmap.Size);
        return CreateWater(surface, ground, LoaderFor(textures), textures.WhiteTexture, out _, flow);
    }

    // ---- Building blocks, for hosts that keep their own mesh cache ----

    /// <summary>Uploads terrain quadrant geometry (vertices, indices and layer weights) into
    /// <paramref name="mesh"/>, a fresh <see cref="GlMesh"/>, and sets its name and CPU positions.</summary>
    public static void UploadTerrain(GlMesh mesh, WorldMeshData data)
    {
        mesh.Upload(data.Vertices, data.Indices);
        mesh.UploadLayerWeights(data.LayerWeights ?? new float[data.Positions.Length * TerrainQuadrant.MaxLayers]);
        mesh.ShapeName = data.Name;
        mesh.CpuPositions = data.Positions;
        mesh.CpuIndices = data.Indices;
    }

    /// <summary>Sets the terrain material: the base texture and the layer textures, in the same
    /// order as the layers the mesh's weights were built from.</summary>
    public static void ApplyTerrainMaterial(GlMesh mesh, int baseTexture, IReadOnlyList<int> layerTextures,
        TerrainBlendMode blend = TerrainBlendMode.Over, int? baseNormal = null, IReadOnlyList<int?>? layerNormals = null)
    {
        if (layerTextures.Count > TerrainQuadrant.MaxLayers)
            throw new ArgumentException($"at most {TerrainQuadrant.MaxLayers} layers", nameof(layerTextures));
        mesh.DiffuseTexture = baseTexture;
        mesh.HasVertexColors = true;
        mesh.IsDoubleSided = true;
        mesh.IsTerrain = true;
        mesh.TerrainLayerCount = layerTextures.Count;
        mesh.TerrainBlend = blend;
        Array.Clear(mesh.TerrainLayerTextures);
        for (int i = 0; i < layerTextures.Count; i++) mesh.TerrainLayerTextures[i] = layerTextures[i];
        // Normal maps: the base's goes in the ordinary normal slot, the layers' in their own. Any
        // normal map turns on the normal-map path; a missing one is a flat normal in the blend.
        Array.Clear(mesh.TerrainLayerNormalTextures);
        bool anyLayerNormal = false;
        if (layerNormals != null)
            for (int i = 0; i < Math.Min(layerNormals.Count, layerTextures.Count); i++)
                if (layerNormals[i] is { } ln) { mesh.TerrainLayerNormalTextures[i] = ln; anyLayerNormal = true; }
        mesh.TerrainHasBaseNormal = baseNormal is not null;
        mesh.NormalTexture = baseNormal ?? 0;
        mesh.HasNormalMap = baseNormal is not null || anyLayerNormal;
    }

    /// <summary>Uploads water geometry into <paramref name="mesh"/>, a fresh <see cref="GlMesh"/>.</summary>
    public static void UploadWater(GlMesh mesh, WorldMeshData data)
    {
        mesh.Upload(data.Vertices, data.Indices);
        mesh.ShapeName = data.Name;
        mesh.CpuPositions = data.Positions;
        mesh.CpuIndices = data.Indices;
    }

    /// <summary>Sets the water material. <paramref name="noiseTexture"/> (the wave normal map)
    /// may be null; <paramref name="noiseTexture2"/>/<paramref name="noiseTexture3"/> are the
    /// water type's second and third noise layers (the engine blends three).</summary>
    public static void ApplyWaterMaterial(GlMesh mesh, WaterMaterial material, int whiteTexture, int? noiseTexture,
        int? noiseTexture2 = null, int? noiseTexture3 = null)
    {
        mesh.DiffuseTexture = whiteTexture;   // water types have no diffuse; colour is the record's
        mesh.NormalTexture = noiseTexture ?? 0;
        mesh.HasNormalMap = noiseTexture is not null;
        mesh.WaterNoiseTexture2 = noiseTexture2 ?? 0;
        mesh.WaterNoiseTexture3 = noiseTexture3 ?? 0;
        mesh.WaterNoiseUvScale2 = material.NoiseLayerTwoUvScale > 1e-3f ? material.NoiseLayerTwoUvScale : 1024f;
        mesh.WaterNoiseUvScale3 = material.NoiseLayerThreeUvScale > 1e-3f ? material.NoiseLayerThreeUvScale : 1024f;
        mesh.WaterNoiseAmplitude1 = material.NoiseLayerOneAmplitude;
        mesh.WaterNoiseAmplitude2 = material.NoiseLayerTwoAmplitude;
        mesh.WaterNoiseAmplitude3 = material.NoiseLayerThreeAmplitude;
        mesh.WaterReflectionMagnitude = material.ReflectionMagnitude;
        mesh.WaterDepthNormals = material.DepthNormals;
        mesh.HasVertexColors = true;
        bool opaque = material.ShoreAlpha >= 0.999f && material.DepthFog is null;
        mesh.HasAlphaBlend = !opaque;
        mesh.SrcBlendIndex = 6;   // SRC_ALPHA
        mesh.DstBlendIndex = 7;   // ONE_MINUS_SRC_ALPHA
        mesh.DepthWrite = opaque;
        mesh.IsDoubleSided = true;
        mesh.MaterialGlossiness = 80f;
        mesh.MaterialSpecularStrength = 0.5f;
        mesh.IsWater = true;
        mesh.WaterNoiseUvScale = material.NoiseUvScale > 1e-3f ? material.NoiseUvScale : 1024f;
        mesh.WaterReflectionColor = material.ReflectionColor;
        mesh.WaterReflectivity = material.Reflectivity;
        mesh.WaterFresnel = material.Fresnel;
        mesh.WaterReflectsSky = material.ReflectsSky;
        mesh.WaterNoiseFalloff = material.NoiseFalloff;
        mesh.WaterSceneDepth = material.PerPixelDepth && material.DepthFog is not null;
        if (mesh.WaterSceneDepth)
        {
            // Blended over what lies behind, and never in the depth prepass it reads.
            mesh.HasAlphaBlend = true;
            mesh.DepthWrite = false;
            // The engine's water has no Blinn term; its sun specular is the shader's own.
            mesh.MaterialSpecularStrength = 0f;
            mesh.WaterShallowColor = material.ShallowColor;
            mesh.WaterDeepColor = material.DeepColor;
            mesh.WaterFogNear = material.DepthFog!.Near;
            mesh.WaterFogFar = material.DepthFog.Far;
            mesh.WaterFogAmount = material.DepthFog.Amount;
            mesh.WaterSunSpecularPower = material.SunSpecularPower;
            mesh.WaterSunSpecularMagnitude = material.SunSpecularMagnitude;
            mesh.WaterDepthSpecularLighting = material.DepthSpecularLighting;
        }
    }

    /// <summary>
    /// Uploads distant LOD built by <see cref="DistantLodLoader.Load"/>. Terrain LOD draws its block's
    /// diffuse with its model-space normal texture and the engine's LOD noise term
    /// (<see cref="LodPaths.TerrainNoise"/>, when it resolves); object LOD its atlas with its normal
    /// map; tree LOD the tree atlas, alpha-tested and double-sided. All of it is lit, fogged and
    /// finished like any scene mesh. A part whose diffuse can't be found draws on
    /// <paramref name="whiteTexture"/>.
    /// <para>LOD water is drawn with <paramref name="lodWater"/>, the worldspace's LOD water type
    /// (WRLD NAM3), through the water path as the engine's LOD water technique: opaque, no depth or
    /// refraction, one noise layer, the sky reflection and the sun specular
    /// (<see cref="ApplyLodWaterMaterial"/>). With no <paramref name="lodWater"/> the water parts are
    /// not drawn (the engine always has a water type to draw them with; the renderer has no default).</para>
    /// </summary>
    public static GlDistantLod CreateDistantLod(DistantLodData data, Func<string, int?> loadTexture, int whiteTexture,
        WaterMaterial? lodWater = null)
    {
        var meshes = new List<GlMesh>(data.Parts.Count);
        var shared = new LodTextureCache(loadTexture, whiteTexture, lodWater);
        foreach (var part in data.Parts)
            if (CreateLodPart(part, shared) is { } mesh) meshes.Add(mesh);
        return new GlDistantLod(data, meshes);
    }

    /// <summary>The textures LOD parts share (terrain noise, LOD water noise), loaded once on first use.</summary>
    internal sealed class LodTextureCache(Func<string, int?> loadTexture, int whiteTexture, WaterMaterial? lodWater)
    {
        private int? _noise, _waterNoise;
        private bool _noiseTried, _waterNoiseTried;
        public Func<string, int?> Load => loadTexture;
        public int White => whiteTexture;
        public WaterMaterial? LodWater => lodWater;
        public int? TerrainNoise
        {
            get { if (!_noiseTried) { _noise = loadTexture(LodPaths.TerrainNoise); _noiseTried = true; } return _noise; }
        }
        public int? WaterNoise
        {
            get
            {
                if (!_waterNoiseTried)
                {
                    _waterNoise = lodWater?.NoiseTexturePath is { Length: > 0 } wp ? loadTexture(wp) : null;
                    _waterNoiseTried = true;
                }
                return _waterNoise;
            }
        }
    }

    // One LOD part as a mesh, as CreateDistantLod draws it; null for water with no LOD water type.
    internal static GlMesh? CreateLodPart(LodMeshPart part, LodTextureCache t)
    {
        GlMesh mesh;
        if (part.Kind == LodKind.Water)
        {
            if (t.LodWater is null) return null;
            mesh = new GlMesh();
            UploadLodWater(mesh, part.Data, t.LodWater);
            ApplyLodWaterMaterial(mesh, t.LodWater, t.White, t.WaterNoise);
        }
        else
        {
            mesh = new GlMesh();
            UploadLod(mesh, part.Data);
            ApplyLodMaterial(mesh, part,
                part.DiffusePath is { Length: > 0 } d && t.Load(d) is { } dh ? dh : t.White,
                part.NormalPath is { Length: > 0 } np ? t.Load(np) : null,
                part.Kind == LodKind.Terrain ? t.TerrainNoise : null);
        }
        ApplyLodCut(mesh, part);
        return mesh;
    }

    /// <summary>For a <see cref="LodMeshPart.LiveCut"/> part: uploads its owner cells and sets how the
    /// renderer's loaded cells (<see cref="GlRenderer.SetLodLoadedCells"/>) hide it at draw time. A part
    /// whose cut was baked in when it was built is left uncut. Call after uploading the part's geometry.</summary>
    public static void ApplyLodCut(GlMesh mesh, LodMeshPart part)
    {
        if (part.CellOwners is not { } owners) { mesh.LodCut = LodCutMode.None; return; }
        mesh.UploadLodCells(owners);
        mesh.LodCut = part.Kind == LodKind.Terrain ? LodCutMode.Terrain : LodCutMode.ByOwnerCell;
        mesh.LodTerrainSink = part.Kind == LodKind.Terrain ? part.TerrainSinkDepth : 0f;
    }

    /// <inheritdoc cref="CreateDistantLod(DistantLodData, Func{string, int?}, int, WaterMaterial?)"/>
    public static GlDistantLod CreateDistantLod(DistantLodData data, GlTextureManager textures, WaterMaterial? lodWater = null)
        => CreateDistantLod(data, LoaderFor(textures), textures.WhiteTexture, lodWater);

    /// <summary>Uploads one LOD part's geometry into <paramref name="mesh"/>, a fresh <see cref="GlMesh"/>.</summary>
    public static void UploadLod(GlMesh mesh, WorldMeshData data)
    {
        mesh.Upload(data.Vertices, data.Indices);
        mesh.ShapeName = data.Name;
        mesh.CpuPositions = data.Positions;
        mesh.CpuIndices = data.Indices;
    }

    /// <summary>Uploads a LOD water part (<see cref="LodMeshBuilder.BuildWater"/>) into
    /// <paramref name="mesh"/>, with its UVs (world XY) scaled to <paramref name="material"/>'s noise
    /// repeat. The input data is not changed.</summary>
    public static void UploadLodWater(GlMesh mesh, WorldMeshData data, WaterMaterial material)
    {
        const int stride = 18;
        float uvScale = material.NoiseUvScale > 1e-3f ? material.NoiseUvScale : 1024f;
        var v = (float[])data.Vertices.Clone();
        for (int o = 0; o + stride <= v.Length; o += stride) { v[o + 6] /= uvScale; v[o + 7] /= uvScale; }
        mesh.Upload(v, data.Indices);
        mesh.ShapeName = data.Name;
        mesh.CpuPositions = data.Positions;
        mesh.CpuIndices = data.Indices;
    }

    /// <summary>
    /// Sets the LOD water material: the water path (<see cref="ApplyWaterMaterial"/>) as the engine's
    /// LOD water technique draws it (Community Shaders <c>Water.hlsl</c> with <c>LOD</c>): opaque,
    /// no depth fog, refraction or depth prepass; one noise layer; the body colour is
    /// <c>lerp(shallow, deep, fresnel)</c>; the reflection (the sky, or the sky gradient, with
    /// <see cref="WaterMaterial.ReflectsSky"/>) is mixed over it by <c>lerp(1, fresnel, distanceFactor)</c>,
    /// per pixel; the water type's sun specular is added; then the distance fog. The renderer's Blinn
    /// term is off.
    /// </summary>
    public static void ApplyLodWaterMaterial(GlMesh mesh, WaterMaterial material, int whiteTexture, int? noiseTexture)
    {
        ApplyWaterMaterial(mesh, material with { DepthFog = null, PerPixelDepth = false, ShoreAlpha = 1f }, whiteTexture, noiseTexture);
        mesh.DistantLod = LodKind.Water;
        mesh.MaterialSpecularStrength = 0f;
        mesh.WaterShallowColor = material.ShallowColor;
        mesh.WaterDeepColor = material.DeepColor;
        mesh.WaterSunSpecularPower = material.SunSpecularPower;
        mesh.WaterSunSpecularMagnitude = material.SunSpecularMagnitude;
        mesh.WaterDepthSpecularLighting = 0f;   // the LOD technique has no depth: full sun specular
    }

    /// <summary>Sets one LOD part's material (see <see cref="CreateDistantLod(DistantLodData, Func{string, int?}, int, WaterMaterial?)"/>).</summary>
    public static void ApplyLodMaterial(GlMesh mesh, LodMeshPart part, int diffuse, int? normal, int? noise)
    {
        mesh.DistantLod = part.Kind;
        mesh.DiffuseTexture = diffuse;
        mesh.NormalTexture = normal ?? 0;
        mesh.HasNormalMap = normal is not null;
        mesh.IsModelSpace = part.ModelSpaceNormals && normal is not null;
        mesh.LodNoiseTexture = noise ?? 0;
        mesh.HasVertexColors = part.HasVertexColors;
        mesh.HasSpecular = part.HasSpecular;
        mesh.UseAlphaTest = part.AlphaTest;
        mesh.AlphaThreshold = part.AlphaThreshold;
        mesh.IsDoubleSided = part.DoubleSided || part.Kind == LodKind.Terrain;
    }

    /// <summary>
    /// Uploads placed grass (<see cref="GrassPlacer.Place"/>). Grass models are NIF content, which the
    /// host loads: <paramref name="createShapes"/> returns, for a grass type, fresh meshes for each shape
    /// of its model, uploaded in the model's own Y-up space (as <see cref="NifMeshBuilder"/> emits it,
    /// not placed) with their material applied (diffuse, alpha test, vertex colours), or null when the
    /// model can't be found. Each shape becomes one instanced mesh carrying all of that type's
    /// instances (<see cref="UploadGrassInstances"/>) and the grass shading (<see cref="ApplyGrassMaterial"/>).
    /// </summary>
    public static GlGrass CreateGrass(GrassPlacement placement, Func<GrassType, IReadOnlyList<GlMesh>?> createShapes)
    {
        var meshes = new List<GlMesh>();
        var missing = new List<GrassType>();
        int drawn = 0;
        foreach (var t in placement.Types)
        {
            if (t.Instances.Count == 0) continue;
            var shapes = createShapes(t.Type);
            if (shapes is not { Count: > 0 }) { missing.Add(t.Type); continue; }
            var data = GrassInstanceData.Build(t.Type, t.Instances);
            foreach (var mesh in shapes)
            {
                UploadGrassInstances(mesh, data);
                ApplyGrassMaterial(mesh, t.Type, placement.Settings);
                meshes.Add(mesh);
            }
            drawn += t.Instances.Count;
        }
        return new GlGrass(placement, meshes, missing) { InstancesDrawn = drawn };
    }

    /// <summary>Uploads a grass type's instances into <paramref name="mesh"/> (already uploaded with
    /// the model shape) and sets its CPU positions to the instance origins, for bounds.</summary>
    public static void UploadGrassInstances(GlMesh mesh, GrassInstanceData data)
    {
        mesh.UploadInstances(data.Data);
        mesh.CpuPositions = data.Positions;
        mesh.CpuIndices = null;
    }

    /// <summary>
    /// Sets the grass shading on a model shape (RENDERING_PIPELINE.md, "Grass"): instanced, alpha-tested
    /// after the distance fade (<see cref="GrassSettings.StartFadeDistance"/>,
    /// <see cref="GrassSettings.FadeRange"/>), the vertex alpha read as the wind weight, no specular;
    /// flat-lit with the instance's up axis unless the type has <see cref="GrassFlags.VertexLighting"/>.
    /// The diffuse texture, alpha threshold and two-sidedness the host set (from the model) are kept.
    /// </summary>
    public static void ApplyGrassMaterial(GlMesh mesh, GrassType type, GrassSettings settings)
    {
        mesh.IsGrass = true;
        mesh.GrassVertexLit = (type.Flags & GrassFlags.VertexLighting) != 0;
        mesh.GrassFadeStart = settings.StartFadeDistance;
        mesh.GrassFadeRange = settings.FadeRange;
        mesh.UseAlphaTest = true;
        mesh.HasAlphaBlend = false;
        mesh.DepthWrite = true;
        mesh.VertexAlphaIsWindWeight = true;
        mesh.HasSpecular = false;
        mesh.HasNormalMap = false;
        mesh.HasEnvironmentMap = false;
    }

    /// <summary>Adds grass meshes to a renderer.</summary>
    public static void AddTo(this GlGrass grass, GlRenderer renderer)
    {
        foreach (var m in grass.Meshes) renderer.AddMesh(m);
    }

    /// <summary>Removes grass meshes from a renderer (without disposing them).</summary>
    public static void RemoveFrom(this GlGrass grass, GlRenderer renderer)
    {
        foreach (var m in grass.Meshes) renderer.RemoveMesh(m);
    }

    /// <summary>Adds a terrain cell's meshes to a renderer.</summary>
    public static void AddTo(this GlTerrainCell terrain, GlRenderer renderer)
    {
        foreach (var m in terrain.Meshes) renderer.AddMesh(m);
    }

    /// <summary>Removes a terrain cell's meshes from a renderer (without disposing them).</summary>
    public static void RemoveFrom(this GlTerrainCell terrain, GlRenderer renderer)
    {
        foreach (var m in terrain.Meshes) renderer.RemoveMesh(m);
    }

    /// <summary>Adds distant LOD meshes to a renderer.</summary>
    public static void AddTo(this GlDistantLod lod, GlRenderer renderer)
    {
        foreach (var m in lod.Meshes) renderer.AddMesh(m);
    }

    /// <summary>Removes distant LOD meshes from a renderer (without disposing them).</summary>
    public static void RemoveFrom(this GlDistantLod lod, GlRenderer renderer)
    {
        foreach (var m in lod.Meshes) renderer.RemoveMesh(m);
    }
}
