using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using SensorBridge.App.ViewModels;

namespace SensorBridge.App.Views;

public partial class SensorsView : UserControl
{
    public SensorsView() => InitializeComponent();

    /// <summary>Clicking a row opens or closes its graph; the Publish box keeps its own click.</summary>
    private void OnRowTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual v && v.FindAncestorOfType<CheckBox>(includeSelf: true) is not null) return;
        if (sender is Control { DataContext: SensorRow row }) row.IsExpanded = !row.IsExpanded;
    }
}
