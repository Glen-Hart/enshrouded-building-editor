using Kiln;
using BaseIdComponent = Kiln.Ecs.BaseIdComponent;
using TriggerShape = Kiln.Ecs.TriggerShape;

namespace EnshroudedBuildingEditor;

public sealed partial class BuildingEditorMod
{
    private const int BatchEdge = 16;

    private sealed record AltarArea(BaseId Id, WorldPosition Centre, WorldPosition Min, WorldPosition Max)
    {
        public bool Contains(WorldPosition p) =>
            p.X >= Min.X && p.X <= Max.X && p.Y >= Min.Y && p.Y <= Max.Y && p.Z >= Min.Z && p.Z <= Max.Z;

        public double DistanceSquared(WorldPosition p) =>
            Math.Pow(p.X - Centre.X, 2) + Math.Pow(p.Y - Centre.Y, 2) + Math.Pow(p.Z - Centre.Z, 2);
    }

    private static void RequireWorld()
    {
        if (!Lifecycle.IsServerRunning)
            throw new InvalidOperationException("Open a locally hosted world first.");
    }

    private static (EntityId Player, BaseInfo Base) RequireBase()
    {
        RequireWorld();
        var players = Players.All.Take(2).ToArray();
        if (players.Length != 1 || Bases.Of(players[0].Entity) is not { } area || area.Altars.Count == 0)
            throw new InvalidOperationException("Stand inside a Flame Altar build area in a locally hosted world with one player.");
        return (players[0].Entity, area);
    }

    private static AltarArea[] ReadAltarAreas(BaseInfo zone)
    {
        if (zone.Altars.Count == 1)
            return [new AltarArea(zone.Altars[0].Id, default, zone.Min, zone.Max)];

        var components = zone.Altars.Select(altar =>
        {
            if (!World.TryGetPosition(altar.Entity, out var position) ||
                !World.TryRead(altar.Entity, BaseIdComponent.Name, out BaseIdComponent component))
                throw new InvalidOperationException("An adjoining altar's build area is unavailable.");
            World.TryRead(altar.Entity, TriggerShape.Name, out TriggerShape trigger);
            return (altar.Id, Position: position, Size: component.buildZoneSize,
                Trigger: new WorldPosition(trigger.rangeX, trigger.rangeY, trigger.rangeZ));
        }).ToArray();

        // Match the individual altar extents against the merged bounds exposed by the game.
        foreach (var (scale, useTrigger) in new[] { (0.5, false), (1.0, false), (0.5, true) })
        {
            var areas = new List<AltarArea>();
            foreach (var a in components)
            {
                var radius = new WorldPosition(a.Size.x * scale, a.Size.y * scale, a.Size.z * scale);
                if (useTrigger || !Positive(radius))
                    radius = a.Trigger;
                if (!Positive(radius))
                    break;

                var p = a.Position;
                areas.Add(new AltarArea(a.Id, p,
                    new WorldPosition(p.X - radius.X, p.Y - radius.Y, p.Z - radius.Z),
                    new WorldPosition(p.X + radius.X, p.Y + radius.Y, p.Z + radius.Z)));
            }

            const double tolerance = 0.51;
            if (areas.Count == components.Length &&
                Math.Abs(areas.Min(a => a.Min.X) - zone.Min.X) <= tolerance &&
                Math.Abs(areas.Min(a => a.Min.Y) - zone.Min.Y) <= tolerance &&
                Math.Abs(areas.Min(a => a.Min.Z) - zone.Min.Z) <= tolerance &&
                Math.Abs(areas.Max(a => a.Max.X) - zone.Max.X) <= tolerance &&
                Math.Abs(areas.Max(a => a.Max.Y) - zone.Max.Y) <= tolerance &&
                Math.Abs(areas.Max(a => a.Max.Z) - zone.Max.Z) <= tolerance)
                return areas.ToArray();
        }

        throw new InvalidOperationException("The individual Flame Altar bounds could not be verified.");

        static bool Positive(WorldPosition p) => double.IsFinite(p.X) && double.IsFinite(p.Y) &&
            double.IsFinite(p.Z) && p.X > 0 && p.Y > 0 && p.Z > 0;
    }

    private static IEnumerable<CellBox> Boxes(CellPos min, CellPos max, int batchEdge)
    {
        for (int z = min.Z; z <= max.Z; z += batchEdge)
        for (int y = min.Y; y <= max.Y; y += batchEdge)
        for (int x = min.X; x <= max.X; x += batchEdge)
            yield return new CellBox(x, y, z,
                Math.Min(batchEdge, max.X - x + 1), Math.Min(batchEdge, max.Y - y + 1),
                Math.Min(batchEdge, max.Z - z + 1));
    }



    private static CellPos CellAt(CellBox box, int index) =>
        new(box.X + index % box.SizeX, box.Y + index / box.SizeX % box.SizeY,
            box.Z + index / (box.SizeX * box.SizeY));

    private static WorldPosition PositionAt(CellBox box, int index) => Build.CenterOf(CellAt(box, index));

    private static bool InScope(BaseId area, AltarArea? altar, WorldPosition position) =>
        (altar is null || altar.Contains(position)) && Bases.At(position)?.Id == area;

    private void CheckSession(long session)
    {
        if (!Lifecycle.IsServerRunning || Interlocked.Read(ref worldSession) != session)
            throw new InvalidOperationException("The hosted world changed.");
    }

    private static bool HasMaterial(Voxel cell) =>
        cell.Material != 0 && (cell.IsBuilding || cell.Fill != 0);

    private async Task RunMaterialEdit(Selection selection)
    {
        var plan = await PrepareMaterialEdit(selection);
        CheckScan(plan.Session);
        if (plan.Count == 0)
        {
            Volatile.Write(ref status, "No matching cells found.");
            return;
        }

        var scan = Interlocked.Exchange(ref activeScan, null);
        if (scan?.IsRequested == true)
            throw new OperationCanceledException();
        Volatile.Write(ref scanProgress, null);
        Volatile.Write(ref status, selection.Remove ? "Applying removal…" : "Applying substitution…");
        await ExecuteEdit(plan, restoring: false);
    }

    private async Task<EditPlan> PrepareMaterialEdit(Selection selection)
    {
        var (player, zone) = RequireBase();
        long session = Interlocked.Read(ref worldSession);
        byte material = selection.Source;
        byte[] selectedMaterials = selection.RemovalMaterials ?? [material];
        var selectedIds = selectedMaterials.ToHashSet();
        if (selectedIds.Count == 0 || selectedIds.Contains(0))
            throw new InvalidOperationException(selection.Remove ? "Select at least one material to remove." : "Select From material.");
        if (!selection.Remove && selection.Destination == 0)
            throw new InvalidOperationException("Select To material.");
        if (!selection.Remove && material != EggMaterialId && material == selection.Destination)
            throw new InvalidOperationException("Choose a different To material.");

        if (selection.Scope != Scope.CameraArea)
        {
            if (selection.AltarScan is not { } scanned || !selectedIds.IsSubsetOf(scanned.MaterialIds.Select(MaterialSelectionId)))
                throw new InvalidOperationException("Scan the selected Flame Altar area and choose a material.");

            ValidateAltarScan(scanned, zone, session);
            var altarBatches = await PreviewAltarMaterials(selection, scanned, selectedIds, player);
            ValidateAltarScan(scanned, RequireBase().Base, session);
            string altarLabel = scanned.Altar is not null ? Scopes[1] : $"{zone.Altars.Count} Flame Altar(s)";
            return CreateMaterialPlan(selection, session, zone.Id, scanned.Altar, altarLabel, altarBatches);
        }

        if (selection.Area is not { } camera || camera.Session != session || camera.Base != zone.Id ||
            !selectedIds.IsSubsetOf(camera.MaterialIds.Select(MaterialSelectionId)))
            throw new InvalidOperationException("Capture Camera Area in this Flame Altar area and choose a captured material.");

        if (selection.IncludeUnseen || selection.ThicknessAirGap >= 0)
        {
            var unseenAltar = selection.IncludeUnseen ? camera.UnseenAltar : null;
            if (unseenAltar is not null && !ReadAltarAreas(zone).Contains(unseenAltar))
                throw new InvalidOperationException("The selected Flame Altar changed. Refresh the Camera Area scan.");
            var expandedBatches = new List<EditBatch>();
            var guards = new List<EditBatch>();
            foreach (byte id in selectedMaterials)
            {
                if (selection.IncludeUnseen)
                    expandedBatches.AddRange(await TraceConnectedMaterial(selection with { Source = id },
                        camera.Batches, player, zone, session, unseenAltar));
                else
                {
                    var (edits, airGuards) = await PreviewRemovalThroughThickness(camera, id,
                        selection.ThicknessAirGap, player, zone);
                    expandedBatches.AddRange(edits);
                    guards.AddRange(airGuards);
                }
            }
            string expandedLabel = selection.IncludeUnseen
                ? $"Camera Area · {UnseenBoundaries[unseenAltar is null ? 1 : 0]}"
                : $"Camera Area · Horizontal air allowance {selection.ThicknessAirGap:N0}";
            return CreateMaterialPlan(selection, session, zone.Id, unseenAltar, expandedLabel,
                MergeBatches(expandedBatches), MergeBatches(guards, uniqueIndices: false));
        }

        var batches = new List<EditBatch>();
        int count = 0;
        int batchIndex = 0;
        int totalBatches = camera.Batches.Length;
        Volatile.Write(ref status, "Scanning for matching cells…");
        Volatile.Write(ref scanProgress, new ScanProgress(0, totalBatches, "batches"));
        foreach (var captured in camera.Batches)
        {
            var box = captured.Box;
            var current = await Build.ReadAsync(box, ReadTimeout);
            CheckScan(session);
            if (Bases.Of(player)?.Id != zone.Id)
                throw new InvalidOperationException("Stay in the selected Flame Altar build area while the edit is prepared.");

            var edits = new List<CellEdit>();
            foreach (var hit in captured.Cells)
            {
                var cell = current[hit.Index];
                if (cell.Raw == hit.Before && selectedIds.Contains(MaterialSelectionId(cell.Material)) &&
                    HasMaterial(cell) && InScope(zone.Id, null, PositionAt(box, hit.Index)))
                {
                    ushort after = Replacement(cell, selection);
                    if (after != cell.Raw)
                        edits.Add(new CellEdit(hit.Index, cell.Raw, after));
                }
            }

            if (edits.Count != 0)
                batches.Add(new EditBatch(box, edits.ToArray()));
            count += edits.Count;
            Volatile.Write(ref scanProgress, new ScanProgress(++batchIndex, totalBatches, "batches"));
            Volatile.Write(ref status, $"Scanning… {count:N0} matching cells.");
            await Context.Scheduler.NextTick();
        }

        return CreateMaterialPlan(selection, session, zone.Id, null, Scopes[0], batches.ToArray());
    }

    private static EditBatch[] MergeBatches(List<EditBatch> batches, bool uniqueIndices = true)
    {
        var merged = new List<EditBatch>();
        foreach (var group in batches.GroupBy(batch => batch.Box))
        {
            if (group.Count() == 1)
            {
                merged.Add(group.First());
                continue;
            }
            var cells = new Dictionary<int, CellEdit>();
            foreach (var cell in group.SelectMany(batch => batch.Cells))
            {
                if (!cells.TryAdd(cell.Index, cell) && uniqueIndices)
                    throw new InvalidOperationException("A cell changed materials while preparing the edit. Try the edit again.");
            }
            merged.Add(new EditBatch(group.Key, cells.Values.ToArray()));
        }
        return merged.ToArray();
    }

    private EditPlan CreateMaterialPlan(Selection selection, long session, BaseId zone, AltarArea? altar,
        string label, EditBatch[] batches, EditBatch[]? airGuards = null)
    {
        string action = selection.RemovalMaterials switch
        {
            [var material] => $"Remove {MaterialName(material)}",
            { } materials => $"Remove {materials.Length:N0} materials",
            null => $"Replace {MaterialName(selection.Source)} with {MaterialName(selection.Destination)}"
        };
        return new EditPlan(session, zone, altar, $"{action} · {label}", batches,
            selection.IncludeUnseen || selection.ThicknessAirGap >= 0, AirGuards: airGuards);
    }

    private static ushort Replacement(Voxel source, Selection selection)
    {
        if (selection.Remove)
            return Voxel.Air.Raw;

        bool destinationIsBuilding = selection.Destination >= 128;
        byte fill = source.IsBuilding == destinationIsBuilding ? source.Fill :
            destinationIsBuilding ? (byte)0 : (byte)255;
        return Voxel.Of(selection.Destination, fill).Raw;
    }

    private async Task ExecuteEdit(EditPlan plan, bool restoring)
    {
        CheckSession(plan.Session);
        if (plan.Connected && !restoring)
            await CheckConnectedSelection(plan);

        var remaining = restoring ? plan.Batches.ToList() : new List<EditBatch>();
        var lastUndo = Volatile.Read(ref undo);
        bool canRefreshScan = !restoring && !Volatile.Read(ref needsRefresh) && Volatile.Read(ref altarScan) is not null;
        int total = plan.Count;
        int changed = 0;
        try
        {
            foreach (var batch in plan.Batches)
            {
                var current = await Build.ReadAsync(batch.Box, ReadTimeout);
                CheckSession(plan.Session);
                var (player, zone) = RequireBase();
                if (zone.Id != plan.Base ||
                    (plan.Altar is { } altar && !ReadAltarAreas(zone).Contains(altar)))
                    throw new InvalidOperationException("Return to the original Flame Altar area. Its build bounds must still match.");

                if (plan.Connected && !restoring && batch.Cells.Any(cell =>
                    current[cell.Index].Raw != cell.Before || !InScope(plan.Base, plan.Altar, PositionAt(batch.Box, cell.Index))))
                    throw new InvalidOperationException("The connected material changed while applying. Refresh the selected area before trying again.");

                var replacement = (Voxel[])current.Clone();
                var mask = new bool[current.Length];
                var valid = new List<CellEdit>();
                var retry = new List<CellEdit>();
                foreach (var edit in batch.Cells)
                {
                    if (!InScope(zone.Id, plan.Altar, PositionAt(batch.Box, edit.Index)))
                    {
                        if (restoring)
                            retry.Add(edit);
                        continue;
                    }

                    if (current[edit.Index].Raw != (restoring ? edit.After : edit.Before))
                        continue;
                    if (plan.Cleanup && !restoring && !CleanupStillValid(plan, batch.Box, current, edit))
                        continue;
                    replacement[edit.Index] = new Voxel(restoring ? edit.Before : edit.After);
                    mask[edit.Index] = true;
                    valid.Add(edit);
                }

                if (valid.Count != 0)
                {
                    // Keep enough information to undo a partial write even if readback throws.
                    if (!restoring)
                        remaining.Add(batch with { Cells = valid.ToArray() });

                    Volatile.Write(ref needsRefresh, true);

                    var write = Build.WriteIfUnchanged(batch.Box, replacement, current, new BuildOptions
                    {
                        Actor = player,
                        Flags = BuildFlags.RespectZones | BuildFlags.InBases,
                        Journal = false
                    }, mask);
                    if (write.Refused)
                        Log.Info($"Building Editor write refused ({write.Refusal}).");

                    var readback = Build.Read(batch.Box);
                    var verified = valid.Where(edit => readback[edit.Index].Raw == replacement[edit.Index].Raw).ToArray();
                    changed += verified.Length;

                    if (restoring)
                        retry.AddRange(valid.Where(edit => readback[edit.Index].Raw == edit.After));
                    else
                    {
                        remaining.RemoveAt(remaining.Count - 1);
                        if (verified.Length != 0)
                            remaining.Add(batch with { Cells = verified });
                    }

                    if (plan.Connected && !restoring && verified.Length != valid.Count)
                        throw new InvalidOperationException("Part of the connected edit could not be verified. Refresh the selected area before trying again.");
                }

                if (restoring)
                {
                    remaining.Remove(batch);
                    if (retry.Count != 0)
                        remaining.Add(batch with { Cells = retry.ToArray() });
                }

                Volatile.Write(ref status, $"{(restoring ? "Undoing" : "Applying")}… {changed:N0} cells updated.");
                await Context.Scheduler.NextTick();
            }

            CheckSession(plan.Session);
            if (canRefreshScan && changed == total && changed != 0)
            {
                try
                {
                    await RefreshAltarAfterEdit(plan, remaining);
                }
                catch (Exception ex) when (Interlocked.Read(ref worldSession) == plan.Session)
                {
                    Log.Info($"Altar scan needs a full refresh after editing: {ex.Message}");
                }
            }

            Volatile.Write(ref status, $"{(restoring ? "Restored" : "Updated")} {changed:N0} of {total:N0} cells. " +
                $"Skipped {total - changed:N0} cells.");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"{changed:N0} cell updates verified before stopping. {ex.Message}", ex);
        }
        finally
        {
            var history = remaining.Count != 0 ? plan with { Batches = remaining.ToArray() } :
                restoring ? null : lastUndo;
            if (Interlocked.Read(ref worldSession) == plan.Session)
                Volatile.Write(ref undo, history);
        }
    }
}
