using System.Globalization;

namespace SensorBridge.Core.Cooling;

public readonly record struct CurvePoint(double Temperature, int Speed);

/// <summary>Temperature → fan speed mapping parsed from "temp:speed, temp:speed, …".</summary>
public sealed class FanCurve
{
    public IReadOnlyList<CurvePoint> Points { get; }

    private FanCurve(IReadOnlyList<CurvePoint> points) => Points = points;

    public static bool TryParse(string? text, out FanCurve curve, out string error)
    {
        curve = null!;
        error = "";
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "no points";
            return false;
        }

        var points = new List<CurvePoint>();
        foreach (var part in text.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pair = part.Split(':', StringSplitOptions.TrimEntries);
            if (pair.Length != 2
                || !double.TryParse(pair[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var temp)
                || !int.TryParse(pair[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var speed))
            {
                error = $"'{part}' is not temperature:speed";
                return false;
            }
            if (speed is < 0 or > 100)
            {
                error = $"speed {speed} must be between 0 and 100";
                return false;
            }
            points.Add(new CurvePoint(temp, speed));
        }

        curve = new FanCurve(points.OrderBy(p => p.Temperature).ToList());
        return true;
    }

    /// <summary>Speed for a temperature: the speed of the highest point at or below it, or a linear blend between points.</summary>
    public int Evaluate(double temperature, bool interpolate)
    {
        var pts = Points;
        if (temperature <= pts[0].Temperature) return pts[0].Speed;
        if (temperature >= pts[^1].Temperature) return pts[^1].Speed;

        for (var i = 1; i < pts.Count; i++)
        {
            if (temperature >= pts[i].Temperature) continue;
            var lo = pts[i - 1];
            if (!interpolate) return lo.Speed;
            var hi = pts[i];
            var t = (temperature - lo.Temperature) / (hi.Temperature - lo.Temperature);
            return (int)Math.Round(lo.Speed + t * (hi.Speed - lo.Speed));
        }
        return pts[^1].Speed;
    }

    /// <summary>
    /// Next speed given the current one: rises as soon as the curve asks for more, but only falls once the
    /// temperature has dropped <paramref name="hysteresis"/> degrees below where the lower speed starts.
    /// </summary>
    public int NextSpeed(int currentSpeed, double temperature, double hysteresis, bool interpolate)
    {
        var wanted = Evaluate(temperature, interpolate);
        if (currentSpeed < 0 || wanted >= currentSpeed) return wanted;
        var withMargin = Evaluate(temperature + hysteresis, interpolate);
        return Math.Max(wanted, Math.Min(currentSpeed, withMargin));
    }
}
