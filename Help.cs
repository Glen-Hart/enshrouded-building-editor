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

            ui.Separator(L("using_building_editor"));

            ui.TextWrapped(L("help_1"));
            ui.TextWrapped(L("help_2"));
            ui.TextWrapped(L("help_3"));
            ui.TextWrapped(L("help_4"));
            ui.TextWrapped(L("help_5"));

            ui.Spacing();
            ui.Separator(L("notes"));
            ui.TextWrapped(L("help_6"));
            ui.TextWrapped(L("help_7"));
            ui.TextWrapped(L("help_8"));
            ui.TextWrapped(L("help_9"));
            ui.TextWrapped(L("help_10"));
            ui.TextWrapped(L("help_11"));
            ui.TextWrapped(L("help_12"));

            ui.Spacing();
            ui.Separator(L("version_details"));
            ui.Text(L("current_version", Context.Info.Version));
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
