using SkyRender.Viewport.Host;

namespace SkyRender.Viewport.Navmesh;

/// <summary>The session's registered navmeshes: one live <see cref="NavmeshDocument"/> per
/// loaded NAVM record. The host's installer registers the navmeshes of loaded cells (and
/// unregisters them as cells unload, e.g. exterior streaming); the editor, overlay and host
/// API read and edit them here.</summary>
public sealed class NavmeshRegistry
{
    private readonly Dictionary<RecordKey, NavmeshDocument> _documents = [];

    public int Count => _documents.Count;
    public IEnumerable<NavmeshDocument> Documents => _documents.Values;
    public IEnumerable<RecordKey> Keys => _documents.Keys;

    public NavmeshDocument? Find(RecordKey key) => _documents.GetValueOrDefault(key);

    /// <summary>Registers a navmesh, or replaces the live copy when its key is already
    /// registered (a re-installed cell, or a host refresh). Returns the live document.</summary>
    public NavmeshDocument Register(NavmeshState state)
    {
        if (_documents.TryGetValue(state.Key, out var existing))
        {
            existing.Replace(state);
            return existing;
        }
        var document = NavmeshDocument.FromState(state);
        _documents[state.Key] = document;
        return document;
    }

    public bool Unregister(RecordKey key) => _documents.Remove(key);

    public void Clear() => _documents.Clear();

    public IEnumerable<NavmeshDocument> ForCell(RecordKey cell) =>
        _documents.Values.Where(d => d.Cell == cell);
}
