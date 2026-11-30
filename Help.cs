using Kiln;

namespace EnshroudedBuildingEditor;

public sealed partial class BuildingEditorMod
{
    private static readonly Version[] ReleasedVersions = [new(1, 0, 0, 0)];
    private bool showHelp;

    private void DrawHelp(UiDraw ui)
    {
        bool visible = ui.BeginChild("material-editor-help", 0, 0);
        try
        {
            if (!visible)
                return;

            ui.Separator("Using Building Editor");

            ui.TextWrapped("1. Stand inside a Flame Altar build area in a locally hosted world. Open Building Editor with F7, hold LB + RB and press Y, or select Building Editor in the pause menu. Use the D-pad to move and A to select. Material search is optional. Select Close or press Esc to exit. You can rebind the shortcuts in Kiln.");
            ui.TextWrapped("2. Choose an area and scan it. Settings lets you choose which area mode to start with in a new world session. Camera Area captures visible surfaces within 20 metres. Current Flame Altar scans the altar you are standing in. All adjoining Flame Altars scans the overlapping group.");
            ui.TextWrapped("3. In Camera Area, Include Unseen Adjoining Material expands both tabs to face-connected cells of the same material. The boundary defaults to Current Flame Altar. You can select All adjoining Flame Altars in Settings.");
            ui.TextWrapped("4. In Decay & Overgrowth, select effects to remove. With Include Unseen Adjoining Material off, Camera Area cleanup is limited to captured building surfaces and eligible overgrowth markers directly beside them. With Remove all depth enabled in Settings, material removal can also reach horizontally behind the captured surface.");
            ui.TextWrapped("5. In Materials Substitution, choose Perform Removal to remove the selected materials, or Perform Substitution to replace the selected material. In Decay & Overgrowth, check the rows you want to queue, then select Perform Cleanup. Checked rows stay visible so you can review or uncheck them before cleanup. After a fully verified altar edit, the editor refreshes the affected batches so you can continue on either tab. If the editor asks for a refresh, scan the area again. Undo last edit works across both tabs while you stay within the same adjoining Flame Altar area. Leaving that area or ending the world session clears the scan and Undo history. Applied edits can persist after you leave or restart the game.");

            ui.Spacing();
            ui.Separator("Notes");
            ui.TextWrapped("To report an issue, aim at the affected material and open Aim Probe with Shift+F7 or LB + RB + X. Select Save diagnostic ZIP, then attach the ZIP from the path shown to your support message.");
            ui.TextWrapped("An asterisk (*) marks a mod-supplied name for a voxel that Kiln could not identify as a standard block or terrain material by name.");
            ui.TextWrapped("Entries in Material are nonstandard building or terrain choices identified by the item they yield. A drop icon shows the item the material normally drops in-game.");
            ui.TextWrapped("Replace swaps the selected world material directly. Lyre Eggs represents all egg variants in the material picker. Remove lets you select multiple materials, then choose Perform Removal to remove matching cells in one edit.");
            ui.TextWrapped("Neither action requires material in your backpack or boxes. Removed material is not added to your backpack or boxes.");
            ui.TextWrapped("This mod does not directly change box or backpack contents.");
            ui.TextWrapped("In Camera Area, air gaps larger than the allowance in Settings can leave pieces behind. Reframe the remaining material, recapture the view, and run another removal.");

            ui.Spacing();
            ui.Separator("Version details");
            ui.Text($"Building Editor {Context.Info.Version} (current)");
            if (typeof(BuildingEditorMod).Assembly.GetName().Version is { } currentVersion)
            {
                foreach (var version in ReleasedVersions.Where(version => version < currentVersion).OrderDescending())
                    ui.Text($"Building Editor {version.ToString(3)}");
            }
            ui.Text($"Kiln {Game.KilnVersion}");

        }
        finally
        {
            ui.EndChild();
        }
    }
}
