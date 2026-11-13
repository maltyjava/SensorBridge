using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using SensorBridge.App.ViewModels;

namespace SensorBridge.App.Views;

/// <summary>Builds DataGrid columns from a <see cref="TableField"/>: text, check boxes, and drop-downs for [Choices].</summary>
public static class TableColumns
{
    public static readonly DependencyProperty FieldProperty = DependencyProperty.RegisterAttached(
        "Field", typeof(TableField), typeof(TableColumns), new PropertyMetadata(null, OnFieldChanged));

    public static TableField? GetField(DependencyObject d) => (TableField?)d.GetValue(FieldProperty);
    public static void SetField(DependencyObject d, TableField? value) => d.SetValue(FieldProperty, value);

    private static void OnFieldChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not DataGrid grid || e.NewValue is not TableField field) return;
        grid.Columns.Clear();
        foreach (var column in field.Columns)
        {
            var binding = new Binding(column.Property.Name) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged };
            DataGridColumn gridColumn = column.Property.PropertyType == typeof(bool)
                ? new DataGridCheckBoxColumn { Binding = binding }
                : column.ChoicesSource is { } source
                    ? ChoiceColumn(binding, new[] { "" }.Concat(field.Choices.Get(source)).ToList())
                    : new DataGridTextColumn { Binding = binding };
            gridColumn.Header = column.Header;
            // Names are short; IDs, matches and curve points need more room.
            gridColumn.Width = new DataGridLength(column.Property.Name == "Name" ? 1 : 2, DataGridLengthUnitType.Star);
            grid.Columns.Add(gridColumn);
        }
        grid.CellEditEnding -= OnEdited;
        grid.CellEditEnding += OnEdited;
    }

    /// <summary>
    /// A drop-down column built from a plain ComboBox so it picks up the app theme; DataGridComboBoxColumn's
    /// own editor isn't themed and showed its items as white text on a white list.
    /// </summary>
    private static DataGridTemplateColumn ChoiceColumn(Binding binding, IReadOnlyList<string> options)
    {
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, binding);
        text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        text.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 0, 4, 0));

        var combo = new FrameworkElementFactory(typeof(ComboBox));
        combo.SetValue(ItemsControl.ItemsSourceProperty, options);
        combo.SetBinding(Selector.SelectedItemProperty, binding);
        combo.SetValue(ComboBox.IsDropDownOpenProperty, true);

        return new DataGridTemplateColumn
        {
            CellTemplate = new DataTemplate { VisualTree = text },
            CellEditingTemplate = new DataTemplate { VisualTree = combo },
        };
    }

    private static void OnEdited(object? sender, DataGridCellEditEndingEventArgs e)
    {
        if (sender is DataGrid grid && GetField(grid) is { } field)
            grid.Dispatcher.BeginInvoke(field.MarkEdited);
    }
}
