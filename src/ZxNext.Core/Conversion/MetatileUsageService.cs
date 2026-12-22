using ZxNext.Core.Model;
using ZxNext.Core.Project;

namespace ZxNext.Core.Conversion;

/// <summary>Usage totals for the Metatile Editor.</summary>
public static class MetatileUsageService
{
    /// <summary>
    /// In: project and layer kind. Out: ids of that kind's metatiles placed on a map or held by a set, plus
    /// the reserved blank. The same meaning of "used" as the editor's Delete Unused. Reads each map once.
    /// </summary>
    public static HashSet<Guid> FindUsedMetatiles(ProjectState project, MetatileKind kind)
    {
        var placed = new bool[256];
        foreach (var map in project.Maps)
        {
            var layer = kind == MetatileKind.FourBpp ? map.TilemapLayer : map.TileLayer8Bpp;
            foreach (var index in layer.MetatileIndices) placed[index] = true;
        }

        return project.Metatiles
            .Where(m => m.Kind == kind && (m.IsReservedBlank || placed[(byte)m.SortIndex] || AutoTiler.IsInSet(project, m.Id)))
            .Select(m => m.Id).ToHashSet();
    }

    /// <summary>Out: ids of every tile that at least one metatile contains.</summary>
    public static HashSet<Guid> FindTilesInMetatiles(ProjectState project) =>
        project.Metatiles.SelectMany(m => m.Cells).Select(c => c.TileAssetId).ToHashSet();
}
