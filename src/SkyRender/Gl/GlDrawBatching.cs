using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using SkyRender.World;

namespace SkyRender;

/// <summary>
/// Material-state batching for the multi-draw-indirect path. Two meshes can share one
/// MDI batch exactly when <see cref="GlRenderer.DrawMesh"/> would push the same per-draw
/// state for both: the same textures, the same material flags and parameters, the same
/// effect-shader block and the same GL state (cull face, depth test). The only per-draw
/// datum outside the key is the model matrix, which rides a per-draw SSBO indexed by
/// gl_BaseInstance + gl_DrawID.
///
/// <para>The key is the mesh's full material state serialized in a fixed field order.
/// Computing it reads ~100 properties, so it happens ONCE per mesh: the bytes are cached
/// on the <see cref="GlMesh"/> (invalidated by <see cref="GlMesh.InvalidateMaterialKey"/>
/// for hosts that mutate material state after AddMesh) and interned to a small batch id
/// the per-frame grouping compares. Hosts must not mutate material state between frames
/// without calling InvalidateMaterialKey — the CellDemo and the editor bind materials
/// before AddMesh, which the cache covers.</para>
/// </summary>
internal static class GlDrawBatching
{
    /// <summary>Upper bound on a serialized key (checked by the writer).</summary>
    internal const int MaxKeyBytes = 1024;

    /// <summary>Serializes every per-draw material state <see cref="GlRenderer.DrawMesh"/>
    /// pushes for <paramref name="mesh"/> into <paramref name="dst"/> in a fixed order.
    /// Returns the byte length. The field order is the key's identity: changing it
    /// changes every cached key, which is fine (keys are recomputed after an
    /// InvalidateMaterialKey), but the ORDER MUST COVER EVERY FIELD DrawMesh reads —
    /// a missing field batches meshes that would draw differently.</summary>
    internal static int WriteMaterialKey(GlMesh mesh, Span<byte> dst)
    {
        var w = new KeyWriter(dst);
        w.I32(mesh.DiffuseTexture);
        w.I32(mesh.NormalTexture);
        w.I32(mesh.SkinTexture);
        w.I32(mesh.SpecularTexture);
        w.I32(mesh.FaceTintTexture);
        w.I32(mesh.DetailTexture);
        w.B(mesh.HasEnvironmentMap); w.B(mesh.IsEnvMap2D); w.I32(mesh.EnvMapTexture);
        w.I32(mesh.EnvMaskTexture);
        // Unit 12: the glow map, or an effect shape's greyscale palette (never both).
        w.I32(mesh.IsEffectShader ? mesh.EffectGreyscaleTexture
            : mesh.HasGlowMap ? mesh.GlowTexture : 0);

        // --- terrain (terrain meshes are not pooled today; keyed anyway so the
        // writer stays correct if eligibility ever changes) ---
        w.B(mesh.IsTerrain);
        w.I32(mesh.TerrainLayerCount);
        w.I32((int)mesh.TerrainBlend);
        w.B(mesh.TerrainHasBaseNormal);
        for (int i = 0; i < World.TerrainQuadrant.MaxLayers; i++) w.I32(mesh.TerrainLayerTextures[i]);
        for (int i = 0; i < World.TerrainQuadrant.MaxLayers; i++) w.I32(mesh.TerrainLayerNormalTextures[i]);

        // --- water ---
        w.B(mesh.IsWater);
        w.B(mesh.WaterReflectsSky);
        w.V3(mesh.WaterReflectionColor);
        w.F32(mesh.WaterReflectivity);
        w.F32(mesh.WaterFresnel);
        w.F32(mesh.WaterNoiseFalloff);
        w.B(mesh.WaterSceneDepth);
        w.V3(mesh.WaterShallowColor);
        w.V3(mesh.WaterDeepColor);
        w.F32(mesh.WaterFogNear);
        w.F32(mesh.WaterFogFar);
        w.F32(mesh.WaterFogAmount);
        w.F32(mesh.WaterSunSpecularPower);
        w.F32(mesh.WaterSunSpecularMagnitude);
        w.F32(mesh.WaterDepthSpecularLighting);

        // --- projected material ---
        w.B(mesh.HasProjectedMaterial);
        w.V3(mesh.ProjectedDirection);
        w.V4(mesh.ProjectedParams);
        w.V3(mesh.ProjectedColor);
        w.F32(mesh.ProjectedDiffuseTiling);
        w.B(mesh.ProjectedDiffuseTexture != 0);
        w.I32(mesh.ProjectedNoiseTexture);
        w.I32(mesh.ProjectedDiffuseTexture);

        // --- distant LOD (u_lodKind + the LOD-noise texture) ---
        w.I32(mesh.DistantLod is { } lk ? (int)lk + 1 : 0);
        w.I32(mesh.LodNoiseTexture);

        // --- material flags (basic.frag's has_* / shape classification) ---
        w.B(mesh.HasNormalMap);
        w.B(mesh.HasSkinMap);
        w.B(mesh.HasSpecular);
        w.B(mesh.HasSpecularMap);
        w.B(mesh.HasFaceTintMap);
        w.B(mesh.HasGreyscaleToPalette);
        w.B(mesh.HasTintColor);
        w.B(mesh.HasEmissive);
        w.B(mesh.HasGlowMap);
        w.B(mesh.IsModelSpace);
        w.B(mesh.HasHairSoftLighting);
        w.B(mesh.HasSoftLighting);
        w.B(mesh.HasRimLighting);
        w.B(mesh.HasVertexColors);
        w.B(mesh.VertexAlphaIsWindWeight);
        w.B(mesh.HasEnvMask);
        w.B(mesh.HasDetailMap);
        w.B(mesh.IsEye);
        w.B(mesh.UseAlphaTest);
        w.B(mesh.IsFaceShape);
        w.B(mesh.IsSkinShape);
        w.F32(mesh.SkinTintAlpha);
        w.B(mesh.IsFaceWithEmptyDetailSlot);
        w.B(mesh.IsHairTintShader);

        // --- per-shape texture visibility toggles ---
        w.B(mesh.DiffuseEnabled);
        w.B(mesh.NormalEnabled);
        w.B(mesh.SkinEnabled);
        w.B(mesh.SpecularEnabled);
        w.B(mesh.FaceTintEnabled);
        w.B(mesh.DetailEnabled);
        w.B(mesh.EnvMapEnabled);
        w.B(mesh.EmissiveEnabled);
        w.B(mesh.TintColorEnabled);

        // --- material properties ---
        w.F32(mesh.AlphaThreshold);
        w.F32(mesh.MaterialAlpha);
        w.F32(mesh.DepthBias);
        w.F32(mesh.GreyscaleToPaletteScale);
        w.V3(mesh.TintColor);
        w.F32(mesh.HairAuthoredTintMin);
        w.F32(mesh.MaterialGlossiness);
        w.F32(mesh.MaterialSpecularStrength);
        w.V3(mesh.SpecularColor);
        w.F32(mesh.RimlightPower);
        w.F32(mesh.SubsurfaceRolloff);
        w.V3(mesh.EmissiveColor);
        w.F32(mesh.EmissiveMultiple);
        w.F32(mesh.UseEyeCubemapScale ? mesh.EyeCubemapScale : mesh.EnvMapScale);
        w.V2(mesh.UvScale);
        w.V2(mesh.UvOffset);

        // --- effect shader block (BSEffectShaderProperty) ---
        w.B(mesh.IsEffectShader);
        w.V4(mesh.EffectBaseColor);
        w.F32(mesh.EffectBaseColorScale);
        w.F32(mesh.EffectLightingInfluence);
        w.B(mesh.EffectLit);
        w.B(mesh.EffectHasSourceTexture);
        w.B(mesh.EffectGreyscaleToColor);
        w.B(mesh.EffectGreyscaleToAlpha);
        w.B(mesh.EffectUseFalloff);
        w.V4(mesh.EffectFalloff);
        w.F32(mesh.EffectSoftFalloffDepth);
        w.B(mesh.EffectClampS);
        w.B(mesh.EffectClampT);
        // The billboard uniform's mesh-static part: a mesh really turned toward the
        // camera (IsBillboarded) is excluded from batching by the renderer, so the
        // authored value is what a batched draw would push.
        w.I32(mesh.EffectBillboard);

        // --- GL state the draw toggles ---
        w.B(mesh.IsDoubleSided);
        w.B(mesh.IsEffectShader && !mesh.EffectDepthTest);   // noDepthTest

        if (w.o > dst.Length) throw new InvalidOperationException("material key overflow");
        return w.o;
    }

    /// <summary>Byte writer for the key: fixed-width little-endian fields.</summary>
    private ref struct KeyWriter(Span<byte> dst)
    {
        private readonly Span<byte> _dst = dst;
        public int o;

        public void I32(int v) { BinaryPrimitives.WriteInt32LittleEndian(_dst[o..], v); o += 4; }
        public void F32(float v) { BinaryPrimitives.WriteSingleLittleEndian(_dst[o..], v); o += 4; }
        public void B(bool v) { _dst[o++] = v ? (byte)1 : (byte)0; }
        public void V3(System.Numerics.Vector3 v) { F32(v.X); F32(v.Y); F32(v.Z); }
        public void V4(System.Numerics.Vector4 v) { F32(v.X); F32(v.Y); F32(v.Z); F32(v.W); }
        public void V2(System.Numerics.Vector2 v) { F32(v.X); F32(v.Y); }
    }

    /// <summary>FNV-1a 64 over the key bytes.</summary>
    internal static ulong Hash(ReadOnlySpan<byte> data)
    {
        ulong h = 14695981039346656037UL;
        foreach (byte b in data)
        {
            h ^= b;
            h *= 1099511628211UL;
        }
        return h;
    }

    /// <summary>An interned key: hash for the dictionary, bytes for the exact
    /// match (hash equality alone would batch meshes that draw differently).</summary>
    internal readonly struct KeyEntry : IEquatable<KeyEntry>
    {
        public readonly ulong Hash;
        public readonly byte[] Bytes;
        public KeyEntry(ulong hash, byte[] bytes) { Hash = hash; Bytes = bytes; }

        public bool Equals(KeyEntry other) =>
            Hash == other.Hash && Bytes.AsSpan().SequenceEqual(other.Bytes);
        public override bool Equals(object? obj) => obj is KeyEntry k && Equals(k);
        public override int GetHashCode() => Hash.GetHashCode();
    }
}
