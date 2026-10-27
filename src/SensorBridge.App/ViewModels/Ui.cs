using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace SensorBridge.App.ViewModels;

internal static class Ui
{
    /// <summary>Runs on the UI thread (now if already there).</summary>
    public static void Post(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        if (dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }

    /// <summary>Starts background work from a UI event and logs failures instead of crashing.</summary>
    public static void Fire(Func<Task> work, string what)
    {
        _ = Task.Run(async () =>
        {
            try { await work(); }
            catch (Exception ex) { App.Services.GetRequiredService<ILogger<App>>().LogError(ex, "{Action} failed", what); }
        });
    }

    public static async Task<bool> ConfirmAsync(string title, string message, string confirm)
    {
        var box = new Wpf.Ui.Controls.MessageBox
        {
            Title = title,
            Content = message,
            PrimaryButtonText = confirm,
            CloseButtonText = "Cancel",
        };
        return await box.ShowDialogAsync() == Wpf.Ui.Controls.MessageBoxResult.Primary;
    }
}

/// <summary>Delays an action until input settles (e.g. while a slider is being dragged).</summary>
internal sealed class Debouncer(TimeSpan delay)
{
    private CancellationTokenSource? _cts;

    public void Run(Func<Task> action, string what)
    {
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, cts.Token);
                await action();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { App.Services.GetRequiredService<ILogger<App>>().LogError(ex, "{Action} failed", what); }
        });
    }
}
