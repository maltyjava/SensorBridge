using SensorBridge.App.ViewModels;

namespace SensorBridge.App.Views;

public partial class LogsView
{
    private LogsViewModel? _subscribed;

    public LogsView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _subscribed = DataContext as LogsViewModel;
            if (_subscribed is not null) _subscribed.LinesAdded += ScrollToEnd;
            ScrollToEnd();
        };
        Unloaded += (_, _) =>
        {
            if (_subscribed is not null) _subscribed.LinesAdded -= ScrollToEnd;
            _subscribed = null;
        };
    }

    private void ScrollToEnd()
    {
        if (DataContext is not LogsViewModel { AutoScroll: true } || Lines.Items.Count == 0) return;
        Lines.ScrollIntoView(Lines.Items[^1]);
    }
}
