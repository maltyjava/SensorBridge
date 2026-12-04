using SensorBridge.Core.Displays;

namespace SensorBridge.Tests;

public class PlugInGuardTests
{
    private readonly PlugInGuard _guard = new();
    private DateTime _now = new(2026, 12, 4);

    private string[]? Check(string connected, string on, bool multiple = false, int after = 1)
    {
        _now = _now.AddSeconds(after);
        return _guard.Check(connected.Split(' '), on.Split(' ', StringSplitOptions.RemoveEmptyEntries), multiple, "Virtual", "Internal", _now)?.ToArray();
    }

    [Fact]
    public void Dongle_does_not_replace_the_monitor()
    {
        Assert.Null(Check("Monitor Internal", "Monitor"));
        Assert.Equal(["Monitor"], Check("Virtual Monitor Internal", "Virtual")!);
    }

    [Fact]
    public void Multiple_mode_keeps_everything_and_adds_the_dongle()
    {
        Check("Monitor Internal", "Monitor Internal", true);
        Assert.Equal(["Monitor", "Internal", "Virtual"], Check("Virtual Monitor Internal", "Virtual", true)!);
    }

    [Fact]
    public void Layout_applied_a_few_seconds_late_is_still_undone()
    {
        Check("Monitor Internal", "Monitor");
        Assert.Null(Check("Virtual Monitor Internal", "Monitor"));
        Assert.Equal(["Monitor"], Check("Virtual Monitor Internal", "Virtual", after: 5)!);
    }

    [Fact]
    public void Later_changes_are_left_alone()
    {
        Check("Monitor Internal", "Monitor");
        Check("Virtual Monitor Internal", "Monitor");
        Assert.Null(Check("Virtual Monitor Internal", "Virtual", after: 30));
    }

    [Fact]
    public void A_monitor_switched_back_on_still_takes_over()
    {
        Check("Virtual Monitor Internal", "Monitor");
        Check("Virtual Internal", "Virtual");
        Assert.Null(Check("Virtual Monitor Internal", "Monitor"));
    }

    [Fact]
    public void Laptop_screen_alone_still_gives_way()
    {
        Check("Internal", "Internal");
        Assert.Null(Check("Virtual Internal", "Virtual"));
    }

    [Fact]
    public void A_layout_chosen_on_purpose_is_kept()
    {
        Check("Monitor Internal", "Monitor");
        Check("Virtual Monitor Internal", "Monitor");
        _guard.Accept(["Virtual", "Monitor", "Internal"], ["Virtual"]);
        Assert.Null(Check("Virtual Monitor Internal", "Virtual"));
    }

    [Fact]
    public void Nothing_happens_at_startup() => Assert.Null(Check("Virtual Monitor Internal", "Virtual"));
}
