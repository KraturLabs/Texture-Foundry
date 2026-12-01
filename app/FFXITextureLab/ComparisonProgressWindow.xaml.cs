using System.ComponentModel;
using System.Windows;

namespace FFXITextureLab;

public partial class ComparisonProgressWindow : Window
{
    private bool _preparationComplete;

    public ComparisonProgressWindow()
    {
        InitializeComponent();
    }

    public event EventHandler? CancelRequested;

    public bool IsCancellationRequested { get; private set; }

    /// <summary>
    /// Preparation stages still report here; the popup no longer shows a secondary status
    /// line, so the latest message is exposed to accessibility tools only.
    /// </summary>
    public void SetStatus(string message) =>
        System.Windows.Automation.AutomationProperties.SetHelpText(this, message);

    public void CompleteAndClose()
    {
        _preparationComplete = true;
        if (IsVisible)
        {
            Close();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_preparationComplete && !IsCancellationRequested)
        {
            IsCancellationRequested = true;
            CancelRequested?.Invoke(this, EventArgs.Empty);
        }
        base.OnClosing(e);
    }
}
