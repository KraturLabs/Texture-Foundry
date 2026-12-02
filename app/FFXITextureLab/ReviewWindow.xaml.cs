using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FFXITextureLab.Core;

namespace FFXITextureLab;

public partial class ReviewWindow : Window
{
    private readonly ObservableCollection<ReviewListItem> _visible = [];
    private readonly List<ReviewListItem> _all = [];
    private readonly List<ReviewListItem> _complete = [];
    private readonly ReviewDecisionStore _decisionStore = new();
    private readonly SurfaceClassificationStore? _surfaceClassificationStore;
    private readonly PackProject? _classificationProject;
    private readonly string? _decisionsPath;
    private readonly bool _spotCheckOnly;
    private readonly bool _classificationMode;
    private readonly bool _appearanceSelectionMode;
    private readonly bool _comparisonOnlyMode;
    private readonly string _countSuffix;
    private SurfaceClassificationCorpus? _classificationCorpus;
    private double _wipeFraction = 0.5;
    private double _zoomFactor = 1;
    private bool _isDraggingWipe;
    private string? _leftRecipeLabel;
    private string? _rightRecipeLabel;

    public void ConfigureModelRecipeComparison(string leftLabel, string rightLabel, string selectedVariant)
    {
        if (!_comparisonOnlyMode || _all.Any(item => string.IsNullOrWhiteSpace(item.Texture.LeftRecipePreview) ||
                                                     string.IsNullOrWhiteSpace(item.Texture.RightRecipePreview)))
            throw new InvalidDataException("The model comparison is incomplete.");
        _leftRecipeLabel = leftLabel;
        _rightRecipeLabel = rightLabel;
        HeroLeadText.Text = $"{leftLabel} versus {rightLabel} · {BuildVariants.FriendlyName(selectedVariant)} · 18 diagnostic samples";
        ComparisonToolbarEyebrowText.Text = "MODEL COMPARISON";
        ComparisonComboBox.Visibility = Visibility.Collapsed;
        ColorToolbarEyebrowText.Visibility = Visibility.Collapsed;
        ColorPopCheckBox.Visibility = Visibility.Collapsed;
        LeftLabelText.Foreground = (Brush)FindResource("TealBrush");
        RightLabelText.Foreground = (Brush)FindResource("GoldBrush");
        FormatLimitNoticeBorder.Visibility = Visibility.Collapsed;
        RefreshViewer();
    }

    public ReviewWindow(string reviewReportPath, string decisionsPath)
        : this([new ProjectReviewSource(string.Empty, reviewReportPath, decisionsPath)], false, BuildVariants.Standard2X, null, null, false, false)
    {
    }

    public ReviewWindow(IReadOnlyList<ProjectReviewSource> sources, string initialVariant)
        : this(sources, true, initialVariant, null, null, false, false)
    {
    }

    public ReviewWindow(IReadOnlyList<ProjectReviewSource> sources, string initialVariant, bool chooseAppearance)
        : this(sources, true, initialVariant, null, null, chooseAppearance, false)
    {
    }

    public ReviewWindow(
        IReadOnlyList<ProjectReviewSource> sources,
        string initialVariant,
        bool chooseAppearance,
        bool comparisonOnly)
        : this(sources, true, initialVariant, null, null, chooseAppearance, comparisonOnly)
    {
    }

    public ReviewWindow(
        PackProject project,
        IReadOnlyList<ProjectReviewSource> sources,
        string initialVariant,
        SurfaceClassificationStore surfaceClassificationStore)
        : this(sources, true, initialVariant, project, surfaceClassificationStore, false, false)
    {
    }

    private ReviewWindow(
        IReadOnlyList<ProjectReviewSource> sources,
        bool spotCheckOnly,
        string initialVariant,
        PackProject? classificationProject,
        SurfaceClassificationStore? surfaceClassificationStore,
        bool appearanceSelectionMode,
        bool comparisonOnlyMode)
    {
        InitializeComponent();
        MaxWidth = Math.Max(MinWidth, SystemParameters.WorkArea.Width * 0.96);
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height * 0.96);
        Width = Math.Min(Width, MaxWidth);
        Height = Math.Min(Height, MaxHeight);
        if (sources.Count == 0)
        {
            throw new InvalidDataException("The project has no enhanced DATs to spot-check.");
        }
        _spotCheckOnly = spotCheckOnly;
        _appearanceSelectionMode = appearanceSelectionMode;
        _comparisonOnlyMode = comparisonOnlyMode;
        _classificationProject = classificationProject;
        _surfaceClassificationStore = surfaceClassificationStore;
        _classificationMode = classificationProject is not null && surfaceClassificationStore is not null;
        _classificationCorpus = _classificationMode
            ? surfaceClassificationStore!.Load(classificationProject!)
            : null;
        _decisionsPath = spotCheckOnly ? null : Path.GetFullPath(sources[0].DecisionsPath!);
        var loaded = new List<ReviewListItem>();
        foreach (var source in sources)
        {
            var report = JsonSerializer.Deserialize<ReviewReport>(
                File.ReadAllText(source.ReviewReportPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidDataException($"The review report is empty: {source.ReviewReportPath}");
            var prior = source.DecisionsPath is null
                ? new Dictionary<int, bool>()
                : _decisionStore.LoadChoices(source.DecisionsPath);
            var sourceMetadata = LoadSourceMetadata(source.ReviewReportPath);
            var preferredBlocks = source.PreferredBlockIndices
                .Select((blockIndex, order) => (blockIndex, order))
                .ToDictionary(row => row.blockIndex, row => row.order);
            var classificationEntry = _classificationMode && source.EntryId is not null
                ? classificationProject!.Entries.SingleOrDefault(entry =>
                    entry.EntryId.Equals(source.EntryId, StringComparison.Ordinal))
                : null;
            loaded.AddRange(report.Textures
                .OrderBy(texture => texture.BlockIndex)
                .Select(texture => new ReviewListItem(
                    texture,
                    source.DisplayName,
                    source.ReviewReportPath,
                    source.DecisionsPath,
                    prior.TryGetValue(texture.BlockIndex, out var included) ? included : true,
                    !spotCheckOnly,
                    SupportsFourX(texture, sourceMetadata),
                    SupportsThreeX(texture, sourceMetadata),
                    source.EntryId,
                    source.Priority,
                    preferredBlocks.TryGetValue(texture.BlockIndex, out var preferredOrder)
                        ? preferredOrder
                        : null,
                    classificationEntry is null
                        ? null
                        : surfaceClassificationStore!.Find(
                            _classificationCorpus!, classificationEntry, texture.BlockIndex),
                    _classificationMode,
                    report.SelectedVariant,
                    comparisonOnlyMode)));
        }
        if (loaded.Count == 0)
        {
            throw new InvalidDataException("The enhanced project contains no textures to spot-check.");
        }
        _complete = loaded;
        _all = _classificationMode || loaded.All(item => !string.IsNullOrWhiteSpace(item.Texture.LeftRecipePreview))
            ? loaded : spotCheckOnly ? RepresentativeSample(loaded, 24) : loaded;
        _countSuffix = comparisonOnlyMode
            ? " diagnostic samples"
            : spotCheckOnly && !_classificationMode
            ? $" representative samples • {sources.Count} DAT{(sources.Count == 1 ? "" : "s")}"
            : " textures";
        ApprovalControlsPanel.Visibility = !spotCheckOnly && !_classificationMode ? Visibility.Visible : Visibility.Collapsed;
        SpotCheckControlsPanel.Visibility = spotCheckOnly && !_classificationMode ? Visibility.Visible : Visibility.Collapsed;
        SurfaceClassificationPanel.Visibility = _classificationMode ? Visibility.Visible : Visibility.Collapsed;
        var limitedCount = _all.Count(item => item.IsFourXLimited);
        var threeXFallbackCount = _all.Count(item => item.IsFourXLimited && item.SupportsThreeX);
        var lowerFallbackCount = limitedCount - threeXFallbackCount;
        FormatLimitNoticeBorder.Visibility = spotCheckOnly && !_classificationMode && limitedCount > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        FormatLimitNoticeText.Text = lowerFallbackCount == 0
            ? $"FORMAT LIMIT • {threeXFallbackCount} sampled texture{(threeXFallbackCount == 1 ? "" : "s")} cannot fit 4x and will use 3x."
            : $"FORMAT LIMIT • {threeXFallbackCount} sampled texture{(threeXFallbackCount == 1 ? "" : "s")} will use 3x; " +
              $"{lowerFallbackCount} must use the next lower scale that safely fits.";
        Title = _classificationMode
            ? "Surface classification — Texture Foundry"
            : spotCheckOnly ? "Project spot-check — Texture Foundry" : Title;
        if (_appearanceSelectionMode)
        {
            Title = "Choose full-run appearance — Texture Foundry";
            SpotCheckHelpText.Text = "Compare the samples, then display the scale and color option you want for the full run.";
            KeepOriginalButton.Visibility = Visibility.Collapsed;
            ReviewChoiceStatusText.Visibility = Visibility.Collapsed;
            DoneSpotCheckButton.Content = "Use displayed appearance";
        }
        var initialScale = BuildVariants.TryRequestedScale(initialVariant, out var scale)
            ? scale
            : BuildVariants.DefaultScale;
        SelectComparison(ReviewComparison.InitialKey(
            initialScale,
            threeXAvailable: _all.Any(item => item.HasThreeX),
            fourXAvailable: _all.Any(item => !item.IsFourXLimited)));
        ColorPopCheckBox.IsChecked = BuildVariants.IsEnhancedColor(initialVariant);
        var selectedVariants = loaded.Select(item => item.SelectedVariant)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (selectedVariants.Length == 1 && loaded.All(item => !string.IsNullOrWhiteSpace(item.SelectedVariant)))
        {
            ColorPopCheckBox.IsChecked = BuildVariants.IsEnhancedColor(selectedVariants[0]!);
            ColorPopCheckBox.IsEnabled = false;
            FormatLimitNoticeBorder.Visibility = Visibility.Collapsed;
            Title = "Selected appearance spot-check — Texture Foundry";
        }
        if (_comparisonOnlyMode)
        {
            ConfigureComparisonOnlyPresentation();
        }
        TextureList.ItemsSource = _visible;
        ApplyFilter();
        TextureList.SelectedIndex = 0;
        Loaded += (_, _) => RefreshViewer();
    }

    public event EventHandler<ReviewApprovalEventArgs>? ApprovalSaved;

    public string? SelectedAppearanceVariant { get; private set; }

    private void ConfigureComparisonOnlyPresentation()
    {
        Title = "Compare Samples — Texture Foundry";
        NativeWindowTheme.SetUsePrimaryCaption(this, true);
        ComparisonUtilityHeader.Visibility = Visibility.Visible;
        HeroEyebrowText.Visibility = Visibility.Collapsed;
        ReviewHeroTitleText.Visibility = Visibility.Collapsed;
        ComparisonHeroTitleText.Visibility = Visibility.Visible;
        HeroLeadText.Text = "Compare representative textures at each scale and color option before choosing.";

        TextureIndexEyebrowText.Text = "SAMPLES";
        TextureIndexTitleText.Text = "Representative textures";
        CurrentTextureEyebrowText.Text = "SELECTED SAMPLE";
        ComparisonToolbarEyebrowText.Text = "SCALE COMPARISON";
        ZoomToolbarEyebrowText.Text = "ZOOM";
        ColorToolbarEyebrowText.Visibility = Visibility.Visible;
        ColorPopCheckBox.Margin = new Thickness(0);

        TextureList.ItemContainerStyle = (Style)FindResource("ComparisonReviewTextureItem");
        SpotCheckControlsPanel.Visibility = Visibility.Collapsed;

        var teal = (Brush)FindResource("TealBrush");
        TextureIndexHeaderBorder.BorderBrush = teal;
        TextureIndexEyebrowText.Foreground = (Brush)FindResource("InkMutedTextBrush");
        ComparisonToolbarBorder.BorderBrush = (Brush)FindResource("TealLineBrush");
        ComparisonToolbarBorder.BorderThickness = new Thickness(1, 1, 1, 3);
        ViewerBorder.BorderBrush = teal;
    }

    private static List<ReviewListItem> RepresentativeSample(List<ReviewListItem> items, int limit)
    {
        var selected = ReviewCuration.SelectTextures(items.Select(item => new ReviewTextureCandidate(
            item.SourceName,
            item.SourcePriority,
            item.Texture.BlockIndex,
            item.PreferredOrder,
            item.Texture.SourceWidth,
            item.Texture.SourceHeight,
            item.Texture.TextureName,
            !item.IsFourXLimited,
            item.SupportsThreeX)), limit);
        var byKey = items.ToDictionary(
            item => (item.SourceName.ToUpperInvariant(), item.Texture.BlockIndex));
        return selected.Select(candidate => byKey[(candidate.SourceKey.ToUpperInvariant(), candidate.BlockIndex)])
            .ToList();
    }

    private void ApplyFilter()
    {
        if (_all is null)
        {
            return;
        }

        var selectedKey = TextureList.SelectedItem is ReviewListItem selected
            ? (selected.SourceName, selected.Texture.BlockIndex)
            : ((string, int)?)null;
        _visible.Clear();
        foreach (var item in _all)
        {
            _visible.Add(item);
        }
        TextureCountText.Text = _classificationMode
            ? $"{_all.Count(item => item.Classification is not null)} of {_all.Count} labeled"
            : _spotCheckOnly
            ? $"{_all.Count}{_countSuffix}"
            : $"{_all.Count(item => item.Included)} of {_all.Count} included";
        TextureList.SelectedItem = _visible.FirstOrDefault(item => selectedKey is not null &&
                item.SourceName == selectedKey.Value.Item1 &&
                item.Texture.BlockIndex == selectedKey.Value.Item2)
            ?? _visible.FirstOrDefault();
    }

    private void TextureList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RefreshViewer();
        RefreshSpotCheckChoiceControls();
        RefreshSurfaceClassificationControls();
    }

    private void RefreshSurfaceClassificationControls()
    {
        if (!_classificationMode || TextureList.SelectedItem is not ReviewListItem selected)
        {
            return;
        }
        SurfaceNoteTextBox.Text = selected.Classification?.Note ?? string.Empty;
        SurfaceClassificationStatusText.Text = selected.Classification is null
            ? "Not labeled yet. Choosing a label saves it and moves to the next unlabeled texture."
            : $"Current label: {FriendlySurfaceClass(selected.Classification.Classification)}. Choose again to change it.";
    }

    private void ClassifySurfaceButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_classificationMode || sender is not Button { Tag: string tag } ||
            !Enum.TryParse<SurfaceClass>(tag, out var classification) ||
            TextureList.SelectedItem is not ReviewListItem selected ||
            selected.EntryId is null || _classificationProject is null ||
            _surfaceClassificationStore is null)
        {
            return;
        }
        try
        {
            var entry = _classificationProject.Entries.Single(item =>
                item.EntryId.Equals(selected.EntryId, StringComparison.Ordinal));
            _classificationCorpus = _surfaceClassificationStore.Set(
                _classificationProject,
                entry,
                selected.Texture.BlockIndex,
                selected.Texture.TextureName,
                classification,
                SurfaceNoteTextBox.Text);
            selected.Classification = _surfaceClassificationStore.Find(
                _classificationCorpus, entry, selected.Texture.BlockIndex);
            TextureList.Items.Refresh();
            ApplyFilter();
            var currentIndex = _visible.IndexOf(selected);
            TextureList.SelectedItem = _visible
                .Skip(Math.Max(0, currentIndex + 1))
                .Concat(_visible.Take(Math.Max(0, currentIndex + 1)))
                .FirstOrDefault(item => item.Classification is null)
                ?? selected;
            RefreshSurfaceClassificationControls();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException)
        {
            SurfaceClassificationStatusText.Text = $"Could not save this label: {error.Message}";
        }
    }

    private void DisplayOptionChanged(object sender, RoutedEventArgs e) => RefreshViewer();

    private void ZoomComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ZoomComboBox.SelectedItem is ComboBoxItem { Tag: string zoom } &&
            double.TryParse(zoom, out var factor))
        {
            _zoomFactor = Math.Clamp(factor, 1, 8);
            UpdateTextureSurfaceSize();
        }
    }

    private void RefreshViewer()
    {
        if (TextureList.SelectedItem is not ReviewListItem selected || !IsLoaded)
        {
            return;
        }

        var texture = selected.Texture;
        if (_leftRecipeLabel is not null)
        {
            var baseline = LoadBitmap(texture.LeftRecipePreview);
            var custom = LoadBitmap(texture.RightRecipePreview);
            LeftSingleImage.Source = baseline;
            RightSingleImage.Source = custom;
            FillTiles(LeftTileGrid, baseline);
            FillTiles(RightTileGrid, custom);
            var tiledModels = TiledCheckBox.IsChecked == true;
            LeftSingleImage.Visibility = RightSingleImage.Visibility = tiledModels ? Visibility.Collapsed : Visibility.Visible;
            LeftTileGrid.Visibility = RightTileGrid.Visibility = tiledModels ? Visibility.Visible : Visibility.Collapsed;
            LeftLabelText.Text = _leftRecipeLabel;
            RightLabelText.Text = _rightRecipeLabel;
            TextureTitleText.Text = selected.DisplayName;
            TextureDetailText.Text = $"{selected.CategoryLabel} · {_leftRecipeLabel} vs {_rightRecipeLabel} · Drag across the image to compare";
            TextureLimitWarningText.Visibility = Visibility.Collapsed;
            UpdateTextureSurfaceSize();
            return;
        }
        if (!string.IsNullOrWhiteSpace(selected.SelectedVariant))
        {
            var requestedScale = BuildVariants.TryRequestedScale(selected.SelectedVariant, out var requested)
                ? requested
                : BuildVariants.DefaultScale;
            var displayScale = Math.Clamp(texture.MaterializedScale ?? requestedScale, 2, 4);
            OriginalVs2xItem.Visibility = displayScale == 2 ? Visibility.Visible : Visibility.Collapsed;
            OriginalVs3xItem.Visibility = displayScale == 3 ? Visibility.Visible : Visibility.Collapsed;
            var selectedSinglePassFourX = displayScale == 4 && BuildVariants.IsSinglePassFourX(selected.SelectedVariant);
            OriginalVs4xSinglePassItem.Visibility = selectedSinglePassFourX ? Visibility.Visible : Visibility.Collapsed;
            OriginalVs4xItem.Visibility = displayScale == 4 && !selectedSinglePassFourX
                ? Visibility.Visible
                : Visibility.Collapsed;
            FourXVsFourXDoublePassItem.Visibility = Visibility.Collapsed;
            TwoXVs3xItem.Visibility = Visibility.Collapsed;
            TwoXVs4xItem.Visibility = Visibility.Collapsed;
            ThreeXVs4xItem.Visibility = Visibility.Collapsed;
            TextureLimitWarningText.Visibility = texture.ActualScale is int actual && actual != requestedScale
                ? Visibility.Visible
                : Visibility.Collapsed;
            if (TextureLimitWarningText.Visibility == Visibility.Visible)
            {
                TextureLimitWarningText.Text =
                    $"FORMAT FALLBACK — this texture's final output uses {texture.ActualScale}x instead of {requestedScale}x.";
            }
            var selectedKey = selectedSinglePassFourX
                ? ReviewComparison.OriginalVs4XSinglePass
                : $"original-{displayScale}x";
            if (!CurrentComparisonKey().Equals(selectedKey, StringComparison.Ordinal))
            {
                SelectComparison(selectedKey);
                return;
            }
            var enhanced = BuildVariants.IsEnhancedColor(selected.SelectedVariant);
            var selectedDescription = ReviewComparison.Describe(selectedKey, enhanced);
            var selectedLeft = LoadOpaqueBitmap(texture.OriginalPreview);
            var selectedRight = LoadOpaqueBitmap(texture.SelectedPreview);
            LeftSingleImage.Source = selectedLeft;
            RightSingleImage.Source = selectedRight;
            FillTiles(LeftTileGrid, selectedLeft);
            FillTiles(RightTileGrid, selectedRight);
            var selectedTiled = TiledCheckBox.IsChecked == true;
            LeftSingleImage.Visibility = selectedTiled ? Visibility.Collapsed : Visibility.Visible;
            RightSingleImage.Visibility = selectedTiled ? Visibility.Collapsed : Visibility.Visible;
            LeftTileGrid.Visibility = selectedTiled ? Visibility.Visible : Visibility.Collapsed;
            RightTileGrid.Visibility = selectedTiled ? Visibility.Visible : Visibility.Collapsed;
            LeftLabelText.Text = selectedDescription.LeftLabel;
            RightLabelText.Text = selectedDescription.RightLabel;
            TextureTitleText.Text = selected.DisplayName;
            TextureDetailText.Text =
                $"{selected.BlockLabel}  •  {selectedDescription.LeftLabel} {selectedLeft.PixelWidth}×{selectedLeft.PixelHeight}  →  " +
                $"{selectedDescription.RightLabel} {selectedRight.PixelWidth}×{selectedRight.PixelHeight}  •  chosen full-run output";
            UpdateTextureSurfaceSize();
            return;
        }
        var ordinaryFourXAvailable = !selected.IsFourXLimited && selected.HasOrdinaryFourX;
        var doublePassFourXAvailable = !selected.IsFourXLimited && selected.HasDoublePassFourX;
        OriginalVs3xItem.Visibility = selected.HasThreeX ? Visibility.Visible : Visibility.Collapsed;
        TwoXVs3xItem.Visibility = selected.HasThreeX ? Visibility.Visible : Visibility.Collapsed;
        OriginalVs4xSinglePassItem.Visibility = ordinaryFourXAvailable
            ? Visibility.Visible
            : Visibility.Collapsed;
        OriginalVs4xItem.Visibility = Visibility.Collapsed;
        FourXVsFourXDoublePassItem.Visibility = Visibility.Collapsed;
        TwoXVs4xItem.Visibility = Visibility.Collapsed;
        ThreeXVs4xItem.Visibility = Visibility.Collapsed;
        if (_appearanceSelectionMode && !_comparisonOnlyMode)
        {
            TwoXVs3xItem.Visibility = Visibility.Collapsed;
            TwoXVs4xItem.Visibility = Visibility.Collapsed;
            ThreeXVs4xItem.Visibility = Visibility.Collapsed;
            OriginalVs4xSinglePassItem.Visibility = Visibility.Collapsed;
            FourXVsFourXDoublePassItem.Visibility = Visibility.Collapsed;
        }
        TextureLimitWarningText.Text = selected.IsFourXLimited && selected.SupportsThreeX
            ? "4X DOES NOT FIT — This texture will use the 3x version instead."
            : selected.IsFourXLimited
            ? "LOWER-SCALE FALLBACK — Neither 4x nor 3x fits; this texture will use the largest scale that safely fits."
            : selected.IsThreeXLimited
                ? "CANNOT FIT 3X — A 3x block cannot fit in FFXI's DAT format."
                : TextureLimitWarningText.Text;
        TextureLimitWarningText.Visibility = selected.IsFourXLimited || selected.IsThreeXLimited
            ? Visibility.Visible
            : Visibility.Collapsed;
        var currentKey = CurrentComparisonKey();
        if (!ReviewComparison.IsVisible(
                currentKey,
                selected.HasThreeX,
                ordinaryFourXAvailable,
                doublePassFourXAvailable))
        {
            SelectComparison(ReviewComparison.InitialKey(
                selected.HasThreeX ? 3 : 2,
                selected.HasThreeX,
                !selected.IsFourXLimited));
            return;
        }
        var colorPop = ColorPopCheckBox.IsChecked == true;
        var described = ReviewComparison.Describe(currentKey, colorPop);
        var leftPath = ReviewComparison.PreviewPath(texture, colorPop, described.LeftPreview);
        var rightPath = ReviewComparison.PreviewPath(texture, colorPop, described.RightPreview);
        var leftLabel = described.LeftLabel;
        var rightLabel = described.RightLabel;

        var left = LoadBitmap(leftPath);
        var right = LoadBitmap(rightPath);
        LeftSingleImage.Source = left;
        RightSingleImage.Source = right;
        FillTiles(LeftTileGrid, left);
        FillTiles(RightTileGrid, right);
        var tiled = TiledCheckBox.IsChecked == true;
        LeftSingleImage.Visibility = tiled ? Visibility.Collapsed : Visibility.Visible;
        RightSingleImage.Visibility = tiled ? Visibility.Collapsed : Visibility.Visible;
        LeftTileGrid.Visibility = tiled ? Visibility.Visible : Visibility.Collapsed;
        RightTileGrid.Visibility = tiled ? Visibility.Visible : Visibility.Collapsed;
        LeftLabelText.Text = leftLabel;
        RightLabelText.Text = rightLabel;
        TextureTitleText.Text = selected.DisplayName;
        if (_comparisonOnlyMode)
        {
            var category = string.IsNullOrWhiteSpace(selected.CategoryLabel)
                ? string.Empty
                : $"{selected.CategoryLabel}  ·  ";
            TextureDetailText.Text =
                $"{category}{leftLabel} vs {rightLabel}  ·  Drag across the image to compare";
            UpdateTextureSurfaceSize();
            return;
        }
        var policyDetail = string.IsNullOrWhiteSpace(selected.PolicyProvenanceLabel)
            ? string.Empty
            : $"  •  {selected.PolicyProvenanceLabel}";
        TextureDetailText.Text =
            $"{selected.BlockLabel}{policyDetail}  •  {leftLabel} {left.PixelWidth}×{left.PixelHeight}  →  " +
            $"{rightLabel} {right.PixelWidth}×{right.PixelHeight}  •  drag directly on the texture to compare";
        UpdateTextureSurfaceSize();
    }

    private static BitmapImage LoadBitmap(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            throw new FileNotFoundException("A review image is missing.", path);
        }

        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.UriSource = new Uri(Path.GetFullPath(path));
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static BitmapSource LoadOpaqueBitmap(string path)
    {
        var source = LoadBitmap(path);
        var opaque = new FormatConvertedBitmap(source, PixelFormats.Bgr32, null, 0);
        opaque.Freeze();
        return opaque;
    }

    private static void FillTiles(Panel panel, ImageSource source)
    {
        panel.Children.Clear();
        for (var index = 0; index < 9; index++)
        {
            var image = new Image
            {
                Source = source,
                Stretch = Stretch.Fill,
            };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            panel.Children.Add(image);
        }
    }

    private void ViewerBorder_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTextureSurfaceSize();

    private void TextureSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingWipe = true;
        TextureSurface.CaptureMouse();
        SetWipeFromPoint(e.GetPosition(TextureSurface));
        e.Handled = true;
    }

    private void TextureSurface_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingWipe || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        SetWipeFromPoint(e.GetPosition(TextureSurface));
        e.Handled = true;
    }

    private void TextureSurface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingWipe)
        {
            return;
        }

        SetWipeFromPoint(e.GetPosition(TextureSurface));
        _isDraggingWipe = false;
        TextureSurface.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void TextureSurface_LostMouseCapture(object sender, MouseEventArgs e) => _isDraggingWipe = false;

    private void SetWipeFromPoint(Point point)
    {
        var surfaceWidth = TextureSurface.ActualWidth;
        if (surfaceWidth <= 0)
        {
            return;
        }

        _wipeFraction = Math.Clamp(point.X / surfaceWidth, 0, 1);
        UpdateWipe();
    }

    private void UpdateTextureSurfaceSize()
    {
        if (ViewerGrid is null ||
            LeftSingleImage?.Source is not BitmapSource source ||
            ViewerGrid.ActualWidth <= 0 || ViewerGrid.ActualHeight <= 0)
        {
            return;
        }

        var fitScale = Math.Min(
            ViewerGrid.ActualWidth / source.PixelWidth,
            ViewerGrid.ActualHeight / source.PixelHeight);
        TextureSurface.Width = source.PixelWidth * fitScale * _zoomFactor;
        TextureSurface.Height = source.PixelHeight * fitScale * _zoomFactor;
        var scalingMode = _zoomFactor > 1
            ? BitmapScalingMode.NearestNeighbor
            : BitmapScalingMode.HighQuality;
        RenderOptions.SetBitmapScalingMode(LeftSingleImage, scalingMode);
        RenderOptions.SetBitmapScalingMode(RightSingleImage, scalingMode);
        SetTileScalingMode(LeftTileGrid, scalingMode);
        SetTileScalingMode(RightTileGrid, scalingMode);
        UpdateWipe();
    }

    private static void SetTileScalingMode(Panel panel, BitmapScalingMode scalingMode)
    {
        foreach (var image in panel.Children.OfType<Image>())
        {
            RenderOptions.SetBitmapScalingMode(image, scalingMode);
        }
    }

    private void UpdateWipe()
    {
        if (TextureSurface is null || OriginalClipHost is null)
        {
            return;
        }

        var surfaceWidth = TextureSurface.Width;
        var surfaceHeight = TextureSurface.Height;
        if (!double.IsFinite(surfaceWidth) || !double.IsFinite(surfaceHeight) ||
            surfaceWidth <= 0 || surfaceHeight <= 0)
        {
            return;
        }

        var dividerX = surfaceWidth * _wipeFraction;
        OriginalClipHost.Width = dividerX;
        OriginalClipHost.Height = surfaceHeight;
        WipeLine.Margin = new Thickness(
            Math.Clamp(dividerX - (WipeLine.Width / 2), 0, Math.Max(0, surfaceWidth - WipeLine.Width)),
            0,
            0,
            0);
    }

    private void IncludeAllButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _all)
        {
            item.Included = true;
        }
        TextureList.Items.Refresh();
        ApplyFilter();
    }

    private void KeepOriginalButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_spotCheckOnly || TextureList.SelectedItem is not ReviewListItem selected ||
            selected.DecisionsPath is null)
        {
            return;
        }
        try
        {
            var include = !selected.Included;
            _decisionStore.SetIncluded(
                selected.ReviewReportPath,
                selected.DecisionsPath,
                selected.Texture.BlockIndex,
                include);
            foreach (var item in _complete.Where(item =>
                         item.DecisionsPath == selected.DecisionsPath &&
                         item.Texture.BlockIndex == selected.Texture.BlockIndex))
            {
                item.Included = include;
            }
            TextureList.Items.Refresh();
            ReviewChoiceStatusText.Text = include
                ? "This texture will use the selected enhancement."
                : "Saved: this texture will remain original in the finished pack.";
            RefreshSpotCheckChoiceControls(preserveStatus: true);
        }
        catch (Exception error)
        {
            ReviewChoiceStatusText.Text = error.Message;
        }
    }

    private void RefreshSpotCheckChoiceControls(bool preserveStatus = false)
    {
        if (!_spotCheckOnly || KeepOriginalButton is null)
        {
            return;
        }
        if (TextureList.SelectedItem is not ReviewListItem selected || selected.DecisionsPath is null)
        {
            KeepOriginalButton.IsEnabled = false;
            if (!preserveStatus)
            {
                ReviewChoiceStatusText.Text = string.Empty;
            }
            return;
        }
        KeepOriginalButton.IsEnabled = true;
        KeepOriginalButton.Content = selected.Included
            ? "Keep original for this texture"
            : "Use enhanced version instead";
        if (!preserveStatus)
        {
            ReviewChoiceStatusText.Text = selected.Included
                ? string.Empty
                : "This texture is marked to remain original.";
        }
    }

    private void SaveApprovalButton_Click(object sender, RoutedEventArgs e)
    {
        var includedCount = _all.Count(item => item.Included);
        if (_decisionsPath is null)
        {
            return;
        }
        if (includedCount == 0)
        {
            DecisionStatusText.Text = "Keep at least one texture, or close Review without advancing to Build.";
            return;
        }

        var decision = new
        {
            schema_version = 1,
            approved_at_utc = DateTimeOffset.UtcNow,
            included_texture_count = includedCount,
            excluded_texture_count = _all.Count - includedCount,
            textures = _all.Select(item => new
            {
                block_index = item.Texture.BlockIndex,
                texture_name = item.Texture.TextureName,
                included = item.Included,
            }),
        };
        AtomicJsonFile.Write(
            _decisionsPath,
            decision,
            new JsonSerializerOptions { WriteIndented = true });
        DecisionStatusText.Text = $"Saved {includedCount} included textures.";
        ApprovalSaved?.Invoke(this, new ReviewApprovalEventArgs(_decisionsPath, includedCount, _all.Count - includedCount));
        DialogResult = true;
    }

    private void CloseSpotCheckButton_Click(object sender, RoutedEventArgs e)
    {
        if (_appearanceSelectionMode)
        {
            var enhanced = ColorPopCheckBox.IsChecked == true;
            var described = ReviewComparison.Describe(CurrentComparisonKey(), enhanced);
            SelectedAppearanceVariant = BuildVariants.FromAppearance(enhanced, described.RightScale);
        }
        DialogResult = true;
    }

    private string CurrentComparisonKey() =>
        ComparisonComboBox.SelectedItem is ComboBoxItem item && item.Tag is string key
            ? key
            : ReviewComparison.OriginalVs2X;

    private void SelectComparison(string key)
    {
        foreach (var item in ComparisonComboBox.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is string tag && tag == key)
            {
                ComparisonComboBox.SelectedItem = item;
                return;
            }
        }

        ComparisonComboBox.SelectedIndex = 0;
    }

    private static bool SupportsFourX(
        ReviewTexture texture,
        IReadOnlyDictionary<int, ReviewSourceTexture> sourceMetadata) =>
        SupportsScale(texture, sourceMetadata, 4, texture.FourXSupported);

    private static bool SupportsThreeX(
        ReviewTexture texture,
        IReadOnlyDictionary<int, ReviewSourceTexture> sourceMetadata) =>
        SupportsScale(texture, sourceMetadata, 3, texture.ThreeXSupported);

    private static bool SupportsScale(
        ReviewTexture texture,
        IReadOnlyDictionary<int, ReviewSourceTexture> sourceMetadata,
        int scale,
        bool? recorded)
    {
        if (recorded is not null)
        {
            return recorded.Value;
        }
        if (texture.SourceWidth > 0 && texture.SourceHeight > 0 && !string.IsNullOrWhiteSpace(texture.TextureFormat))
        {
            return TextureBuildLimits.SupportsScale(
                texture.SourceWidth, texture.SourceHeight, texture.TextureFormat, scale);
        }
        return !sourceMetadata.TryGetValue(texture.BlockIndex, out var source) ||
               TextureBuildLimits.SupportsScale(source.Width, source.Height, source.TextureFormat, scale);
    }

    private static bool HasPreparedThreeX(ReviewTexture texture) =>
        !string.IsNullOrWhiteSpace(texture.PaletteLocked3xPreview) &&
        !string.IsNullOrWhiteSpace(texture.ColorPop3xPreview);

    private static bool HasPreparedFourX(string standardPath, string enhancedPath) =>
        !string.IsNullOrWhiteSpace(standardPath) &&
        !string.IsNullOrWhiteSpace(enhancedPath) &&
        File.Exists(standardPath) &&
        File.Exists(enhancedPath);

    private static Dictionary<int, ReviewSourceTexture> LoadSourceMetadata(string reviewReportPath)
    {
        try
        {
            var reviewDirectory = Path.GetDirectoryName(Path.GetFullPath(reviewReportPath))!;
            var manifestPath = Path.GetFullPath(Path.Combine(
                reviewDirectory,
                "..",
                "..",
                "extracted",
                "manifest.json"));
            if (!File.Exists(manifestPath))
            {
                return [];
            }
            var manifest = JsonSerializer.Deserialize<ReviewSourceManifest>(
                File.ReadAllText(manifestPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return manifest?.Textures.ToDictionary(texture => texture.BlockIndex) ?? [];
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or
                                           ArgumentException or InvalidOperationException)
        {
            return [];
        }
    }

    private sealed class ReviewListItem(
        ReviewTexture texture,
        string sourceName,
        string reviewReportPath,
        string? decisionsPath,
        bool included,
        bool showInclusion,
        bool supportsFourX,
        bool supportsThreeX,
        string? entryId,
        int sourcePriority,
        int? preferredOrder,
        SurfaceClassificationRecord? classification,
        bool classificationMode,
        string? selectedVariant,
        bool comparisonOnly = false)
    {
        public ReviewTexture Texture { get; } = texture;
        public string SourceName { get; } = sourceName;
        public string ReviewReportPath { get; } = reviewReportPath;
        public string? DecisionsPath { get; } = decisionsPath;
        public string? EntryId { get; } = entryId;
        public int SourcePriority { get; } = sourcePriority;
        public int? PreferredOrder { get; } = preferredOrder;
        public SurfaceClassificationRecord? Classification { get; set; } = classification;
        public string? SelectedVariant { get; } = selectedVariant;
        public bool Included { get; set; } = included;
        public bool IsFourXLimited { get; } = !supportsFourX;
        public bool SupportsThreeX { get; } = supportsThreeX;
        public bool HasThreeXPreviews { get; } = HasPreparedThreeX(texture);
        public bool IsThreeXLimited { get; } = HasPreparedThreeX(texture) && !supportsThreeX;
        public bool HasThreeX { get; } = HasPreparedThreeX(texture) && supportsThreeX;
        public bool HasOrdinaryFourX { get; } = HasPreparedFourX(
            texture.PaletteLocked4xSinglePreview,
            texture.ColorPop4xSinglePreview);
        public bool HasDoublePassFourX { get; } = HasPreparedFourX(
            texture.PaletteLocked4xPreview,
            texture.ColorPop4xPreview);
        // Comparison samples are named "<internal name> · <ROM path>"; only the game file
        // identity helps the user, so the internal texture name is dropped there.
        public string DisplayName => !string.IsNullOrWhiteSpace(Texture.SampleLabel) ? Texture.SampleLabel : comparisonOnly
            ? Texture.TextureName.Split(" · ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[^1]
            : Texture.TextureName.Trim();
        public string BlockLabel => $"Block {Texture.BlockIndex}";
        public string SourceAndBlockLabel => comparisonOnly
            ? string.Empty
            : string.IsNullOrWhiteSpace(SourceName)
            ? BlockLabel
            : $"{SourceName}  •  {BlockLabel}";
        // Player-facing comparisons never show the router's internal "unclassified" class.
        public string CategoryLabel => !string.IsNullOrWhiteSpace(Texture.SampleCategory) ? Texture.SampleCategory :
            string.IsNullOrWhiteSpace(Texture.AssetClass) ||
            (comparisonOnly && Texture.AssetClass.Equals("unclassified", StringComparison.OrdinalIgnoreCase))
            ? string.Empty
            : SentenceCase(FriendlyAssetClass(Texture.AssetClass));
        public string PolicyProvenanceLabel => comparisonOnly
            ? CategoryLabel
            : string.IsNullOrWhiteSpace(Texture.PolicyLabel)
            ? string.Empty
            : string.IsNullOrWhiteSpace(Texture.AssetClass)
                ? Texture.PolicyLabel
                : $"{Texture.PolicyLabel}  •  {FriendlyAssetClass(Texture.AssetClass)}";
        public string ClassificationChoiceLabel => Classification is null
            ? string.Empty
            : $"LAB LABEL  •  {FriendlySurfaceClass(Classification.Classification)}";
        public string ChoiceLabel => comparisonOnly
            ? string.Empty
            : classificationMode
            ? string.Empty
            : IsFourXLimited && SupportsThreeX
            ? Included ? "4X→3X FALLBACK" : "4X→3X FALLBACK • KEEPING ORIGINAL"
            : IsFourXLimited
            ? Included ? "LOWER-SCALE FALLBACK" : "LOWER-SCALE FALLBACK • KEEPING ORIGINAL"
            : IsThreeXLimited
                ? Included ? "CANNOT FIT 3X" : "CANNOT FIT 3X • KEEPING ORIGINAL"
                : Included ? string.Empty : "Keeping original";
        public Visibility InclusionVisibility { get; } = showInclusion ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string FriendlyAssetClass(string value) => string.Join(
        " ",
        value.Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(word => char.ToUpperInvariant(word[0]) + word[1..]));

    private static string SentenceCase(string value) => value.Length == 0
        ? value
        : char.ToUpperInvariant(value[0]) + value[1..].ToLowerInvariant();

    private static string FriendlySurfaceClass(SurfaceClass value) => value switch
    {
        SurfaceClass.DirtGround => "Dirt / ground",
        SurfaceClass.StoneBrick => "Stone / brick",
        SurfaceClass.Wood => "Wood",
        SurfaceClass.OtherSurface => "Other surface",
        SurfaceClass.NotSurface => "Not a surface",
        SurfaceClass.Unsure => "Not sure",
        _ => throw new ArgumentOutOfRangeException(nameof(value), value, null),
    };

    private sealed class ReviewSourceManifest
    {
        public List<ReviewSourceTexture> Textures { get; init; } = [];
    }

    private sealed class ReviewSourceTexture
    {
        [System.Text.Json.Serialization.JsonPropertyName("block_index")]
        public int BlockIndex { get; init; }

        [System.Text.Json.Serialization.JsonPropertyName("texture_format")]
        public string TextureFormat { get; init; } = string.Empty;

        public int Width { get; init; }
        public int Height { get; init; }
    }
}

public sealed record ProjectReviewSource(
    string DisplayName,
    string ReviewReportPath,
    string? DecisionsPath = null,
    string? EntryId = null,
    int Priority = 1000,
    IReadOnlyList<int>? CuratedBlocks = null)
{
    public IReadOnlyList<int> PreferredBlockIndices { get; } = CuratedBlocks ?? [];
}

public sealed class ReviewApprovalEventArgs(
    string decisionsPath,
    int includedCount,
    int excludedCount) : EventArgs
{
    public string DecisionsPath { get; } = decisionsPath;
    public int IncludedCount { get; } = includedCount;
    public int ExcludedCount { get; } = excludedCount;
}
