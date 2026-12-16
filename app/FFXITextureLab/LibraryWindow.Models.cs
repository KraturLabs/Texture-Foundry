using System.IO;
using System.Windows;
using System.Windows.Controls;
using FFXITextureLab.Core;
using Microsoft.Win32;

namespace FFXITextureLab;

public partial class LibraryWindow
{
    private CancellationTokenSource? _modelOperation;
    private bool _modelsReady;
    private bool _modelLibraryLoaded;
    private IReadOnlyList<CustomModelInfo> _modelLibrary = [];
    private bool _refreshingRecipes;
    private bool _refreshingEnhanceRecipes;
    // The saved selection shown in Models; the configuration Enhance runs and stamps on Library handles.
    private EnhanceRecipes _enhanceRecipes = EnhanceRecipes.Default;
    private EnhanceRecipes _effectiveEnhanceRecipes = EnhanceRecipes.Default;
    private sealed record RecipeChoice(string? Id, string DisplayName)
    {
        public override string ToString() => DisplayName;
    }
    /// <summary>Every transient Library handle carries the window's current recipe snapshot.</summary>
    private FederatedLibrary OpenLibrary(string root) => new(root) { ModelRecipes = _effectiveEnhanceRecipes };

    private void SetModelsActivity(string text, bool danger = false)
    {
        ModelsActivityText.Text = text;
        ModelsActivityText.Foreground = (System.Windows.Media.Brush)FindResource(danger ? "DangerBrush" : "InkBrush");
    }

    private void InitializeModelsWorkspace()
    {
        Closed += (_, _) => _modelOperation?.Cancel();
    }

    /// <summary>Models is part of the normal installed product. It is only muted for the exact
    /// lifetime of an active Enhance run or a model-management operation.</summary>
    private void RefreshModelsAvailability()
    {
        if (ModelsNav is null) return;
        _modelsReady = true;
        ModelsNav.Visibility = Visibility.Visible;
        ModelsNav.IsEnabled = _modelOperation is null && _enhancementCancellation is null && !_packOperationRunning;
        RefreshModelDetails();
    }

    private async void ModelsNav_Click(object sender, RoutedEventArgs e)
    {
        if (!_modelsReady || _modelOperation is not null || _enhancementCancellation is not null) return;
        ShowPage(ModelsPage, ModelsNav);
        if (_modelLibraryLoaded)
        {
            ModelsActivityText.Text = "";
            return;
        }
        await RunModelActionAsync("Loading installed models…", async token =>
        {
            await ReloadModelsAsync(null, token, refresh: false);
            ModelsActivityText.Text = "";
        });
    }

    private async Task ReloadModelsAsync(string? selectId, CancellationToken token, bool refresh = true)
    {
        selectId ??= (InstalledModelsList.SelectedItem as CustomModelInfo)?.Id;
        var models = refresh
            ? await _modelService.RefreshSessionModelsAsync(token)
            : await _modelService.GetSessionModelsAsync(token);
        token.ThrowIfCancellationRequested();
        ApplyModelLibrary(models, selectId);
    }

    private void ApplyModelLibrary(IReadOnlyList<CustomModelInfo> models, string? selectId)
    {
        selectId ??= (InstalledModelsList.SelectedItem as CustomModelInfo)?.Id;
        InstalledModelsList.ItemsSource = models;
        InstalledModelsList.SelectedItem = models.FirstOrDefault(m => m.Id == selectId) ?? models.FirstOrDefault();
        _modelLibrary = models;
        _modelLibraryLoaded = true;
        RefreshRecipeChoices();
        _enhanceRecipes = _pythonWorker.EngineSettings.ReadEnhanceRecipes();
        ApplyEnhanceRecipes(_enhanceRecipes);
        RefreshEnhanceRecipeChoices();
        RefreshModelDetails();
    }

    // ---- Use for Enhance: the persistent Environment / Everything Else recipes ----

    private void RefreshEnhanceRecipeChoices()
    {
        _refreshingEnhanceRecipes = true;
        try
        {
            RefreshEnhanceRecipeSide(EnvironmentPrimaryCombo, EnvironmentBlendCombo, _enhanceRecipes.Environment);
            RefreshEnhanceRecipeSide(EverythingElsePrimaryCombo, EverythingElseBlendCombo, _enhanceRecipes.EverythingElse);
        }
        finally { _refreshingEnhanceRecipes = false; }
    }

    /// <summary>Shows exactly the stored recipe. A stored model that is unhealthy or no longer installed
    /// stays selected as a flagged choice rather than silently becoming a different model.</summary>
    private void RefreshEnhanceRecipeSide(ComboBox primary, ComboBox blend, ModelRecipe stored)
    {
        var healthy = _modelLibrary.Where(m => m.Compatible).Select(m => new RecipeChoice(m.Id, m.DisplayName)).ToList();
        RecipeChoice Choice(string id) => healthy.FirstOrDefault(choice => choice.Id == id) ?? new RecipeChoice(id,
            (_modelLibrary.FirstOrDefault(m => m.Id == id)?.DisplayName ?? "Missing model") + " · Needs attention");
        var primaryChoice = Choice(stored.Primary);
        var blendChoice = stored.BlendWith is null ? null : Choice(stored.BlendWith);
        var primaryChoices = healthy.Where(choice => choice.Id != stored.BlendWith).ToList();
        if (!primaryChoices.Contains(primaryChoice)) primaryChoices.Insert(0, primaryChoice);
        var blendChoices = new List<RecipeChoice> { new(null, "None") };
        blendChoices.AddRange(healthy.Where(choice => choice.Id != stored.Primary));
        if (blendChoice is not null && !blendChoices.Contains(blendChoice)) blendChoices.Insert(1, blendChoice);
        primary.ItemsSource = primaryChoices;
        blend.ItemsSource = blendChoices;
        primary.SelectedItem = primaryChoice;
        blend.SelectedItem = blendChoice ?? blendChoices[0];
    }

    private string? EnhanceRecipeAttention(string recipeName, ModelRecipe recipe)
    {
        foreach (var id in new[] { recipe.Primary, recipe.BlendWith }.Where(id => id is not null))
        {
            var model = _modelLibrary.FirstOrDefault(m => m.Id == id);
            if (model?.Compatible == true) continue;
            var detail = model is null
                ? "A model in this recipe is no longer installed. Choose another model."
                : model.StatusDetail;
            return $"The {recipeName} recipe needs attention. {detail}";
        }
        return null;
    }

    private void RefreshEnhanceRecipeState(bool enabled)
    {
        foreach (var combo in new[] { EnvironmentPrimaryCombo, EnvironmentBlendCombo, EverythingElsePrimaryCombo, EverythingElseBlendCombo })
            combo.IsEnabled = enabled;
        RestoreEnhanceDefaultsButton.IsEnabled = enabled && !_enhanceRecipes.IsDefault;
        EnhanceRecipeStatusText.Text =
            EnhanceRecipeAttention(EnhanceRecipes.EnvironmentName, _enhanceRecipes.Environment) ??
            EnhanceRecipeAttention(EnhanceRecipes.EverythingElseName, _enhanceRecipes.EverythingElse) ?? "";
        EnhanceRecipeStatusText.Foreground = (System.Windows.Media.Brush)FindResource(
            EnhanceRecipeStatusText.Text.Contains("needs attention", StringComparison.Ordinal) ? "DangerBrush" : "MutedTextBrush");
    }

    private void EnhanceRecipeSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingEnhanceRecipes) return;
        var environment = SelectedRecipe(EnvironmentPrimaryCombo, EnvironmentBlendCombo);
        var everythingElse = SelectedRecipe(EverythingElsePrimaryCombo, EverythingElseBlendCombo);
        if (environment is null || everythingElse is null) return;
        SaveEnhanceRecipes(new EnhanceRecipes(environment, everythingElse));
    }

    private void RestoreEnhanceDefaultsButton_Click(object sender, RoutedEventArgs e) =>
        SaveEnhanceRecipes(EnhanceRecipes.Default);

    /// <summary>Saves immediately; recipe changes apply to future Enhance runs, never a run in progress.</summary>
    private void SaveEnhanceRecipes(EnhanceRecipes recipes)
    {
        try
        {
            _pythonWorker.EngineSettings.SaveEnhanceRecipes(recipes);
            _enhanceRecipes = recipes;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            RecordNonFatalError("enhance-recipes", error);
            _enhanceRecipes = _pythonWorker.EngineSettings.ReadEnhanceRecipes();
            ModelsActivityText.Text = "The Enhance recipes could not be saved. Check that the Texture Foundry folder is writable.";
        }
        ApplyEnhanceRecipes(_enhanceRecipes);
        RefreshEnhanceRecipeChoices();
        RefreshModelDetails();
    }

    /// <summary>Saved-texture compatibility follows the saved recipes: the main Library handle
    /// and the browse evidence are refreshed so finished counts and reuse match the configuration
    /// Enhance will actually run.</summary>
    private void ApplyEnhanceRecipes(EnhanceRecipes saved)
    {
        _effectiveEnhanceRecipes = saved;
        if (_library.ModelRecipes.Identity == saved.Identity) return;
        _library.ModelRecipes = saved;
        _ = RefreshBrowseAsync(refreshEvidence: true);
    }

    private void InstalledModelsList_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshModelDetails();

    private void RefreshRecipeChoices()
    {
        _refreshingRecipes = true;
        try
        {
            RefreshRecipeSide(LeftPrimaryCombo, LeftBlendCombo, "builtin:pbrify-v4", null);
            RefreshRecipeSide(RightPrimaryCombo, RightBlendCombo, "builtin:hdcube3", "builtin:texturedat2");
        }
        finally { _refreshingRecipes = false; }
    }

    private void RefreshRecipeSide(ComboBox primary, ComboBox blend, string initialPrimary, string? initialBlend)
    {
        var healthy = _modelLibrary.Where(m => m.Compatible)
            .Select(m => new RecipeChoice(m.Id, m.DisplayName)).ToArray();
        var wasLoaded = primary.ItemsSource is not null;
        var primaryId = wasLoaded ? (primary.SelectedItem as RecipeChoice)?.Id : initialPrimary;
        var blendId = wasLoaded ? (blend.SelectedItem as RecipeChoice)?.Id : initialBlend;
        if (primaryId == blendId) blendId = null;
        var primaryChoices = healthy.Where(choice => choice.Id != blendId).ToArray();
        var blendChoices = new[] { new RecipeChoice(null, "None") }
            .Concat(healthy.Where(choice => choice.Id != primaryId)).ToArray();
        primary.ItemsSource = primaryChoices;
        blend.ItemsSource = blendChoices;
        // A removed or unhealthy selection must never silently become a different model.
        primary.SelectedItem = primaryChoices.FirstOrDefault(choice => choice.Id == primaryId);
        blend.SelectedItem = blendChoices.FirstOrDefault(choice => choice.Id == blendId);
    }

    private ModelRecipe? SelectedRecipe(ComboBox primary, ComboBox blend) =>
        primary.SelectedItem is RecipeChoice { Id: not null } first && blend.SelectedItem is RecipeChoice second
            ? new ModelRecipe(first.Id, second.Id) : null;

    private void RecipeSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingRecipes) return;
        _refreshingRecipes = true;
        try
        {
            RefreshRecipeSide(LeftPrimaryCombo, LeftBlendCombo, "builtin:pbrify-v4", null);
            RefreshRecipeSide(RightPrimaryCombo, RightBlendCombo, "builtin:hdcube3", "builtin:texturedat2");
        }
        finally { _refreshingRecipes = false; }
        RefreshModelDetails();
    }

    private string? SelectedComparisonVariant()
    {
        if (ComparisonDetailCombo.SelectedItem is not ComboBoxItem detail ||
            ComparisonColorCombo.SelectedItem is not ComboBoxItem color ||
            !TryParseDetailChoice(detail.Tag, out var scale, out var doublePass)) return null;
        return BuildVariants.FromAppearance(
            color.Tag?.ToString()?.Equals("enhanced", StringComparison.OrdinalIgnoreCase) == true,
            scale, doublePass);
    }

    private void RefreshModelDetails()
    {
        if (CompareModelButton is null) return;
        var busy = _modelOperation is not null;
        var selected = InstalledModelsList.SelectedItem as CustomModelInfo;
        AddModelButton.IsEnabled = _modelsReady && !busy;
        RefreshModelsButton.IsEnabled = !busy;
        InstalledModelsList.IsEnabled = !busy;
        foreach (var combo in new[] { LeftPrimaryCombo, LeftBlendCombo, RightPrimaryCombo, RightBlendCombo })
            combo.IsEnabled = _modelsReady && !busy;
        ComparisonDetailCombo.IsEnabled = ComparisonColorCombo.IsEnabled = _modelsReady && !busy;
        CompareModelButton.IsEnabled = _modelsReady && !busy && _enhancementCancellation is null &&
            SelectedComparisonVariant() is not null && SelectedRecipe(LeftPrimaryCombo, LeftBlendCombo) is not null &&
            SelectedRecipe(RightPrimaryCombo, RightBlendCombo) is not null;
        RecheckModelButton.IsEnabled = _modelsReady && !busy && selected is { IsBuiltIn: false, Compatible: false };
        RemoveModelButton.IsEnabled = _modelsReady && !busy && selected is { IsBuiltIn: false };
        RefreshEnhanceRecipeState(_modelsReady && !busy && _enhancementCancellation is null);
        ModelStatusDetailText.Text = selected?.Compatible == false ? selected.StatusDetail : "";
        ModelStatusDetailText.Visibility = selected?.Compatible == false ? Visibility.Visible : Visibility.Collapsed;
        var leftBlendOpacity = (LeftBlendCombo.SelectedItem as RecipeChoice)?.Id is null ? 0.28 : 1.0;
        LeftBlendBranch.Opacity = leftBlendOpacity;
        var rightBlendOpacity = (RightBlendCombo.SelectedItem as RecipeChoice)?.Id is null ? 0.28 : 1.0;
        RightBlendBranch.Opacity = rightBlendOpacity;
    }

    /// <summary>Resolves the recipes for a new Enhance or Compare Samples run:
    /// Enhance runs the user's saved recipes. A Custom Model in use requires a healthy installed
    /// model; otherwise the run is blocked here with guidance. Nothing is switched, substituted or
    /// rewritten.</summary>
    private async Task<EnhanceRecipes?> ResolveEnhanceRecipesForRunAsync(CancellationToken token)
    {
        var saved = _pythonWorker.EngineSettings.ReadEnhanceRecipes();
        _enhanceRecipes = saved;
        ApplyEnhanceRecipes(saved);
        var recipes = _effectiveEnhanceRecipes;
        if (!recipes.UsesCustomModels) return recipes;
        const string title = "Enhance can’t start yet";
        IReadOnlyList<CustomModelInfo> models;
        try
        {
            models = await _modelService.ListAsync(token);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            RecordNonFatalError("enhance-recipes", error);
            FoundryMessageWindow.ShowMessage(this, title,
                "This Enhance recipe uses a Custom Model, but installed models could not be checked. Open Models to review them before enhancing.");
            return null;
        }
        if (recipes.ModelIds.Any(id => !id.StartsWith("builtin:", StringComparison.Ordinal) &&
                                       !models.Any(m => m.Id == id && m.Compatible)))
        {
            FoundryMessageWindow.ShowMessage(this, title,
                "A Custom Model in the Enhance recipe needs attention. Open Models to recheck it or choose another model before enhancing.");
            return null;
        }
        return recipes;
    }

    private async Task RunModelActionAsync(string activity, Func<CancellationToken, Task> action)
    {
        if (_modelOperation is not null || _isClosing) return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _modelOperation = cancellation;
        SetModelsActivity(activity);
        var navigation = new[] { GamesNav, ChooseNav, LookNav, EnhanceNav, OptionsNav };
        var enabled = navigation.Select(button => button.IsEnabled).ToArray();
        foreach (var button in navigation) button.IsEnabled = false;
        RefreshModelsAvailability();
        try { await action(cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { if (!_isClosing) ModelsActivityText.Text = "Cancelled. Refresh to see the current installed models."; }
        catch (Exception error)
        {
            RecordNonFatalError("custom-models", error);
            if (!_isClosing) ModelsActivityText.Text = error is CustomModelServiceException ? error.Message
                : "The model operation could not be completed. Try again; if it keeps failing, run the Texture Foundry installer again.";
        }
        finally
        {
            _modelOperation = null;
            if (!_isClosing)
            {
                for (var i = 0; i < navigation.Length; i++) navigation[i].IsEnabled = enabled[i];
                RefreshModelsAvailability();
            }
        }
    }

    private async void AddModelButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_modelsReady || _modelOperation is not null) return;
        var picker = new OpenFileDialog
        {
            Title = "Add a Custom Model", Filter = "Compatible model files (*.safetensors;*.pth)|*.safetensors;*.pth",
            CheckFileExists = true, Multiselect = false
        };
        if (picker.ShowDialog(this) != true) return;
        await RunModelActionAsync("Checking and importing the model…", async token =>
        {
            var model = await _modelService.ImportAsync(picker.FileName, token);
            await ReloadModelsAsync(model.Id, token);
            ModelsActivityText.Text = model.Duplicate ? "This model is already installed. Its validation has been refreshed." : "Model added.";
        });
    }

    private async void RefreshModelsButton_Click(object sender, RoutedEventArgs e) =>
        await RunModelActionAsync("Checking installed models…", async token =>
        {
            await ReloadModelsAsync(null, token);
            ModelsActivityText.Text = "";
        });

    private async void RecheckModelButton_Click(object sender, RoutedEventArgs e)
    {
        if (InstalledModelsList.SelectedItem is not CustomModelInfo { IsBuiltIn: false } selected) return;
        await RunModelActionAsync("Rechecking the model…", async token =>
        {
            try
            {
                await _modelService.RevalidateAsync(selected.Id, token);
                ModelsActivityText.Text = "Model rechecked.";
            }
            finally { if (!token.IsCancellationRequested) await ReloadModelsAsync(selected.Id, token); }
        });
    }

    private async void RemoveModelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_modelOperation is not null || InstalledModelsList.SelectedItem is not CustomModelInfo { IsBuiltIn: false } selected) return;
        // An assigned Custom Model is production configuration; the recipe is never rewritten here.
        if (_pythonWorker.EngineSettings.ReadEnhanceRecipes().RecipeUsing(selected.Id) is { } recipeName)
        {
            SetModelsActivity(EnhanceRecipes.RemovalBlockedMessage(recipeName), danger: true);
            return;
        }
        if (!FoundryMessageWindow.Confirm(this, "Remove Custom Model?", $"Remove ‘{selected.DisplayName}’ from installed Custom Models?", "Remove")) return;
        await RunModelActionAsync("Removing the model…", async token =>
        {
            await _modelService.RemoveAsync(selected.Id, token);
            await ReloadModelsAsync(null, token);
            ModelsActivityText.Text = "Model removed.";
        });
    }

    private async void CompareModelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_comparisonOpen || !_modelsReady || _enhancementCancellation is not null) return;
        var left = SelectedRecipe(LeftPrimaryCombo, LeftBlendCombo);
        var right = SelectedRecipe(RightPrimaryCombo, RightBlendCombo);
        var selectedVariant = SelectedComparisonVariant();
        if (left is null || right is null || selectedVariant is null) return;
        await RunModelActionAsync("", async token =>
        {
            await ReloadModelsAsync(null, token);
            var ids = new[] { left.Primary, left.BlendWith, right.Primary, right.BlendWith }.Where(id => id is not null);
            if (ids.Any(id => !_modelLibrary.Any(m => m.Id == id && m.Compatible)))
                throw new CustomModelServiceException("A selected model needs attention. Refresh or recheck it before comparing.");
            var leftLabel = left.Label(_modelLibrary);
            var rightLabel = right.Label(_modelLibrary);
            var samples = CustomModelComparison.LoadSamples(_projectRoot);
            var sources = _library.CustomModelSampleSources(samples.Select(s => s.Path));
            if (sources.Count == 0)
                throw new CustomModelServiceException("The comparison set needs game files that are not available in an enabled Library.");
            var location = _library.Locations().Single(l => l.Id == sources[0].LocationId);
            _comparisonOpen = true;
            var preparing = new ComparisonProgressWindow { Owner = this };
            preparing.CancelRequested += (_, _) => _modelOperation?.Cancel();
            try
            {
                preparing.Show();
                IsEnabled = false;
                await using var workspace = await Task.Run(() => AppearancePreviewWorkspace.Create(_library.Root, location.GameRoot), token);
                var report = await CustomModelComparison.PrepareAsync(_pythonWorker, workspace, sources, samples, left, right,
                    new Progress<string>(text => preparing.SetStatus(text)), token, selectedVariant);
                var review = new ReviewWindow([new ProjectReviewSource("Model comparison", report)], BuildVariants.Standard2X,
                    chooseAppearance: false, comparisonOnly: true) { Owner = this };
                review.ConfigureModelRecipeComparison(leftLabel, rightLabel, selectedVariant);
                preparing.CompleteAndClose();
                IsEnabled = true;
                review.ShowDialog();
                ModelsActivityText.Text = "";
            }
            finally
            {
                preparing.CompleteAndClose();
                IsEnabled = true;
                _comparisonOpen = false;
            }
        });
    }
}
