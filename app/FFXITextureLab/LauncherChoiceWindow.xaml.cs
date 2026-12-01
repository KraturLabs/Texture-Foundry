using System.Windows;
using FFXITextureLab.Core;

namespace FFXITextureLab;

public partial class LauncherChoiceWindow : Window
{
    public LauncherChoiceWindow(bool allowSkip)
    {
        InitializeComponent();
        SkipButton.Visibility = allowSkip ? Visibility.Visible : Visibility.Collapsed;
        LauncherOptionsGrid.Columns = allowSkip ? 3 : 2;
        WindowerButton.Margin = allowSkip
            ? new Thickness(5, 0, 5, 0)
            : new Thickness(5, 0, 0, 0);
    }

    public LauncherKind? SelectedKind { get; private set; }

    private void AshitaButton_Click(object sender, RoutedEventArgs e) => Choose(LauncherKind.Ashita);
    private void WindowerButton_Click(object sender, RoutedEventArgs e) => Choose(LauncherKind.Windower);

    private void SkipButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Choose(LauncherKind kind)
    {
        SelectedKind = kind;
        DialogResult = true;
    }
}
