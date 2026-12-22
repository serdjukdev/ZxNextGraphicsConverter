using System.Collections.Generic;
using System.Windows.Input;

namespace ZxNext.App;

/// <summary>
/// Named Key/ModifierKeys constants for every real KeyBinding in the app — XAML references these via
/// {x:Static} instead of literal Key="X" Modifiers="Y" strings, so the Settings screen's Shortcuts tab
/// (<see cref="ShortcutReference"/> below) can never drift from what's actually bound: same value, same
/// place. F1 (Help) is deliberately NOT here — it's intercepted at the raw Win32 message level in
/// MainWindow's constructor (see its WndProc), not through any WPF routed-event/command mechanism.
/// </summary>
public static class Shortcuts
{
    public static readonly Key SaveKey = Key.S;
    public static readonly ModifierKeys SaveModifiers = ModifierKeys.Control;

    public static readonly Key UndoKey = Key.Z;
    public static readonly ModifierKeys UndoModifiers = ModifierKeys.Control;

    /// <summary>Map Editor only — the only window in the app with a Redo command (the main window's own undo stack, and the Metatile Editor, currently have no Redo).</summary>
    public static readonly Key RedoKey = Key.Y;
    public static readonly ModifierKeys RedoModifiers = ModifierKeys.Control;

    /// <summary>Map Editor only — copies the current grid/sprite selection to the shared clipboard. A real declarative KeyBinding (see MapEditorWindow.xaml), unlike Paste below.</summary>
    public static readonly Key CopyKey = Key.C;
    public static readonly ModifierKeys CopyModifiers = ModifierKeys.Control;

    /// <summary>Map Editor only — pastes the last Ctrl+C'd selection under the cursor. NOT a declarative KeyBinding: Paste needs the View's own last-known cursor position, which isn't naturally bindable from XAML, so it's handled via PreviewKeyDown in MapEditorWindow.xaml.cs — that handler checks against these same constants so it can't drift from what Settings/Help documents.</summary>
    public static readonly Key PasteKey = Key.V;
    public static readonly ModifierKeys PasteModifiers = ModifierKeys.Control;

    public static readonly Key DeleteKey = Key.Delete;

    /// <summary>Map Editor tools, no modifier. Handled in MapEditorWindow's PreviewKeyDown, skipped while typing in a text box.</summary>
    public static readonly Key BrushToolKey = Key.B;
    public static readonly Key FillToolKey = Key.G;
    public static readonly Key SelectToolKey = Key.M;

    public static readonly Key ReQuantizeKey = Key.R;
    public static readonly ModifierKeys ReQuantizeModifiers = ModifierKeys.Control;

    /// <summary>Metatile Editor only — renames the metatile selected in the "Existing metatiles" gallery, the keyboard twin of its right-click "Rename..." menu item. Like <see cref="PasteKey"/> this is NOT a declarative KeyBinding (a gallery item's own DataContext is what gets renamed, which isn't naturally bindable from XAML): MetatileEditorWindow.xaml.cs handles it in PreviewKeyDown and checks against this same constant, so Settings/Help can't drift from it.</summary>
    public static readonly Key RenameKey = Key.F2;
}

/// <summary>One row of the Settings screen's Shortcuts tab.</summary>
public record ShortcutEntry(string Area, string Gesture, string ShortDescription, string FullDescription);

/// <summary>
/// Every shortcut/gesture in the app, grouped by Area, for the Settings screen's Shortcuts tab. The
/// Gesture text for entries backed by a real KeyBinding (see <see cref="Shortcuts"/>) is guaranteed
/// accurate: it's the same value the binding itself uses. Mouse+modifier gestures (Ctrl+click, Shift+drag,
/// etc.) are NOT real KeyBindings — they're Keyboard.Modifiers checks scattered across many MouseDown
/// handlers — so their entries here are hand-maintained text mirroring HelpWindow.xaml, same as Help
/// itself always has been; there's no single mechanism tying either of them to the actual mouse-handling
/// code, only to each other.
/// </summary>
public static class ShortcutReference
{
    public static IReadOnlyList<ShortcutEntry> All { get; } =
    [
        new("Main Window", "Ctrl+S", "Save project", "Saves in place. If the project has no location yet, use Save Project As... first."),
        new("Main Window", "Ctrl+Z", "Undo", "One shared undo stack for pixel painting and palette colour edits (a whole paint stroke is one undo step). Cleared after any non-undoable operation (re-quantize category/folder, Optimize bank, a compacting delete)."),
        new("Main Window", "Wheel / middle-drag on the preview", "Zoom / pan preview", "Zooms the big preview 1x-32x around the cursor and pans it, for an asset or a source image. Resets when another picture is shown."),
        new("Main Window", "F1", "Help", "Opens the Shortcuts & Controls window (or brings it forward if already open)."),
        new("All Windows", "Escape (in a filter box)", "Clear filter", "Clears a 'Filter by name' box; in an empty box Escape closes the window as usual."),
        new("All Windows", "Escape", "Close window", "Closes any window other than the main one, like its Cancel/Close button. Not while a dropdown, popup or drag is in progress; the progress window of a running job ignores it."),

        new("Project Tree", "Delete", "Delete selected", "Deletes the selected tile/sprite, the whole checked multi-selection, or a user-created 8bpp sub-folder and everything in it. Always confirms first."),
        new("Project Tree", "Ctrl+R", "Re-quantize", "Opens the Re-quantize dialog (choose a dithering mode) and re-converts the selected tile/sprite from its original source region."),
        new("Project Tree", "Ctrl+click / Shift+click", "Multi-select", "Ctrl+click adds/removes one item from the multi-selection; Shift+click selects the whole range since your last click."),
        new("Project Tree", "Drag a row onto another row", "Reorder", "Drop on the top/bottom half of the target to land before/after it: reassigns real export indices. Tile8Bpp/Sprite8Bpp only reorder within the same folder (moving to a different one would need re-quantizing, not just renumbering). The reserved Blank tile can never be dragged, or have anything dropped before it."),

        new("Source Images Panel", "Delete", "Remove source image", "Removes the selected source image and, if it was ever used, every tile/sprite placed from it too, after confirmation."),

        new("Pixel & Palette Editor", "Ctrl+click/drag (editable) or plain click/drag (preview)", "Eyedropper", "Picks the colour under the cursor and selects that palette swatch. Ctrl is only needed in the editable pixel editor, where a plain click paints instead."),
        new("Pixel & Palette Editor", "Double-click a palette swatch", "Edit colour", "Opens the colour picker for that slot. Changes it everywhere it's used, live, and pushes one undo step. Blocked on the transparent-index slot."),

        new("Atlas Slicer", "Click / drag over cells", "Include / exclude", "A click flips one cell or block. Dragging gives every cell passed over the same state as the first one."),
        new("Atlas Slicer", "Mouse wheel / middle-drag", "Zoom / pan", "Zooms the preview around the cursor, up to 32x, or pans it. 'Fit' shows the whole picture again."),

        new("Metatile Editor", "Drag a tile from the palette onto a draft cell", "Paint", "Stamps that tile into the cell, same as click-a-tile-then-click-a-cell — both work interchangeably."),
        new("Metatile Editor", "Drag a metatile onto another", "Reorder", "Drop on the left/right half of the target to land before/after it. Reassigns real export indices AND rewrites every map cell placing an affected metatile under its old index. The reserved Blank metatile can never be dragged, or have anything dropped before it."),
        new("Metatile Editor", "Ctrl+click a cell (draft grid)", "Clear cell", "Clears that cell back to unfilled, to correct a mistake."),
        new("Metatile Editor", "Ctrl+click / Shift+click a metatile (existing metatiles list)", "Multi-select", "Selects several metatiles at once (same as the Project Tree) for bulk delete via 'Delete selected'."),
        new("Metatile Editor", "Right-click a metatile → Rename... / F2", "Rename metatile", "Renames the metatile under the cursor (or, for F2, the one selected) without touching the draft on the right: its name is its ASM export label, so it must stay unique. On a 1x1 project this renames the underlying tile too, since there the metatile is just a wrapper around it. The reserved Blank metatile can't be renamed."),

        new("Replace Images", "Click / drag over cells", "Pair", "A click gives the cell to every selected metatile or sprite and moves on to the next free one. A drag hands the cells out row by row, skipping empty ones."),
        new("Replace Images", "Delete / Ctrl+Z", "Clear / undo pairs", "Delete drops the new pictures of the selected metatiles or sprites, Ctrl+Z takes back the last pairing."),
        new("Replace Images", "Mouse wheel / middle-drag", "Zoom / pan", "Zooms the new picture around the cursor, up to 32x, or pans it."),

        new("Map Editor", "Ctrl+Z", "Undo", "A local undo stack for this window: paint/erase strokes, Fill/Delete Selection, Move/Copy, Link, type assignment, and Resize/Trim each undo as one step."),
        new("Map Editor", "Ctrl+Y", "Redo", "Reapplies the last undone step. A new edit after an Undo clears whatever Redo history existed — same as every other editor."),
        new("Map Editor", "Ctrl+C", "Copy selection", "Copies the current grid-cell or sprite selection to the clipboard."),
        new("Map Editor", "Ctrl+V", "Paste", "Pastes the last Ctrl+C'd selection under the cursor, snapped to the tile grid, and selects it immediately (switching to the Select tool) so it can be dragged into place. Works across maps: switch to a different map, then Ctrl+V, to copy a piece from one map to another: no remapping needed, since metatiles/tiles/sprites are project-wide. A pasted sprite's link (if any) is not carried over, same as a same-map copy."),
        new("Map Editor", "Delete", "Delete selection", "Clears the current selection's contents: grid cells become empty, selected sprites are removed."),
        new("Map Editor", "Ctrl+click/drag", "Force-erase", "With the Brush, erases on the active layer, including mid-drag. With Fill, fills with blank."),
        new("Map Editor", "B / G / M", "Brush / Fill / Select tool", "Switches the canvas tool, same as its button under the palette. G does nothing on the Sprite layer (Fill is for grid layers). Ignored while typing in a text box."),
        new("Map Editor", "Alt+click", "Eyedropper", "Picks the metatile (or object/sprite on the Sprite layer) under the cursor into the palette, with any tool; on a 1x1 Tilemap also its mirror/rotate/palette."),
        new("Map Editor", "Shift+drag (Brush, grid layer)", "Straight line", "Keeps the brush stroke on one row or column: the first move away from the start cell picks the axis. Ctrl+Shift erases along it."),
        new("Map Editor", "Shift (placing a sprite)", "Snap to grid", "Snaps the new sprite's position to the faint 8x8 tile grid."),
        new("Map Editor", "Select tool: drag", "Select / move", "Drag on empty space to draw a new selection; drag from inside the current selection to move it."),
        new("Map Editor", "Select tool: Shift at release", "Copy selection", "Dragging from inside a selection copies instead of moving when Shift is held as you let go."),
        new("Map Editor", "Fill tool: click / drag", "Fill", "Click fills the connected area of the same metatile with the picked one; drag fills the rectangle you drag out. Picking another metatile refills the selected area."),
        new("Map Editor", "Fill tool: Shift+click", "Replace everywhere", "Replaces every cell holding the clicked metatile with the picked one, on the active layer of this map, or only inside the selection when you click in one. Ctrl+Shift replaces with blank. One undo step."),
        new("Map Editor", "Right-click (with a selection)", "Drop selection", "Clears the grid or sprite selection without touching the map, so a new area can be selected (even inside the old one) and picking another metatile or template no longer refills the old area. Shift+right-click keeps the selection and opens its batch menu (Sprite layer) or attribute dialog (1x1 Tilemap) instead."),
        new("Map Editor", "Mouse wheel / middle-drag", "Zoom / pan", "Zooms 25%-800% anchored under the cursor, or pans the view.")
    ];
}
