using System.Diagnostics;

namespace SensorBridge.App.Services;

/// <summary>
/// Makes the downloaded AppImage a proper install: the first time it runs from anywhere else (e.g. Downloads) it
/// copies itself to ~/.local/bin, adds the app menu entry and icon, turns on "Start at sign-in" for the copy and starts it. Velopack then updates that copy in place. Every start keeps the menu entry pointing at it.
/// </summary>
internal static class DesktopInstall
{
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static string DataHome => Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } d ? d : Path.Combine(Home, ".local/share");

    public static string Target => Path.Combine(Home, ".local/bin/SensorBridge.AppImage");
    private static string DesktopFile => Path.Combine(DataHome, "applications/sensorbridge.desktop");
    private static string IconFile => Path.Combine(DataHome, "icons/hicolor/512x512/apps/sensorbridge.png");

    /// <summary>True when this copy handed over to the installed one and should exit.</summary>
    public static bool Run(StartupOptions options)
    {
        var image = Environment.GetEnvironmentVariable("APPIMAGE");
        if (string.IsNullOrEmpty(image) || options.DataDirectory is not null || !File.Exists(image)) return false;
        try
        {
            if (Path.GetFullPath(image) != Target)
            {
                Install(image);
                // Done here, not by the copy started below: that one can be killed before it gets that far.
                new AutostartService().Enable(Target);
                StartInstalled();
                return true;
            }
            WriteMenuEntry();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine($"SensorBridge couldn't install itself to {Target}: {ex.Message}");
        }
        return false;
    }

    /// <summary>
    /// Starts the installed copy as its own transient systemd unit, so it outlives whatever started this one: the
    /// installer's terminal is a unit that systemd ends, with everything still in it, when the window closes.
    /// systemd-run also starts it with the session's environment rather than this copy's AppImage variables.
    /// </summary>
    private static void StartInstalled()
    {
        try
        {
            using var run = Process.Start(new ProcessStartInfo("systemd-run", ["--user", "--collect", "--quiet", Target, StartupOptions.HandOffFlag]) { UseShellExecute = false });
            if (run is not null && run.WaitForExit(10_000) && run.ExitCode == 0) return;
        }
        catch (System.ComponentModel.Win32Exception) { }
        var start = new ProcessStartInfo(Target, [StartupOptions.HandOffFlag]) { UseShellExecute = false };
        // Nothing may point into this copy's mount, which goes away when it exits.
        var mount = Environment.GetEnvironmentVariable("APPDIR");
        foreach (var name in start.Environment.Keys.ToList())
            if (name is "APPIMAGE" or "APPDIR" or "ARGV0" or "OWD"
                || (!string.IsNullOrEmpty(mount) && start.Environment[name]?.Contains(mount) == true))
                start.Environment.Remove(name);
        Process.Start(start);
    }

    private static void Install(string image)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Target)!);
        // Copy, then rename over the old file: a running older copy keeps its own file until it exits.
        var temp = Target + ".new";
        File.Copy(image, temp, overwrite: true);
        File.SetUnixFileMode(temp, (UnixFileMode)0b111_101_101);
        File.Move(temp, Target, overwrite: true);
        WriteMenuEntry();
    }

    /// <summary>The app menu entry and its icon, rewritten only when they changed.</summary>
    private static void WriteMenuEntry()
    {
        var entry = $"""
            [Desktop Entry]
            Type=Application
            Name=SensorBridge
            Comment=PC sensors and controls for Home Assistant
            Exec="{Target}"
            Icon=sensorbridge
            Terminal=false
            Categories=Utility;System;
            StartupWMClass=SensorBridge

            """;
        var changed = WriteIfDifferent(DesktopFile, System.Text.Encoding.UTF8.GetBytes(entry));
        using (var icon = typeof(DesktopInstall).Assembly.GetManifestResourceStream("sensorbridge.png")!)
        using (var bytes = new MemoryStream())
        {
            icon.CopyTo(bytes);
            changed |= WriteIfDifferent(IconFile, bytes.ToArray());
        }
        if (!changed) return;
        // Let the desktop notice the new entry straight away (KDE; other desktops watch the folder).
        try { Process.Start(new ProcessStartInfo("kbuildsycoca6") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true }); }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static bool WriteIfDifferent(string path, byte[] content)
    {
        if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(content)) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return true;
    }
}
