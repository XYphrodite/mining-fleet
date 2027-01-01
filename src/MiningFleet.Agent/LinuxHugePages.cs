using System.ComponentModel;
using System.Diagnostics;
using MiningFleet.Contracts;

namespace MiningFleet.Agent;

internal static class LinuxHugePages
{
    private const string Helper = "/usr/local/sbin/mining-fleet-hugepages";

    public static async Task<CommandResultDto> ApplyAsync(string token)
    {
        if (!OperatingSystem.IsLinux())
            return CommandResultDto.Failure("This Huge Pages profile is for Linux only.");
        if (string.IsNullOrWhiteSpace(token) || token.StartsWith("CHANGE-ME", StringComparison.OrdinalIgnoreCase))
            return CommandResultDto.Failure("Configure a private fleet token before enabling Huge Pages.");
        if (!File.Exists(Helper))
            return CommandResultDto.Failure("Install the root-owned Huge Pages helper and its restricted sudo rule on this node first.");

        try
        {
            using var process = Process.Start(new ProcessStartInfo("/usr/bin/sudo")
            {
                ArgumentList = { "-n", "--", Helper },
                UseShellExecute = false,
                RedirectStandardError = true,
            });
            if (process is null) return CommandResultDto.Failure("Could not start the Huge Pages helper.");

            // Finish the local transaction even if the HTTP client disconnects.
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode == 0)
                return CommandResultDto.Success("1280 Huge Pages allocated and saved for boot. XMRig was not restarted.");

            var error = (await stderr).Trim();
            return CommandResultDto.Failure(error.Length == 0 ? "Huge Pages helper failed." : error);
        }
        catch (Win32Exception)
        {
            return CommandResultDto.Failure("Could not run sudo for the Huge Pages helper.");
        }
    }
}
