using DoushaMediaWorker;
using DoushaMediaWorker.Infrastructure;
using DoushaMediaWorker.Media;
using DoushaMediaWorker.Update;

Console.OutputEncoding = System.Text.Encoding.UTF8;

CommandLine line;
try
{
    line = CommandLine.Parse(args);
}
catch (Exception e) when (e is ArgumentException or FormatException)
{
    Console.Error.WriteLine(e.Message);
    Console.Error.WriteLine(CommandLine.Usage);
    return 2;
}

if (line.Help)
{
    Console.WriteLine(CommandLine.Usage);
    return 0;
}

if (line.ShowVersion)
{
    Console.WriteLine(Updater.CurrentVersion);
    return 0;
}

var (options, changed) = line.Resolve();
if (changed) options.Save(line.ConfigPath);
Log.SetFile(Path.Combine(options.EffectiveWorkDir, "logs", "worker.log"));
Updater.CleanUp();

using var stopping = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopping.Cancel();
};
using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, ctx =>
{
    ctx.Cancel = true;
    stopping.Cancel();
});

try
{
    using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("dousha-worker/" + Updater.CurrentVersion);
    var ffmpeg = await FfmpegInstaller.EnsureAsync(options.EffectiveFfmpegDir, options.FfmpegUrl, line.InstallFfmpegOnly, http, stopping.Token);
    Log.Info($"ffmpeg: {ffmpeg.Ffmpeg}");
    if (line.InstallFfmpegOnly) return 0;

    if (string.IsNullOrEmpty(options.Server) || (options.Token is null && string.IsNullOrEmpty(options.JoinSecret)))
    {
        Console.Error.WriteLine("尚未加入服务器。");
        Console.Error.WriteLine(CommandLine.Usage);
        return 2;
    }

    var host = new WorkerHost(options, line.ConfigPath, ffmpeg, args);
    await host.RunAsync(stopping.Token);
    return 0;
}
catch (OperationCanceledException) when (stopping.IsCancellationRequested)
{
    return 0;
}
catch (Exception e)
{
    Log.Error("Worker 停止", e);
    return 1;
}
