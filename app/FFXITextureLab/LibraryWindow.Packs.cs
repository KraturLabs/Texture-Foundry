using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FFXITextureLab.Core;

namespace FFXITextureLab;

public partial class LibraryWindow
{
    private sealed class PackRow : INotifyPropertyChanged
    {
        private bool _isRenaming;
        private string _editName = "";
        public required TexturePack Pack { get; init; }
        public string Id => Pack.Id;
        public string Name => Pack.Name;
        public required string EnvironmentRecipe { get; init; }
        public string? EnvironmentDetailTag { get; init; }
        public string? EnvironmentColorTag { get; init; }
        public required string EverythingElseRecipe { get; init; }
        public string? EverythingElseDetailTag { get; init; }
        public string? EverythingElseColorTag { get; init; }
        public required bool IsActive { get; init; }
        public bool IsRenaming { get => _isRenaming; set { _isRenaming = value; Notify(); Notify(nameof(ShowName)); } }
        public bool ShowName => !IsRenaming;
        public string EditName { get => _editName; set { _editName = value; Notify(); } }
        public event PropertyChangedEventHandler? PropertyChanged;
        private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    }

    private sealed class TextureSetRow : INotifyPropertyChanged
    {
        private bool _isSelected;
        public required TextureSetSummary Set { get; init; }
        public required bool InActivePack { get; init; }
        public string GroupName => Set.GroupName;
        public string Label => Set.Label;
        public string RecipeLabel => Set.RecipeLabel;
        public string DetailTag => Set.DetailTag;
        public string ColorTag => Set.ColorTag;
        public string Detail => $"{TextureSetLabels.FormatBytes(Set.StoredBytes)} \u00b7 Used by {Set.UsedByPackCount} pack{(Set.UsedByPackCount == 1 ? "" : "s")}"
                                + (InActivePack ? " \u00b7 In active pack" : "");
        public bool IsSelected { get => _isSelected; set { _isSelected = value; Notify(); } }
        public event PropertyChangedEventHandler? PropertyChanged;
        private void Notify([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
    }

    /// <summary>A Create Pack dropdown entry: None, or one set shown as recipe text plus chips.</summary>
    private sealed record TextureSetChoice(string? Key, string RecipeLabel, string? DetailTag, string? ColorTag)
    {
        public static readonly TextureSetChoice None = new(null, "None", null, null);
        public override string ToString() => Key is null ? RecipeLabel : $"{RecipeLabel} {DetailTag} {ColorTag}";
    }

    private bool _packsLoaded;
    private int _packsLoadVersion;
    private bool _packOperationRunning;
    private IReadOnlyList<TextureSetSummary> _textureSets = [];
    private IReadOnlyList<TexturePack> _texturePacks = [];
    private string? _activeTexturePackId;

    private void RefreshPacksAvailability()
    {
        if (PacksNav is null) return;
        PacksNav.IsEnabled = _startupState != StartupState.Loading && _enhancementCancellation is null && !_packOperationRunning;
    }

    /// <summary>While a pack is activated or texture sets are deleted, nothing that reads or makes textures may start.</summary>
    private void SetPackOperation(bool running)
    {
        _packOperationRunning = running;
        RefreshPacksAvailability();
        RefreshModelsAvailability();
        RefreshPackActionAvailability();
        RefreshDeleteTextureSetsAvailability();
        SetInstallationWork(_installationWorkRunning);
    }

    private async void PacksNav_Click(object sender, RoutedEventArgs e)
    {
        if (_enhancementCancellation is not null || _packOperationRunning) return;
        ShowPage(PacksPage, PacksNav);
        if (!_packsLoaded) await ShowPacksAsync();
    }

    private async Task ShowPacksAsync()
    {
        try
        {
            await ReloadPacksAsync();
        }
        catch (Exception error) when (!_isClosing)
        {
            RecordNonFatalError("packs", error);
            SetPacksActivity($"Packs could not be read. {LibraryDatabaseErrors.FriendlyMessage(error)}", danger: true);
        }
    }

    /// <summary>Grouping runs off the UI thread, and only when Packs is opened or a Packs/Sets
    /// operation mutated state; never at startup.</summary>
    private async Task ReloadPacksAsync()
    {
        var version = ++_packsLoadVersion;
        var reading = !_packsLoaded;
        if (reading) SetPacksActivity("Reading generated texture sets…");
        var libraryRoot = _library.Root;
        var (sets, packs, active) = await Task.Run(() =>
        {
            using var library = OpenLibrary(libraryRoot);
            var sets = library.ListTextureSets(new TextureSetLabels())
                .Where(set => !BuildVariants.IsDoublePassFourX(set.Key.RecipeId))
                .ToArray();
            static bool IsVisiblePackSide(string? key) => key is null ||
                TextureSetKey.TryParse(key) is { } parsed && !BuildVariants.IsDoublePassFourX(parsed.RecipeId);
            var packs = library.TexturePacks()
                .Where(pack => IsVisiblePackSide(pack.EnvironmentSetKey) &&
                               IsVisiblePackSide(pack.EverythingElseSetKey))
                .ToArray();
            return ((IReadOnlyList<TextureSetSummary>)sets, (IReadOnlyList<TexturePack>)packs, library.ActiveTexturePackId);
        });
        if (version != _packsLoadVersion || _isClosing) return;
        _textureSets = sets;
        _texturePacks = packs;
        _activeTexturePackId = active;
        _packsLoaded = true;
        if (reading) SetPacksActivity("");
        RenderPacks();
    }

    private void InvalidatePacks()
    {
        _packsLoaded = false;
        if (PacksPage.IsVisible) _ = ShowPacksAsync();
    }

    private void RenderPacks()
    {
        var recipesByKey = _textureSets.ToDictionary(set => set.Key.Key, set => set.RecipeLabel, StringComparer.Ordinal);
        var labels = new TextureSetLabels();
        (string Recipe, string? Detail, string? Color) Side(string? key)
        {
            if (key is null) return ("None", null, null);
            var parsed = TextureSetKey.TryParse(key);
            if (parsed is null) return ("No generated textures", null, null);
            var recipe = recipesByKey.TryGetValue(key, out var known) ? known : labels.RecipeName(parsed.OwnRecipeText) + " (no generated textures)";
            return (recipe, TextureSetLabels.DetailTag(parsed.RecipeId), TextureSetLabels.ColorTag(parsed.RecipeId));
        }
        var selectedId = (PacksList.SelectedItem as PackRow)?.Id;
        var rows = _texturePacks
            .OrderBy(pack => pack.Id == _activeTexturePackId ? 0 : 1)
            .ThenBy(pack => pack.Name, StringComparer.OrdinalIgnoreCase)
            .Select(pack =>
            {
                var environment = Side(pack.EnvironmentSetKey);
                var everythingElse = Side(pack.EverythingElseSetKey);
                return new PackRow
                {
                    Pack = pack,
                    EnvironmentRecipe = environment.Recipe, EnvironmentDetailTag = environment.Detail, EnvironmentColorTag = environment.Color,
                    EverythingElseRecipe = everythingElse.Recipe, EverythingElseDetailTag = everythingElse.Detail, EverythingElseColorTag = everythingElse.Color,
                    IsActive = pack.Id == _activeTexturePackId,
                };
            })
            .ToArray();
        PacksList.ItemsSource = rows;
        // Keep the user's row, otherwise start on the active pack so the action row has a target.
        PacksList.SelectedItem = rows.FirstOrDefault(row => row.Id == selectedId) ?? rows.FirstOrDefault(row => row.IsActive) ?? rows.FirstOrDefault();
        if (_texturePacks.Count == 0)
            SetPacksActivity("No packs yet. Enhance creates one automatically, or compose one from generated texture sets.");
        RefreshPackActionAvailability();

        var environmentChoices = new List<TextureSetChoice> { TextureSetChoice.None };
        environmentChoices.AddRange(_textureSets.Where(s => s.Key.Group == TextureSetGroups.Environment)
            .Select(s => new TextureSetChoice(s.Key.Key, s.RecipeLabel, s.DetailTag, s.ColorTag)));
        var everythingElseChoices = new List<TextureSetChoice> { TextureSetChoice.None };
        everythingElseChoices.AddRange(_textureSets.Where(s => s.Key.Group == TextureSetGroups.EverythingElse)
            .Select(s => new TextureSetChoice(s.Key.Key, s.RecipeLabel, s.DetailTag, s.ColorTag)));
        var keepEnvironment = (CreatePackEnvironmentCombo.SelectedItem as TextureSetChoice)?.Key;
        var keepEverythingElse = (CreatePackEverythingElseCombo.SelectedItem as TextureSetChoice)?.Key;
        CreatePackEnvironmentCombo.ItemsSource = environmentChoices;
        CreatePackEverythingElseCombo.ItemsSource = everythingElseChoices;
        CreatePackEnvironmentCombo.SelectedItem = environmentChoices.FirstOrDefault(c => c.Key == keepEnvironment) ?? environmentChoices[0];
        CreatePackEverythingElseCombo.SelectedItem = everythingElseChoices.FirstOrDefault(c => c.Key == keepEverythingElse) ?? everythingElseChoices[0];
        RefreshCreatePackAvailability();

        var active = _texturePacks.FirstOrDefault(pack => pack.Id == _activeTexturePackId);
        TextureSetsList.ItemsSource = _textureSets
            .Select(set => new TextureSetRow { Set = set, InActivePack = active?.References(set.Key) == true })
            .ToArray();
        var totalBytes = _textureSets.Sum(set => set.StoredBytes);
        TextureSetsSummaryText.Text = _textureSets.Count == 0
            ? "No generated texture sets yet."
            : $"{_textureSets.Count} set{(_textureSets.Count == 1 ? "" : "s")} \u00b7 {TextureSetLabels.FormatBytes(totalBytes)} stored";
        RefreshDeleteTextureSetsAvailability();
    }

    private PackRow? SelectedPack => PacksList?.SelectedItem as PackRow;
    private PackRow? RenamingPack => PacksList?.Items.OfType<PackRow>().FirstOrDefault(row => row.IsRenaming);

    /// <summary>The one stable action row targets the selected pack. While a name is being edited,
    /// Rename reads Save and Delete reads Cancel in the same positions.</summary>
    private void RefreshPackActionAvailability()
    {
        if (ActivatePackButton is null) return;
        var selected = SelectedPack;
        var renaming = RenamingPack is not null;
        ActivatePackButton.IsEnabled = selected is not null && !selected.IsActive && !renaming && !_packOperationRunning;
        RenamePackButton.IsEnabled = selected is not null && !_packOperationRunning;
        DeletePackButton.IsEnabled = selected is not null && !_packOperationRunning;
        RenamePackButton.Content = renaming ? "Save" : "Rename";
        DeletePackButton.Content = renaming ? "Cancel" : "Delete";
    }

    private void PacksList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var renaming = RenamingPack;
        if (renaming is not null && renaming != SelectedPack) renaming.IsRenaming = false;
        RefreshPackActionAvailability();
    }

    private void SetPacksActivity(string text, bool danger = false)
    {
        PacksActivityText.Text = text;
        PacksActivityText.Foreground = (Brush)FindResource(danger ? "DangerBrush" : "InkBrush");
    }

    private void SetTextureSetsStatus(string text, bool danger = false)
    {
        TextureSetsStatusText.Text = text;
        TextureSetsStatusText.Foreground = (Brush)FindResource(danger ? "DangerBrush" : "MutedTextBrush");
    }

    private bool PacksBusy(string action)
    {
        if (BlockInstallationChangeDuringEnhancement(action)) return true;
        if (_packOperationRunning || _packSyncRunning || _installationWorkRunning)
        {
            SetPacksActivity("Wait for the current library work to finish.");
            return true;
        }
        return false;
    }

    // ---- Your Packs ---------------------------------------------------------------------------

    private async void ActivatePackButton_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedPack is not { IsActive: false } row || PacksBusy("activating a pack")) return;
        try
        {
            SetPackOperation(true);
            // A Packs-page choice is explicit: later Enhance runs stop replacing the active pack.
            _library.ActivateTexturePack(row.Id, explicitChoice: true);
            await ReloadPacksAsync();
            SetPacksActivity($"Activating {row.Name}\u2026");
            var synchronized = await SynchronizeEnabledLocationsAsync(showErrors: true);
            var outcome = synchronized
                ? ResolveEnhancementCompletionPresentation()
                : EnhancementCompletionPresentation.ConnectionNeedsAttention;
            SetPacksActivity(outcome switch
            {
                EnhancementCompletionPresentation.Active => $"{row.Name} is now used in game.",
                EnhancementCompletionPresentation.SavedReadyToConnect =>
                    $"{row.Name} is the active pack. Connect a launcher with XIPivot in Libraries to use it in game.",
                EnhancementCompletionPresentation.ConnectionNeedsAttention =>
                    $"{row.Name} is the active pack, but a game connection needs attention. Open Libraries to see which one.",
                _ => $"{row.Name} is the active pack, but no enabled game has textures from it yet.",
            }, danger: outcome == EnhancementCompletionPresentation.ConnectionNeedsAttention);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            SetPacksActivity(LibraryDatabaseErrors.FriendlyMessage(error), danger: true);
        }
        finally
        {
            if (!_isClosing)
            {
                SetPackOperation(false);
                RefreshEnhance();
            }
        }
    }

    private async void RenamePackButton_Click(object sender, RoutedEventArgs e)
    {
        if (RenamingPack is { } editing) { await SavePackNameAsync(editing); return; }
        if (SelectedPack is not { } row) return;
        row.EditName = row.Name;
        row.IsRenaming = true;
        RefreshPackActionAvailability();
    }

    private void PackRenameTextBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox box && box.IsVisible) { box.Focus(); box.SelectAll(); }
    }

    private void PackRenameTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not PackRow row) return;
        if (e.Key == Key.Enter) { e.Handled = true; _ = SavePackNameAsync(row); }
        else if (e.Key == Key.Escape) { e.Handled = true; CancelPackRename(row); }
    }

    private void CancelPackRename(PackRow row)
    {
        row.IsRenaming = false;
        RefreshPackActionAvailability();
    }

    private async Task SavePackNameAsync(PackRow row)
    {
        var name = row.EditName.Trim();
        if (string.IsNullOrWhiteSpace(name)) { SetPacksActivity("Enter a pack name.", danger: true); return; }
        try
        {
            _library.RenameTexturePack(row.Id, name);
            row.IsRenaming = false;
            await ReloadPacksAsync();
            SetPacksActivity($"Renamed to {name}.");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            SetPacksActivity(LibraryDatabaseErrors.FriendlyMessage(error), danger: true);
        }
        RefreshPackActionAvailability();
    }

    private async void DeletePackButton_Click(object sender, RoutedEventArgs e)
    {
        if (RenamingPack is { } editing) { CancelPackRename(editing); return; }
        if (SelectedPack is not { } row || PacksBusy("deleting a pack")) return;
        if (row.IsActive)
        {
            SetPacksActivity(FederatedLibrary.ActivePackDeleteMessage, danger: true);
            return;
        }
        try
        {
            _library.DeleteTexturePack(row.Id);
            await ReloadPacksAsync();
            SetPacksActivity($"Deleted {row.Name}. Its texture sets remain available.");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            SetPacksActivity(LibraryDatabaseErrors.FriendlyMessage(error), danger: true);
        }
    }

    // ---- Create Pack --------------------------------------------------------------------------

    private void CreatePackSelection_Changed(object sender, SelectionChangedEventArgs e) => RefreshCreatePackAvailability();

    private void RefreshCreatePackAvailability()
    {
        if (CreatePackButton is null) return;
        var environment = (CreatePackEnvironmentCombo.SelectedItem as TextureSetChoice)?.Key;
        var everythingElse = (CreatePackEverythingElseCombo.SelectedItem as TextureSetChoice)?.Key;
        var existing = _texturePacks.FirstOrDefault(pack => pack.SamePair(environment, everythingElse));
        CreatePackButton.IsEnabled = (environment is not null || everythingElse is not null) && existing is null && !_packOperationRunning;
        if (existing is not null)
        {
            CreatePackStatusText.Foreground = (Brush)FindResource("MutedTextBrush");
            CreatePackStatusText.Text = $"Already exists as \u201c{existing.Name}\u201d.";
        }
        else if (CreatePackStatusText.Text.StartsWith("Already exists as", StringComparison.Ordinal))
        {
            CreatePackStatusText.Text = "";
        }
    }

    private async void CreatePackButton_Click(object sender, RoutedEventArgs e)
    {
        if (PacksBusy("creating a pack")) return;
        var environment = (CreatePackEnvironmentCombo.SelectedItem as TextureSetChoice)?.Key;
        var everythingElse = (CreatePackEverythingElseCombo.SelectedItem as TextureSetChoice)?.Key;
        if (environment is null && everythingElse is null) return;
        try
        {
            var pack = _library.CreateTexturePack(environment, everythingElse, labels: new TextureSetLabels());
            await ReloadPacksAsync();
            CreatePackStatusText.Foreground = (Brush)FindResource("MutedTextBrush");
            CreatePackStatusText.Text = $"Created {pack.Name}. Select it in Your Packs and choose Activate when you want it in game.";
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            CreatePackStatusText.Foreground = (Brush)FindResource("DangerBrush");
            CreatePackStatusText.Text = LibraryDatabaseErrors.FriendlyMessage(error);
        }
    }

    // ---- Generated Texture Sets ---------------------------------------------------------------

    private void TextureSetSelection_Changed(object sender, RoutedEventArgs e) => RefreshDeleteTextureSetsAvailability();

    private void RefreshDeleteTextureSetsAvailability()
    {
        if (DeleteTextureSetsButton is null) return;
        DeleteTextureSetsButton.IsEnabled = !_packOperationRunning &&
            TextureSetsList.Items.OfType<TextureSetRow>().Any(row => row.IsSelected);
    }

    private async void DeleteTextureSetsButton_Click(object sender, RoutedEventArgs e)
    {
        if (PacksBusy("deleting texture sets")) return;
        var selected = TextureSetsList.Items.OfType<TextureSetRow>().Where(row => row.IsSelected).Select(row => row.Set.Key).ToArray();
        if (selected.Length == 0) return;
        TextureSetDeletionPlan plan;
        try
        {
            plan = _library.PlanTextureSetDeletion(selected);
        }
        catch (Exception error)
        {
            SetTextureSetsStatus(LibraryDatabaseErrors.FriendlyMessage(error), danger: true);
            return;
        }
        if (plan.BlockedByActivePack)
        {
            SetTextureSetsStatus(FederatedLibrary.ActivePackSetDeleteMessage, danger: true);
            return;
        }
        var count = plan.Sets.Count;
        var title = $"Delete {count} Texture Set{(count == 1 ? "" : "s")}?";
        var message = plan.PacksToDelete.Count == 0
            ? $"Reclaims {TextureSetLabels.FormatBytes(plan.ReclaimableBytes)}"
            : "The following packs also use these textures and will be deleted:\n\n" +
              string.Join("\n", plan.PacksToDelete.Select(pack => "•  " + pack.Name)) +
              $"\n\nReclaims {TextureSetLabels.FormatBytes(plan.ReclaimableBytes)}";
        if (!FoundryMessageWindow.Confirm(this, title, message, "Delete")) return;
        try
        {
            SetPackOperation(true);
            SetTextureSetsStatus("Deleting…");
            var libraryRoot = _library.Root;
            var summary = await Task.Run(() =>
            {
                using var library = OpenLibrary(libraryRoot);
                return library.DeleteTextureSets(selected);
            });
            await ReloadPacksAsync();
            SetTextureSetsStatus(
                $"Deleted {count} texture set{(count == 1 ? "" : "s")} ({summary.VariantsDeleted:N0} files); reclaimed {TextureSetLabels.FormatBytes(summary.BytesReclaimed)}.");
            // Library rows and Enhance previews hold compatibility evidence for the removed variants.
            await RefreshBrowseAsync(refreshEvidence: true, refreshCounts: true);
            await SynchronizeEnabledLocationsAsync();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            SetTextureSetsStatus(LibraryDatabaseErrors.FriendlyMessage(error), danger: true);
            await ShowPacksAsync();
        }
        finally
        {
            if (!_isClosing) SetPackOperation(false);
        }
    }

    // ---- Enhance integration ------------------------------------------------------------------

    /// <summary>After Enhance/Stop saved work: find or create the pack for exactly the sets this run's
    /// configuration now has, keep its name, and make it active so ordinary staging follows.</summary>
    private void RecordRunTexturePack(string recipeId)
    {
        try
        {
            var pack = _library.RecordTexturePackForRun(recipeId, _effectiveEnhanceRecipes.Identity, new TextureSetLabels());
            if (pack is not null) InvalidatePacks();
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException)
        {
            // Pack bookkeeping never blocks the finished enhancement; the Packs page shows the current state.
            _enhancementIdleStatus = $"{_enhancementIdleStatus} Pack update failed: {error.Message}";
        }
    }
}
