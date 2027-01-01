using MiningFleet.Agent;

namespace MiningFleet.Console.Tests;

public sealed class LinuxTemperatureTests
{
    [Fact]
    public void ReadsCpuPackageAndGpuEdgeWithoutTakingNvmeOrHotspot()
    {
        using var root = new TempDirectory();
        Chip(root, 0, "nvme", "Composite", "68000");
        var cpu = Chip(root, 1, "coretemp", "Package id 0", "52000");
        File.WriteAllText(Path.Combine(cpu, "temp2_label"), "Core 0");
        File.WriteAllText(Path.Combine(cpu, "temp2_input"), "55000");
        var gpu = Chip(root, 2, "amdgpu", "edge", "47000");
        File.WriteAllText(Path.Combine(gpu, "temp2_label"), "junction");
        File.WriteAllText(Path.Combine(gpu, "temp2_input"), "73000");

        var result = LinuxTemperatureReader.Read(root.Path);

        Assert.Equal(52, result.Cpu);
        Assert.Equal(47, Assert.Single(result.Gpus).TemperatureC);
    }

    [Fact]
    public void MissingOrInvalidSensorsStayUnknown()
    {
        using var root = new TempDirectory();
        Chip(root, 0, "coretemp", "Package id 0", "invalid");
        Chip(root, 1, "amdgpu", "edge", "-273150");
        Chip(root, 2, "nvme", "Composite", "49000");

        var result = LinuxTemperatureReader.Read(root.Path);

        Assert.Null(result.Cpu);
        Assert.Empty(result.Gpus);
        Assert.Null(LinuxTemperatureReader.Read(Path.Combine(root.Path, "missing")).Cpu);
    }

    [Fact]
    public void AmdCpuPrefersDieTemperatureToControlTemperature()
    {
        using var root = new TempDirectory();
        var cpu = Chip(root, 0, "k10temp", "Tctl", "70000");
        File.WriteAllText(Path.Combine(cpu, "temp2_label"), "Tdie");
        File.WriteAllText(Path.Combine(cpu, "temp2_input"), "60000");
        Assert.Equal(60, LinuxTemperatureReader.Read(root.Path).Cpu);
    }

    private static string Chip(TempDirectory root, int index, string name, string label, string reading)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root.Path, $"hwmon{index}")).FullName;
        File.WriteAllText(Path.Combine(dir, "name"), name);
        File.WriteAllText(Path.Combine(dir, "temp1_label"), label);
        File.WriteAllText(Path.Combine(dir, "temp1_input"), reading);
        return dir;
    }
}
