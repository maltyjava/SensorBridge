using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Metadata;

namespace SensorBridge.App.Views;

/// <summary>A card with a setting's label and description, and its editor beside it (or below, when Wide).</summary>
public sealed class FieldCard : Border
{
    private readonly TextBlock _label = new() { FontSize = 14, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _description = new();
    private Control? _editor;

    /// <summary>Styled as a Border, so it gets the card style.</summary>
    protected override Type StyleKeyOverride => typeof(Border);

    public FieldCard()
    {
        Classes.Add("card");
        Margin = new Thickness(0, 0, 0, 8);
        _description.Classes.Add("caption");
        _description.Margin = new Thickness(0, 2, 0, 0);
        _label.Bind(TextBlock.TextProperty, new Binding("Label"));
        _description.Bind(TextBlock.TextProperty, new Binding("Description"));
        _description.Bind(IsVisibleProperty, new Binding("Description") { Converter = Avalonia.Data.Converters.StringConverters.IsNotNullOrEmpty });
    }

    public bool Wide { get; set; }

    [Content]
    public Control? Editor
    {
        get => _editor;
        set
        {
            _editor = value;
            if (value is null) return;
            var header = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { _label, _description } };
            var panel = new DockPanel();
            DockPanel.SetDock(value, Dock.Right);
            if (Wide)
            {
                DockPanel.SetDock(header, Dock.Top);
                header.Margin = new Thickness(0, 0, 0, 8);
                panel.Children.Add(header);
                panel.Children.Add(value);
            }
            else
            {
                value.Margin = new Thickness(16, 0, 0, 0);
                value.VerticalAlignment = VerticalAlignment.Center;
                panel.Children.Add(value);
                panel.Children.Add(header);
            }
            Child = panel;
        }
    }
}

/// <summary>Edits a <see cref="ViewModels.TableField"/>: one row per item, with text boxes, check boxes and drop-downs for [Choices].</summary>
public sealed class TableEditor : UserControl
{
    private readonly StackPanel _rows = new() { Spacing = 4 };
    private ViewModels.TableField? _field;

    public TableEditor()
    {
        Content = _rows;
        DataContextChanged += (_, _) =>
        {
            if (_field is not null) _field.Rows.CollectionChanged -= OnRowsChanged;
            _field = DataContext as ViewModels.TableField;
            if (_field is not null) _field.Rows.CollectionChanged += OnRowsChanged;
            Build();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (_field is not null) _field.Rows.CollectionChanged -= OnRowsChanged;
        };
    }

    private void OnRowsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => Build();

    private Grid Row()
    {
        var grid = new Grid { ColumnSpacing = 6 };
        // Names are short; IDs, matches and curve points need more room.
        foreach (var c in _field!.Columns) grid.ColumnDefinitions.Add(new ColumnDefinition(c.Property.Name == "Name" ? 1 : 2, GridUnitType.Star));
        grid.ColumnDefinitions.Add(new ColumnDefinition(120, GridUnitType.Pixel));
        return grid;
    }

    private static void Put(Grid grid, Control control, int column)
    {
        Grid.SetColumn(control, column);
        grid.Children.Add(control);
    }

    private void Build()
    {
        _rows.Children.Clear();
        if (_field is not { } field) return;

        var header = Row();
        for (var i = 0; i < field.Columns.Count; i++)
        {
            var text = new TextBlock { Text = field.Columns[i].Header };
            text.Classes.Add("caption");
            Put(header, text, i);
        }
        _rows.Children.Add(header);

        foreach (var item in field.Rows.ToList())
        {
            var grid = Row();
            for (var i = 0; i < field.Columns.Count; i++) Put(grid, Cell(field, field.Columns[i], item), i);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            buttons.Children.Add(Button("↑", "Move up", () => Select(field, item).MoveRowUpCommand.Execute(null)));
            buttons.Children.Add(Button("↓", "Move down", () => Select(field, item).MoveRowDownCommand.Execute(null)));
            buttons.Children.Add(Button("✕", "Remove", () => Select(field, item).RemoveRowCommand.Execute(null)));
            Put(grid, buttons, field.Columns.Count);
            _rows.Children.Add(grid);
        }
        var add = Button("Add", null, () => field.AddRowCommand.Execute(null));
        add.Margin = new Thickness(0, 6, 0, 0);
        _rows.Children.Add(add);
    }

    private static ViewModels.TableField Select(ViewModels.TableField field, object item)
    {
        field.SelectedRow = item;
        return field;
    }

    private static Button Button(string text, string? tip, Action click)
    {
        var button = new Button { Content = text };
        if (tip is not null) ToolTip.SetTip(button, tip);
        button.Click += (_, _) => click();
        return button;
    }

    private static Control Cell(ViewModels.TableField field, ViewModels.TableColumn column, object item)
    {
        var property = column.Property;
        var value = property.GetValue(item);
        void Set(object? v)
        {
            if (Equals(v, property.GetValue(item))) return;
            property.SetValue(item, v);
            field.MarkEdited();
        }

        if (property.PropertyType == typeof(bool))
        {
            var check = new CheckBox { IsChecked = value is true };
            check.IsCheckedChanged += (_, _) => Set(check.IsChecked == true);
            return check;
        }
        if (column.ChoicesSource is { } source)
        {
            // A value that is no longer offered stays selectable rather than being silently cleared.
            var current = value as string ?? "";
            var combo = new ComboBox { ItemsSource = new[] { "" }.Concat(field.Choices.Get(source)).Append(current).Distinct().ToList(), SelectedItem = current };
            combo.SelectionChanged += (_, _) => { if (combo.SelectedItem is string s) Set(s); };
            return combo;
        }
        var box = new TextBox { Text = value as string ?? "" };
        box.TextChanged += (_, _) => Set(box.Text ?? "");
        return box;
    }
}
