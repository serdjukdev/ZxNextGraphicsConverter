using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using ZxNext.Core.Conversion;
using ZxNext.Core.Editing;
using ZxNext.Core.Model;
using ZxNext.Core.Settings;

namespace ZxNext.Core.Project;

/// <summary>
/// Persists/restores a <see cref="ProjectState"/> to/from a single .zxngc file — a ZIP archive
/// containing project.json + sources/<id>.ext + assets/<id>.bin. A single file (not a folder)
/// so the app can use normal Open/Save file dialogs with a real extension filter.
/// </summary>
public static class ProjectService
{
    public const string FileExtension = ".zxngc";

    /// <summary>The <c>project.json</c> schema version this build writes and understands. Bump when a change
    /// needs a load-time migration that can't be driven by simple field-presence defaults. v1 -> v2: the
    /// 8bpp sprite/tile categories moved from one flat palette per sub-folder to one shared across the
    /// whole category (see <see cref="MergeLegacyPerSubfolderPalettes"/>).</summary>
    public const int CurrentFormatVersion = 2;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static void Save(ProjectState project, string filePath)
    {
        var dto = new ProjectManifestDto
        {
            FormatVersion = CurrentFormatVersion,
            Sprite4BppBank = ToDto(project.Sprite4BppBank),
            Tile4BppBank = ToDto(project.Tile4BppBank),
            MetatileGridSize = project.MetatileGridSize,
            ExportAllMetatiles = project.ExportAllMetatiles ? true : null,
            ExportDirectory = project.ExportDirectory,
            ExportDirectoryProjectPath = project.ExportDirectory is null ? null : Path.GetFullPath(filePath)
        };

        // Build into a temp file first, then swap it into place, so a failed/interrupted save
        // never corrupts a previously-good project file.
        var tempPath = filePath + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);

        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            foreach (var source in project.SourceImages)
            {
                var entryName = $"sources/{source.Id}{Path.GetExtension(source.FilePath)}";
                using (var entryStream = zip.CreateEntry(entryName, CompressionLevel.Fastest).Open())
                using (var fileStream = File.OpenRead(source.FilePath))
                {
                    fileStream.CopyTo(entryStream);
                }
                dto.SourceImages.Add(new SourceImageDto
                {
                    Id = source.Id,
                    FileName = source.FileName,
                    RelativePath = entryName,
                    Width = source.Width,
                    Height = source.Height,
                    OriginalPath = source.OriginalPath
                });
            }

            foreach (var (folder, palette) in project.Sprite8BppFolderPalettes)
                dto.Sprite8BppFolderPalettes[folder] = ToFlatDto(palette);
            foreach (var (folder, palette) in project.Tile8BppFolderPalettes)
                dto.Tile8BppFolderPalettes[folder] = ToFlatDto(palette);
            foreach (var (folder, palette) in project.Layer2_256x192FolderPalettes)
                dto.Layer2_256x192FolderPalettes[folder] = ToFlatDto(palette);
            foreach (var (folder, palette) in project.Layer2_320x256FolderPalettes)
                dto.Layer2_320x256FolderPalettes[folder] = ToFlatDto(palette);
            foreach (var (folder, palette) in project.Layer2_640x256x4FolderPalettes)
                dto.Layer2_640x256x4FolderPalettes[folder] = ToFlatDto(palette);

            foreach (var asset in project.Assets)
            {
                var entryName = $"assets/{asset.Id}.bin";
                using (var entryStream = zip.CreateEntry(entryName, CompressionLevel.Fastest).Open())
                {
                    entryStream.Write(asset.PackedPixelData);
                }
                dto.Assets.Add(new AssetDto
                {
                    Id = asset.Id,
                    Name = asset.Name,
                    Category = asset.Category,
                    Width = asset.Width,
                    Height = asset.Height,
                    FolderPath = asset.FolderPath,
                    SortIndex = asset.SortIndex,
                    PaletteSlotIndex = asset.PaletteSlotIndex,
                    DitherMode = asset.DitherMode,
                    StretchMode = asset.StretchMode,
                    SourceImageId = asset.SourceImageId,
                    PackedDataFile = entryName,
                    SourceTurn = asset.SourceTurn,
                    SourceOffsetX = asset.SourceOffsetX,
                    SourceOffsetY = asset.SourceOffsetY,
                    SourceCropWidth = asset.SourceCropWidth,
                    SourceCropHeight = asset.SourceCropHeight,
                    IsReservedBlank = asset.IsReservedBlank,
                    IsLocked = asset.IsLocked,
                    IsPriority = asset.IsPriority,
                    IsMapRepresentative = asset.IsMapRepresentative
                });
            }

            foreach (var metatile in project.Metatiles)
            {
                dto.Metatiles.Add(new MetatileDto
                {
                    Id = metatile.Id,
                    Name = metatile.Name,
                    Kind = metatile.Kind,
                    GridSize = metatile.GridSize,
                    Cells = metatile.Cells.Select(c => new MetatileCellDto
                    {
                        TileAssetId = c.TileAssetId,
                        MirrorX = c.MirrorX,
                        MirrorY = c.MirrorY,
                        Rotate = c.Rotate,
                        PaletteSlotOverride = c.PaletteSlotOverride
                    }).ToList(),
                    SortIndex = metatile.SortIndex,
                    IsReservedBlank = metatile.IsReservedBlank
                });
            }

            foreach (var template in project.Templates)
            {
                dto.Templates.Add(new MapTemplateDto
                {
                    Id = template.Id,
                    Name = template.Name,
                    Kind = template.Kind,
                    GridSize = template.GridSize,
                    Width = template.Width,
                    Height = template.Height,
                    MetatileIndices = template.MetatileIndices,
                    CellAttributes = template.CellAttributes
                });
            }

            dto.AutoTileSets = project.AutoTileSets.Select(s => new AutoTileSetDto
            {
                Id = s.Id,
                Name = s.Name,
                Kind = s.Kind,
                GridSize = s.GridSize,
                MapEdgeFilled = s.MapEdgeFilled,
                Pieces = s.Pieces.SelectMany(p => p.Value.Select(x => new AutoTilePieceDto { Mask = p.Key, MetatileId = x.MetatileId, Attribute = x.Attribute })).ToList()
            }).ToList();

            foreach (var table in project.TileFrameTables)
            {
                dto.TileFrameTables.Add(new TileFrameTableDto
                {
                    FolderPath = table.FolderPath,
                    FrameColumns = table.FrameColumns,
                    FrameRows = table.FrameRows,
                    TileIds = table.TileIds.ToList()
                });
            }

            foreach (var animation in project.TileAnimations)
            {
                dto.TileAnimations.Add(new TileAnimationDto
                {
                    FolderPath = animation.FolderPath,
                    TargetTileIds = animation.TargetTileIds.ToList(),
                    SourceMetatileId = animation.SourceMetatileId
                });
            }

            foreach (var map in project.Maps)
            {
                var tilemapEntryName = $"maps/{map.Id}_tilemap.bin";
                using (var entryStream = zip.CreateEntry(tilemapEntryName, CompressionLevel.Fastest).Open())
                {
                    entryStream.Write(map.TilemapLayer.MetatileIndices);
                }

                var tileLayer8BppEntryName = $"maps/{map.Id}_8bpp.bin";
                using (var entryStream = zip.CreateEntry(tileLayer8BppEntryName, CompressionLevel.Fastest).Open())
                {
                    entryStream.Write(map.TileLayer8Bpp.MetatileIndices);
                }

                string? tilemapAttributesEntryName = null;
                if (map.MetatileGridSize == 1)
                {
                    tilemapAttributesEntryName = $"maps/{map.Id}_tilemap_attrs.bin";
                    using var entryStream = zip.CreateEntry(tilemapAttributesEntryName, CompressionLevel.Fastest).Open();
                    entryStream.Write(map.TilemapLayer.CellAttributes);
                }

                dto.Maps.Add(new MapDto
                {
                    Id = map.Id,
                    Name = map.Name,
                    SortIndex = map.SortIndex,
                    Width = map.Width,
                    Height = map.Height,
                    MetatileGridSize = map.MetatileGridSize,
                    TilemapDataFile = tilemapEntryName,
                    TileLayer8BppDataFile = tileLayer8BppEntryName,
                    TilemapAttributesDataFile = tilemapAttributesEntryName,
                    RemovedMetatiles = map.RemovedMetatiles.Count == 0 ? null : map.RemovedMetatiles.Select(ToRemovedDto).ToList(),
                    SpriteLayer = map.SpriteLayer.Select(s => new SpritePlacementDto
                    {
                        Id = s.Id,
                        SpriteAssetId = s.SpriteAssetId,
                        X = s.X,
                        Y = s.Y,
                        TypeId = s.TypeId,
                        LinkedPlacementId = s.LinkedPlacementId,
                        UserByte = s.UserByte,
                        WidthOverride = s.WidthOverride,
                        HeightOverride = s.HeightOverride,
                        ObjectDefinitionId = s.ObjectDefinitionId
                    }).ToList(),
                    TilemapLayerVisible = map.TilemapLayerVisible,
                    TileLayer8BppVisible = map.TileLayer8BppVisible,
                    SpriteLayerVisible = map.SpriteLayerVisible,
                    LayerOrder = map.LayerOrder.ToList()
                });
            }

            foreach (var type in project.ObjectTypes)
            {
                dto.ObjectTypes.Add(new ObjectTypeDto
                {
                    Id = type.Id,
                    Name = type.Name,
                    Width = type.Width,
                    Height = type.Height,
                    Subtypes = type.Subtypes.Select(st => new ObjectSubtypeDto { Id = st.Id, Name = st.Name, BitIndex = st.BitIndex }).ToList()
                });
            }

            dto.ObjectDefinitions = project.ObjectDefinitions.Select(d => new MapObjectDefinitionDto
            {
                Id = d.Id,
                Name = d.Name,
                TypeId = d.TypeId,
                UserByte = d.UserByte,
                Description = d.Description.Length == 0 ? null : d.Description,
                WidthPixelsOverride = d.WidthPixelsOverride,
                HeightPixelsOverride = d.HeightPixelsOverride,
                HitX = d.HitX,
                HitY = d.HitY,
                Animations = d.Animations.Select(a => new ObjectAnimationDto
                {
                    Id = a.Id,
                    Name = a.Name,
                    Frames = a.Frames.Select(f => new ObjectFrameDto
                    {
                        DurationFrames = f.DurationFrames,
                        Rows = f.Rows.Select(r => new ObjectRowDto { Cells = r.Cells.ToList(), OffsetX = r.OffsetX, OffsetY = r.OffsetY }).ToList()
                    }).ToList()
                }).ToList()
            }).ToList();

            var jsonEntry = zip.CreateEntry("project.json", CompressionLevel.Fastest);
            using var jsonStream = jsonEntry.Open();
            using var writer = new StreamWriter(jsonStream);
            writer.Write(JsonSerializer.Serialize(dto, JsonOptions));
        }

        File.Move(tempPath, filePath, overwrite: true);
    }

    /// <summary>Loads a project. Source images are extracted to a per-load temp folder (their FilePath points there) since the image decoder works off real files on disk.</summary>
    public static ProjectState Load(string filePath)
    {
        using var zip = ZipFile.OpenRead(filePath);

        var jsonEntry = zip.GetEntry("project.json") ?? throw new InvalidDataException("project.json not found inside the project file.");
        using var jsonStream = jsonEntry.Open();
        using var reader = new StreamReader(jsonStream);
        var dto = JsonSerializer.Deserialize<ProjectManifestDto>(reader.ReadToEnd(), JsonOptions)
                  ?? throw new InvalidDataException("project.json could not be parsed.");

        var project = new ProjectState();
        var extractDir = Path.Combine(Path.GetTempPath(), "ZxNextGraphicsConverter", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(extractDir, "sources"));

        foreach (var s in dto.SourceImages)
        {
            var entry = zip.GetEntry(s.RelativePath) ?? throw new InvalidDataException($"Missing archive entry: {s.RelativePath}");
            var extractedPath = Path.Combine(extractDir, s.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            entry.ExtractToFile(extractedPath, overwrite: true);

            project.SourceImages.Add(new SourceImage
            {
                Id = s.Id,
                FileName = s.FileName,
                FilePath = extractedPath,
                Width = s.Width,
                Height = s.Height,
                OriginalPath = s.OriginalPath
            });
        }

        RestoreBank(project.Sprite4BppBank, dto.Sprite4BppBank);
        RestoreBank(project.Tile4BppBank, dto.Tile4BppBank);

        foreach (var (folder, flatDto) in dto.Sprite8BppFolderPalettes)
            project.Sprite8BppFolderPalettes[folder] = FromFlatDto(flatDto);
        foreach (var (folder, flatDto) in dto.Tile8BppFolderPalettes)
            project.Tile8BppFolderPalettes[folder] = FromFlatDto(flatDto);
        foreach (var (folder, flatDto) in dto.Layer2_256x192FolderPalettes)
            project.Layer2_256x192FolderPalettes[folder] = FromFlatDto(flatDto);
        foreach (var (folder, flatDto) in dto.Layer2_320x256FolderPalettes)
            project.Layer2_320x256FolderPalettes[folder] = FromFlatDto(flatDto);
        foreach (var (folder, flatDto) in dto.Layer2_640x256x4FolderPalettes)
            project.Layer2_640x256x4FolderPalettes[folder] = FromFlatDto(flatDto);

        for (var i = 0; i < dto.Assets.Count; i++)
        {
            var a = dto.Assets[i];
            var entry = zip.GetEntry(a.PackedDataFile) ?? throw new InvalidDataException($"Missing archive entry: {a.PackedDataFile}");
            using var entryStream = entry.Open();
            using var memory = new MemoryStream();
            entryStream.CopyTo(memory);

            project.Assets.Add(new GraphicsAsset
            {
                Id = a.Id,
                Name = a.Name,
                Category = a.Category,
                Width = a.Width,
                Height = a.Height,
                PackedPixelData = memory.ToArray(),
                FolderPath = a.FolderPath,
                SortIndex = a.SortIndex ?? i, // projects saved before this field existed fall back to their saved array order
                PaletteSlotIndex = a.PaletteSlotIndex,
                DitherMode = a.DitherMode,
                StretchMode = a.StretchMode,
                SourceImageId = a.SourceImageId,
                SourceTurn = a.SourceTurn,
                SourceOffsetX = a.SourceOffsetX,
                SourceOffsetY = a.SourceOffsetY,
                SourceCropWidth = a.SourceCropWidth > 0 ? a.SourceCropWidth : a.Width, // projects saved before this field existed default to "no padding" (crop == full size)
                SourceCropHeight = a.SourceCropHeight > 0 ? a.SourceCropHeight : a.Height,
                IsReservedBlank = a.IsReservedBlank,
                IsLocked = a.IsLocked,
                IsPriority = a.IsPriority,
                IsMapRepresentative = a.IsMapRepresentative
            });
        }

        foreach (var m in dto.Metatiles)
        {
            project.Metatiles.Add(new Metatile
            {
                Id = m.Id,
                Name = m.Name,
                Kind = m.Kind,
                GridSize = m.GridSize,
                Cells = m.Cells.Select(c => new MetatileCell
                {
                    TileAssetId = c.TileAssetId,
                    MirrorX = c.MirrorX,
                    MirrorY = c.MirrorY,
                    Rotate = c.Rotate,
                    PaletteSlotOverride = c.PaletteSlotOverride
                }).ToList(),
                SortIndex = m.SortIndex,
                IsReservedBlank = m.IsReservedBlank
            });
        }

        foreach (var t in dto.Templates)
        {
            project.Templates.Add(new MapTemplate
            {
                Id = t.Id,
                Name = t.Name,
                Kind = t.Kind,
                GridSize = t.GridSize,
                Width = t.Width,
                Height = t.Height,
                MetatileIndices = t.MetatileIndices,
                CellAttributes = t.CellAttributes
            });
        }

        var metatileIds = project.Metatiles.Select(m => m.Id).ToHashSet();
        foreach (var s in dto.AutoTileSets ?? [])
        {
            var set = new AutoTileSet { Id = s.Id, Name = s.Name, Kind = s.Kind, GridSize = s.GridSize, MapEdgeFilled = s.MapEdgeFilled };
            foreach (var piece in s.Pieces.Where(p => metatileIds.Contains(p.MetatileId)))
            {
                var mask = AutoTiler.Normalize(piece.Mask);
                if (!set.Pieces.TryGetValue(mask, out var pieces)) set.Pieces[mask] = pieces = [];
                pieces.Add(new AutoTilePiece(piece.MetatileId, piece.Attribute));
            }
            project.AutoTileSets.Add(set);
        }

        foreach (var t in dto.TileFrameTables)
        {
            project.TileFrameTables.Add(new TileFrameTable
            {
                FolderPath = t.FolderPath,
                FrameColumns = t.FrameColumns,
                FrameRows = t.FrameRows,
                TileIds = t.TileIds.ToList()
            });
        }

        foreach (var a in dto.TileAnimations)
        {
            project.TileAnimations.Add(new TileAnimation
            {
                FolderPath = a.FolderPath,
                TargetTileIds = a.TargetTileIds.ToList(),
                SourceMetatileId = a.SourceMetatileId
            });
        }

        foreach (var mapDto in dto.Maps)
        {
            byte[] ReadMapEntry(string entryName)
            {
                var entry = zip.GetEntry(entryName) ?? throw new InvalidDataException($"Missing archive entry: {entryName}");
                using var entryStream = entry.Open();
                using var memory = new MemoryStream();
                entryStream.CopyTo(memory);
                return memory.ToArray();
            }

            project.Maps.Add(new MapAsset(mapDto.Width, mapDto.Height)
            {
                Id = mapDto.Id,
                Name = mapDto.Name,
                SortIndex = mapDto.SortIndex,
                MetatileGridSize = mapDto.MetatileGridSize,
                TilemapLayer = new MapGridLayer
                {
                    MetatileIndices = ReadMapEntry(mapDto.TilemapDataFile),
                    // Missing for a non-GridSize=1 map (never had one) and for a GridSize=1 map saved
                    // before this field existed (a legacy/mid-session project from before CellAttributes
                    // was added) — an all-zero (no overrides) array of the right length is a safe default
                    // for both, no migration logic needed.
                    CellAttributes = mapDto.TilemapAttributesDataFile is { } attrsFile
                        ? ReadMapEntry(attrsFile)
                        : mapDto.MetatileGridSize == 1 ? new byte[mapDto.Width * mapDto.Height] : []
                },
                TileLayer8Bpp = new MapGridLayer { MetatileIndices = ReadMapEntry(mapDto.TileLayer8BppDataFile) },
                RemovedMetatiles = ReadRemoved(mapDto),
                SpriteLayer = mapDto.SpriteLayer.Select(s => new SpritePlacement
                {
                    Id = s.Id,
                    SpriteAssetId = s.SpriteAssetId,
                    X = s.X,
                    Y = s.Y,
                    TypeId = s.TypeId,
                    LinkedPlacementId = s.LinkedPlacementId,
                    UserByte = s.UserByte,
                    WidthOverride = s.WidthOverride,
                    HeightOverride = s.HeightOverride,
                    ObjectDefinitionId = s.ObjectDefinitionId
                }).ToList(),
                TilemapLayerVisible = mapDto.TilemapLayerVisible,
                TileLayer8BppVisible = mapDto.TileLayer8BppVisible,
                SpriteLayerVisible = mapDto.SpriteLayerVisible,
                LayerOrder = mapDto.LayerOrder.Count == 3 ? mapDto.LayerOrder : [MapLayerKind.Sprites, MapLayerKind.TileLayer8Bpp, MapLayerKind.Tilemap]
            });
        }

        foreach (var t in dto.ObjectTypes)
        {
            project.ObjectTypes.Add(new ObjectType
            {
                Id = t.Id,
                Name = t.Name,
                Width = t.Width ?? ObjectType.DefaultSize,
                Height = t.Height ?? ObjectType.DefaultSize,
                Subtypes = (t.Subtypes ?? []).Select(st => new ObjectSubtype { Id = st.Id, Name = st.Name, BitIndex = st.BitIndex }).ToList()
            });
        }

        foreach (var d in dto.ObjectDefinitions ?? [])
        {
            var definition = new MapObjectDefinition
            {
                Id = d.Id,
                Name = d.Name,
                TypeId = d.TypeId,
                UserByte = d.UserByte,
                Description = d.Description ?? "",
                WidthPixelsOverride = d.WidthPixelsOverride,
                HeightPixelsOverride = d.HeightPixelsOverride,
                HitX = d.HitX,
                HitY = d.HitY,
                Animations = ReadObjectAnimations(d)
            };
            project.ObjectDefinitions.Add(definition);
        }

        // Projects saved before the project-wide metatile GridSize lock existed have no dto value -
        // infer it from whichever GridSize is already used most among this project's own metatiles/maps
        // (there should never realistically be a genuine mix, but if hand-edited or from an even older
        // pre-lock build, this picks the majority rather than failing to load), leaving it null (still
        // unlocked) only for a project with neither yet.
        project.ExportAllMetatiles = dto.ExportAllMetatiles ?? false;

        // A copy of the file keeps the original's folder in its json; dropping it stops the copy overwriting the original's export.
        project.ExportDirectory = dto.ExportDirectory is not null
            && string.Equals(dto.ExportDirectoryProjectPath, Path.GetFullPath(filePath), StringComparison.OrdinalIgnoreCase)
                ? dto.ExportDirectory
                : null;

        project.MetatileGridSize = dto.MetatileGridSize ??
            project.Metatiles.Select(m => m.GridSize)
                .Concat(project.Maps.Select(m => m.MetatileGridSize))
                .GroupBy(size => size)
                .OrderByDescending(g => g.Count())
                .Select(g => (int?)g.Key)
                .FirstOrDefault();

        if (dto.FormatVersion > CurrentFormatVersion)
        {
            project.LoadWarnings.Add(
                $"This project was saved by a newer version of the app (project format v{dto.FormatVersion}; this build understands v{CurrentFormatVersion}). " +
                "It has been opened, but anything newer than this build knows about may be missing or misread. Save over it with this build only if that's OK.");
        }

        MergeLegacyPerSubfolderPalettes(project);
        DropUnplaceableSpritePlacements(project);
        DropOffMapSpritePlacements(project);

        EnsureReservedBlankAssets(project);

        return project;
    }

    private static RemovedMetatileDto ToRemovedDto(RemovedMetatile removed)
    {
        var pixels = new byte[removed.Pixels.Length * sizeof(ushort)];
        Buffer.BlockCopy(removed.Pixels, 0, pixels, 0, pixels.Length);
        var cells = new byte[removed.Cells.Length * sizeof(int)];
        Buffer.BlockCopy(removed.Cells, 0, cells, 0, cells.Length);
        return new RemovedMetatileDto
        {
            MetatileId = removed.MetatileId, Name = removed.Name, Kind = removed.Kind, PixelSize = removed.PixelSize, Pixels = pixels, Cells = cells
        };
    }

    /// <summary>Deleted metatiles of one map. A broken record is skipped: it is only a hint, never worth failing the load.</summary>
    private static List<RemovedMetatile> ReadRemoved(MapDto map)
    {
        var result = new List<RemovedMetatile>();
        foreach (var dto in map.RemovedMetatiles ?? [])
        {
            if (dto.PixelSize != map.MetatileGridSize * 8 || dto.Pixels.Length != dto.PixelSize * dto.PixelSize * sizeof(ushort)) continue;
            var pixels = new ushort[dto.PixelSize * dto.PixelSize];
            Buffer.BlockCopy(dto.Pixels, 0, pixels, 0, dto.Pixels.Length);
            var cells = new int[dto.Cells.Length / sizeof(int)];
            Buffer.BlockCopy(dto.Cells, 0, cells, 0, cells.Length * sizeof(int));
            cells = cells.Where(c => c >= 0 && c < map.Width * map.Height).ToArray();
            if (cells.Length == 0) continue;
            result.Add(new RemovedMetatile
            {
                MetatileId = dto.MetatileId, Name = dto.Name, Kind = dto.Kind, PixelSize = dto.PixelSize, Pixels = pixels, Cells = cells
            });
        }
        return result;
    }

    /// <summary>
    /// An object definition's animations, from whichever shape the file was saved in. Current: an
    /// Animations list of frames of rows. Two earlier shapes are still read, because a project file is a
    /// format other people's files are already in (see the compatibility note in ObjectCellDtoJsonConverter):
    /// a bare Rows list with no frames above it, and before that a flat WidthCells x HeightCells rectangle
    /// of cells. Either folds into one animation named "main" holding one frame. Always returns at least one
    /// animation with one frame with one row, which every renderer and the editor rely on.
    /// </summary>
    private static List<ObjectAnimation> ReadObjectAnimations(MapObjectDefinitionDto dto)
    {
        if (dto.Animations is { Count: > 0 })
        {
            var animations = dto.Animations
                .Select(a => new ObjectAnimation
                {
                    Id = a.Id == Guid.Empty ? Guid.NewGuid() : a.Id,
                    Name = string.IsNullOrWhiteSpace(a.Name) ? ObjectAnimation.DefaultName : a.Name,
                    Frames = a.Frames.Count > 0
                        ? a.Frames
                            .Select(f => new ObjectFrame
                            {
                                DurationFrames = Math.Clamp(f.DurationFrames, 0, 255),
                                Rows = ReadObjectRows(f.Rows)
                            })
                            .Take(MapObjectDefinition.MaxFrames)
                            .ToList()
                        : [new ObjectFrame()]
                })
                .Take(MapObjectDefinition.MaxAnimations)
                .ToList();
            return animations;
        }

        return [new ObjectAnimation { Name = ObjectAnimation.DefaultName, Frames = [new ObjectFrame { Rows = ReadLegacyRows(dto) }] }];
    }

    /// <summary>Rows from their own dto list, guarding every row against being empty.</summary>
    private static List<ObjectRow> ReadObjectRows(List<ObjectRowDto> rows)
    {
        if (rows.Count == 0) return [new ObjectRow()];

        return rows
            .Select(r => new ObjectRow
            {
                Cells = r.Cells.Count > 0 ? r.Cells.ToList() : [null],
                OffsetX = Conversion.ObjectDefinitionService.ClampOffset(r.OffsetX),
                OffsetY = Conversion.ObjectDefinitionService.ClampOffset(r.OffsetY)
            })
            .Take(MapObjectDefinition.MaxRows)
            .ToList();
    }

    /// <summary>The two pre-animation shapes: a bare Rows list, or the even older flat cell rectangle.</summary>
    private static List<ObjectRow> ReadLegacyRows(MapObjectDefinitionDto dto)
    {
        if (dto.Rows is { Count: > 0 }) return ReadObjectRows(dto.Rows);

        var width = Math.Clamp(dto.WidthCells, 1, MapObjectDefinition.MaxCellsPerRow);
        var height = Math.Clamp(dto.HeightCells, 1, MapObjectDefinition.MaxRows);
        var cells = dto.Cells ?? [];
        var rows = new List<ObjectRow>(height);

        for (var row = 0; row < height; row++)
        {
            var rowCells = new List<Guid?>(width);
            var offsetX = 0;
            var offsetY = 0;
            for (var col = 0; col < width; col++)
            {
                var index = row * width + col;
                // Null-coalesced as well as handled in the converter: a load that throws takes the whole
                // project down, so an empty cell is read as an empty cell however it got into the file.
                var cell = (index < cells.Count ? cells[index] : null) ?? new ObjectCellDto();
                rowCells.Add(cell.SpriteAssetId);
                if (col == 0)
                {
                    offsetX = Conversion.ObjectDefinitionService.ClampOffset(cell.OffsetX);
                    offsetY = Conversion.ObjectDefinitionService.ClampOffset(cell.OffsetY);
                }
            }
            rows.Add(new ObjectRow { Cells = rowCells, OffsetX = offsetX, OffsetY = offsetY });
        }

        return rows;
    }

    /// <summary>
    /// Sub-folder sprites are a separate "bank" the object/placement system can't address by default; an
    /// earlier build still let them be dropped onto a map. Any such placement exports a meaningless
    /// spriteIndex unless <see cref="AppSettings.SubfolderAssetsInEditor"/> is on, so remove them on load
    /// when that setting is off (legacy-fix pass) and note it. Sprite4Bpp/Sprite8Bpp sub-folder sprites are
    /// exempt (see the matching exemption in <see cref="Export.MapExporter.BuildObjectRecords"/>), always
    /// exportable regardless of that setting, so never dropped here either.
    /// </summary>
    private static void DropUnplaceableSpritePlacements(ProjectState project)
    {
        if (AppSettingsStore.Load().SubfolderAssetsInEditor ?? false) return;
        var assetsById = project.Assets.ToDictionary(a => a.Id);
        var removed = 0;
        foreach (var map in project.Maps)
        {
            removed += map.SpriteLayer.RemoveAll(p =>
                assetsById.TryGetValue(p.SpriteAssetId, out var a) && a.FolderPath != a.Category.ToFolderPath() && !a.Category.IsSprite());
        }
        if (removed > 0)
        {
            project.LoadWarnings.Add(
                $"{removed} sprite placement(s) referenced a sub-folder sprite and were removed from their map(s). " +
                "Sub-folder sprites can't be placed on a map unless \"Allow sub-folder assets in map/metatile editor\" is on in Settings.");
        }
    }

    /// <summary>
    /// Legacy-fix pass for off-map objects: a build before the Resize fix only dropped a placement that a
    /// shrinking resize pushed to a NEGATIVE coordinate, so one cut away by the new right/bottom edge
    /// survived at a position outside the map. Such a placement is an invisible ghost (see
    /// <see cref="MapAsset.ContainsSpriteOrigin"/>): the Map Editor canvas can neither draw nor hit-test
    /// it, so it can't be selected or deleted by hand either, yet MapExporter still wrote it into
    /// objects.asm. Removes them (links pointing at one cleared, same no-dangling-link rule as deleting an
    /// object) and notes it, so an already-damaged project is repaired on open rather than only at its
    /// next resize. A no-op for any project whose placements are all on-map.
    /// </summary>
    private static void DropOffMapSpritePlacements(ProjectState project)
    {
        var removed = 0;
        foreach (var map in project.Maps)
        {
            var offMapIds = map.SpriteLayer
                .Where(p => !map.ContainsSpriteOrigin(p.X, p.Y))
                .Select(p => p.Id)
                .ToHashSet();
            if (offMapIds.Count == 0) continue;

            removed += map.SpriteLayer.RemoveAll(p => offMapIds.Contains(p.Id));
            foreach (var placement in map.SpriteLayer)
            {
                if (placement.LinkedPlacementId is { } linkId && offMapIds.Contains(linkId)) placement.LinkedPlacementId = null;
            }
        }
        if (removed > 0)
        {
            project.LoadWarnings.Add(
                $"{removed} object placement(s) sat outside their map's bounds (left behind by a resize in an older build) and were removed. " +
                "They were invisible in the Map Editor but were still being exported into objects.asm.");
        }
    }

    /// <summary>
    /// Format v1 -> v2 fixup. Before the shared-sub-folder-palette change, a Sprite8Bpp / Tile8Bpp project
    /// with user sub-folders saved one independent flat palette per sub-folder; v2 shares one palette across
    /// the whole category. This folds every stale per-sub-folder palette into the category-root palette,
    /// keeping the root's colours at their exact slot positions (so root assets need no remap) and appending
    /// each sub-folder's colours to the first free slots, then re-indexes every affected sub-folder asset's
    /// 8bpp pixel bytes to the merged slot positions. If the combined colour count won't fit one palette it
    /// records a warning and leaves that category alone (a re-quantize will rebuild it). A no-op for a v2
    /// project (its palette dict already holds only the category-root key) and for a category with no
    /// sub-folders.
    /// </summary>
    private static void MergeLegacyPerSubfolderPalettes(ProjectState project)
    {
        foreach (var category in new[] { AssetCategory.Sprite8Bpp, AssetCategory.Tile8Bpp })
        {
            var dict = project.FolderPalettesFor(category);
            var rootKey = category.ToFolderPath();
            var staleKeys = dict.Keys.Where(k => k != rootKey).ToList();
            if (staleKeys.Count == 0) continue;

            var capacity = category.FlatPaletteCapacity();
            dict.TryGetValue(rootKey, out var root);

            var distinct = new HashSet<NextColor>();
            if (root is not null)
                foreach (var c in root.Slots) if (c is { } rc) distinct.Add(rc);
            foreach (var k in staleKeys)
                foreach (var c in dict[k].Slots) if (c is { } sc) distinct.Add(sc);

            var needsTransparent = root?.TransparentIndex >= 0 || staleKeys.Any(k => dict[k].TransparentIndex >= 0);

            if (distinct.Count + (needsTransparent ? 1 : 0) > capacity)
            {
                project.LoadWarnings.Add(
                    $"{category}'s sub-folders together use more than {capacity} colours under the old per-sub-folder palette " +
                    "layout, so they can't be merged into one shared palette automatically. Re-quantize this category to rebuild it; " +
                    "its colours may look wrong until then.");
                continue;
            }

            var merged = new NextPalette(capacity, root?.TransparentIndex ?? -1);
            if (root is not null)
                for (var i = 0; i < Math.Min(capacity, root.Slots.Count); i++) merged.SetAt(i, root.Slots[i]);
            if (merged.TransparentIndex < 0 && needsTransparent) merged.EnsureTransparentIndexReserved();

            foreach (var staleKey in staleKeys)
            {
                var stale = dict[staleKey];
                var lut = new int[capacity];
                for (var oldIdx = 0; oldIdx < capacity; oldIdx++)
                {
                    if (oldIdx == stale.TransparentIndex)
                    {
                        lut[oldIdx] = merged.TransparentIndex >= 0 ? merged.TransparentIndex : oldIdx;
                        continue;
                    }
                    var color = oldIdx < stale.Slots.Count ? stale.Slots[oldIdx] : null;
                    lut[oldIdx] = color is { } c ? merged.TryAdd(c) : oldIdx;
                }

                foreach (var asset in project.Assets)
                {
                    if (asset.Category != category || asset.FolderPath != staleKey) continue;
                    var pixels = asset.PackedPixelData;
                    for (var p = 0; p < pixels.Length; p++)
                    {
                        int oldIdx = pixels[p];
                        if (oldIdx < capacity && lut[oldIdx] >= 0) pixels[p] = (byte)lut[oldIdx];
                    }
                }
            }

            dict.Clear();
            dict[rootKey] = merged;
            project.LoadWarnings.Add(
                $"{category}'s per-sub-folder palettes were merged into one shared palette to match this build's format. " +
                "Check the colours still look right, and re-quantize the category if not.");
        }
    }

    /// <summary>
    /// Backfills the reserved blank tile/metatile invariant (see <see cref="ReservedBlankAssetService"/>)
    /// for a project saved before this feature existed — every already-populated Tile4Bpp/Tile8Bpp
    /// category, every (Kind, GridSize) pair any existing metatile already uses, and every existing map
    /// (whose GridSize needs a blank regardless of whether any metatile of that GridSize exists yet).
    /// Also replaces any leftover legacy 0xFF "empty cell" byte (the sentinel this feature replaced) with
    /// the now-guaranteed blank metatile's SortIndex. A no-op, cheap idempotent check, for any project
    /// already saved under this feature — so it's safe (and simplest) to always run on every load rather
    /// than branching on the project's save-time format version.
    /// </summary>
    private static void EnsureReservedBlankAssets(ProjectState project)
    {
        const byte legacyEmptyCellSentinel = 0xFF;

        foreach (var category in new[] { AssetCategory.Tile4Bpp, AssetCategory.Tile8Bpp })
        {
            if (project.Assets.Any(a => a.Category == category))
            {
                ReservedBlankAssetService.EnsureBlankTile(project, category);
            }
        }

        foreach (var kind in Enum.GetValues<MetatileKind>())
        {
            foreach (var gridSize in project.Metatiles.Where(m => m.Kind == kind).Select(m => m.GridSize).Distinct().ToList())
            {
                ReservedBlankAssetService.EnsureBlankMetatile(project, kind, gridSize);
            }
        }

        foreach (var map in project.Maps)
        {
            var tilemapBlank = ReservedBlankAssetService.EnsureBlankMetatile(project, MetatileKind.FourBpp, map.MetatileGridSize);
            var tileLayer8BppBlank = ReservedBlankAssetService.EnsureBlankMetatile(project, MetatileKind.EightBpp, map.MetatileGridSize);
            ReplaceLegacyEmptyCells(map.TilemapLayer, legacyEmptyCellSentinel, (byte)tilemapBlank.SortIndex);
            ReplaceLegacyEmptyCells(map.TileLayer8Bpp, legacyEmptyCellSentinel, (byte)tileLayer8BppBlank.SortIndex);
        }
    }

    private static void ReplaceLegacyEmptyCells(MapGridLayer layer, byte legacySentinel, byte blankValue)
    {
        for (var i = 0; i < layer.MetatileIndices.Length; i++)
        {
            if (layer.MetatileIndices[i] == legacySentinel) layer.MetatileIndices[i] = blankValue;
        }
    }

    private static PaletteBankDto ToDto(PaletteBank bank) => new()
    {
        TransparentIndex = bank.TransparentIndex,
        Slots = bank.Slots.Select(slot => slot.Slots.Select(c => c is null ? null : NextColorDto.FromModel(c.Value)).ToArray()).ToList()
    };

    private static void RestoreBank(PaletteBank bank, PaletteBankDto dto) =>
        bank.RestoreSlots(dto.Slots.Select(s => (IReadOnlyList<NextColor?>)s.Select(c => c?.ToModel()).ToList()).ToList());

    private static FlatPaletteDto ToFlatDto(NextPalette palette) => new()
    {
        TransparentIndex = palette.TransparentIndex,
        Colors = palette.Slots.Select(c => c is null ? null : NextColorDto.FromModel(c.Value)).ToArray()
    };

    private static NextPalette FromFlatDto(FlatPaletteDto dto)
    {
        var palette = new NextPalette(dto.Colors.Length, dto.TransparentIndex);
        for (var i = 0; i < dto.Colors.Length; i++) palette.SetAt(i, dto.Colors[i]?.ToModel());
        return palette;
    }
}
