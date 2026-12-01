using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace FFXITextureLab;

/// <summary>
/// Colors the native Windows caption while preserving standard dragging, resizing,
/// system menus, and snap behavior. Unsupported attributes fail harmlessly.
/// </summary>
internal static class NativeWindowTheme
{
    /// <summary>
    /// Owned windows normally take the softer dialog navy; windows that carry the main
    /// branded header opt into the primary navy so the caption matches it.
    /// </summary>
    internal static readonly DependencyProperty UsePrimaryCaptionProperty =
        DependencyProperty.RegisterAttached(
            "UsePrimaryCaption",
            typeof(bool),
            typeof(NativeWindowTheme),
            new PropertyMetadata(false));

    internal static bool GetUsePrimaryCaption(Window window) => (bool)window.GetValue(UsePrimaryCaptionProperty);

    internal static void SetUsePrimaryCaption(Window window, bool value) => window.SetValue(UsePrimaryCaptionProperty, value);

    private const int UseImmersiveDarkMode = 20;
    private const int BorderColor = 34;
    private const int CaptionColor = 35;
    private const int TextColor = 36;

    internal static void Apply(Window window)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            return;
        }

        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var enabled = 1;
        _ = DwmSetWindowAttribute(handle, UseImmersiveDarkMode, ref enabled, sizeof(int));

        var ink = ColorRef(0x09, 0x12, 0x1C);
        var inkSoft = ColorRef(0x13, 0x23, 0x34);
        var white = ColorRef(0xFF, 0xFF, 0xFF);
        // DWMWA_COLOR_NONE suppresses the outer stroke while retaining native window chrome.
        var noBorder = unchecked((int)0xFFFFFFFE);
        var caption = window.Owner is null || GetUsePrimaryCaption(window) ? ink : inkSoft;
        _ = DwmSetWindowAttribute(handle, CaptionColor, ref caption, sizeof(int));
        _ = DwmSetWindowAttribute(handle, TextColor, ref white, sizeof(int));
        _ = DwmSetWindowAttribute(handle, BorderColor, ref noBorder, sizeof(int));
    }

    private static int ColorRef(byte red, byte green, byte blue) => red | (green << 8) | (blue << 16);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr window,
        int attribute,
        ref int value,
        int valueSize);
}
