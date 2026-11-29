# Enshrouded Building Editor

A Kiln mod for replacing or removing materials and cleaning up building decay and overgrowth in a locally hosted single-player Enshrouded world.

## Install

Use Kiln 0.2.0-dev.31.18. Extract the ZIP into `kiln/mods` so that `kiln.mod.json` is directly inside the `enshrouded-building-editor` folder. If you have the standalone editors installed, disable them before using the combined mod so its F7 shortcut is available.

## Use

1. Stand inside a Flame Altar build area. Open Building Editor with **F7**. You can rebind **Open Building Editor** in Kiln. Press **Esc** to close the editor.
2. Choose an area and scan it. A completed scan feeds both tabs.
   - **Camera Area** samples visible building and terrain surfaces within 20 metres. Frame the target before opening the editor. Use **Recapture view** after reframing. Thin edges can fall between samples.
   - **Current Flame Altar** scans the altar you are standing in. In an overlap, the closest containing altar is selected.
   - **All adjoining Flame Altars** scans the overlapping altar group. Both altar scopes include buried and covered materials.
3. In **Materials**, choose **Replace** or **Remove**, select the material, and preview the edit. **Include Unseen Adjoining Material** in Camera Area follows face-connected cells of the selected material within the altar group. Material lists are searchable. An asterisk marks a mod-supplied name. A **Drops** label identifies a material by the item it yields.
4. In **Decay & Overgrowth**, select the effect and material rows you want to clean up, then preview the cell count. Camera cleanup also checks air-cell growth markers touching captured building cells. Cleanup recognizes decay, supported air-cell growth, and verified on-block patterns. Ambiguous air markers and unverified on-block patterns stay untouched.
5. Review the preview and choose **Apply edit**. **Refresh selected area** scans the same area again after a write. **Undo last edit** applies across both tabs and restores the latest operation during the same hosted session. Cells that have changed since the edit may be skipped.

Removing a material replaces matching voxels with air. Same-type replacement preserves terrain fill or building paint. Converting terrain to a building material creates an unpainted block. Converting a building block to terrain creates solid terrain.

## Build

With the .NET 10 SDK, run:

```powershell
dotnet build -c Release -t:KilnPack
```

The package is written to `bin/Release`.
