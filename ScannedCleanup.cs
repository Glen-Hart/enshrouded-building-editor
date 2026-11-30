using Kiln;

namespace EnshroudedBuildingEditor;

public sealed partial class BuildingEditorMod
{
    private const ushort DecayMask = 0x8000;
    private const ushort AirGrowthMask = 0xff00;
    private const ushort BlockGrowthMask = 0x7000;
    private static readonly string[] GrowthNames =
        ["Ivy", "Mycelium", "Climbing Rose", "Wisteria", "Underwater Overgrowth"];

    private readonly record struct CleanupKind(byte Material, string Effect, ushort Mask);
    private readonly record struct CleanupMatch(int Index, ushort Before, CleanupKind Kind);
    private sealed record CleanupBatch(CellBox Box, CleanupMatch[] Matches);
    private sealed record CleanupResults(CleanupBatch[] Batches, CleanupKind[] Rows, int[] Counts, bool[] Selected);
    private CleanupResults? cleanupResults;

    private static CellBox Pad(CellBox box) =>
        new(box.X - 1, box.Y - 1, box.Z - 1, box.SizeX + 2, box.SizeY + 2, box.SizeZ + 2);

    private static int IndexAt(CellBox box, CellPos cell) =>
        cell.X - box.X + (cell.Y - box.Y + (cell.Z - box.Z) * box.SizeY) * box.SizeX;

    private static bool IsAirGrowth(Voxel voxel) =>
        voxel.Material == 0 && voxel.Fill >= 1 && voxel.Fill <= GrowthNames.Length;

    private static int GrowthOwner(Voxel[] cells, CellBox box, int index, HashSet<CellPos>? visible)
    {
        int stride = box.SizeX;
        int plane = stride * box.SizeY;
        ReadOnlySpan<int> offsets = [-1, 1, -stride, stride, -plane, plane];
        int owner = 0;
        bool touchesSelection = visible is null;
        foreach (int offset in offsets)
        {
            int neighbor = index + offset;
            if (!cells[neighbor].IsBuilding)
                continue;
            int material = cells[neighbor].Material;
            if (owner != 0 && owner != material)
                return 0;
            owner = material;
            touchesSelection |= visible?.Contains(CellAt(box, neighbor)) == true;
        }
        return touchesSelection ? owner : 0;
    }

    private static bool HasExposedGrowthFace(Voxel[] cells, CellBox box, int index)
    {
        int stride = box.SizeX;
        int plane = stride * box.SizeY;
        return IsOpenFace(cells[index - 1]) || IsOpenFace(cells[index + 1]) ||
            IsOpenFace(cells[index - stride]) || IsOpenFace(cells[index + stride]) ||
            IsOpenFace(cells[index - plane]) || IsOpenFace(cells[index + plane]);

        // Partial terrain can leave an on-block growth face visible, as observed beside rubble in World 2.
        static bool IsOpenFace(Voxel neighbor) => neighbor.Fill == 0 ||
            (neighbor.Material != 0 && !neighbor.IsBuilding && neighbor.Fill < byte.MaxValue);
    }

    private static string? BlockGrowthName(byte fill) => fill switch
    {
        0x17 => "Ivy (on block)",
        0x27 => "Mycelium (on block)",
        0x37 => "Climbing Rose (on block)",
        0x47 => "Wisteria (on block)",
        _ => null
    };

    private static void ScanAreaBatch(CellBox core, CellBox box, Voxel[] cells, BaseId zone,
        AltarArea? altar, HashSet<CellPos>? selected, HashSet<byte> materials, List<CleanupBatch> cleanup,
        HashSet<CellPos>? visible = null, ushort[]? materialSnapshot = null)
    {
        var matches = new List<CleanupMatch>();
        for (int z = 0; z < core.SizeZ; z++)
        for (int y = 0; y < core.SizeY; y++)
        for (int x = 0; x < core.SizeX; x++)
        {
            var position = new CellPos(core.X + x, core.Y + y, core.Z + z);
            int index = IndexAt(box, position);
            var voxel = cells[index];
            bool airGrowth = IsAirGrowth(voxel);
            if (!airGrowth && (!HasMaterial(voxel) || (selected is not null && !selected.Contains(position))))
                continue;
            bool canClean = airGrowth || (voxel.IsBuilding && voxel.Fill is not (0 or 96 or byte.MaxValue) &&
                ((voxel.Raw & DecayMask) != 0 || BlockGrowthName(voxel.Fill) is not null));
            if ((materialSnapshot is null && !canClean && materials.Contains(voxel.Material)) ||
                !InScope(zone, altar, Build.CenterOf(position)))
                continue;
            if (airGrowth)
            {
                int owner = GrowthOwner(cells, box, index, selected);
                if (owner != 0)
                    matches.Add(new(index, voxel.Raw, new((byte)owner, GrowthNames[voxel.Fill - 1], AirGrowthMask)));
                continue;
            }

            if (visible is null || visible.Contains(position))
                materials.Add(voxel.Material);
            if (materialSnapshot is not null)
                materialSnapshot[IndexAt(core, position)] = voxel.Raw;
            if (!canClean)
                continue;
            if ((voxel.Raw & DecayMask) != 0)
                matches.Add(new(index, voxel.Raw, new(voxel.Material, "Decay", DecayMask)));
            if (BlockGrowthName(voxel.Fill) is { } growth && HasExposedGrowthFace(cells, box, index))
                matches.Add(new(index, voxel.Raw, new(voxel.Material, growth, BlockGrowthMask)));
        }
        if (matches.Count != 0)
            cleanup.Add(new(box, matches.ToArray()));
    }

    private void PublishCleanup(List<CleanupBatch> batches)
    {
        var rows = batches.SelectMany(batch => batch.Matches).GroupBy(match => match.Kind)
            .OrderBy(group => group.Key.Effect).ThenBy(group => MaterialName(group.Key.Material)).ToArray();
        Volatile.Write(ref cleanupResults, new(batches.ToArray(), rows.Select(row => row.Key).ToArray(),
            rows.Select(row => row.Count()).ToArray(), new bool[rows.Length]));
    }

    private void DrawCleanup(UiDraw ui, CleanupResults results, CameraSelection? area, AltarSelection? altar, bool replacesUndo)
    {
        if (results.Rows.Length == 0)
        {
            ui.Text(L("no_supported_decay_or_overgrowth_found"));
            return;
        }

        if (ui.Button(L("select_all")))
            Array.Fill(results.Selected, true);
        ui.SameLine();
        if (ui.Button(L("select_decay_only")))
            SelectCleanupRows(decayOnly: true);
        ui.SameLine();
        if (ui.Button(L("select_overgrowth_only")))
            SelectCleanupRows(decayOnly: false);
        ui.SameLine();
        if (ui.Button(L("clear_selection")))
            Array.Clear(results.Selected);

        void SelectCleanupRows(bool decayOnly)
        {
            for (int index = 0; index < results.Rows.Length; index++)
                results.Selected[index] = (results.Rows[index].Mask == DecayMask) == decayOnly;
        }
        int selectedCount = results.Selected.Count(selected => selected);
        ui.SameLine();
        if (DrawActionButton(ui, L("perform_cleanup"), highlighted: selectedCount != 0))
        {
            var selected = results.Rows.Where((_, index) => results.Selected[index]).ToHashSet();
            if (selected.Count == 0)
                Volatile.Write(ref status, L("select_at_least_one_effect_to_clean_up"));
            else
            {
                var batches = results.Batches.Select(batch => new EditBatch(batch.Box,
                    batch.Matches.Where(match => selected.Contains(match.Kind)).GroupBy(match => match.Index)
                        .Select(group =>
                        {
                            ushort before = group.First().Before;
                            ushort remove = 0;
                            foreach (var match in group)
                                remove |= match.Kind.Mask;
                            return new CellEdit(group.Key, before, (ushort)(before & ~remove),
                                IsAirGrowth(new Voxel(before)) ? group.First().Kind.Material : (byte)0);
                        }).ToArray())).Where(batch => batch.Cells.Length != 0).ToArray();
                string scopeLabel = area is null ? Scopes[(int)altar!.Scope] : includeUnseen
                    ? $"Camera Area · {UnseenBoundaries[area.UnseenAltar is null ? 1 : 0]}"
                    : "Camera Area";
                var plan = new EditPlan(area?.Session ?? altar!.Session, area?.Base ?? altar!.Base,
                    area?.UnseenAltar ?? altar?.Altar, $"Decay & Overgrowth cleanup · {scopeLabel}", batches,
                    false, true, area?.CleanupCells);
                Queue(() => ExecuteEdit(plan, restoring: false));
                return;
            }
        }

        if (selectedCount != 0)
            ui.TextWrapped(L("cleanup_selected", selectedCount, results.Rows.Length));

        if (replacesUndo)
            ui.TextWrapped(L("perform_cleanup_replaces_the_previous_undo_when_cells_are_updated"));

        float resultsHeight = Math.Max(145, ui.Cursor.AvailHeight - ui.Cursor.FontSize * 4);
        bool visible = ui.BeginChild("cleanup-results-scroll", 0, resultsHeight);
        if (visible)
            DrawCleanupRows(ui, results);
        ui.EndChild();
    }

    private static bool DrawActionButton(UiDraw ui, string text, bool highlighted)
    {
        if (!highlighted)
            return ui.Button(text);

        Color accent = ui.Palette.Accent;
        float brightness = (accent.R * 0.299f + accent.G * 0.587f + accent.B * 0.114f) / 255f;
        using var background = ui.PushColor(UiColorSlot.Button, accent);
        using var hovered = ui.PushColor(UiColorSlot.ButtonHovered, accent);
        using var active = ui.PushColor(UiColorSlot.ButtonActive, accent);
        using var label = ui.PushColor(UiColorSlot.Text, brightness >= 0.5f ? Color.Black : Color.White);
        return ui.Button(text);
    }

    private void DrawCleanupRows(UiDraw ui, CleanupResults results)
    {
        var cursor = ui.Cursor;
        float padding = cursor.FontSize;
        float effectX = cursor.X + ui.MeasureText(L("select"), 0).Width + padding;
        float countX = effectX + results.Rows.Max(row => ui.MeasureText(EffectLabel(row.Effect), 0).Width) + padding;
        float countWidth = results.Counts.Max(count => ui.MeasureText(count.ToString("N0"), 0).Width);
        float materialX = countX + Math.Max(countWidth, ui.MeasureText(L("cells"), 0).Width) + padding;
        bool useColumns = materialX - cursor.X + padding * 8 <= cursor.AvailWidth;

        if (useColumns)
        {
            ui.Text(L("select"));
            ui.SameLine(effectX, 0);
            ui.Text(L("effect"));
            ui.SameLine(countX, 0);
            ui.Text(L("cells"));
            ui.SameLine(materialX, 0);
            ui.Text("Material");
            ui.Separator();
        }

        for (int index = 0; index < results.Rows.Length; index++)
        {
            var row = results.Rows[index];
            string count = results.Counts[index].ToString("N0");
            string material = MaterialName(row.Material);
            if (!useColumns)
            {
                ui.Checkbox($"{EffectLabel(row.Effect)} ({count})##cleanup-{index}", ref results.Selected[index]);
                ui.TextWrapped(material);
                continue;
            }

            ui.Checkbox($"##cleanup-{index}", ref results.Selected[index]);
            ui.SameLine(effectX, 0);
            ui.Text(EffectLabel(row.Effect));
            ui.SameLine(countX, 0);
            ui.Text(count);
            ui.SameLine(materialX, 0);
            ui.TextWrapped(material);
        }
    }

    private static bool CleanupStillValid(EditPlan plan, CellBox box, Voxel[] cells, CellEdit edit)
    {
        if (IsAirGrowth(cells[edit.Index]))
            return GrowthOwner(cells, box, edit.Index, plan.Visible) == edit.GrowthOwner;
        return ((edit.Before ^ edit.After) & BlockGrowthMask) == 0 ||
            HasExposedGrowthFace(cells, box, edit.Index);
    }
}
