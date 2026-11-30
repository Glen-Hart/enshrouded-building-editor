using System.Numerics;
using Kiln;

namespace EnshroudedBuildingEditor;

public sealed partial class BuildingEditorMod
{
    // World 2 Mycelium fragment from the 0.1.5 removal and Undo comparison.
    private static readonly WorldPosition TrackedRemovalPosition = new(4167.25, 969.75, 7515.25);

    private async Task<(EditBatch[] Batches, EditBatch[] AirGuards)> PreviewRemovalThroughThickness(
        CameraSelection area, byte material, int maxAirGap, EntityId player, BaseInfo zone)
    {
        var visible = CameraCells(area)!;
        var reads = new Dictionary<CellBox, Voxel[]>();
        var edits = new Dictionary<CellBox, Dictionary<int, CellEdit>>();
        var airGuards = new Dictionary<CellBox, HashSet<int>>();
        var gap = new List<(CellBox Box, int Index)>();
        int visited = 0;
        int complete = 0;
        bool track = material == 14;
        var target = track ? Build.CellOf(TrackedRemovalPosition) : default;
        int sameHeightSeeds = 0;
        int aimedPaths = 0;
        int closestDistance = int.MaxValue;
        string? closestStop = null;
        if (track)
        {
            var targetBox = CameraBox(CameraTile(target));
            bool inScope = InScope(zone.Id, null, TrackedRemovalPosition);
            string targetRaw = "outside the selected altar group";
            if (inScope)
            {
                var targetCells = await Build.ReadAsync(targetBox, ReadTimeout);
                CheckPlayerZone();
                reads.Add(targetBox, targetCells);
                targetRaw = $"raw 0x{targetCells[IndexAt(targetBox, target)].Raw:X4}";
            }
            Log.Info($"Removal trace target {DescribeCell(target)}: {targetRaw}; captured directly: {visible.Contains(target)}; air allowance: {maxAirGap}.");
        }
        Volatile.Write(ref status, L("checking_the_material_behind_captured_cells"));
        foreach (var batch in area.Batches)
        foreach (var hit in batch.Cells)
        {
            if (MaterialSelectionId(new Voxel(hit.Before).Material) == material)
            {
                var start = CellAt(batch.Box, hit.Index);
                var direction = area.Directions[start];
                bool aimsAtTarget = false;
                if (track && start.Y == target.Y)
                {
                    sameHeightSeeds++;
                    aimsAtTarget = PassesThroughTarget(start, direction, target);
                    if (aimsAtTarget)
                        aimedPaths++;
                }
                gap.Clear();
                var stop = start;
                string reason = "camera direction has no horizontal component";
                foreach (var position in CellsThroughThickness(start, direction))
                {
                    stop = position;
                    if (++visited % ConnectedCellsPerTick == 0)
                    {
                        await Context.Scheduler.NextTick();
                        CheckPlayerZone();
                    }

                    if (!InScope(zone.Id, null, Build.CenterOf(position)))
                    {
                        reason = "left the selected altar group";
                        break;
                    }
                    var box = CameraBox(CameraTile(position));
                    if (!reads.TryGetValue(box, out var cells))
                    {
                        cells = await Build.ReadAsync(box, ReadTimeout);
                        CheckPlayerZone();
                        reads.Add(box, cells);
                    }

                    int index = IndexAt(box, position);
                    var voxel = cells[index];
                    if (position == start && voxel.Raw != hit.Before)
                    {
                        reason = $"captured cell changed from 0x{hit.Before:X4} to 0x{voxel.Raw:X4}";
                        break;
                    }
                    if (voxel.Raw == Voxel.Air.Raw)
                    {
                        if (gap.Count == maxAirGap)
                        {
                            reason = "consecutive air exceeded the allowance";
                            break;
                        }
                        gap.Add((box, index));
                        continue;
                    }
                    if (MaterialSelectionId(voxel.Material) != material || !HasMaterial(voxel))
                    {
                        reason = $"encountered material {voxel.Material}, raw 0x{voxel.Raw:X4}";
                        break;
                    }

                    foreach (var (airBox, airIndex) in gap)
                    {
                        if (!airGuards.TryGetValue(airBox, out var indices))
                            airGuards.Add(airBox, indices = []);
                        indices.Add(airIndex);
                    }
                    gap.Clear();

                    if (!edits.TryGetValue(box, out var batchEdits))
                    {
                        batchEdits = new Dictionary<int, CellEdit>();
                        edits.Add(box, batchEdits);
                    }
                    batchEdits.TryAdd(index, new CellEdit(index, voxel.Raw, Voxel.Air.Raw));
                    if (aimsAtTarget && position == target)
                        Log.Info($"Removal trace reached target {DescribeCell(target)} from {DescribeCell(start)}.");
                }
                if (aimsAtTarget)
                    Log.Info($"Removal trace from {DescribeCell(start)} stopped at {DescribeCell(stop)}: {reason}.");
                if (track)
                {
                    int distance = Math.Abs(stop.X - target.X) + Math.Abs(stop.Y - target.Y) + Math.Abs(stop.Z - target.Z);
                    if (distance < closestDistance)
                    {
                        closestDistance = distance;
                        closestStop = $"from {DescribeCell(start)} stopped at {DescribeCell(stop)}: {reason}";
                    }
                }
            }
            if (++complete % 32 == 0 || complete == area.CellCount)
                Volatile.Write(ref scanProgress, new ScanProgress(complete, area.CellCount, "surface cells"));
        }

        CheckPlayerZone();
        if (track)
        {
            var box = CameraBox(CameraTile(target));
            bool selected = edits.TryGetValue(box, out var targetEdits) && targetEdits.ContainsKey(IndexAt(box, target));
            Log.Info($"Removal trace result at {DescribeCell(target)}: {(selected ? "included" : "missed")}; " +
                $"{sameHeightSeeds} matching capture seeds at target height; {aimedPaths} horizontal paths intersect the target cell.");
            if (!selected && closestStop is not null)
                Log.Info($"Removal trace nearest stop ({closestDistance} grid steps from target): {closestStop}.");
        }
        var guards = airGuards.Select(pair => new EditBatch(pair.Key, pair.Value
            .Select(index => new CellEdit(index, Voxel.Air.Raw, Voxel.Air.Raw)).ToArray())).ToArray();
        return (edits.Select(pair => new EditBatch(pair.Key, pair.Value.Values.ToArray())).ToArray(), guards);

        void CheckPlayerZone()
        {
            CheckScan(area.Session);
            if (Bases.Of(player)?.Id != zone.Id)
                throw new InvalidOperationException("Stay in the selected Flame Altar build area while previewing.");
        }
    }

    private static bool PassesThroughTarget(CellPos start, Vector3 direction, CellPos target)
    {
        int dx = target.X - start.X;
        int dz = target.Z - start.Z;
        if ((dx != 0 && Math.Sign(dx) != Math.Sign(direction.X)) ||
            (dz != 0 && Math.Sign(dz) != Math.Sign(direction.Z)))
            return false;
        return CellsThroughThickness(start, direction).Take(Math.Abs(dx) + Math.Abs(dz) + 1).Contains(target);
    }

    private static string DescribeCell(CellPos cell)
    {
        var position = Build.CenterOf(cell);
        return $"({position.X:F2}, {position.Y:F2}, {position.Z:F2})";
    }

    // Traverse the horizontal grid from the centre of the captured cell, with no vertical steps.
    private static IEnumerable<CellPos> CellsThroughThickness(CellPos start, Vector3 direction)
    {
        yield return start;
        double horizontal = Math.Sqrt(direction.X * direction.X + direction.Z * direction.Z);
        if (horizontal < 0.001)
            yield break;

        int stepX = Math.Sign(direction.X);
        int stepZ = Math.Sign(direction.Z);
        double intervalX = stepX == 0 ? double.PositiveInfinity : 1.0 / Math.Abs(direction.X);
        double intervalZ = stepZ == 0 ? double.PositiveInfinity : 1.0 / Math.Abs(direction.Z);
        double nextX = intervalX / 2;
        double nextZ = intervalZ / 2;
        int x = start.X;
        int z = start.Z;
        while (true)
        {
            if (nextX <= nextZ)
            {
                x += stepX;
                nextX += intervalX;
            }
            else
            {
                z += stepZ;
                nextZ += intervalZ;
            }
            yield return new CellPos(x, start.Y, z);
        }
    }
}
