using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using FFXITextureLab.Core;
using Microsoft.Win32;

namespace FFXITextureLab;

/// <summary>Normal map settings: storage, what gets maps, XIris set-up and clean-up. Changes to what gets maps
/// start a normal-map run when the option is on; nothing outside Texture Foundry's folders changes unasked.</summary>
public partial class NormalMapsWindow : Window
{
    private readonly LibraryWindow _owner;
    private bool _loading;

    public NormalMapsWindow(LibraryWindow owner)
    {
        InitializeComponent();
        Owner = owner;
        _owner = owner;
        Loaded += async (_, _) =>
        {
            await RefreshAsync();
            await ShowOutcomeAsync();   // (the Enhance page has room for one short line and sends people here)
        };
    }

    private FederatedLibrary Library => _owner.NormalMapLibrary;

    private async Task RefreshAsync()
    {
        try
        {
            ShowSettings();
            await RefreshStorageAsync();
        }
        catch (Exception error)
        {
            ActionText.Text = $"The settings could not be read. {LibraryDatabaseErrors.FriendlyMessage(error)}";
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>Saves a change; a busy library shows a message and the settings as they still are.</summary>
    private bool TrySave(Action save)
    {
        try
        {
            save();
            return true;
        }
        catch (Exception error)
        {
            FoundryMessageWindow.ShowMessage(this, "That change was not saved",
                LibraryDatabaseErrors.FriendlyMessage(error), FoundryMessageKind.Error);
            _ = RefreshAsync();
            return false;
        }
    }

    private void ShowSettings()
    {
        _loading = true;
        OverlaysCheckBox.IsChecked = Library.NormalMapsIncludeOverlays;
        OriginalsCheckBox.IsChecked = Library.NormalMapsIncludeOriginals;
        ColorsCheckBox.IsChecked = Library.NormalMapsSaveColors;
        _loading = false;
        FoldersPanel.Children.Clear();
        foreach (var folder in Library.NormalMapFolders)
        {
            FoldersPanel.Children.Add(Row(folder,
                Directory.Exists(folder) ? null : "This folder is unavailable. Any maps imported from it have been kept.", "Remove", () => RemoveFolder(folder)));
        }
        if (FoldersPanel.Children.Count == 0)
        {
            FoldersPanel.Children.Add(Note("No folders added."));
        }
        XirisPanel.Children.Clear();
        foreach (var install in Library.XirisInstalls())
        {
            var (state, action) = install.State switch
            {
                XirisLinkState.Ours => ("Connected.", "Disconnect"),
                XirisLinkState.ThroughOther => ($"Connected through {install.Leads}.", null),
                XirisLinkState.WrongFolder => (
                    "Linked to the wrong Texture Foundry folder, so XIris finds no maps. Connect fixes the link.", "Connect"),
                XirisLinkState.Theirs => ($"Not connected. It uses its own material folder ({install.Leads}).", "Connect"),
                _ => ("Not connected.", "Connect"),
            };
            XirisPanel.Children.Add(Row(install.Folder, state, action, () => _ = XirisActionAsync(install)));
        }
        if (XirisPanel.Children.Count == 0)
        {
            XirisPanel.Children.Add(Note("XIris was not detected. Please select your XIris installation folder."));
        }
    }

    private async Task RefreshStorageAsync()
    {
        if (!Directory.Exists(Library.NormalMapRoot))
        {
            StorageText.Text = "No normal or height maps saved yet.";
            OlderPanel.Visibility = Visibility.Collapsed;
            return;
        }
        try
        {
            var status = await _owner.NormalMapWorker.NormalMapStatusAsync(
                await _owner.NormalMapJobAsync(CancellationToken.None), _owner.NormalMapJobPath());
            var normals = status.Maps.GetValueOrDefault("normal");
            var heights = status.Maps.GetValueOrDefault("height");
            StorageText.Text = normals + heights == 0
                ? "No normal or height maps saved yet."
                : $"{normals:N0} normal maps and {heights:N0} height maps ({status.Bytes / (double)(1L << 30):0.0} GB).";
            OlderText.Text = $"{status.Older:N0} saved maps can be regenerated using the current method.";
            OlderPanel.Visibility = status.Older > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception error)
        {
            StorageText.Text = $"The normal maps couldn't be measured: {error.Message}";
        }
    }

    private static TextBlock Note(string text) => new()
    {
        Text = text,
        FontSize = 11,
        TextWrapping = TextWrapping.Wrap,
        Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("MutedTextBrush"),
        Margin = new Thickness(0, 2, 0, 2),
    };

    private Grid Row(string title, string? detail, string? action, Action onClick)
    {
        var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        text.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = title,
            Foreground = (System.Windows.Media.Brush)FindResource("InkBrush"),
        });
        if (detail is not null) text.Children.Add(Note(detail));
        row.Children.Add(text);
        if (action is not null)
        {
            var button = new Button { Content = action, Style = (Style)FindResource("SecondaryButton") };
            button.Click += (_, _) => onClick();
            Grid.SetColumn(button, 1);
            row.Children.Add(button);
        }
        return row;
    }

    private void SourceOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (TrySave(() =>
            {
                Library.NormalMapsIncludeOverlays = OverlaysCheckBox.IsChecked == true;
                Library.NormalMapsIncludeOriginals = OriginalsCheckBox.IsChecked == true;
            }))
        {
            SourcesChanged();
        }
    }

    private static bool HasGameFiles(string folder) =>
        Directory.EnumerateFiles(folder, "*.DAT", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        }).Any();

    private async void AddFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Select a folder containing ROM folders with DAT files or custom maps" };
        if (dialog.ShowDialog(this) != true) return;
        var folder = dialog.FolderName;
        if (Library.IsNormalMapFolder(folder))
        {
            FoundryMessageWindow.ShowMessage(this, "Choose a separate custom map folder",
                $"The {FederatedLibrary.NormalMapViewFolderName} folder links to Texture Foundry’s saved maps. Do not edit files here. Copy " +
                "the maps to a separate folder, keeping the ROM structure and filenames. Edit the copies, then add your folder.");
            return;
        }
        bool usable;
        IsEnabled = false;
        ActionText.Text = "Looking for game files and maps in that folder…";
        try
        {
            usable = await Task.Run(() => HasGameFiles(folder) || FederatedLibrary.HasMapPictures(folder));
        }
        catch (Exception error)
        {
            FoundryMessageWindow.ShowMessage(this, "That folder could not be read", error.Message, FoundryMessageKind.Error);
            return;
        }
        finally
        {
            IsEnabled = true;
            ActionText.Text = "";
        }
        if (!usable)
        {
            FoundryMessageWindow.ShowMessage(this, "No supported files found",
                "Select the folder containing your ROM folders and either DAT files or PNG, TGA or TIFF images. A custom map folder does not need DAT files. Make sure the files are accessible.");
            return;
        }
        if (!TrySave(() =>
            {
                if (!Library.NormalMapFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
                {
                    Library.NormalMapFolders = [.. Library.NormalMapFolders, folder];
                }
            }))
        {
            return;
        }
        SourcesChanged();
        _ = RefreshAsync();
    }

    private async void ImportAgainButton_Click(object sender, RoutedEventArgs e)
    {
        if (_owner.EnhancementRunning)
        {
            _owner.StartNormalMaps();   // (noted, and run when Enhance ends)
            ActionText.Text = "Your custom maps will be imported when Enhance ends.";
            return;
        }
        ImportAgainButton.IsEnabled = false;
        ActionText.Text = "Importing your custom maps…";
        try
        {
            var outcome = await _owner.ImportMapsAgainAsync();
            if (!IsVisible) return;
            ActionText.Text = outcome is null
                ? "No custom maps found. Add the folder that contains your maps first."
                : outcome.StartsWith("Custom maps used on", StringComparison.Ordinal) &&
                  !outcome.Contains("imports-report.txt", StringComparison.Ordinal) && Library.XirisInstalls().Any(install =>
                      install.State is XirisLinkState.Ours or XirisLinkState.ThroughOther)
                ? $"{outcome} Restart FFXI to see the changes in XIris."
                : outcome;
            await RefreshStorageAsync();
        }
        catch (Exception error)
        {
            ActionText.Text = $"Your custom maps could not be imported. {LibraryDatabaseErrors.FriendlyMessage(error)}";
        }
        finally
        {
            ImportAgainButton.IsEnabled = true;
        }
    }

    private void RemoveFolder(string folder)
    {
        if (!TrySave(() => Library.NormalMapFolders = Library.NormalMapFolders
                .Where(item => !item.Equals(folder, StringComparison.OrdinalIgnoreCase)).ToArray()))
        {
            return;
        }
        SourcesChanged();
        _ = RefreshAsync();
    }

    private void ColorsOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (!TrySave(() => Library.NormalMapsSaveColors = ColorsCheckBox.IsChecked == true)) return;
        ActionText.Text = _owner.EnhancementRunning
            ? "Saved. It takes effect when Enhance ends."
            : Library.NormalMapsSaveColors
            ? "Saved. Reference images will appear beside the maps, with filenames ending in color.png. These cannot be imported as replacement game textures."
            : "Saved. The color reference images are being removed.";
        _ = RestartNormalMapsAsync();
    }

    private void SourcesChanged()
    {
        ActionText.Text = _owner.EnhancementRunning
            ? "Saved. It takes effect when Enhance ends."
            : Library.NormalMapsEnabled
            ? "Saved. Normal maps are being updated."
            : "Saved. Importing your custom maps. To generate missing maps with AI, turn on Make normal maps on the Enhance page.";
        _ = RestartNormalMapsAsync();
    }

    private async Task RestartNormalMapsAsync(bool remakeOlder = false)
    {
        await _owner.RestartNormalMapsAsync(remakeOlder);
        await ShowOutcomeAsync();
        if (IsVisible) await RefreshStorageAsync();   // (so an update that is done no longer offers itself)
    }

    private async Task ShowOutcomeAsync()
    {
        do await _owner.NormalMapRun;   // (connecting XIris at the end of a run starts another)
        while (_owner.NormalMapsRunning);
        if (IsVisible && !_owner.EnhancementRunning && _owner.NormalMapOutcome is { } outcome)
        {
            ActionText.Text = outcome;
        }
    }

    private async Task XirisActionAsync(XirisInstall install)
    {
        if (install.State == XirisLinkState.Ours)
        {
            try
            {
                var pack = Library.NormalMapXirisPack;
                await Task.Run(() => XirisIntegration.Remove(install, pack));
                ActionText.Text = $"XIris in {install.Folder} was disconnected.";
            }
            catch (Exception error)
            {
                FoundryMessageWindow.ShowMessage(this, "XIris could not be changed", error.Message, FoundryMessageKind.Error);
            }
        }
        else
        {
            var replace = install.State == XirisLinkState.Theirs;
            if (replace && !FoundryMessageWindow.Confirm(this, "XIris already has material maps",
                    $"XIris is using its own material folder ({install.PackPath}). Texture Foundry keeps it as " +
                    $"{XirisIntegration.BackupName} and restores it when you disconnect.",
                    "Connect", FoundryMessageKind.Information, "Keep mine"))
            {
                return;
            }
            if (await _owner.SetUpXirisAsync(install, replace))
            {
                TrySave(() => Library.XirisDeclined = Library.XirisDeclined
                    .Where(item => !item.Equals(install.Folder, StringComparison.OrdinalIgnoreCase)).ToArray());
                ActionText.Text = _owner.EnhancementRunning
                    ? "XIris is connected. Its maps are prepared when Enhance ends."
                    : Library.NormalMapsEnabled
                    ? "XIris is connected. When the Enhance page says the normal maps are done, start the game to see them."
                    : "XIris is connected. Custom maps can be imported without AI generation. Turn on Make normal maps if you also want generated maps.";
                _ = RestartNormalMapsAsync();
            }
        }
        await RefreshAsync();
    }

    private void ChooseXirisButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Select your XIris installation folder (the one with XIris's d3d8.dll)" };
        if (dialog.ShowDialog(this) != true) return;
        if (!XirisIntegration.IsXirisFolder(dialog.FolderName))
        {
            FoundryMessageWindow.ShowMessage(this, "XIris wasn't found in that folder",
                "Select the folder that contains XIris's d3d8.dll.");
            return;
        }
        TrySave(() =>
        {
            if (!Library.XirisFolders.Contains(dialog.FolderName, StringComparer.OrdinalIgnoreCase))
            {
                Library.XirisFolders = [.. Library.XirisFolders, dialog.FolderName];
            }
        });
        _ = RefreshAsync();
    }

    private void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (!Library.NormalMapsEnabled)
        {
            ActionText.Text = "Turn on Make normal maps on the Enhance page first.";
            return;
        }
        ActionText.Text = _owner.EnhancementRunning
            ? "The older maps are updated when Enhance ends."
            : "Updating the older maps. Progress shows on the Enhance page.";
        _ = RestartNormalMapsAsync(remakeOlder: true);
    }

    /// <summary>Enhance starts a normal-map run when it ends, which must not meet maps being deleted.</summary>
    private bool WaitForEnhance()
    {
        if (!_owner.EnhancementRunning) return false;
        ActionText.Text = "Enhance is running. Try again when it ends.";
        return true;
    }

    private async void RemoveUnusedButton_Click(object sender, RoutedEventArgs e)
    {
        if (WaitForEnhance()) return;
        if (!FoundryMessageWindow.Confirm(this, "Remove unused maps?",
                "This deletes the maps of textures that none of your packs, games or folders use any more. " +
                "They'd be made again if those textures come back.",
                "Remove unused maps"))
        {
            return;
        }
        IsEnabled = false;
        try
        {
            await _owner.StopNormalMapsAsync();
            var job = await _owner.NormalMapJobAsync(CancellationToken.None, prune: true);
            await _owner.NormalMapWorker.MakeNormalMapsAsync(
                job, _owner.NormalMapJobPath(), null, new Progress<string>(message => ActionText.Text = message));
        }
        catch (Exception error)
        {
            ActionText.Text = error.Message;
        }
        finally
        {
            IsEnabled = true;
        }
        _owner.StartNormalMaps();
        await RefreshStorageAsync();
    }

    private async void DeleteAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (WaitForEnhance()) return;
        if (!FoundryMessageWindow.Confirm(this, "Delete saved material maps?",
                $"This deletes all generated maps, imported copies of custom maps, saved color reference images, and the {FederatedLibrary.NormalMapViewFolderName} " +
                "folder. Your original custom map folders are not changed. Connected XIris installations go back to their previous material folders. " +
                "Maps can be generated or imported again later.",
                "Delete saved material maps"))
        {
            return;
        }
        IsEnabled = false;
        try
        {
            await _owner.StopNormalMapsAsync();
            var pack = Library.NormalMapXirisPack;
            var installs = Library.XirisInstalls().Where(install => install.State == XirisLinkState.Ours).ToArray();
            var store = Library.NormalMapRoot;
            var views = Library.NormalMapViewRoot;
            await Task.Run(() =>
            {
                foreach (var install in installs) XirisIntegration.Remove(install, pack);
                if (Directory.Exists(views)) Directory.Delete(views, recursive: true);
                if (Directory.Exists(store)) Directory.Delete(store, recursive: true);
            });
            ActionText.Text = "Saved material maps and reference images were deleted.";
        }
        catch (Exception error)
        {
            ActionText.Text = $"Not everything was deleted: {error.Message}";
        }
        finally
        {
            IsEnabled = true;
        }
        await RefreshAsync();
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(Library.NormalMapViewRoot);
            Process.Start(new ProcessStartInfo(Library.NormalMapViewRoot) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            FoundryMessageWindow.ShowMessage(this, "The folder could not be opened", error.Message, FoundryMessageKind.Error);
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
