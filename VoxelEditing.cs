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

    private static IEnumerable<CellBox> Boxes(CellPos min, CellPos max)
    {
        for (int z = min.Z; z <= max.Z; z += BatchEdge)
        for (int y = min.Y; y <= max.Y; y += BatchEdge)
        for (int x = min.X; x <= max.X; x += BatchEdge)
            yield return new CellBox(x, y, z,
                Math.Min(BatchEdge, max.X - x + 1), Math.Min(BatchEdge, max.Y - y + 1),
                Math.Min(BatchEdge, max.Z - z + 1));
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

    private async Task PreviewEdit(Selection selection)
    {
        var (player, zone) = RequireBase();
        long session = Interlocked.Read(ref worldSession);
        AltarArea? altar = null;
        byte material = selection.Source;
        if (material == 0 || (!selection.Remove && selection.Destination == 0))
            throw new InvalidOperationException(selection.Remove ? "Select the material to remove." :
                "Select both From material and To material.");
        if (!selection.Remove && material == selection.Destination)
            throw new InvalidOperationException("Choose a different To material.");

        EditBatch[]? captured = null;
        IEnumerable<CellBox> boxes;
        string areaLabel;
        if (selection.Scope == Scope.CameraArea)
        {
            if (selection.Area is not { } area || area.Session != session || area.Base != zone.Id ||
                !area.MaterialIds.Contains(material))
                throw new InvalidOperationException("Capture Camera Area in this Flame Altar area and choose a captured material.");

            captured = area.Batches;
            boxes = captured.Select(batch => batch.Box);
            areaLabel = Scopes[0];
        }
        else
        {
            if (selection.AltarScan is not { } scanned || !scanned.MaterialIds.Contains(material))
                throw new InvalidOperationException("Scan the selected Flame Altar area and choose a material.");

            ValidateAltarScan(scanned, zone, session);
            altar = scanned.Altar;
            boxes = Boxes(scanned.Min, scanned.Max);
            areaLabel = altar is not null ? Scopes[1] : $"{zone.Altars.Count} Flame Altar(s)";
        }

        if (selection.IncludeUnseen && captured is not null)
        {
            var connected = await PreviewConnectedMaterial(selection, captured, player, zone, session);
            PublishPreview(selection, session, zone.Id, null, "Camera Area and connected material", connected);
            return;
        }

        var batches = new List<EditBatch>();
        int count = 0;
        int batchIndex = 0;
        int totalBatches = captured?.Length ?? boxes.Count();
        Volatile.Write(ref status, "Scanning for matching cells…");
        Volatile.Write(ref scanProgress, new ScanProgress(0, totalBatches, "batches"));
        foreach (var box in boxes)
        {
            var current = await Build.ReadAsync(box, ReadTimeout);
            CheckScan(session);
            if (Bases.Of(player)?.Id != zone.Id)
                throw new InvalidOperationException("Stay in the selected Flame Altar build area while the preview runs.");

            var edits = new List<CellEdit>();
            if (captured is not null)
            {
                foreach (var hit in captured[batchIndex].Cells)
                    if (current[hit.Index].Raw == hit.Before)
                        AddMatch(hit.Index);
            }
            else
            {
                for (int i = 0; i < current.Length; i++)
                    AddMatch(i);
            }
            batchIndex++;

            void AddMatch(int index)
            {
                var cell = current[index];
                if (cell.Material == material && HasMaterial(cell) && InScope(zone.Id, altar, PositionAt(box, index)))
                    edits.Add(new CellEdit(index, cell.Raw, Replacement(cell, selection)));
            }

            if (edits.Count != 0)
                batches.Add(new EditBatch(box, edits.ToArray()));
            count += edits.Count;
            Volatile.Write(ref scanProgress, new ScanProgress(batchIndex, totalBatches, "batches"));
            Volatile.Write(ref status, $"Scanning… {count:N0} matching cells.");
            await Context.Scheduler.NextTick();
        }

        PublishPreview(selection, session, zone.Id, altar, areaLabel, batches.ToArray());
    }

    private void PublishPreview(Selection selection, long session, BaseId zone, AltarArea? altar, string label, EditBatch[] batches)
    {
        CheckScan(session);
        string action = selection.Remove ? $"Remove {MaterialName(selection.Source)}" :
            $"Replace {MaterialName(selection.Source)} with {MaterialName(selection.Destination)}";
        Volatile.Write(ref preview, new EditPlan(session, zone, altar, $"{action} · {label}", batches, selection.IncludeUnseen));
        Volatile.Write(ref status, batches.Length == 0 ? "No matching cells found." :
            "Preview ready. Review the material and cell count before applying.");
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
            await CheckConnectedPreview(plan);

        var remaining = restoring ? plan.Batches.ToList() : new List<EditBatch>();
        var lastUndo = Volatile.Read(ref undo);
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
                    current[cell.Index].Raw != cell.Before || !InScope(plan.Base, null, PositionAt(batch.Box, cell.Index))))
                    throw new InvalidOperationException("The connected material changed while applying. Preview again before continuing.");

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
                        throw new InvalidOperationException("Part of the connected edit could not be verified. Preview again before continuing.");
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
