using ZxNext.Core.Model;
using ZxNext.Core.Project;

namespace ZxNext.Core.Conversion;

/// <summary>Reads and extends the per-folder <see cref="TileFrameTable"/>.</summary>
public static class TileFrameTableService
{
    /// <summary>The folder's tiles in export order.</summary>
    public static List<GraphicsAsset> FolderTiles(ProjectState project, string folderPath) =>
        project.Assets
            .Where(a => a.Category == AssetCategory.Tile4Bpp && a.FolderPath == folderPath)
            .OrderBy(a => a.SortIndex)
            .ToList();

    /// <summary>
    /// The folder's table with only the frames whose tiles are all still in the folder (deleting or moving
    /// a tile out drops the frames that used it). Null when no such frame is left.
    /// </summary>
    public static TileFrameTable? For(ProjectState project, string folderPath)
    {
        if (project.TileFrameTables.FirstOrDefault(t => t.FolderPath == folderPath) is not { TilesPerFrame: > 0 } table) return null;

        var inFolder = FolderTiles(project, folderPath).Select(a => a.Id).ToHashSet();
        var ids = table.TileIds
            .Chunk(table.TilesPerFrame)
            .Where(frame => frame.Length == table.TilesPerFrame && frame.All(inFolder.Contains))
            .SelectMany(frame => frame)
            .ToList();
        return ids.Count == 0
            ? null
            : new TileFrameTable { FolderPath = folderPath, FrameColumns = table.FrameColumns, FrameRows = table.FrameRows, TileIds = ids };
    }

    /// <summary>Appends frames to the folder's table, creating it when the folder has none.</summary>
    /// <exception cref="ArgumentException">The folder already holds frames of another size.</exception>
    public static void Append(ProjectState project, string folderPath, int columns, int rows, IEnumerable<Guid> tileIds)
    {
        var existing = For(project, folderPath);
        if (existing is not null && (existing.FrameColumns != columns || existing.FrameRows != rows))
        {
            throw new ArgumentException($"'{folderPath}' already holds {existing.FrameColumns}x{existing.FrameRows} frames.", nameof(columns));
        }

        project.TileFrameTables.RemoveAll(t => t.FolderPath == folderPath);
        project.TileFrameTables.Add(new TileFrameTable
        {
            FolderPath = folderPath,
            FrameColumns = columns,
            FrameRows = rows,
            TileIds = [.. existing?.TileIds ?? [], .. tileIds]
        });
    }
}
