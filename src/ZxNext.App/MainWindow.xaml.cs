using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Microsoft.Win32;
using ZxNext.App.Rendering;
using ZxNext.App.ViewModels;
using ZxNext.App.Views;
using ZxNext.Core.Conversion;
using ZxNext.Core.Export;
using ZxNext.Core.Model;
using ZxNext.Core.Project;
using ZxNext.Core.Quantization;
using ZxNext.Core.Settings;

namespace ZxNext.App;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        _viewModel = viewModel;
        ProjectTreeViewControl.AssetDropRequested += OnAssetDropRequested;
        ProjectTreeViewControl.AssetReorderRequested += _viewModel.ReorderAsset;
        ProjectTreeViewControl.AssetMoveToFolderRequested += _viewModel.MoveAssetToFolder;
        ProjectTreeViewControl.RenameAssetRequested += OnRenameAssetRequested;
        ProjectTreeViewControl.ReQuantizeContextRequested += _viewModel.RequestReQuantizeById;
        ProjectTreeViewControl.ReQuantizeSelectedRequested += OnReQuantizeSelectedRequested;
        ProjectTreeViewControl.DeleteRequested += () => _viewModel.DeleteSelectedCommand.Execute(null);
        ProjectTreeViewControl.DeleteFolderRequested += _viewModel.DeleteFolder;
        ProjectTreeViewControl.ReQuantizeFolderRequested += OnReQuantizeFolderRequested;
        ProjectTreeViewControl.DeleteUnusedRequested += _viewModel.DeleteUnusedAssets;
        ProjectTreeViewControl.RemoveDuplicateTilesRequested += _viewModel.RemoveDuplicateTiles;
        ProjectTreeViewControl.SaveAtlasRequested += _viewModel.SaveAtlasPng;
        ProjectTreeViewControl.AnimationTargetRequested += OnAnimationTargetRequested;
        ProjectTreeViewControl.ReplaceImageRequested += OnReplaceImageRequested;
        ProjectTreeViewControl.ReplaceSpriteImagesRequested += OnReplaceSpriteImagesRequested;
        ProjectTreeViewControl.SetLockOnFolderRequested += _viewModel.SetLockOnFolder;
        ProjectTreeViewControl.SetAssetLockRequested += _viewModel.SetAssetLock;
        ProjectTreeViewControl.SetLockOnSelectionRequested += _viewModel.SetLockOnSelectedAssets;
        ProjectTreeViewControl.SetAssetPriorityRequested += _viewModel.SetAssetPriority;
        ProjectTreeViewControl.SetPriorityOnSelectionRequested += _viewModel.SetPriorityOnSelectedAssets;
        ProjectTreeViewControl.SetMapRepresentativeRequested += _viewModel.SetMapRepresentative;
        ProjectTreeViewControl.SetMapRepresentativeOnSelectionRequested += _viewModel.SetMapRepresentativeOnSelectedAssets;
        PixelEditorViewControl.PaintStrokeStarted += _viewModel.BeginPaintStroke;
        PixelEditorViewControl.PixelPainted += _viewModel.PaintPixel;
        PixelEditorViewControl.PaintStrokeEnded += _viewModel.EndPaintStroke;
        PixelEditorViewControl.PixelPicked += _viewModel.PickColorAt;
        ImageViewerViewControl.PixelPicked += _viewModel.PickColorAt;
        // A click on a source image previews it in the viewer; a click in the tree or the pixel editor brings the asset back.
        SourceImagesPanelViewControl.PreviewRequested += _viewModel.ShowSourceImagePreview;
        ProjectTreeViewControl.PreviewMouseLeftButtonDown += (_, _) => _viewModel.RestoreAssetPreview();
        PixelEditorViewControl.PreviewMouseLeftButtonDown += (_, _) => _viewModel.RestoreAssetPreview();
        _viewModel.PaletteStrip.SwatchDoubleClicked += OnPaletteSwatchDoubleClicked;
        _viewModel.ReQuantizeRequested += OnReQuantizeRequested;
        _viewModel.HelpRequested += OnHelpRequested;
        _viewModel.MetatileGridSizeNeeded += OnMetatileGridSizeNeeded;

        // F1 is intercepted at the raw Win32 message level (WM_KEYDOWN), not through any WPF routed-event
        // or command mechanism. Two prior attempts (a plain <KeyBinding Key="F1">, then a CommandBinding
        // for the built-in ApplicationCommands.Help) both still depend on SOME element having actual WPF
        // keyboard focus for the event/command to route through at all — several of this window's own
        // child controls (Pixel Editor's paint canvas, Image Viewer, Palette Strip) never end up holding
        // real keyboard focus after being clicked, so nothing was there to route through. An HwndSource
        // hook fires on any keystroke reaching this window's native handle, independent of WPF focus state
        // entirely — the one mechanism that can't have this problem.
        SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(this) is HwndSource hwndSource) hwndSource.AddHook(WndProc);
        };

        RestoreWindowGeometry();
    }

    private const int WM_KEYDOWN = 0x0100;
    private const int VK_F1 = 0x70;

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_KEYDOWN && wParam.ToInt32() == VK_F1)
        {
            if (_viewModel.ShowHelpCommand.CanExecute(null)) _viewModel.ShowHelpCommand.Execute(null);
            handled = true;
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// Non-modal by deliberate exception to this app's otherwise-universal "every window is modal" rule
    /// (see the Map/Metatile Editor design decisions) — Help is pure reference content with no result to
    /// hand back and no owner-window state to keep in sync, so there's no Closing-semantics/enable-disable
    /// machinery to invent, and the whole point is to be able to leave it open while working elsewhere.
    /// Re-invoking (F1 again, or the menu item again) brings the existing window forward instead of
    /// opening a second copy.
    /// </summary>
    private HelpWindow? _helpWindow;

    private void OnHelpRequested()
    {
        if (_helpWindow is not null)
        {
            _helpWindow.Activate();
            return;
        }

        _helpWindow = new HelpWindow { Owner = this };
        _helpWindow.Closed += (_, _) => _helpWindow = null;
        _helpWindow.Show();
    }

    /// <summary>
    /// Fires once, right after a project finishes loading, only for a legacy .zxngc saved before
    /// <see cref="ProjectState.MetatileGridSize"/> was asked up front in the New Project dialog. Resolves
    /// it immediately instead of lazily deferring to whichever feature (Metatile Editor, New Map, Atlas
    /// Slicer) the user happens to touch first.
    /// </summary>
    private void OnMetatileGridSizeNeeded()
    {
        if (MetatileGridSizeWindow.EnsureChosen(_viewModel.Project, this)) _viewModel.HasUnsavedChanges = true;
    }

    /// <summary>
    /// Called once at startup only when there's no recent project to auto-reopen (a genuine first run,
    /// or every recent entry turned out to be dead). Without this, the bare in-memory ProjectState the
    /// window starts with has no file location and no MetatileGridSize, but nothing stops the user from
    /// importing/slicing into it anyway — only to find the Metatile Editor silently locks the project to
    /// a default 2x2 the moment the first metatile is created, or the Map Editor's New Map refuses to work
    /// at all with a "close and reopen" message that's a dead end for a project that was never saved.
    /// Loops the New/Open Project dialogs (both modal to this window, so nothing here is usable meanwhile)
    /// until a real project exists; the only way out without one is closing the app.
    /// </summary>
    public async void EnsureProjectOnFirstRun()
    {
        while (_viewModel.CurrentProjectPath is null)
        {
            var vm = new NewProjectViewModel();
            var dialog = new NewProjectWindow { DataContext = vm, Owner = this };
            if (dialog.ShowDialog() == true)
            {
                _viewModel.CreateNewProject(vm.FullPath, vm.MetatileGridSize);
                SaveLastProjectDirectory(vm.ParentFolder);
                return;
            }

            var choice = MessageBox.Show(
                "ZxNext Studio needs a project to work with.\n\nYes = open an existing .zxngc project\nNo = back to New Project\nCancel = exit",
                "Project Required", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

            if (choice == MessageBoxResult.Cancel)
            {
                Application.Current.Shutdown();
                return;
            }

            if (choice == MessageBoxResult.Yes)
            {
                var settings = AppSettingsStore.Load();
                var openDialog = new OpenFileDialog
                {
                    Title = "Open project",
                    Filter = $"ZX Next Project (*{ProjectService.FileExtension})|*{ProjectService.FileExtension}",
                    InitialDirectory = settings.LastProjectDirectory ?? ""
                };
                if (openDialog.ShowDialog() == true)
                {
                    await _viewModel.LoadProjectFromAsync(openDialog.FileName);
                    if (_viewModel.CurrentProjectPath is not null) SaveLastProjectDirectory(Path.GetDirectoryName(openDialog.FileName));
                }
            }
            // choice == No: loop back around to the New Project dialog
        }
    }

    /// <summary>Applies the saved window size/position, falling back to the XAML defaults if nothing was saved yet or the saved bounds no longer fit any screen.</summary>
    private void RestoreWindowGeometry()
    {
        var settings = AppSettingsStore.Load();
        if (settings.WindowWidth is { } w && settings.WindowHeight is { } h)
        {
            Width = w;
            Height = h;
        }

        if (settings.WindowLeft is { } left && settings.WindowTop is { } top)
        {
            var visible = SystemParameters.VirtualScreenWidth > 0 &&
                          left + Width > SystemParameters.VirtualScreenLeft &&
                          left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth &&
                          top + 50 > SystemParameters.VirtualScreenTop &&
                          top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight;
            if (visible)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = left;
                Top = top;
            }
        }

        if (settings.WindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void OnPaletteSwatchDoubleClicked(int index)
    {
        var palette = _viewModel.PaletteStrip.CurrentPalette;
        if (palette is null) return;
        if (index == palette.TransparentIndex)
        {
            _viewModel.PixelEditor.StatusText = "That slot is the transparent index — it has no colour to edit.";
            return;
        }

        var pickerVm = new NextColorPickerViewModel(palette.Slots[index]);
        var dialog = new NextColorPickerWindow { DataContext = pickerVm, Owner = this };
        if (dialog.ShowDialog() == true && pickerVm.SelectedColor is { } chosen)
        {
            _viewModel.SetPaletteColor(index, chosen);
        }
    }

    private async void OnAssetDropRequested(SourceImageViewModel source, AssetCategory category, string folderPath)
    {
        var decoded = _viewModel.DecodeSource(source);
        var (cellWidth, cellHeight) = category.CellSize();

        if (decoded.Width == cellWidth && decoded.Height == cellHeight)
        {
            var outcome = _viewModel.ImportIntoCategory(source, category, folderPath);
            if (!outcome.Success && IsPaletteFullReason(outcome.Reason))
            {
                await HandlePaletteOverflowAsync(outcome.Error ?? "Palette overflow.", category,
                    maxColors => _viewModel.ImportIntoCategory(source, category, folderPath, maxColors));
            }
            return;
        }

        if (category.IsLayer2())
        {
            var layer2Preview = RawBitmapRenderer.FromRgba32(decoded.Width, decoded.Height, decoded.Rgba32);
            var placementVm = new Layer2PlacementViewModel(layer2Preview, decoded.Width, decoded.Height, cellWidth, cellHeight);
            var placementDialog = new Layer2PlacementWindow { DataContext = placementVm, Owner = this };
            if (placementDialog.ShowDialog() == true)
            {
                var placedRgba = placementVm.BuildPlacedRgba(decoded.Rgba32);
                var outcome = _viewModel.ImportLayer2Placement(source, category, folderPath, placedRgba, placementVm.ResultWidth, placementVm.ResultHeight,
                    placementVm.OffsetLeft, placementVm.OffsetTop, placementVm.CopyWidth, placementVm.CopyHeight);
                if (!outcome.Success && IsPaletteFullReason(outcome.Reason))
                {
                    // Layer2_640x256x4 only has 15 usable colours — real art almost always needs
                    // reducing to fit, unlike the 256-colour 8bpp modes where this is rare.
                    await HandlePaletteOverflowAsync(outcome.Error ?? "Palette full.", category,
                        maxColors => _viewModel.ImportLayer2Placement(source, category, folderPath, placedRgba, placementVm.ResultWidth, placementVm.ResultHeight,
                            placementVm.OffsetLeft, placementVm.OffsetTop, placementVm.CopyWidth, placementVm.CopyHeight, maxColors));
                }
            }
            return;
        }

        var preview = RawBitmapRenderer.FromRgba32(decoded.Width, decoded.Height, decoded.Rgba32);
        var slicerVm = new AtlasSlicerViewModel(preview, decoded.Width, decoded.Height, cellWidth, cellHeight,
            _viewModel.Project, category, decoded.Rgba32, folderPath);
        var dialog = new AtlasSlicerWindow { DataContext = slicerVm, Owner = this };

        if (dialog.ShowDialog() == true)
        {
            if (slicerVm.IsFrameMode)
            {
                await _viewModel.ImportSlicedAsFramesAsync(source, folderPath, slicerVm.BuildParameters(), slicerVm.FrameColumns, slicerVm.FrameRows, slicerVm.SkipDuplicateCells, slicerVm.IncludedUnits);
            }
            else if (slicerVm.SliceIntoMetatileBlocks && slicerVm.ResolvedGridSize is { } gridSize)
            {
                await _viewModel.ImportSlicedAsMetatilesAsync(source, category, folderPath, slicerVm.BuildParameters(), gridSize, slicerVm.SkipDuplicateCells, slicerVm.IncludedUnits);
            }
            else
            {
                var placeTransparentFirst = slicerVm.CanOfferTransparentTileFirst && slicerVm.PlaceTransparentTileFirst;
                await _viewModel.ImportSlicedAsync(source, category, folderPath, slicerVm.BuildParameters(), slicerVm.SkipDuplicateCells, placeTransparentFirst, slicerVm.IncludedUnits);
            }
        }
    }

    private void OnRenameAssetRequested(Guid assetId)
    {
        var node = _viewModel.Tree.FindLeafNode(assetId);
        if (node is null) return;

        var dialog = new RenameAssetWindow(node.Name, candidate => _viewModel.IsAssetNameTaken(assetId, candidate)) { Owner = this };
        if (dialog.ShowDialog() == true)
        {
            _viewModel.RenameAsset(assetId, dialog.NewName);
        }
    }

    private async void OnReQuantizeRequested(Guid assetId, DitherMode currentMode, StretchMode currentStretch, AssetCategory category)
    {
        var vm = new ReQuantizeViewModel(currentMode, currentStretch, category.Is4BitPerPixel());
        var dialog = new ReQuantizeWindow { DataContext = vm, Owner = this };
        if (dialog.ShowDialog() != true) return;

        var outcome = _viewModel.ReQuantizeAsset(assetId, vm.SelectedDitherMode, vm.SelectedStretchMode, null);
        if (!outcome.Success && IsPaletteFullReason(outcome.Reason))
        {
            await HandlePaletteOverflowAsync(outcome.Error ?? "Palette overflow.", outcome.Category,
                maxColors => _viewModel.ReQuantizeAsset(assetId, vm.SelectedDitherMode, vm.SelectedStretchMode, maxColors));
        }
    }

    /// <summary>
    /// "Replace image...": gives one existing tile/sprite/Layer2 asset a new picture, from a source image
    /// in the project, without the asset itself changing (same name, same export index, everything placed
    /// with it keeps working) — see <see cref="MainViewModel.ReplaceAssetImage"/>. The dialog picks the
    /// source and the region; a tile/sprite snaps to whole cells of that source, a Layer2 image is placed
    /// freely against its canvas, which is the same distinction the IMPORT paths make (atlas slicer grid
    /// vs Layer2 placement).
    /// </summary>
    private async void OnReplaceImageRequested(Guid assetId)
    {
        if (_viewModel.Project.Assets.FirstOrDefault(a => a.Id == assetId) is not { } asset) return;

        var vm = new ReplaceImageViewModel(_viewModel.SourceImages, asset.Name, asset.Width, asset.Height,
            snapToGrid: !asset.Category.IsLayer2(), preselectSourceId: asset.SourceImageId);
        var dialog = new ReplaceImageWindow { DataContext = vm, Owner = this };
        if (dialog.ShowDialog() != true || vm.SelectedSource is null) return;

        // Read the placement out BEFORE the first attempt: a palette-overflow retry must repeat the exact
        // same region, and the dialog's view model is gone as far as the user is concerned.
        var sourceId = vm.SelectedSource.Model.Id;
        var offsetLeft = vm.OffsetLeft;
        var offsetTop = vm.OffsetTop;
        var copyWidth = vm.CopyWidth;
        var copyHeight = vm.CopyHeight;

        var outcome = _viewModel.ReplaceAssetImage(assetId, sourceId, offsetLeft, offsetTop, copyWidth, copyHeight);
        if (!outcome.Success && IsPaletteFullReason(outcome.Reason))
        {
            await HandlePaletteOverflowAsync(outcome.Error ?? "Palette overflow.", outcome.Category,
                maxColors => _viewModel.ReplaceAssetImage(assetId, sourceId, offsetLeft, offsetTop, copyWidth, copyHeight, maxColors));
        }
    }

    /// <summary>"Replace images of several..." on sprites. In: the sprites to offer, the one to start on.</summary>
    private void OnReplaceSpriteImagesRequested(List<Guid> assetIds, Guid? firstId)
    {
        var sprites = _viewModel.Project.Assets.Where(a => a.Category.IsSprite() && assetIds.Contains(a.Id)).OrderBy(a => a.SortIndex).ToList();
        if (sprites.Count == 0 || sprites.Any(s => s.Category != sprites[0].Category)) return;

        var vm = new ReplaceImagesViewModel(_viewModel.Project, _viewModel.SourceImages, sprites, id => _viewModel.DecodeProjectSource(id)?.Decoded);
        var window = new ReplaceImagesWindow { DataContext = vm, Owner = this };
        if (vm.Pairs.FirstOrDefault(p => p.Sprite?.Id == firstId) is { } pair) window.SelectPair(pair);
        if (window.ShowDialog() != true) return;

        var error = _viewModel.ReplaceSpriteImages(vm.BuildSpritePictures(), vm.Settings.MaxColors);
        if (error is not null) MessageBox.Show(this, error, "Replace images", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>
    /// Says which tiles a Tile4Bpp sub-folder's animation frames overwrite at runtime, or clears that
    /// setting: the whole configuration of a tilemap tile animation, see ZxNext.Core.Model.TileAnimation.
    /// </summary>
    private void OnAnimationTargetRequested(TreeNodeViewModel node)
    {
        if (node.FolderPath is not { } folderPath) return;

        var dialog = new TileAnimationTargetWindow(_viewModel.Project, folderPath) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        if (dialog.Cleared) _viewModel.ClearTileAnimationTarget(folderPath);
        else if (dialog.ChosenMetatile is { } metatile) _viewModel.SetTileAnimationTarget(folderPath, metatile);
        else if (dialog.ChosenTile is { } tile) _viewModel.SetTileAnimationTarget(folderPath, tile);
    }

    /// <summary>
    /// Bulk-re-quantizes every tile/sprite in ONE folder with a freshly chosen dithering mode —
    /// scoped to that folder alone, unlike the old per-source-image dithering combo (removed) which
    /// used to cascade to every folder the same image happened to be dropped into.
    /// </summary>
    private async void OnReQuantizeFolderRequested(TreeNodeViewModel node)
    {
        if (node.Category is not { } category || node.FolderPath is not { } folderPath) return;

        var vm = new ReQuantizeViewModel(DitherMode.None, StretchMode.Off, category.Is4BitPerPixel(),
            $"Re-converts every tile/sprite currently in \"{node.Name}\" from its original source region — other folders (even ones sharing the same source image) are left untouched.");
        var dialog = new ReQuantizeWindow { DataContext = vm, Owner = this, Title = $"Re-quantize folder: {node.Name}" };
        if (dialog.ShowDialog() != true) return;

        var overflowed = await _viewModel.ReQuantizeFolderAsync(category, folderPath, vm.SelectedDitherMode, vm.SelectedStretchMode);
        await ResolveOverflowedAsync(overflowed, vm.SelectedDitherMode, vm.SelectedStretchMode);
    }

    /// <summary>
    /// Bulk-re-quantizes an explicit set of tiles/sprites — the tree's "Re-quantize N selected..."
    /// context menu item, which only enables when every selected leaf shares one category (enforced
    /// in ProjectTreeView's ContextMenuOpening handler, so <see cref="MainViewModel.ReQuantizeSelectedAsync"/>
    /// can safely assume a single category here).
    /// </summary>
    private async void OnReQuantizeSelectedRequested(List<Guid> assetIds)
    {
        var sixteenColour = _viewModel.Project.Assets.FirstOrDefault(a => assetIds.Contains(a.Id))?.Category.Is4BitPerPixel() ?? false;
        var vm = new ReQuantizeViewModel(DitherMode.None, StretchMode.Off, sixteenColour,
            $"Re-converts {assetIds.Count} selected tile(s)/sprite(s) from their original source regions.");
        var dialog = new ReQuantizeWindow { DataContext = vm, Owner = this, Title = $"Re-quantize {assetIds.Count} selected" };
        if (dialog.ShowDialog() != true) return;

        var overflowed = await _viewModel.ReQuantizeSelectedAsync(assetIds, vm.SelectedDitherMode, vm.SelectedStretchMode);
        await ResolveOverflowedAsync(overflowed, vm.SelectedDitherMode, vm.SelectedStretchMode);
    }

    /// <summary>
    /// In: assets a batch re-quantize left unchanged because their new colours did not fit. Each goes
    /// through the single-asset path: a plain retry (an earlier one may have made room), then the same
    /// bank repack and Palette Overflow dialog a single re-quantize gets.
    /// </summary>
    private async Task ResolveOverflowedAsync(IReadOnlyList<Guid> assetIds, DitherMode dither, StretchMode stretch)
    {
        foreach (var assetId in assetIds)
        {
            var outcome = _viewModel.ReQuantizeAsset(assetId, dither, stretch, null);
            if (outcome.Success || !IsPaletteFullReason(outcome.Reason)) continue;

            await HandlePaletteOverflowAsync(outcome.Error ?? "Palette overflow.", outcome.Category,
                maxColors => _viewModel.ReQuantizeAsset(assetId, dither, stretch, maxColors));
        }
    }

    /// <summary>True for either "the 4bpp bank slot is full" or "the flat folder palette is full" — both get the same reduce-and-retry remediation dialog.</summary>
    private static bool IsPaletteFullReason(ImportFailureReason reason) =>
        reason is ImportFailureReason.PaletteOverflow or ImportFailureReason.FlatPaletteFull;

    /// <summary>Shown whenever an import/re-quantize can't fit into its palette — lets the user reduce just this tile's colours, or (4bpp bank categories, and shared-palette Sprite8Bpp/Tile8Bpp) rebuild the whole category's palette from scratch at a lower colour cap. For a 4bpp bank it first repacks the bank tightly and retries automatically, since 16 slots is a tight budget.</summary>
    private async Task HandlePaletteOverflowAsync(string message, AssetCategory category, Func<int, ImportOutcome> retryWithMaxColors)
    {
        var maxUsableColors = category.UsesPaletteBank() ? PaletteBank.SlotUsableColors : category.FlatPaletteCapacity() - 1;

        // 4bpp only has 16 palette slots. Before bothering the user, repack the whole bank as tightly as
        // possible (colours don't change, only which slot each sprite reads from) and retry the import.
        if (category.UsesPaletteBank())
        {
            await _viewModel.TryOptimizeBankToMakeRoomAsync(category);
            var retried = retryWithMaxColors(maxUsableColors);
            if (retried.Success) return;
            message = retried.Error ?? message;
        }

        var vm = new PaletteOverflowViewModel(message, maxUsableColors, showReQuantizeCategoryOption: category.UsesPaletteBank() || category.SharesPaletteAcrossFolders());
        var dialog = new PaletteOverflowWindow { DataContext = vm, Owner = this };
        if (dialog.ShowDialog() != true) return;

        switch (dialog.Choice)
        {
            case OverflowChoice.ReduceThisTile:
                var outcome = retryWithMaxColors(vm.MaxColors);
                if (!outcome.Success)
                {
                    MessageBox.Show($"Still couldn't place it: {outcome.Error}", "Palette Overflow", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                break;
            case OverflowChoice.ReQuantizeCategory:
                await _viewModel.ReQuantizeCategoryAsync(category, vm.MaxColors);
                break;
        }
    }

    private void NewProject_OnClick(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.ConfirmDiscardUnsavedChanges()) return;

        var vm = new NewProjectViewModel();
        var dialog = new NewProjectWindow { DataContext = vm, Owner = this };
        if (dialog.ShowDialog() == true)
        {
            _viewModel.CreateNewProject(vm.FullPath, vm.MetatileGridSize);
            SaveLastProjectDirectory(vm.ParentFolder);
        }
    }

    private async void OpenProject_OnClick(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.ConfirmDiscardUnsavedChanges()) return;

        var settings = AppSettingsStore.Load();
        var dialog = new OpenFileDialog
        {
            Title = "Open project",
            Filter = $"ZX Next Project (*{ProjectService.FileExtension})|*{ProjectService.FileExtension}",
            InitialDirectory = settings.LastProjectDirectory ?? ""
        };
        if (dialog.ShowDialog() == true)
        {
            await _viewModel.LoadProjectFromAsync(dialog.FileName);
            SaveLastProjectDirectory(System.IO.Path.GetDirectoryName(dialog.FileName));
        }
    }

    private async void SaveProjectAs_OnClick(object sender, RoutedEventArgs e)
    {
        var vm = new NewProjectViewModel(createSubfolder: false);
        var dialog = new NewProjectWindow { DataContext = vm, Owner = this, Title = "Save Project As" };
        if (dialog.ShowDialog() == true)
        {
            await _viewModel.SaveToAsync(vm.FullPath);
            SaveLastProjectDirectory(vm.ParentFolder);
        }
    }

    private static void SaveLastProjectDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        var settings = AppSettingsStore.Load();
        settings.LastProjectDirectory = directory;
        AppSettingsStore.Save(settings);
    }

    /// <summary>Out: the export plan, computed behind the busy window; null after showing why it can't be made.</summary>
    private async Task<List<FolderExportResult>?> PrepareExportAsync(Func<string, ExportChunkSize> chunkSizeForRow, Func<string, PixelExportOrder>? pixelOrderForRow = null)
    {
        try
        {
            return await _viewModel.PreviewExportAsync(chunkSizeForRow, pixelOrderForRow);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Export failed: {ex.Message}", "Export for Next", MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }
    }

    private async void Export_OnClick(object sender, RoutedEventArgs e)
    {
        if (await PrepareExportAsync(_ => ExportChunkSize.EightKb) is not { } initialResults) return;
        if (initialResults.Count == 0)
        {
            MessageBox.Show(
                "Nothing to export yet — import and convert some tiles/sprites first.",
                "Export for Next", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var vm = new ExportViewModel(initialResults, _viewModel.RecomputeExportRow, _viewModel.GetUntypedObjects())
        {
            OutputDirectory = _viewModel.Project.ExportDirectory ?? ""
        };
        var dialog = new ExportWindow { DataContext = vm, Owner = this };
        if (dialog.ShowDialog() != true) return;

        // Regenerate the FINAL plan using whatever chunk size the user ended up choosing per row —
        // the dialog only ever showed a live preview per-row, never mutated initialResults itself —
        // then drop whichever rows the user unchecked (CanExport already guarantees at least one stays).
        var includedRowKeys = new HashSet<string>(vm.IncludedRowKeys);
        if (await PrepareExportAsync(vm.ChunkSizeForRow, vm.PixelOrderForRow) is not { } plan) return;
        var results = plan
            .Where(r => includedRowKeys.Contains(r.RowKey))
            .ToList();

        var exportSubfolders = AppSettingsStore.Load().ExportSubfolders ?? false;
        var existing = ExportService.ListOutputFileNames(results, exportSubfolders)
            .Where(name => File.Exists(Path.Combine(vm.OutputDirectory, name)))
            .ToList();
        if (existing.Count > 0)
        {
            var preview = string.Join("\n", existing.Take(10));
            if (existing.Count > 10) preview += $"\n...and {existing.Count - 10} more.";
            var overwrite = MessageBox.Show(
                $"{existing.Count} file(s) already exist in this folder and will be overwritten:\n\n{preview}\n\nContinue?",
                "Overwrite existing files?", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (overwrite != MessageBoxResult.Yes) return;
        }

        try
        {
            await _viewModel.WriteExportAsync(results, vm.OutputDirectory);
            if (_viewModel.Project.ExportDirectory != vm.OutputDirectory)
            {
                _viewModel.Project.ExportDirectory = vm.OutputDirectory;
                _viewModel.HasUnsavedChanges = true; // the folder is saved in the project file
            }
            MessageBox.Show(
                $"Exported {results.Count} folder(s) to:\n{vm.OutputDirectory}",
                "Export complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Export failed: {ex.Message}", "Export for Next", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// Every project has <see cref="ProjectState.MetatileGridSize"/> locked by now — chosen up front in
    /// the New Project dialog, or (for a legacy .zxngc that predates that) resolved once right after
    /// loading, by <see cref="OnMetatileGridSizeNeeded"/>. If the user cancelled that legacy prompt it can
    /// still be null here; nothing left to do about that at this point, the editor just opens with an
    /// empty (and, since nothing can be created without a size, permanently empty) palette.
    /// </summary>
    private void Settings_OnClick(object sender, RoutedEventArgs e)
    {
        var wasSubfolderAssetsInEditor = AppSettingsStore.Load().SubfolderAssetsInEditor ?? false;
        var wasExportAllMetatiles = _viewModel.Project.ExportAllMetatiles;
        var vm = new SettingsViewModel(_viewModel.Project);
        var dialog = new SettingsWindow { DataContext = vm, Owner = this };
        if (dialog.ShowDialog() != true) return;
        if (_viewModel.Project.ExportAllMetatiles != wasExportAllMetatiles) _viewModel.HasUnsavedChanges = true;
        var nowSubfolderAssetsInEditor = AppSettingsStore.Load().SubfolderAssetsInEditor ?? false;
        if (wasSubfolderAssetsInEditor && !nowSubfolderAssetsInEditor)
            DropSubfolderTileCells(_viewModel.Project);
    }

    /// <summary>
    /// The sub-folder setting was turned off: metatile cells showing a Tile8Bpp sub-folder tile become blank,
    /// after asking. On No the setting goes back on. Sprites on maps stay: sub-folder sprites always export.
    /// </summary>
    private void DropSubfolderTileCells(ProjectState project)
    {
        var rootPath = AssetCategory.Tile8Bpp.ToFolderPath();
        if (project.Assets.FirstOrDefault(a => a.Category == AssetCategory.Tile8Bpp && a.IsReservedBlank) is not { } blank) return;

        var subfolderTiles = project.Assets.Where(a => a.Category == AssetCategory.Tile8Bpp && a.FolderPath != rootPath).Select(a => a.Id).ToHashSet();
        var affected = project.Metatiles
            .Where(m => m.Kind == MetatileKind.EightBpp && m.Cells.Any(c => subfolderTiles.Contains(c.TileAssetId)))
            .ToList();
        if (affected.Count == 0) return;

        var cells = affected.SelectMany(m => m.Cells).Where(c => subfolderTiles.Contains(c.TileAssetId)).ToList();
        var answer = ScrollableMessageWindow.Show(
            $"\"Allow sub-folder assets in map/metatile editor\" is off now, but {cells.Count} cell(s) of {affected.Count} metatile(s) show tiles from sub-folders: " +
            $"{string.Join(", ", affected.Select(m => m.Name))}.\n\nMake those cells blank? This cannot be undone. No turns the setting back on and changes nothing.",
            "Sub-folder tiles in metatiles", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            var settings = AppSettingsStore.Load();
            settings.SubfolderAssetsInEditor = true;
            AppSettingsStore.Save(settings);
            return;
        }

        foreach (var cell in cells) cell.TileAssetId = blank.Id;
        _viewModel.HasUnsavedChanges = true;
    }

    private void MetatileEditor_OnClick(object sender, RoutedEventArgs e)
    {
        var vm = new MetatileEditorViewModel(_viewModel.Project);
        var dialog = new MetatileEditorWindow { DataContext = vm, Owner = this };
        // "Replace image..." on a metatile imports tiles and touches the Project Tree, neither of which
        // the Metatile Editor owns, so it asks for it and this window does the work.
        vm.ReplaceImageRequested += metatile => ReplaceMetatileImage(metatile, vm, dialog);
        vm.TilesChanged += _viewModel.SyncMapEditorTiles;
        vm.ReplaceImagesRequested += (metatiles, first) => ReplaceMetatileImages(metatiles, first, vm, dialog);
        dialog.ShowDialog();
        if (vm.HasChanges) _viewModel.HasUnsavedChanges = true;
        // Creating the very first metatile of some Kind+GridSize can silently auto-create that Kind's
        // reserved blank TILE too (if this project never had one) — the Metatile Editor's own list
        // refreshes itself from the project directly, but the main tree does not, on its own.
        _viewModel.SyncReservedBlankAssetNodes();
        // A GridSize=1 project's "delete metatile" can delete the underlying TILE instead (see
        // MetatileEditorViewModel.DeleteUnderlyingTile) — this window has no tree of its own to drop the
        // node from, so it's removed here once the dialog closes.
        _viewModel.SyncDeletedAssetNodes(vm.DeletedTileAssetIds);
        // ...and the same window's GridSize=1 "rename a metatile, rename its tile too" path (see
        // MetatileEditorViewModel.RenameMetatile) leaves the tree showing the old tile name until this.
        _viewModel.SyncRenamedAssetNodes(vm.RenamedTileAssetIds);
    }

    /// <summary>
    /// "Replace image..." for a whole metatile: picks a source region the size of the metatile's footprint
    /// with the same dialog a single tile uses, spells out what the replacement will do to the cells'
    /// TILES (which is where the real surprises live: a tile shared by two cells, a currently blank cell,
    /// mirror/rotate flags, and other metatiles built from the same tiles), and then applies it. The
    /// metatile itself keeps its name, its export index and every placement on every map.
    /// </summary>
    private async void ReplaceMetatileImage(Metatile metatile, MetatileEditorViewModel editorVm, Window owner)
    {
        var (footprintWidth, footprintHeight) = MetatileImageReplacer.FootprintOf(metatile);

        // Open on the source image this metatile's own tiles came from: redrawing a platform usually means
        // another region of the same sheet.
        var currentSourceId = metatile.Cells
            .Select(cell => _viewModel.Project.Assets.FirstOrDefault(a => a.Id == cell.TileAssetId))
            .FirstOrDefault(a => a is { IsReservedBlank: false })?.SourceImageId;

        var pickerVm = new ReplaceImageViewModel(_viewModel.SourceImages, metatile.Name, footprintWidth, footprintHeight,
            snapToGrid: true, preselectSourceId: currentSourceId);
        var picker = new ReplaceImageWindow { DataContext = pickerVm, Owner = owner, Title = $"Replace Image: {metatile.Name}" };
        if (picker.ShowDialog() != true || pickerVm.SelectedSource is null) return;

        var sourceId = pickerVm.SelectedSource.Model.Id;
        var offsetLeft = pickerVm.OffsetLeft;
        var offsetTop = pickerVm.OffsetTop;

        if (_viewModel.DecodeProjectSource(sourceId) is not { } decodedSource) return;
        var (source, decoded) = decodedSource;
        var plan = MetatileImageReplacer.Plan(_viewModel.Project, metatile, decoded.Rgba32, decoded.Width, decoded.Height, offsetLeft, offsetTop);

        var lines = new List<string>
        {
            $"Give '{metatile.Name}' the {plan.FootprintWidth}x{plan.FootprintHeight} picture at {offsetLeft},{offsetTop} in \"{source.FileName}\"?",
            "",
            $"{plan.TilesReplacedInPlace} tile(s) get new pixels and keep their name and export index."
        };
        if (plan.NewTilesForSharedCells > 0)
        {
            lines.Add($"{plan.NewTilesForSharedCells} new tile(s) will be created: those cells share one tile with an earlier cell, which cannot show two different pictures. New tiles are added at the end, so no existing tile's export index moves.");
        }
        if (plan.NewTilesForBlankCells > 0)
        {
            lines.Add($"{plan.NewTilesForBlankCells} new tile(s) will be created for cell(s) that are currently blank (the project's blank tile is shared by every empty map cell, so it is never overwritten).");
        }
        if (plan.BlankCellsLeftBlank > 0)
        {
            lines.Add($"{plan.BlankCellsLeftBlank} blank cell(s) stay blank (their new piece is fully transparent too).");
        }
        if (plan.TransformsCleared > 0)
        {
            lines.Add($"Mirror/rotate is cleared on {plan.TransformsCleared} cell(s): the new pieces are written the right way round instead of being flipped by hardware.");
        }
        if (plan.NewTilesForOtherMetatiles > 0)
        {
            lines.Add($"{plan.NewTilesForOtherMetatiles} new tile(s) will be created: the current ones are used by {plan.OtherMetatilesKept.Count} other metatile(s) too, which keep their picture: {string.Join(", ", plan.OtherMetatilesKept)}.");
        }
        if (plan.CellsSetToBlank > 0)
        {
            lines.Add($"{plan.CellsSetToBlank} cell(s) become blank: their new piece is fully transparent.");
        }
        if (plan.CellsLeavingAnimation > 0)
        {
            lines.Add($"{plan.CellsLeavingAnimation} cell(s) stop being animated in this metatile: the animation keeps replacing the old tiles, not the new ones.");
        }
        lines.Add("Colours are re-converted from scratch, so a 4bpp tile can end up in a different palette slot than before.");
        lines.Add("");
        lines.Add("This cannot be undone.");

        if (ScrollableMessageWindow.Show(string.Join(Environment.NewLine, lines), "Replace metatile image", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        var outcome = _viewModel.ReplaceMetatileImage(metatile, sourceId, offsetLeft, offsetTop);
        if (!outcome.Success && IsPaletteFullReason(outcome.Reason))
        {
            await HandlePaletteOverflowAsync(outcome.Error ?? "Palette overflow.", outcome.Category,
                maxColors => _viewModel.ReplaceMetatileImage(metatile, sourceId, offsetLeft, offsetTop, maxColors));
        }

        // Every preview in the Metatile Editor is built from the project's assets, and a replaced tile
        // keeps its id, so nothing there would notice on its own.
        editorVm.RefreshAfterExternalTileChange();
        if (!outcome.Success)
        {
            MessageBox.Show(_viewModel.PixelEditor.StatusText, "Replace metatile image", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>"Replace images of several...": in: the metatiles to offer and the one to start on. The window pairs them with cells of a source image.</summary>
    private void ReplaceMetatileImages(IReadOnlyList<Metatile> metatiles, Metatile first, MetatileEditorViewModel editorVm, Window owner)
    {
        if (metatiles.Count == 0) return;
        var pairsVm = new ReplaceImagesViewModel(_viewModel.Project, _viewModel.SourceImages, metatiles, id => _viewModel.DecodeProjectSource(id)?.Decoded);
        var window = new ReplaceImagesWindow { DataContext = pairsVm, Owner = owner };
        if (pairsVm.Pairs.FirstOrDefault(p => p.Metatile == first) is { } pair) window.SelectPair(pair);
        if (window.ShowDialog() != true) return;

        var error = _viewModel.ReplaceMetatileImages(pairsVm.BuildPictures(), pairsVm.Settings);
        editorVm.RefreshAfterExternalTileChange();
        if (error is not null) MessageBox.Show(owner, error, "Replace images", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>
    /// The Object Editor: named sprite compositions the Map Editor can place as whole objects (see
    /// ZxNext.Core.Model.MapObjectDefinition). Nothing here touches the Project Tree or an asset's pixels,
    /// so unlike the Metatile Editor there is no post-close resync to do beyond the dirty flag.
    /// </summary>
    private void ObjectEditor_OnClick(object sender, RoutedEventArgs e)
    {
        var vm = new ObjectEditorViewModel(_viewModel.Project);
        var dialog = new ObjectEditorWindow { DataContext = vm, Owner = this };
        dialog.ShowDialog();
        if (vm.HasChanges) _viewModel.HasUnsavedChanges = true;
    }

    private void MapEditor_OnClick(object sender, RoutedEventArgs e)
    {
        var vm = new MapEditorViewModel(_viewModel.Project, _viewModel.SourceImages, id => _viewModel.DecodeProjectSource(id)?.Decoded);
        var dialog = new MapEditorWindow { DataContext = vm, Owner = this };
        dialog.ShowDialog();
        if (vm.HasChanges) _viewModel.HasUnsavedChanges = true;
        _viewModel.SyncMapEditorTiles(vm.AddedTiles, vm.RemovedTileIds);
        // Creating a brand-new map silently ensures both Kinds' reserved blank metatile for its
        // GridSize, which can in turn auto-create a reserved blank TILE the main tree doesn't know about yet.
        _viewModel.SyncReservedBlankAssetNodes();
    }

    /// <summary>
    /// GridSplitter's own built-in resize doesn't reliably re-check the star-width RightPaneColumn's
    /// MinWidth against the Grid's CURRENT ActualWidth on every drag tick — neither column has a
    /// MaxWidth, so a fast drag can grow LeftPaneColumn past where RightPaneColumn bottoms out at its
    /// own MinWidth, committing a width that only becomes valid once the window is resized larger again.
    /// Handling DragDelta ourselves and marking it Handled replaces GridSplitter's own resize logic
    /// entirely: every drag tick grows/shrinks LeftPaneColumn by how much slack RightPaneColumn
    /// currently has above its own MinWidth (computed fresh from ActualWidth each tick), so it can never
    /// push either column out of range even transiently.
    /// </summary>
    private void MainSplitter_OnDragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        var newWidth = LeftPaneColumn.ActualWidth + e.HorizontalChange;
        var maxWidth = LeftPaneColumn.ActualWidth + (RightPaneColumn.ActualWidth - RightPaneColumn.MinWidth);
        LeftPaneColumn.Width = new GridLength(Math.Clamp(newWidth, LeftPaneColumn.MinWidth, Math.Max(LeftPaneColumn.MinWidth, maxWidth)));
        e.Handled = true;
    }

    private void MainWindow_OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_viewModel.ConfirmDiscardUnsavedChanges())
        {
            e.Cancel = true;
            return;
        }

        SaveWindowGeometry();
    }

    /// <summary>Saves size/position for next launch. When maximized, <see cref="Window.RestoreBounds"/> holds the pre-maximize rectangle — saving the live Width/Height/Left/Top would instead save the full-screen size.</summary>
    private void SaveWindowGeometry()
    {
        var settings = AppSettingsStore.Load();
        var maximized = WindowState == WindowState.Maximized;
        var bounds = maximized ? RestoreBounds : new Rect(Left, Top, Width, Height);

        settings.WindowWidth = bounds.Width;
        settings.WindowHeight = bounds.Height;
        settings.WindowLeft = bounds.Left;
        settings.WindowTop = bounds.Top;
        settings.WindowMaximized = maximized;

        AppSettingsStore.Save(settings);
    }
}
