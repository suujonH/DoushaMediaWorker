using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace DoushaMediaWorker.Infrastructure;

public sealed class ProcessFailedException(string message, string log) : Exception(message)
{
    public string Log { get; } = log;
}

/// <summary>Runs ffmpeg/ffprobe at low priority under the CPU limit; kills it on cancellation.</summary>
public static class ProcessRunner
{
    /// <summary>The CPU limit in percent of all cores (10..100), applied as an affinity mask.</summary>
    public static int CpuLimit { get; set; } = 100;

    public sealed record Result(int ExitCode, string StdOut, string StdErrTail);

    public static async Task<Result> RunAsync(string exe, IEnumerable<string> args, CancellationToken ct,
        Action<string>? onStdOutLine = null, bool captureStdOut = true, bool lowPriority = true, int stderrTailLines = 200)
    {
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) start.ArgumentList.Add(a);

        using var process = new Process { StartInfo = start };
        var stdout = new StringBuilder();
        var tail = new Queue<string>();
        var gate = new Lock();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            onStdOutLine?.Invoke(e.Data);
            if (captureStdOut) lock (gate) stdout.AppendLine(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (gate)
            {
                tail.Enqueue(e.Data);
                while (tail.Count > stderrTailLines) tail.Dequeue();
            }
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (lowPriority) Lower(process);

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            throw;
        }

        lock (gate) return new Result(process.ExitCode, stdout.ToString(), string.Join('\n', tail));
    }

    /// <summary>Runs and throws with the stderr tail when the exit code is not 0.</summary>
    public static async Task<Result> RunCheckedAsync(string exe, IEnumerable<string> args, CancellationToken ct,
        Action<string>? onStdOutLine = null, bool captureStdOut = true)
    {
        var list = args.ToList();
        var result = await RunAsync(exe, list, ct, onStdOutLine, captureStdOut).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            var last = result.StdErrTail.Split('\n').LastOrDefault(l => l.Trim().Length > 0) ?? "";
            throw new ProcessFailedException($"{Path.GetFileNameWithoutExtension(exe)} 退出码 {result.ExitCode}: {last}",
                $"{exe} {string.Join(' ', list.Select(Quote))}\n{result.StdErrTail}");
        }

        return result;
    }

    static string Quote(string s) => s.Contains(' ') || s.Length == 0 ? $"\"{s}\"" : s;

    static void Lower(Process process)
    {
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
            var cores = Math.Min(Environment.ProcessorCount, 64);
            var allowed = Math.Clamp((int)Math.Ceiling(CpuLimit / 100.0 * cores), 1, cores);
            if (allowed < cores && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()))
                process.ProcessorAffinity = (IntPtr)unchecked((long)((1UL << allowed) - 1));
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Exited already, or not allowed here.
        }
    }
}
