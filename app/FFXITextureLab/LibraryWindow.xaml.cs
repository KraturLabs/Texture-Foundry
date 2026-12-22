using System.Diagnostics;
using System.ComponentModel;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using FFXITextureLab.Core;
using Microsoft.Win32;

namespace FFXITextureLab;

public partial class LibraryWindow : Window
{
    private enum StartupState
    {
        Loading,
        Ready,
        NoConfiguredLibrary,
        NoUsableLibrary,
        LoadFailed,
    }

    private enum EnhancementPrimaryAction
    {
        SelectContent,
        EnhanceSelection,
        ResumePending,
    }

    /// <summary>
    /// DATs handled per enhancement group. Each group starts three worker processes and loads the
    /// GPU model once, so a larger group spreads roughly six seconds of fixed startup further.
    /// <para>
    /// It cannot simply be as large as possible. A group holds every DAT's intermediate images
    /// until its last file is built — measured at about 110 MB per DAT — and no DAT counts as
    /// finished until the whole group is, so an oversized group both fills the disk and leaves the
    /// count sitting at zero. Sixteen keeps most of the startup saving at a quarter of the
    /// footprint. Enhanced textures are cached as they are produced, so stopping mid-group keeps
    /// the expensive GPU work.
    /// </para>
    /// </summary>
    private const int EnhancementBatchSize = 16;
    private const int EnhancementEstimateSampleSize = EnhancementBatchSize;

    private readonly string _projectRoot;
    private readonly FederatedLibrary _library;
    private PackProjectStore? _legacyStore;
    private readonly PythonWorker _pythonWorker;
    private readonly CustomModelService _modelService;
    private readonly FederatedAttachmentService _attachmentService = new();
    private readonly CancellationTokenSource _lifetime = new();
    private LogicalNodeSummary? _selectedFamily;
    private IReadOnlyList<ChoiceTreeNode> _worldChoices = [];
    private readonly HashSet<string> _expandedChoiceKeys = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, LogicalNodeProgress> _logicalProgress =
        new Dictionary<string, LogicalNodeProgress>(StringComparer.Ordinal);
    private readonly SemaphoreSlim _packSyncGate = new(1, 1);
    private readonly Dictionary<string, string> _locationActivity = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _locationNotices = new(StringComparer.Ordinal);
    // Kept apart from the notices above, which a successful texture sync clears.
    private readonly Dictionary<string, string> _locationCheckProblems = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LauncherNotice> _launcherNotices = new(StringComparer.Ordinal);
    private readonly ObservableCollection<LocationCard> _locationCards = [];
    private IReadOnlyDictionary<string, int> _locationTextureCounts =
        new Dictionary<string, int>(StringComparer.Ordinal);
    private string? _expandedLocationId;
    private readonly Dictionary<string, LocationRuntimeState> _locationRuntimeStates = new(StringComparer.Ordinal);
    private string? _gamesCountSummary;
    private bool _packSyncRunning;
    private bool _installationWorkRunning;
    private int _readyLibraryActivityDepth;
    private string? _savedTextureSyncWarning;
    private bool _startupCatalogWorkRunning = true;
    private string? _startupFailure;
    private StartupState _startupState = StartupState.Loading;
    private bool _showFirstLibrarySetupCompletion;
    private bool _loadingRecipe;
    private bool _loadingGpuMode;
    private string? _gpuWorkloadControlPath;
    private string? _stopAfterCurrentDatControlPath;
    private string? _activeGpuWorkloadMode;
    private bool _stopAfterCurrentDatRequested;
    private bool _finalizingGracefulStop;
    private bool _stopImmediatelyRequested;
    private bool _completionSummaryReady;
    private int _selectionRefreshVersion;
    private readonly SemaphoreSlim _selectionSummaryGate = new(1, 1);
    private IReadOnlyList<ChoiceTreeNode> _currentFamilyChoices = [];
    private IReadOnlyList<string> _allSupportedChoiceIds = [];
    private IReadOnlyList<string> _selectableFamilyChoiceIds = [];
    private IReadOnlyList<string> _allSupportedContentNodeIds = [];
    private bool? _allSupportedSelectionState;
    private int _supportedChoicePathCount;
    private readonly Dictionary<string, bool> _familyHasContent = new(StringComparer.Ordinal);
    private LogicalPathProgress _supportedLibraryProgress = new(0, 0);
    private bool _supportedLibraryProgressReady;
    private CancellationTokenSource? _enhancementCancellation;
    private readonly Stopwatch _enhancementStopwatch = new();
    private readonly DispatcherTimer _enhancementUiTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private string _enhancementStage = "Starting enhancement";
    private int _enhancementCompletedThisRun;
    private int _enhancementRunTotal;
    private int _enhancementSelectionTotal;
    private int _enhancementStartingReusable;
    private int _enhancementEstimateSampleCompleted;
    private TimeSpan _enhancementEstimateSampleElapsed;
    private RollingBatchTimeEstimator? _enhancementTimeEstimator;
    private DateTimeOffset? _enhancementEstimatedFinishAt;
    private DateTimeOffset _enhancementCurrentStepStartedAt = DateTimeOffset.UtcNow;
    private string _enhancementCurrentStepKey = "idle";
    private string _enhancementCurrentProgressPhase = "idle";
    private string _enhancementIdleStatus = "Nothing is running.";
    private EnhancementCompletionReceipt? _enhancementCompletionReceipt;
    private EnhancementCompletionPresentation _enhancementCompletionPresentation =
        EnhancementCompletionPresentation.Preparing;
    private bool _comparisonOpen;
    private bool _isClosing;
    private readonly LibraryBrowseSession _browseSession = new();
    private readonly SemaphoreSlim _browseGate = new(1, 1);
    private LibraryBrowseSelection? _browseSelection;
    private long _browseRefreshVersion;
    private long _installationStateRevision;
    private int _locationScrollRestoreVersion;
    private bool _reusableCacheHasData;
    private EnhancementPrimaryAction _enhancementPrimaryAction = EnhancementPrimaryAction.SelectContent;

    internal LibraryWindow(ApplicationSessionState session)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => NativeWindowTheme.Apply(this);
        _projectRoot = session.ProjectRoot;
        // A failure ends start-up (App shows it): opening the library anyway would create a second, empty one.
        var relocation = FederatedLibraryRelocation.RelocateLegacyRootIfNeeded(_projectRoot);
        _library = new FederatedLibrary(FederatedLibrary.DefaultRoot(_projectRoot));
        if (relocation is not null)
        {
            RecordDiagnostic("storage-relocation",
                $"moved={relocation.Moved} pointers={relocation.PointersRewritten} " +
                $"manifest={relocation.MigrationManifestRewritten} junctions={relocation.JunctionsRetargeted}");
        }
        _pythonWorker = new PythonWorker(_projectRoot, session.EngineSettings);
        // Compatibility answers use the recipe configuration this window holds; Core never
        // reads the settings file itself. Models updates it whenever a recipe is saved.
        _enhanceRecipes = _pythonWorker.EngineSettings.ReadEnhanceRecipes();
        _effectiveEnhanceRecipes = _enhanceRecipes;
        _library.ModelRecipes = _effectiveEnhanceRecipes;
        _modelService = session.ModelService;
        InitializeModelsWorkspace();
        if (session.ModelsLoaded) ApplyModelLibrary(session.Models, null);
        RefreshModelsAvailability();
        RecordDiagnostic("session-bootstrap",
            $"models_ms={session.ModelsElapsedMilliseconds} models_loaded={session.ModelsLoaded}");
        if (session.ModelsError is not null)
            RecordDiagnostic("custom-models", session.ModelsError.ToString());
        LocationsList.ItemsSource = _locationCards;
        _enhancementUiTimer.Tick += (_, _) => RefreshRunningEnhancementStatus();
        LibraryPathText.Text = _library.Root;
        OptionsLibraryPathText.Text = _library.Root;
        Closed += (_, _) =>
        {
            _isClosing = true;
            _lifetime.Cancel();
            _enhancementCancellation?.Cancel();
            // In-flight continuations still use the library while they observe cancellation.
            // Process shutdown releases these handles after those continuations finish.
        };
        Loaded += async (_, _) =>
        {
            RefreshInstallationActionAvailability();
            RefreshGames();
            _ = RefreshReusableCacheSummaryAsync();
            var selectionPreview = RefreshChoose();
            RefreshEnhance(selectionPreview);
            ApplyStartupState(StartupState.Loading);
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            var catalogReady = false;
            try
            {
                await ReconcileConfiguredInstallationsAsync(_lifetime.Token);
                catalogReady = true;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                RecordNonFatalError("content-catalog-refresh", error);
                PreserveStartupFailure(error);
            }
            var summaryTimer = Stopwatch.StartNew();
            var summariesReady = await LoadStartupSummariesAsync();
            RecordDiagnostic("startup-summary", $"elapsed_ms={summaryTimer.ElapsedMilliseconds} ready={summariesReady}");
            if (_lifetime.IsCancellationRequested)
            {
                return;
            }
            _startupCatalogWorkRunning = false;
            RefreshInstallationActionAvailability();
            RefreshGames();

            // A game that could not be checked has its reason on its card in Libraries.
            ApplyCurrentStartupState(catalogReady && summariesReady, remainOnLibraries: _locationCheckProblems.Count > 0);
            _ = RefreshTextureUpdateNoticeAsync();
        };
    }

    private void ApplyCurrentStartupState(
        bool startupWorkSucceeded,
        bool remainOnLibraries = false,
        bool offerFirstLibraryContinue = false)
    {
        StartupLibraryFacts? facts = null;
        try
        {
            facts = _library.GetStartupLibraryFacts();
        }
        catch (Exception error)
        {
            RecordNonFatalError("startup-library-facts", error);
            PreserveStartupFailure(error);
        }

        var state = _startupFailure is not null || !startupWorkSucceeded || facts is null
            ? StartupState.LoadFailed
            : facts.HasUsableLibrary
                ? StartupState.Ready
                : facts.ConfiguredLocationCount == 0
                    ? StartupState.NoConfiguredLibrary
                    : StartupState.NoUsableLibrary;
        var showFirstLibraryContinue = offerFirstLibraryContinue &&
                                       _startupState == StartupState.NoConfiguredLibrary &&
                                       state == StartupState.Ready;
        ApplyStartupState(state, remainOnLibraries, showFirstLibraryContinue);
    }

    private void ApplyCurrentStartupStateAfterSuccessfulLibraryWork(bool offerFirstLibraryContinue = false)
    {
        _startupFailure = null;
        ApplyCurrentStartupState(
            startupWorkSucceeded: true,
            remainOnLibraries: true,
            offerFirstLibraryContinue: offerFirstLibraryContinue);
    }

    private void PreserveStartupFailure(Exception error)
    {
        if (_startupFailure is not null)
        {
            return;
        }
        var detail = LibraryDatabaseErrors.FriendlyMessage(error);
        _startupFailure = string.IsNullOrWhiteSpace(detail)
            ? "Texture Foundry could not finish loading its library state."
            : detail.Trim();
    }

    private void ApplyStartupState(
        StartupState state,
        bool remainOnLibraries = false,
        bool showFirstLibraryContinue = false)
    {
        var workflowAvailable = state == StartupState.Ready && !_packOperationRunning;
        GamesNav.IsEnabled = true;
        ChooseNav.IsEnabled = workflowAvailable;
        LookNav.IsEnabled = workflowAvailable;
        EnhanceNav.IsEnabled = workflowAvailable;
        OptionsNav.IsEnabled = true;
        _showFirstLibrarySetupCompletion = showFirstLibraryContinue;
        UpdateGamesPagePresentation(state);

        switch (state)
        {
            case StartupState.Loading:
                ShowPage(GamesPage, GamesNav);
                GamesSummaryText.Text = "Checking installations…";
                break;
            case StartupState.Ready:
                GamesSummaryText.Text = "Installation status is current.";
                ShowPage(
                    remainOnLibraries ? GamesPage : ChoosePage,
                    remainOnLibraries ? GamesNav : ChooseNav);
                break;
            case StartupState.NoConfiguredLibrary:
                ShowPage(GamesPage, GamesNav);
                GamesSummaryText.Text = GamesCountSummary(0, 0);
                break;
            case StartupState.NoUsableLibrary:
                ShowPage(GamesPage, GamesNav);
                GamesSummaryText.Text =
                    "No enabled game library is ready. Check installations or enable a configured game to continue.";
                break;
            case StartupState.LoadFailed:
                ShowPage(GamesPage, GamesNav);
                GamesSummaryText.Text = "Startup needs attention. Your configured games remain available below.";
                LoadFailedDetailText.Text = _startupFailure ??
                    "Texture Foundry could not finish loading its library state.";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(state), state, null);
        }
        _startupState = state;
        RefreshPacksAvailability();
    }

    private void UpdateGamesPagePresentation(StartupState state)
    {
        var setupRequired = state == StartupState.NoConfiguredLibrary && !_installationWorkRunning;
        var setupInProgress = state == StartupState.NoConfiguredLibrary && _installationWorkRunning;
        var setupComplete = _showFirstLibrarySetupCompletion;
        var showFirstLibrarySetup = setupRequired || setupInProgress || setupComplete;
        var showNoUsableLibrary = state == StartupState.NoUsableLibrary;
        var showLoadFailed = state == StartupState.LoadFailed;
        var showReadyLibraries = state == StartupState.Ready && !showFirstLibrarySetup;
        var showLibrariesRail = showReadyLibraries || showNoUsableLibrary || showLoadFailed;
        GamesHero.Visibility = state == StartupState.Loading || showFirstLibrarySetup
            ? Visibility.Collapsed
            : Visibility.Visible;
        StartupLoadingPanel.Visibility = state == StartupState.Loading
            ? Visibility.Visible
            : Visibility.Collapsed;
        FirstLibrarySetupPanel.Visibility = showFirstLibrarySetup
            ? Visibility.Visible
            : Visibility.Collapsed;
        FirstLibraryRequiredPanel.Visibility = setupRequired
            ? Visibility.Visible
            : Visibility.Collapsed;
        FirstLibraryProgressPanel.Visibility = setupInProgress
            ? Visibility.Visible
            : Visibility.Collapsed;
        FirstLibraryCompletePanel.Visibility = setupComplete
            ? Visibility.Visible
            : Visibility.Collapsed;
        ContinueSelectButton.Visibility = setupComplete
            ? Visibility.Visible
            : Visibility.Collapsed;
        ContinueSelectButton.IsEnabled = setupComplete && !_installationWorkRunning;
        GamesWorkspace.Visibility = state == StartupState.Loading || showFirstLibrarySetup
            ? Visibility.Collapsed
            : Visibility.Visible;
        ReadyLibrariesSummaryRail.Visibility = showLibrariesRail
            ? Visibility.Visible
            : Visibility.Collapsed;
        ReadyLibrariesRailGap.Width = showLibrariesRail
            ? new GridLength(18)
            : new GridLength(0);
        ReadyLibrariesRailColumn.Width = showLibrariesRail
            ? new GridLength(330)
            : new GridLength(0);
        ReadyLibrariesRailContent.Visibility = showReadyLibraries || showNoUsableLibrary
            ? Visibility.Visible
            : Visibility.Collapsed;
        ReadyLibrariesInfoPanel.Visibility = showReadyLibraries || showNoUsableLibrary
            ? Visibility.Visible
            : Visibility.Collapsed;
        NoUsableLibraryMessageText.Visibility = showNoUsableLibrary
            ? Visibility.Visible
            : Visibility.Collapsed;
        ReadyCheckInstallationsButton.Visibility = showReadyLibraries || showNoUsableLibrary
            ? Visibility.Visible
            : Visibility.Collapsed;
        // The normal Libraries presentation is compact; only startup failure retains its recovery rail.
        ReadyLibrariesSummaryRail.VerticalAlignment = showLoadFailed
            ? VerticalAlignment.Stretch
            : VerticalAlignment.Top;
        UpdateReadyLibraryActivityPresentation(state);
        LoadFailedRailContent.Visibility = showLoadFailed
            ? Visibility.Visible
            : Visibility.Collapsed;
        LoadFailedActivityPanel.Visibility = showLoadFailed && _installationWorkRunning
            ? Visibility.Visible
            : Visibility.Collapsed;
        LoadFailedCheckInstallationsButton.Visibility = showLoadFailed && _library.Locations().Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (showNoUsableLibrary)
        {
            UpdateNoUsableLibraryPresentation();
        }
    }

    private void UpdateNoUsableLibraryPresentation()
    {
        var locations = _library.Locations();
        var hasEnabledLocation = locations.Any(location => location.Enabled);
        if (hasEnabledLocation)
        {
            NoUsableLibraryMessageText.Text = "A game needs attention. Check installations to continue.";
            return;
        }

        NoUsableLibraryMessageText.Text = "Enable a game to continue.";
    }

    private async Task<bool> LoadStartupSummariesAsync()
    {
        try
        {
            var startupRevision = _installationStateRevision;
            IProgress<string> progress = new Progress<string>(message =>
            {
                if (_startupCatalogWorkRunning && !_isClosing)
                {
                    GamesSummaryText.Text = message;
                }
            });
            var startup = await Task.Run(() =>
            {
                progress.Report("Reading saved libraries…");
                using var library = OpenLibrary(_library.Root);
                var locations = library.Locations();
                var attachmentService = new FederatedAttachmentService();
                var runtimeStates = locations.ToDictionary(
                    item => item.Id,
                    item =>
                    {
                        progress.Report($"Checking texture connections for {item.DisplayName}…");
                        return InspectLocationRuntime(library, attachmentService, item);
                    },
                    StringComparer.Ordinal);
                progress.Report("Reading enhancement progress…");
                progress.Report("Checking saved textures…");
                var browse = _browseSession.Prepare(library, library.ActiveRecipe, refreshAvailability: true, refreshEvidence: true).Selection(library);
                var logicalProgress = browse.View.LogicalProgress;
                var pathProgress = browse.View.LibraryProgress;
                var libraryProgress = browse.View.LibraryProgress;
                progress.Report("Counting compatible saved textures for each library…");
                var textureCounts = library.CompatibleSavedTextureCounts();
                return new StartupSummary(
                    locations.Count,
                    logicalProgress,
                    pathProgress,
                    libraryProgress,
                    textureCounts,
                    runtimeStates,
                    browse);
            }, _lifetime.Token);
            if (_lifetime.IsCancellationRequested)
            {
                return false;
            }
            _browseSelection = startup.Browse;
            _gamesCountSummary = GamesCountSummary(startup.LocationCount, _supportedChoicePathCount);
            _logicalProgress = startup.LogicalProgress;
            _supportedLibraryProgress = startup.LibraryProgress;
            _supportedLibraryProgressReady = true;
            _locationTextureCounts = startup.TextureCounts;
            if (startupRevision == _installationStateRevision)
            {
                foreach (var (locationId, state) in startup.RuntimeStates)
                {
                    _locationRuntimeStates[locationId] = state;
                }
            }
            _completionSummaryReady = true;
            RefreshGames();
            var selectionPreview = RefreshChoose();
            RefreshEnhance(selectionPreview);
            return true;
        }
        catch (OperationCanceledException)
        {
            // The window is closing.
            return false;
        }
        catch (Exception error)
        {
            _completionSummaryReady = false;
            RecordNonFatalError("startup-summary", error);
            PreserveStartupFailure(error);
            GamesSummaryText.Text = "Texture Foundry could not load the installation summary. Use Check installations to retry.";
            RefreshChoose();
            return false;
        }
    }

    private void RefreshAllSummaries()
    {
        _ = RefreshBrowseAsync(refreshAvailability: true, refreshEvidence: true, refreshCounts: true);
    }

    private void RefreshGames(bool refreshCounts = false)
    {
        var locations = _library.Locations();
        var launchersByLocation = _library.LauncherConnections()
            .GroupBy(connection => connection.LocationId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        if (_expandedLocationId is not null &&
            !locations.Any(location => location.Id.Equals(_expandedLocationId, StringComparison.Ordinal)))
        {
            _expandedLocationId = null;
        }
        var cards = locations.Select(location =>
        {
            var runtimeKnown = _locationRuntimeStates.TryGetValue(location.Id, out var runtime);
            var needsDetach = !location.Enabled && runtime?.HasManagedAttachment == true;
            var attached = location.Enabled && runtime?.Attached == true;
            var countKnown = _completionSummaryReady;
            var textureCount = _locationTextureCounts.GetValueOrDefault(location.Id);
            var activity = _locationActivity.GetValueOrDefault(location.Id);
            var hasActivity = !string.IsNullOrWhiteSpace(activity);
            var primaryStatus = hasActivity && activity!.StartsWith("Enabling", StringComparison.Ordinal)
                ? "Enabling"
                : hasActivity && activity!.StartsWith("Disabling", StringComparison.Ordinal)
                    ? "Disabling"
                    : location.Enabled ? "Enabled" : "Disabled";
            var statusDetail = hasActivity
                ? activity!
                : _locationCheckProblems.ContainsKey(location.Id)
                    ? "Needs attention"
                : needsDetach
                    ? "Finish removing texture links"
                    : !runtimeKnown
                        ? "Loading texture status"
                        : attached
                            ? "Textures active"
                            : countKnown && textureCount > 0
                                ? "Enhanced textures ready"
                                : "No enhanced textures ready for this installation";
            var installationProblem = _locationCheckProblems.GetValueOrDefault(location.Id) ??
                _locationNotices.GetValueOrDefault(location.Id) ?? string.Empty;
            var actionEnabled = InstallationActionAvailability.CanMutate(
                _startupCatalogWorkRunning,
                _installationWorkRunning || _packOperationRunning,
                _packSyncRunning,
                enhancementRunning: false,
                _locationActivity.ContainsKey(location.Id));
            var mutationEnabled = InstallationActionAvailability.CanMutate(
                _startupCatalogWorkRunning,
                _installationWorkRunning || _packOperationRunning,
                _packSyncRunning,
                _enhancementCancellation is not null,
                _locationActivity.ContainsKey(location.Id));
            var launchers = BuildLauncherCards(
                location,
                launchersByLocation.GetValueOrDefault(location.Id) ?? [],
                runtime,
                textureCount,
                countKnown,
                actionEnabled,
                mutationEnabled);
            return new LocationCard(
                location.Id,
                location.DisplayName,
                location.GameRoot,
                LauncherSummary(launchers),
                primaryStatus,
                statusDetail,
                installationProblem,
                launchers,
                location.Enabled,
                needsDetach ? "Finish disabling" : location.Enabled ? "Disable" : "Enable",
                needsDetach,
                actionEnabled,
                mutationEnabled,
                location.Id.Equals(_expandedLocationId, StringComparison.Ordinal));
        }).ToArray();
        UpdateLocationCards(cards);
        if (refreshCounts)
        {
            _locationTextureCounts = _library.CompatibleSavedTextureCounts();
            _gamesCountSummary = GamesCountSummary(locations.Count, _supportedChoicePathCount);
        }
        else if (_gamesCountSummary is null)
        {
            _gamesCountSummary = locations.Count == 0
                ? "Add an FFXI installation to begin. Texture Foundry only reads it while checking."
                : $"{locations.Count:N0} installation{(locations.Count == 1 ? string.Empty : "s")} added. Loading saved texture summary";
        }
        GamesSummaryText.Text = _gamesCountSummary;
    }

    private void UpdateLocationCards(IReadOnlyList<LocationCard> cards)
    {
        var viewer = FindDescendant<ScrollViewer>(LocationsList);
        var offset = viewer?.VerticalOffset ?? 0;
        for (var index = 0; index < cards.Count; index++)
        {
            var card = cards[index];
            if (index >= _locationCards.Count)
            {
                _locationCards.Add(card);
                continue;
            }
            if (!_locationCards[index].Id.Equals(card.Id, StringComparison.Ordinal))
            {
                var existingIndex = -1;
                for (var candidate = index + 1; candidate < _locationCards.Count; candidate++)
                {
                    if (_locationCards[candidate].Id.Equals(card.Id, StringComparison.Ordinal))
                    {
                        existingIndex = candidate;
                        break;
                    }
                }
                if (existingIndex >= 0)
                {
                    _locationCards.Move(existingIndex, index);
                }
                else
                {
                    _locationCards.Insert(index, card);
                    continue;
                }
            }
            _locationCards[index] = card;
        }
        while (_locationCards.Count > cards.Count)
        {
            _locationCards.RemoveAt(_locationCards.Count - 1);
        }

        if (viewer is null)
        {
            return;
        }
        var restoreVersion = ++_locationScrollRestoreVersion;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (restoreVersion == _locationScrollRestoreVersion)
            {
                FindDescendant<ScrollViewer>(LocationsList)?.ScrollToVerticalOffset(offset);
            }
        });
    }

    private static T? FindDescendant<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
            {
                return match;
            }
            if (FindDescendant<T>(child) is { } nested)
            {
                return nested;
            }
        }
        return null;
    }

    private static string GamesCountSummary(int locationCount, int supportedPathCount)
    {
        if (locationCount == 0)
        {
            return "Add an FFXI installation to begin. Texture Foundry only reads it while checking.";
        }
        var fileSuffix = supportedPathCount == 1 ? string.Empty : "s";
        var availabilityVerb = supportedPathCount == 1 ? "is" : "are";
        return $"{locationCount:N0} installation{(locationCount == 1 ? string.Empty : "s")} added. " +
               $"{supportedPathCount:N0} supported content file{fileSuffix} {availabilityVerb} available in Select. " +
               "Matching finished work is reused automatically.";
    }

    private static string LauncherSummary(IReadOnlyList<LauncherCard> launchers)
    {
        if (launchers.Count == 0)
        {
            return "No launcher connected. Enhancement remains available.";
        }
        return string.Join("  |  ", launchers.Select(item => $"{item.Name}: {item.Status}"));
    }

    private IReadOnlyList<LauncherCard> BuildLauncherCards(
        GameLocation location,
        IReadOnlyList<LauncherConnection> connections,
        LocationRuntimeState? runtime,
        int textureCount,
        bool countKnown,
        bool actionEnabled,
        bool mutationEnabled)
    {
        var duplicateKinds = connections.GroupBy(item => item.Kind)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet();
        var runtimeById = runtime?.Launchers.ToDictionary(item => item.ConnectionId, StringComparer.Ordinal) ??
                          new Dictionary<string, LauncherRuntimeState>(StringComparer.Ordinal);
        return connections.Select(connection =>
        {
            var state = runtimeById.GetValueOrDefault(connection.Id);
            var diagnostic = state?.Diagnostic ?? LauncherIntegration.Inspect(connection);
            var duplicate = duplicateKinds.Contains(connection.Kind);
            var notice = _launcherNotices.GetValueOrDefault(connection.Id);
            var noticeMessage = notice?.Message ?? state?.InspectionError;
            string status;
            string detail;
            var hasProblem = false;
            var reconnect = false;
            if (duplicate)
            {
                status = $"Multiple {LauncherIntegration.DisplayName(connection.Kind)} folders need review";
                detail = "Remove the folder you no longer use. Texture Foundry will not choose one for you.";
                hasProblem = true;
            }
            else if (!string.IsNullOrWhiteSpace(noticeMessage))
            {
                status = LauncherFailureStatus(noticeMessage);
                detail = noticeMessage;
                hasProblem = true;
                reconnect = notice?.RetryAllowed == true &&
                            location.Enabled &&
                            diagnostic.IsReady &&
                            state?.Attached != true &&
                            (!countKnown || textureCount > 0);
            }
            else if (!diagnostic.IsReady)
            {
                status = diagnostic.Status;
                detail = diagnostic.Detail;
                hasProblem = true;
            }
            else if (!location.Enabled)
            {
                status = "Connected";
                detail = "This game is disabled, so Texture Foundry is not loading a pack here.";
            }
            else if (countKnown && textureCount == 0)
            {
                status = "XIPivot is ready";
                detail = "No enhanced textures are ready for this installation yet.";
            }
            else if (state?.Attached == true)
            {
                status = "Textures active";
                detail = "XIPivot is loading this installation's Texture Foundry pack.";
            }
            else if (state?.HasCurrentManagedJunction == true)
            {
                status = "XIPivot is not loading Texture Foundry";
                detail = "Your enhanced textures are safe. Reconnect this launcher when the game is closed.";
                hasProblem = true;
                reconnect = true;
            }
            else
            {
                status = countKnown && textureCount > 0 ? "Enhanced textures ready" : "Checking texture connection";
                detail = countKnown && textureCount > 0
                    ? "Reconnect this launcher to load the prepared pack."
                    : "Texture Foundry is checking this launcher.";
                reconnect = countKnown && textureCount > 0;
            }
            return new LauncherCard(
                connection.Id,
                location.Id,
                connection.Kind,
                LauncherIntegration.DisplayName(connection.Kind),
                connection.LauncherRoot,
                status,
                detail,
                hasProblem,
                diagnostic.Code == LauncherDiagnosticCode.MissingXipivot,
                reconnect,
                diagnostic.Code is LauncherDiagnosticCode.MissingXipivot or LauncherDiagnosticCode.InvalidSettings,
                actionEnabled,
                mutationEnabled);
        }).ToArray();
    }

    private static string LauncherFailureStatus(string detail)
    {
        if (detail.StartsWith("Another Texture Foundry folder is connected", StringComparison.Ordinal))
        {
            return "Connected to another Texture Foundry";
        }
        if (IsGameRunningMessage(detail) || detail.Contains("running", StringComparison.OrdinalIgnoreCase))
        {
            return "Close the game to change texture links";
        }
        if (detail.Contains("occupied", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("unexpected", StringComparison.OrdinalIgnoreCase) ||
            detail.StartsWith("XIPivot's Texture Foundry pack path is already being used", StringComparison.Ordinal))
        {
            return "Texture link is occupied";
        }
        if (detail.Contains("access", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("permission", StringComparison.OrdinalIgnoreCase) ||
            detail.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
            detail.StartsWith("Windows would not allow Texture Foundry", StringComparison.Ordinal))
        {
            return "Windows blocked the texture link";
        }
        if (detail.StartsWith("XIPivot's configuration is in use", StringComparison.Ordinal))
        {
            return "XIPivot configuration is in use";
        }
        if (detail.StartsWith("Texture Foundry could not verify that the XIPivot change", StringComparison.Ordinal))
        {
            return "Texture connection could not be verified";
        }
        return "Texture connection could not be updated";
    }

    /// <summary>The refusal from FederatedAttachmentService.EnsureGameNotRunning.</summary>
    private static bool IsGameRunningMessage(string message) =>
        message.StartsWith("Close ", StringComparison.Ordinal) &&
        (message.Contains(" before changing XIPivot", StringComparison.Ordinal) ||
         message.Contains(" before changing its Texture Foundry pack", StringComparison.Ordinal));

    private void LocationCardHeader_Click(object sender, RoutedEventArgs e)
    {
        if (LocationFrom(sender) is not { } selected)
        {
            return;
        }
        _expandedLocationId = selected.IsExpanded ? null : selected.Id;
        RefreshGames();
    }

    private static LocationRuntimeState InspectLocationRuntime(
        FederatedLibrary library,
        FederatedAttachmentService attachmentService,
        GameLocation location)
    {
        var current = library.CurrentPackGenerationRoot(location.Id);
        var states = new List<LauncherRuntimeState>();
        foreach (var connection in library.LauncherConnections(location.Id))
        {
            var diagnostic = LauncherIntegration.Inspect(connection);
            if (!diagnostic.IsReady)
            {
                states.Add(new LauncherRuntimeState(connection.Id, diagnostic, false, false, false));
                continue;
            }
            try
            {
                var endpoint = diagnostic.Endpoint!;
                var managed = attachmentService.HasManagedAttachment(
                    location.Id, location.DisplayName, endpoint);
                var currentJunction = current is not null && attachmentService.HasCurrentManagedJunction(
                    location.Id, location.DisplayName, current, endpoint);
                var attached = location.Enabled && current is not null && attachmentService.IsAttachedToGeneration(
                    location.Id, location.DisplayName, current, endpoint);
                states.Add(new LauncherRuntimeState(connection.Id, diagnostic, managed, currentJunction, attached));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
            {
                states.Add(new LauncherRuntimeState(
                    connection.Id, diagnostic, false, false, false,
                    FriendlyInstallError(error, xipivotOperation: true)));
            }
        }
        return new LocationRuntimeState(states);
    }

    private EnhancementQueueSummary? RefreshChoose(bool refreshProgress = false,
        bool deferSummary = false, LogicalSelectionSummary? summary = null,
        EnhancementQueueSummary? selectionPreview = null)
    {
        ++_selectionRefreshVersion;
        // Selection/recipe updates do not change catalog membership. A normal library refresh
        // invalidates these availability counts, including after installation/catalog changes.
        var refreshAvailability = !deferSummary && summary is null;
        if (refreshAvailability)
        {
            _familyHasContent.Clear();
        }
        RememberExpandedChoices(ChoicesTree.ItemsSource?.OfType<ChoiceTreeNode>() ?? []);
        if (refreshProgress)
        {
            _ = RefreshBrowseAsync(refreshEvidence: true);
        }
        _worldChoices = BuildWorldChoices();
        var selectedId = _selectedFamily?.Id;
        var families = (_browseSelection?.Nodes() ?? [])
            .Where(ShowNormalFamily)
            .Select(item => new FamilyChoice(item, item.Label))
            .OrderBy(item => FamilyOrder(item.Node.Id))
            .ThenBy(item => item.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        FamiliesList.ItemsSource = families;
        var selectedIndex = Array.FindIndex(families, item => item.Node.Id.Equals(selectedId, StringComparison.Ordinal));
        if (selectedIndex < 0)
        {
            selectedIndex = Array.FindIndex(families,
                item => item.Node.Id.Equals("family:environment", StringComparison.Ordinal));
        }
        FamiliesList.SelectedIndex = selectedIndex >= 0 ? selectedIndex : families.Length > 0 ? 0 : -1;
        var supportedFamilies = families
            .Where(item => !item.Node.Id.Equals("family:other", StringComparison.Ordinal))
            .ToArray();
        _allSupportedContentNodeIds = supportedFamilies.Select(item => item.Node.Id).ToArray();
        var supportedChoiceRows = supportedFamilies
            .SelectMany(item => ChoiceRowsForFamily(item.Node))
            .Where(item => item.IsSelectable)
            .ToArray();
        _allSupportedChoiceIds = supportedChoiceRows
            .SelectMany(item => item.SelectableLogicalNodeIds)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (refreshAvailability)
        {
            _supportedChoicePathCount = (_browseSelection?.View.PathCount(_allSupportedContentNodeIds) ?? 0);
        }
        if (_gamesCountSummary is not null)
        {
            _gamesCountSummary = GamesCountSummary(_library.Locations().Count, _supportedChoicePathCount);
            GamesSummaryText.Text = _gamesCountSummary;
        }
        AllSupportedCheckBox.IsEnabled = _completionSummaryReady && _allSupportedChoiceIds.Count > 0;
        _allSupportedSelectionState = SelectionState(supportedChoiceRows.Select(item => item.Selected));
        AllSupportedCheckBox.IsChecked = _allSupportedSelectionState;
        _loadingRecipe = true;
        var recipe = _library.ActiveRecipe;
        ScaleCombo.SelectedIndex = DetailChoiceIndex(recipe);
        ColorCombo.SelectedIndex = BuildVariants.IsEnhancedColor(recipe) ? 1 : 0;
        SyncTreatmentControls(recipe);
        _loadingRecipe = false;
        if (deferSummary)
        {
            SelectionSummaryText.Text = "Checking saved textures…";
            RefreshSelectSummary(BrowseSummary(), recipe);
            RefreshSelectedFamilyChoices();
            return null;
        }
        summary ??= BrowseSummary();
        selectionPreview ??= _completionSummaryReady && summary.SelectedPathCount > 0
            ? _browseSelection?.Preview
            : null;
        ChoicesTree.IsEnabled = _completionSummaryReady;
        SelectionSummaryText.Text = !_completionSummaryReady
            ? "Loading saved progress"
            : selectionPreview is null
            ? "Nothing selected yet."
            : SelectionWorkSummary(selectionPreview);
        RefreshSelectSummary(summary, recipe);

        // ItemsSource replacement does not guarantee SelectionChanged when the same family stays
        // selected. Recalculate its header after startup summaries enable the child tree.
        RefreshSelectedFamilyChoices();
        return selectionPreview;
    }

    private void RefreshSelectSummary(LogicalSelectionSummary summary, string recipe)
    {
        SelectSelectedCountText.Text = summary.SelectedPathCount.ToString("N0");
        RefreshTreatmentSummary(recipe);

        var total = _supportedLibraryProgressReady ? _supportedLibraryProgress.PathCount : _supportedChoicePathCount;
        var finished = _supportedLibraryProgressReady
            ? _supportedLibraryProgress.FinishedPathCount
            : 0;
        SelectLibraryProgress.Maximum = Math.Max(1, total);
        SelectLibraryProgress.Value = finished;
        SelectLibraryProgressText.Text = !_supportedLibraryProgressReady
            ? "Checking saved textures…"
            : total == 0 ? "No supported textures" : $"{finished:N0} of {total:N0} finished";
        SelectLibraryPercentText.Text = total == 0 || !_supportedLibraryProgressReady
            ? "—"
            : $"{(finished == total ? 100 : Math.Min(99, Math.Round(100d * finished / total))):N0}%";
    }

    private void RefreshTreatmentSummary(string recipe)
    {
        var scale = $"{BuildVariants.RequestedScale(recipe)}x";
        var color = BuildVariants.IsEnhancedColor(recipe) ? "Enhanced Color" : "Standard Color";
        SelectTreatmentText.Text = $"{scale} / {color}";
    }

    private static string SelectionWorkSummary(EnhancementQueueSummary preview)
    {
        var unfinished = preview.QueuedSourceCount;
        if (unfinished == 0)
        {
            return $"{preview.SelectedSourceCount:N0} already finished";
        }
        if (preview.ReusableSourceCount == 0)
        {
            return $"{unfinished:N0} to enhance";
        }
        return $"{unfinished:N0} to enhance · {preview.ReusableSourceCount:N0} already finished";
    }

    private void SyncTreatmentControls(string recipe)
    {
        var detailIndex = DetailChoiceIndex(recipe);
        Detail2xButton.IsChecked = detailIndex == 0;
        Detail3xButton.IsChecked = detailIndex == 1;
        Detail4xButton.IsChecked = detailIndex == 2;

        var enhanced = BuildVariants.IsEnhancedColor(recipe);
        StandardColorButton.IsChecked = !enhanced;
        EnhancedColorButton.IsChecked = enhanced;

        (TreatmentDetailExplanationTitle.Text, TreatmentDetailExplanationText.Text) = detailIndex switch
        {
            0 => ("2x", "The most compatible option. Uses less texture memory and is the safest choice for standard FFXI."),
            1 => ("3x", "Adds more detail with higher texture-memory use. Less thoroughly tested than 2x, but expected to be stable."),
            _ => ("4x", "Full-resolution 4x textures with significantly more detail. FFXI's original texture-memory limits can cause crashes at this size."),
        };
    }

    private void RefreshEnhance(EnhancementQueueSummary? selectionPreview = null,
        LogicalSelectionSummary? selection = null)
    {
        selection ??= BrowseSummary();
        var recipe = _library.ActiveRecipe;
        if (!_completionSummaryReady && _enhancementCancellation is null)
        {
            EnhanceActionNoteText.Text = "Checking saved textures…";
            EnhanceSelectionPanel.Visibility = Visibility.Collapsed;
            EnhanceCompletionPanel.Visibility = Visibility.Collapsed;
            RunEnhancementButton.IsEnabled = false;
            RefreshSelectSummary(selection, recipe);
            return;
        }
        var isRunning = _enhancementCancellation is not null;
        var pendingQueue = _library.PendingEnhancementQueue();
        var pendingWorkExists = pendingQueue.QueuedSourceCount > 0 || pendingQueue.FailedSourceCount > 0;
        var usingStoredQueue = selection.SelectedPathCount == 0 &&
                               (pendingWorkExists || isRunning && pendingQueue.SelectedSourceCount > 0);
        var gpuMode = _library.GpuWorkloadMode;
        RefreshSelectSummary(selection, recipe);
        _loadingGpuMode = true;
        GamingModeCheckBox.IsChecked = gpuMode == GpuWorkloadModes.Gaming;
        _loadingGpuMode = false;
        GamingModeCheckBox.IsEnabled = !_stopAfterCurrentDatRequested && !_stopImmediatelyRequested;
        RefreshGpuModeSwitchIndicator();
        RefreshNormalMapsOption();
        EnhanceSummaryStrip.Visibility = Visibility.Visible;
        EnhanceGpuSection.Visibility = Visibility.Visible;
        EnhanceIdlePanel.Visibility = Visibility.Collapsed;
        EnhanceCompletionPanel.Visibility = Visibility.Collapsed;
        EnhanceSelectionPanel.Visibility = Visibility.Collapsed;
        EnhanceCurrentDatPanel.Visibility = Visibility.Collapsed;
        EnhanceFailurePanel.Visibility = Visibility.Collapsed;
        RunEnhancementButton.Visibility = Visibility.Collapsed;
        _enhancementPrimaryAction = EnhancementPrimaryAction.SelectContent;
        DiscardPendingEnhancementButton.Visibility = Visibility.Collapsed;
        CancelEnhancementButton.Visibility = isRunning ? Visibility.Visible : Visibility.Collapsed;
        SelectMoreContentButton.Visibility = Visibility.Collapsed;
        ReturnToLibrariesButton.Visibility = Visibility.Collapsed;
        SelectMoreContentButton.Style = (Style)FindResource("PrimaryButton");
        ReturnToLibrariesButton.Style = (Style)FindResource("SecondaryButton");

        if (!isRunning && selection.SelectedPathCount == 0 && _enhancementCompletionReceipt is not null)
        {
            var receipt = _enhancementCompletionReceipt;
            EnhanceCompletionPanel.Visibility = Visibility.Visible;
            EnhanceCompletionTitleText.Text = $"{receipt.SelectedCount:N0} file{(receipt.SelectedCount == 1 ? string.Empty : "s")} ready";
            EnhanceCompletionSummaryText.Text =
                $"{receipt.CompletedThisRun:N0} newly enhanced · {receipt.ReusedCount:N0} already finished · {FriendlyRecipe(receipt.RecipeId)} · {FriendlyDuration(receipt.Elapsed)}";
            ApplyEnhancementCompletionPresentation(_enhancementCompletionPresentation);
            SelectMoreContentButton.Visibility = Visibility.Visible;
            ReturnToLibrariesButton.Visibility = Visibility.Visible;
            return;
        }

        if (selection.SelectedPathCount == 0 && !usingStoredQueue)
        {
            EnhanceIdlePanel.Visibility = Visibility.Visible;
            EnhanceActionNoteText.Text = "Nothing will begin until you choose content and start enhancement.";
            RunEnhancementButton.Content = "Go to Select";
            RunEnhancementButton.Visibility = Visibility.Visible;
            RunEnhancementButton.IsEnabled = !isRunning;
            EnhanceProgress.Maximum = 1;
            EnhanceProgress.IsIndeterminate = false;
            EnhanceProgress.Value = 0;
            EnhanceCurrentProgress.Value = 0;
            return;
        }
        var queue = usingStoredQueue
            ? pendingQueue
            : selectionPreview ?? _browseSelection?.Preview ?? pendingQueue;
        var unavailable = queue.SelectedSourceCount == 0;
        // A live selection preview already includes failed sources in QueuedSourceCount. A stored
        // queue reports queued and failed separately. In both cases this is the actual restoration
        // job, excluding finished library work that merely matched the selected content scope.
        var unfinishedCount = usingStoredQueue
            ? queue.QueuedSourceCount + queue.FailedSourceCount
            : queue.QueuedSourceCount;
        var allFinished = !unavailable && unfinishedCount == 0;
        if (allFinished && !isRunning)
        {
            var activationRequired = queue.ActivationRequiredSourceCount > 0;
            EnhanceCompletionPanel.Visibility = Visibility.Visible;
            EnhanceCompletionTitleText.Text = $"{queue.SelectedSourceCount:N0} file{(queue.SelectedSourceCount == 1 ? string.Empty : "s")} ready";
            EnhanceCompletionSummaryText.Text = $"Every selected file is already available in {FriendlyRecipe(recipe)}.";
            EnhanceCompletionStatusText.Text = activationRequired
                ? "These saved textures are ready. Choose which pack is active in game from Packs."
                : "These saved textures belong to a pack. Choose which pack is active in game from Packs.";
            EnhanceActionNoteText.Text = "Viewing this scale and color does not change which textures are in use.";
            RunEnhancementButton.Visibility = Visibility.Collapsed;
            SelectMoreContentButton.Visibility = Visibility.Collapsed;
            ReturnToLibrariesButton.Visibility = Visibility.Visible;
            EnhanceProgress.Maximum = Math.Max(1, queue.SelectedSourceCount);
            EnhanceProgress.Value = EnhanceProgress.Maximum;
            EnhanceCurrentProgress.Value = 100;
            return;
        }

        EnhanceSelectionPanel.Visibility = Visibility.Visible;
        EnhanceCurrentDatPanel.Visibility = isRunning ? Visibility.Visible : Visibility.Collapsed;
        var failure = !isRunning && queue.FailedSourceCount > 0
            ? _library.LatestEnhancementFailure()
            : null;
        if (failure is not null)
        {
            EnhanceFailurePanel.Visibility = Visibility.Visible;
            EnhanceFailureText.Text = $"{failure.RelativePath} could not be enhanced. {FriendlyEnhancementFailure(failure.Error)}";
        }
        RunEnhancementButton.Content = queue.FailedSourceCount > 0
            ? "Retry unfinished content"
            : usingStoredQueue || queue.CompletedSourceCount > 0 || _enhancementIdleStatus.StartsWith("Stopped", StringComparison.Ordinal)
                ? "Resume enhancement"
                : "Start enhancement";
        _enhancementPrimaryAction = pendingWorkExists &&
                                    (queue.FailedSourceCount > 0 || usingStoredQueue ||
                                     queue.CompletedSourceCount > 0 ||
                                     _enhancementIdleStatus.StartsWith("Stopped", StringComparison.Ordinal))
            ? EnhancementPrimaryAction.ResumePending
            : EnhancementPrimaryAction.EnhanceSelection;
        RunEnhancementButton.Visibility = !isRunning && !unavailable ? Visibility.Visible : Visibility.Collapsed;
        DiscardPendingEnhancementButton.Visibility = pendingWorkExists && !isRunning
            ? Visibility.Visible
            : Visibility.Collapsed;
        RunEnhancementButton.IsEnabled = unfinishedCount > 0 && !isRunning;
        if (!isRunning)
        {
            EnhanceStatusText.Text = unavailable
                    ? "No files are available to enhance"
                    : usingStoredQueue
                        ? $"{queue.CompletedSourceCount:N0} of {queue.SelectedSourceCount:N0} files complete"
                        : $"0 of {unfinishedCount:N0} files complete";
            EnhanceCurrentProgress.Value = 0;
        }
        EnhanceActionNoteText.Text = unavailable
            ? "Enable or check an installation that contains this content."
            : failure is not null
            ? "Review the explanation above, then retry the unfinished work when you are ready."
            : usingStoredQueue
            ? "The interrupted queue is safe. Resume continues exactly where the saved work stopped."
            : _enhancementIdleStatus.StartsWith("Stopped", StringComparison.Ordinal)
            ? "The finished files are safe. Resume will continue with what remains."
            : isRunning
            ? RunningEnhancementActionNote()
            : string.Empty;
        EnhanceProgress.Maximum = Math.Max(1,
            usingStoredQueue ? queue.SelectedSourceCount : unfinishedCount);
        EnhanceProgress.IsIndeterminate = false;
        if (!isRunning)
        {
            EnhanceProgress.Value = usingStoredQueue
                ? Math.Min(EnhanceProgress.Maximum, queue.CompletedSourceCount)
                : 0;
        }
    }

    private async void AddGameButton_Click(object sender, RoutedEventArgs e)
    {
        if (BlockInstallationChangeDuringEnhancement("adding or changing a game"))
        {
            return;
        }
        var launcherChoice = new LauncherChoiceWindow(allowSkip: true) { Owner = this };
        if (launcherChoice.ShowDialog() != true)
        {
            return;
        }

        LauncherKind? launcherKind = launcherChoice.SelectedKind;
        string? launcherRoot = null;
        string? gameRoot = null;
        if (launcherKind is not null)
        {
            var launcherDialog = new OpenFolderDialog
            {
                Title = $"Choose the {LauncherIntegration.DisplayName(launcherKind.Value)} folder",
                Multiselect = false,
            };
            if (launcherDialog.ShowDialog(this) != true)
            {
                return;
            }
            try
            {
                launcherRoot = LauncherIntegration.ValidateLauncherRoot(
                    launcherKind.Value, launcherDialog.FolderName);
                var foundRoots = LauncherIntegration.FindGameRoots(launcherKind.Value, launcherRoot);
                if (foundRoots.Count == 1)
                {
                    gameRoot = foundRoots[0];
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                ShowError($"That is not a usable {LauncherIntegration.DisplayName(launcherKind.Value)} folder", error);
                return;
            }
        }

        if (gameRoot is null && !TryChooseRequiredGameRoot(out gameRoot))
        {
            return;
        }

        var existing = _library.Locations().FirstOrDefault(location =>
            location.GameRoot.Equals(gameRoot, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (launcherKind is null || launcherRoot is null)
            {
                GamesSummaryText.Text = $"{existing.DisplayName} already uses these FFXI files.";
                _expandedLocationId = existing.Id;
                RefreshGames();
                return;
            }
            try
            {
                var replacing = _library.LauncherConnections(existing.Id)
                    .Any(item => item.Kind == launcherKind.Value);
                if (!await DetachReplacedLauncherConnectionAsync(existing, launcherKind.Value, launcherRoot))
                {
                    return;
                }
                var connection = _library.AddLauncherConnection(existing.Id, launcherKind.Value, launcherRoot);
                _installationStateRevision++;
                var xipivotReady = TryGetReadyLauncherEndpoint(connection, out _);
                _expandedLocationId = existing.Id;
                RefreshGames();
                await SynchronizeEnabledLocationsAsync(existing.Id, showErrors: true);
                GamesSummaryText.Text = xipivotReady
                    ? $"{LauncherIntegration.DisplayName(launcherKind.Value)} was " +
                      $"{(replacing ? "changed" : "added")} for {existing.DisplayName}."
                    : $"{LauncherIntegration.DisplayName(launcherKind.Value)} was connected to {existing.DisplayName}. " +
                      "Set up XIPivot in that launcher when you want it to load Texture Foundry packs.";
            }
            catch (Exception error)
            {
                ShowError("The launcher could not be added", FriendlyInstallError(error, xipivotOperation: true));
            }
            return;
        }

        var suggestedName = launcherRoot is not null
            ? new DirectoryInfo(launcherRoot).Parent?.Name
            : new DirectoryInfo(gameRoot).Parent?.Parent?.Name;
        var nameDialog = new FriendlyNameWindow(suggestedName ?? "FFXI") { Owner = this };
        if (nameDialog.ShowDialog() != true)
        {
            return;
        }
        var friendlyName = nameDialog.FriendlyName;
        try
        {
            BeginReadyLibraryActivity();
            SetInstallationWork(true);
            GamesSummaryText.Text = "Adding and checking this installation in the background";
            var libraryRoot = _library.Root;
            var progress = new Progress<LibraryProgress>(value =>
                GamesSummaryText.Text = value.Message);
            var reconciliation = await ReconcileInstallationInBackgroundAsync(
                new InstallationReconciliationTarget(null, friendlyName, gameRoot), progress, _lifetime.Token);
            Exception? launcherRegistrationError = null;
            if (launcherKind is not null && launcherRoot is not null)
            {
                try
                {
                    await Task.Run(() =>
                    {
                        using var library = OpenLibrary(libraryRoot);
                        library.AddLauncherConnection(reconciliation.LocationId, launcherKind.Value, launcherRoot);
                    }, _lifetime.Token);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    launcherRegistrationError = error;
                    RecordNonFatalError("add-launcher-registration", error);
                }
            }
            _installationStateRevision++;
            var location = _library.Locations().Single(item => item.Id == reconciliation.LocationId);
            RefreshAllSummaries();
            await SynchronizeEnabledLocationsAsync(location.Id, showErrors: true);
            ApplyCurrentStartupStateAfterSuccessfulLibraryWork(offerFirstLibraryContinue: true);
            if (launcherRegistrationError is not null)
            {
                ShowError("The game was added, but its launcher was not connected",
                    FriendlyInstallError(launcherRegistrationError, xipivotOperation: true));
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            ShowError("This game could not be added", FriendlyInstallError(error));
        }
        finally
        {
            SetInstallationWork(false);
            EndReadyLibraryActivity();
        }
    }

    private async void RescanAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (BlockInstallationChangeDuringEnhancement("checking installations"))
        {
            return;
        }
        try
        {
            BeginReadyLibraryActivity();
            SetInstallationWork(true);
            var inspectionRevision = ++_installationStateRevision;
            try
            {
                await ReconcileConfiguredInstallationsAsync(_lifetime.Token);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _startupFailure = null;
                PreserveStartupFailure(error);
                RefreshAllSummaries();
                ApplyCurrentStartupState(startupWorkSucceeded: false);
                ShowError("Installation check stopped", error);
                return;
            }
            RefreshAllSummaries();
            var synchronizationSucceeded = await SynchronizeEnabledLocationsAsync(showErrors: true);
            await RefreshInstallationDiagnosticsAsync(inspectionRevision);
            ApplyCurrentStartupStateAfterSuccessfulLibraryWork();
            GamesSummaryText.Text = synchronizationSucceeded && _locationCheckProblems.Count == 0
                ? "Installation status is current. Disabled games were not checked."
                : "Check complete. One or more enabled games need attention. Review the details below.";
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            ShowError("Installation check stopped", error);
        }
        finally
        {
            SetInstallationWork(false);
            EndReadyLibraryActivity();
        }
    }

    private async void RenameLocationButton_Click(object sender, RoutedEventArgs e)
    {
        if (LocationFrom(sender) is not { } selected)
        {
            GamesSummaryText.Text = "Select a game location first.";
            return;
        }
        var dialog = new FriendlyNameWindow(selected.DisplayName) { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            return;
        }
        try
        {
            _library.RenameLocation(selected.Id, dialog.FriendlyName);
            _installationStateRevision++;
            // Saved-texture counts and finished-area progress are unaffected; only XIPivot's entry carries the name.
            RefreshGames();
            await SynchronizeEnabledLocationsAsync(selected.Id);
        }
        catch (Exception error)
        {
            ShowError("The location was not renamed", error);
        }
    }

    private async void RepointLocationButton_Click(object sender, RoutedEventArgs e)
    {
        if (BlockInstallationChangeDuringEnhancement("changing a game folder"))
        {
            return;
        }
        if (LocationFrom(sender) is not { } selected)
        {
            GamesSummaryText.Text = "Select a game location first.";
            return;
        }
        var dialog = new OpenFolderDialog { Title = $"Choose the new folder for {selected.DisplayName}" };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }
        if (!TryResolveFfxiGameRoot(dialog.FolderName, out var newGameRoot, out var folderProblem))
        {
            ShowError("No FFXI installation found", folderProblem);
            return;
        }
        try
        {
            BeginReadyLibraryActivity();
            SetInstallationWork(true);
            GamesSummaryText.Text = $"Checking the new folder for {selected.DisplayName} in the background";
            await ReconcileInstallationInBackgroundAsync(
                new InstallationReconciliationTarget(selected.Id, selected.DisplayName, newGameRoot),
                new Progress<LibraryProgress>(value => GamesSummaryText.Text = value.Message), _lifetime.Token);
            _locationCheckProblems.Remove(selected.Id);
            _installationStateRevision++;
            RefreshAllSummaries();
            await SynchronizeEnabledLocationsAsync(selected.Id, showErrors: true);
            ApplyCurrentStartupStateAfterSuccessfulLibraryWork();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            ShowError("The game folder could not be changed", FriendlyInstallError(error));
        }
        finally
        {
            SetInstallationWork(false);
            EndReadyLibraryActivity();
        }
    }

    private void SetLocationEnabledButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: LocationCard selected } button ||
            !bool.TryParse(button.CommandParameter?.ToString(), out var targetEnabled) ||
            selected.Enabled == targetEnabled)
        {
            return;
        }
        ToggleLocationButton_Click(sender, e);
    }

    private async void ToggleLocationButton_Click(object sender, RoutedEventArgs e)
    {
        if (BlockInstallationChangeDuringEnhancement("enabling or disabling a game"))
        {
            return;
        }
        if (LocationFrom(sender) is not { } selected)
        {
            GamesSummaryText.Text = "Select a game location first.";
            return;
        }
        try
        {
            SetInstallationWork(true);
            _installationStateRevision++;
            _locationNotices.Remove(selected.Id);
            _locationActivity[selected.Id] = selected.Enabled || selected.NeedsDetach
                ? "Disabling · removing Texture Foundry links"
                : "Enabling · checking the game files";
            RefreshGames();
            if (selected.NeedsDetach)
            {
                if (await DetachLaunchersAsync(LauncherDetachRequests(selected)) is null)
                {
                    return;
                }
                _locationRuntimeStates[selected.Id] = InspectLocationRuntime(
                    _library, _attachmentService,
                    _library.Locations().Single(location => location.Id == selected.Id));
                _locationActivity.Remove(selected.Id);
                RefreshGames();
                GamesSummaryText.Text = $"{selected.DisplayName} remains disabled, and its old Texture Foundry pack is now detached.";
                ApplyCurrentStartupStateAfterSuccessfulLibraryWork();
                return;
            }
            if (selected.Enabled)
            {
                if (await DetachLaunchersAsync(LauncherDetachRequests(selected)) is null)
                {
                    return;
                }
                _library.SetLocationEnabled(selected.Id, false);
                _locationCheckProblems.Remove(selected.Id);
                _locationRuntimeStates[selected.Id] = InspectLocationRuntime(
                    _library, _attachmentService,
                    _library.Locations().Single(location => location.Id == selected.Id));
                _locationActivity.Remove(selected.Id);
                await RefreshBrowseAsync(refreshAvailability: true, refreshCounts: true);
                GamesSummaryText.Text = $"{selected.DisplayName} is disabled. Its Texture Foundry links were removed, but all finished work is still saved.";
                ApplyCurrentStartupStateAfterSuccessfulLibraryWork();
                return;
            }
            // Disabled games are not checked at start, so this one's files may have changed since.
            await ReconcileInstallationInBackgroundAsync(
                new InstallationReconciliationTarget(selected.Id, selected.DisplayName, ExistingGameRoot(selected.GameRoot)),
                new Progress<LibraryProgress>(value => GamesSummaryText.Text = value.Message), _lifetime.Token);
            _library.SetLocationEnabled(selected.Id, true);
            await RefreshBrowseAsync(refreshAvailability: true, refreshCounts: true);
            await SynchronizeEnabledLocationsAsync(selected.Id, showErrors: true);
            ApplyCurrentStartupStateAfterSuccessfulLibraryWork();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var disabling = selected.Enabled || selected.NeedsDetach;
            ShowError(
                $"{selected.DisplayName} could not be {(disabling ? "disabled" : "enabled")}",
                FriendlyInstallError(error, xipivotOperation: disabling));
        }
        finally
        {
            _locationActivity.Remove(selected.Id);
            SetInstallationWork(false);
        }
    }

    private async Task<bool> SynchronizeEnabledLocationsAsync(
        string? requestedLocationId = null,
        bool showErrors = false)
    {
        try
        {
            await _packSyncGate.WaitAsync(_lifetime.Token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        IReadOnlyList<LocationSyncResult> results = [];
        string? finalSummary = null;
        var progressActive = true;
        var allSucceeded = false;
        BeginReadyLibraryActivity();
        try
        {
            _packSyncRunning = true;
            var targets = _library.Locations()
                .Where(item => item.Enabled &&
                    (requestedLocationId is null || item.Id.Equals(requestedLocationId, StringComparison.Ordinal)))
                .ToArray();
            foreach (var location in targets)
            {
                _locationActivity[location.Id] = "Enabled · checking saved textures";
            }
            RefreshGames();
            GamesSummaryText.Text = "Enabled · checking saved textures";
            // A modal error dialog blocks the UI thread, so any progress reports the background
            // task fired just before the failure sit in the dispatcher queue. Ignore them once the
            // task is complete so the final summary or error dialog does not get repainted by a
            // stale "Applying ... 882 of 882" message.
            var progress = new Progress<LibraryProgress>(value =>
            {
                if (!progressActive)
                {
                    return;
                }
                GamesSummaryText.Text = value.Total <= 0
                    ? value.Message
                    : $"Applying compatible saved textures · {value.Completed:N0} of {value.Total:N0}";
            });

            results = await Task.Run<IReadOnlyList<LocationSyncResult>>(() =>
            {
                using var library = OpenLibrary(_library.Root);
                var attachmentService = new FederatedAttachmentService();
                var synced = new List<LocationSyncResult>();
                var backgroundTargets = library.Locations()
                    .Where(item => item.Enabled &&
                        (requestedLocationId is null || item.Id.Equals(requestedLocationId, StringComparison.Ordinal)))
                    .ToArray();
                foreach (var location in backgroundTargets)
                {
                    _lifetime.Token.ThrowIfCancellationRequested();
                    var candidates = library.StagingCandidates(location.Id);
                    var textureCount = candidates.Count;
                    var endpoints = ReadyLauncherEndpoints(library, location.Id);
                    if (endpoints.Count == 0)
                    {
                        synced.Add(new LocationSyncResult(
                            location.Id, location.DisplayName, true,
                            textureCount > 0
                                ? "Enabled · enhanced textures ready"
                                : "Enabled · no enhanced textures ready for this installation",
                            textureCount,
                            InspectLocationRuntime(library, attachmentService, location),
                            null,
                            []));
                        continue;
                    }
                    try
                    {
                        var launcherFailures = new List<LauncherSyncFailure>();
                        if (textureCount == 0)
                        {
                            foreach (var ready in endpoints)
                            {
                                try
                                {
                                    if (attachmentService.HasManagedAttachment(
                                            location.Id, location.DisplayName, ready.Endpoint))
                                    {
                                        attachmentService.DetachLocation(
                                            location.Id, location.DisplayName, location.GameRoot, library.ViewRoot,
                                            ready.Endpoint);
                                    }
                                }
                                catch (Exception error)
                                {
                                    launcherFailures.Add(new LauncherSyncFailure(ready.ConnectionId, ready.Kind, error));
                                }
                            }
                            synced.Add(new LocationSyncResult(
                                location.Id, location.DisplayName, launcherFailures.Count == 0,
                                "Enabled · no enhanced textures yet", 0,
                                InspectLocationRuntime(library, attachmentService, location),
                                launcherFailures.FirstOrDefault()?.Error,
                                launcherFailures));
                            continue;
                        }
                        var damagedTextures = 0;
                        if (!library.CurrentLocationPackMatchesCandidates(location.Id, candidates))
                        {
                            damagedTextures = library.MaterializeLocationPackViewAsync(
                                    location.Id, candidates, progress, _lifetime.Token)
                                .GetAwaiter().GetResult().DamagedTextureCount;
                        }
                        var current = library.CurrentPackGenerationRoot(location.Id) ??
                            throw new InvalidOperationException(
                                $"Texture Foundry prepared the saved textures for {location.DisplayName} but could not reopen them.");
                        foreach (var ready in endpoints)
                        {
                            try
                            {
                                // A connection still under release 1.0.0's overlay names is
                                // re-attached here, which renames it in XIPivot.
                                if (!attachmentService.IsAttachedToGeneration(
                                        location.Id, location.DisplayName, current, ready.Endpoint,
                                        allowLegacyNames: false))
                                {
                                    attachmentService.Attach(
                                        location.Id, location.DisplayName, location.GameRoot, current, ready.Endpoint,
                                        activate: true);
                                }
                            }
                            catch (Exception error)
                            {
                                launcherFailures.Add(new LauncherSyncFailure(ready.ConnectionId, ready.Kind, error));
                            }
                        }
                        // Only reclaim older generations after XIPivot is proven to point at the
                        // newly prepared one. A failed attachment must leave its old target intact.
                        if (launcherFailures.Count == 0)
                        {
                            library.PruneSupersededLocationGenerations(location.Id, current);
                        }
                        synced.Add(new LocationSyncResult(
                            location.Id, location.DisplayName, launcherFailures.Count == 0,
                            launcherFailures.Count == 0
                                ? "Enabled · textures active"
                                : "Enabled · enhanced textures ready",
                            textureCount,
                            InspectLocationRuntime(library, attachmentService, location),
                            launcherFailures.FirstOrDefault()?.Error,
                            launcherFailures,
                            damagedTextures));
                    }
                    catch (Exception error)
                    {
                        synced.Add(new LocationSyncResult(
                            location.Id, location.DisplayName, false,
                            "Enabled · enhanced textures ready",
                            textureCount,
                            InspectLocationRuntime(library, attachmentService, location),
                            error,
                            []));
                    }
                }
                return synced;
            }, _lifetime.Token);

            foreach (var result in results)
            {
                _locationActivity.Remove(result.Id);
                var counts = _locationTextureCounts.ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
                counts[result.Id] = result.TextureCount;
                _locationTextureCounts = counts;
                _locationRuntimeStates[result.Id] = result.RuntimeState;
                foreach (var launcher in result.RuntimeState.Launchers)
                {
                    _launcherNotices.Remove(launcher.ConnectionId);
                }
                foreach (var failure in result.LauncherFailures)
                {
                    var message = FriendlyInstallError(failure.Error, xipivotOperation: true);
                    _launcherNotices[failure.ConnectionId] = new LauncherNotice(message,
                        RetryAllowed: IsGameRunningMessage(message) ||
                            ExceptionChain(failure.Error).Any(item => item is OtherTextureFoundryLinkException));
                }
                if (!result.Success && result.LauncherFailures.Count == 0 && result.Error is not null)
                {
                    _locationNotices[result.Id] =
                        $"The enhanced texture pack could not be prepared: {FriendlyInstallError(result.Error)}";
                }
                else if (result.DamagedTextures > 0)
                {
                    _locationNotices[result.Id] =
                        $"{result.DamagedTextures:N0} saved texture{(result.DamagedTextures == 1 ? " was" : "s were")} damaged and " +
                        "left out of this game's pack. Enhance the same content again to remake " +
                        $"{(result.DamagedTextures == 1 ? "it" : "them")}.";
                }
                else
                {
                    _locationNotices.Remove(result.Id);
                }
            }
            var failures = results.Where(item => !item.Success).ToArray();
            allSucceeded = failures.Length == 0;
            finalSummary = failures.Length == 0
                ? requestedLocationId is not null && results.Count == 1
                    ? $"{results[0].DisplayName} is up to date."
                    : "Enabled games are up to date. Each installation keeps its own compatible saved textures."
                : $"{failures.Length:N0} enabled game{(failures.Length == 1 ? string.Empty : "s")} need attention; the others are up to date.";
            if (requestedLocationId is null)
            {
                if (allSucceeded)
                {
                    _savedTextureSyncWarning = null;
                }
            }
            if (showErrors)
            {
                var requestedFailures = failures
                    .Where(item => requestedLocationId is null || item.Id.Equals(requestedLocationId, StringComparison.Ordinal))
                    .ToArray();
                if (requestedFailures.Length > 0)
                {
                    FoundryMessageWindow.ShowMessage(this,
                        "A texture connection needs attention",
                        string.Join(Environment.NewLine + Environment.NewLine, requestedFailures.Select(item =>
                        {
                            if (item.LauncherFailures.Count > 0)
                            {
                                return string.Join(Environment.NewLine, item.LauncherFailures.Select(failure =>
                                    $"{item.DisplayName} · {LauncherIntegration.DisplayName(failure.Kind)}: " +
                                    FriendlyInstallError(failure.Error, xipivotOperation: true)));
                            }
                            return $"{item.DisplayName}: {FriendlyInstallError(item.Error!)}";
                        })),
                        FoundryMessageKind.Error);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The window is closing. No user-facing error is needed.
        }
        catch (Exception error)
        {
            RecordNonFatalError("saved-texture-sync", error);
            if (showErrors)
            {
                ShowError("Saved textures could not be prepared", error);
            }
            else
            {
                finalSummary = $"Saved textures could not be prepared: {error.Message} Use Check installations to retry.";
                _savedTextureSyncWarning = finalSummary;
            }
        }
        finally
        {
            progressActive = false;
            foreach (var location in _locationActivity.Keys.ToArray())
            {
                _locationActivity.Remove(location);
            }
            _packSyncRunning = false;
            _packSyncGate.Release();
            if (!_lifetime.IsCancellationRequested)
            {
                RefreshGames();
                if (finalSummary is not null)
                {
                    GamesSummaryText.Text = finalSummary;
                }
            }
            EndReadyLibraryActivity();
        }
        if (_enhancementCompletionReceipt is not null && !_lifetime.IsCancellationRequested)
        {
            _enhancementCompletionPresentation = allSucceeded
                ? ResolveEnhancementCompletionPresentation()
                : EnhancementCompletionPresentation.ConnectionNeedsAttention;
        }
        return allSucceeded;
    }

    private async void RemoveLocationButton_Click(object sender, RoutedEventArgs e)
    {
        if (BlockInstallationChangeDuringEnhancement("removing a game"))
        {
            return;
        }
        if (LocationFrom(sender) is not { } selected)
        {
            GamesSummaryText.Text = "Select a game location first.";
            return;
        }
        if (!FoundryMessageWindow.Confirm(this,
                "Remove game location",
                $"Remove {selected.DisplayName} from Texture Foundry? The game files will not be changed, and finished textures remain saved.",
                "Remove game"))
        {
            return;
        }
        try
        {
            SetInstallationWork(true);
            _locationActivity[selected.Id] = "Removing · detaching Texture Foundry links";
            RefreshGames();
            var libraryRoot = _library.Root;
            // Detaching, deleting this installation's rows, and recomputing the remaining
            // aggregates all run off the UI thread. Only this installation is touched; the
            // other installations keep their own current inventory, attachment, and saved textures.
            if (await DetachLaunchersAsync(LauncherDetachRequests(selected)) is null)
            {
                return;
            }
            await Task.Run(() =>
            {
                using var library = OpenLibrary(libraryRoot);
                library.RemoveLocation(selected.Id);
            }, _lifetime.Token);
            _installationStateRevision++;
            _locationActivity.Remove(selected.Id);
            _locationNotices.Remove(selected.Id);
            _locationCheckProblems.Remove(selected.Id);
            _locationRuntimeStates.Remove(selected.Id);
            await RefreshBrowseAsync(refreshAvailability: true, refreshCounts: true);
            ApplyCurrentStartupStateAfterSuccessfulLibraryWork();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            ShowError(
                "This installation could not be removed",
                FriendlyInstallError(error, xipivotOperation: true));
        }
        finally
        {
            _locationActivity.Remove(selected.Id);
            SetInstallationWork(false);
        }
    }

    private void FamiliesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RefreshSelectedFamilyChoices();
    }

    private void RefreshSelectedFamilyChoices()
    {
        var nextFamily = (FamiliesList.SelectedItem as FamilyChoice)?.Node;
        _selectedFamily = nextFamily;
        if (_selectedFamily is null)
        {
            FamilyTitleText.Text = "Choose a category";
            ChoicesTree.ItemsSource = null;
            _currentFamilyChoices = [];
            _selectableFamilyChoiceIds = [];
            SelectFamilyCheckBox.IsChecked = false;
            SelectFamilyCheckBox.IsEnabled = false;
            return;
        }
        FamilyTitleText.Text = _selectedFamily.Label;
        _currentFamilyChoices = ChoiceRowsForFamily(_selectedFamily);
        var selectableRows = _currentFamilyChoices.Where(item => item.IsSelectable).ToArray();
        _selectableFamilyChoiceIds = selectableRows
            .SelectMany(item => item.SelectableLogicalNodeIds)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (!_familyHasContent.TryGetValue(_selectedFamily.Id, out var hasContent))
        {
            hasContent = (_browseSelection?.View.PathCount([_selectedFamily.Id]) ?? 0) > 0;
            _familyHasContent[_selectedFamily.Id] = hasContent;
        }
        SelectFamilyCheckBox.IsEnabled = _completionSummaryReady && hasContent && _selectableFamilyChoiceIds.Count > 0;
        SelectFamilyCheckBox.IsChecked = SelectionState(selectableRows.Select(item => item.Selected));
        ApplyChoiceSearch();
    }

    private void ChoiceSearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyChoiceSearch();

    private void ApplyChoiceSearch()
    {
        if (ChoicesTree is null || ChoiceSearchBox is null)
        {
            return;
        }
        var query = ChoiceSearchBox.Text.Trim();
        if (query.Length == 0)
        {
            ChoicesTree.ItemsSource = _currentFamilyChoices;
            return;
        }
        ChoicesTree.ItemsSource = _currentFamilyChoices
            .Select(item => FilterChoice(item, query))
            .Where(item => item is not null)
            .Cast<ChoiceTreeNode>()
            .ToArray();
    }

    private static ChoiceTreeNode? FilterChoice(ChoiceTreeNode node, string query)
    {
        if (node.Label.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return node;
        }
        var children = node.Children
            .Select(child => FilterChoice(child, query))
            .Where(child => child is not null)
            .Cast<ChoiceTreeNode>()
            .ToArray();
        return children.Length == 0
            ? null
            : new ChoiceTreeNode(
                node.Key,
                node.Label,
                node.LogicalNodeIds,
                node.Selected,
                node.SelectableLogicalNodeIds,
                children,
                true,
                node.CompletionLabel);
    }

    private IReadOnlyList<ChoiceTreeNode> ChoiceRowsForFamily(LogicalNodeSummary family) =>
        family.Id.Equals("family:environment", StringComparison.Ordinal)
            ? _worldChoices
            : BuildNormalChoices(family.Id);

    private void AllSupportedCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box || _allSupportedChoiceIds.Count == 0)
        {
            return;
        }
        ResetEnhancementOutcome();
        TryChangeLibrary(() => _library.SetLogicalSelections(
            _allSupportedChoiceIds,
            LogicalSelectionToggle.TargetState(_allSupportedSelectionState)));
        e.Handled = true;
        _ = RefreshSelectionSummariesAsync();
    }

    private void SelectFamilyCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box)
        {
            return;
        }
        if (_selectedFamily is null || _selectableFamilyChoiceIds.Count == 0)
        {
            return;
        }
        ResetEnhancementOutcome();
        TryChangeLibrary(() => _library.SetLogicalSelections(
            _selectableFamilyChoiceIds,
            LogicalSelectionToggle.TargetState(SelectionState(
                _currentFamilyChoices.Where(item => item.IsSelectable).Select(item => item.Selected)))));
        e.Handled = true;
        _ = RefreshSelectionSummariesAsync();
    }

    private void ChoiceTreeCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box || box.Tag is not ChoiceTreeNode node)
        {
            return;
        }
        ResetEnhancementOutcome();
        TryChangeLibrary(() => _library.SetLogicalSelections(
            node.SelectableLogicalNodeIds,
            LogicalSelectionToggle.TargetState(node.Selected)));
        e.Handled = true;
        _ = RefreshSelectionSummariesAsync();
    }

    /// <summary>A change made straight from a click: a busy library shows a message instead of closing the app.</summary>
    private bool TryChangeLibrary(Action change)
    {
        try
        {
            change();
            return true;
        }
        catch (Exception error)
        {
            RecordNonFatalError("library-change", error);
            ShowError("That change was not saved", error);
            return false;
        }
    }

    private LogicalSelectionSummary BrowseSummary() => _browseSelection?.Summary
        ?? new LogicalSelectionSummary(0, 0, [], _library.ActiveRecipe);

    private Task RefreshSelectionSummariesAsync()
    {
        if (_browseSelection is not null)
            _browseSelection = _browseSelection.View.Selection(_library);
        RefreshChoose(summary: BrowseSummary(), selectionPreview: _browseSelection?.Preview);
        RefreshEnhance(_browseSelection?.Preview, BrowseSummary());
        return Task.CompletedTask;
    }

    private async Task RefreshBrowseAsync(bool refreshAvailability = false, bool refreshEvidence = false,
        bool refreshCounts = false)
    {
        var version = ++_browseRefreshVersion;
        try
        {
            var recipe = _library.ActiveRecipe;
            _completionSummaryReady = false;
            _supportedLibraryProgressReady = false;
            _logicalProgress = new Dictionary<string, LogicalNodeProgress>();
            RefreshChoose(summary: BrowseSummary());
            SelectLibraryProgressText.Text = "Checking saved textures…";
            SelectLibraryPercentText.Text = "—";
            EnhanceActionNoteText.Text = "Checking saved textures…";
            RunEnhancementButton.IsEnabled = false;
            AllSupportedCheckBox.IsEnabled = false;
            ChoicesTree.IsEnabled = false;
            SelectFamilyCheckBox.IsEnabled = false;
            EnhanceSelectionPanel.Visibility = Visibility.Collapsed;
            EnhanceCompletionPanel.Visibility = Visibility.Collapsed;
            await _browseGate.WaitAsync(_lifetime.Token);
            (LibraryBrowseView View, IReadOnlyDictionary<string, int>? Counts) result;
            try
            {
                result = await Task.Run(() =>
                {
                    using var library = OpenLibrary(_library.Root);
                    var view = _browseSession.Prepare(library, recipe, refreshAvailability, refreshEvidence);
                    return (view, refreshCounts ? library.CompatibleSavedTextureCounts() : null);
                }, _lifetime.Token);
            }
            finally { _browseGate.Release(); }
            if (_lifetime.IsCancellationRequested || version != _browseRefreshVersion || _library.ActiveRecipe != recipe) return;
            // Selection may have changed while a worker was finishing; project the current intent.
            _browseSelection = result.View.Selection(_library);
            _logicalProgress = result.View.LogicalProgress;
            _supportedLibraryProgress = result.View.LibraryProgress;
            _completionSummaryReady = _supportedLibraryProgressReady = true;
            if (result.Counts is not null) _locationTextureCounts = result.Counts;
            _familyHasContent.Clear();
            _supportedChoicePathCount = result.View.LibraryProgress.PathCount;
            RefreshGames();
            RefreshChoose(summary: _browseSelection.Summary, selectionPreview: _browseSelection.Preview);
            RefreshEnhance(_browseSelection.Preview, _browseSelection.Summary);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (version == _browseRefreshVersion && !_lifetime.IsCancellationRequested)
            {
                SelectLibraryProgressText.Text = "Saved textures could not be checked";
                RecordNonFatalError("library-browse", error);
                ShowError("Saved textures could not be checked", error);
            }
        }
    }

    private async void AppearanceSegment_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string value } button ||
            !int.TryParse(value, out var selectedIndex))
        {
            return;
        }

        // Let WPF paint the selected segment before the existing recipe and queue work begins.
        await Dispatcher.Yield(DispatcherPriority.Render);
        if (button.IsChecked != true)
        {
            return;
        }

        if (button.GroupName.Equals("Detail", StringComparison.Ordinal))
        {
            ScaleCombo.SelectedIndex = selectedIndex;
        }
        else
        {
            ColorCombo.SelectedIndex = selectedIndex;
        }
    }

    private async void AppearanceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        try
        {
            await ChangeTreatmentAsync();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            RecordNonFatalError("treatment-change", error);
            ShowError("The scale or color could not be changed", error);
            TryChangeLibrary(() => ShowTreatmentSelection(_library.ActiveRecipe));
        }
    }

    private void ShowTreatmentSelection(string recipe)
    {
        _loadingRecipe = true;
        ScaleCombo.SelectedIndex = DetailChoiceIndex(recipe);
        ColorCombo.SelectedIndex = BuildVariants.IsEnhancedColor(recipe) ? 1 : 0;
        SyncTreatmentControls(recipe);
        _loadingRecipe = false;
    }

    private async Task ChangeTreatmentAsync()
    {
        if (_loadingRecipe || ScaleCombo.SelectedItem is not ComboBoxItem scaleItem ||
            ColorCombo.SelectedItem is not ComboBoxItem colorItem ||
            !TryParseDetailChoice(scaleItem.Tag, out var scale, out var doublePassFourX))
        {
            return;
        }
        if (_enhancementCancellation is not null)
        {
            ShowTreatmentSelection(_library.ActiveRecipe);
            return;
        }
        var recipe = BuildVariants.FromAppearance(
            colorItem.Tag?.ToString()?.Equals("enhanced", StringComparison.OrdinalIgnoreCase) == true,
            scale,
            doublePassFourX);
        var previousRecipe = _library.ActiveRecipe;
        var pending = _library.PendingEnhancementQueue();
        if (!recipe.Equals(previousRecipe, StringComparison.Ordinal) &&
            pending.QueuedSourceCount + pending.FailedSourceCount > 0)
        {
            var dialog = new PendingEnhancementWindow(
                pending.QueuedSourceCount + pending.FailedSourceCount,
                BrowseSummary().SelectedPathCount)
            {
                Owner = this,
            };
            if (dialog.ShowDialog() != true ||
                dialog.Choice == PendingEnhancementChoice.ResumeSavedQueue)
            {
                ShowTreatmentSelection(previousRecipe);
                if (dialog.Choice == PendingEnhancementChoice.ResumeSavedQueue)
                {
                    ShowPage(EnhancePage, EnhanceNav);
                }
                return;
            }
            _library.DiscardPendingEnhancements();
        }
        ResetEnhancementOutcome();
        _library.ActiveRecipe = recipe;
        _completionSummaryReady = false;
        _supportedLibraryProgressReady = false;
        _logicalProgress = new Dictionary<string, LogicalNodeProgress>(StringComparer.Ordinal);
        SyncTreatmentControls(recipe);
        // The accepted treatment is already known; do not wait for catalog/queue counts
        // before acknowledging it in the shared header on all three pages.
        RefreshTreatmentSummary(recipe);
        await RefreshBrowseAsync();
    }

    private void GamingModeCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingGpuMode)
        {
            return;
        }
        var requestedMode = GamingModeCheckBox.IsChecked == true
            ? GpuWorkloadModes.Gaming
            : GpuWorkloadModes.FullSpeed;
        var previousMode = _library.GpuWorkloadMode;
        try
        {
            _library.GpuWorkloadMode = requestedMode;
            if (_enhancementCancellation is not null && _gpuWorkloadControlPath is not null)
            {
                WriteGpuWorkloadControl(_gpuWorkloadControlPath, requestedMode);
            }
            if (_normalMapGpuControlPath is not null)
            {
                WriteGpuWorkloadControl(_normalMapGpuControlPath, requestedMode);
            }
        }
        catch (Exception error)
        {
            try
            {
                _library.GpuWorkloadMode = previousMode;
                if (_enhancementCancellation is not null && _gpuWorkloadControlPath is not null)
                {
                    WriteGpuWorkloadControl(_gpuWorkloadControlPath, previousMode);
                }
            }
            catch (Exception undoError)
            {
                RecordNonFatalError("gpu-mode-undo", undoError);
            }
            ShowError("GPU use could not be changed", error);
        }
        _loadingGpuMode = true;
        GamingModeCheckBox.IsChecked = _library.GpuWorkloadMode == GpuWorkloadModes.Gaming;
        _loadingGpuMode = false;
        RefreshGpuModeSwitchIndicator();
    }

    private async void ChoiceTreeExpander_Expanded(object sender, RoutedEventArgs e)
    {
        if (sender is not Expander { DataContext: ChoiceTreeNode node } || !node.TryBeginDeferredLoad())
        {
            return;
        }
        try
        {
            var children = _browseSelection?.Nodes(node.Key) ?? [];
            await Task.CompletedTask;
            if (_lifetime.IsCancellationRequested)
            {
                return;
            }
            node.LoadChildren(children.Where(item => item.MemberPathCount > 0).Select(BuildFlatChoice).ToArray());
        }
        catch (OperationCanceledException)
        {
            // The window is closing.
        }
        catch (Exception error)
        {
            node.AllowDeferredRetry();
            RecordNonFatalError("unclassified-dat-list", error);
        }
    }

    private async void CompareAppearancesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_comparisonOpen)
        {
            return;
        }
        _comparisonOpen = true;
        ComparisonProgressWindow? preparing = null;
        using var comparisonCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        try
        {
            var nodeIds = ComparisonNodeIds();
            if (nodeIds.Count == 0)
            {
                return;
            }
            var sources = _library.RepresentativeSources(nodeIds, 10);
            if (sources.Count == 0)
            {
                return;
            }
            var location = _library.Locations().Single(item => item.Id == sources[0].LocationId);
            var enhanceRecipes = await ResolveEnhanceRecipesForRunAsync(_lifetime.Token);
            if (enhanceRecipes is null)
            {
                return;
            }
            preparing = new ComparisonProgressWindow { Owner = this };
            preparing.CancelRequested += (_, _) =>
            {
                comparisonCancellation.Cancel();
                IsEnabled = true;
            };
            preparing.Show();
            IsEnabled = false;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            preparing.SetStatus("Preparing samples");
            await using var previewWorkspace = await Task.Run(
                () => AppearancePreviewWorkspace.Create(_library.Root, location.GameRoot),
                comparisonCancellation.Token);
            var store = previewWorkspace.Store;
            var project = previewWorkspace.Project;
            var sourcesByPath = sources.ToDictionary(
                source => Path.GetFullPath(source.SourcePath),
                StringComparer.OrdinalIgnoreCase);
            JobManifest PreviewManifest(PackEntry entry) => store.ToJobManifest(
                project,
                entry,
                sourcesByPath[Path.GetFullPath(entry.SourceDatPath)]);
            foreach (var source in sources)
            {
                var entry = store.AddEntry(project, source.SourcePath);
                store.WriteEntryJobManifest(project, entry, source);
            }
            var analyzePath = Path.Combine(project.WorkspacePath, "logs", "analyze-many.json");
            preparing.SetStatus("Finding representative textures");
            var analysis = await _pythonWorker.AnalyzeManyAsync(
                project.Entries.Select(PreviewManifest).ToArray(),
                analyzePath,
                progress: new Progress<string>(_ => preparing.SetStatus("Preparing the source textures")),
                cancellationToken: comparisonCancellation.Token);
            using (store.BeginEntryCheckpointBatch(project))
            {
                store.ApplyAnalysisBatchResults(project, analysis);
            }
            store.Save(project);
            var ready = project.Entries.Where(entry =>
                    entry.Stages.Single(stage => stage.Name == "Analyze").Status == JobStageStatus.Completed)
                .Select(PreviewManifest)
                .ToArray();
            if (ready.Length == 0)
            {
                throw new InvalidDataException("The selected files contain no texture that can be previewed.");
            }
            var output = Path.Combine(project.WorkspacePath, "appearance-comparison");
            preparing.SetStatus("Creating 2x, 3x, and 4x samples. This step uses the GPU.");
            var result = await _pythonWorker.PreviewAppearancesAsync(
                ready,
                output,
                10,
                new Progress<string>(_ => preparing.SetStatus("Creating the comparison images")),
                comparisonCancellation.Token,
                enhanceRecipes: enhanceRecipes);
            ComparisonSampleLabels.Apply(result.Report.ReviewReport, sources);
            var review = new ReviewWindow(
                [new ProjectReviewSource("Appearance comparison", result.Report.ReviewReport)],
                _library.ActiveRecipe,
                chooseAppearance: false,
                comparisonOnly: true)
            {
                Owner = this,
            };
            preparing.CompleteAndClose();
            preparing = null;
            IsEnabled = true;
            review.ShowDialog();
        }
        catch (OperationCanceledException) when (comparisonCancellation.IsCancellationRequested)
        {
            // The preparation dialog owns cancellation feedback.
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            preparing?.CompleteAndClose();
            preparing = null;
            IsEnabled = true;
            ShowError("Compare Samples stopped",
                FriendlyEnhancementFailure(LibraryDatabaseErrors.FriendlyMessage(error)));
        }
        finally
        {
            preparing?.CompleteAndClose();
            IsEnabled = true;
            _comparisonOpen = false;
        }
    }

    private async void ImportLegacyButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SetBusy("Importing exact legacy evidence");
            _legacyStore ??= new PackProjectStore(_projectRoot);
            var report = await _library.ImportLegacyProjectsAsync(_legacyStore,
                new Progress<LibraryProgress>(value => EnhanceStatusText.Text = value.Message), _lifetime.Token);
            EnhanceStatusText.Text = $"Import complete: {report.ImportedCheckpointCount:N0} checkpoints and " +
                                     $"{report.ImportedBuiltDatCount:N0} validated built DATs reused.";
            RefreshEnhance();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            ShowError("Legacy import stopped safely", error);
        }
        finally
        {
            ClearBusy();
        }
    }

    private void QueueEnhancementButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var queue = _library.QueueSelectedEnhancements();
            EnhanceProgress.Maximum = Math.Max(1, queue.QueuedSourceCount + queue.CompletedSourceCount);
            EnhanceProgress.Value = queue.CompletedSourceCount;
            EnhanceStatusText.Text = $"{queue.ReusableSourceCount:N0} selected textures are ready and will be reused; " +
                                     $"{queue.QueuedSourceCount:N0} are queued for {FriendlyRecipe(queue.RecipeId)}.";
            RefreshChoose(refreshProgress: true);
        }
        catch (Exception error)
        {
            ShowError("The enhancement delta could not be calculated", error);
        }
    }

    private async void RunEnhancementButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await RunEnhancementAsync();
        }
        catch (Exception error) when (!_isClosing)
        {
            RecordNonFatalError("enhancement", error);
            ShowError("Enhancement could not continue", error);
        }
        catch (Exception)
        {
            // The window is closing.
        }
    }

    private async Task RunEnhancementAsync()
    {
        if (_enhancementCancellation is not null)
        {
            return;
        }
        if (_installationWorkRunning || _packOperationRunning)
        {
            FoundryMessageWindow.ShowMessage(this, "Library work is running",
                "Wait for the current game, launcher or pack change to finish before starting enhancement.");
            return;
        }
        // The persistent model recipes are resolved once here and fixed for the whole run.
        var enhanceRecipes = await ResolveEnhanceRecipesForRunAsync(_lifetime.Token);
        if (enhanceRecipes is null || _enhancementCancellation is not null || _installationWorkRunning ||
            _packOperationRunning)
        {
            return;
        }
        var selection = _library.SelectionSummary();
        var pending = _library.PendingEnhancementQueue();
        var pendingWorkExists = pending.QueuedSourceCount > 0 || pending.FailedSourceCount > 0;
        var compatibility = _browseSelection?.View.Recipe == _library.ActiveRecipe
            ? _browseSelection.View.CreateEnhancementCompatibilitySession()
            : _library.CreateEnhancementCompatibilitySession();
        if (compatibility.ModelRecipes.Identity != enhanceRecipes.Identity)
        {
            FoundryMessageWindow.ShowMessage(this, "Model recipes changed",
                "The Enhance model recipes changed while starting. Start Enhance again.");
            return;
        }
        var resumePending = pendingWorkExists &&
                            (_enhancementPrimaryAction == EnhancementPrimaryAction.ResumePending ||
                             selection.SelectedPathCount == 0 ||
                             _library.SelectionMatchesPendingEnhancementQueue(compatibility));
        var replacePending = false;
        if (pendingWorkExists && selection.SelectedPathCount > 0 && !resumePending)
        {
            var dialog = new PendingEnhancementWindow(
                pending.QueuedSourceCount + pending.FailedSourceCount,
                selection.SelectedPathCount)
            {
                Owner = this,
            };
            if (dialog.ShowDialog() != true)
            {
                return;
            }
            resumePending = dialog.Choice == PendingEnhancementChoice.ResumeSavedQueue;
            replacePending = dialog.Choice == PendingEnhancementChoice.ReplaceWithSelection;
        }
        if (selection.SelectedPathCount == 0 && !resumePending)
        {
            ShowPage(ChoosePage, ChooseNav);
            return;
        }
        if (!ConfirmFreeSpace())
        {
            return;
        }
        var synchronizeFinishedWork = false;
        var makeNormalMaps = false;
        string? runRecipeId = null;
        string? runError = null;
        if (await StopNormalMapsAsync()) _normalMapsWaiting = true;   // (they go on when Enhance ends, however it ends)
        if (_enhancementCancellation is not null || _installationWorkRunning || _packOperationRunning)
        {
            if (_normalMapsWaiting) StartNormalMaps();
            return;
        }
        try
        {
            ResetEnhancementOutcome();
            _enhancementCompletedThisRun = 0;
            _enhancementRunTotal = 0;
            if (replacePending)
            {
                _library.DiscardPendingEnhancements();
            }
            _enhancementCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            RefreshKeepAwake();
            RefreshModelsAvailability();
            RefreshPacksAvailability();
            RunEnhancementButton.IsEnabled = false;
            RefreshInstallationActionAvailability();
            EnhanceActionNoteText.Text = "Checking saved textures for this scale and color...";
            var libraryRoot = _library.Root;
            var start = await Task.Run(() =>
            {
                using var library = OpenLibrary(libraryRoot);
                if (resumePending) return (Queue: library.ResumePendingEnhancements(), Compatibility: compatibility);
                library.UseCompatibleSelectedVariants(compatibility, _lifetime.Token);
                _lifetime.Token.ThrowIfCancellationRequested();
                return (Queue: library.QueueSelectedEnhancements(compatibility), Compatibility: compatibility);
            }, _enhancementCancellation.Token);
            var queue = start.Queue;
            runRecipeId = queue.RecipeId;
            if (queue.QueuedSourceCount == 0)
            {
                EnhanceStatusText.Text = "Preparing the saved textures for enabled libraries.";
                makeNormalMaps = true;
            }
            else
            {
                (makeNormalMaps, runError) = await RunQueuedEnhancementsAsync(
                    queue, start.Compatibility, _enhancementCancellation.Token);
                var selectionPreview = RefreshChoose(refreshProgress: true);
                RefreshEnhance(selectionPreview);
            }
            synchronizeFinishedWork = true;
        }
        catch (OperationCanceledException) when (_isClosing)
        {
            // The window is shutting down; no UI or library refresh is safe or useful now.
        }
        catch (OperationCanceledException)
        {
            _enhancementIdleStatus = "Stopped. Finished files were saved, and the remaining work can be resumed.";
            EnhanceStatusText.Text = _enhancementIdleStatus;
            CountFilesFinishedBeforeStop();
            // Stop keeps every completed DAT, so the run's pack reflects that saved work.
            synchronizeFinishedWork = _enhancementCompletedThisRun > 0;
        }
        catch (Exception) when (_isClosing)
        {
            // Closing cancels the worker and disposes the library. Its final continuation must be quiet.
        }
        catch (Exception error)
        {
            RecordNonFatalError("enhancement", error);
            _enhancementIdleStatus = "Enhancement stopped. Finished files remain saved.";
            runError = LibraryDatabaseErrors.FriendlyMessage(error);
            CountFilesFinishedBeforeStop();
            synchronizeFinishedWork = _enhancementCompletedThisRun > 0;
        }
        finally
        {
            _enhancementCancellation?.Dispose();
            _enhancementCancellation = null;
            RefreshKeepAwake();
            if (!_isClosing) RefreshModelsAvailability();
            if (!_isClosing) RefreshPacksAvailability();
            RefreshInstallationActionAvailability();
            _activeGpuWorkloadMode = null;
            DeleteEnhancementRunControls();
            _stopAfterCurrentDatRequested = false;
            _finalizingGracefulStop = false;
            _stopImmediatelyRequested = false;
            _enhancementTimeEstimator = null;
            _enhancementEstimatedFinishAt = null;
            _enhancementStopwatch.Stop();
            _enhancementUiTimer.Stop();
            if (!_isClosing)
            {
                EnhanceProgress.IsIndeterminate = false;
                CancelEnhancementButton.IsEnabled = false;
                RefreshGames();
                RefreshEnhance();
            }
        }
        if (synchronizeFinishedWork && !_isClosing)
        {
            if (runRecipeId is not null) RecordRunTexturePack(runRecipeId);
            if (_enhancementCompletionReceipt is not null)
            {
                EnhanceCompletionStatusText.Text = "Preparing the finished textures for your enabled libraries.";
            }
            else
            {
                EnhanceActionNoteText.Text = "Finished work is being prepared for enabled libraries.";
            }
            // Enhance also updates the transparency of saved files (GitHub #13); their older copies go the same way.
            await RemoveOlderTexturesAsync();
            await SynchronizeEnabledLocationsAsync();
            if (_enhancementRunTotal == 0) await RefreshSelectionSummariesAsync();
            else RefreshEnhance();
            _ = RefreshTextureUpdateNoticeAsync();
        }
        if (_isClosing)
        {
            return;
        }
        if (makeNormalMaps || _normalMapsWaiting) StartNormalMaps();
        if (runError is not null)
        {
            ShowError("Enhancement stopped",
                FriendlyEnhancementFailure(runError) + "\n\nFinished files are saved. Start again to continue with the rest.");
        }
    }

    /// <summary>Runs the queue batch by batch. A crash fails its own batch and the run goes on with the next;
    /// three crashed batches in a row end it. Finished is false when files are left because the run stopped.</summary>
    private async Task<(bool Finished, string? Error)> RunQueuedEnhancementsAsync(
        EnhancementQueueSummary queue,
        EnhancementCompatibilitySession compatibility,
        CancellationToken cancellationToken)
    {
        var gpuWorkloadMode = _library.GpuWorkloadMode;
        _gpuWorkloadControlPath = CreateGpuWorkloadControl(gpuWorkloadMode);
        _stopAfterCurrentDatControlPath = CreateStopAfterCurrentDatControlPath();
        _activeGpuWorkloadMode = gpuWorkloadMode;
        _stopAfterCurrentDatRequested = false;
        _finalizingGracefulStop = false;
        _stopImmediatelyRequested = false;
        RefreshInstallationActionAvailability();
        RefreshGames();
        _enhancementStopwatch.Restart();
        _enhancementStage = "Starting enhancement";
        _enhancementCompletedThisRun = 0;
        _enhancementRunTotal = queue.QueuedSourceCount;
        _enhancementSelectionTotal = queue.SelectedSourceCount;
        _enhancementStartingReusable = queue.ReusableSourceCount;
        _enhancementEstimateSampleCompleted = 0;
        _enhancementEstimateSampleElapsed = TimeSpan.Zero;
        _enhancementTimeEstimator = new RollingBatchTimeEstimator(
            Math.Min(EnhancementEstimateSampleSize, _enhancementRunTotal),
            Math.Min(EnhancementEstimateSampleSize, _enhancementRunTotal),
            TimeSpan.Zero);
        _enhancementTimeEstimator.Estimate(TimeSpan.Zero, 0, _enhancementRunTotal);
        _enhancementEstimatedFinishAt = null;
        _enhancementCurrentStepStartedAt = DateTimeOffset.UtcNow;
        _enhancementCurrentStepKey = "starting";
        _enhancementUiTimer.Start();
        RunEnhancementButton.IsEnabled = false;
        RunEnhancementButton.Visibility = Visibility.Collapsed;
        DiscardPendingEnhancementButton.Visibility = Visibility.Collapsed;
        SelectMoreContentButton.Visibility = Visibility.Collapsed;
        ReturnToLibrariesButton.Visibility = Visibility.Collapsed;
        CancelEnhancementButton.IsEnabled = true;
        CancelEnhancementButton.Visibility = Visibility.Visible;
        EnhanceFailurePanel.Visibility = Visibility.Collapsed;
        EnhanceCurrentDatPanel.Visibility = Visibility.Visible;
        EnhanceActionNoteText.Text = RunningEnhancementActionNote();
        var totalSelected = queue.SelectedSourceCount;
        EnhanceProgress.Maximum = Math.Max(1, totalSelected);
        EnhanceProgress.Value = Math.Min(EnhanceProgress.Maximum, _enhancementStartingReusable);
        EnhanceCurrentProgress.Value = 0;
        _enhancementCurrentProgressPhase = "starting";
        _enhancementCurrentStepKey = "starting";
        _enhancementCurrentStepStartedAt = DateTimeOffset.UtcNow;
        EnhanceCurrentStatusText.Text = "Preparing files for enhancement";
        EnhanceCurrentActivityText.Text = "Starting now";
        RefreshRunningEnhancementStatus();
        // The run works off the UI thread, so it needs its own library handle: one handle can't serve two threads.
        var libraryRoot = _library.Root;
        using var runLibrary = await Task.Run(() => OpenLibrary(libraryRoot), cancellationToken);
        var runner = new CumulativeEnhancementRunner(runLibrary, _pythonWorker, compatibility);
        var processingSession = _pythonWorker.BeginEnhancementProcessSession();
        var crashedInARow = 0;
        try
        {
            while (true)
            {
                var batchStartedAt = _enhancementStopwatch.Elapsed;
                var progressActive = true;
                EnhanceProgress.IsIndeterminate = false;
                var progress = new Progress<LibraryProgress>(value =>
                {
                    if (!progressActive)
                    {
                        return;
                    }
                    ApplyEnhancementProgress(value);
                    EnhanceProgress.Value = Math.Min(
                        EnhanceProgress.Maximum,
                        _enhancementStartingReusable + _enhancementCompletedThisRun);
                    RefreshRunningEnhancementStatus();
                });
                var gpuControlPath = _gpuWorkloadControlPath;
                var stopControlPath = _stopAfterCurrentDatControlPath;
                CumulativeEnhancementBatchResult result;
                try
                {
                    result = await Task.Run(() => runner.RunNextBatchAsync(
                        EnhancementBatchSize, progress, cancellationToken, gpuWorkloadMode,
                        gpuControlPath, stopControlPath));
                }
                finally
                {
                    progressActive = false;
                }
                _enhancementCompletedThisRun += result.Completed;
                var representativeCompleted = Math.Min(result.Completed, result.NewGpuDatCount);
                if (representativeCompleted > 0)
                {
                    _enhancementEstimateSampleCompleted += representativeCompleted;
                    _enhancementEstimateSampleElapsed += _enhancementStopwatch.Elapsed - batchStartedAt;
                }
                UpdateEnhancementEstimate();
                // Counted here; the real numbers are read once, when the run ends.
                _supportedLibraryProgress = _supportedLibraryProgress with
                {
                    FinishedPathCount = Math.Min(
                        _supportedLibraryProgress.PathCount,
                        _supportedLibraryProgress.FinishedPathCount + result.Completed),
                };
                RefreshSelectSummary(BrowseSummary(), queue.RecipeId);
                EnhanceProgress.Value = Math.Min(
                    EnhanceProgress.Maximum,
                    _enhancementStartingReusable + _enhancementCompletedThisRun);
                var newFiles = $"{_enhancementCompletedThisRun:N0} new file{(_enhancementCompletedThisRun == 1 ? string.Empty : "s")}";
                if (result.StoppedAfterCurrentDat)
                {
                    _enhancementIdleStatus =
                        $"Stopped after the current file. {newFiles} finalized; remaining work can be resumed.";
                    EnhanceStatusText.Text = _enhancementIdleStatus;
                    return (false, result.CrashError);
                }
                crashedInARow = result.CrashError is null ? 0 : crashedInARow + 1;
                if (result.CrashError is not null)
                {
                    RecordDiagnostic("enhancement-crash", result.CrashError);
                }
                if (result.StopRun || crashedInARow == 3 && result.Queue.QueuedSourceCount > 0)
                {
                    _enhancementIdleStatus =
                        $"Stopped because enhancement could not continue. {newFiles} finalized; remaining work can be resumed.";
                    EnhanceStatusText.Text = _enhancementIdleStatus;
                    return (false, result.CrashError ?? "Enhancement could not continue.");
                }
                if (result.Attempted == 0 || result.Queue.QueuedSourceCount == 0)
                {
                    _enhancementIdleStatus = result.Queue.FailedSourceCount == 0
                        ? $"Finished {newFiles} in {FriendlyDuration(_enhancementStopwatch.Elapsed)}."
                        : $"Finished {_enhancementCompletedThisRun:N0}; {result.Queue.FailedSourceCount:N0} could not be enhanced. Details were saved for repair.";
                    EnhanceStatusText.Text = _enhancementIdleStatus;
                    if (result.Queue.FailedSourceCount == 0)
                    {
                        _enhancementCompletionReceipt = new EnhancementCompletionReceipt(
                            _enhancementSelectionTotal,
                            _enhancementCompletedThisRun,
                            _enhancementStartingReusable,
                            queue.RecipeId,
                            _enhancementStopwatch.Elapsed);
                        _enhancementCompletionPresentation = EnhancementCompletionPresentation.Preparing;
                        _library.ClearLogicalSelections();
                    }
                    return (true, result.CrashError);
                }
                if (result.CrashError is not null)
                {
                    // Never reuse a Python process a crash may have left behind.
                    await processingSession.DisposeAsync();
                    processingSession = _pythonWorker.BeginEnhancementProcessSession();
                }
            }
        }
        finally
        {
            await processingSession.DisposeAsync();
        }
    }

    /// <summary>A batch that was cut short returns no count, but the files it finished are saved and off the queue.</summary>
    private void CountFilesFinishedBeforeStop()
    {
        if (_enhancementRunTotal == 0)
        {
            return;
        }
        var pending = _library.PendingEnhancementQueue();
        _enhancementCompletedThisRun = Math.Max(_enhancementCompletedThisRun,
            _enhancementRunTotal - pending.QueuedSourceCount - pending.FailedSourceCount);
    }

    private bool ConfirmFreeSpace()
    {
        long free;
        string drive;
        try
        {
            drive = Path.GetPathRoot(_library.Root)!;
            free = new DriveInfo(drive).AvailableFreeSpace;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A network folder has no drive to ask; enhancement reports a full disk itself.
            return true;
        }
        return free >= 10L * 1024 * 1024 * 1024 || FoundryMessageWindow.Confirm(this,
            "Low disk space",
            $"Only {FriendlyByteSize(free)} is free on {drive}. Enhancement needs room for its working files and the new " +
            "textures, and stops if the drive fills up. Files it has finished stay saved.\n\n" +
            "To make room, choose Clear processing cache in Options.",
            "Enhance anyway",
            FoundryMessageKind.Information);
    }

    /// <summary>Keeps the PC from sleeping during Enhance and normal-map runs; the display still may. Windows ties
    /// this to the calling thread, so only the UI thread calls it.</summary>
    private void RefreshKeepAwake()
    {
        const uint continuous = 0x80000000, systemRequired = 0x00000001;
        _ = SetThreadExecutionState(_enhancementCancellation is not null || _normalMapCancellation is not null ||
                                    _textureUpdateCancellation is not null
            ? continuous | systemRequired
            : continuous);
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    private static IReadOnlyList<ReadyLauncherEndpoint> ReadyLauncherEndpoints(
        FederatedLibrary library,
        string locationId)
    {
        return ResolvableLauncherEndpoints(library, locationId)
            .GroupBy(item => item.Kind)
            .Where(group => group.Count() == 1)
            .Select(group => group.Single())
            .ToArray();
    }

    private static IReadOnlyList<ReadyLauncherEndpoint> ResolvableLauncherEndpoints(
        FederatedLibrary library,
        string locationId)
    {
        var endpoints = new List<ReadyLauncherEndpoint>();
        foreach (var connection in library.LauncherConnections(locationId).Where(item => item.Enabled))
        {
            if (TryGetReadyLauncherEndpoint(connection, out var endpoint))
            {
                endpoints.Add(new ReadyLauncherEndpoint(connection.Id, connection.Kind, endpoint));
            }
        }
        return endpoints;
    }

    private static bool TryGetReadyLauncherEndpoint(
        LauncherConnection connection,
        out XipivotEndpoint endpoint)
    {
        try
        {
            return LauncherIntegration.TryResolveEndpoint(connection, out endpoint);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // The connected launcher remains visible on the card, but an invalid or incomplete
            // XIPivot setup is not trusted as an attachment target.
            endpoint = null!;
            return false;
        }
    }

    /// <summary>False when the person chose to keep the old connection.</summary>
    private async Task<bool> DetachReplacedLauncherConnectionAsync(
        GameLocation location,
        LauncherKind kind,
        string replacementRoot)
    {
        var sameKind = _library.LauncherConnections(location.Id)
            .Where(connection => connection.Kind == kind)
            .ToArray();
        if (sameKind.Length != 1 ||
            sameKind[0].LauncherRoot.Equals(replacementRoot, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return await DetachLaunchersAsync(
            [new LauncherDetachRequest(location.Id, location.DisplayName, location.GameRoot, sameKind[0])]) is not null;
    }

    private IReadOnlyList<LauncherDetachRequest> LauncherDetachRequests(LocationCard game) =>
        _library.LauncherConnections(game.Id)
            .Select(connection => new LauncherDetachRequest(game.Id, game.DisplayName, game.GameRoot, connection))
            .ToArray();

    /// <summary>Takes Texture Foundry's links out of these launchers, off the UI thread. Where XIPivot can't be read
    /// it asks before leaving them behind; null when the person says no, with nothing changed.</summary>
    private async Task<int?> DetachLaunchersAsync(IReadOnlyList<LauncherDetachRequest> requests, bool resetting = false)
    {
        var viewRoot = _library.ViewRoot;
        Task<int> Detach(bool forgetUnavailable) => Task.Run(() =>
        {
            var plan = _attachmentService.PreflightLauncherDetach(viewRoot, requests,
                replaceOtherFoundry: !resetting, skipOtherFoundry: resetting, forgetUnavailable: forgetUnavailable);
            return _attachmentService.DetachLauncherConnections(plan);
        }, _lifetime.Token);
        try
        {
            return await Detach(forgetUnavailable: false);
        }
        catch (LauncherCleanupBlockedException error) when (error.CanForget)
        {
            var unreadable = requests.Where(request => !LauncherIntegration.Inspect(request.Connection).IsReady)
                .Select(request => $"{request.LocationName} · {LauncherIntegration.DisplayName(request.Connection.Kind)}: " +
                                   request.Connection.LauncherRoot);
            if (!FoundryMessageWindow.Confirm(this,
                    "XIPivot can't be read",
                    "Texture Foundry can't read XIPivot here, so it can't take its links out:\n\n" +
                    string.Join("\n", unreadable) +
                    "\n\nContinue anyway? Items named \"Texture Foundry\" may stay behind in XIPivot's DATs folder and " +
                    "settings. You can delete those items yourself. No game files are changed.",
                    "Continue anyway"))
            {
                return null;
            }
            return await Detach(forgetUnavailable: true);
        }
    }

    private bool TryChooseRequiredGameRoot(out string gameRoot)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose the FINAL FANTASY XI folder",
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true)
        {
            gameRoot = string.Empty;
            return false;
        }
        if (TryResolveFfxiGameRoot(dialog.FolderName, out gameRoot, out var folderProblem))
        {
            return true;
        }
        ShowError("No FFXI installation found", folderProblem);
        return false;
    }

    private async void AddLauncherButton_Click(object sender, RoutedEventArgs e)
    {
        if (BlockInstallationChangeDuringEnhancement("changing a launcher connection"))
        {
            return;
        }
        if (LocationFrom(sender) is not { } selected)
        {
            return;
        }
        var connectedKinds = _library.LauncherConnections(selected.Id)
            .Select(item => item.Kind)
            .ToHashSet();
        var missingKinds = new[] { LauncherKind.Ashita, LauncherKind.Windower }
            .Where(kind => !connectedKinds.Contains(kind))
            .ToArray();
        if (missingKinds.Length == 0)
        {
            return;
        }
        LauncherKind kind;
        if (missingKinds.Length == 1)
        {
            kind = missingKinds[0];
        }
        else
        {
            var choice = new LauncherChoiceWindow(allowSkip: false) { Owner = this };
            if (choice.ShowDialog() != true || choice.SelectedKind is not { } selectedKind)
            {
                return;
            }
            kind = selectedKind;
        }
        var dialog = new OpenFolderDialog
        {
            Title = $"Choose the {LauncherIntegration.DisplayName(kind)} folder",
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }
        try
        {
            var root = LauncherIntegration.ValidateLauncherRoot(kind, dialog.FolderName);
            var foundRoots = LauncherIntegration.FindGameRoots(kind, root);
            if (foundRoots.Count == 1 && !foundRoots[0].Equals(selected.GameRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"This launcher appears to use a different FFXI installation: {foundRoots[0]}");
            }
            if (_library.LauncherConnections(selected.Id).Any(item => item.Kind == kind))
            {
                GamesSummaryText.Text =
                    $"{LauncherIntegration.DisplayName(kind)} is already connected to {selected.DisplayName}. " +
                    "Use its launcher row to change the folder or reconnect textures.";
                RefreshGames();
                return;
            }
            var connection = _library.AddLauncherConnection(selected.Id, kind, root);
            _installationStateRevision++;
            var xipivotReady = TryGetReadyLauncherEndpoint(connection, out _);
            _expandedLocationId = selected.Id;
            RefreshGames();
            await SynchronizeEnabledLocationsAsync(selected.Id, showErrors: true);
            GamesSummaryText.Text = xipivotReady
                ? $"{LauncherIntegration.DisplayName(kind)} was added for {selected.DisplayName}."
                : $"{LauncherIntegration.DisplayName(kind)} was connected to {selected.DisplayName}. " +
                  "Set up XIPivot in that launcher when you want it to load Texture Foundry packs.";
        }
        catch (Exception error)
        {
            ShowError("The launcher could not be added", FriendlyInstallError(error, xipivotOperation: true));
        }
    }

    private async void ChangeLauncherButton_Click(object sender, RoutedEventArgs e)
    {
        if (BlockInstallationChangeDuringEnhancement("changing a launcher folder"))
        {
            return;
        }
        if ((sender as FrameworkElement)?.Tag is not LauncherCard launcher)
        {
            return;
        }
        var location = _library.Locations().Single(item => item.Id == launcher.LocationId);
        var dialog = new OpenFolderDialog
        {
            Title = $"Choose the {launcher.Name} folder",
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }
        try
        {
            var root = LauncherIntegration.ValidateLauncherRoot(launcher.Kind, dialog.FolderName);
            var foundRoots = LauncherIntegration.FindGameRoots(launcher.Kind, root);
            if (foundRoots.Count == 1 && !foundRoots[0].Equals(location.GameRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"This launcher appears to use a different FFXI installation: {foundRoots[0]}");
            }
            if (!await DetachReplacedLauncherConnectionAsync(location, launcher.Kind, root))
            {
                return;
            }
            _library.AddLauncherConnection(location.Id, launcher.Kind, root);
            _launcherNotices.Remove(launcher.ConnectionId);
            _installationStateRevision++;
            _locationRuntimeStates[location.Id] = InspectLocationRuntime(_library, _attachmentService, location);
            RefreshGames();
            if (location.Enabled)
            {
                await SynchronizeEnabledLocationsAsync(location.Id, showErrors: true);
            }
            GamesSummaryText.Text = $"{launcher.Name} now uses the selected folder for {location.DisplayName}.";
        }
        catch (Exception error)
        {
            ShowError(
                $"The {launcher.Name} folder could not be changed",
                FriendlyInstallError(error, xipivotOperation: true));
        }
    }

    private async void RemoveLauncherButton_Click(object sender, RoutedEventArgs e)
    {
        if (BlockInstallationChangeDuringEnhancement("removing a launcher connection"))
        {
            return;
        }
        if ((sender as FrameworkElement)?.Tag is not LauncherCard launcher)
        {
            return;
        }
        var location = _library.Locations().Single(item => item.Id == launcher.LocationId);
        if (!FoundryMessageWindow.Confirm(this,
                $"Remove {launcher.Name} connection",
                $"Remove this {launcher.Name} connection from {location.DisplayName}? " +
                "Texture Foundry will detach only its managed links; enhanced textures stay saved.",
                "Remove connection"))
        {
            return;
        }
        try
        {
            SetInstallationWork(true);
            var connection = _library.LauncherConnections(location.Id)
                .Single(item => item.Id == launcher.ConnectionId);
            if (await DetachLaunchersAsync(
                    [new LauncherDetachRequest(location.Id, location.DisplayName, location.GameRoot, connection)]) is null)
            {
                return;
            }
            _library.RemoveLauncherConnection(launcher.ConnectionId);
            _launcherNotices.Remove(launcher.ConnectionId);
            _installationStateRevision++;
            _locationRuntimeStates[location.Id] = InspectLocationRuntime(_library, _attachmentService, location);
            RefreshGames();
            GamesSummaryText.Text = $"{launcher.Name} was removed from {location.DisplayName}.";
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            ShowError(
                $"The {launcher.Name} connection could not be removed",
                FriendlyInstallError(error, xipivotOperation: true));
        }
        finally
        {
            SetInstallationWork(false);
        }
    }

    private async void ReconnectLauncherButton_Click(object sender, RoutedEventArgs e)
    {
        if (BlockInstallationChangeDuringEnhancement("reconnecting a launcher"))
        {
            return;
        }
        if ((sender as FrameworkElement)?.Tag is not LauncherCard launcher)
        {
            return;
        }
        var location = _library.Locations().Single(item => item.Id == launcher.LocationId);
        var failedAttemptWasValid = launcher.ReconnectVisible;
        try
        {
            SetInstallationWork(true);
            _installationStateRevision++;
            _locationActivity[location.Id] = $"Reconnecting {launcher.Name} textures";
            RefreshGames();
            var state = await Task.Run(() =>
            {
                using var library = OpenLibrary(_library.Root);
                var service = new FederatedAttachmentService();
                var currentLocation = library.Locations().Single(item => item.Id == location.Id);
                var connection = library.LauncherConnections(location.Id)
                    .Single(item => item.Id == launcher.ConnectionId);
                var diagnostic = LauncherIntegration.Inspect(connection);
                if (!diagnostic.IsReady)
                {
                    failedAttemptWasValid = false;
                    throw new InvalidOperationException(diagnostic.Status + ": " + diagnostic.Detail);
                }
                var candidates = library.StagingCandidates(location.Id);
                if (candidates.Count == 0)
                {
                    failedAttemptWasValid = false;
                    throw new InvalidOperationException("No enhanced textures are ready for this installation yet.");
                }
                if (!library.CurrentLocationPackMatchesCandidates(location.Id, candidates))
                {
                    library.MaterializeLocationPackViewAsync(location.Id, candidates, cancellationToken: _lifetime.Token)
                        .GetAwaiter().GetResult();
                }
                var current = library.CurrentPackGenerationRoot(location.Id) ??
                              throw new InvalidOperationException("The enhanced texture pack is unavailable.");
                service.Attach(location.Id, location.DisplayName, location.GameRoot, current,
                    diagnostic.Endpoint!, activate: true, replaceOtherFoundry: true);
                return InspectLocationRuntime(library, service, currentLocation);
            }, _lifetime.Token);
            _launcherNotices.Remove(launcher.ConnectionId);
            _locationRuntimeStates[location.Id] = state;
            GamesSummaryText.Text = $"{launcher.Name} is loading Texture Foundry for {location.DisplayName}.";
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var retryAllowed = false;
            try
            {
                var retryState = await Task.Run(() =>
                {
                    using var library = OpenLibrary(_library.Root);
                    var service = new FederatedAttachmentService();
                    var currentLocation = library.Locations().Single(item => item.Id == location.Id);
                    var connections = library.LauncherConnections(location.Id);
                    var state = InspectLocationRuntime(library, service, currentLocation);
                    var launcherState = state.Launchers.SingleOrDefault(item =>
                        item.ConnectionId.Equals(launcher.ConnectionId, StringComparison.Ordinal));
                    var canRetry = failedAttemptWasValid &&
                                   currentLocation.Enabled &&
                                   connections.Count(item => item.Kind == launcher.Kind) == 1 &&
                                   launcherState?.Diagnostic.IsReady == true &&
                                   library.StagingCandidates(location.Id).Count > 0 &&
                                   launcherState.Attached == false;
                    return (State: state, RetryAllowed: canRetry);
                }, _lifetime.Token);
                _locationRuntimeStates[location.Id] = retryState.State;
                retryAllowed = retryState.RetryAllowed;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Preserve the reconnect error and fail closed if current retry state cannot be verified.
            }
            var friendlyError = FriendlyInstallError(error, xipivotOperation: true);
            _launcherNotices[launcher.ConnectionId] = new LauncherNotice(friendlyError, retryAllowed);
            ShowError($"{launcher.Name} could not reconnect textures", friendlyError);
        }
        finally
        {
            _locationActivity.Remove(location.Id);
            SetInstallationWork(false);
            RefreshGames();
        }
    }

    private void RecordNonFatalError(string operation, Exception error) => RecordDiagnostic(operation, error.ToString());

    private void RecordDiagnostic(string operation, string detail)
    {
        try
        {
            var root = Path.Combine(_projectRoot, "work", "app-logs");
            Directory.CreateDirectory(root);
            File.AppendAllText(
                Path.Combine(root, "texture-foundry.log"),
                $"{DateTimeOffset.Now:O} [{operation}] {detail}{Environment.NewLine}");
        }
        catch
        {
            // Reporting must not replace the original failure with a logging failure.
        }
    }

    private void CancelEnhancementButton_Click(object sender, RoutedEventArgs e)
    {
        var enhancementCancellation = _enhancementCancellation;
        if (enhancementCancellation is null)
        {
            return;
        }
        var dialog = new StopEnhancementWindow(_stopAfterCurrentDatRequested)
        {
            Owner = this,
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }
        if (!ReferenceEquals(_enhancementCancellation, enhancementCancellation))
        {
            return;
        }
        if (dialog.Choice == StopEnhancementChoice.FinishCurrentDat)
        {
            if (_stopAfterCurrentDatControlPath is null)
            {
                ShowError("Enhancement could not be stopped safely", "The run control file is unavailable.");
                return;
            }
            try
            {
                WriteStopAfterCurrentDatControl(_stopAfterCurrentDatControlPath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                ShowError("Enhancement could not be stopped after this file", error);
                return;
            }
            _stopAfterCurrentDatRequested = true;
            EnhanceActionNoteText.Text = RunningEnhancementActionNote();
            RefreshEnhance();
            return;
        }
        if (dialog.Choice != StopEnhancementChoice.StopNow)
        {
            return;
        }
        _stopImmediatelyRequested = true;
        CancelEnhancementButton.IsEnabled = false;
        EnhanceStatusText.Text = "Stopping. Cached texture work will be reused when you resume.";
        EnhanceActionNoteText.Text = RunningEnhancementActionNote();
        enhancementCancellation.Cancel();
    }

    private void DiscardPendingEnhancementButton_Click(object sender, RoutedEventArgs e)
    {
        if (_enhancementCancellation is not null)
        {
            return;
        }
        var pending = _library.PendingEnhancementQueue();
        var unfinishedCount = pending.QueuedSourceCount + pending.FailedSourceCount;
        if (unfinishedCount == 0)
        {
            RefreshEnhance();
            return;
        }
        if (!TryChangeLibrary(() =>
            {
                _library.DiscardPendingEnhancements();
                _library.ClearLogicalSelections();
            }))
        {
            return;
        }
        ResetEnhancementOutcome();
        _ = RefreshSelectionSummariesAsync();
        ShowPage(ChoosePage, ChooseNav);
        SelectionSummaryText.Text = "Saved enhancement queue discarded. Finished work remains available.";
    }

    private void SelectMoreContentButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryChangeLibrary(_library.ClearLogicalSelections))
        {
            return;
        }
        ResetEnhancementOutcome();
        _ = RefreshSelectionSummariesAsync();
        ShowPage(ChoosePage, ChooseNav);
    }

    private void ReturnToLibrariesButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshGames();
        ShowPage(GamesPage, GamesNav);
    }

    private void OpenLocationPackButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not LocationCard card)
        {
            return;
        }
        try
        {
            var packRoot = _library.EnsureFriendlyLocationPackRoot(card.Id);
            if (packRoot is null)
            {
                GamesSummaryText.Text = $"{card.DisplayName} doesn't have an enhanced texture pack yet.";
                return;
            }
            Process.Start(new ProcessStartInfo(packRoot) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            ShowError("Could not open this texture pack", error);
        }
    }

    private async Task RefreshReusableCacheSummaryAsync()
    {
        try
        {
            var summary = await Task.Run(() =>
            {
                using var library = OpenLibrary(_library.Root);
                return library.ReusableProcessingCache(_projectRoot);
            }, _lifetime.Token);
            if (_isClosing)
            {
                return;
            }
            _reusableCacheHasData = summary.HasData;
            ReusableCacheSizeText.Text = summary.HasData
                ? FriendlyByteSize(summary.Bytes)
                : "0 bytes";
            ReusableCacheDetailText.Text = summary.HasData
                ? $"{summary.FileCount:N0} cached file{(summary.FileCount == 1 ? string.Empty : "s")} can be rebuilt later"
                : "No processing cache to clear.";
            ClearReusableCacheButton.IsEnabled = summary.HasData &&
                                                 !_installationWorkRunning &&
                                                 _enhancementCancellation is null;
        }
        catch (OperationCanceledException)
        {
            // The window is closing.
        }
        catch (Exception error)
        {
            _reusableCacheHasData = false;
            ReusableCacheSizeText.Text = "Cache size unavailable";
            ReusableCacheDetailText.Text = "Texture Foundry could not measure the processing cache.";
            ClearReusableCacheButton.IsEnabled = false;
            RecordNonFatalError("reusable-cache-size", error);
        }
    }

    private async void ClearReusableCacheButton_Click(object sender, RoutedEventArgs e)
    {
        if (_enhancementCancellation is not null)
        {
            FoundryMessageWindow.ShowMessage(
                this,
                "Enhancement is running",
                "Stop or finish the current enhancement before clearing the processing cache.");
            return;
        }

        ReusableProcessingCacheSummary summary;
        try
        {
            summary = await Task.Run(() =>
            {
                using var library = OpenLibrary(_library.Root);
                return library.ReusableProcessingCache(_projectRoot);
            });
        }
        catch (Exception error)
        {
            ShowError("Processing cache could not be measured", error);
            return;
        }

        if (!summary.HasData)
        {
            await RefreshReusableCacheSummaryAsync();
            return;
        }
        if (!FoundryMessageWindow.Confirm(
                this,
                "Clear processing cache?",
                $"This will reclaim {FriendlyByteSize(summary.Bytes)} from the processing cache. " +
                "Enhanced textures, installed packs, selections, game installations, and finished results will stay intact.\n\n" +
                "Future enhancements and Compare Samples may take longer the first time while the processing cache is rebuilt.",
                "Clear processing cache"))
        {
            return;
        }

        try
        {
            SetInstallationWork(true);
            ReusableCacheSizeText.Text = "Clearing processing cache";
            ReusableCacheDetailText.Text = "Enhanced textures and installed packs will remain.";
            var cleared = await Task.Run(() =>
            {
                using var library = OpenLibrary(_library.Root);
                return library.ClearReusableProcessingCache(_projectRoot);
            });
            _reusableCacheHasData = false;
            ReusableCacheSizeText.Text = $"Cleared {FriendlyByteSize(cleared.Bytes)}";
            ReusableCacheDetailText.Text = "The processing cache will be rebuilt only when needed.";
        }
        catch (Exception error)
        {
            ShowError("Processing cache could not be cleared", error);
        }
        finally
        {
            SetInstallationWork(false);
            await RefreshReusableCacheSummaryAsync();
        }
    }

    private async void ResetGeneratedButton_Click(object sender, RoutedEventArgs e)
    {
        if (BlockInstallationChangeDuringEnhancement("resetting enhanced textures"))
        {
            return;
        }
        var confirmed = FoundryMessageWindow.Confirm(this,
            "Reset all enhanced textures?",
            "This will remove every saved enhanced texture, detach Texture Foundry's packs " +
            "from every game installation, and clear enhancement, comparison, and processing cache work.\n\n" +
            "Your game installations and selections will remain. Enhanced files cannot be recovered. Start fresh?",
            "Reset enhanced textures");
        if (!confirmed)
        {
            return;
        }

        try
        {
            SetInstallationWork(true);
            const string resetStatus = "Detaching Texture Foundry packs and removing enhanced textures";
            GamesSummaryText.Text = resetStatus;
            SetOptionsActivity(resetStatus);
            if (CumulativeBatchWorkspace.HasActiveBatch(_library.Root))
            {
                throw new InvalidOperationException(
                    "Stop or finish the current enhancement before resetting enhanced textures.");
            }
            var requests = _library.Locations().SelectMany(location => _library.LauncherConnections(location.Id)
                    .Select(connection => new LauncherDetachRequest(
                        location.Id, location.DisplayName, location.GameRoot, connection)))
                .ToArray();
            if (await DetachLaunchersAsync(requests, resetting: true) is not { } detached)
            {
                SetOptionsActivity("Nothing was reset.");
                return;
            }
            var report = await Task.Run(() =>
            {
                using var library = OpenLibrary(_library.Root);
                return library.ResetAllGeneratedTextures(_projectRoot);
            }, _lifetime.Token);
            foreach (var location in _library.Locations())
            {
                _locationRuntimeStates[location.Id] = InspectLocationRuntime(
                    _library, _attachmentService, location);
            }
            _locationTextureCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            InvalidatePacks();
            await RefreshBrowseAsync(refreshEvidence: true);
            _gamesCountSummary = $"Fresh start complete · removed {report.BuiltDatCount:N0} saved enhanced texture" +
                                 (report.BuiltDatCount == 1 ? string.Empty : "s") +
                                 $" and detached {detached:N0} Texture Foundry pack" +
                                 (detached == 1 ? "." : "s.") +
                                 (report.DeferredCleanupCount == 0
                                     ? string.Empty
                                     : $" {report.DeferredCleanupCount:N0} locked cleanup item" +
                                       (report.DeferredCleanupCount == 1 ? " remains." : "s remain."));
            SetOptionsActivity(_gamesCountSummary);
            RefreshGames();
            var selectionPreview = RefreshChoose();
            RefreshEnhance(selectionPreview);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var message = FriendlyInstallError(error, xipivotOperation: true);
            SetOptionsActivity($"Texture reset could not finish. {message}", isError: true);
            ShowError("Texture reset could not finish", message);
        }
        finally
        {
            SetInstallationWork(false);
        }
    }

    private async void DeepVerifyButton_Click(object sender, RoutedEventArgs e)
    {
        string? finalSummary = null;
        try
        {
            SetInstallationWork(true);
            const string startingStatus = "Checking every saved enhanced texture";
            GamesSummaryText.Text = startingStatus;
            SetOptionsActivity(startingStatus);
            var progress = new Progress<LibraryProgress>(value =>
            {
                var message = value.Total <= 0
                    ? value.Message
                    : $"Checking enhanced textures · {value.Completed:N0} of {value.Total:N0}";
                GamesSummaryText.Text = message;
                SetOptionsActivity(message);
            });
            var report = await Task.Run(() =>
            {
                using var library = OpenLibrary(_library.Root);
                return library.DeepVerifyLibraryObjectsAsync(progress, _lifetime.Token)
                    .GetAwaiter().GetResult();
            }, _lifetime.Token);
            finalSummary = report.ObjectCount == 0
                ? "No enhanced textures to check yet."
                : $"Check passed · {report.ObjectCount:N0} enhanced textures · " +
                  $"{FriendlyByteSize(report.ByteCount)} checked in {FriendlyDuration(report.Elapsed)}.";
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            var message = LibraryDatabaseErrors.FriendlyMessage(error);
            SetOptionsActivity($"Texture check found a problem. {message}", isError: true);
            ShowError("Texture check found a problem", message);
        }
        finally
        {
            await RefreshBrowseAsync(refreshEvidence: true);
            SetInstallationWork(false);
            if (finalSummary is not null)
            {
                GamesSummaryText.Text = finalSummary;
                SetOptionsActivity(finalSummary);
            }
        }
    }

    private void SetOptionsActivity(string message, bool isError = false)
    {
        OptionsActivityPanel.Visibility = Visibility.Visible;
        OptionsActivityPanel.Background = (Brush)FindResource(
            isError ? "DangerPaleBrush" : "TealPaleBrush");
        OptionsActivityPanel.BorderBrush = (Brush)FindResource(
            isError ? "DangerLineBrush" : "TealLineBrush");
        OptionsActivityHeadingText.Foreground = (Brush)FindResource(
            isError ? "DangerBrush" : "TealBrush");
        OptionsActivityHeadingText.Text = isError ? "MAINTENANCE NEEDS ATTENTION" : "MAINTENANCE STATUS";
        OptionsActivityStatusText.Text = message;
    }

    private void OpenXipivotHelpButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/HealsCodes/XIPivot") { UseShellExecute = true });
        }
        catch (Exception)
        {
            FoundryMessageWindow.ShowMessage(
                this,
                "XIPivot project page could not be opened",
                "Texture Foundry couldn't open the XIPivot project page in your browser.\n\n" +
                "Open this address manually:\nhttps://github.com/HealsCodes/XIPivot");
        }
    }

    private static string FriendlyInstallError(Exception error, bool xipivotOperation = false)
    {
        if (LibraryDatabaseErrors.IsLockContention(error))
        {
            return LibraryDatabaseErrors.FriendlyMessage(error);
        }
        if (xipivotOperation && !IsCleanupPreflightAggregate(error))
        {
            if (ExceptionChain(error).OfType<OtherTextureFoundryLinkException>().FirstOrDefault() is { } otherFoundry)
            {
                return otherFoundry.Message;
            }
            if (IsXipivotConfigurationLock(error))
            {
                return "XIPivot's configuration is in use by another program. Close FFXI, its launcher, and any other " +
                       "Texture Foundry window using this launcher, then retry. Your saved enhanced textures are safe.";
            }
            if (IsXipivotAccessDenied(error))
            {
                return "Windows would not allow Texture Foundry to change this XIPivot connection. Close the game and " +
                       "launcher, make sure your account can modify the launcher's XIPivot folder, then retry. " +
                       "Your saved enhanced textures are safe.";
            }
            if (IsXipivotCollision(error))
            {
                return "XIPivot's Texture Foundry pack path is already being used by another folder or link. Close any " +
                       "other Texture Foundry workspace using this launcher, or move the \"Texture Foundry\" item out of " +
                       "XIPivot's DATs folder, then retry. Your saved enhanced textures are safe.";
            }
            if (IsXipivotVerificationFailure(error))
            {
                return "Texture Foundry could not verify that the XIPivot change finished correctly. Close the game and " +
                       "launcher, retry the same action, then use Check installations to confirm the connection. " +
                       "Your saved enhanced textures are safe.";
            }
        }
        return error switch
        {
            FileNotFoundException when xipivotOperation =>
                "XIPivot is not set up. Enable it in this game's launcher, or open the official XIPivot project page for setup instructions.",
            InvalidDataException when error.Message.Contains("FTABLE.DAT/VTABLE.DAT", StringComparison.OrdinalIgnoreCase) =>
                "No FFXI installation was detected in that folder. Choose the FINAL FANTASY XI folder, " +
                "or a parent game or launcher folder that contains it.",
            _ => LibraryDatabaseErrors.FriendlyMessage(error),
        };
    }

    private static bool IsCleanupPreflightAggregate(Exception error) =>
        error.Message.StartsWith(
            "Texture Foundry could not verify cleanup, so no library or generated-texture state was changed.",
            StringComparison.Ordinal);

    private static bool IsXipivotCollision(Exception error) =>
        ExceptionChain(error).Any(item =>
            item.Message.StartsWith("The managed junction path is already occupied:", StringComparison.Ordinal) ||
            item.Message.StartsWith("The managed overlay is not a directory reparse point:", StringComparison.Ordinal) ||
            item.Message.Equals("The managed overlay junction points to an unexpected target.", StringComparison.Ordinal) ||
            item.Message.Equals("The managed overlay junction target could not be resolved.", StringComparison.Ordinal) ||
            item.Message.Equals(
                "The existing Texture Foundry overlay points outside the managed pack generations.",
                StringComparison.Ordinal));

    private static bool IsXipivotAccessDenied(Exception error) =>
        ExceptionChain(error).Any(item =>
            item.HResult == unchecked((int)0x80070005) ||
            item is Win32Exception { NativeErrorCode: 5 } ||
            item.Message.StartsWith("Windows could not create the managed junction:", StringComparison.Ordinal) &&
            (item.Message.Contains("Access is denied", StringComparison.OrdinalIgnoreCase) ||
             item.Message.Contains("sufficient privilege", StringComparison.OrdinalIgnoreCase)));

    private static bool IsXipivotConfigurationLock(Exception error) =>
        ExceptionChain(error).Any(item =>
            item.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) ||
            item is Win32Exception { NativeErrorCode: 32 or 33 });

    private static bool IsXipivotVerificationFailure(Exception error) =>
        ExceptionChain(error).Any(item =>
            item.Message.Equals("XIPivot overlay-order verification failed.", StringComparison.Ordinal) ||
            item.Message.Equals("XIPivot disable verification failed.", StringComparison.Ordinal) ||
            item.Message.Equals("The managed junction leaf was not removed.", StringComparison.Ordinal));

    private static IEnumerable<Exception> ExceptionChain(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            yield return current;
        }
    }

    private void ResetEnhancementOutcome()
    {
        _enhancementCompletionReceipt = null;
        _enhancementCompletionPresentation = EnhancementCompletionPresentation.Preparing;
        _enhancementIdleStatus = "Nothing is running.";
    }

    private EnhancementCompletionPresentation ResolveEnhancementCompletionPresentation()
    {
        var relevantLocations = _library.Locations()
            .Where(location => _locationTextureCounts.GetValueOrDefault(location.Id) > 0)
            .ToArray();
        var enabledRelevantLocations = relevantLocations.Where(location => location.Enabled).ToArray();

        if ((!string.IsNullOrWhiteSpace(_savedTextureSyncWarning) && enabledRelevantLocations.Length > 0) ||
            enabledRelevantLocations.Any(location =>
                _locationNotices.ContainsKey(location.Id) ||
                _library.LauncherConnections(location.Id)
                    .Any(connection => _launcherNotices.ContainsKey(connection.Id))))
        {
            return EnhancementCompletionPresentation.ConnectionNeedsAttention;
        }

        if (enabledRelevantLocations.Any(location =>
                !_locationRuntimeStates.TryGetValue(location.Id, out var runtime) || !runtime.Attached))
        {
            return EnhancementCompletionPresentation.SavedReadyToConnect;
        }

        return enabledRelevantLocations.Length > 0
            ? EnhancementCompletionPresentation.Active
            : EnhancementCompletionPresentation.SavedForDisabledGame;
    }

    private void ApplyEnhancementCompletionPresentation(EnhancementCompletionPresentation presentation)
    {
        EnhanceCompletionStatusText.Text = presentation switch
        {
            EnhancementCompletionPresentation.Active =>
                "Enhancement finished. Your saved textures are active in your connected enabled games.",
            EnhancementCompletionPresentation.SavedReadyToConnect =>
                "Enhancement finished and the textures are saved. Connect or finish setting up a launcher in Libraries to use them in-game.",
            EnhancementCompletionPresentation.ConnectionNeedsAttention =>
                "Enhancement finished and the textures are saved. One or more game connections need attention in Libraries.",
            EnhancementCompletionPresentation.SavedForDisabledGame =>
                "Enhancement finished and the textures are saved. Disabled games will not load them until enabled.",
            _ => "Preparing the finished textures for your enabled libraries.",
        };

        var librariesFirst = presentation is EnhancementCompletionPresentation.SavedReadyToConnect or
            EnhancementCompletionPresentation.ConnectionNeedsAttention or
            EnhancementCompletionPresentation.SavedForDisabledGame;
        SelectMoreContentButton.Style = (Style)FindResource(
            librariesFirst ? "SecondaryButton" : "PrimaryButton");
        ReturnToLibrariesButton.Style = (Style)FindResource(
            librariesFirst ? "PrimaryButton" : "SecondaryButton");
        EnhanceActionNoteText.Text = presentation switch
        {
            EnhancementCompletionPresentation.SavedReadyToConnect or
            EnhancementCompletionPresentation.ConnectionNeedsAttention =>
                "Return to Libraries to review the game connection, or choose more content.",
            EnhancementCompletionPresentation.SavedForDisabledGame =>
                "Return to Libraries to enable a game, or choose more content.",
            _ => "Choose more content, or return to your libraries to see their updated status.",
        };
    }

    private static string FriendlyRecipe(string recipe) =>
        BuildVariants.FriendlyName(recipe);

    private static int DetailChoiceIndex(string recipe) => BuildVariants.RequestedScale(recipe) switch
    {
        2 => 0,
        3 => 1,
        _ => 2,
    };

    private static bool TryParseDetailChoice(object? tag, out int scale, out bool doublePassFourX)
    {
        var value = tag?.ToString();
        doublePassFourX = value?.Equals("4-double", StringComparison.OrdinalIgnoreCase) == true;
        if (value?.Equals("4-single", StringComparison.OrdinalIgnoreCase) == true || doublePassFourX)
        {
            scale = 4;
            return true;
        }
        return BuildVariants.TryParseScaleTag(tag, out scale);
    }

    private static string FriendlyEnhancementFailure(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return "Enhancement could not finish, and no error details were recorded. Retry the unfinished work.";
        }
        // The native Vulkan runner refuses a whole texture before allocating anything when its
        // calibrated estimate does not fit the heap budget. That is a proactive safety refusal,
        // not a GPU crash, so it must not read as "ran out of memory".
        if (error.Contains("memory budget insufficient", StringComparison.OrdinalIgnoreCase))
        {
            return "This texture is too large for the available video memory at the selected scale. " +
                   "Try a lower scale on the Detail page. Finished files are safe.";
        }
        if (error.Contains("out of memory", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("8007000E", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("CUDA", StringComparison.OrdinalIgnoreCase) &&
            error.Contains("memory", StringComparison.OrdinalIgnoreCase))
        {
            return "The graphics card ran out of working memory. Close other GPU-heavy apps and retry; finished files are safe.";
        }
        if (error.Contains("DirectML runtime is missing", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("DirectML model is missing", StringComparison.OrdinalIgnoreCase))
        {
            return "The DirectML graphics runtime or model is missing. Run the Texture Foundry installer again; finished files are safe.";
        }
        if (error.Contains("DirectML is unavailable", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("DirectML adapter", StringComparison.OrdinalIgnoreCase) &&
            error.Contains("not selected", StringComparison.OrdinalIgnoreCase))
        {
            return "Windows could not start DirectML on the selected graphics card. Update its graphics driver and retry; finished files are safe.";
        }
        if (error.Contains("no space", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("not enough space", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("disk is full", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("disk full", StringComparison.OrdinalIgnoreCase))
        {
            return "The working drive ran out of free space. Free some space and retry; finished files are safe.";
        }
        if (error.Contains("access", StringComparison.OrdinalIgnoreCase) &&
            error.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("UnauthorizedAccess", StringComparison.OrdinalIgnoreCase))
        {
            return "Windows blocked access to a required file or folder. Close the game and retry, or check the folder permissions.";
        }
        if (error.Contains("source changed", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("source DAT", StringComparison.OrdinalIgnoreCase) &&
            error.Contains("changed", StringComparison.OrdinalIgnoreCase))
        {
            return "The original game file changed after it was selected, usually because the game updated. Choose Check installations, then select the content again.";
        }
        if (error.Contains("exact validation", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("did not pass", StringComparison.OrdinalIgnoreCase))
        {
            return "The enhanced file did not pass Texture Foundry's safety checks, so it was not installed. Retrying may resolve a temporary build problem.";
        }
        if (error.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return "A required file is missing. If the game moved or updated, use Check installations on the Libraries page, then retry.";
        }
        return error.Trim();
    }

    private static bool TryResolveFfxiGameRoot(
        string selectedFolder,
        out string gameRoot,
        out string problem)
    {
        gameRoot = ActiveDatTableScanner.ResolveGameRoot(selectedFolder);
        var hasFtable = File.Exists(Path.Combine(gameRoot, "FTABLE.DAT"));
        var hasVtable = File.Exists(Path.Combine(gameRoot, "VTABLE.DAT"));
        if (hasFtable && hasVtable)
        {
            problem = string.Empty;
            return true;
        }
        problem = hasFtable || hasVtable
            ? "This looks like an incomplete FFXI installation because one of its two file tables is missing. " +
              "Repair or update the installation, then choose the FINAL FANTASY XI folder again."
            : "No FFXI installation was detected in that folder. Choose the FINAL FANTASY XI folder, " +
              "or a parent game or launcher folder that contains it.";
        return false;
    }

    private IReadOnlyList<ChoiceTreeNode> BuildWorldChoices()
    {
        var descendants = (_browseSelection?.Descendants("family:environment") ?? []);
        var available = descendants
            .Where(item => item.MemberPathCount > 0 && item.Kind.StartsWith("zone", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var byKey = available.GroupBy(item => NormalizeZoneLabel(item.Label), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var worlds = new List<ChoiceTreeNode>();
        foreach (var area in VanaDielZoneDirectory.Areas)
        {
            var regions = new List<ChoiceTreeNode>();
            foreach (var region in area.Regions)
            {
                var zones = new List<ChoiceTreeNode>();
                foreach (var zoneName in region.Zones)
                {
                    if (!byKey.TryGetValue(NormalizeZoneLabel(zoneName), out var matches))
                    {
                        continue;
                    }
                    var ids = matches.Select(item => item.Id).Distinct(StringComparer.Ordinal).ToArray();
                    var completion = CompletionLabel(ids);
                    zones.Add(new ChoiceTreeNode(
                        $"world-zone:{string.Join('|', ids)}",
                        zoneName,
                        ids,
                        completion == "Finished" ? false : SelectionState(matches.Select(item => item.Selected)),
                        completion == "Finished" ? [] : ids,
                        [],
                        false,
                        completion));
                }
                if (zones.Count > 0)
                {
                    regions.Add(ParentChoice($"world-region:{area.Name}/{region.Name}", region.Name, zones));
                }
            }
            if (regions.Count > 0)
            {
                var areaLabel = area.Name.Equals("Cities & city-state regions", StringComparison.Ordinal)
                    ? "Cities & Settlements"
                    : area.Name;
                worlds.Add(ParentChoice($"world-area:{area.Name}", areaLabel, regions));
            }
        }
        return worlds;
    }

    private IReadOnlyList<ChoiceTreeNode> BuildNormalChoices(string parentId) =>
        (_browseSelection?.Nodes(parentId) ?? [])
            .Where(item => item.MemberPathCount > 0)
            .OrderBy(item => NormalChoiceOrder(parentId, item))
            .ThenBy(item => item.Label, StringComparer.OrdinalIgnoreCase)
            .Select(BuildNormalChoice)
            .ToArray();

    private static int NormalChoiceOrder(string parentId, LogicalNodeSummary node)
    {
        if (parentId.Equals("family:playable-characters", StringComparison.OrdinalIgnoreCase))
        {
            return node.Id.ToLowerInvariant() switch
            {
                "race:hume" => 0,
                "race:elvaan" => 1,
                "race:tarutaru" => 2,
                "race:mithra" => 3,
                "race:galka" => 4,
                _ => 5,
            };
        }
        if (parentId.StartsWith("race:", StringComparison.OrdinalIgnoreCase))
        {
            return node.Id[(node.Id.LastIndexOf(':') + 1)..].ToLowerInvariant() switch
            {
                "base" => 0,
                "head" => 1,
                "body" => 2,
                "hands" => 3,
                "legs" => 4,
                "feet" => 5,
                _ => 6,
            };
        }
        return 0;
    }

    private ChoiceTreeNode BuildNormalChoice(LogicalNodeSummary node)
    {
        var deferredChildren = node.Kind.Equals("unclassified-bank", StringComparison.OrdinalIgnoreCase);
        var availableChildren = (_browseSelection?.Nodes(node.Id) ?? [])
            .Where(item => item.MemberPathCount > 0)
            .ToArray();
        var children = deferredChildren
            ? []
            : availableChildren.Select(BuildNormalChoice).ToArray();
        var completion = CompletionLabel([node.Id]);
        var selectableIds = deferredChildren && availableChildren.Length > 0
            ? availableChildren.Select(BuildFlatChoice).SelectMany(item => item.SelectableLogicalNodeIds)
                .Distinct(StringComparer.Ordinal).ToArray()
            : children.Length > 0
            ? children.SelectMany(item => item.SelectableLogicalNodeIds).Distinct(StringComparer.Ordinal).ToArray()
            : completion == "Finished" ? [] : [node.Id];
        return new ChoiceTreeNode(
            node.Id,
            node.Label,
            [node.Id],
            completion == "Finished" ? false : node.Selected,
            selectableIds,
            children,
            _expandedChoiceKeys.Contains(node.Id),
            completion,
            deferredChildren);
    }

    private ChoiceTreeNode BuildFlatChoice(LogicalNodeSummary node)
    {
        var completion = CompletionLabel([node.Id]);
        return new ChoiceTreeNode(
            node.Id,
            node.Label,
            [node.Id],
            completion == "Finished" ? false : node.Selected,
            completion == "Finished" ? [] : [node.Id],
            [],
            false,
            completion);
    }

    private ChoiceTreeNode ParentChoice(
        string key,
        string label,
        IReadOnlyList<ChoiceTreeNode> children)
    {
        var ids = children.SelectMany(item => item.LogicalNodeIds).Distinct(StringComparer.Ordinal).ToArray();
        var selectableChildren = children.Where(item => item.IsSelectable).ToArray();
        var selectableIds = selectableChildren.SelectMany(item => item.SelectableLogicalNodeIds)
            .Distinct(StringComparer.Ordinal).ToArray();
        return new ChoiceTreeNode(
            key,
            label,
            ids,
            selectableChildren.Length == 0 ? false : SelectionState(selectableChildren.Select(item => item.Selected)),
            selectableIds,
            children,
            _expandedChoiceKeys.Contains(key),
            children.Any(item => item.CompletionLabel == "Checking...") ? "Checking..." :
            children.Count > 0 && children.All(item => item.CompletionLabel == "Finished")
                ? "Finished"
                : children.Any(item => item.CompletionLabel.Length > 0)
                    ? "Partly finished"
                    : string.Empty);
    }

    private string CompletionLabel(IEnumerable<string> logicalNodeIds)
    {
        if (!_completionSummaryReady) return "Checking...";
        var rows = logicalNodeIds
            .Distinct(StringComparer.Ordinal)
            .Select(id => _logicalProgress.GetValueOrDefault(id))
            .Where(item => item is not null && item.PathCount > 0)
            .Cast<LogicalNodeProgress>()
            .ToArray();
        if (rows.Length == 0 || rows.All(item => item.FinishedPathCount == 0))
        {
            return string.Empty;
        }
        return rows.All(item => item.IsFinished) ? "Finished" : "Partly finished";
    }

    private static bool? SelectionState(IEnumerable<bool?> states)
    {
        var values = states.ToArray();
        if (values.Length == 0)
        {
            return false;
        }
        return values.All(item => item == true) ? true : values.All(item => item == false) ? false : null;
    }

    private IReadOnlyList<string> ComparisonNodeIds()
    {
        if (_selectedFamily is null)
        {
            return [];
        }
        var rows = _selectedFamily.Id.Equals("family:environment", StringComparison.Ordinal)
            ? _worldChoices
            : BuildNormalChoices(_selectedFamily.Id);
        var selected = new List<string>();
        AddSelectedComparisonNodes(rows, selected);
        return (selected.Count > 0
                ? selected
                : rows.SelectMany(row => row.LogicalNodeIds))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static void AddSelectedComparisonNodes(
        IEnumerable<ChoiceTreeNode> nodes,
        ICollection<string> selected)
    {
        foreach (var node in nodes)
        {
            if (node.Selected == true)
            {
                foreach (var id in node.LogicalNodeIds)
                {
                    selected.Add(id);
                }
            }
            else if (node.Selected is null)
            {
                AddSelectedComparisonNodes(node.Children, selected);
            }
        }
    }

    private static string NormalizeZoneLabel(string label)
    {
        label = FriendlyZoneLabel(label);
        return new string(label.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
    }

    private static string FriendlyZoneLabel(string label)
    {
        foreach (var suffix in new[] { " scenery", " interiors" })
        {
            if (label.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return label[..^suffix.Length];
            }
        }
        return label;
    }

    private static bool ShowNormalFamily(LogicalNodeSummary family) =>
        family.MemberPathCount > 0 || family.Id.Equals("family:environment", StringComparison.Ordinal) ||
        _normalFamilyIds.Contains(family.Id);

    private static int FamilyOrder(string id) => id switch
    {
        "family:environment" => 0,
        "family:playable-characters" => 1,
        "family:equipment" => 2,
        "family:npcs-and-monsters" => 3,
        "family:furniture-and-objects" => 4,
        "family:effects" => 5,
        "family:images" => 6,
        "family:unclassified" => 7,
        "family:other" => 8,
        _ => 9,
    };

    private static readonly HashSet<string> _normalFamilyIds =
    [
        "family:environment",
        "family:playable-characters",
        "family:equipment",
        "family:npcs-and-monsters",
        "family:furniture-and-objects",
        "family:effects",
        "family:images",
        "family:unclassified",
        "family:other",
    ];

    private void ApplyEnhancementProgress(LibraryProgress progress)
    {
        if (GpuWorkloadModes.IsKnown(progress.GpuWorkloadMode))
        {
            _activeGpuWorkloadMode = progress.GpuWorkloadMode;
            RefreshGpuModeSwitchIndicator();
            EnhanceActionNoteText.Text = RunningEnhancementActionNote();
            return;
        }
        if (progress.DetailPhase == "stop-after-dat")
        {
            _finalizingGracefulStop = true;
            EnhanceActionNoteText.Text = RunningEnhancementActionNote();
            return;
        }
        if (_stopAfterCurrentDatRequested && progress.Phase == "build" && !_finalizingGracefulStop)
        {
            _finalizingGracefulStop = true;
            EnhanceActionNoteText.Text = RunningEnhancementActionNote();
        }
        _enhancementCurrentProgressPhase = progress.Phase;
        var stepKey = progress.Phase switch
        {
            "scan" => "scan:batch",
            "build" => "build:batch",
            "enhance" when !string.IsNullOrWhiteSpace(progress.SourcePath) =>
                $"enhance:{progress.SourcePath}",
            _ => $"{progress.Phase}:batch",
        };
        if (!stepKey.Equals(_enhancementCurrentStepKey, StringComparison.Ordinal))
        {
            _enhancementCurrentStepKey = stepKey;
            _enhancementCurrentStepStartedAt = DateTimeOffset.UtcNow;
        }
        var batchTotal = Math.Max(1, progress.Total);
        var batchCompleted = Math.Clamp(progress.Completed, 0, batchTotal);
        EnhanceCurrentProgress.IsIndeterminate = false;
        EnhanceCurrentProgress.Value = 100d * batchCompleted / batchTotal;
        if (progress.CurrentItemCompleted is not null && progress.CurrentItemTotal > 0)
        {
            _enhancementStage = progress.Message;
            var datNumber = Math.Clamp(batchCompleted + 1, 1, batchTotal);
            EnhanceCurrentStatusText.Text =
                $"Enhancing file {datNumber:N0} of {batchTotal:N0} · {progress.Message}";
            return;
        }
        _enhancementStage = progress.Phase switch
        {
            "scan" => "Checking selected files before enhancement",
            "repair" => "Updating transparency in saved files",
            "enhance" => "Preparing the current file for enhancement",
            "build" => "Finalizing enhanced files",
            _ => "Working on the selected content",
        };
        EnhanceCurrentStatusText.Text = progress.Phase switch
        {
            "scan" when progress.DetailPhase == "dat-start" =>
                $"Checking file {Math.Clamp(batchCompleted + 1, 1, batchTotal):N0} of {batchTotal:N0}",
            "scan" when progress.DetailPhase is "dat-complete" or "dat-failed" =>
                $"Checking files · {batchCompleted:N0} of {batchTotal:N0} checked",
            "repair" =>
                $"Updating transparency in saved files · {batchCompleted:N0} of {batchTotal:N0} complete",
            "enhance" when progress.DetailPhase == "dat-start" =>
                $"Enhancing file {Math.Clamp(batchCompleted + 1, 1, batchTotal):N0} of {batchTotal:N0}",
            "enhance" when progress.DetailPhase is "dat-complete" or "dat-failed" =>
                $"Enhancing files · {batchCompleted:N0} of {batchTotal:N0} processed",
            "build" when batchCompleted == 0 =>
                $"Finalizing {batchTotal:N0} enhanced files",
            "build" =>
                $"Finalizing enhanced files · {batchCompleted:N0} of {batchTotal:N0} complete",
            _ => _enhancementStage,
        };
    }

    private void RefreshRunningEnhancementStatus()
    {
        if (_enhancementCancellation is null)
        {
            return;
        }
        var visibleReady = Math.Min(
            _enhancementSelectionTotal,
            _enhancementStartingReusable + _enhancementCompletedThisRun);
        var estimateSampleSize = Math.Min(EnhancementEstimateSampleSize, _enhancementRunTotal);
        var remainingText = _enhancementEstimateSampleCompleted < estimateSampleSize || _enhancementEstimatedFinishAt is null
            ? "estimating time remaining"
            : $"about {FriendlyDuration(_enhancementEstimatedFinishAt.Value - DateTimeOffset.UtcNow)} remaining";
        EnhanceStatusText.Text = $"{visibleReady:N0} of {_enhancementSelectionTotal:N0} files complete · " +
                                 $"{FriendlyDuration(_enhancementStopwatch.Elapsed)} elapsed · {remainingText}";
        var activity = _enhancementCurrentProgressPhase switch
        {
            "scan" => "checking files",
            "repair" => "updating transparency",
            "enhance" => "on this file",
            "build" => "finalizing files",
            _ => "on this step",
        };
        EnhanceCurrentActivityText.Text =
            $"{FriendlyStepDuration(DateTimeOffset.UtcNow - _enhancementCurrentStepStartedAt)} {activity}";
    }

    private string CreateGpuWorkloadControl(string mode)
    {
        var directory = Path.Combine(_library.Root, "runtime", "controls");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"gpu-workload-{Guid.NewGuid():N}.txt");
        WriteGpuWorkloadControl(path, mode);
        return path;
    }

    private string CreateStopAfterCurrentDatControlPath()
    {
        var directory = Path.Combine(_library.Root, "runtime", "controls");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"stop-after-dat-{Guid.NewGuid():N}.flag");
    }

    private static void WriteGpuWorkloadControl(string path, string mode)
    {
        mode = GpuWorkloadModes.RequireKnown(mode);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, mode);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static void WriteStopAfterCurrentDatControl(string path)
    {
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, "stop-after-current-dat");
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private void DeleteEnhancementRunControls()
    {
        var paths = new[] { _gpuWorkloadControlPath, _stopAfterCurrentDatControlPath };
        _gpuWorkloadControlPath = null;
        _stopAfterCurrentDatControlPath = null;
        foreach (var path in paths.Where(path => path is not null))
        {
            try
            {
                File.Delete(path!);
            }
            catch (Exception error)
            {
                RecordNonFatalError("Enhancement run control cleanup", error);
            }
        }
    }

    private void UpdateEnhancementEstimate()
    {
        var processed = _enhancementEstimateSampleCompleted;
        var estimateSampleSize = Math.Min(EnhancementEstimateSampleSize, _enhancementRunTotal);
        if (processed < estimateSampleSize || _enhancementCompletedThisRun >= _enhancementRunTotal ||
            _enhancementTimeEstimator is null)
        {
            return;
        }
        var remaining = _enhancementTimeEstimator.Estimate(
            _enhancementEstimateSampleElapsed,
            processed,
            _enhancementRunTotal - _enhancementCompletedThisRun);
        if (remaining is not null)
        {
            _enhancementEstimatedFinishAt = DateTimeOffset.UtcNow + remaining.Value;
        }
    }

    private string RunningEnhancementActionNote()
    {
        if (_stopImmediatelyRequested)
        {
            return "Stopping now and releasing the GPU. Cached texture work will be reused.";
        }
        if (_finalizingGracefulStop)
        {
            return "Finalizing processed files now. Enhancement will stop when validation finishes.";
        }
        if (_stopAfterCurrentDatRequested)
        {
            return "Stopping after the current file. Processed work will be finalized before enhancement stops.";
        }

        var requestedMode = _library.GpuWorkloadMode;
        var activeMode = GpuWorkloadModes.IsKnown(_activeGpuWorkloadMode)
            ? _activeGpuWorkloadMode!
            : requestedMode;
        return activeMode == GpuWorkloadModes.Gaming
            ? "Reduced GPU load is active. Enhancement runs more slowly to leave more GPU time available for other apps."
            : "Full speed is active. Texture Foundry runs without intentional GPU pauses.";
    }

    private void RefreshGpuModeSwitchIndicator()
    {
        var isPending = _enhancementCancellation is not null &&
            GpuWorkloadModes.IsKnown(_activeGpuWorkloadMode) &&
            !string.Equals(_activeGpuWorkloadMode, _library.GpuWorkloadMode, StringComparison.Ordinal);
        if (isPending)
        {
            GpuModeSwitchingText.Text = _library.GpuWorkloadMode == GpuWorkloadModes.Gaming
                ? "Reduced GPU load will begin with the next file."
                : "Full speed will begin with the next file.";
            if (GpuModeSwitchingText.Visibility != Visibility.Visible)
            {
                GpuModeSwitchingText.Visibility = Visibility.Visible;
                GpuModeSwitchingText.BeginAnimation(
                    OpacityProperty,
                    new DoubleAnimation(0.38, 1.0, TimeSpan.FromMilliseconds(650))
                    {
                        AutoReverse = true,
                        RepeatBehavior = RepeatBehavior.Forever,
                    });
            }
            return;
        }

        GpuModeSwitchingText.BeginAnimation(OpacityProperty, null);
        GpuModeSwitchingText.Opacity = 1;
        GpuModeSwitchingText.Visibility = Visibility.Hidden;
    }

    private void RememberExpandedChoices(IEnumerable<ChoiceTreeNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.IsExpanded)
            {
                _expandedChoiceKeys.Add(node.Key);
            }
            else
            {
                _expandedChoiceKeys.Remove(node.Key);
            }
            RememberExpandedChoices(node.Children);
        }
    }

    private static IEnumerable<ChoiceTreeNode> FlattenChoiceNodes(IEnumerable<ChoiceTreeNode> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            foreach (var child in FlattenChoiceNodes(node.Children))
            {
                yield return child;
            }
        }
    }

    private static string FriendlyDuration(TimeSpan duration)
    {
        var totalMinutes = Math.Max(0, (long)duration.TotalMinutes);
        if (totalMinutes == 0)
        {
            return "<1m";
        }

        var days = totalMinutes / (24 * 60);
        var hours = totalMinutes % (24 * 60) / 60;
        var minutes = totalMinutes % 60;
        return days > 0
            ? $"{days:N0}d {hours:N0}h {minutes:N0}m"
            : hours > 0
                ? $"{hours:N0}h {minutes:N0}m"
                : $"{minutes:N0}m";
    }

    private static string FriendlyStepDuration(TimeSpan duration)
    {
        var totalSeconds = Math.Max(0, (long)duration.TotalSeconds);
        return totalSeconds < 60 ? $"{totalSeconds:N0}s" : FriendlyDuration(duration);
    }

    private static string FriendlyByteSize(long bytes) => bytes >= 1024L * 1024 * 1024
        ? $"{bytes / (1024d * 1024 * 1024):0.0} GB"
        : bytes >= 1024L * 1024
            ? $"{Math.Round(bytes / (1024d * 1024)):0} MB"
            : $"{bytes / 1024d:0.0} KB";

    private static LocationCard? LocationFrom(object sender) =>
        (sender as FrameworkElement)?.Tag as LocationCard;

    private void GamesNav_Click(object sender, RoutedEventArgs e) => ShowPage(GamesPage, GamesNav);
    private void ChooseNav_Click(object sender, RoutedEventArgs e) => ShowPage(ChoosePage, ChooseNav);
    private void LookNav_Click(object sender, RoutedEventArgs e) => ShowPage(LookPage, LookNav);
    private void EnhanceNav_Click(object sender, RoutedEventArgs e) => ShowPage(EnhancePage, EnhanceNav);
    private async void OptionsNav_Click(object sender, RoutedEventArgs e)
    {
        ShowPage(OptionsPage, OptionsNav);
        await RefreshReusableCacheSummaryAsync();
    }

    private void ShowPage(FrameworkElement page, Button nav)
    {
        if (page != GamesPage && _showFirstLibrarySetupCompletion)
        {
            _showFirstLibrarySetupCompletion = false;
            UpdateGamesPagePresentation(_startupState);
        }
        if (page.Visibility == Visibility.Visible && nav.Tag as string == "active")
        {
            return;
        }
        foreach (var element in new[] { GamesPage, ChoosePage, LookPage, EnhancePage, OptionsPage, ModelsPage, PacksPage })
        {
            element.Visibility = element == page ? Visibility.Visible : Visibility.Collapsed;
        }
        foreach (var button in new[] { GamesNav, ChooseNav, LookNav, EnhanceNav, OptionsNav, ModelsNav, PacksNav })
        {
            button.Tag = button == nav ? "active" : null;
        }
        AnimatePageEntrance(page);
    }

    private static void AnimatePageEntrance(FrameworkElement page)
    {
        if (!SystemParameters.ClientAreaAnimation)
        {
            page.Opacity = 1;
            page.RenderTransform = Transform.Identity;
            return;
        }

        var transform = new TranslateTransform(0, 8);
        page.RenderTransform = transform;
        page.Opacity = 0;
        page.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
        transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
    }

    private Task<LocationReconciliationSummary> ReconcileInstallationInBackgroundAsync(
        InstallationReconciliationTarget target,
        IProgress<LibraryProgress>? progress,
        CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            using var library = OpenLibrary(_library.Root);
            return library.ReconcileInstallationAsync(target, _pythonWorker, progress, cancellationToken)
                .GetAwaiter().GetResult();
        }, cancellationToken);

    /// <summary>Checks every enabled game. One that can't be checked gets the reason on its card and the others go on;
    /// this throws only when none could be.</summary>
    private async Task ReconcileConfiguredInstallationsAsync(CancellationToken cancellationToken)
    {
        var locations = _library.Locations().Where(item => item.Enabled).ToArray();
        _locationCheckProblems.Clear();
        Exception? firstError = null;
        for (var index = 0; index < locations.Length; index++)
        {
            var location = locations[index];
            var label = $"{location.DisplayName} ({index + 1:N0}/{locations.Length:N0})";
            GamesSummaryText.Text = $"Checking {label}";
            var timer = Stopwatch.StartNew();
            try
            {
                await ReconcileInstallationInBackgroundAsync(
                    new InstallationReconciliationTarget(
                        location.Id, location.DisplayName, ExistingGameRoot(location.GameRoot)),
                    new Progress<LibraryProgress>(value => GamesSummaryText.Text = $"{label} · {value.Message}"),
                    cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                RecordNonFatalError("installation-check", error);
                firstError ??= error;
                _locationCheckProblems[location.Id] = error is DirectoryNotFoundException
                    ? FriendlyInstallError(error)
                    : $"This game could not be checked: {FriendlyInstallError(error)}";
            }
            RecordDiagnostic("startup-reconciliation",
                $"location={location.Id} elapsed_ms={timer.ElapsedMilliseconds}");
        }
        // The reason shows only on an open card.
        _expandedLocationId = _locationCheckProblems.Keys.FirstOrDefault() ?? _expandedLocationId;
        if (firstError is not null && _locationCheckProblems.Count == locations.Length)
        {
            throw new InvalidOperationException(string.Join("\n\n", locations.Select(location =>
                $"{location.DisplayName}: {_locationCheckProblems[location.Id]}")), firstError);
        }
        _completionSummaryReady = false;
        _supportedLibraryProgressReady = false;
        RefreshChoose();
    }

    private static string ExistingGameRoot(string gameRoot) => Directory.Exists(gameRoot)
        ? gameRoot
        : throw new DirectoryNotFoundException(
            $"The game folder is missing: {gameRoot}. If it moved, use Change folder. Otherwise you can disable or remove " +
            "this game. Your saved enhanced textures are safe.");

    private async Task RefreshInstallationDiagnosticsAsync(long expectedRevision)
    {
        var libraryRoot = _library.Root;
        var states = await Task.Run(() =>
        {
            using var library = OpenLibrary(libraryRoot);
            var service = new FederatedAttachmentService();
            return library.Locations().ToDictionary(
                location => location.Id,
                location => InspectLocationRuntime(library, service, location),
                StringComparer.Ordinal);
        }, _lifetime.Token);
        if (_lifetime.IsCancellationRequested || expectedRevision != _installationStateRevision)
        {
            return;
        }
        foreach (var (locationId, state) in states)
        {
            _locationRuntimeStates[locationId] = state;
        }
        RefreshGames();
    }

    private void SetInstallationWork(bool running)
    {
        _installationWorkRunning = running;
        var workflowAvailable = _startupState == StartupState.Ready && !running;
        workflowAvailable &= !_packOperationRunning;
        ChooseNav.IsEnabled = workflowAvailable;
        LookNav.IsEnabled = workflowAvailable;
        EnhanceNav.IsEnabled = workflowAvailable;
        UpdateGamesPagePresentation(_startupState);
        RefreshInstallationActionAvailability();
        RefreshGames();
    }

    private void BeginReadyLibraryActivity()
    {
        _readyLibraryActivityDepth++;
        UpdateReadyLibraryActivityPresentation(_startupState);
    }

    private void EndReadyLibraryActivity()
    {
        _readyLibraryActivityDepth = Math.Max(0, _readyLibraryActivityDepth - 1);
        UpdateReadyLibraryActivityPresentation(_startupState);
    }

    private void UpdateReadyLibraryActivityPresentation(StartupState state)
    {
        var showProgress = state == StartupState.Ready && _readyLibraryActivityDepth > 0;
        var showWarning = state == StartupState.Ready && !showProgress &&
                          !string.IsNullOrWhiteSpace(_savedTextureSyncWarning);
        ReadyLibraryActivityPanel.Visibility = showProgress || showWarning
            ? Visibility.Visible
            : Visibility.Collapsed;
        ReadyLibraryActivityProgressText.Visibility = showProgress
            ? Visibility.Visible
            : Visibility.Collapsed;
        ReadyLibraryActivityWarningText.Visibility = showWarning
            ? Visibility.Visible
            : Visibility.Collapsed;
        ReadyLibraryActivityWarningText.Text = showWarning ? _savedTextureSyncWarning : string.Empty;
    }

    private void RefreshInstallationActionAvailability()
    {
        var idle = !_startupCatalogWorkRunning && !_installationWorkRunning && !_packOperationRunning;
        var enhancementIdle = _enhancementCancellation is null;
        var locations = _library.Locations();
        var hasEnabledLocations = locations.Any(location => location.Enabled);
        ReadyCheckInstallationsButton.IsEnabled = idle && enhancementIdle && hasEnabledLocations;
        LoadFailedCheckInstallationsButton.IsEnabled = idle && enhancementIdle && hasEnabledLocations;
        ReadyAddGameButton.IsEnabled = idle && enhancementIdle;
        LoadFailedAddGameButton.IsEnabled = idle && enhancementIdle;
        FirstLibraryAddGameButton.IsEnabled = idle && enhancementIdle;
        // It locks the Enhance page while it runs, and with it the Stop button.
        DeepVerifyButton.IsEnabled = idle && enhancementIdle;
        ResetGeneratedButton.IsEnabled = idle && enhancementIdle;
        ClearReusableCacheButton.IsEnabled = idle && enhancementIdle && _reusableCacheHasData;
    }

    private bool BlockInstallationChangeDuringEnhancement(string action)
    {
        if (_enhancementCancellation is null)
        {
            return false;
        }
        FoundryMessageWindow.ShowMessage(this, "Enhancement is running",
            $"Stop or finish the current enhancement before {action}.");
        return true;
    }

    private void SetBusy(string message)
    {
        _ = message;
        IsEnabled = false;
        Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
    }

    private void ClearBusy()
    {
        IsEnabled = true;
        Mouse.OverrideCursor = null;
    }

    private void ShowError(string title, Exception error) =>
        ShowError(title, LibraryDatabaseErrors.FriendlyMessage(error));

    private void ShowError(string title, string message) =>
        FoundryMessageWindow.ShowMessage(this, title, message, FoundryMessageKind.Error);

    private sealed record LocationCard(
        string Id,
        string DisplayName,
        string GameRoot,
        string LauncherSummary,
        string PrimaryStatus,
        string StatusDetail,
        string InstallationProblem,
        IReadOnlyList<LauncherCard> Launchers,
        bool Enabled,
        string EnableAction,
        bool NeedsDetach = false,
        bool ActionEnabled = true,
        bool MutationEnabled = true,
        bool IsExpanded = false)
    {
        public string ManagementLabel => IsExpanded ? "Close" : "Manage";
        public bool HasLaunchers => Launchers.Count > 0;
        public bool CanAddLauncher =>
            !Launchers.Any(item => item.Kind == LauncherKind.Ashita) ||
            !Launchers.Any(item => item.Kind == LauncherKind.Windower);
    }
    private sealed record LauncherCard(
        string ConnectionId,
        string LocationId,
        LauncherKind Kind,
        string Name,
        string Folder,
        string Status,
        string Detail,
        bool HasProblem,
        bool NeedsSetupAttention,
        bool ReconnectVisible,
        bool HelpVisible,
        bool ActionEnabled,
        bool MutationEnabled);
    private sealed record FamilyChoice(LogicalNodeSummary Node, string Label);
    private enum EnhancementCompletionPresentation
    {
        Preparing,
        Active,
        SavedReadyToConnect,
        ConnectionNeedsAttention,
        SavedForDisabledGame,
    }
    private sealed record EnhancementCompletionReceipt(
        int SelectedCount,
        int CompletedThisRun,
        int ReusedCount,
        string RecipeId,
        TimeSpan Elapsed);
    private sealed record LocationSyncResult(
        string Id,
        string DisplayName,
        bool Success,
        string Status,
        int TextureCount,
        LocationRuntimeState RuntimeState,
        Exception? Error,
        IReadOnlyList<LauncherSyncFailure> LauncherFailures,
        int DamagedTextures = 0);
    private sealed record LauncherSyncFailure(string ConnectionId, LauncherKind Kind, Exception Error);
    private sealed record LauncherNotice(string Message, bool RetryAllowed = false);
    private sealed record ReadyLauncherEndpoint(
        string ConnectionId,
        LauncherKind Kind,
        XipivotEndpoint Endpoint);
    private sealed record LauncherRuntimeState(
        string ConnectionId,
        LauncherDiagnostic Diagnostic,
        bool HasManagedAttachment,
        bool HasCurrentManagedJunction,
        bool Attached,
        string? InspectionError = null);
    private sealed record LocationRuntimeState(IReadOnlyList<LauncherRuntimeState> Launchers)
    {
        public bool HasManagedAttachment => Launchers.Any(item => item.HasManagedAttachment);
        public bool Attached
        {
            get
            {
                var ready = Launchers.Where(item => item.Diagnostic.IsReady).ToArray();
                return ready.Length > 0 && ready.All(item => item.Attached);
            }
        }
    }
    private sealed record StartupSummary(
        int LocationCount,
        IReadOnlyDictionary<string, LogicalNodeProgress> LogicalProgress,
        LogicalPathProgress SupportedProgress,
        LogicalPathProgress LibraryProgress,
        IReadOnlyDictionary<string, int> TextureCounts,
        IReadOnlyDictionary<string, LocationRuntimeState> RuntimeStates,
        LibraryBrowseSelection? Browse = null);
    private sealed class ChoiceTreeNode(
        string key,
        string label,
        IReadOnlyList<string> logicalNodeIds,
        bool? selected,
        IReadOnlyList<string> selectableLogicalNodeIds,
        IReadOnlyList<ChoiceTreeNode> children,
        bool isExpanded,
        string completionLabel,
        bool hasDeferredChildren = false) : INotifyPropertyChanged
    {
        private IReadOnlyList<ChoiceTreeNode> _children = children;
        private bool _hasDeferredChildren = hasDeferredChildren;
        private bool _deferredLoadStarted;

        public string Key { get; } = key;
        public string Label { get; } = label;
        public IReadOnlyList<string> LogicalNodeIds { get; } = logicalNodeIds;
        public bool? Selected { get; } = selected;
        public IReadOnlyList<string> SelectableLogicalNodeIds { get; } = selectableLogicalNodeIds;
        public bool IsSelectable => SelectableLogicalNodeIds.Count > 0;
        public string? AvailabilityHint => IsSelectable
            ? null
            : "Already finished for this scale and color. Change the scale or color on Detail to make a different version.";
        public IReadOnlyList<ChoiceTreeNode> Children => _children;
        public bool HasChildren => _hasDeferredChildren || Children.Count > 0;
        public bool UseVirtualizedChildren { get; } = hasDeferredChildren;
        public bool IsExpanded { get; set; } = isExpanded;
        public string CompletionLabel { get; } = completionLabel;

        public event PropertyChangedEventHandler? PropertyChanged;

        public bool TryBeginDeferredLoad()
        {
            if (!_hasDeferredChildren || _deferredLoadStarted)
            {
                return false;
            }
            _deferredLoadStarted = true;
            return true;
        }

        public void LoadChildren(IReadOnlyList<ChoiceTreeNode> loaded)
        {
            _children = loaded;
            _hasDeferredChildren = false;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Children)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasChildren)));
        }

        public void AllowDeferredRetry() => _deferredLoadStarted = false;
    }
}
