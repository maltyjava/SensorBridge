namespace SensorBridge.Core.Cooling;

public enum StandbyAction { Keep, TurnOff, TurnOn }

/// <summary>
/// Decides what the cooler does in Modern Standby. Windows enters it whenever the screen goes off, even if the PC is
/// still working hard, so the cooler only stops once the PC has cooled down, and comes back if it heats up again.
/// </summary>
public static class StandbyCooling
{
    public const double OffBelowCelsius = 65;
    public const double OnAboveCelsius = 85;

    /// <summary>How many temperatures to average; it also keeps a screen that only blinks off from stopping the fan.</summary>
    public const int Samples = 5;

    /// <summary>Without any temperature there is nothing to wait for, so stop after this long.</summary>
    public static readonly TimeSpan OffWithoutTemperatureAfter = TimeSpan.FromMinutes(1);

    /// <param name="turnedOffHere">True if the cooler is off because of this standby, not because someone wanted it off.</param>
    /// <param name="temperatures">The latest temperatures read since standby began.</param>
    public static StandbyAction Decide(bool isOn, bool turnedOffHere, IReadOnlyCollection<double> temperatures, TimeSpan inStandby)
    {
        if (temperatures.Count == 0)
            return isOn && inStandby >= OffWithoutTemperatureAfter ? StandbyAction.TurnOff : StandbyAction.Keep;
        if (temperatures.Count < Samples) return StandbyAction.Keep;
        var average = temperatures.Average();
        if (isOn) return average < OffBelowCelsius ? StandbyAction.TurnOff : StandbyAction.Keep;
        return turnedOffHere && average >= OnAboveCelsius ? StandbyAction.TurnOn : StandbyAction.Keep;
    }
}
