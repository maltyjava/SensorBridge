using Avalonia.Controls;
using SensorBridge.App.ViewModels;

namespace SensorBridge.App.Views;

public partial class LogsView : UserControl
{
    private LogsViewModel? _subscribed;

    public LogsView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) =>
        {
            _subscribed = DataContext as LogsViewModel;
            if (_subscribed is not null) _subscribed.LinesAdded += ScrollToEnd;
            ScrollToEnd();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (_subscribed is not null) _subscribed.LinesAdded -= ScrollToEnd;
            _subscribed = null;
        };
    }

    private void ScrollToEnd()
    {
        if (DataContext is LogsViewModel { AutoScroll: true, View.Count: > 0 } vm) Lines.ScrollIntoView(vm.View.Count - 1);
    }
}
