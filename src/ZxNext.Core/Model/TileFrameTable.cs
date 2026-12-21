namespace ZxNext.Core.Model;

/// <summary>
/// Which tiles each frame of a Tile4Bpp sub-folder is built from. Needed once duplicate tiles are
/// skipped: frames then share tiles, so a frame is no longer a contiguous run of the folder's tiles.
/// </summary>
public class TileFrameTable
{
    /// <summary>The Tile4Bpp sub-folder. One table per folder.</summary>
    public required string FolderPath { get; init; }

    /// <summary>Frame size in tiles, the same for every frame of the folder.</summary>
    public required int FrameColumns { get; init; }
    public required int FrameRows { get; init; }

    /// <summary>All frames one after another, FrameColumns * FrameRows tile ids each, row by row.</summary>
    public List<Guid> TileIds { get; init; } = [];

    public int TilesPerFrame => FrameColumns * FrameRows;
}
