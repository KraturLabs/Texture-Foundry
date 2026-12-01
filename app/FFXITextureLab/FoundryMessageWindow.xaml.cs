using System.Windows;
using System.Windows.Media;

namespace FFXITextureLab;

internal enum FoundryMessageKind
{
    Information,
    Error,
    Destructive,
}

public partial class FoundryMessageWindow : Window
{
    private FoundryMessageWindow(
        Window? owner,
        string title,
        string message,
        FoundryMessageKind kind,
        bool confirmation,
        string confirmLabel,
        string cancelLabel)
    {
        InitializeComponent();
        if (owner is not null)
        {
            Owner = owner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        Title = title;
        HeaderTitleText.Text = title;
        BodyTitleText.Text = kind switch
        {
            FoundryMessageKind.Error => "Something needs attention",
            FoundryMessageKind.Destructive => "Confirm this change",
            _ => "Useful information",
        };
        MessageText.Text = message;
        if (kind is FoundryMessageKind.Error or FoundryMessageKind.Destructive)
        {
            MessagePanel.Background = (Brush)FindResource("DangerPaleBrush");
            MessagePanel.BorderBrush = (Brush)FindResource("DangerLineBrush");
        }
        CancelButton.Visibility = confirmation ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.Content = cancelLabel;
        ConfirmButton.Content = confirmLabel;
        ConfirmButton.Style = (Style)FindResource(
            kind == FoundryMessageKind.Destructive ? "DangerButton" : "PrimaryButton");
    }

    internal static bool Confirm(
        Window owner,
        string title,
        string message,
        string confirmLabel,
        FoundryMessageKind kind = FoundryMessageKind.Destructive,
        string cancelLabel = "Cancel") =>
        new FoundryMessageWindow(owner, title, message, kind, true, confirmLabel, cancelLabel)
            .ShowDialog() == true;

    internal static void ShowMessage(
        Window? owner,
        string title,
        string message,
        FoundryMessageKind kind = FoundryMessageKind.Information,
        string closeLabel = "Close") =>
        _ = new FoundryMessageWindow(owner, title, message, kind, false, closeLabel, "Cancel")
            .ShowDialog();

    private void ConfirmButton_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
