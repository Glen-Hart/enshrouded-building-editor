using System.IO.Compression;
using System.Numerics;
using Kiln;

namespace EnshroudedBuildingEditor;

public sealed partial class BuildingEditorMod
{
    private string probeStatus = "";
    private int probePending;
    private string? probeReport;
    private string probeExportStatus = "";

    private void DrawAimProbe(UiDraw ui)
    {
        ui.TextWrapped(Volatile.Read(ref probeStatus));
        ui.Separator();
        ui.TextWrapped("To report an issue, aim at the affected material and reopen Aim Probe. Select Save diagnostic ZIP, then attach the ZIP from the path below to your support message. Include what you expected and what happened.");

        if (Volatile.Read(ref probeReport) is { } report && ui.Button("Save diagnostic ZIP"))
        {
            try
            {
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "Building Editor Diagnostics");
                Directory.CreateDirectory(folder);
                string path = Path.Combine(folder, $"building-editor-probe-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.zip");
                using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
                using (var writer = new StreamWriter(zip.CreateEntry("aim-probe.txt").Open()))
                    writer.Write(report);
                Volatile.Write(ref probeExportStatus, $"Saved to {path}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Volatile.Write(ref probeExportStatus, $"Could not save the diagnostic ZIP. {ex.Message}");
            }
        }

        ui.TextWrapped(Volatile.Read(ref probeExportStatus));
    }

    private void QueueAimProbe()
    {
        if (Interlocked.CompareExchange(ref probePending, 1, 0) != 0)
            return;

        Volatile.Write(ref probeReport, null);
        Volatile.Write(ref probeExportStatus, "");
        int depth = Volatile.Read(ref horizontalDepth) + 1;
        string settingsSummary = $"Area: {Scopes[Volatile.Read(ref scope)]}; include unseen: {includeUnseen}; " +
            $"unseen boundary: {UnseenBoundaries[unseenBoundary]}; remove all depth: {removeAllDepth}; air allowance: {depth - 1}.";
        if (!Lifecycle.IsServerRunning)
        {
            const string message = "Open a locally hosted world first.";
            Volatile.Write(ref probeStatus, message);
            Volatile.Write(ref probeReport, $"{ProbeHeader(settingsSummary)}{message}");
            Volatile.Write(ref probePending, 0);
            return;
        }

        long session = Interlocked.Read(ref worldSession);
        Volatile.Write(ref probeStatus, "Reading the centre of the camera view…");
        Context.Scheduler.Post(() => _ = ReadAimProbe(session, depth, settingsSummary));
    }

    private static string ProbeHeader(string settingsSummary) =>
        $"Building Editor {typeof(BuildingEditorMod).Assembly.GetName().Version} aim probe\n" +
        $"Captured at {DateTime.UtcNow:O}\n{settingsSummary}\n\n";

    private async Task ReadAimProbe(long session, int depth, string settingsSummary)
    {
        var report = new System.Text.StringBuilder(ProbeHeader(settingsSummary));
        void Record(string line)
        {
            Log.Info(line);
            report.AppendLine(line);
        }

        try
        {
            CheckSession(session);
            var visual = Camera.GetVisual();
            if (!visual.Ok || visual.Snapshot is not { } view)
                throw new InvalidOperationException($"Camera view unavailable. {visual.Reason}");

            float range = Math.Min(CameraRange, view.FarPlane);
            if (!float.IsFinite(view.NearPlane) || view.NearPlane < 0 || !float.IsFinite(range) || range <= view.NearPlane)
                throw new InvalidOperationException("The rendered camera has an invalid view.");

            var direction = Vector3.Normalize(Vector3.Transform(Vector3.UnitZ, view.Pose.Rotation));
            var hit = Build.FindWall(Along(view.Pose.Position, direction, view.NearPlane),
                Along(view.Pose.Position, direction, range), FindWallFlags.Terrain);
            if (hit.Info is not { } block)
                throw new InvalidOperationException($"No voxel hit within {range:0.#} m. {hit.Reason}");

            const int radius = 3;
            const int edge = radius * 2 + 1;
            var centre = Build.CellOf(block.Center);
            var path = CellsThroughThickness(centre, direction).Take(depth + 1).ToArray();
            var last = path[^1];
            int minX = Math.Min(centre.X - radius, last.X);
            int maxX = Math.Max(centre.X + radius, last.X);
            int minZ = Math.Min(centre.Z - radius, last.Z);
            int maxZ = Math.Max(centre.Z + radius, last.Z);
            var box = new CellBox(minX, centre.Y - radius, minZ, maxX - minX + 1, edge, maxZ - minZ + 1);
            var cells = await Build.ReadAsync(box, ReadTimeout);
            CheckSession(session);

            if (Volatile.Read(ref materials) is null)
                await TryLoadScanCatalog();
            CheckSession(session);

            var voxel = cells[IndexAt(box, centre)];
            ushort rayRaw = Voxel.Of(block.Material, block.Fill).Raw;
            string reading = $"Centre hit at ({block.Center.X:F2}, {block.Center.Y:F2}, {block.Center.Z:F2}). " +
                $"Ray: {block.Kind}, material {block.Material}, fill {block.Fill}, raw 0x{rayRaw:X4}. " +
                $"Cell readback: {(voxel.Material == 0 ? "Air or air marker" : MaterialName(voxel.Material))} " +
                $"(ID {voxel.Material}), fill {voxel.Fill}, raw 0x{voxel.Raw:X4}.";
            Record($"Aim probe: {reading}");
            var materialIds = new List<string>();
            for (int step = 1; step < path.Length; step++)
            {
                var position = path[step];
                var behind = cells[IndexAt(box, position)];
                materialIds.Add(behind.Raw == Voxel.Air.Raw ? "air" : behind.Material.ToString());
                Record($"Aim probe horizontal step {step}/{depth} at cell ({position.X}, {position.Y}, {position.Z}): " +
                    $"material {behind.Material}, fill {behind.Fill}, raw 0x{behind.Raw:X4}.");
            }
            for (int index = 0; index < cells.Length; index++)
            {
                var neighbor = cells[index];
                if (neighbor.Raw == Voxel.Air.Raw)
                    continue;
                var position = CellAt(box, index);
                if (Math.Abs(position.X - centre.X) > radius || Math.Abs(position.Z - centre.Z) > radius)
                    continue;
                string growth = IsAirGrowth(neighbor) ? $" ({GrowthNames[neighbor.Fill - 1]} air marker)" : "";
                Record($"Aim probe offset ({position.X - centre.X}, {position.Y - centre.Y}, {position.Z - centre.Z}): " +
                    $"material {neighbor.Material}, fill {neighbor.Fill}, raw 0x{neighbor.Raw:X4}{growth}.");
            }
            string horizontal = materialIds.Count == 0 ? "The camera was aimed vertically." :
                $"Next {materialIds.Count} cells at the same height, by material ID: {string.Join(" → ", materialIds)}.";
            Volatile.Write(ref probeStatus, $"{reading}\n{horizontal}\nLogged cell readings to kiln.log.");
        }
        catch (Exception ex)
        {
            Log.Info($"Aim probe stopped: {ex.Message}");
            report.AppendLine(ex is InvalidOperationException ? ex.Message : $"Aim probe stopped: {ex.GetType().Name}.");
            Volatile.Write(ref probeStatus, ex.Message);
        }
        finally
        {
            Volatile.Write(ref probeReport, report.ToString());
            Volatile.Write(ref probePending, 0);
        }
    }
}
