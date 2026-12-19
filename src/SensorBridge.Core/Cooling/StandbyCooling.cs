namespace SensorBridge.Core.Cooling;

public enum StandbyAction { Keep, TurnOff, TurnOn }

/// <summary>
/// Decides what the cooler does in Modern Standby. Windows enters it whenever the screen goes off, even if the PC is
/// still working hard. The cooler stops at once, but comes back if the PC is or gets hot, until it has cooled down.
/// </summary>
public static class StandbyCooling
{
    public const double OffBelowCelsius = 65;
    public const double OnAboveCelsius = 85;

    /// <summary>How many temperatures to average.</summary>
    public const int Samples = 5;

    /// <summary>Without any temperature there is nothing to wait for, so stop after this long.</summary>
    public static readonly TimeSpan OffWithoutTemperatureAfter = TimeSpan.FromMinutes(1);

    /// <param name="turnedOffHere">True if the cooler is off because of this standby, not because someone wanted it off.</param>
    /// <param name="temperatures">The latest temperatures read since standby began.</param>
    public static StandbyAction Decide(bool isOn, bool turnedOffHere, IReadOnlyCollection<double> temperatures, TimeSpan inStandby)
    {
        if (isOn) return HasCooledDown(temperatures, inStandby) ? StandbyAction.TurnOff : StandbyAction.Keep;
        return turnedOffHere && temperatures.Count >= Samples && temperatures.Average() >= OnAboveCelsius ? StandbyAction.TurnOn : StandbyAction.Keep;
    }

    public static bool HasCooledDown(IReadOnlyCollection<double> temperatures, TimeSpan inStandby) => temperatures.Count == 0
        ? inStandby >= OffWithoutTemperatureAfter
        : temperatures.Count >= Samples && temperatures.Average() < OffBelowCelsius;
}
