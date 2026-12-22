namespace ZxNext.Core.Model;

/// <summary>
/// What a deleted metatile looked like on one map and where it stood. Only a hint for the Map Editor:
/// saved with the project, never exported. Never changed after creation, so undo can keep the old list.
/// On a 1x1 map one deleted metatile makes several of these, one per mirror/rotate/palette byte.
/// </summary>
public sealed class RemovedMetatile
{
    public const ushort Transparent = 0xFFFF;

    public required Guid MetatileId { get; init; }
    public required string Name { get; init; }
    public required MetatileKind Kind { get; init; }

    /// <summary>Width and height in pixels, same as the map's cell.</summary>
    public required int PixelSize { get; init; }

    /// <summary>Row by row, 9-bit Next colour per pixel or <see cref="Transparent"/>.</summary>
    public required ushort[] Pixels { get; init; }

    /// <summary>Map cells (row * width + col) it was removed from.</summary>
    public required int[] Cells { get; init; }

    public RemovedMetatile WithCells(int[] cells) => new()
    {
        MetatileId = MetatileId, Name = Name, Kind = Kind, PixelSize = PixelSize, Pixels = Pixels, Cells = cells
    };
}
