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
        [24, 35, 48, 50, 187, 188, 189, 190];
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    private int scope, action, source, destination, pending;
    private bool includeUnseen, needsRefresh;
    private bool removeAllDepth = true;
    private const int DefaultHorizontalDepth = 5;
    private int horizontalDepth = DefaultHorizontalDepth;
    private const int MaxHorizontalDepth = 24;
    private const string HorizontalDepthKey = "horizontalAirDepth";
    private const string RemoveAllDepthKey = "removeAllDepth";
    private const string UnseenBoundaryKey = "unseenBoundary";
    private const string DefaultAreaKey = "defaultArea";
    private int defaultArea;
    private static readonly string[] UnseenBoundaries = ["Current Flame Altar", "All adjoining Flame Altars"];
    private int unseenBoundary;
    private ModConfig<EditorSettings> settings = null!;
    private string? settingsError;

    public sealed class EditorSettings
    {
        [ConfigKey(DefaultAreaKey)]
        [Range(0, 2)]
        public int DefaultArea { get; set; }

        [ConfigKey(UnseenBoundaryKey)]
        [Range(0, 1)]
        public int UnseenBoundary { get; set; }

        [ConfigKey(RemoveAllDepthKey)]
        public bool RemoveAllDepth { get; set; } = true;

        [ConfigKey(HorizontalDepthKey)]
        [Range(0, MaxHorizontalDepth)]
        public int HorizontalAirDepth { get; set; } = DefaultHorizontalDepth;
    }
    private MaterialField materialField;
    private string materialFilter = "";
    private string removalFilter = "";
    private readonly HashSet<byte> removalMaterials = [];
    private long worldSession;
    private long displayedSession;
    private BaseId? editingBase;
    private string status = "Choose an area and scan it before editing.";
    private MaterialCatalog? materials;
    private CameraSelection? cameraArea;
    private AltarSelection? altarScan;
    private byte[]? displayedIds;
    private MaterialChoice[]? displayedCatalog;
    private MaterialChoice[]? areaPicker;
    private EditPlan? undo;
    private ScanProgress? scanProgress;
    private ScanCancellation? activeScan;

    private sealed class ScanCancellation
    {
        private int requested;
        private readonly long started = System.Diagnostics.Stopwatch.GetTimestamp();
        public TimeSpan Elapsed => System.Diagnostics.Stopwatch.GetElapsedTime(started);
        public bool IsRequested => Volatile.Read(ref requested) != 0;
        public void Request() => Volatile.Write(ref requested, 1);
    }

    private sealed record ScanProgress(int Complete, int Total, string Unit);

    private sealed record MaterialChoice(byte Id, string Label, ItemId Icon, bool UsesFallbackName = false);
    private sealed record MaterialCatalog(MaterialChoice[] Sources, MaterialChoice[] Destinations);
    private sealed record Selection(Scope Scope, byte Source, byte Destination, byte[]? RemovalMaterials,
        CameraSelection? Area, AltarSelection? AltarScan, bool IncludeUnseen, int ThicknessAirGap)
    {
        public bool Remove => RemovalMaterials is not null;
    }
    private sealed record CameraSelection(long Session, BaseId Base, EditBatch[] Batches, int CellCount,
        byte[] MaterialIds, Dictionary<CellPos, System.Numerics.Vector3> Directions,
        HashSet<CellPos>? CleanupCells = null, AltarArea? UnseenAltar = null);
    private sealed record AltarSelection(long Session, BaseId Base, Scope Scope, AltarArea? Altar,
        CellPos Min, CellPos Max, byte[] MaterialIds, AltarMaterialBatch[] MaterialBatches);
    private sealed record AltarMaterialBatch(CellBox Box, ushort[] RawCells, byte[] MaterialIds);
    private sealed record EditPlan(long Session, BaseId Base, AltarArea? Altar, string Description, EditBatch[] Batches,
        bool Connected, bool Cleanup = false, HashSet<CellPos>? Visible = null, EditBatch[]? AirGuards = null)
    {
        public int Count => Batches.Sum(batch => batch.Cells.Length);
    }

    private sealed record EditBatch(CellBox Box, CellEdit[] Cells);
    private readonly record struct CellEdit(int Index, ushort Before, ushort After, byte GrowthOwner = 0);

    public override void OnLoad()
    {
        if (!Ui.Available)
            return;

        settings = Config.Register<EditorSettings>(ConfigKind.Client);
        defaultArea = Math.Clamp(settings.Value.DefaultArea, 0, Scopes.Length - 1);
        Volatile.Write(ref scope, defaultArea);
        removeAllDepth = settings.Value.RemoveAllDepth;
        unseenBoundary = settings.Value.UnseenBoundary;
        Volatile.Write(ref horizontalDepth, settings.Value.HorizontalAirDepth);
        LoadFallbackIcons();
        Context.Tick.Pre += CheckEditingBase;

        UiScreen? screen = null;
        void CloseEditor() => screen?.Close();
        screen = Ui.Screen("Building Editor", ui => Draw(ui, CloseEditor), new UiScreenOptions
        {
            Width = 900,
            Height = 600,
            Resizable = true,
            CloseOnEscape = true
        });
        void OpenEditor()
        {
            if (screen.IsOpen)
                return;

            if ((Scope)Volatile.Read(ref scope) == Scope.CameraArea && Volatile.Read(ref cameraArea) is null)
                QueueCameraScan();
            materialField = MaterialField.None;
            showHelp = false;
            screen.Open();
        }

        KeyBindings.Register("enshrouded-building-editor.toggle-editor", "F7", OpenEditor,
            "Open Building Editor", "Building Editor");
        KeyBindings.Register("enshrouded-building-editor.controller-editor", "Pad:LB+RB+Y", OpenEditor,
            "Open Building Editor (controller)", "Building Editor");
        Ui.Menus.Add(MenuLocation.PauseMenu, "Building Editor", OpenEditor);

        UiScreen? probe = null;
        probe = Ui.Screen("Aim Probe", ui =>
        {
            if (ui.Button("Close"))
            {
                probe?.Close();
                return;
            }

            DrawAimProbe(ui);
        }, new UiScreenOptions
        {
            Width = 660,
            Height = 330,
            Resizable = true,
            CloseOnEscape = true
        });
        void OpenAimProbe()
        {
            QueueAimProbe();
            if (!probe.IsOpen)
                probe.Open();
        }

        KeyBindings.Register("enshrouded-building-editor.aim-probe", "Shift+F7", OpenAimProbe,
            "Read aimed voxel", "Building Editor");
        KeyBindings.Register("enshrouded-building-editor.controller-probe", "Pad:LB+RB+X", OpenAimProbe,
            "Read aimed voxel (controller)", "Building Editor");
    }

    [Subscribe]
    private void OnServerStopping(ServerStoppingEvent _)
    {
        Volatile.Write(ref scope, Volatile.Read(ref defaultArea));
        ResetEditingArea("Choose an area and scan it before editing.");
    }

    private void CheckEditingBase(in TickInfo _)
    {
        if (editingBase is not { } expected || !Lifecycle.IsServerRunning ||
            !Capabilities.Is("kiln.players") || !Capabilities.Is("stations.read"))
            return;

        foreach (var player in Players.All)
        {
            if (Bases.Of(player.Entity)?.Id == expected)
                return;
            break;
        }

        ResetEditingArea("You left the adjoining Flame Altar area. Scan again to edit.");
    }

    private void ResetEditingArea(string message)
    {
        editingBase = null;
        Interlocked.Increment(ref worldSession);
        Volatile.Read(ref activeScan)?.Request();
        Volatile.Write(ref undo, null);
        Volatile.Write(ref cameraArea, null);
        Volatile.Write(ref altarScan, null);
        Volatile.Write(ref cleanupResults, null);
        Volatile.Write(ref needsRefresh, false);
        Volatile.Write(ref status, message);
    }

    private void Draw(UiDraw ui, Action closeEditor)
    {
        if (ui.Button("Close"))
        {
            closeEditor();
            return;
        }

        ui.SameLine();
        string helpLabel = showHelp ? "Back to Building Editor" : "Help";
        var cursor = ui.Cursor;
        float buttonWidth = Math.Min(cursor.AvailWidth, ui.MeasureText(helpLabel, 0).Width + cursor.FontSize);
        ui.SetCursor(cursor.X + cursor.AvailWidth - buttonWidth, cursor.Y);
        if (ui.Button(helpLabel, buttonWidth))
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
        var previousEdit = Volatile.Read(ref undo);
        long session = Interlocked.Read(ref worldSession);
        if (displayedSession != session)
        {
            displayedSession = session;
            materialField = MaterialField.None;
            materialFilter = "";
            removalFilter = "";
            removalMaterials.Clear();
            source = 0;
            destination = 0;
        }

        var area = Volatile.Read(ref cameraArea);
        if (area?.Session != session)
            area = null;

        if (!busy)
        {
            bool visible = ui.BeginChild("building-editor-controls", 0, 0);
            try
            {
                if (visible)
                    DrawEditingControls();
            }
            finally
            {
                ui.EndChild();
            }
            return;
        }

        void DrawEditingControls()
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
                    Volatile.Write(ref cleanupResults, null);
                    Volatile.Write(ref cameraArea, null);
                    Volatile.Write(ref altarScan, null);
                    Volatile.Write(ref needsRefresh, false);
                    area = null;
                    scanned = null;
                }

                bool hasArea = isCameraArea ? area is not null : scanned is not null;
                if (isCameraArea)
                {
                    if (area is not null)
                        ui.TextWrapped($"Captured {area.CellCount:N0} visible surface cells.");
                    if (ui.Checkbox("Include Unseen Adjoining Material", ref includeUnseen) && area is not null)
                    {
                        Volatile.Write(ref needsRefresh, true);
                        Queue(() => ScanCapturedArea(area), cancelableScan: true);
                        return;
                    }
                    if (includeUnseen)
                        ui.TextWrapped($"Both tabs follow face-connected cells of the same material within {UnseenBoundaries[unseenBoundary]}.");
                }

                bool materialScanReady = hasArea && !Volatile.Read(ref needsRefresh);
                var results = materialScanReady ? Volatile.Read(ref cleanupResults) : null;
                bool refreshRequired = hasArea && (!materialScanReady || results is null);
                if (isCameraArea)
                {
                    if (ui.Button(hasArea ? "Recapture view" : "Scan area"))
                    {
                        QueueCameraScan();
                        return;
                    }
                    if (refreshRequired && ui.Button("Refresh selected area"))
                    {
                        Queue(() => ScanCapturedArea(area!), cancelableScan: true);
                        return;
                    }
                }
                else if (ui.Button(refreshRequired ? "Refresh selected area" : "Scan area"))
                {
                    Queue(() => ScanAltarMaterials(selectedScope),
                        cancelableScan: true);
                    return;
                }

                if (ui.BeginTabBar("building-editor-tabs"))
                {
                    if (ui.BeginTab("Materials Substitution"))
                    {
                        if (materialScanReady)
                            DrawMaterials();
                        else
                            DrawScanRequirement();
                        ui.EndTab();
                    }
                    if (ui.BeginTab("Decay & Overgrowth"))
                    {
                        if (results is not null)
                            DrawCleanup(ui, results, area, scanned, previousEdit?.Session == session);
                        else
                            DrawScanRequirement();
                        ui.EndTab();
                    }
                    if (ui.BeginTab("Settings"))
                    {
                        DrawSettings(ui, isCameraArea ? area : null);
                        ui.EndTab();
                    }
                    ui.EndTabBar();
                }

                void DrawScanRequirement() =>
                    ui.TextWrapped(hasArea ? "Refresh selected area before editing." : "Scan the selected area before editing.");
                if (previousEdit?.Session == session)
                {
                    ui.TextWrapped($"Undo available: {previousEdit.Description}");
                    if (DrawActionButton(ui, "Undo last edit", highlighted: true) && Volatile.Read(ref pending) == 0)
                    {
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
                var ids = isCameraArea ? area?.MaterialIds : scanned?.MaterialIds;
                if (!ReferenceEquals(ids, displayedIds) || !ReferenceEquals(picker, displayedCatalog))
                {
                    if (!ReferenceEquals(ids, displayedIds))
                        removalMaterials.Clear();
                    displayedIds = ids;
                    displayedCatalog = picker;
                    areaPicker = ids is { Length: > 0 }
                        ? MakePicker(ids.Select(MaterialSelectionId).Distinct().Select(id => FindMaterial(id, picker)))
                        : null;
                    source = 0;
                }
                if (materialField != MaterialField.None)
                {
                    var choices = materialField == MaterialField.Source ? areaPicker : targets;
                    string label = materialField == MaterialField.Source ? "From material" : "To material";
                    ref int selected = ref (materialField == MaterialField.Source ? ref source : ref destination);
                    if (choices is null)
                    {
                        materialField = MaterialField.None;
                    }
                    else if (DrawMaterialList(ui, label, choices, ref selected))
                    {
                        Volatile.Write(ref status, "Review the updated selection.");
                    }
                    return;
                }
                changed |= ui.Combo("Action", ref action, Actions);
                if (areaPicker is not null && action == 0)
                    DrawMaterialField(ui, "From material", MaterialField.Source, areaPicker[source]);
                else if (areaPicker is not null)
                    changed |= DrawRemovalMaterials(ui, areaPicker);
                if (action == 0 && targets is { Length: > 1 } && areaPicker is not null)
                    DrawMaterialField(ui, "To material", MaterialField.Destination, targets[destination]);
                if (changed)
                {
                    Volatile.Write(ref status, "Review the updated selection.");
                }

                if (picker is null && action == 0 && areaPicker is not null &&
                    ui.Button("Load material list"))
                    Queue(LoadMaterials);
                string? editRequirement = null;
                if (areaPicker is null)
                    editRequirement = "No editable materials found in the selected area.";
                else if (action == 1 && removalMaterials.Count == 0)
                    editRequirement = "Select at least one material to remove.";
                else if (action == 0 && source == 0)
                    editRequirement = "Select From material.";
                else if (action == 0 && targets is { Length: <= 1 })
                    editRequirement = "No replacement materials are available.";
                else if (action == 0 && targets is null)
                    editRequirement = "Load the material list to select To material.";
                else if (action == 0 && destination == 0)
                    editRequirement = "Select To material.";
                else if (action == 0 && areaPicker[source].Id != EggMaterialId && areaPicker[source].Id == targets![destination].Id)
                    editRequirement = "Select a different To material.";
                if (editRequirement is not null)
                    ui.TextWrapped(editRequirement);
                if (editRequirement is null && previousEdit?.Session == session)
                    ui.TextWrapped("This edit replaces the previous Undo when cells are updated.");
                if (ui.Button(action == 1 ? "Perform Removal" : "Perform Substitution"))
                {
                    if (editRequirement is not null)
                    {
                        Volatile.Write(ref status, editRequirement);
                    }
                    else if (areaPicker is not null)
                    {
                        byte[]? toRemove = action == 1
                            ? areaPicker.Where(choice => removalMaterials.Contains(choice.Id)).Select(choice => choice.Id).ToArray()
                            : null;
                        var selection = new Selection(selectedScope, areaPicker[source].Id,
                            targets?[destination].Id ?? 0, toRemove, area, scanned, isCameraArea && includeUnseen,
                            isCameraArea && action == 1 && !includeUnseen && removeAllDepth ? horizontalDepth : -1);
                        Queue(() => RunMaterialEdit(selection), cancelableScan: true);
                    }
                }
            }
            ui.Separator();
            ui.TextWrapped(Volatile.Read(ref status));
        }

        if (Volatile.Read(ref activeScan) is { } scan)
        {
            ui.Text($"Elapsed {scan.Elapsed:hh\\:mm\\:ss}");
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
    }

    private void DrawSettings(UiDraw ui, CameraSelection? area)
    {
        int depth = Volatile.Read(ref horizontalDepth);
        ui.Separator("General");
        int selectedDefault = Volatile.Read(ref defaultArea);
        if (ui.Combo("Default area", ref selectedDefault, Scopes))
        {
            Volatile.Write(ref defaultArea, selectedDefault);
            SaveSetting(DefaultAreaKey, selectedDefault);
        }
        ui.TextWrapped("Starts the next world session in this scan mode.");

        ui.Separator("Camera Area Mode");
        if (ui.Combo("Unseen Adjoining boundary", ref unseenBoundary, UnseenBoundaries))
        {
            SaveSetting(UnseenBoundaryKey, unseenBoundary);
            if (includeUnseen && area is not null)
            {
                Volatile.Write(ref needsRefresh, true);
                Queue(() => ScanCapturedArea(area), cancelableScan: true);
            }
        }
        if (ui.Checkbox("Remove all depth of the selected material", ref removeAllDepth))
            SaveSetting(RemoveAllDepthKey, removeAllDepth);
        ui.TextWrapped("Applies to Camera Area removal when Include Unseen Adjoining Material is off.");
        ui.Text("Horizontal Air Depth to keep searching:");
        bool changed = ui.Slider("##horizontal-depth", ref depth, 0, MaxHorizontalDepth);
        if (changed)
            Volatile.Write(ref horizontalDepth, depth);
        var sliderState = ui.LastItemState;
        if ((sliderState & UiItemState.DeactivatedAfterEdit) != 0 ||
            (changed && (sliderState & UiItemState.Active) == 0))
            SaveSetting(HorizontalDepthKey, depth);
        ui.TextWrapped("Maximum consecutive air cells the removal can cross at the same height.");
        if (Volatile.Read(ref settingsError) is { } message)
            ui.TextWrapped(message);
    }

    private void SaveSetting(string key, object value)
    {
        Context.Scheduler.Post(() =>
        {
            bool saved = settings.TrySet(key, value, out var error);
            Volatile.Write(ref settingsError, saved ? null : $"Could not save Building Editor settings. {error}");
        });
    }

    private void QueueCameraScan() => Queue(CaptureCameraArea, cancelableScan: true);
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
        catch (Exception) when (Interlocked.Read(ref worldSession) != session)
        {
            // The area reset already set the status for this operation.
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
        Volatile.Write(ref status, "Choose the materials for substitution or removal.");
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
            .Where(material => MaterialSelectionId((byte)material.CellId) == material.CellId)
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

    private string MaterialName(byte id) => FindMaterial(MaterialSelectionId(id), Volatile.Read(ref materials)?.Sources).Label;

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
        return new MaterialChoice(id, $"{kind} · {displayName}", icon, fallbackName is not null);
    }

    private static string? FallbackMaterialName(byte id) => FallbackMaterialNames.GetValueOrDefault(id);
}
