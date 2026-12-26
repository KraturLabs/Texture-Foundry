using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FFXITextureLab.Core;

namespace FFXITextureLab;

/// <summary>Normal maps for the textures enabled games use: made in the background after a completed
/// Enhance run or when the option is ticked, stopped by unticking it or by starting Enhance.</summary>
public partial class LibraryWindow
{
    private CancellationTokenSource? _normalMapCancellation;
    private Task _normalMapRun = Task.CompletedTask;
    private string? _normalMapGpuControlPath;
    // Asked for while Enhance ran; they start when it ends.
    private bool _normalMapsWaiting;
    private bool _normalMapsRemakeWaiting;
    private bool _normalMapRunRemakes;
    private bool _loadingNormalMaps;
    private Task? _gpuCapacityCheck;
    private GpuCapacity? _gpuCapacity;
    private Task? _xirisHintCheck;
    private string? _xirisHint;

    private void RefreshNormalMapsOption()
    {
        _loadingNormalMaps = true;
        NormalMapsCheckBox.IsChecked = _library.NormalMapsEnabled;
        _loadingNormalMaps = false;
        RefreshGpuCapacityNotice();
        _xirisHintCheck ??= RefreshXirisHintAsync();   // (once a session, and again when the settings close)
    }

    /// <summary>While no run has anything to say, the status line says when XIris isn't reading these maps. Quiet for
    /// installs the person said "Not now" to, unless their link is one that can't work.</summary>
    private async Task RefreshXirisHintAsync()
    {
        try
        {
            var libraryRoot = _library.Root;
            var hint = await Task.Run(() =>
            {
                using var library = OpenLibrary(libraryRoot);
                var installs = library.XirisInstalls();
                if (installs.Any(install => install.State == XirisLinkState.WrongFolder))
                {
                    return "XIris is linked to the wrong folder. See Settings.";
                }
                var declined = library.XirisDeclined;
                return library.NormalMapsEnabled && installs.Any(install =>
                        install.State is XirisLinkState.NotSetUp or XirisLinkState.Theirs &&
                        !declined.Contains(install.Folder, StringComparer.OrdinalIgnoreCase))
                    ? "XIris is not connected. See Settings."
                    : null;
            }, _lifetime.Token);
            var free = NormalMapsStatusText.Visibility != Visibility.Visible || NormalMapsStatusText.Text == _xirisHint;
            if (_isClosing || _normalMapCancellation is not null || !free) return;
            _xirisHint = hint;
            if (hint is null) NormalMapsStatusText.Visibility = Visibility.Hidden;
            else ShowNormalMapStatus(hint);
        }
        catch (Exception error) when (!_isClosing)
        {
            RecordDiagnostic("xiris", error.ToString());
        }
        catch (OperationCanceledException)
        {
            // The window is closing.
        }
    }

    /// <summary>Tells people what their graphics card's memory means: how many textures stay original, and how many
    /// can't get a normal map at the chosen Detail. Hidden when the card can't be read.</summary>
    private void RefreshGpuCapacityNotice()
    {
        // shortcut: checked once a session; enabling or adding a game shows up after a restart.
        _gpuCapacityCheck ??= CheckGpuCapacityAsync();
        if (_gpuCapacity?.CardBytes is not long bytes)
        {
            GpuCapacityText.Visibility = Visibility.Collapsed;
            NormalMapsCapacityText.Visibility = Visibility.Collapsed;
            return;
        }
        var card = $"Your graphics card has {Math.Round(bytes / (double)(1L << 30)):0} GB of video memory";
        var kept = _gpuCapacity.EnhanceTooLarge;
        ShowCapacity(GpuCapacityText, kept, kept == 0
            ? $"{card}, enough to enhance every texture."
            : $"{card}. {Textures(kept)} too large to enhance with that much, so {(kept == 1 ? "it" : "they")} will stay original.");
        var scale = BuildVariants.TryRequestedScale(_library.ActiveRecipe, out var detail) ? detail : 4;
        var skipped = _gpuCapacity.NormalMapsTooLarge?.GetValueOrDefault(scale.ToString(CultureInfo.InvariantCulture)) ?? 0;
        ShowCapacity(NormalMapsCapacityText, skipped, skipped == 0
            ? $"{card}, enough for every normal map at {scale}x."
            : $"{card}. At {scale}x, {Textures(skipped).ToLowerInvariant()} too large to get a normal map with that much, so {(skipped == 1 ? "it" : "they")} will be skipped.");

        static string Textures(int count) => count == 1 ? "1 texture is" : $"{count:N0} textures are";
    }

    private void ShowCapacity(TextBlock line, int shortfall, string message)
    {
        line.Text = message;
        line.Foreground = (Brush)FindResource(shortfall == 0 ? "MutedTextBrush" : "GoldTextBrush");
        line.Visibility = Visibility.Visible;
    }

    private async Task CheckGpuCapacityAsync()
    {
        try
        {
            var libraryRoot = _library.Root;
            var hashes = await Task.Run(() =>
            {
                using var library = OpenLibrary(libraryRoot);
                return library.EnabledInventorySha256s();
            }, _lifetime.Token);
            _gpuCapacity = await _pythonWorker.CheckGpuCapacityAsync(
                hashes, Path.Combine(libraryRoot, "runtime", "controls"), _lifetime.Token);
        }
        catch (Exception error) when (!_isClosing)
        {
            // The notice is only advice: without an answer it stays hidden.
            RecordDiagnostic("gpu-capacity", error.ToString());
        }
        if (!_isClosing) RefreshGpuCapacityNotice();
    }

    private void NormalMapsCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingNormalMaps)
        {
            return;
        }
        var enable = NormalMapsCheckBox.IsChecked == true;
        if (enable && !File.Exists(_pythonWorker.NormalMapModelPath) && !FoundryMessageWindow.Confirm(
                this,
                "Download the normal-map model?",
                "Normal maps are made by PBRFusion 4, an AI model (Apache-2.0 licence) that is downloaded once: " +
                (_pythonWorker.UsesDirectMl
                    ? "about 1.9 GB, converted for this graphics card, from Texture Foundry’s GitHub releases. "
                    : "about 4.3 GB from Hugging Face. ") +
                "Texture Foundry verifies the downloaded model before using it.",
                "Download and start",
                FoundryMessageKind.Information,
                "Not now"))
        {
            RefreshNormalMapsOption();
            return;
        }
        try
        {
            _library.NormalMapsEnabled = enable;
        }
        catch (Exception error)
        {
            ShowError("Normal maps could not be changed", error);
            RefreshNormalMapsOption();
            return;
        }
        _ = RestartNormalMapsAsync();   // (a run works with the settings it started with)
    }

    /// <summary>Starts a run: with Make normal maps on, the AI makes the missing maps; with it off, a run still
    /// takes in players' own maps and colour pictures when there are any (the job decides, off the UI thread).
    /// While Enhance runs it only notes the request.</summary>
    internal void StartNormalMaps(bool remakeOlder = false, bool importOnly = false)
    {
        if (_isClosing || _normalMapCancellation is not null)
        {
            return;
        }
        remakeOlder |= _normalMapsRemakeWaiting;
        _normalMapsWaiting = EnhancementRunning;
        _normalMapsRemakeWaiting = EnhancementRunning && remakeOlder;
        if (EnhancementRunning)
        {
            return;
        }
        _normalMapCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _normalMapRunRemakes = remakeOlder;
        NormalMapOutcome = null;
        _normalMapRun = MakeNormalMapsAsync(_normalMapCancellation, remakeOlder, importOnly);
        RefreshKeepAwake();
    }

    /// <summary>The last thing the latest run said, in full; null when it had nothing to do.</summary>
    internal string? NormalMapOutcome { get; private set; }

    internal bool NormalMapsRunning => _normalMapCancellation is not null;

    internal Task NormalMapRun => _normalMapRun;

    /// <summary>Enhance or Update textures: both write what normal maps read.</summary>
    internal bool EnhancementRunning => _enhancementCancellation is not null || _textureUpdateCancellation is not null;

    /// <summary>Frees the GPU for Enhance. Maps already made are kept; the next run makes the rest, and goes on
    /// updating older maps if this one was. Returns whether a run was stopped.</summary>
    internal async Task<bool> StopNormalMapsAsync()
    {
        var stopped = false;
        do   // (again when a restart that waited for the same run got in first)
        {
            if (_normalMapCancellation is { } cancellation)
            {
                stopped = true;
                _normalMapsRemakeWaiting |= _normalMapRunRemakes;
                cancellation.Cancel();
            }
            await _normalMapRun;
        }
        while (_normalMapCancellation is not null);
        return stopped;
    }

    /// <summary>Takes in the player's maps again, without the AI. A run this stops goes on afterwards; its first step
    /// is the same import. Returns what the import said, or null when there was nothing to import.</summary>
    internal async Task<string?> ImportMapsAgainAsync()
    {
        var resume = await StopNormalMapsAsync();
        if (EnhancementRunning || _isClosing) return null;   // (Enhance began meanwhile: its own run imports them)
        StartNormalMaps(importOnly: true);
        await _normalMapRun;
        var outcome = NormalMapOutcome;
        if (resume) StartNormalMaps();
        return outcome;
    }

    /// <summary>Starts over with the settings as they are now.</summary>
    internal async Task RestartNormalMapsAsync(bool remakeOlder = false)
    {
        await StopNormalMapsAsync();
        StartNormalMaps(remakeOlder);
    }

    internal FederatedLibrary NormalMapLibrary => _library;

    internal PythonWorker NormalMapWorker => _pythonWorker;

    private async Task MakeNormalMapsAsync(CancellationTokenSource cancellation, bool remakeOlder, bool importOnly)
    {
        var completed = false;
        try
        {
            var job = await NormalMapJobAsync(cancellation.Token, remakeOlder: remakeOlder, importOnly: importOnly);
            var packMissing = job.Xiris && File.Exists(Path.Combine(job.StoreRoot, "maps.jsonl")) &&
                !File.Exists(Path.Combine(_library.NormalMapXirisPack, "index.bin"));
            var imported = _library.HasImportedMaps;   // (cleared by a run when their folder was taken off the list)
            if (!job.Generate && !job.Colors && !packMissing && !imported && job.Sets is not { Count: > 0 } &&
                !Directory.Exists(Path.Combine(job.StoreRoot, "colors")))
            {
                return;   // (Make normal maps off and nothing of the player's to take in or clear: no run)
            }
            ShowNormalMapStatus("Normal maps: finding the textures in game…");
            if (job.Generate && !File.Exists(_pythonWorker.NormalMapModelPath))
            {
                await _pythonWorker.DownloadNormalMapModelAsync(new Progress<string>(ShowNormalMapStatus), cancellation.Token);
            }
            if (job.Sources.Count == 0 && !imported)
            {
                ShowNormalMapStatus("No matching textures found. See Settings.",
                    "No matching textures found. Enhance some textures, turn on another texture source, or add a " +
                    "folder containing DAT files.");
                return;
            }
            _normalMapGpuControlPath = CreateGpuWorkloadControl(_library.GpuWorkloadMode);
            await _pythonWorker.MakeNormalMapsAsync(
                job,
                NormalMapJobPath(),
                _normalMapGpuControlPath,
                new Progress<string>(ShowNormalMapStatus),
                cancellation.Token);
            completed = true;
            // One line fits on the Enhance page; Settings shows the whole message.
            if (File.Exists(Path.Combine(job.StoreRoot, "imports-report.txt")))
            {
                ShowNormalMapStatus("Import completed with warnings. See Settings.", NormalMapOutcome);
            }
            else if (!job.Generate && (imported || _library.HasImportedMaps))
            {
                ShowNormalMapStatus("Custom maps updated.", NormalMapOutcome);
            }
        }
        catch (OperationCanceledException)
        {
            if (!_isClosing) ShowNormalMapStatus("Normal maps stopped. Maps already made are kept.");
        }
        catch (Exception error) when (!_isClosing)
        {
            RecordDiagnostic("normal-maps", error.ToString());
            ShowNormalMapStatus("Normal maps stopped. See Settings.", $"Normal maps stopped: {error.Message}");
        }
        finally
        {
            if (_normalMapGpuControlPath is not null)
            {
                try { File.Delete(_normalMapGpuControlPath); }
                catch (IOException) { /* a leftover control file is harmless; the next start makes its own */ }
                _normalMapGpuControlPath = null;
            }
            _normalMapCancellation = null;
            cancellation.Dispose();
            RefreshKeepAwake();
        }
        if (completed && !_isClosing)
        {
            try
            {
                await OfferXirisSetupAsync();
            }
            catch (Exception error) when (!_isClosing)
            {
                // Starting Enhance waits for this run, so a busy library must not fail it.
                RecordDiagnostic("xiris", error.ToString());
            }
        }
    }

    /// <summary>What a run works on: every source, with the XIris pack kept whenever an XIris install uses it.</summary>
    internal async Task<NormalMapJob> NormalMapJobAsync(CancellationToken cancellationToken, bool remakeOlder = false,
        bool prune = false, bool importOnly = false)
    {
        var libraryRoot = _library.Root;
        return await Task.Run(() =>
        {
            using var library = OpenLibrary(libraryRoot);
            var xiris = library.XirisInstalls().Any(install =>
                install.State is XirisLinkState.Ours or XirisLinkState.ThroughOther);
            var generate = library.NormalMapsEnabled && !importOnly;
            var sets = library.NormalMapSets();
            // Without the AI, sets matter only when they hold pictures, or to clear copies of maps since taken away.
            if (!generate && !prune && !sets.Any(FederatedLibrary.HasMapPictures) &&
                !library.HasImportedMaps)
            {
                sets = [];
            }
            return new NormalMapJob(library.NormalMapSources(), library.NormalMapRoot, library.NormalMapViewRoot,
                xiris, remakeOlder, prune, sets, generate, library.NormalMapsSaveColors,
                library.MissingNormalMapFolders());
        }, cancellationToken);
    }

    internal string NormalMapJobPath() =>
        Path.Combine(_library.Root, "runtime", "controls", $"normal-maps-{Guid.NewGuid():N}.json");

    /// <summary>Offers each XIris install that isn't using these maps yet, once: someone else's materials folder is
    /// only renamed when the person says so. "Not now" is remembered; Settings can still set it up later.</summary>
    private async Task OfferXirisSetupAsync()
    {
        IReadOnlyList<XirisInstall> installs;
        try
        {
            var libraryRoot = _library.Root;
            installs = await Task.Run(() =>
            {
                using var library = OpenLibrary(libraryRoot);
                return library.XirisInstalls();
            }, _lifetime.Token);
        }
        catch (Exception error) when (!_isClosing)
        {
            RecordDiagnostic("xiris", error.ToString());
            return;
        }
        var declined = _library.XirisDeclined.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changed = false;
        var pack = _library.NormalMapXirisPack;
        // An install whose materials link leads to another install's (Ascension to retail) comes last, and each is
        // looked at again just before asking: setting up the other one may already have answered it.
        var ordered = installs.OrderBy(install => installs.Any(other =>
            string.Equals(install.Leads, other.PackPath, StringComparison.OrdinalIgnoreCase)));
        foreach (var listed in ordered.Where(install => !declined.Contains(install.Folder)))
        {
            var install = XirisIntegration.Inspect(listed.Folder, pack, listed.GameRoot);
            if (install.State is not (XirisLinkState.NotSetUp or XirisLinkState.WrongFolder or XirisLinkState.Theirs)) continue;
            if (!FoundryMessageWindow.Confirm(
                    this,
                    "Connect XIris?",
                    $"XIris is installed in {install.Folder}. Connect it to Texture Foundry's material maps for enhanced " +
                    "surface detail and lighting? XIris picks them up the next time the game starts, and you can " +
                    "disconnect it in Settings… next to Make normal maps.",
                    "Connect",
                    FoundryMessageKind.Information,
                    "Not now"))
            {
                declined.Add(install.Folder);
                continue;
            }
            var replace = install.State == XirisLinkState.Theirs && FoundryMessageWindow.Confirm(
                this,
                "XIris already has material maps",
                $"XIris is using its own material folder ({install.PackPath}). Texture Foundry keeps it as " +
                $"{XirisIntegration.BackupName} and restores it when you disconnect.",
                "Connect",
                FoundryMessageKind.Information,
                "Keep mine");
            if (install.State == XirisLinkState.Theirs && !replace)
            {
                declined.Add(install.Folder);
                continue;
            }
            changed |= await SetUpXirisAsync(install, replace);
        }
        _library.XirisDeclined = declined.ToArray();
        if (changed)
        {
            StartNormalMaps();   // writes the XIris pack from the maps already made
        }
    }

    internal async Task<bool> SetUpXirisAsync(XirisInstall install, bool replaceTheirs)
    {
        try
        {
            var pack = _library.NormalMapXirisPack;
            await Task.Run(() => XirisIntegration.SetUp(install, pack, replaceTheirs));
            return true;
        }
        catch (Exception error) when (!_isClosing)
        {
            ShowError("XIris could not be connected", error);
            return false;
        }
    }

    private void ShowNormalMapStatus(string message) => ShowNormalMapStatus(message, null);

    private void ShowNormalMapStatus(string message, string? details)
    {
        if (_isClosing) return;
        NormalMapOutcome = details ?? message;
        NormalMapsStatusText.Text = message;
        NormalMapsStatusText.ToolTip = message;
        NormalMapsStatusText.Visibility = Visibility.Visible;
    }

    private void OpenNormalMapsFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_library.NormalMapViewRoot);
            Process.Start(new ProcessStartInfo(_library.NormalMapViewRoot) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            ShowError("The normal maps folder could not be opened", error);
        }
    }

    private void NormalMapSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        new NormalMapsWindow(this).ShowDialog();
        _xirisHintCheck = RefreshXirisHintAsync();
    }
}
