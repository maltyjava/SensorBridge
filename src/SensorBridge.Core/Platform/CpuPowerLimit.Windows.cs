using System.Runtime.InteropServices;

namespace SensorBridge.Core.Platform;

/// <summary>
/// Intel package power limits (PL1/PL2) through the PawnIO driver, which needs administrator rights. Only the MSR copy
/// is set: PawnIO can't write the MMIO one, so limits above what the firmware put there have no effect.
/// </summary>
public static class CpuPowerLimit
{
    private const string Domain = "MSR";
    private const ulong PowerUnitMsr = 0x606, PackageLimitMsr = 0x610;

    private static readonly Lock Sync = new();
    private static PawnIoModule? _module;
    private static int _powerUnit;
    private static string? _problem;

    /// <summary>Why the limits can't be set here, or null when they can.</summary>
    public static string? Unavailable => Open() is null ? _problem : null;

    /// <summary>
    /// Omen Gaming Hub is running: it checks PL1 every second and puts its own value back, but leaves PL2 alone.
    /// </summary>
    public static bool Pl1IsManaged
    {
        get
        {
            var processes = System.Diagnostics.Process.GetProcessesByName("OmenCommandCenterBackground");
            foreach (var p in processes) p.Dispose();
            return processes.Length > 0;
        }
    }

    public static IReadOnlyList<string> Domains() => Open() is null ? [] : [Domain];

    public static CpuLimits? Read(string domain)
    {
        try { return Open() is { } m ? PackageLimit.Decode(m.ReadMsr(PackageLimitMsr), _powerUnit) : null; }
        catch (IOException) { return null; }
    }

    public static void Write(string domain, CpuLimits limits)
    {
        var module = Open() ?? throw new IOException(_problem);
        lock (Sync)
        {
            var now = module.ReadMsr(PackageLimitMsr);
            if (PackageLimit.IsLocked(now)) throw new IOException("the firmware has locked it until the next restart.");
            var wanted = PackageLimit.With(now, limits, _powerUnit);
            module.WriteMsr(PackageLimitMsr, wanted);
            if (PackageLimit.Decode(module.ReadMsr(PackageLimitMsr), _powerUnit) is var kept && (kept.Pl2 != limits.Pl2 || kept.Pl1 != limits.Pl1 && !Pl1IsManaged))
                throw new IOException($"the CPU kept {kept}.");
        }
    }

    /// <summary>There is nothing to grant on Windows: access comes with administrator rights.</summary>
    public static bool CanWrite() => true;

    /// <summary>Opened once and kept. A failure is tried again next time, e.g. after PawnIO was installed.</summary>
    private static PawnIoModule? Open()
    {
        lock (Sync)
        {
            if (_module is not null) return _module;
            if (!Native.IsElevated) _problem = "The CPU power limit needs SensorBridge to run as administrator.";
            else if (!PawnIo.IsUsable) _problem = "The CPU power limit needs the PawnIO driver.";
            else
            {
                PawnIoModule? module = null;
                try
                {
                    module = PawnIoModule.Load("IntelMSR.bin");
                    _powerUnit = (int)(module.ReadMsr(PowerUnitMsr) & 0xF);
                    module.ReadMsr(PackageLimitMsr);
                    _problem = null;
                    return _module = module;
                }
                catch (Exception ex) when (ex is IOException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                {
                    module?.Dispose();
                    _problem = $"The CPU power limit isn't available on this CPU: {ex.Message}";
                }
            }
            return null;
        }
    }
}

/// <summary>The layout of MSR_PKG_POWER_LIMIT: PL1 in bits 0-14, PL2 in bits 32-46, locked by bit 63.</summary>
internal static class PackageLimit
{
    private const ulong LimitMask = 0x7FFF;

    public static bool IsLocked(ulong value) => value >> 63 == 1;

    public static CpuLimits Decode(ulong value, int powerUnit) => new(Watts(value, powerUnit), Watts(value >> 32, powerUnit));

    /// <summary>Changes only the two limits; the enable, clamp and time window bits stay as the firmware set them.</summary>
    public static ulong With(ulong value, CpuLimits limits, int powerUnit) =>
        value & ~(LimitMask | LimitMask << 32) | Raw(limits.Pl1, powerUnit) | Raw(limits.Pl2, powerUnit) << 32;

    private static int Watts(ulong value, int powerUnit) => (int)Math.Round((value & LimitMask) / (double)(1 << powerUnit));
    private static ulong Raw(int watts, int powerUnit) => Math.Min((ulong)watts << powerUnit, LimitMask);
}

/// <summary>A signed module running in the PawnIO driver.</summary>
internal sealed partial class PawnIoModule : IDisposable
{
    private nint _handle;

    private PawnIoModule(nint handle) => _handle = handle;

    /// <summary>Full path, so an elevated process never picks up a DLL from another folder.</summary>
    private static readonly string LibraryPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", Library);
    private const string Library = "PawnIOLib.dll";

    static PawnIoModule() => NativeLibrary.SetDllImportResolver(typeof(PawnIoModule).Assembly,
        (name, _, _) => name == Library ? NativeLibrary.Load(LibraryPath) : 0);

    public static PawnIoModule Load(string resource)
    {
        using var stream = typeof(PawnIoModule).Assembly.GetManifestResourceStream(resource) ?? throw new IOException($"{resource} is missing.");
        var blob = new byte[stream.Length];
        stream.ReadExactly(blob);

        Check(pawnio_open(out var handle), "PawnIO didn't open");
        var module = new PawnIoModule(handle);
        try { Check(pawnio_load(handle, blob, (nuint)blob.Length), $"PawnIO didn't load {resource}"); }
        catch { module.Dispose(); throw; }
        return module;
    }

    public ulong ReadMsr(ulong register)
    {
        var result = new ulong[1];
        Check(pawnio_execute(_handle, "ioctl_read_msr", [register], 1, result, 1, out _), $"reading register 0x{register:X} failed");
        return result[0];
    }

    public void WriteMsr(ulong register, ulong value) =>
        Check(pawnio_execute(_handle, "ioctl_write_msr", [register, value], 2, [], 0, out _), $"writing register 0x{register:X} failed");

    public void Dispose()
    {
        if (_handle != 0) pawnio_close(_handle);
        _handle = 0;
    }

    private static void Check(int hresult, string what)
    {
        if (hresult < 0) throw new IOException($"{what} (0x{hresult:X8}).");
    }

    [LibraryImport(Library)]
    private static partial int pawnio_open(out nint handle);
    [LibraryImport(Library)]
    private static partial int pawnio_load(nint handle, byte[] blob, nuint size);
    [LibraryImport(Library, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int pawnio_execute(nint handle, string name, ulong[] input, nuint inputCount, ulong[] output, nuint outputCount, out nuint returned);
    [LibraryImport(Library)]
    private static partial int pawnio_close(nint handle);
}
