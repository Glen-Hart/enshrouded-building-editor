using Kiln;

namespace EnshroudedBuildingEditor;

public sealed partial class BuildingEditorMod
{
    private const int AltarBatchEdge = 32;

    private static AltarSelection ResolveAltarSelection(Scope selection, EntityId player, BaseInfo zone, long session)
    {
        AltarArea? altar = null;
        if (selection == Scope.CurrentAltar)
        {
            altar = FindCurrentAltar(player, zone)
                ?? throw new InvalidOperationException("Stand inside the Flame Altar area you want to scan.");
        }

        return new AltarSelection(session, zone.Id, selection, altar,
            Build.CellOf(altar?.Min ?? zone.Min), Build.CellOf(altar?.Max ?? zone.Max), [], []);
    }

    private static AltarArea? FindCurrentAltar(EntityId player, BaseInfo zone)
    {
        if (!World.TryGetPosition(player, out var position))
            throw new InvalidOperationException("The player's position is unavailable.");

        return ReadAltarAreas(zone).Where(area => area.Contains(position))
            .OrderBy(area => area.DistanceSquared(position)).FirstOrDefault();
    }

    private async Task ScanAltarMaterials(Scope selection)
    {
        Volatile.Write(ref altarScan, null);
        Volatile.Write(ref cleanupResults, null);
        var (player, zone) = RequireBase();
        editingBase = zone.Id;
        long session = Interlocked.Read(ref worldSession);
        var scan = ResolveAltarSelection(selection, player, zone, session);
        ValidateAltarScan(scan, zone, session);
        var boxes = Boxes(scan.Min, scan.Max, AltarBatchEdge);
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        int total = boxes.Count();
        int complete = 0;
        var ids = new HashSet<byte>();
        var batchIds = new HashSet<byte>();
        var materialBatches = new List<AltarMaterialBatch>();
        var cleanup = new List<CleanupBatch>();

        Volatile.Write(ref status, L("altar_scan", ScopeLabels()[(int)selection], AltarBatchEdge));
        Volatile.Write(ref scanProgress, new ScanProgress(0, total, "batches"));
        foreach (var box in boxes)
        {
            var padded = Pad(box);
            var cells = await Build.ReadAsync(padded, ReadTimeout);
            CheckScan(session);
            if (Bases.Of(player)?.Id != zone.Id)
                throw new InvalidOperationException("Stay in the selected Flame Altar build area while scanning.");

            var rawCells = new ushort[box.SizeX * box.SizeY * box.SizeZ];
            batchIds.Clear();
            ScanAreaBatch(box, padded, cells, zone.Id, scan.Altar, null, batchIds, cleanup, materialSnapshot: rawCells);
            if (batchIds.Count != 0)
            {
                materialBatches.Add(new AltarMaterialBatch(box, rawCells, batchIds.ToArray()));
                ids.UnionWith(batchIds);
            }

            Volatile.Write(ref scanProgress, new ScanProgress(++complete, total, "batches"));
            await Context.Scheduler.NextTick();
        }

        CheckScan(session);
        ValidateAltarScan(scan, RequireBase().Base, session);
        if (ids.Count != 0 || cleanup.Count != 0)
            await TryLoadScanCatalog();

        CheckScan(session);
        ValidateAltarScan(scan, RequireBase().Base, session);
        PublishCleanup(cleanup);
        Volatile.Write(ref altarScan, scan with { MaterialIds = ids.ToArray(), MaterialBatches = materialBatches.ToArray() });
        Volatile.Write(ref needsRefresh, false);
        double seconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
        string summary = $"{AltarBatchEdge}³ scan in {seconds:N2} s · {total:N0} batches · " +
            $"{ids.Select(MaterialSelectionId).Distinct().Count():N0} materials · {cleanup.Sum(batch => batch.Matches.Length):N0} cleanup matches.";
        Volatile.Write(ref status, L("altar_summary", AltarBatchEdge, seconds, total,
            ids.Select(MaterialSelectionId).Distinct().Count(), cleanup.Sum(batch => batch.Matches.Length)));
        Log.Info($"{Scopes[(int)selection]}: {summary}");
    }

    private async Task RefreshAltarAfterEdit(EditPlan plan, List<EditBatch> verifiedBatches)
    {
        var scan = Volatile.Read(ref altarScan);
        var results = Volatile.Read(ref cleanupResults);
        if (scan is null || results is null || scan.Session != plan.Session ||
            scan.Base != plan.Base || scan.Altar != plan.Altar)
            return;

        var affected = new HashSet<CellBox>();
        foreach (var batch in verifiedBatches)
        {
            // Cleanup batches already carry padding. Include neighboring cores that can see the edit.
            var core = plan.Cleanup
                ? new CellBox(batch.Box.X + 1, batch.Box.Y + 1, batch.Box.Z + 1,
                    batch.Box.SizeX - 2, batch.Box.SizeY - 2, batch.Box.SizeZ - 2)
                : batch.Box;
            affected.Add(core);
            foreach (var (x, y, z) in AdjacentFaces)
            {
                int neighborX = core.X + x * AltarBatchEdge;
                int neighborY = core.Y + y * AltarBatchEdge;
                int neighborZ = core.Z + z * AltarBatchEdge;
                if (neighborX < scan.Min.X || neighborX > scan.Max.X ||
                    neighborY < scan.Min.Y || neighborY > scan.Max.Y ||
                    neighborZ < scan.Min.Z || neighborZ > scan.Max.Z)
                    continue;

                affected.Add(new CellBox(neighborX, neighborY, neighborZ,
                    Math.Min(AltarBatchEdge, scan.Max.X - neighborX + 1),
                    Math.Min(AltarBatchEdge, scan.Max.Y - neighborY + 1),
                    Math.Min(AltarBatchEdge, scan.Max.Z - neighborZ + 1)));
            }
        }

        var paddedAffected = affected.Select(Pad).ToHashSet();
        var cleanup = results.Batches.Where(batch => !paddedAffected.Contains(batch.Box)).ToList();
        var materials = scan.MaterialBatches.Where(batch => !affected.Contains(batch.Box)).ToList();
        var batchIds = new HashSet<byte>();
        int complete = 0;
        Volatile.Write(ref status, L("refreshing_edited_altar_batches"));
        Volatile.Write(ref scanProgress, new ScanProgress(0, affected.Count, "batches"));
        foreach (var core in affected)
        {
            var padded = Pad(core);
            var cells = await Build.ReadAsync(padded, ReadTimeout);
            CheckSession(plan.Session);
            var (_, zone) = RequireBase();
            if (zone.Id != scan.Base)
                throw new InvalidOperationException("The selected Flame Altar area changed.");

            var rawCells = new ushort[core.SizeX * core.SizeY * core.SizeZ];
            batchIds.Clear();
            ScanAreaBatch(core, padded, cells, scan.Base, scan.Altar, null, batchIds, cleanup, materialSnapshot: rawCells);
            if (batchIds.Count != 0)
                materials.Add(new AltarMaterialBatch(core, rawCells, batchIds.ToArray()));

            Volatile.Write(ref scanProgress, new ScanProgress(++complete, affected.Count, "batches"));
            await Context.Scheduler.NextTick();
        }

        CheckSession(plan.Session);
        ValidateAltarScan(scan, RequireBase().Base, plan.Session);
        PublishCleanup(cleanup);
        Volatile.Write(ref altarScan, scan with
        {
            MaterialIds = materials.SelectMany(batch => batch.MaterialIds).Distinct().ToArray(),
            MaterialBatches = materials.ToArray()
        });
        Volatile.Write(ref needsRefresh, false);
    }

    private static void ValidateAltarScan(AltarSelection scan, BaseInfo zone, long session)
    {
        if (scan.Session != session || scan.Base != zone.Id ||
            (scan.Altar is { } altar
                ? !ReadAltarAreas(zone).Contains(altar)
                : scan.Min != Build.CellOf(zone.Min) || scan.Max != Build.CellOf(zone.Max)))
            throw new InvalidOperationException("The selected Flame Altar area changed. Scan the area again.");
    }

    private async Task<EditBatch[]> PreviewAltarMaterials(Selection selection, AltarSelection scan,
        HashSet<byte> materials, EntityId player)
    {
        var edits = new List<EditBatch>();
        var batches = scan.MaterialBatches.Where(batch => materials.Overlaps(batch.MaterialIds.Select(MaterialSelectionId))).ToArray();
        Volatile.Write(ref status, L("preparing_the_edit_from_the_altar_scan"));
        for (int batchIndex = 0; batchIndex < batches.Length; batchIndex++)
        {
            var batch = batches[batchIndex];
            var cells = new List<CellEdit>();
            for (int index = 0; index < batch.RawCells.Length; index++)
            {
                var voxel = new Voxel(batch.RawCells[index]);
                if (!materials.Contains(MaterialSelectionId(voxel.Material)))
                    continue;
                ushort after = Replacement(voxel, selection);
                if (after != voxel.Raw)
                    cells.Add(new CellEdit(index, voxel.Raw, after));
            }
            if (cells.Count != 0)
                edits.Add(new EditBatch(batch.Box, cells.ToArray()));

            int complete = batchIndex + 1;
            if (complete % 32 == 0)
            {
                Volatile.Write(ref scanProgress, new ScanProgress(complete, batches.Length, "cached batches"));
                await Context.Scheduler.NextTick();
                CheckScan(scan.Session);
                if (Bases.Of(player)?.Id != scan.Base)
                    throw new InvalidOperationException("Stay in the selected Flame Altar build area while the edit is prepared.");
            }
        }
        return edits.ToArray();
    }
}
