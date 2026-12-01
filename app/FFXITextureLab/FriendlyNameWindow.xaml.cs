using System.Windows;

namespace FFXITextureLab;

public partial class FriendlyNameWindow : Window
{
    public FriendlyNameWindow(string suggestedName)
    {
        InitializeComponent();
        FriendlyNameTextBox.Text = suggestedName;
        Loaded += (_, _) =>
        {
            FriendlyNameTextBox.Focus();
            FriendlyNameTextBox.SelectAll();
        };
    }

    public string FriendlyName => FriendlyNameTextBox.Text.Trim();

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(FriendlyName))
        {
            FoundryMessageWindow.ShowMessage(
                this, "Game name", "Give this game a name.");
            return;
        }
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
