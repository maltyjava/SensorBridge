using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace SensorBridge.App.ViewModels;

internal static class Ui
{
    /// <summary>Runs on the UI thread (now if already there).</summary>
    public static void Post(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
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

    public static async Task<bool> ConfirmAsync(string title, string message, string confirm) =>
        await AskAsync(title, message, confirm, "Cancel") == confirm;

    /// <summary>The text of the button that was clicked, or null if the window was closed.</summary>
    public static async Task<string?> AskAsync(string title, string message, params string[] buttons)
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var dialog = new Window
        {
            Title = title, Width = 460, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(24), Spacing = 20,
                Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, bar },
            },
        };
        string? clicked = null;
        var closed = new TaskCompletionSource();
        dialog.Closed += (_, _) => closed.TrySetResult();
        foreach (var text in buttons)
        {
            var button = new Button { Content = text };
            if (text == buttons[0]) button.Classes.Add("accent");
            button.Click += (_, _) =>
            {
                clicked = text;
                dialog.Close();
            };
            bar.Children.Add(button);
        }
        if (App.Current.Window is { IsVisible: true } owner) _ = dialog.ShowDialog(owner);
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.Show();
        }
        await closed.Task;
        return clicked;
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
