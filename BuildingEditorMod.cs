using Kiln;

namespace EnshroudedBuildingEditor;

public sealed partial class BuildingEditorMod : Mod
{
    private enum Scope { CameraArea, CurrentAltar, AdjoiningAltars }
    private enum MaterialField { None, Source, Destination }

    private static readonly string[] Scopes = ["Camera Area", "Current Flame Altar", "All adjoining Flame Altars"];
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
        [ConfigKey(EditorLanguageKey)]
        [Range(0, LastLanguageOption)]
        public int EditorLanguage { get; set; }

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
    private string status = "";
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

    private sealed record MaterialChoice(byte Id, string Label, ItemId Icon, bool UsesFallbackName = false,
        string? Kind = null, string? DisplayName = null, bool IsDrop = false);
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
        editorLanguage = Math.Clamp(settings.Value.EditorLanguage, 0, Languages.Length);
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
        probe = Ui.Screen(UiText.Of(("en", "Aim Probe"), ("de", "Zielsonde")), ui =>
        {
            if (ui.Button(L("close")))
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
        ResetEditingArea("");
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

        ResetEditingArea(L("you_left_the_adjoining_flame_altar_area_scan_again_to_edit"));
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
        if (ui.Button(L("close")))
        {
            closeEditor();
            return;
        }

        ui.SameLine();
        string helpLabel = showHelp ? L("back_to_building_editor") : L("help");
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

        ui.TextWrapped(L("edit_inside_a_flame_altar_build_area_in_a_locally_hosted_world"));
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
            bool scopeChanged = materialField == MaterialField.None && ui.Combo(L("area"), ref scope, ScopeLabels());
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
                        ui.TextWrapped(L("camera_visible", area.CellCount));
                    if (ui.Checkbox(L("include_unseen_adjoining_material"), ref includeUnseen) && area is not null)
                    {
                        Volatile.Write(ref needsRefresh, true);
                        Queue(() => ScanCapturedArea(area), cancelableScan: true);
                        return;
                    }
                    if (includeUnseen)
                        ui.TextWrapped(L("unseen_explanation", ScopeLabels()[unseenBoundary + 1]));
                }

                bool materialScanReady = hasArea && !Volatile.Read(ref needsRefresh);
                var results = materialScanReady ? Volatile.Read(ref cleanupResults) : null;
                bool refreshRequired = hasArea && (!materialScanReady || results is null);
                if (isCameraArea)
                {
                    if (ui.Button(hasArea ? L("recapture_view") : L("scan_area")))
                    {
                        QueueCameraScan();
                        return;
                    }
                    if (refreshRequired && ui.Button(L("refresh_selected_area")))
                    {
                        Queue(() => ScanCapturedArea(area!), cancelableScan: true);
                        return;
                    }
                }
                else if (ui.Button(refreshRequired ? L("refresh_selected_area") : L("scan_area")))
                {
                    Queue(() => ScanAltarMaterials(selectedScope),
                        cancelableScan: true);
                    return;
                }

                if (ui.BeginTabBar("building-editor-tabs"))
                {
                    if (ui.BeginTab(L("materials_substitution")))
                    {
                        if (materialScanReady)
                            DrawMaterials();
                        else
                            DrawScanRequirement();
                        ui.EndTab();
                    }
                    if (ui.BeginTab(L("decay_overgrowth")))
                    {
                        if (results is not null)
                            DrawCleanup(ui, results, area, scanned, previousEdit?.Session == session);
                        else
                            DrawScanRequirement();
                        ui.EndTab();
                    }
                    if (ui.BeginTab(L("settings")))
                    {
                        DrawSettings(ui, isCameraArea ? area : null);
                        ui.EndTab();
                    }
                    ui.EndTabBar();
                }

                void DrawScanRequirement() =>
                    ui.TextWrapped(hasArea ? L("refresh_selected_area_before_editing") : L("scan_the_selected_area_before_editing"));
                if (previousEdit?.Session == session)
                {
                    ui.TextWrapped(L("undo_available", previousEdit.Description));
                    if (DrawActionButton(ui, L("undo_last_edit"), highlighted: true) && Volatile.Read(ref pending) == 0)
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
                    string label = materialField == MaterialField.Source ? L("from_material") : L("to_material");
                    ref int selected = ref (materialField == MaterialField.Source ? ref source : ref destination);
                    if (choices is null)
                    {
                        materialField = MaterialField.None;
                    }
                    else if (DrawMaterialList(ui, label, choices, ref selected))
                    {
                        Volatile.Write(ref status, L("review_the_updated_selection"));
                    }
                    return;
                }
                changed |= ui.Combo(L("action"), ref action, [L("replace"), L("remove")]);
                if (areaPicker is not null && action == 0)
                    DrawMaterialField(ui, L("from_material"), MaterialField.Source, areaPicker[source]);
                else if (areaPicker is not null)
                    changed |= DrawRemovalMaterials(ui, areaPicker);
                if (action == 0 && targets is { Length: > 1 } && areaPicker is not null)
                    DrawMaterialField(ui, L("to_material"), MaterialField.Destination, targets[destination]);
                if (changed)
                {
                    Volatile.Write(ref status, L("review_the_updated_selection"));
                }

                if (picker is null && action == 0 && areaPicker is not null &&
                    ui.Button(L("load_material_list")))
                    Queue(LoadMaterials);
                string? editRequirement = null;
                if (areaPicker is null)
                    editRequirement = L("no_editable_materials_found_in_the_selected_area");
                else if (action == 1 && removalMaterials.Count == 0)
                    editRequirement = L("select_at_least_one_material_to_remove");
                else if (action == 0 && source == 0)
                    editRequirement = L("select_from_material");
                else if (action == 0 && targets is { Length: <= 1 })
                    editRequirement = L("no_replacement_materials_are_available");
                else if (action == 0 && targets is null)
                    editRequirement = L("load_the_material_list_to_select_to_material");
                else if (action == 0 && destination == 0)
                    editRequirement = L("select_to_material");
                else if (action == 0 && areaPicker[source].Id != EggMaterialId && areaPicker[source].Id == targets![destination].Id)
                    editRequirement = L("select_a_different_to_material");
                if (editRequirement is not null)
                    ui.TextWrapped(editRequirement);
                if (editRequirement is null && previousEdit?.Session == session)
                    ui.TextWrapped(L("this_edit_replaces_the_previous_undo_when_cells_are_updated"));
                if (ui.Button(action == 1 ? L("perform_removal") : L("perform_substitution")))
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
            DrawStatus(ui);
        }

        if (Volatile.Read(ref activeScan) is { } scan)
        {
            ui.Text(L("elapsed", scan.Elapsed.ToString(@"hh\:mm\:ss")));
            ui.TextWrapped(L("press_esc_to_keep_playing_while_the_scan_runs_reopen_building_editor_to_review_it"));
            if (scan.IsRequested)
                ui.Text(L("aborting_scan_after_the_current_batch"));
            else if (ui.Button(L("abort_scan")))
                scan.Request();
        }

        ui.Separator();
        if (Volatile.Read(ref scanProgress) is { Total: > 0 } progress)
            ui.Progress((float)progress.Complete / progress.Total, $"{progress.Complete:N0} / {progress.Total:N0} {ProgressUnit(progress.Unit)}", -1);
        DrawStatus(ui);
    }

    private void DrawStatus(UiDraw ui)
    {
        var message = Volatile.Read(ref status);
        ui.TextWrapped(message.Length == 0 ? L("choose_an_area_and_scan_it_before_editing") : message);
    }

    private void DrawSettings(UiDraw ui, CameraSelection? area)
    {
        int depth = Volatile.Read(ref horizontalDepth);
        ui.Separator(L("general"));
        int selectedLanguage = Volatile.Read(ref editorLanguage);
        if (ui.Combo(L("language"), ref selectedLanguage, LanguageOptions()))
        {
            Volatile.Write(ref editorLanguage, selectedLanguage);
            SaveSetting(EditorLanguageKey, selectedLanguage);
        }
        int selectedDefault = Volatile.Read(ref defaultArea);
        if (ui.Combo(L("default_area"), ref selectedDefault, ScopeLabels()))
        {
            Volatile.Write(ref defaultArea, selectedDefault);
            SaveSetting(DefaultAreaKey, selectedDefault);
        }
        ui.TextWrapped(L("starts_the_next_world_session_in_this_scan_mode"));

        ui.Separator(L("camera_area_mode"));
        if (ui.Combo(L("unseen_adjoining_boundary"), ref unseenBoundary, ScopeLabels()[1..]))
        {
            SaveSetting(UnseenBoundaryKey, unseenBoundary);
            if (includeUnseen && area is not null)
            {
                Volatile.Write(ref needsRefresh, true);
                Queue(() => ScanCapturedArea(area), cancelableScan: true);
            }
        }
        if (ui.Checkbox(L("remove_all_depth_of_the_selected_material"), ref removeAllDepth))
            SaveSetting(RemoveAllDepthKey, removeAllDepth);
        ui.TextWrapped(L("applies_to_camera_area_removal_when_include_unseen_adjoining_material_is_off"));
        ui.Text(L("horizontal_air_depth_to_keep_searching"));
        bool changed = ui.Slider("##horizontal-depth", ref depth, 0, MaxHorizontalDepth);
        if (changed)
            Volatile.Write(ref horizontalDepth, depth);
        var sliderState = ui.LastItemState;
        if ((sliderState & UiItemState.DeactivatedAfterEdit) != 0 ||
            (changed && (sliderState & UiItemState.Active) == 0))
            SaveSetting(HorizontalDepthKey, depth);
        ui.TextWrapped(L("maximum_consecutive_air_cells_the_removal_can_cross_at_the_same_height"));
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
            Volatile.Write(ref status, L("open_a_locally_hosted_world_first"));
            return;
        }

        long session = Interlocked.Read(ref worldSession);
        if (Interlocked.CompareExchange(ref pending, 1, 0) != 0)
            return;

        var scan = cancelableScan ? new ScanCancellation() : null;
        Volatile.Write(ref activeScan, scan);
        Volatile.Write(ref status, L("waiting_for_a_world_tick"));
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
            Volatile.Write(ref status, L("scan_aborted_choose_a_scope_or_start_another_scan"));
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
        Volatile.Write(ref status, L("choose_the_materials_for_substitution_or_removal"));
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
                    name = "Drops " + name;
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

    private string MaterialName(byte id) => MaterialLabel(FindMaterial(MaterialSelectionId(id), Volatile.Read(ref materials)?.Sources));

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
        return new MaterialChoice(id, $"{kind} · {displayName}", icon, fallbackName is not null,
            kind, fallbackName ?? displayName, isDropMaterial && name?.StartsWith("Drops ", StringComparison.Ordinal) == true);
    }

    private static string? FallbackMaterialName(byte id) => FallbackMaterialNames.GetValueOrDefault(id);
}
