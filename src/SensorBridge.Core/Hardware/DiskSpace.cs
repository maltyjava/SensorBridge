using System.Management;

namespace SensorBridge.Core.Hardware;

public sealed record DiskInfo(int Index, string Model, double FreeGb);

/// <summary>Free space per physical disk (sum of its volumes), via WMI. Works without administrator rights.</summary>
public static class DiskSpace
{
    public static IReadOnlyList<DiskInfo> Query()
    {
        var disks = new List<DiskInfo>();
        using var searcher = new ManagementObjectSearcher("SELECT DeviceID, Index, Model FROM Win32_DiskDrive");
        foreach (var drive in searcher.Get().Cast<ManagementObject>())
        {
            using (drive)
            {
                double freeBytes = 0;
                foreach (var partition in drive.GetRelated("Win32_DiskPartition").Cast<ManagementObject>())
                {
                    using (partition)
                    {
                        foreach (var volume in partition.GetRelated("Win32_LogicalDisk").Cast<ManagementObject>())
                        {
                            using (volume) freeBytes += Convert.ToDouble(volume["FreeSpace"] ?? 0);
                        }
                    }
                }
                disks.Add(new DiskInfo(Convert.ToInt32(drive["Index"] ?? 0), (drive["Model"] as string ?? "").Trim(), freeBytes / (1024d * 1024 * 1024)));
            }
        }
        return disks.OrderBy(d => d.Index).ToList();
    }
}
