using System.Numerics;
using Kiln;

namespace EnshroudedBuildingEditor;

public sealed partial class BuildingEditorMod
{
    private const float CameraRange = 20;
    private const int RaysPerTick = 96;
    private const int CameraBatchEdge = 8;

    private async Task CaptureCameraArea()
    {
        var (player, zone) = RequireBase();
        editingBase = zone.Id;
        long session = Interlocked.Read(ref worldSession);

        Log.Info("Capturing Camera Area.");
        var visual = Camera.GetVisual();
        if (!visual.Ok || visual.Snapshot is not { } view)
            throw new InvalidOperationException($"Camera view unavailable. {visual.Reason}");

        float vertical = MathF.Tan(view.FieldOfViewDegrees * (MathF.PI / 360));
        float horizontal = vertical * view.AspectRatio;
        float range = Math.Min(CameraRange, view.FarPlane);
        if (!float.IsFinite(horizontal) || horizontal <= 0 || !float.IsFinite(vertical) || vertical <= 0 ||
            !float.IsFinite(view.NearPlane) || view.NearPlane < 0 || !float.IsFinite(range) || range <= view.NearPlane)
            throw new InvalidOperationException("The rendered camera has an invalid view.");

        // Keep the centre ray and increase density for wider views, within a fixed per-capture budget.
        int columns = SampleCount(horizontal, range, 121);
        int rows = SampleCount(vertical, range, 81);
        var hits = new Dictionary<CellPos, Voxel>();
        var directions = new Dictionary<CellPos, Vector3>();
        int rays = 0;
        int totalRays = columns * rows;
        Volatile.Write(ref status, "Capturing Camera Area…");
        Volatile.Write(ref scanProgress, new ScanProgress(0, totalRays, "samples"));
        for (int y = 0; y < rows; y++)
        for (int x = 0; x < columns; x++)
        {
            var slope = new Vector3(horizontal * (2f * x / (columns - 1) - 1),
                vertical * (2f * y / (rows - 1) - 1), 1);
            var direction = Vector3.Normalize(Vector3.Transform(slope, view.Pose.Rotation));
            float near = view.NearPlane * slope.Length();
            if (near < range)
            {
                var hit = Build.FindWall(Along(view.Pose.Position, direction, near),
                    Along(view.Pose.Position, direction, range), FindWallFlags.Terrain);
                // The first hit blocks the ray even when it lies outside the editable build area.
                if (hit.Info is { } block && InScope(zone.Id, null, block.Center))
                {
                    var voxel = Voxel.Of(block.Material, block.Fill);
                    if (HasMaterial(voxel))
                    {
                        var cell = Build.CellOf(block.Center);
                        if (hits.TryAdd(cell, voxel))
                            directions.Add(cell, direction);
                    }
                }
            }

            if (++rays % RaysPerTick == 0 || rays == totalRays)
            {
                Volatile.Write(ref scanProgress, new ScanProgress(rays, totalRays, "samples"));
                await Context.Scheduler.NextTick();
                CheckScan(session);
                if (Bases.Of(player)?.Id != zone.Id)
                    throw new InvalidOperationException("Stay in the selected Flame Altar build area while capturing.");
            }
        }

        var batches = hits.GroupBy(hit => new CellPos(
            hit.Key.X & -CameraBatchEdge, hit.Key.Y & -CameraBatchEdge, hit.Key.Z & -CameraBatchEdge))
            .Select(group =>
            {
                var start = group.Key;
                var box = new CellBox(start.X, start.Y, start.Z, CameraBatchEdge, CameraBatchEdge, CameraBatchEdge);
                var cells = group.Select(hit =>
                {
                    int index = (hit.Key.X - start.X) + (hit.Key.Y - start.Y) * CameraBatchEdge +
                        (hit.Key.Z - start.Z) * CameraBatchEdge * CameraBatchEdge;
                    return new CellEdit(index, hit.Value.Raw, hit.Value.Raw);
                }).ToArray();
                return new EditBatch(box, cells);
            }).ToArray();

        await ScanCapturedArea(new CameraSelection(session, zone.Id, batches, hits.Count, [], directions));
    }

    private static HashSet<CellPos>? CameraCells(CameraSelection? area) =>
        area?.Batches.SelectMany(batch => batch.Cells.Select(cell => CellAt(batch.Box, cell.Index))).ToHashSet();

    private static CellPos CameraTile(CellPos position) =>
        new(position.X & -CameraBatchEdge, position.Y & -CameraBatchEdge, position.Z & -CameraBatchEdge);

    private static CellBox CameraBox(CellPos start) =>
        new(start.X, start.Y, start.Z, CameraBatchEdge, CameraBatchEdge, CameraBatchEdge);

    private async Task ScanCapturedArea(CameraSelection area)
    {
        var (player, zone) = RequireBase();
        if (zone.Id != area.Base)
            throw new InvalidOperationException("Return to the captured Flame Altar area or recapture the view.");
        var visible = CameraCells(area)!;
        var cleanupCells = visible;
        AltarArea? unseenAltar = null;
        if (includeUnseen)
        {
            if (unseenBoundary == 0)
                unseenAltar = ResolveAltarSelection(Scope.CurrentAltar, player, zone, area.Session).Altar;
            var connected = await TraceConnectedMaterial(null, area.Batches, player, zone, area.Session, unseenAltar);
            cleanupCells = connected.SelectMany(batch => batch.Cells.Select(cell => CellAt(batch.Box, cell.Index)))
                .ToHashSet();
            cleanupCells.UnionWith(visible.Where(cell => unseenAltar is null || unseenAltar.Contains(Build.CenterOf(cell))));
        }

        var tiles = new HashSet<CellPos>();
        foreach (var cell in cleanupCells.Concat(visible))
        {
            tiles.Add(CameraTile(cell));
            foreach (var (x, y, z) in AdjacentFaces)
                tiles.Add(CameraTile(new CellPos(cell.X + x, cell.Y + y, cell.Z + z)));
        }

        var captured = area.Batches.ToDictionary(batch => new CellPos(batch.Box.X, batch.Box.Y, batch.Box.Z));
        var snapshots = new List<EditBatch>();
        var ids = new HashSet<byte>();
        var cleanup = new List<CleanupBatch>();
        int complete = 0;
        Volatile.Write(ref status, "Scanning captured surfaces for materials and cleanup effects…");
        foreach (var tile in tiles)
        {
            var core = CameraBox(tile);
            var padded = Pad(core);
            var cells = await Build.ReadAsync(padded, ReadTimeout);
            CheckScan(area.Session);
            if (Bases.Of(player)?.Id != area.Base)
                throw new InvalidOperationException("Stay in the selected Flame Altar build area while scanning.");

            ScanAreaBatch(core, padded, cells, area.Base, unseenAltar, cleanupCells, ids, cleanup, visible);
            if (captured.TryGetValue(tile, out var original))
            {
                snapshots.Add(original with
                {
                    Cells = original.Cells.Select(hit =>
                    {
                        ushort raw = cells[IndexAt(padded, CellAt(core, hit.Index))].Raw;
                        return hit with { Before = raw, After = raw };
                    }).ToArray()
                });
            }

            Volatile.Write(ref scanProgress, new ScanProgress(++complete, tiles.Count, "batches"));
            await Context.Scheduler.NextTick();
        }
        if (ids.Count != 0 || cleanup.Count != 0)
            await TryLoadScanCatalog();

        CheckScan(area.Session);
        if (Bases.Of(player) is not { } currentZone || currentZone.Id != area.Base ||
            (unseenAltar is not null && !ReadAltarAreas(currentZone).Contains(unseenAltar)))
            throw new InvalidOperationException("Stay in the selected Flame Altar build area while scanning.");
        PublishCleanup(cleanup);
        Volatile.Write(ref cameraArea, area with
        {
            Batches = snapshots.ToArray(),
            MaterialIds = ids.ToArray(),
            CleanupCells = cleanupCells,
            UnseenAltar = unseenAltar
        });
        Volatile.Write(ref needsRefresh, false);
        Volatile.Write(ref status, visible.Count == 0 ? "No editable surfaces within 20 m. Frame a closer surface and recapture." :
            $"Captured {visible.Count:N0} surface cells. Found {ids.Count:N0} materials and {cleanup.Sum(batch => batch.Matches.Length):N0} cleanup effects.");
    }

    private static int SampleCount(float slope, float range, int maximum) =>
        2 * (int)Math.Clamp(MathF.Ceiling(slope * range / 0.25f), 1, (maximum - 1) / 2) + 1;

    private static WorldPosition Along(WorldPosition origin, Vector3 direction, float distance) =>
        new(origin.X + direction.X * distance, origin.Y + direction.Y * distance, origin.Z + direction.Z * distance);
}
