using ZxNext.Core.Model;

namespace ZxNext.Core.Project;

/// <summary>
/// The assets and palettes of one category, and every reference to a tile, as they were at
/// <see cref="Take"/>. <see cref="Restore"/> puts them back, so a bulk change can be all or nothing.
/// </summary>
public sealed class CategorySnapshot
{
    private readonly ProjectState _project;
    private readonly AssetCategory _category;
    private readonly List<GraphicsAsset> _assets;
    private readonly List<(GraphicsAsset Asset, byte[] Pixels, int Slot)> _pixels;
    private readonly List<NextPalette> _slots = [];
    private readonly Dictionary<string, NextPalette> _palettes = [];
    private readonly List<(MetatileCell Cell, Guid TileId)> _cells;
    private readonly List<(List<Guid> List, List<Guid> Ids)> _idLists;

    private CategorySnapshot(ProjectState project, AssetCategory category)
    {
        _project = project;
        _category = category;
        _assets = project.Assets.ToList();
        _pixels = _assets.Where(a => a.Category == category).Select(a => (a, (byte[])a.PackedPixelData.Clone(), a.PaletteSlotIndex)).ToList();
        // The project goes on with copies, so what is put back are the very same palettes.
        if (category.UsesPaletteBank())
        {
            var bank = project.BankFor(category);
            _slots = bank.Slots.ToList();
            for (var i = 0; i < _slots.Count; i++) bank.Slots[i] = CopyOf(_slots[i]);
        }
        else
        {
            var palettes = project.FolderPalettesFor(category);
            _palettes = new Dictionary<string, NextPalette>(palettes);
            foreach (var (path, palette) in _palettes) palettes[path] = CopyOf(palette);
        }
        _cells = project.Metatiles.SelectMany(m => m.Cells).Select(c => (c, c.TileAssetId)).ToList();
        _idLists = project.TileAnimations.Select(a => a.TargetTileIds).Concat(project.TileFrameTables.Select(t => t.TileIds))
            .Select(ids => (ids, ids.ToList())).ToList();
    }

    public static CategorySnapshot Take(ProjectState project, AssetCategory category) => new(project, category);

    /// <summary>Call at most once.</summary>
    public void Restore()
    {
        _project.Assets.Clear();
        _project.Assets.AddRange(_assets);
        foreach (var (asset, pixels, slot) in _pixels)
        {
            asset.PackedPixelData = pixels;
            asset.PaletteSlotIndex = slot;
        }

        if (_category.UsesPaletteBank())
        {
            var bank = _project.BankFor(_category);
            bank.Slots.Clear();
            bank.Slots.AddRange(_slots);
        }
        else
        {
            var palettes = _project.FolderPalettesFor(_category);
            palettes.Clear();
            foreach (var (path, palette) in _palettes) palettes[path] = palette;
        }

        foreach (var (cell, tileId) in _cells) cell.TileAssetId = tileId;
        foreach (var (list, ids) in _idLists)
        {
            list.Clear();
            list.AddRange(ids);
        }
    }

    private static NextPalette CopyOf(NextPalette palette)
    {
        var copy = new NextPalette(palette.Capacity, palette.TransparentIndex);
        for (var i = 0; i < palette.Capacity; i++) copy.SetAt(i, palette.Slots[i]);
        return copy;
    }
}
