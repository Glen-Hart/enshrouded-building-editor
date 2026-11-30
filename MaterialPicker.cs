using Kiln;

namespace EnshroudedBuildingEditor;

public sealed partial class BuildingEditorMod
{
    private const byte EggMaterialId = 65;

    private static byte MaterialSelectionId(byte id) => id switch
    {
        68 or 82 or 83 or 84 or 85 or 98 or 116 => EggMaterialId,
        _ => id
    };
    private static readonly Dictionary<byte, string> FallbackMaterialNames = new()
    {
        [5] = "Blue Radiance",
        [14] = "Mycelium Terrain",
        [16] = "Lava I",
        [34] = "Lava II",
        [37] = "Springlands Mud I",
        [EggMaterialId] = "Lyre Eggs",
        [73] = "Springlands Mud II",
        [129] = "Blue",
        [131] = "Green",
        [134] = "White",
        [137] = "Red Pillow Wood",
        [139] = "Red Wall Paneling",
        [156] = "Red"
    };
    private readonly Dictionary<byte, UiImage> fallbackMaterialIcons = [];

    private void LoadFallbackIcons()
    {
        foreach (byte id in FallbackMaterialNames.Keys)
            if (Ui.LoadImage($"assets/material-{id}.png") is { } icon)
                fallbackMaterialIcons[id] = icon;
    }

    private UiImage? MaterialIcon(MaterialChoice choice)
    {
        if (choice.Icon != default && Ui.ItemIconsAvailable && Ui.ItemImage(choice.Icon) is { } icon)
            return icon;
        return fallbackMaterialIcons.GetValueOrDefault(choice.Id);
    }

    private void DrawMaterialField(UiDraw ui, string label, MaterialField field, MaterialChoice choice)
    {
        ui.Text(label);
        ui.SameLine();
        if (MaterialIcon(choice) is { } icon)
        {
            ui.ImageTrimmed(icon, ui.Cursor.FontSize * 1.35f, ui.Cursor.FontSize * 1.35f);
            ui.SameLine();
        }

        if (ui.Button($"{choice.Label}##{field}"))
        {
            materialField = field;
            materialFilter = "";
        }
    }

    private bool DrawMaterialList(UiDraw ui, string label, MaterialChoice[] choices, ref int selected)
    {
        ui.Separator(label);
        if (ui.Button("Back"))
        {
            materialField = MaterialField.None;
            return false;
        }

        ui.SameLine();
        ui.InputText("Search materials", ref materialFilter, 120);
        if (choices.Any(choice => choice.UsesFallbackName))
            ui.TextWrapped("* Name supplied by Building Editor when Kiln has no standard name.");

        bool visible = ui.BeginChild("material-choices", 0, 0);
        try
        {
            if (!visible)
                return false;

            float iconSize = ui.Cursor.FontSize * 1.6f;
            bool anyMatch = false;
            for (int i = 0; i < choices.Length; i++)
            {
                var choice = choices[i];
                if (i == 0 && materialFilter.Length > 0)
                    continue;
                if (!choice.Label.Contains(materialFilter, StringComparison.CurrentCultureIgnoreCase))
                    continue;

                anyMatch = true;
                bool clickedIcon = false;
                if (MaterialIcon(choice) is { } icon)
                {
                    clickedIcon = ui.ImageButtonTrimmed($"##icon-{i}", icon, iconSize, iconSize);
                    ui.SameLine();
                }

                bool clickedRow = ui.Selectable($"{choice.Label}##material-{i}", selected == i, 0, iconSize, default);
                if (clickedIcon || clickedRow)
                {
                    bool changed = selected != i;
                    selected = i;
                    materialField = MaterialField.None;
                    return changed;
                }
            }

            if (!anyMatch)
                ui.Text("No matching materials.");
            return false;
        }
        finally
        {
            ui.EndChild();
        }
    }

    private bool DrawRemovalMaterials(UiDraw ui, MaterialChoice[] choices)
    {
        ui.Text($"Materials to remove ({removalMaterials.Count} selected)");
        ui.InputText("Search materials##removal", ref removalFilter, 120);
        bool changed = false;
        bool visible = ui.BeginChild("removal-material-choices", 0, 125);
        try
        {
            if (!visible)
                return false;

            bool anyMatch = false;
            foreach (var choice in choices)
            {
                if (choice.Id == 0 ||
                    !choice.Label.Contains(removalFilter, StringComparison.CurrentCultureIgnoreCase))
                    continue;
                anyMatch = true;
                if (MaterialIcon(choice) is { } icon)
                {
                    float size = ui.Cursor.FontSize * 1.35f;
                    ui.ImageTrimmed(icon, size, size);
                    ui.SameLine();
                }
                bool selected = removalMaterials.Contains(choice.Id);
                if (!ui.Checkbox($"{choice.Label}##remove-{choice.Id}", ref selected))
                    continue;
                if (selected)
                    removalMaterials.Add(choice.Id);
                else
                    removalMaterials.Remove(choice.Id);
                changed = true;
            }
            if (!anyMatch)
                ui.Text("No matching materials.");
            return changed;
        }
        finally
        {
            ui.EndChild();
        }
    }
}
