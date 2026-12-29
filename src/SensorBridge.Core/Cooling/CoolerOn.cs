namespace SensorBridge.Core.Cooling;

/// <summary>
/// Turns the cooler on at a chosen speed and verifies the Llano firmware actually turned on.
/// Right after boot or USB resume, HID SetFeature can succeed while the controller ignores the first ON report.
/// </summary>
public static class CoolerOn
{
    private const int VerifyPolls = 3;

    public static async Task<bool> EnsureAsync(
        Func<bool> sendOn,
        Func<bool> sendSpeed,
        Func<CoolerStatus?> poll,
        Func<TimeSpan, CancellationToken, Task> delay,
        int attempts,
        bool verifyOn,
        CancellationToken ct)
    {
        for (var attempt = 1; attempt <= attempts; attempt++)
        {
            if (ct.IsCancellationRequested) return false;
            if (sendOn())
            {
                await delay(TimeSpan.FromMilliseconds(80), ct);
                if (ct.IsCancellationRequested) return false;
                if (sendSpeed())
                {
                    if (!verifyOn) return true;
                    for (var check = 0; check < VerifyPolls; check++)
                    {
                        await delay(TimeSpan.FromMilliseconds(120), ct);
                        if (ct.IsCancellationRequested) return false;
                        var status = poll();
                        if (status is { IsOn: true }) return true;
                        if (status is null) break;
                    }
                }
            }
            if (attempt < attempts)
                await delay(TimeSpan.FromSeconds(1), ct);
        }
        return false;
    }
}
