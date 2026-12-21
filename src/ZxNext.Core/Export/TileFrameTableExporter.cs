using System.Text;
using ZxNext.Core.Conversion;
using ZxNext.Core.Model;
using ZxNext.Core.Project;

namespace ZxNext.Core.Export;

/// <summary>Writes a Tile4Bpp sub-folder's frame table: per frame, the bank tile indices it is built from.</summary>
public static class TileFrameTableExporter
{
    /// <summary>Out: asm text, or an empty string when the folder has no table. Entries are bytes, or words once an index passes 255.</summary>
    public static string Generate(ProjectState project, string folderPath)
    {
        if (TileFrameTableService.For(project, folderPath) is not { } table) return "";

        var indexOf = TileFrameTableService.FolderTiles(project, folderPath)
            .Select((tile, index) => (tile.Id, index))
            .ToDictionary(x => x.Id, x => x.index);
        var frames = table.TileIds.Select(id => indexOf[id]).Chunk(table.TilesPerFrame).ToList();
        var words = frames.Any(frame => frame.Any(index => index > 255));

        var label = "tm_frames_" + AsmLabel.Sanitize(folderPath[(AssetCategory.Tile4Bpp.ToFolderPath().Length + 1)..]);
        var sb = new StringBuilder();
        sb.Append("; ---- ").Append(label).Append(": which bank tiles each frame is built from\n");
        sb.Append("; Duplicate tiles are stored once, so copy a frame tile by tile: source = entry * 32 in this bank's binary.\n");
        sb.Append("; Frames are ").Append(table.FrameColumns).Append('x').Append(table.FrameRows).Append(" tiles, row by row. One entry = ").Append(words ? "2 bytes" : "1 byte").Append(".\n");
        sb.Append(label).Append("_tiles: equ ").Append(table.TilesPerFrame).Append("   ; tiles per frame\n");
        sb.Append(label).Append("_count: equ ").Append(frames.Count).Append("   ; frames\n");
        sb.Append(label).Append(":\n");
        for (var f = 0; f < frames.Count; f++)
        {
            foreach (var part in frames[f].Chunk(AsmByteDataWriter.BytesPerLine))
            {
                sb.Append(words ? "    dw " : "    db ").Append(string.Join(',', part)).Append("   ; frame ").Append(f).Append('\n');
            }
        }
        return sb.ToString();
    }
}
