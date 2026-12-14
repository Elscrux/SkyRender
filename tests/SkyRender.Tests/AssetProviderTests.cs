using System.IO;
using FluentAssertions;
using SkyRender;
using SkyRender.Viewport.Session;
using Xunit;

namespace SkyRender.Tests;

/// <summary>The neutral asset contract: the resolver's loose-then-BSA lookup behind
/// <see cref="IAssetProvider"/>, NIF loads through any provider, and the session's
/// <c>WithAssetProvider</c> surface — all without a GL context.</summary>
public class AssetProviderTests
{
    /// <summary>A dictionary-backed provider: the stand-in for a host's own asset source.</summary>
    private sealed class FakeProvider : IAssetProvider
    {
        public readonly Dictionary<string, byte[]> Files = new(StringComparer.OrdinalIgnoreCase);

        public Stream? Open(string relativePath) =>
            Files.TryGetValue(relativePath.Replace('\\', '/'), out var bytes)
                ? new MemoryStream(bytes, writable: false) : null;
    }

    private sealed class NullLogger : IRenderLogger
    {
        public void LogMessage(string message) { }
        public void LogError(string message) { }
        public void LogError(string message, Exception ex) { }
    }

    private sealed class Folder(string path) : IDataFolderProvider
    {
        public string DataFolderPath => path;
        public object? CurrentLoadOrderToken => path;
    }

    private sealed class NoArchives : IBsaArchiveProvider
    {
        public void EnsureAllArchivesOpened() { }
        public bool TryLocateInBsa(string subpath, out string? containingBsaPath) { containingBsaPath = null; return false; }
        public bool TryLocateInScopedBsa(string subpath, string folderPath, IReadOnlyList<string> modKeyFileNames, out string? containingBsaPath)
        { containingBsaPath = null; return false; }
        public bool TryExtractToDisk(string containingBsaPath, string subpath, string destPath, out string? error)
        { error = "no archives (test)"; return false; }
    }

    [Fact]
    public void Resolver_AsProvider_OpensLooseFilesAndReportsMissing()
    {
        var data = Path.Combine(Path.GetTempPath(), "SkyRender.Tests", "AssetProvider", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(data, "meshes"));
        var file = Path.Combine(data, "meshes", "thing.nif");
        File.WriteAllBytes(file, [1, 2, 3, 4]);
        try
        {
            IAssetProvider provider = new GameAssetResolver(new Folder(data), new NoArchives(),
                new RenderLogGate(), new NullLogger());

            using (var stream = provider.Open("meshes/thing.nif"))
            {
                stream.Should().NotBeNull();
                var bytes = new byte[4];
                stream!.ReadExactly(bytes);
                bytes.Should().Equal([1, 2, 3, 4]);
            }

            provider.Open("meshes/missing.nif").Should().BeNull();
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    [Fact]
    public void TryLoadAsset_MissingOrGarbageAssetReturnsNull()
    {
        var provider = new FakeProvider();
        provider.Files["meshes/garbage.nif"] = [9, 9, 9, 9];

        NifFileLoader.TryLoadAsset("meshes/missing.nif", provider).Should().BeNull();
        NifFileLoader.TryLoadAsset("meshes/garbage.nif", provider).Should().BeNull("the bytes are not a NIF");
    }

    [Fact]
    public void Builder_WithAssetProvider_ExposesItOnTheSession()
    {
        var provider = new FakeProvider();
        using var session = ViewportSession.Wrap(new GlRenderer()).WithAssetProvider(provider).Build();

        session.Assets.Should().BeSameAs(provider);

        using var plain = ViewportSession.Wrap(new GlRenderer()).Build();
        plain.Assets.Should().BeNull();
    }
}
