using System.Runtime.InteropServices;
using DoushaMediaWorker.Protocol;

namespace DoushaMediaWorker.Infrastructure;

/// <summary>What the worker tells the server about its machine.</summary>
public static class HostProbe
{
    static HostInfo? cached;

    public static HostInfo Read() => cached ??= new HostInfo
    {
        Hostname = Environment.MachineName,
        Os = RuntimeInformation.OSDescription,
        Cpu = CpuName(),
        Cores = Environment.ProcessorCount,
        Memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
        Gpu = null,
    };

    static string? CpuName()
    {
        try
        {
            if (OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
            {
                var line = File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal));
                return line?[(line.IndexOf(':') + 1)..].Trim();
            }

            if (OperatingSystem.IsWindows())
                return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER");
        }
        catch (IOException)
        {
        }

        return RuntimeInformation.ProcessArchitecture.ToString();
    }
}
