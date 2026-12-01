using System.Windows;

namespace FFXITextureLab;

public enum StopEnhancementChoice
{
    StopNow,
    FinishCurrentDat,
}

public partial class StopEnhancementWindow : Window
{
    public StopEnhancementWindow(bool finishCurrentDatAlreadyRequested)
    {
        InitializeComponent();
        if (!finishCurrentDatAlreadyRequested)
        {
            return;
        }

        DialogTitleText.Text = "Stop immediately instead?";
        DialogSummaryText.Text =
            "Texture Foundry is already waiting for the current file to finish before stopping.";
        FinishCurrentDatExplanation.Visibility = Visibility.Collapsed;
        FinishCurrentDatButton.Visibility = Visibility.Collapsed;
        FinishCurrentDatButton.IsDefault = false;
        ImmediateStopExplanation.Text =
            "Stop now releases the GPU immediately instead. Cached texture work will still be reused when enhancement resumes.";
        StopNowButton.IsDefault = true;
    }

    public StopEnhancementChoice? Choice { get; private set; }

    private void StopNowButton_Click(object sender, RoutedEventArgs e)
    {
        Choice = StopEnhancementChoice.StopNow;
        DialogResult = true;
    }

    private void FinishCurrentDatButton_Click(object sender, RoutedEventArgs e)
    {
        Choice = StopEnhancementChoice.FinishCurrentDat;
        DialogResult = true;
    }
}
