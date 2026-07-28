using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Newtonsoft.Json;

namespace Migrator.UI;

public partial class MainWindow
{
    private readonly MigrationRunner _runner = new();
    private readonly ObservableCollection<CommunityRow> _communities = [];
    private readonly ObservableCollection<ModRow> _visibleMods = [];
    private readonly ObservableCollection<PlanRow> _planRows = [];
    private readonly ObservableCollection<HexCommunityOption> _hexOptions = [];

    /// <summary>Every discovered mod, unfiltered - ModRow.Include persists here even while a mod is hidden from _visibleMods by the community/search filter.</summary>
    private readonly List<ModRow> _allMods = [];

    private List<PlanItem> _currentPlanItems = [];
    private MigrationPlanResult? _lastPlanResult;
    private string? _lastPlanSnapshot;
    private List<string>? _pendingOnlyCommunities;
    private List<string>? _pendingOnlyModNames;
    private Dictionary<string, string>? _pendingOverrides;
    private Dictionary<string, List<string>>? _pendingExtraModCommunities;
    private CancellationTokenSource? _cts;
    private bool _busy;

    private static string DefaultConfigPath => Path.Combine(AppContext.BaseDirectory, "appsettings.json");

    public MainWindow()
    {
        InitializeComponent();
        CommunitiesGrid.ItemsSource = _communities;
        ModsGrid.ItemsSource = _visibleMods;
        PlanGrid.ItemsSource = _planRows;

        // DataGridComboBoxColumn's ItemsSource can't be data-bound per row (columns aren't in the
        // visual tree), so it's assigned once here and shared by every row - SelectedItemBinding
        // (which IS per-row) then picks the right entry out of this shared list.
        HexCommunityColumn.ItemsSource = _hexOptions;

        AuthBox.LostFocus += (_, _) => NormalizeAuthBox();
        Closed += (_, _) => _runner.Dispose();

        if (!File.Exists(DefaultConfigPath)) return;
        try
        {
            PopulateForm(AppConfig.Load(DefaultConfigPath));
            AppendLog($"Loaded config from {DefaultConfigPath}");
        }
        catch (Exception ex)
        {
            AppendLog($"Could not auto-load {DefaultConfigPath}: {ex.Message}");
        }
    }

    // Config panel

    private void NormalizeAuthBox()
    {
        string normalized = AppConfig.NormalizeAuthorization(AuthBox.Password);
        if (normalized != AuthBox.Password)
            AuthBox.Password = normalized;
        ExecuteButton.IsEnabled = !_busy && !string.IsNullOrWhiteSpace(AuthBox.Password);
    }

    private void LoadConfigButton_Click(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dialog = new() { Filter = "JSON config (*.json)|*.json|All files (*.*)|*.*", Title = "Open config" };
        if (dialog.ShowDialog() != true) return;

        try
        {
            AppConfig cfg = AppConfig.Load(dialog.FileName);
            PopulateForm(cfg);
            AppendLog($"Loaded config from {dialog.FileName}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Load failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SaveConfigButton_Click(object sender, RoutedEventArgs e)
    {
        SaveFileDialog dialog = new() { Filter = "JSON config (*.json)|*.json", FileName = "appsettings.json", Title = "Save config" };
        if (dialog.ShowDialog() != true) return;

        try
        {
            AppConfig config = BuildConfigFromForm(includeCommunitySelections: true);
            File.WriteAllText(dialog.FileName, JsonConvert.SerializeObject(config, Formatting.Indented));
            AppendLog($"Saved config to {dialog.FileName}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Save failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void PopulateForm(AppConfig cfg)
    {
        NamespaceBox.Text = cfg.Namespace;
        AuthBox.Password = cfg.HexiumAuthorization;
        LatestOnlyCheckBox.IsChecked = cfg.LatestVersionsOnly;
        SkipModpacksCheckBox.IsChecked = cfg.SkipModpacks;
        SkipNsfwCheckBox.IsChecked = cfg.SkipNsfw;
        IncludeDeprecatedCheckBox.IsChecked = cfg.IncludeDeprecated;
        DownloadDirBox.Text = cfg.DownloadDirectory;
        StateFileBox.Text = cfg.StateFile;
        _pendingOnlyCommunities = cfg.OnlyThunderstoreCommunities;
        _pendingOnlyModNames = cfg.OnlyModNames;
        _pendingOverrides = cfg.CommunityMapOverrides;
        _pendingExtraModCommunities = cfg.ExtraModCommunities;
        ExecuteButton.IsEnabled = !_busy && !string.IsNullOrWhiteSpace(AuthBox.Password);
    }

    private AppConfig BuildConfigFromForm(bool includeCommunitySelections)
    {
        AppConfig config = new()
        {
            Namespace = NamespaceBox.Text.Trim(),
            HexiumAuthorization = AppConfig.NormalizeAuthorization(AuthBox.Password),
            DownloadDirectory = string.IsNullOrWhiteSpace(DownloadDirBox.Text) ? "downloads" : DownloadDirBox.Text.Trim(),
            StateFile = string.IsNullOrWhiteSpace(StateFileBox.Text) ? "migration-state.json" : StateFileBox.Text.Trim(),
            LatestVersionsOnly = LatestOnlyCheckBox.IsChecked == true,
            SkipModpacks = SkipModpacksCheckBox.IsChecked == true,
            SkipNsfw = SkipNsfwCheckBox.IsChecked == true,
            IncludeDeprecated = IncludeDeprecatedCheckBox.IsChecked == true,
        };

        if (!includeCommunitySelections) return config;
        foreach (CommunityRow row in _communities.Where(r => r.Include))
        {
            config.OnlyThunderstoreCommunities.Add(row.TsIdentifier);
            if (row.SelectedHex?.Identifier is not null)
                config.CommunityMapOverrides[row.TsIdentifier] = row.SelectedHex.Identifier;
        }

        // Only becomes an actual restriction once Discover has populated the list and at least
        // one mod got unticked - an untouched (or fully-ticked) list is equivalent to no filter.
        // Uses the full unfiltered set so a mod hidden by the community/search filter but still
        // ticked isn't silently dropped from the plan.
        if (_allMods.Count > 0 && _allMods.Any(r => !r.Include))
            foreach (ModRow row in _allMods.Where(r => r.Include))
                config.OnlyModNames.Add(row.Name);

        foreach (ModRow row in _allMods.Where(r => r.ExtraCommunities.Count > 0))
            config.ExtraModCommunities[row.Name] = row.ExtraCommunities.Where(o => o.Identifier is not null).Select(o => o.Identifier!).ToList();

        return config;
    }

    // Communities panel

    private void SelectAllCommunitiesButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (CommunityRow row in _communities) row.Include = true;
    }

    private void SelectNoneCommunitiesButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (CommunityRow row in _communities) row.Include = false;
    }

    private async void DiscoverButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(NamespaceBox.Text))
        {
            MessageBox.Show("Enter a Namespace first.", "Migrator", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SetBusy(true, "Discovering communities & mods from Thunderstore and Hexium...");
        _lastPlanResult = null; // fresh discovery invalidates any cached plan from before
        _lastPlanSnapshot = null;
        AppConfig config = BuildConfigFromForm(includeCommunitySelections: false);
        IProgress<string> log = new Progress<string>(AppendLog);

        try
        {
            CommunityDiscoveryResult result = await _runner.DiscoverCommunitiesAsync(config, log);

            _hexOptions.Clear();
            _hexOptions.Add(new HexCommunityOption(null, "(none)"));
            foreach (HexCommunityOption opt in result.AllHexiumCommunities.OrderBy(c => c.name).Select(c => new HexCommunityOption(c.identifier, c.name)))
                _hexOptions.Add(opt);

            _communities.Clear();
            foreach (CommunityMapping m in result.Mappings)
            {
                CommunityRow row = new()
                {
                    TsIdentifier = m.TsIdentifier,
                    TsName = string.IsNullOrWhiteSpace(m.TsName) || m.TsName == m.TsIdentifier ? m.TsIdentifier : $"{m.TsName} ({m.TsIdentifier})",
                    ModCount = m.ModCount,
                    Include = true,
                };
                row.SelectedHex = _hexOptions.FirstOrDefault(o => o.Identifier == m.HexIdentifier) ?? _hexOptions[0];
                // The Mods list on the right is a live filter of _allMods by which communities are
                // ticked here - so ticking/unticking a community must immediately refresh it.
                row.PropertyChanged += (_, ev) =>
                {
                    if (ev.PropertyName == nameof(CommunityRow.Include)) RefreshVisibleMods();
                };
                _communities.Add(row);
            }

            if (_pendingOnlyCommunities is { Count: > 0 })
                foreach (CommunityRow row in _communities)
                    row.Include = _pendingOnlyCommunities.Contains(row.TsIdentifier, StringComparer.OrdinalIgnoreCase);

            if (_pendingOverrides is { Count: > 0 })
                foreach (CommunityRow row in _communities)
                    if (_pendingOverrides.TryGetValue(row.TsIdentifier, out string? hexId))
                        row.SelectedHex = _hexOptions.FirstOrDefault(o => o.Identifier == hexId) ?? row.SelectedHex;

            _pendingOnlyCommunities = null;
            _pendingOverrides = null;

            _allMods.Clear();
            foreach (ModSummary m in result.Mods)
                _allMods.Add(new ModRow
                {
                    Name = m.Name,
                    Communities = string.Join(", ", m.Communities),
                    CommunityIds = m.Communities,
                    VersionCount = m.VersionCount,
                    IsDeprecated = m.IsDeprecated,
                    IsModpack = m.IsModpack,
                    IsNsfw = m.IsNsfw,
                });

            if (_pendingOnlyModNames is { Count: > 0 })
                foreach (ModRow row in _allMods)
                    row.Include = _pendingOnlyModNames.Contains(row.Name, StringComparer.OrdinalIgnoreCase);
            _pendingOnlyModNames = null;

            if (_pendingExtraModCommunities is { Count: > 0 })
                foreach (ModRow row in _allMods)
                    if (_pendingExtraModCommunities.TryGetValue(row.Name, out List<string>? extraIds))
                        row.ExtraCommunities = extraIds
                            .Select(id => _hexOptions.FirstOrDefault(o => o.Identifier == id))
                            .Where(o => o is not null)
                            .Cast<HexCommunityOption>()
                            .ToList();
            _pendingExtraModCommunities = null;

            RefreshVisibleMods();
            AppendLog($"Discovered {_communities.Count} communit{(_communities.Count == 1 ? "y" : "ies")} and {_allMods.Count} mod(s).");
        }
        catch (Exception ex)
        {
            AppendLog($"ERROR: {ex.Message}");
            MessageBox.Show(ex.Message, "Discovery failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>Recomputes the Mods list from _allMods: only mods with at least one ticked community, matching the search box. Include state on each ModRow persists across refreshes since rows are reused, not recreated.</summary>
    private void RefreshVisibleMods()
    {
        HashSet<string> includedCommunityIds = _communities.Where(c => c.Include)
            .Select(c => c.TsIdentifier)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        string search = ModSearchBox.Text.Trim();

        _visibleMods.Clear();
        foreach (ModRow row in _allMods)
        {
            bool inSelectedCommunity = row.CommunityIds.Any(includedCommunityIds.Contains);
            bool matchesSearch = search.Length == 0 || row.Name.Contains(search, StringComparison.OrdinalIgnoreCase);
            if (inSelectedCommunity && matchesSearch)
                _visibleMods.Add(row);
        }

        ModsCountText.Text = _allMods.Count == 0
            ? ""
            : $"{_visibleMods.Count} of {_allMods.Count} mod(s) shown (based on selected communities) - untick any you don't want migrated.";
    }

    private void ModSearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshVisibleMods();

    private void SelectAllModsButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (ModRow row in _visibleMods) row.Include = true;
    }

    private void SelectNoneModsButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (ModRow row in _visibleMods) row.Include = false;
    }

    private void EditExtraCommunities_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ModRow row }) return;

        if (_hexOptions.Count <= 1)
        {
            MessageBox.Show("Click \"Discover my communities & mods\" first.", "Migrator", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        ExtraCommunitiesWindow dialog = new(row.Name, _hexOptions.ToList(), row.ExtraCommunities) { Owner = this };
        if (dialog.ShowDialog() == true)
            row.ExtraCommunities = dialog.SelectedCommunities;
    }

    // Run panel

    private async void DryRunButton_Click(object sender, RoutedEventArgs e) => await RunAsync(execute: false);
    private async void ExecuteButton_Click(object sender, RoutedEventArgs e) => await RunAsync(execute: true);

    private void CancelButton_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private async Task RunAsync(bool execute)
    {
        if (string.IsNullOrWhiteSpace(NamespaceBox.Text))
        {
            MessageBox.Show("Enter a Namespace first.", "Migrator", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (execute && string.IsNullOrWhiteSpace(AuthBox.Password))
        {
            MessageBox.Show("Enter a Hexium auth token first.", "Migrator", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SetBusy(true, "Building migration plan...");
        LogBox.Clear();
        _planRows.Clear();
        SummaryText.Text = "";
        RunProgressBar.IsIndeterminate = true;
        // Both start collapsed to leave room for Communities & Mods - but there's no point running
        // something and hiding the result, so open Plan automatically the moment a run starts
        // (Log opens itself the moment the first line is appended, via AppendLog).
        PlanExpander.IsExpanded = true;

        AppConfig config = BuildConfigFromForm(includeCommunitySelections: true);
        IProgress<string> log = new Progress<string>(AppendLog);

        PlanOptions options = new()
        {
            LatestOnly = LatestOnlyCheckBox.IsChecked == true,
            SkipModpacks = SkipModpacksCheckBox.IsChecked == true,
            SkipNsfw = SkipNsfwCheckBox.IsChecked == true,
            IncludeDeprecated = IncludeDeprecatedCheckBox.IsChecked == true,
            OnlyCommunities = config.OnlyThunderstoreCommunities,
            OnlyModNames = config.OnlyModNames,
            ExtraModCommunities = config.ExtraModCommunities,
            Limit = int.TryParse(LimitBox.Text, out int lim) ? lim : null,
        };

        try
        {
            // Discovery is the slowest part of a run (Thunderstore rate-limits it) - if nothing
            // changed since the last Dry Run, Execute reuses that plan instead of re-discovering
            // from scratch, which is by far the most common "Dry Run then Execute" workflow.
            string snapshot = JsonConvert.SerializeObject(new { config, options });
            MigrationPlanResult plan;
            if (_lastPlanResult is not null && snapshot == _lastPlanSnapshot)
            {
                plan = _lastPlanResult;
                AppendLog("Reusing the plan from the last run (nothing changed) - skipping re-discovery.");
            }
            else
            {
                plan = await _runner.BuildPlanAsync(config, options, log);
                _lastPlanResult = plan;
                _lastPlanSnapshot = snapshot;
            }

            _currentPlanItems = plan.Items;

            foreach (PlanItem item in plan.Items.Where(p => p.Status == ItemStatus.Pending))
                _planRows.Add(new PlanRow("Pending")
                {
                    ModName = item.Mod.Name,
                    Version = item.Version.version_number,
                    TargetCommunities = string.Join(", ", item.TargetCommunities),
                });

            SummaryText.Text = $"{plan.ToMigrate} to migrate, {plan.AlreadyOnHexium} already on Hexium, " +
                               $"{plan.Unmapped} unmapped" +
                               (options.IncludeDeprecated ? "" : $", {plan.Deprecated} deprecated") +
                               (options.LatestOnly ? $", {plan.NotLatest} not-latest" : "") +
                               (options.SkipModpacks ? $", {plan.Modpacks} modpacks" : "") +
                               (options.SkipNsfw ? $", {plan.Nsfw} nsfw" : "");
            AppendLog($"Plan built: {plan.ToMigrate} pending. Full plan written to migration-plan.csv");

            if (execute && plan.ToMigrate > 0)
            {
                SetBusy(true, "Downloading from Thunderstore and uploading to Hexium...");
                _cts = new CancellationTokenSource();
                CancelButton.IsEnabled = true;
                RunProgressBar.IsIndeterminate = false;
                RunProgressBar.Maximum = plan.ToMigrate;
                RunProgressBar.Value = 0;

                IProgress<UploadProgressEvent> uploadProgress = new Progress<UploadProgressEvent>(HandleUploadEvent);
                ExecuteSummary summary = await _runner.ExecuteAsync(config, plan.Items, uploadProgress, _cts.Token);
                // Uploading changes what's "already on Hexium" - the cached plan is now stale.
                _lastPlanResult = null;
                _lastPlanSnapshot = null;

                AppendLog($"Done. Uploaded {summary.Uploaded}, failed {summary.Failed}, skipped-resumed {summary.SkippedResumed}.");
                SummaryText.Text += $" | Uploaded {summary.Uploaded}, Failed {summary.Failed}";
            }
        }
        catch (OperationCanceledException)
        {
            AppendLog("Cancelled.");
        }
        catch (Exception ex)
        {
            AppendLog($"ERROR: {ex.Message}");
            MessageBox.Show(ex.Message, "Run failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
            RunProgressBar.IsIndeterminate = false;
            CancelButton.IsEnabled = false;
            _cts = null;
        }
    }

    private void HandleUploadEvent(UploadProgressEvent e)
    {
        string? line = e.Phase switch
        {
            "downloading" => $"  [{e.ModName} {e.Version}] downloading from Thunderstore...",
            "download-failed" => $"    FAILED to download: {e.Message}",
            "community-uploading" => $"  [{e.ModName} {e.Version}] uploading to Hexium community '{e.Message}'...",
            "community-uploaded" => $"    OK -> {e.Message}",
            "community-failed" => $"    FAILED: {e.Message}",
            "uploaded" => $"  [{e.ModName} {e.Version}] all communities done: {e.Message}",
            "failed" => $"  [{e.ModName} {e.Version}] FAILED: {e.Message}",
            "skip-resumed" => $"  [skip-resumed] {e.ModName} {e.Version} already uploaded previously.",
            "throttle" => $"  {e.Message}",
            _ => null,
        };
        if (line is not null) AppendLog(line);

        PlanRow? row = _planRows.FirstOrDefault(r => r.ModName == e.ModName && r.Version == e.Version);
        if (row is not null)
        {
            row.Status = e.Phase switch
            {
                "downloading" => "Downloading...",
                "community-uploading" => $"Uploading ({e.Message})...",
                "uploaded" => "Uploaded",
                "failed" or "download-failed" => "Failed",
                "skip-resumed" => "Already uploaded",
                _ => row.Status,
            };
        }

        if (e.Phase is "uploaded" or "failed" or "download-failed" or "skip-resumed")
            RunProgressBar.Value = Math.Min(RunProgressBar.Value + 1, RunProgressBar.Maximum);
    }

    // Collapsible sections
    // Star-sized rows ignore their content's actual size, so an Expander collapsing inside one
    // leaves a block of dead space instead of shrinking - these handlers swap the row between its
    // normal star size and Auto (which shrinks to the collapsed header) as each section toggles,
    // so collapsing a section actually gives its space back to the others.

    private void CommunitiesModsExpander_Collapsed(object sender, RoutedEventArgs e) => CollapseRow(2);
    private void CommunitiesModsExpander_Expanded(object sender, RoutedEventArgs e) => ExpandRow(2, 3.0, 320);

    private void PlanExpander_Collapsed(object sender, RoutedEventArgs e) => CollapseRow(4);
    private void PlanExpander_Expanded(object sender, RoutedEventArgs e) => ExpandRow(4, 0.7, 80);

    private void LogExpander_Collapsed(object sender, RoutedEventArgs e) => CollapseRow(6);
    private void LogExpander_Expanded(object sender, RoutedEventArgs e) => ExpandRow(6, 0.9, 80);

    private void CollapseRow(int rowIndex)
    {
        MainGrid.RowDefinitions[rowIndex].MinHeight = 0;
        MainGrid.RowDefinitions[rowIndex].Height = GridLength.Auto;
    }

    private void ExpandRow(int rowIndex, double star, double minHeight)
    {
        MainGrid.RowDefinitions[rowIndex].Height = new GridLength(star, GridUnitType.Star);
        MainGrid.RowDefinitions[rowIndex].MinHeight = minHeight;
    }

    // Shared helpers

    private void SetBusy(bool busy, string? statusText = null)
    {
        _busy = busy;
        DiscoverButton.IsEnabled = !busy;
        DryRunButton.IsEnabled = !busy;
        LoadConfigButton.IsEnabled = !busy;
        SaveConfigButton.IsEnabled = !busy;
        ExecuteButton.IsEnabled = !busy && !string.IsNullOrWhiteSpace(AuthBox.Password);

        BusyBanner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy) BusyText.Text = statusText ?? "Working...";
        Cursor = busy ? System.Windows.Input.Cursors.Wait : null;
    }

    private void AppendLog(string line)
    {
        LogExpander.IsExpanded = true;
        LogBox.AppendText(line + Environment.NewLine);
        LogBox.ScrollToEnd();
    }
}