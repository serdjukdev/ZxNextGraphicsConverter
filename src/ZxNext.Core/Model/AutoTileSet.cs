namespace ZxNext.Core.Model;

/// <summary>One picture of a set: a metatile and, on a 1x1 Tilemap, the cell's mirror/rotate/palette byte (see <see cref="CellAttributePacking"/>; 0 elsewhere).</summary>
public readonly record struct AutoTilePiece(Guid MetatileId, byte Attribute = 0);

/// <summary>
/// Walls, pipes, roads: metatiles sorted by which of the 8 cells around are filled too, so the Map Editor
/// can pick the right side or corner by itself. Project-wide, like <see cref="MapTemplate"/>. Not exported:
/// the map holds ordinary metatiles. A metatile belongs to one set at most, that is how a map cell's set is known.
/// </summary>
public sealed class AutoTileSet
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; set; }
    public required MetatileKind Kind { get; init; }
    public required int GridSize { get; init; }

    /// <summary>Whether cells outside the map count as filled.</summary>
    public bool MapEdgeFilled { get; set; } = true;

    /// <summary>Mask (see <see cref="Conversion.AutoTiler"/>) to its pictures; several = picked at random, one listed several times comes up more often. No entry = not set.</summary>
    public SortedDictionary<byte, List<AutoTilePiece>> Pieces { get; } = [];

    /// <summary>A separate copy to edit; same id.</summary>
    public AutoTileSet Copy()
    {
        var copy = new AutoTileSet { Id = Id, Name = Name, Kind = Kind, GridSize = GridSize, MapEdgeFilled = MapEdgeFilled };
        foreach (var (mask, pieces) in Pieces) copy.Pieces[mask] = [.. pieces];
        return copy;
    }
}
