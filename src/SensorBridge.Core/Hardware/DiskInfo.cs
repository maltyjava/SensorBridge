namespace SensorBridge.Core.Hardware;

/// <summary>Key matches the sensors' drive: e.g. "/nvme/0" on Linux, "/disk/0" (the disk index) on Windows.</summary>
public sealed record DiskInfo(string Key, string Model, double? FreeGb);
