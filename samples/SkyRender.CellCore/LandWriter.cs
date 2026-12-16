using System;
using System.Collections.Generic;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Plugins.Records;
using Mutagen.Bethesda.Skyrim;
using Noggog;
using SkyRender.World;

namespace SkyRender.CellDemo;

/// <summary>Writes the demo's landscape edits back into LAND records: on every
/// <see cref="ViewportSession"/> landscape change, the touched cell's winning LAND record is
/// copied into a patch plugin and its VHGT (heights), VNML (normals, regenerated from the
/// edited heights) and layer opacities are replaced with the cell's live data. The patch is
/// exported on exit — the demo never modifies the loaded plugins themselves.</summary>
internal sealed class LandWriter
{
    private readonly GameData _game;
    private readonly Func<TerrainTexture, FormKey?> _textureKey;
    private readonly IRenderLogger _log;
    private readonly Dictionary<(int X, int Y), (FormKey Cell, FormKey World)> _cellKeys = [];
    private readonly Dictionary<FormKey, Cell> _patchCells = [];
    private ISkyrimMod? _patch;
    private int _synced;

    public LandWriter(GameData game, Func<TerrainTexture, FormKey?> textureKey, IRenderLogger log)
    {
        _game = game;
        _textureKey = textureKey;
        _log = log;
    }

    /// <summary>Records which cell record a terrain grid came from (the walk calls this as
    /// it installs each terrain cell). The worldspace key is needed because exterior cell
    /// overrides nest under the worldspace's group.</summary>
    public void TrackCell(FormKey cellKey, FormKey worldKey, int gridX, int gridY) =>
        _cellKeys[(gridX, gridY)] = (cellKey, worldKey);

    /// <summary>Copies the cell's winning CELL record (the copy that owns its LAND) into
    /// the patch and rewrites the LAND's heights, normals and layer opacities from the
    /// cell's live arrays. A cell the walk never tracked, or one whose LAND carries no
    /// height map, is skipped.</summary>
    public void Sync(TerrainCell cell)
    {
        if (!_cellKeys.TryGetValue((cell.GridX, cell.GridY), out var keys)) return;
        if (_game.WinningLandscape(keys.Cell) is not { } winning) return;
        var (cellGetter, land) = winning;
        if (land.VertexHeightMap is not { } vh) return;
        if (keys.World.IsNull) return; // interior cells carry no terrain
        if (_game.WorldCopies(keys.World) is not { Count: > 0 } worldCopies) return;
        var worldGetter = worldCopies[^1].World;
        try
        {
            var mod = Patch();
            var added = false;
            if (!_patchCells.TryGetValue(cellGetter.FormKey, out var cellOverride))
            {
                cellOverride = new Cell(cellGetter.FormKey, SkyrimRelease.SkyrimSE);
                _patchCells[cellGetter.FormKey] = cellOverride;
                added = true;
            }
            cellOverride.DeepCopyIn(cellGetter);
            if (added)
            {
                // The cell override nests under a worldspace override. Copy the winning
                // WRLD's own data (name, flags, land defaults) but not its cell blocks —
                // a stub WRLD would clobber the worldspace's real record on load.
                var ws = new Worldspace(keys.World, SkyrimRelease.SkyrimSE);
                ws.DeepCopyIn(worldGetter, new Worldspace.TranslationMask(defaultOn: true) { SubCells = false });
                mod.Worldspaces.Set(ws);
                ws.AddCell(cellOverride);
            }

            var o = new Landscape(land.FormKey, SkyrimRelease.SkyrimSE);
            o.DeepCopyIn(land);

            // Heights: the encoder's offset and gradients, in the record's [x, y] layout.
            var (offset, gradients) = LandHeightEncoder.Encode(cell.Heights);
            var map = new sbyte[TerrainCell.Side, TerrainCell.Side];
            for (int y = 0; y < TerrainCell.Side; y++)
                for (int x = 0; x < TerrainCell.Side; x++)
                    map[x, y] = gradients[y * TerrainCell.Side + x];
            o.VertexHeightMap = new LandscapeVertexHeightMap
            {
                Offset = offset,
                HeightMap = new Array2d<sbyte>(map),
                Unknown = vh.Unknown,
            };

            // Normals: regenerated from the edited heights (the record's stored ones no
            // longer match), encoded as the record's signed-byte triples.
            var normals = LandNormalBuilder.Build(cell.Heights);
            var encoded = new P3UInt8[TerrainCell.Side, TerrainCell.Side];
            for (int y = 0; y < TerrainCell.Side; y++)
                for (int x = 0; x < TerrainCell.Side; x++)
                {
                    var n = normals[y * TerrainCell.Side + x];
                    encoded[x, y] = new P3UInt8(EncodeByte(n.X), EncodeByte(n.Y), EncodeByte(n.Z));
                }
            o.VertexNormals = new Array2d<P3UInt8>(encoded);

            // Vertex colours: the cell's live colour grid, encoded as the record's
            // unsigned-byte triples. Only written when the cell carries one — a cell the
            // walk read without VCLR keeps not having one.
            if (cell.Colors is { } colors)
            {
                var vclr = new P3UInt8[TerrainCell.Side, TerrainCell.Side];
                for (int y = 0; y < TerrainCell.Side; y++)
                    for (int x = 0; x < TerrainCell.Side; x++)
                    {
                        var c = colors[y * TerrainCell.Side + x];
                        vclr[x, y] = new P3UInt8(EncodeColorByte(c.X), EncodeColorByte(c.Y), EncodeColorByte(c.Z));
                    }
                o.VertexColors = new Array2d<P3UInt8>(vclr);
            }

            // Paint: per quadrant, the base texture (BTXT) and the alpha layers (ATXT +
            // VTXT) in layer order, opacities only where painted.
            o.Layers.Clear();
            for (int q = 0; q < 4; q++)
            {
                var quad = cell.Quadrants[q];
                if (quad?.Base is { } b && _textureKey(b) is { } baseKey && !baseKey.IsNull)
                    o.Layers.Add(new BaseLayer
                    {
                        Header = new LayerHeader
                        {
                            Quadrant = (Quadrant)q,
                            LayerNumber = 0,
                            Texture = new FormLink<ILandscapeTextureGetter>(baseKey),
                        },
                    });
                if (quad is null) continue;
                ushort layerNumber = 0;
                foreach (var layer in quad.Layers)
                {
                    if (_textureKey(layer.Texture) is not { } texKey || texKey.IsNull) continue;
                    var alpha = new AlphaLayer
                    {
                        Header = new LayerHeader
                        {
                            Quadrant = (Quadrant)q,
                            LayerNumber = layerNumber++,
                            Texture = new FormLink<ILandscapeTextureGetter>(texKey),
                        },
                    };
                    for (int i = 0; i < layer.Opacity.Length; i++)
                        if (layer.Opacity[i] > 0.001f)
                            alpha.AlphaLayerData.Add(new AlphaLayerData { Position = (ushort)i, Opacity = layer.Opacity[i] });
                    o.Layers.Add(alpha);
                }
            }
            cellOverride.Landscape = o;
            _synced++;
        }
        catch (Exception ex)
        {
            _log.LogError($"Landscape sync of cell ({cell.GridX}, {cell.GridY}) failed", ex);
        }
    }

    /// <summary>Writes the patch plugin (every synced cell's LAND override) to
    /// <paramref name="path"/>. Nothing written when no cell was synced.</summary>
    public void Export(string path)
    {
        if (_patch is null || _synced == 0) return;
        try
        {
            _patch.WriteToBinary(path);
            _log.LogMessage($"Wrote {_synced} landscape override(s) to {path}");
        }
        catch (Exception ex)
        {
            _log.LogError("Could not write the landscape patch", ex);
        }
    }

    private ISkyrimMod Patch()
    {
        if (_patch is { } p) return p;
        _patch = new SkyrimMod(ModKey.FromNameAndExtension("SkyRender_LandSync.esp"), SkyrimRelease.SkyrimSE);
        return _patch;
    }

    /// <summary>A unit normal component as the record's signed byte (−127..127), stored in
    /// the record's unsigned-byte triple (the read casts back to sbyte).</summary>
    private static byte EncodeByte(float component) =>
        unchecked((byte)(sbyte)Math.Clamp((int)MathF.Round(component * 127f), sbyte.MinValue, sbyte.MaxValue));

    private static byte EncodeColorByte(float component) =>
        (byte)Math.Clamp((int)MathF.Round(component * 255f), 0, 255);
}
