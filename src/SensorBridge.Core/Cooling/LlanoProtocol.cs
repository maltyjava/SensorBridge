namespace SensorBridge.Core.Cooling;

public readonly record struct CoolerStatus(bool IsOn, int Speed);

/// <summary>
/// Llano V12 Ultra HID feature-report protocol. Every command is 8 bytes sent after report ID 0x03;
/// the last byte is 0xFF minus the sum of the others.
/// </summary>
public static class LlanoProtocol
{
    public const byte ReportId = 0x03;

    public static readonly byte[] On = [0x00, 0x03, 0x00, 0x82, 0x00, 0x00, 0x00, 0x7A];
    public static readonly byte[] Off = [0x00, 0x03, 0x01, 0x82, 0x00, 0x00, 0x00, 0x79];
    public static readonly byte[] Poll = [0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x7F];

    public static byte Checksum(ReadOnlySpan<byte> data)
    {
        var sum = 0;
        foreach (var b in data) sum += b;
        return (byte)((0xFF - sum) & 0xFF);
    }

    public static byte[] Speed(int percent)
    {
        var p = (byte)Math.Clamp(percent, 0, 100);
        byte[] payload = [0x01, p, 0x00, 0x82, 0x00, 0x00, 0x00];
        return [.. payload, Checksum(payload)];
    }

    /// <summary>Parses a status report (index 0 is the report ID): byte 2 is the speed, byte 3 is 0 when on.</summary>
    public static CoolerStatus? Parse(ReadOnlySpan<byte> report) =>
        report.Length >= 5 ? new CoolerStatus(report[3] == 0, report[2]) : null;
}
