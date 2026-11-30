# Enshrouded Building Editor

A Kiln mod for replacing or removing materials and cleaning up building decay and overgrowth in a locally hosted single-player Enshrouded world.

## Install

Use Kiln 0.2.0-dev.31.18. Extract the ZIP into `kiln/mods` so that `kiln.mod.json` is directly inside the `enshrouded-building-editor` folder. If you have the standalone editors installed, disable them before using the combined mod so its F7 shortcut is available.

## Use

1. Stand inside a Flame Altar build area. Open Building Editor with **F7**, hold **LB + RB** and press **Y**, or select **Building Editor** in the pause menu. Use the **D-pad** to move between controls and **A** to select. Material search is optional. Select **Close** or press **Esc** to exit. You can rebind the shortcuts in Kiln.
2. Choose an area and scan it. A completed scan feeds both tabs.
   - **Camera Area** samples visible building and terrain surfaces within 20 metres. Frame the target before opening the editor. Use **Recapture view** after reframing. Thin edges can fall between samples. **Include Unseen Adjoining Material** expands both tabs to face-connected cells of the same material. **Settings → Camera Area Mode → Unseen Adjoining boundary** defaults to **Current Flame Altar**. Choose **All adjoining Flame Altars** to use the whole overlapping altar group. Materials Substitution follows the material you pick. Cleanup follows the captured building materials.
   - **Current Flame Altar** scans the altar you are standing in. In an overlap, the closest containing altar is selected.
   - **All adjoining Flame Altars** scans the overlapping altar group. Both altar scopes include buried and covered materials.
3. In **Materials Substitution**, choose **Replace** or **Remove**. Replace uses one source material. Choose the destination material and select **Perform Substitution**. Remove lets you tick several materials and choose **Perform Removal**. A removal or replacement creates one edit with one Undo. Material lists are searchable. An asterisk marks a mod-supplied name. A **Drops** label identifies a material by the item it yields.
   - **Remove all depth of the selected material** is on by default under **Settings → Camera Area Mode**. It applies to **Camera Area** removal when **Include Unseen Adjoining Material** is off. It follows matching material inward at the height of each captured cell. Each path stops at a different material, the Flame Altar group boundary, or a gap longer than the air allowance in **Settings** (five consecutive air cells by default).
4. In **Decay & Overgrowth**, select the effect and material rows you want to clean up, review the listed cell counts, and select **Perform Cleanup**. Camera cleanup also checks air-cell growth markers touching building cells in the selection. Cleanup recognizes decay, supported air-cell growth, and verified on-block patterns. Ambiguous air markers and unverified on-block patterns stay untouched.
5. Altar edits use the last completed scan. Scan again if the area changed. Both tabs reread the selected cells at the time of the edit and skip any that have changed. After a fully verified altar edit, the editor refreshes the edited batches and their neighbors so you can continue on either tab. If the editor asks for a refresh, use **Refresh selected area**. **Undo last edit** applies across both tabs and restores the latest operation while you stay within the same adjoining Flame Altar area. Leaving that area or ending the world session clears the scan and Undo history. Cells that have changed since the edit may be skipped.

Removing a material replaces matching voxels with air. Same-type replacement preserves terrain fill or building paint. Converting terrain to a building material creates an unpainted block. Converting a building block to terrain creates solid terrain.

## Aim probe

Aim the centre of the camera at a surface and press **Shift+F7** or hold **LB + RB** and press **X**. The read-only probe shows the ray hit and the cell readback, including material ID, fill, raw voxel value, and world coordinates. It also shows the material sequence behind the hit, including gaps. The probe samples one cell more than the air allowance in **Settings**, so it can show material immediately after a gap that starts at the aimed surface. Full readings and nonempty nearby cells are logged to `kiln/logs/kiln.log`. Kiln saves Camera Area settings locally and restores them when the mod reloads. Select **Close** or press **Esc** to close the probe before reframing.

To send a report, aim at the affected material and run the probe. Select **Save diagnostic ZIP**, then attach the ZIP from the path shown to your support message. Include what you expected and what happened. The report contains the probe readings and active editor settings.

## Build

With the .NET 10 SDK, run:

```powershell
dotnet build -c Release -t:KilnPack
```

The package is written to `bin/Release`.

## Translation scope

Add translations only for text languages listed in Enshrouded under Settings → Game → Language. The game currently offers English, German, French, Italian, Spanish, Russian, Polish, Japanese, Korean, Brazilian Portuguese, Thai, Turkish, Chinese, Traditional Chinese, and Ukrainian. Building Editor includes a translation for each of those languages. Follow game uses the active game language, with English as the fallback. Use the Building Editor language selector to override the interface language. Game-supplied material names still follow the game language.
