using System.ComponentModel;
using System.Globalization;
using System.Windows.Controls;
using System.Windows.Data;

namespace FFXITextureLab;

/// <summary>
/// Preserves the human-readable selected value when a custom ComboBox template
/// is used with either ComboBoxItem content or DisplayMemberPath-bound objects.
/// </summary>
public sealed class ComboBoxDisplayTextConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        var item = values.Length > 0 ? values[0] : null;
        var displayMemberPath = values.Length > 1 ? values[1] as string : null;

        if (item is ComboBoxItem comboBoxItem)
        {
            return comboBoxItem.Content?.ToString() ?? string.Empty;
        }

        if (item is not null && !string.IsNullOrWhiteSpace(displayMemberPath))
        {
            var property = TypeDescriptor.GetProperties(item).Find(displayMemberPath, ignoreCase: false);
            if (property is not null)
            {
                return property.GetValue(item)?.ToString() ?? string.Empty;
            }
        }

        return item?.ToString() ?? string.Empty;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
