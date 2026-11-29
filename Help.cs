using Kiln;

namespace EnshroudedBuildingEditor;

public sealed partial class BuildingEditorMod
{
    private bool showHelp;

    private static void DrawHelp(UiDraw ui)
    {
        bool visible = ui.BeginChild("material-editor-help", 0, 0);
        try
        {
            if (!visible)
                return;

            ui.TextWrapped("1. Stand inside a Flame Altar build area in a locally hosted world. Open Building Editor with F7. You can rebind Open Building Editor in Kiln. Press Esc to close it.");
            ui.TextWrapped("2. Choose an area and scan it. Camera Area captures visible surfaces within 20 metres. Current Flame Altar scans the altar you are standing in. All adjoining Flame Altars scans the overlapping group.");
            ui.TextWrapped("3. In Materials, pick a material to replace or remove. Include Unseen Adjoining Material follows face-connected cells of the same material in Camera Area.");
            ui.TextWrapped("4. In Decay & Overgrowth, select effects to remove. The camera scope also checks air-cell markers that touch captured building cells.");
            ui.TextWrapped("5. Preview and apply the edit. Refresh the selected area before making another edit. Undo last edit works across both tabs during the current hosted session.");

            ui.Spacing();
            ui.Separator("Notes");
            ui.TextWrapped("An asterisk (*) marks a mod-supplied name for a voxel that Kiln could not identify as a standard block or terrain material by name.");
            ui.TextWrapped("Entries in Material are nonstandard building or terrain choices identified by the item they yield. A drop icon shows the inventory item you receive, so it can look different from the voxel in the world.");
            ui.TextWrapped("Remove replaces matching world cells with air. Items stored in boxes stay untouched.");

        }
        finally
        {
            ui.EndChild();
        }
    }
}
