namespace SkyRender;

/// <summary>The neutral asset contract: open a game-relative asset path ("meshes/…",
/// "textures/…") as a readable stream, or null when the asset does not exist.
///
/// <para><see cref="GameAssetResolver"/> implements it (loose files first, then the BSA
/// archives in mod order, extraction cached or served from memory) — a host with its own
/// mod-order-aware source implements it too and hands it to whatever it builds on the
/// session (the builder's <c>WithAssetProvider</c> stores it as the session's
/// <c>Assets</c>; <see cref="NifFileLoader.TryLoadAsset"/> loads NIFs through it).</para></summary>
public interface IAssetProvider
{
    /// <summary>Opens the asset at <paramref name="relativePath"/> (game-relative, either
    /// slash direction), or null when it does not exist. The caller owns the stream.</summary>
    Stream? Open(string relativePath);
}
