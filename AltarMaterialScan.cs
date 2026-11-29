using Kiln;

namespace EnshroudedBuildingEditor;

public sealed partial class BuildingEditorMod
{
    private static AltarSelection ResolveAltarSelection(Scope selection, EntityId player, BaseInfo zone, long session)
    {
        AltarArea? altar = null;
        if (selection == Scope.CurrentAltar)
        {
            var areas = ReadAltarAreas(zone);
            if (!World.TryGetPosition(player, out var position))
                throw new InvalidOperationException("The player's position is unavailable.");

            altar = areas.Where(area => area.Contains(position))
                .OrderBy(area => area.DistanceSquared(position)).FirstOrDefault()
                ?? throw new InvalidOperationException("Stand inside the Flame Altar area you want to scan.");
        }

        return new AltarSelection(session, zone.Id, selection, altar,
            Build.CellOf(altar?.Min ?? zone.Min), Build.CellOf(altar?.Max ?? zone.Max), []);
    }

    private async Task ScanAltarMaterials(Scope selection, AltarSelection? selected = null)
    {
        Volatile.Write(ref preview, null);
        var (player, zone) = RequireBase();
        long session = Interlocked.Read(ref worldSession);
        var scan = selected ?? ResolveAltarSelection(selection, player, zone, session);
        ValidateAltarScan(scan, zone, session);
        var boxes = Boxes(scan.Min, scan.Max);
        int total = boxes.Count();
        int complete = 0;
        var ids = new HashSet<byte>();
        var cleanup = new List<CleanupBatch>();

        Volatile.Write(ref status, $"Scanning {Scopes[(int)selection]} for materials and cleanup effects…");
        Volatile.Write(ref scanProgress, new ScanProgress(0, total, "batches"));
        foreach (var box in boxes)
        {
            var padded = Pad(box);
            var cells = await Build.ReadAsync(padded, ReadTimeout);
            CheckScan(session);
            if (Bases.Of(player)?.Id != zone.Id)
                throw new InvalidOperationException("Stay in the selected Flame Altar build area while scanning.");

            ScanAreaBatch(box, padded, cells, zone.Id, scan.Altar, null, ids, cleanup);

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
        Volatile.Write(ref altarScan, scan with { MaterialIds = ids.ToArray() });
        Volatile.Write(ref needsRefresh, false);
        Volatile.Write(ref status, $"Found {ids.Count:N0} materials and {cleanup.Sum(batch => batch.Matches.Length):N0} cleanup effects.");
    }

    private static void ValidateAltarScan(AltarSelection scan, BaseInfo zone, long session)
    {
        if (scan.Session != session || scan.Base != zone.Id ||
            (scan.Altar is { } altar
                ? !ReadAltarAreas(zone).Contains(altar)
                : scan.Min != Build.CellOf(zone.Min) || scan.Max != Build.CellOf(zone.Max)))
            throw new InvalidOperationException("The selected Flame Altar area changed. Scan the area again.");
    }
}
