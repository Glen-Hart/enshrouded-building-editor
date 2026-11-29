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

    private async Task<EditBatch[]> PreviewConnectedMaterial(Selection selection, EditBatch[] captured,
        EntityId player, BaseInfo zone, long session)
    {
        var min = Build.CellOf(zone.Min);
        var max = Build.CellOf(zone.Max);
        var frontier = new Queue<(CellPos Position, ushort? Seed)>();
        foreach (var batch in captured)
        foreach (var hit in batch.Cells)
        {
            if (new Voxel(hit.Before).Material == selection.Source)
                frontier.Enqueue((CellAt(batch.Box, hit.Index), hit.Before));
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
            if (batch.Visited[index] || (candidate.Seed is { } seed && seed != cell.Raw))
                continue;
            batch.Visited[index] = true;

            if (cell.Material != selection.Source || !HasMaterial(cell) ||
                !InScope(zone.Id, null, Build.CenterOf(point)))
                continue;

            batch.Edits.Add(new CellEdit(index, cell.Raw, Replacement(cell, selection)));
            matched++;
            foreach (var (x, y, z) in AdjacentFaces)
                frontier.Enqueue((new CellPos(point.X + x, point.Y + y, point.Z + z), null));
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

    private async Task CheckConnectedPreview(EditPlan plan)
    {
        Volatile.Write(ref status, "Verifying connected material before applying…");
        Volatile.Write(ref scanProgress, new ScanProgress(0, plan.Batches.Length, "batches"));
        int complete = 0;
        foreach (var batch in plan.Batches)
        {
            var current = await Build.ReadAsync(batch.Box, ReadTimeout);
            CheckSession(plan.Session);
            var (_, zone) = RequireBase();
            if (zone.Id != plan.Base || batch.Cells.Any(cell =>
                current[cell.Index].Raw != cell.Before || !InScope(plan.Base, null, PositionAt(batch.Box, cell.Index))))
                throw new InvalidOperationException("The connected material or its build area changed. Preview the edit again.");

            Volatile.Write(ref scanProgress, new ScanProgress(++complete, plan.Batches.Length, "batches"));
            await Context.Scheduler.NextTick();
        }

        Volatile.Write(ref scanProgress, null);
    }
}
