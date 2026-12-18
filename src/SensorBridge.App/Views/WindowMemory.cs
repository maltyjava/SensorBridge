using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using SensorBridge.Core.Settings;

namespace SensorBridge.App.Views;

/// <summary>
/// Opens the window at the size and place it had last time, and keeps them up to date. The window is kept within the
/// screen: one that is no longer on any screen (a monitor was unplugged) is centred.
/// </summary>
public sealed class WindowMemory
{
    private readonly Window _window;
    private readonly RuntimeStateStore _state;
    /// <summary>The size and place while neither maximised nor minimised.</summary>
    private readonly WindowPlacement _normal = new();
    private bool _capturing;

    public WindowMemory(Window window, RuntimeStateStore state)
    {
        _window = window;
        _state = state;
        if (state.Read(s => s.Window) is { Width: > 0, Height: > 0 } saved)
        {
            (_normal.Width, _normal.Height, _normal.X, _normal.Y) = (saved.Width, saved.Height, saved.X, saved.Y);
            window.Width = Math.Max(window.MinWidth, saved.Width);
            window.Height = Math.Max(window.MinHeight, saved.Height);
            if (saved is { X: { } x, Y: { } y })
            {
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Position = new PixelPoint(x, y);
            }
        }
        var maximize = state.Read(s => s.Window?.Maximized == true);
        var opened = false;
        window.Opened += (_, _) =>
        {
            if (opened) return; // also raised when it comes back from the tray
            opened = true;
            FitToScreen();
            // Only now, so that un-maximising goes back to the size and place set above.
            if (maximize) window.WindowState = WindowState.Maximized;
        };
        window.PropertyChanged += (_, e) => { if (e.Property == TopLevel.ClientSizeProperty) CaptureSoon(); };
        window.PositionChanged += (_, _) => CaptureSoon();
    }

    /// <summary>When maximising, the new size and place arrive before the new state, so look once that has settled.</summary>
    private void CaptureSoon()
    {
        if (_capturing) return;
        _capturing = true;
        Dispatcher.UIThread.Post(() =>
        {
            _capturing = false;
            Capture();
        }, DispatcherPriority.Background);
    }

    private void Capture()
    {
        if (!_window.IsVisible || _window.WindowState != WindowState.Normal || _window.ClientSize is not { Width: > 0, Height: > 0 } size) return;
        (_normal.Width, _normal.Height) = (size.Width, size.Height);
        (_normal.X, _normal.Y) = (_window.Position.X, _window.Position.Y);
    }

    public void Save()
    {
        Capture();
        if (_normal.Width <= 0 || _normal.Height <= 0) return;
        var now = new WindowPlacement
        {
            Width = _normal.Width, Height = _normal.Height, X = _normal.X, Y = _normal.Y,
            // A minimised window keeps what it was before.
            Maximized = _window.WindowState == WindowState.Minimized
                ? _state.Read(s => s.Window?.Maximized == true)
                : _window.WindowState == WindowState.Maximized,
        };
        _state.Update(s => s.Window = now);
    }

    private void FitToScreen()
    {
        var screens = _window.Screens;
        var scaling = _window.DesktopScaling;
        var frame = _window.FrameSize ?? _window.ClientSize;
        var at = _window.Position;
        // Enough of the title bar has to be on a screen to grab it.
        var titleBar = new PixelRect(at, new PixelSize((int)(frame.Width * scaling), (int)(40 * scaling)));
        var onScreen = screens.All.FirstOrDefault(s => s.WorkingArea.Intersect(titleBar) is { Width: >= 100, Height: > 0 });
        if ((onScreen ?? screens.Primary ?? screens.All.FirstOrDefault()) is not { } screen) return;

        var area = screen.WorkingArea;
        var extra = frame.Height - _window.ClientSize.Height;
        var width = Math.Max(_window.MinWidth, Math.Min(_window.ClientSize.Width, area.Width / scaling));
        var height = Math.Max(_window.MinHeight, Math.Min(_window.ClientSize.Height, area.Height / scaling - extra));
        if (width < _window.ClientSize.Width - 0.5) _window.Width = width;
        if (height < _window.ClientSize.Height - 0.5) _window.Height = height;

        var full = new PixelSize((int)(width * scaling), (int)((height + extra) * scaling));
        if (onScreen is null)
            _window.Position = new PixelPoint(area.X + Math.Max(0, (area.Width - full.Width) / 2), area.Y + Math.Max(0, (area.Height - full.Height) / 2));
        else if (at.Y < area.Y)
            _window.Position = new PixelPoint(at.X, area.Y);
    }
}
