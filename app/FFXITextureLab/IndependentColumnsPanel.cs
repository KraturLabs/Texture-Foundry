using System.Windows;
using System.Windows.Controls;

namespace FFXITextureLab;

/// <summary>
/// Arranges items into independent vertical columns so expanding one card does not
/// stretch unrelated cards in the other column.
/// </summary>
public sealed class IndependentColumnsPanel : Panel
{
    public double ColumnGap { get; set; } = 8;
    public double RowGap { get; set; } = 8;

    protected override Size MeasureOverride(Size availableSize)
    {
        var columnCount = ColumnCount(availableSize.Width);
        var columnWidth = double.IsInfinity(availableSize.Width)
            ? double.PositiveInfinity
            : Math.Max(0, (availableSize.Width - (ColumnGap * (columnCount - 1))) / columnCount);
        var columnHeights = new double[columnCount];
        var columnWidths = new double[columnCount];

        for (var index = 0; index < InternalChildren.Count; index++)
        {
            var child = InternalChildren[index];
            var column = index % columnCount;
            child.Measure(new Size(columnWidth, double.PositiveInfinity));
            if (columnHeights[column] > 0)
            {
                columnHeights[column] += RowGap;
            }
            columnHeights[column] += child.DesiredSize.Height;
            columnWidths[column] = Math.Max(columnWidths[column], child.DesiredSize.Width);
        }

        var desiredWidth = double.IsInfinity(availableSize.Width)
            ? columnWidths.Sum() + (ColumnGap * (columnCount - 1))
            : availableSize.Width;
        return new Size(desiredWidth, columnHeights.DefaultIfEmpty(0).Max());
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var columnCount = ColumnCount(finalSize.Width);
        var columnWidth = Math.Max(0, (finalSize.Width - (ColumnGap * (columnCount - 1))) / columnCount);
        var columnHeights = new double[columnCount];

        for (var index = 0; index < InternalChildren.Count; index++)
        {
            var child = InternalChildren[index];
            var column = index % columnCount;
            if (columnHeights[column] > 0)
            {
                columnHeights[column] += RowGap;
            }
            var x = column * (columnWidth + ColumnGap);
            child.Arrange(new Rect(x, columnHeights[column], columnWidth, child.DesiredSize.Height));
            columnHeights[column] += child.DesiredSize.Height;
        }

        return finalSize;
    }

    private static int ColumnCount(double width) => !double.IsInfinity(width) && width < 560 ? 1 : 2;
}
