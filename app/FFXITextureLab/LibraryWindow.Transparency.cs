using System.IO;
using System.Windows;
using FFXITextureLab.Core;

namespace FFXITextureLab;

/// <summary>The notice above every page that offers to update textures saved before the transparency fix (GitHub #13),
/// and the update itself: no AI, no selecting, every Detail and Color at once.</summary>
public partial class LibraryWindow
{
    private CancellationTokenSource? _textureUpdateCancellation;
    private bool _textureUpdateLater;

    private enum TextureUpdateNotice { Hidden, Offer, Running, Finished }

    private void ShowTextureUpdateNotice(TextureUpdateNotice state, string title = "", string detail = "")
    {
        TextureUpdatePanel.Visibility = state == TextureUpdateNotice.Hidden ? Visibility.Collapsed : Visibility.Visible;
        TextureUpdateTitleText.Text = title;
        TextureUpdateDetailText.Text = detail;
        UpdateTexturesButton.Visibility = state == TextureUpdateNotice.Offer ? Visibility.Visible : Visibility.Collapsed;
        TextureUpdateLaterButton.Visibility = state == TextureUpdateNotice.Offer ? Visibility.Visible : Visibility.Collapsed;
        TextureUpdateProgress.Visibility = state == TextureUpdateNotice.Running ? Visibility.Visible : Visibility.Collapsed;
        StopTextureUpdateButton.Visibility = state == TextureUpdateNotice.Running ? Visibility.Visible : Visibility.Collapsed;
        CloseTextureUpdateButton.Visibility = state == TextureUpdateNotice.Finished ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Looks for saved textures to update and shows or hides the offer. Never interrupts a running update or
    /// its closing message.</summary>
    private async Task RefreshTextureUpdateNoticeAsync()
    {
        try
        {
            var plan = await PlanTextureUpdateAsync();
            if (_isClosing || _textureUpdateCancellation is not null || CloseTextureUpdateButton.IsVisible) return;
            if (_textureUpdateLater || !plan.HasWork)
            {
                ShowTextureUpdateNotice(TextureUpdateNotice.Hidden);
                return;
            }
            if (plan.Items.Count == 0)
            {
                ShowTextureUpdateNotice(TextureUpdateNotice.Offer, "Finish updating your saved textures",
                    $"{Files(plan.SupersededCount)} left to clean up: older copies of textures that are already updated. Close the game first.");
                return;
            }
            ShowTextureUpdateNotice(TextureUpdateNotice.Offer, "Your saved textures need an update",
                $"This removes the checkerboard some textures showed in game. {Files(plan.Items.Count)}, no AI needed; you can stop and go on later. Close the game first.");
        }
        catch (OperationCanceledException)
        {
            // The window is closing.
        }
        catch (Exception error) when (!_isClosing)
        {
            // Without an answer there is no offer; Enhance still updates what it touches.
            RecordNonFatalError("texture-update-check", error);
        }
    }

    private Task<TransparencyRepairPlan> PlanTextureUpdateAsync()
    {
        var libraryRoot = _library.Root;
        return Task.Run(() =>
        {
            using var library = OpenLibrary(libraryRoot);
            return library.PlanTransparencyRepair();
        }, _lifetime.Token);
    }

    private void TextureUpdateLaterButton_Click(object sender, RoutedEventArgs e)
    {
        _textureUpdateLater = true;   // (until the next start)
        ShowTextureUpdateNotice(TextureUpdateNotice.Hidden);
    }

    private void CloseTextureUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        ShowTextureUpdateNotice(TextureUpdateNotice.Hidden);
        _ = RefreshTextureUpdateNoticeAsync();   // (anything left is offered again)
    }

    private void StopTextureUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        StopTextureUpdateButton.IsEnabled = false;
        TextureUpdateTitleText.Text = "Stopping…";
        _textureUpdateCancellation?.Cancel();
    }

    private async void UpdateTexturesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_textureUpdateCancellation is not null) return;
        if (_enhancementCancellation is not null || _installationWorkRunning || _packOperationRunning || _packSyncRunning ||
            _startupCatalogWorkRunning)
        {
            FoundryMessageWindow.ShowMessage(this, "Texture Foundry is busy",
                "Wait for the current enhancement, game, launcher or pack change to finish, then update your textures.");
            return;
        }
        if (GameUsingTextures() is { } running)
        {
            FoundryMessageWindow.ShowMessage(this, "Close the game first",
                $"{running}\n\nThe updated textures can only be put in place while the game is closed.");
            return;
        }
        _textureUpdateCancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        try
        {
            SetPackOperation(true);
            RefreshKeepAwake();
            StopTextureUpdateButton.IsEnabled = true;
            TextureUpdateProgress.IsIndeterminate = true;
            ShowTextureUpdateNotice(TextureUpdateNotice.Running, "Updating your saved textures", "Getting ready…");
            await StopNormalMapsAsync();   // (they go on afterwards)
            var (title, detail) = await UpdateTexturesAsync(_textureUpdateCancellation.Token);
            if (!_isClosing) ShowTextureUpdateNotice(TextureUpdateNotice.Finished, title, detail);
        }
        catch (Exception) when (_isClosing)
        {
            // Closing ends the update. Finished files are saved and the rest is offered at the next start.
        }
        catch (Exception error)
        {
            RecordNonFatalError("texture-update", error);
            ShowTextureUpdateNotice(TextureUpdateNotice.Finished, "The update could not finish",
                $"{LibraryDatabaseErrors.FriendlyMessage(error)} Updated textures are saved; close this to try the rest again.");
        }
        finally
        {
            _textureUpdateCancellation.Dispose();
            _textureUpdateCancellation = null;
            if (!_isClosing)
            {
                SetPackOperation(false);
                RefreshKeepAwake();
                StartNormalMaps();
            }
        }
    }

    /// <summary>Updates, clears away the older copies and prepares the packs again, in rounds while the disk is too
    /// full to do everything at once: each round frees the room the next one needs. Returns the closing message.</summary>
    private async Task<(string Title, string Detail)> UpdateTexturesAsync(CancellationToken stop)
    {
        var libraryRoot = _library.Root;
        var updated = 0;
        var declined = 0;
        TransparencyRepairResult result;
        string? cleanupError = null;
        var progress = new Progress<LibraryProgress>(value =>
        {
            if (_textureUpdateCancellation is null || stop.IsCancellationRequested) return;
            TextureUpdateProgress.IsIndeterminate = false;
            TextureUpdateProgress.Maximum = Math.Max(1, value.Total);
            TextureUpdateProgress.Value = value.Completed;
            TextureUpdateDetailText.Text = $"{value.Completed:N0} of {Files(value.Total)}";
        });
        var mapsProgress = new Progress<string>(message =>
        {
            if (_textureUpdateCancellation is not null && message.Length > 0) TextureUpdateDetailText.Text = message;
        });
        while (true)
        {
            var plan = await PlanTextureUpdateAsync();
            result = await Task.Run(async () =>
            {
                using var library = OpenLibrary(libraryRoot);
                return await new TransparencyRepairRunner(library, _pythonWorker).UpdateAsync(plan.Items, progress, stop);
            });
            _lifetime.Token.ThrowIfCancellationRequested();
            updated += result.Updated;
            declined += result.Declined;
            if (result.Error is not null) RecordDiagnostic("texture-update", result.Error);

            // Stop ends the updating, but what was updated is still cleaned up and put in place.
            StopTextureUpdateButton.IsEnabled = false;
            TextureUpdateProgress.IsIndeterminate = true;
            TextureUpdateDetailText.Text = "Removing the older copies…";
            cleanupError = await RemoveOlderTexturesAsync(mapsProgress);
            TextureUpdateDetailText.Text = "Putting the updated textures in place…";
            InvalidatePacks();
            await RefreshBrowseAsync(refreshEvidence: true, refreshCounts: true);
            await SynchronizeEnabledLocationsAsync();
            _lifetime.Token.ThrowIfCancellationRequested();
            if (!result.OutOfSpace || result.Updated == 0 || cleanupError is not null) break;
            StopTextureUpdateButton.IsEnabled = true;
        }

        var notes = new List<string>();
        if (result.Stopped) notes.Add("The rest is offered again when you close this.");
        if (result.OutOfSpace) notes.Add("Your drive is too full to update the rest. Make some room, then try again.");
        if (result.Failed > 0) notes.Add($"{Files(result.Failed)} could not be updated this time. Close this to try again.");
        if (declined > 0) notes.Add($"{Files(declined)} can't be updated this way. Enhance them again to fix them.");
        if (cleanupError is not null) notes.Add("The older copies could not be removed yet; that is offered again.");
        var title = result switch
        {
            { Stopped: true } => $"Stopped after {Files(updated)}",
            { OutOfSpace: true } or { Failed: > 0 } => $"{Files(updated)} updated, but not all",
            _ when updated == 0 && declined == 0 => "Your saved textures are up to date",
            _ => $"{Files(updated)} updated",
        };
        var inGame = ResolveEnhancementCompletionPresentation();
        if (inGame == EnhancementCompletionPresentation.ConnectionNeedsAttention)
            notes.Insert(0, "A game connection needs attention. Open Libraries to see which one.");
        else if (updated > 0)
            notes.Insert(0, inGame == EnhancementCompletionPresentation.Active
                ? "Your active pack now uses them in game."
                : "They are saved and ready to use.");
        return (title, string.Join(" ", notes));
    }

    /// <summary>Deletes older builds that have an updated one, after keeping their normal maps. Returns what went wrong;
    /// the older builds then stay for a later try.</summary>
    private async Task<string?> RemoveOlderTexturesAsync(IProgress<string>? progress = null)
    {
        try
        {
            var libraryRoot = _library.Root;
            var removed = await Task.Run(async () =>
            {
                using var library = OpenLibrary(libraryRoot);
                return await new TransparencyRepairRunner(library, _pythonWorker).RemoveSupersededAsync(progress, _lifetime.Token);
            });
            if (removed.BuildsDeleted > 0)
            {
                InvalidatePacks();
                RecordDiagnostic("texture-update",
                    $"older_builds={removed.BuildsDeleted} files={removed.ObjectsDeleted} bytes={removed.BytesDeleted}");
            }
            return null;
        }
        catch (Exception error) when (!_isClosing)
        {
            RecordNonFatalError("texture-update-cleanup", error);
            return error.Message;
        }
    }

    /// <summary>Why the game must be closed first, or null. Only games whose launcher uses these textures count.</summary>
    private string? GameUsingTextures()
    {
        foreach (var location in _library.Locations().Where(location => location.Enabled))
        {
            foreach (var ready in ReadyLauncherEndpoints(_library, location.Id))
            {
                try
                {
                    FederatedAttachmentService.EnsureGameNotRunning(location.GameRoot, ready.Endpoint.LauncherRoot);
                }
                catch (InvalidOperationException error)
                {
                    return FriendlyInstallError(error, xipivotOperation: true);
                }
            }
        }
        return null;
    }

    private static string Files(int count) => $"{count:N0} file{(count == 1 ? string.Empty : "s")}";
}
