using System.Runtime.CompilerServices;
using MiningFleet.Contracts;

namespace MiningFleet.Agent;

public sealed class HardwareService : IDisposable
{
    private readonly MinerConfigStore _config;
    private readonly Func<CancellationToken, Task<HardwareDto>>? _readWindows;
    private readonly IDisposable? _windows;

    public HardwareService(MinerConfigStore config, ILogger<HardwareService> log)
    {
        _config = config;
        if (OperatingSystem.IsWindows())
            (_readWindows, _windows) = CreateWindowsReader(config, log);
    }

    // Keep references to the optional Windows sensor library out of the Linux startup path.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (Func<CancellationToken, Task<HardwareDto>>, IDisposable) CreateWindowsReader(
        MinerConfigStore config, ILogger<HardwareService> log)
    {
        var reader = new WindowsHardwareService(config, log);
        return (reader.ReadAsync, reader);
    }

    public Task<HardwareDto> ReadAsync(CancellationToken ct)
    {
        if (_readWindows is not null)
            return _readWindows(ct);

        ct.ThrowIfCancellationRequested();
        var (cpu, gpus) = OperatingSystem.IsLinux() ? LinuxTemperatureReader.Read() : (null, []);
        return Task.FromResult(new HardwareDto
        {
            CpuName = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
            LogicalCores = Environment.ProcessorCount,
            CpuTemperatureC = cpu,
            Gpus = gpus,
            EstimatedPowerWatts = _config.Current.PowerFallbackWatts,
            PowerIsMeasured = false,
            SensorNotice = cpu is null && gpus.Count == 0 ? "No supported temperature sensors were found." : null,
        });
    }

    public static bool IsElevated()
    {
        if (!OperatingSystem.IsWindows())
            return Environment.UserName == "root";
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose() => _windows?.Dispose();
}
