using ZxNext.Core.Model;
using ZxNext.Core.Settings;

namespace ZxNext.Core.Export;

/// <summary>
/// In: the project's assets. Out: every asset's exported index byte, computed once instead of per metatile cell
/// (same numbers as <see cref="AssetExportIndexer"/>), and the settings bit cells need.
/// Made anew for each export, never kept: it does not follow later changes of the project.
/// </summary>
public sealed class TileIndexLookup
{
    private readonly Dictionary<Guid, (GraphicsAsset Asset, int Index)> _byId = [];
    private readonly HashSet<AssetCategory> _overCap = [];

    /// <summary>Bit 0 of every Tilemap attribute byte, from Settings.</summary>
    public bool UlaOverTilemap { get; } = AppSettingsStore.Load().UlaOverTilemapAttributeBit ?? false;

    public TileIndexLookup(IReadOnlyList<GraphicsAsset> projectAssets)
    {
        // A root asset ranks among the root assets of its category, a sub-folder asset within its sub-folder.
        foreach (var folder in projectAssets.GroupBy(a => (a.Category, a.FolderPath)))
        {
            var index = 0;
            foreach (var asset in folder.OrderBy(a => a.SortIndex)) _byId.TryAdd(asset.Id, (asset, index++));
            if (index > AssetExportIndexer.MaxAssetsPerCategory && folder.Key.FolderPath == folder.Key.Category.ToFolderPath())
                _overCap.Add(folder.Key.Category);
        }
    }

    /// <summary>In: an asset id. Out: the asset and its exported index; false when the project has no such asset.</summary>
    public bool TryGet(Guid assetId, out GraphicsAsset asset, out byte index)
    {
        var found = _byId.TryGetValue(assetId, out var entry);
        asset = entry.Asset;
        index = (byte)entry.Index;
        return found;
    }

    /// <summary>True when the category has more root-folder assets than one index byte can address.</summary>
    public bool ExceedsCap(AssetCategory category) => _overCap.Contains(category);
}
