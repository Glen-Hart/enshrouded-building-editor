using Kiln;

namespace EnshroudedBuildingEditor;

public sealed partial class BuildingEditorMod
{
    private const int ConnectedCellsPerTick = 512;
    private static readonly (int X, int Y, int Z)[] AdjacentFaces =
        [(1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)];

    private sealed class ConnectedBatch(CellBox box, Voxel[] cells)
    {
        public CellBox Box { get; } = box;
        public Voxel[] Cells { get; } = cells;
        public bool[] Visited { get; } = new bool[cells.Length];
        public List<CellEdit> Edits { get; } = [];
    }

    private async Task<EditBatch[]> TraceConnectedMaterial(Selection? selection, EditBatch[] captured,
        EntityId player, BaseInfo zone, long session, AltarArea? altar)
    {
        var min = Build.CellOf(altar?.Min ?? zone.Min);
        var max = Build.CellOf(altar?.Max ?? zone.Max);
        var frontier = new Queue<(CellPos Position, byte? Material, ushort? Seed)>();
        foreach (var batch in captured)
        foreach (var hit in batch.Cells)
        {
            if (selection is null)
                frontier.Enqueue((CellAt(batch.Box, hit.Index), null, null));
            else if (MaterialSelectionId(new Voxel(hit.Before).Material) == selection.Source)
                frontier.Enqueue((CellAt(batch.Box, hit.Index), selection.Source, hit.Before));
        }

        var batches = new Dictionary<CellPos, ConnectedBatch>();
        int matched = 0;
        int checkedCells = 0;
        Volatile.Write(ref status, "Tracing connected material from the visible Camera Area cells…");
        while (frontier.TryDequeue(out var candidate))
        {
            if (++checkedCells % ConnectedCellsPerTick == 0)
            {
                Volatile.Write(ref status, $"Tracing connected material… {matched:N0} matching cells found.");
                await Context.Scheduler.NextTick();
                CheckPlayerZone();
            }

            var point = candidate.Position;
            if (point.X < min.X || point.X > max.X || point.Y < min.Y || point.Y > max.Y ||
                point.Z < min.Z || point.Z > max.Z)
                continue;

            var start = new CellPos(point.X & -BatchEdge, point.Y & -BatchEdge, point.Z & -BatchEdge);
            if (!batches.TryGetValue(start, out var batch))
            {
                var box = new CellBox(start.X, start.Y, start.Z, BatchEdge, BatchEdge, BatchEdge);
                var cells = await Build.ReadAsync(box, ReadTimeout);
                CheckPlayerZone();
                batch = new ConnectedBatch(box, cells);
                batches.Add(start, batch);
            }

            int index = point.X - start.X + (point.Y - start.Y) * BatchEdge +
                (point.Z - start.Z) * BatchEdge * BatchEdge;
            var cell = batch.Cells[index];
            byte selectionId = selection is null ? cell.Material : MaterialSelectionId(cell.Material);
            if (batch.Visited[index] || (candidate.Seed is { } seed && seed != cell.Raw) ||
                (candidate.Material is { } material && material != selectionId))
                continue;
            batch.Visited[index] = true;

            if (!HasMaterial(cell) || (selection is null && !cell.IsBuilding) ||
                !InScope(zone.Id, altar, Build.CenterOf(point)))
                continue;

            ushort after = selection is null ? cell.Raw : Replacement(cell, selection);
            if (selection is null || after != cell.Raw)
                batch.Edits.Add(new CellEdit(index, cell.Raw, after));
            matched++;
            foreach (var (x, y, z) in AdjacentFaces)
                frontier.Enqueue((new CellPos(point.X + x, point.Y + y, point.Z + z), selectionId, null));
        }

        CheckPlayerZone();
        return batches.Values.Where(batch => batch.Edits.Count != 0)
            .Select(batch => new EditBatch(batch.Box, batch.Edits.ToArray())).ToArray();

        void CheckPlayerZone()
        {
            CheckScan(session);
            if (Bases.Of(player)?.Id != zone.Id)
                throw new InvalidOperationException("Stay in the selected Flame Altar build area while tracing connected material.");
        }
    }

    private async Task CheckConnectedSelection(EditPlan plan)
    {
        Volatile.Write(ref status, "Verifying the expanded selection before applying…");
        int total = plan.Batches.Length + (plan.AirGuards?.Length ?? 0);
        Volatile.Write(ref scanProgress, new ScanProgress(0, total, "batches"));
        int complete = 0;
        foreach (var batch in plan.Batches.Concat(plan.AirGuards ?? []))
        {
            var current = await Build.ReadAsync(batch.Box, ReadTimeout);
            CheckSession(plan.Session);
            var (_, zone) = RequireBase();
            if (zone.Id != plan.Base || (plan.Altar is { } altar && !ReadAltarAreas(zone).Contains(altar)) ||
                batch.Cells.Any(cell => current[cell.Index].Raw != cell.Before ||
                    !InScope(plan.Base, plan.Altar, PositionAt(batch.Box, cell.Index))))
                throw new InvalidOperationException("The selected material, air gap, or build area changed. Refresh the selected area before trying again.");

            Volatile.Write(ref scanProgress, new ScanProgress(++complete, total, "batches"));
            await Context.Scheduler.NextTick();
        }

        Volatile.Write(ref scanProgress, null);
    }
}
