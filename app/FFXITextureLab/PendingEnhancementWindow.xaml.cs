using System.Windows;

namespace FFXITextureLab;

public enum PendingEnhancementChoice
{
    Cancel,
    ResumeSavedQueue,
    ReplaceWithSelection,
}

public partial class PendingEnhancementWindow : Window
{
    public PendingEnhancementWindow(int unfinishedCount, int selectedPathCount)
    {
        InitializeComponent();
        DialogSummaryText.Text =
            $"The interrupted enhancement has {unfinishedCount:N0} unfinished file{(unfinishedCount == 1 ? string.Empty : "s")}. " +
            $"Your current selection contains {selectedPathCount:N0} file{(selectedPathCount == 1 ? string.Empty : "s")} and would replace that saved work.";
        ReplaceExplanationText.Text =
            "Using the current selection discards only the unfinished saved queue. Finished textures remain available.";
    }

    public PendingEnhancementChoice Choice { get; private set; } = PendingEnhancementChoice.Cancel;

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void ResumeQueueButton_Click(object sender, RoutedEventArgs e)
    {
        Choice = PendingEnhancementChoice.ResumeSavedQueue;
        DialogResult = true;
    }

    private void ReplaceQueueButton_Click(object sender, RoutedEventArgs e)
    {
        Choice = PendingEnhancementChoice.ReplaceWithSelection;
        DialogResult = true;
    }
}
