namespace SensorBridge.Core.Cooling;

/// <summary>
/// Turns the cooler off and makes sure it happened. An OFF to a cooler that is already off leaves the Llano firmware half on
/// (fan running, lights off), so it is only sent again if the cooler still says it is on a while later.
/// </summary>
public static class CoolerOff
{
    private const int Attempts = 2;
    private const int ChecksPerAttempt = 8;

    /// <param name="wait">Waits 100 ms between checks.</param>
    /// <returns>True if the cooler says it is off, false if it's still on or can't be reached, null if it took the command but doesn't answer.</returns>
    public static bool? Ensure(Func<CoolerStatus?> poll, Func<bool> sendOff, Action wait)
    {
        var status = poll();
        if (status is { IsOn: false }) return true;
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            if (!sendOff()) return false;
            for (var check = 0; check < ChecksPerAttempt; check++)
            {
                wait();
                status = poll();
                if (status is { IsOn: false }) return true;
            }
            if (status is null) return null;
        }
        return false;
    }
}
