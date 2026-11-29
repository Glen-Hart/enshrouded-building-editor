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
        return cells[index - 1].Fill == 0 || cells[index + 1].Fill == 0 ||
            cells[index - stride].Fill == 0 || cells[index + stride].Fill == 0 ||
            cells[index - plane].Fill == 0 || cells[index + plane].Fill == 0;
    }

    private static string? BlockGrowthName(ushort raw) => raw switch
    {
        0x37d0 or 0x37ca => "Climbing Rose (on block)",
        _ => (raw >> 8) switch
        {
            0x17 => "Ivy (on block)",
            0x27 => "Mycelium (on block)",
            _ => null
        }
    };

    private static void ScanAreaBatch(CellBox core, CellBox box, Voxel[] cells, BaseId zone,
        AltarArea? altar, HashSet<CellPos>? visible, HashSet<byte> materials, List<CleanupBatch> cleanup)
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
            if (!airGrowth && (!HasMaterial(voxel) || (visible is not null && !visible.Contains(position))))
                continue;
            bool canClean = airGrowth || (voxel.IsBuilding && voxel.Fill is not (0 or 96 or byte.MaxValue) &&
                ((voxel.Raw & DecayMask) != 0 || BlockGrowthName(voxel.Raw) is not null));
            if ((!canClean && materials.Contains(voxel.Material)) || !InScope(zone, altar, Build.CenterOf(position)))
                continue;
            if (airGrowth)
            {
                int owner = GrowthOwner(cells, box, index, visible);
                if (owner != 0)
                    matches.Add(new(index, voxel.Raw, new((byte)owner, GrowthNames[voxel.Fill - 1], AirGrowthMask)));
                continue;
            }

            materials.Add(voxel.Material);
            if (!canClean)
                continue;
            if ((voxel.Raw & DecayMask) != 0)
                matches.Add(new(index, voxel.Raw, new(voxel.Material, "Decay", DecayMask)));
            if (BlockGrowthName(voxel.Raw) is { } growth && HasExposedGrowthFace(cells, box, index))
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

    private void DrawCleanup(UiDraw ui, CleanupResults results, CameraSelection? area, AltarSelection? altar)
    {
        if (results.Rows.Length == 0)
        {
            ui.Text("No supported decay or overgrowth found.");
            return;
        }

        if (ui.Button("Select all"))
        {
            Array.Fill(results.Selected, true);
            Volatile.Write(ref preview, null);
        }
        ui.SameLine();
        if (ui.Button("Clear selection"))
        {
            Array.Clear(results.Selected);
            Volatile.Write(ref preview, null);
        }
        if (ui.Button("Preview cleanup"))
        {
            var selected = results.Rows.Where((_, index) => results.Selected[index]).ToHashSet();
            if (selected.Count == 0)
                Volatile.Write(ref status, "Select at least one effect to clean up.");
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
                Volatile.Write(ref preview, new EditPlan(area?.Session ?? altar!.Session, area?.Base ?? altar!.Base,
                    altar?.Altar, "Decay & Overgrowth cleanup", batches, false, true, CameraCells(area)));
            }
        }

        bool visible = ui.BeginChild("cleanup-results-scroll", 0, 145);
        if (visible)
            DrawCleanupRows(ui, results);
        ui.EndChild();
    }

    private void DrawCleanupRows(UiDraw ui, CleanupResults results)
    {
        if (!ui.BeginTable("cleanup-results", ["Select", "Effect", "Material", "Cells"]))
            return;
        for (int index = 0; index < results.Rows.Length; index++)
        {
            var row = results.Rows[index];
            ui.NextRow();
            if (ui.NextColumn() && ui.Checkbox($"##cleanup-{index}", ref results.Selected[index]))
                Volatile.Write(ref preview, null);
            if (ui.NextColumn()) ui.Text(row.Effect);
            if (ui.NextColumn()) ui.Text(MaterialName(row.Material));
            if (ui.NextColumn()) ui.Text(results.Counts[index].ToString("N0"));
        }
        ui.EndTable();
    }

    private static bool CleanupStillValid(EditPlan plan, CellBox box, Voxel[] cells, CellEdit edit)
    {
        if (IsAirGrowth(cells[edit.Index]))
            return GrowthOwner(cells, box, edit.Index, plan.Visible) == edit.GrowthOwner;
        return ((edit.Before ^ edit.After) & BlockGrowthMask) == 0 ||
            HasExposedGrowthFace(cells, box, edit.Index);
    }
}
