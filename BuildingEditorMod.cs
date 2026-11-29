using Kiln;

namespace EnshroudedBuildingEditor;

public sealed partial class BuildingEditorMod : Mod
{
    private enum Scope { CameraArea, CurrentAltar, AdjoiningAltars }
    private enum MaterialField { None, Source, Destination }

    private static readonly string[] Scopes = ["Camera Area", "Current Flame Altar", "All adjoining Flame Altars"];
    private static readonly string[] Actions = ["Replace", "Remove"];
    private const byte PinkShroudSlimeId = 94;
    private static readonly HashSet<byte> ExcludedReplacementMaterials =
        [24, 35, 48, 50, 68, 82, 83, 84, 85, 98, 116, 187, 188, 189, 190];
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    private int scope, tab, action, source, destination, pending;
    private bool includeUnseen, needsRefresh;
    private MaterialField materialField;
    private string materialFilter = "";
    private long worldSession;
    private string status = "Choose an area and scan it before editing.";
    private MaterialCatalog? materials;
    private CameraSelection? cameraArea;
    private AltarSelection? altarScan;
    private byte[]? displayedIds;
    private MaterialChoice[]? displayedCatalog;
    private MaterialChoice[]? areaPicker;
    private EditPlan? preview;
    private EditPlan? undo;
    private ScanProgress? scanProgress;
    private ScanCancellation? activeScan;

    private sealed class ScanCancellation
    {
        private int requested;
        public bool IsRequested => Volatile.Read(ref requested) != 0;
        public void Request() => Volatile.Write(ref requested, 1);
    }

    private sealed record ScanProgress(int Complete, int Total, string Unit);

    private sealed record MaterialChoice(byte Id, string Label, ItemId Icon, bool UsesFallbackName = false);
    private sealed record MaterialCatalog(MaterialChoice[] Sources, MaterialChoice[] Destinations);
    private sealed record Selection(Scope Scope, byte Source, byte Destination, bool Remove, CameraSelection? Area, AltarSelection? AltarScan, bool IncludeUnseen);
    private sealed record CameraSelection(long Session, BaseId Base, EditBatch[] Batches, int CellCount, byte[] MaterialIds);
    private sealed record AltarSelection(long Session, BaseId Base, Scope Scope, AltarArea? Altar,
        CellPos Min, CellPos Max, byte[] MaterialIds);
    private sealed record EditPlan(long Session, BaseId Base, AltarArea? Altar, string Description, EditBatch[] Batches, bool Connected, bool Cleanup = false, HashSet<CellPos>? Visible = null)
    {
        public int Count => Batches.Sum(batch => batch.Cells.Length);
    }
    private sealed record EditBatch(CellBox Box, CellEdit[] Cells);
    private readonly record struct CellEdit(int Index, ushort Before, ushort After, byte GrowthOwner = 0);

    public override void OnLoad()
    {
        if (!Ui.Available)
            return;

        LoadFallbackIcons();

        var screen = Ui.Screen("Building Editor", Draw, new UiScreenOptions
        {
            Width = 690,
            Height = 440,
            Resizable = true,
            CloseOnEscape = true
        });
        KeyBindings.Register("enshrouded-building-editor.toggle-editor", "F7", () =>
        {
            if (screen.IsOpen)
                return;

            if ((Scope)Volatile.Read(ref scope) == Scope.CameraArea && Volatile.Read(ref cameraArea) is null)
                QueueScopeScan(Scope.CameraArea);
            materialField = MaterialField.None;
            showHelp = false;
            screen.Open();
        }, "Open Building Editor", "Building Editor");
    }

    [Subscribe]
    private void OnServerStopping(ServerStoppingEvent _)
    {
        Interlocked.Increment(ref worldSession);
        Volatile.Read(ref activeScan)?.Request();
        Volatile.Write(ref preview, null);
        Volatile.Write(ref undo, null);
        Volatile.Write(ref cameraArea, null);
        Volatile.Write(ref altarScan, null);
        Volatile.Write(ref cleanupResults, null);
        Volatile.Write(ref needsRefresh, false);
    }

    private void Draw(UiDraw ui)
    {
        if (ui.Button(showHelp ? "Back to Building Editor" : "Help"))
            showHelp = !showHelp;
        if (showHelp)
        {
            DrawHelp(ui);
            return;
        }

        ui.TextWrapped("Edit inside a Flame Altar build area in a locally hosted world.");
        ui.Separator();

        bool busy = Volatile.Read(ref pending) != 0;
        var catalog = Volatile.Read(ref materials);
        var picker = catalog?.Sources;
        var targets = catalog?.Destinations;
        var plan = Volatile.Read(ref preview);
        var previousEdit = Volatile.Read(ref undo);
        long session = Interlocked.Read(ref worldSession);

        var area = Volatile.Read(ref cameraArea);
        if (area?.Session != session)
            area = null;

        if (!busy)
        {
            bool scopeChanged = materialField == MaterialField.None && ui.Combo("Area", ref scope, Scopes);
            var selectedScope = (Scope)scope;
            bool isCameraArea = selectedScope == Scope.CameraArea;
            var scanned = Volatile.Read(ref altarScan);
            if (scanned?.Session != session || scanned.Scope != selectedScope)
                scanned = null;

            if (materialField == MaterialField.None)
            {
                if (scopeChanged)
                {
                    Volatile.Write(ref preview, null);
                    Volatile.Write(ref cleanupResults, null);
                    Volatile.Write(ref cameraArea, null);
                    Volatile.Write(ref altarScan, null);
                    Volatile.Write(ref needsRefresh, false);
                    area = null;
                    scanned = null;
                }

                bool hasArea = isCameraArea ? area is not null : scanned is not null;
                if (ui.Button(hasArea && isCameraArea ? "Recapture view" : "Scan area"))
                {
                    QueueScopeScan(selectedScope);
                    return;
                }
                if (hasArea && Volatile.Read(ref needsRefresh) && ui.Button("Refresh selected area"))
                {
                    if (isCameraArea)
                        Queue(() => ScanCapturedArea(area!), cancelableScan: true);
                    else
                        Queue(() => ScanAltarMaterials(selectedScope, scanned), cancelableScan: true);
                    return;
                }

                if (hasArea && !Volatile.Read(ref needsRefresh) &&
                    Volatile.Read(ref cleanupResults) is { } results && ui.BeginTabBar("building-editor-tabs"))
                {
                    if (ui.BeginTab("Materials"))
                    {
                        SelectTab(0);
                        DrawMaterials();
                        ui.EndTab();
                    }
                    if (ui.BeginTab("Decay & Overgrowth"))
                    {
                        SelectTab(1);
                        DrawCleanup(ui, results, area, scanned);
                        ui.EndTab();
                    }
                    ui.EndTabBar();
                }

                plan = Volatile.Read(ref preview);
                if (Volatile.Read(ref pending) == 0 && plan is { Count: > 0 } && plan.Session == session &&
                    ui.Button(previousEdit?.Session == session ? "Apply edit and replace undo history" : "Apply edit"))
                {
                    Volatile.Write(ref preview, null);
                    Queue(() => ExecuteEdit(plan, restoring: false));
                }
                if (previousEdit?.Session == session)
                {
                    ui.TextWrapped($"Undo available: {previousEdit.Description}");
                    if (ui.Button("Undo last edit") && Volatile.Read(ref pending) == 0)
                    {
                        Volatile.Write(ref preview, null);
                        Queue(() => ExecuteEdit(previousEdit, restoring: true));
                    }
                }
            }
            else
            {
                DrawMaterials();
            }

            void DrawMaterials()
            {
                bool changed = false;
                if (isCameraArea && materialField == MaterialField.None)
                {
                    if (area is not null)
                        ui.TextWrapped($"Captured {area.CellCount:N0} visible surface cells.");
                    changed |= ui.Checkbox("Include Unseen Adjoining Material", ref includeUnseen);
                    if (includeUnseen)
                        ui.TextWrapped("Follows connected cells of the chosen material within this altar group.");
                }
                var ids = isCameraArea ? area?.MaterialIds : scanned?.MaterialIds;
                if (!ReferenceEquals(ids, displayedIds) || !ReferenceEquals(picker, displayedCatalog))
                {
                    displayedIds = ids;
                    displayedCatalog = picker;
                    areaPicker = ids is { Length: > 0 }
                        ? MakePicker(ids.Select(id => FindMaterial(id, picker)))
                        : null;
                    source = 0;
                }
                string sourceLabel = action == 0 ? "From material" : "Material to remove";
                if (materialField != MaterialField.None)
                {
                    var choices = materialField == MaterialField.Source ? areaPicker : targets;
                    string label = materialField == MaterialField.Source ? sourceLabel : "To material";
                    ref int selected = ref (materialField == MaterialField.Source ? ref source : ref destination);
                    if (choices is null)
                    {
                        materialField = MaterialField.None;
                    }
                    else if (DrawMaterialList(ui, label, choices, ref selected))
                    {
                        Volatile.Write(ref preview, null);
                        Volatile.Write(ref status, "Preview the updated selection.");
                    }
                    return;
                }
                changed |= ui.Combo("Action", ref action, Actions);
                if (areaPicker is not null)
                    DrawMaterialField(ui, action == 0 ? "From material" : "Material to remove",
                        MaterialField.Source, areaPicker[source]);
                if (action == 0 && targets is { Length: > 1 } && areaPicker is not null)
                    DrawMaterialField(ui, "To material", MaterialField.Destination, targets[destination]);
                if (changed)
                {
                    Volatile.Write(ref preview, null);
                    Volatile.Write(ref status, "Preview the updated selection.");
                }

                if (picker is null && action == 0 && areaPicker is not null &&
                    ui.Button("Load material list"))
                    Queue(LoadMaterials);
                string? previewRequirement = null;
                if (areaPicker is null)
                    previewRequirement = "No editable materials found in the selected area.";
                else if (source == 0)
                    previewRequirement = action == 0 ? "Select From material." : "Select Material to remove.";
                else if (action == 0 && targets is { Length: <= 1 })
                    previewRequirement = "No replacement materials are available.";
                else if (action == 0 && targets is null)
                    previewRequirement = "Load the material list to select To material.";
                else if (action == 0 && destination == 0)
                    previewRequirement = "Select To material.";
                else if (action == 0 && areaPicker[source].Id == targets![destination].Id)
                    previewRequirement = "Select a different To material.";
                if (previewRequirement is not null)
                    ui.TextWrapped(previewRequirement);
                if (ui.Button("Preview edit"))
                {
                    if (previewRequirement is not null)
                    {
                        Volatile.Write(ref status, previewRequirement);
                    }
                    else if (areaPicker is not null)
                    {
                        var selection = new Selection(selectedScope, areaPicker[source].Id,
                            targets?[destination].Id ?? 0, action == 1, area, scanned, isCameraArea && includeUnseen);
                        Volatile.Write(ref preview, null);
                        Queue(() => PreviewEdit(selection), cancelableScan: true);
                    }
                }            }
        }

        else if (Volatile.Read(ref activeScan) is { } scan)
        {
            ui.TextWrapped("Press Esc to keep playing while the scan runs. Reopen Building Editor to review it.");
            if (scan.IsRequested)
                ui.Text("Aborting scan after the current batch…");
            else if (ui.Button("Abort scan"))
                scan.Request();
        }

        ui.Separator();
        if (Volatile.Read(ref scanProgress) is { Total: > 0 } progress)
            ui.Progress((float)progress.Complete / progress.Total, $"{progress.Complete:N0} / {progress.Total:N0} {progress.Unit}", -1);
        ui.TextWrapped(Volatile.Read(ref status));
        if (plan?.Session == session && !busy)
            ui.TextWrapped(plan.Description + $" — {plan.Count:N0} voxel cells.");
    }

    private void SelectTab(int selected)
    {
        if (tab == selected)
            return;
        tab = selected;
        Volatile.Write(ref preview, null);
    }

    private void QueueScopeScan(Scope selection)
    {
        if (selection == Scope.CameraArea)
            Queue(CaptureCameraArea, cancelableScan: true);
        else
            Queue(() => ScanAltarMaterials(selection), cancelableScan: true);
    }

    private void Queue(Func<Task> job, bool cancelableScan = false)
    {
        if (!Lifecycle.IsServerRunning)
        {
            Volatile.Write(ref status, "Open a locally hosted world first.");
            return;
        }

        long session = Interlocked.Read(ref worldSession);
        if (Interlocked.CompareExchange(ref pending, 1, 0) != 0)
            return;

        var scan = cancelableScan ? new ScanCancellation() : null;
        Volatile.Write(ref activeScan, scan);
        Volatile.Write(ref status, "Waiting for a world tick…");
        Context.Scheduler.Post(() => _ = RunJob(session, job, scan));
    }

    private async Task RunJob(long session, Func<Task> job, ScanCancellation? scan)
    {
        try
        {
            CheckScan(session);
            await job();
        }
        catch (Exception) when (scan?.IsRequested == true)
        {
            Volatile.Write(ref status, "Scan aborted. Choose a scope or start another scan.");
        }
        catch (KilnUnavailableException ex)
        {
            Log.Info($"Building Editor capability unavailable: {ex.Message}");
            Volatile.Write(ref status, $"A required Kiln capability is unavailable. {ex.Message}");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Building Editor operation stopped");
            Volatile.Write(ref status, $"Stopped. {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref scanProgress, null);
            Volatile.Write(ref activeScan, null);
            Volatile.Write(ref pending, 0);
        }
    }

    private void CheckScan(long session)
    {
        CheckSession(session);
        if (Volatile.Read(ref activeScan)?.IsRequested == true)
            throw new OperationCanceledException();
    }

    private async Task LoadMaterials()
    {
        await LoadCatalog();
        Volatile.Write(ref status, "Choose the material and preview the edit.");
    }

    private async Task TryLoadScanCatalog()
    {
        if (Volatile.Read(ref materials) is not null)
            return;
        try
        {
            await LoadCatalog();
        }
        catch (Exception ex)
        {
            Log.Info($"Material names unavailable during area scan: {ex.Message}");
        }
    }

    private async Task LoadCatalog()
    {
        RequireWorld();
        var catalog = await Content.LoadVoxelMaterialsAsync(Game.Language, CancellationToken.None);
        if (!catalog.Available && !string.Equals(Game.Language, "en-us", StringComparison.OrdinalIgnoreCase))
            catalog = await Content.LoadVoxelMaterialsAsync("en-us", CancellationToken.None);
        if (!catalog.Available)
            throw new InvalidOperationException($"Material list unavailable. {catalog.Reason}");

        var choices = Enumerable.Range(1, 255).Select(catalog.Get).OfType<VoxelMaterial>()
            .Select(material =>
            {
                byte id = (byte)material.CellId;
                string? name = material.Label;
                bool isDropMaterial = material.LabelSource == VoxelMaterialLabelSource.LootItem;
                if (FallbackMaterialName(id) is not null && (string.IsNullOrWhiteSpace(name) ||
                    material.LabelSource != VoxelMaterialLabelSource.PlacingItem))
                    name = null;
                else if (!string.IsNullOrWhiteSpace(name) && isDropMaterial)
                    name = $"Drops {name}";
                else if (string.IsNullOrWhiteSpace(name) && material.Name != $"Cell{id}")
                    name = material.Name;

                bool hasPlacingItem = material.PlacingItems.Count != 0;
                ItemId icon = hasPlacingItem ? material.PlacingItems[0] :
                    FallbackMaterialName(id) is null ? material.LootItem : default;
                return CreateMaterialChoice(id, name, icon, isDropMaterial);
            }).ToArray();
        Volatile.Write(ref materials, new MaterialCatalog(
            MakePicker(choices),
            MakePicker(choices.Where(choice => !ExcludedReplacementMaterials.Contains(choice.Id)))));
    }

    private static MaterialChoice[] MakePicker(IEnumerable<MaterialChoice> choices) =>
        [new MaterialChoice(0, "Choose a material", default),
            .. choices.OrderBy(choice => choice.Label, StringComparer.CurrentCultureIgnoreCase)];

    private string MaterialName(byte id) => FindMaterial(id, Volatile.Read(ref materials)?.Sources).Label;

    private static MaterialChoice FindMaterial(byte id, MaterialChoice[]? picker) =>
        (picker is null ? null : Array.Find(picker, choice => choice.Id == id))
            ?? CreateMaterialChoice(id, null, default);

    private static MaterialChoice CreateMaterialChoice(byte id, string? name, ItemId icon, bool isDropMaterial = false)
    {
        if (id == PinkShroudSlimeId)
            name = "Pink Shroud Slime";

        string? fallbackName = string.IsNullOrWhiteSpace(name) ? FallbackMaterialName(id) : null;
        string displayName = string.IsNullOrWhiteSpace(name) ? "Unnamed material" : name;
        if (fallbackName is not null)
            displayName = $"{fallbackName}*";
        string kind = id < 128 ? "Terrain" : "Building";
        if (isDropMaterial)
            kind = "Material";
        return new MaterialChoice(id, $"{kind} · {displayName} ({id})", icon, fallbackName is not null);
    }

    private static string? FallbackMaterialName(byte id) => FallbackMaterialNames.GetValueOrDefault(id);
}
