using System.Globalization;
using MiningFleet.Contracts;

namespace MiningFleet.Agent;

public static class LinuxTemperatureReader
{
    public static (double? Cpu, IReadOnlyList<GpuDto> Gpus) Read(string root = "/sys/class/hwmon")
    {
        double? cpu = null;
        var gpus = new List<GpuDto>();
        foreach (var chip in List(() => Directory.GetDirectories(root, "hwmon*")).Order(StringComparer.Ordinal))
        {
            var driver = ReadText(Path.Combine(chip, "name"));
            switch (driver)
            {
                case "coretemp":
                    var package = ReadChip(chip, label => label.StartsWith("Package id ", StringComparison.Ordinal),
                        label => label.StartsWith("Core ", StringComparison.Ordinal));
                    cpu = Max(cpu, package);
                    break;
                case "k10temp":
                    cpu = Max(cpu, ReadChip(chip, label => label == "Tdie", label => label == "Tctl"));
                    break;
                case "amdgpu":
                    var edge = ReadChip(chip, label => label == "edge");
                    // Older cards can expose only the unlabeled edge channel.
                    if (edge is null && ReadText(Path.Combine(chip, "temp1_label")) is null)
                        edge = ReadTemperature(Path.Combine(chip, "temp1_input"));
                    if (edge is not null)
                        gpus.Add(new GpuDto(driver, edge, null, null, null, null));
                    break;
            }
        }
        return (cpu, gpus);
    }

    private static double? ReadChip(string chip, Func<string, bool> preferred, Func<string, bool>? fallback = null)
    {
        double? first = null, second = null;
        foreach (var input in List(() => Directory.GetFiles(chip, "temp*_input")))
        {
            var label = ReadText(input[..^"_input".Length] + "_label");
            if (label is null) continue;
            if (preferred(label)) first = Max(first, ReadTemperature(input));
            else if (fallback?.Invoke(label) == true) second = Max(second, ReadTemperature(input));
        }
        return first ?? second;
    }

    private static double? ReadTemperature(string path) =>
        int.TryParse(ReadText(path), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
        && value is >= -40_000 and <= 150_000 ? value / 1000.0 : null;

    private static double? Max(double? a, double? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);

    private static string? ReadText(string path)
    {
        try { return File.ReadAllText(path).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string[] List(Func<string[]> read)
    {
        try { return read(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }
}
