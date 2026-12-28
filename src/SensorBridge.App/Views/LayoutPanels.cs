using Avalonia;
using Avalonia.Controls;

namespace SensorBridge.App.Views;

/// <summary>
/// Responsive uniform grid that skips hidden children, stretches columns to fill 100% of available width,
/// and gives every item in a row the same height.
/// </summary>
public sealed class AutoGridPanel : Panel
{
    public static readonly StyledProperty<double> MinColumnWidthProperty =
        AvaloniaProperty.Register<AutoGridPanel, double>(nameof(MinColumnWidth), 180);

    public static readonly StyledProperty<int> MaxColumnsProperty =
        AvaloniaProperty.Register<AutoGridPanel, int>(nameof(MaxColumns), 0);

    public static readonly StyledProperty<double> ColumnSpacingProperty =
        AvaloniaProperty.Register<AutoGridPanel, double>(nameof(ColumnSpacing), 12);

    public static readonly StyledProperty<double> RowSpacingProperty =
        AvaloniaProperty.Register<AutoGridPanel, double>(nameof(RowSpacing), 12);

    static AutoGridPanel()
    {
        AffectsMeasure<AutoGridPanel>(MinColumnWidthProperty, MaxColumnsProperty, ColumnSpacingProperty, RowSpacingProperty);
    }

    public double MinColumnWidth { get => GetValue(MinColumnWidthProperty); set => SetValue(MinColumnWidthProperty, value); }
    public int MaxColumns { get => GetValue(MaxColumnsProperty); set => SetValue(MaxColumnsProperty, value); }
    public double ColumnSpacing { get => GetValue(ColumnSpacingProperty); set => SetValue(ColumnSpacingProperty, value); }
    public double RowSpacing { get => GetValue(RowSpacingProperty); set => SetValue(RowSpacingProperty, value); }

    public static (int Columns, double CellWidth) ComputeColumns(double availableWidth, int visibleCount, double minColumnWidth, int maxColumns, double columnSpacing)
    {
        if (visibleCount <= 0) return (1, 0);
        var minW = Math.Max(1, minColumnWidth);
        int cols;
        if (double.IsInfinity(availableWidth) || availableWidth <= 0)
        {
            cols = maxColumns > 0 ? Math.Min(visibleCount, maxColumns) : visibleCount;
            return (Math.Max(1, cols), minW);
        }

        cols = Math.Max(1, (int)Math.Floor((availableWidth + columnSpacing) / (minW + columnSpacing)));
        if (maxColumns > 0) cols = Math.Min(cols, maxColumns);
        // Never leave empty phantom columns on a single-row set of items.
        cols = Math.Min(cols, visibleCount);
        var cellWidth = Math.Max(1, (availableWidth - columnSpacing * (cols - 1)) / cols);
        return (cols, cellWidth);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var visible = Children.Where(c => c.IsVisible).ToList();
        if (visible.Count == 0) return default;

        var (cols, cellWidth) = ComputeColumns(availableSize.Width, visible.Count, MinColumnWidth, MaxColumns, ColumnSpacing);
        var rows = (int)Math.Ceiling((double)visible.Count / cols);
        var rowHeights = new double[rows];

        for (var i = 0; i < visible.Count; i++)
        {
            var row = i / cols;
            visible[i].Measure(new Size(cellWidth, double.PositiveInfinity));
            rowHeights[row] = Math.Max(rowHeights[row], visible[i].DesiredSize.Height);
        }

        var totalHeight = rowHeights.Sum() + Math.Max(0, rows - 1) * RowSpacing;
        var totalWidth = double.IsInfinity(availableSize.Width)
            ? cols * cellWidth + Math.Max(0, cols - 1) * ColumnSpacing
            : availableSize.Width;
        return new Size(totalWidth, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var visible = Children.Where(c => c.IsVisible).ToList();
        if (visible.Count == 0) return finalSize;

        var (cols, cellWidth) = ComputeColumns(finalSize.Width, visible.Count, MinColumnWidth, MaxColumns, ColumnSpacing);
        var rows = (int)Math.Ceiling((double)visible.Count / cols);
        var rowHeights = new double[rows];

        for (var i = 0; i < visible.Count; i++)
            rowHeights[i / cols] = Math.Max(rowHeights[i / cols], visible[i].DesiredSize.Height);

        var y = 0.0;
        for (var row = 0; row < rows; row++)
        {
            var rowHeight = rowHeights[row];
            for (var col = 0; col < cols; col++)
            {
                var idx = row * cols + col;
                if (idx >= visible.Count) break;
                var x = col * (cellWidth + ColumnSpacing);
                visible[idx].Arrange(new Rect(x, y, cellWidth, rowHeight));
            }
            y += rowHeight + RowSpacing;
        }

        return new Size(finalSize.Width, Math.Max(0, y - RowSpacing));
    }
}

/// <summary>
/// Balanced multi-column masonry panel: splits available width into equal-width columns and places each
/// visible child into the shortest column so cards of different heights pack cleanly without large vertical gaps.
/// </summary>
public sealed class MasonryPanel : Panel
{
    public static readonly StyledProperty<double> MinColumnWidthProperty =
        AvaloniaProperty.Register<MasonryPanel, double>(nameof(MinColumnWidth), 360);

    public static readonly StyledProperty<int> MaxColumnsProperty =
        AvaloniaProperty.Register<MasonryPanel, int>(nameof(MaxColumns), 3);

    public static readonly StyledProperty<double> ColumnSpacingProperty =
        AvaloniaProperty.Register<MasonryPanel, double>(nameof(ColumnSpacing), 14);

    public static readonly StyledProperty<double> RowSpacingProperty =
        AvaloniaProperty.Register<MasonryPanel, double>(nameof(RowSpacing), 14);

    static MasonryPanel()
    {
        AffectsMeasure<MasonryPanel>(MinColumnWidthProperty, MaxColumnsProperty, ColumnSpacingProperty, RowSpacingProperty);
    }

    public double MinColumnWidth { get => GetValue(MinColumnWidthProperty); set => SetValue(MinColumnWidthProperty, value); }
    public int MaxColumns { get => GetValue(MaxColumnsProperty); set => SetValue(MaxColumnsProperty, value); }
    public double ColumnSpacing { get => GetValue(ColumnSpacingProperty); set => SetValue(ColumnSpacingProperty, value); }
    public double RowSpacing { get => GetValue(RowSpacingProperty); set => SetValue(RowSpacingProperty, value); }

    public static (Rect[] Bounds, double TotalHeight) ComputeLayout(IReadOnlyList<double> itemHeights, double width, double minColumnWidth, int maxColumns, double columnSpacing, double rowSpacing)
    {
        if (itemHeights.Count == 0) return ([], 0);
        var (cols, colWidth) = AutoGridPanel.ComputeColumns(width, itemHeights.Count, minColumnWidth, maxColumns, columnSpacing);
        var colY = new double[cols];
        var bounds = new Rect[itemHeights.Count];

        for (var i = 0; i < itemHeights.Count; i++)
        {
            var col = 0;
            for (var c = 1; c < cols; c++)
                if (colY[c] < colY[col]) col = c;

            var y = colY[col];
            var h = itemHeights[i];
            bounds[i] = new Rect(col * (colWidth + columnSpacing), y, colWidth, h);
            colY[col] = y + h + rowSpacing;
        }

        var maxY = colY.Max();
        return (bounds, Math.Max(0, maxY - rowSpacing));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var visible = Children.Where(c => c.IsVisible).ToList();
        if (visible.Count == 0) return default;

        var (cols, colWidth) = AutoGridPanel.ComputeColumns(availableSize.Width, visible.Count, MinColumnWidth, MaxColumns, ColumnSpacing);
        var heights = new double[visible.Count];
        for (var i = 0; i < visible.Count; i++)
        {
            visible[i].Measure(new Size(colWidth, double.PositiveInfinity));
            heights[i] = visible[i].DesiredSize.Height;
        }

        var (_, totalHeight) = ComputeLayout(heights, double.IsInfinity(availableSize.Width) ? cols * colWidth + Math.Max(0, cols - 1) * ColumnSpacing : availableSize.Width,
            MinColumnWidth, MaxColumns, ColumnSpacing, RowSpacing);
        var totalWidth = double.IsInfinity(availableSize.Width)
            ? cols * colWidth + Math.Max(0, cols - 1) * ColumnSpacing
            : availableSize.Width;
        return new Size(totalWidth, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var visible = Children.Where(c => c.IsVisible).ToList();
        if (visible.Count == 0) return finalSize;

        var (_, colWidth) = AutoGridPanel.ComputeColumns(finalSize.Width, visible.Count, MinColumnWidth, MaxColumns, ColumnSpacing);
        var heights = new double[visible.Count];
        for (var i = 0; i < visible.Count; i++)
        {
            // Re-measure if Arrange width differs from Measure width so wrapped text heights stay exact.
            if (Math.Abs(visible[i].DesiredSize.Width - colWidth) > 0.5)
                visible[i].Measure(new Size(colWidth, double.PositiveInfinity));
            heights[i] = visible[i].DesiredSize.Height;
        }

        var (bounds, totalHeight) = ComputeLayout(heights, finalSize.Width, MinColumnWidth, MaxColumns, ColumnSpacing, RowSpacing);
        for (var i = 0; i < visible.Count; i++)
            visible[i].Arrange(bounds[i]);

        return new Size(finalSize.Width, totalHeight);
    }
}
