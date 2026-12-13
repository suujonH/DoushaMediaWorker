using System.Collections.Concurrent;
using System.Text.Json;
using DoushaMediaWorker.Infrastructure;
using DoushaMediaWorker.Jobs;
using DoushaMediaWorker.Media;
using DoushaMediaWorker.Protocol;
using DoushaMediaWorker.Update;

namespace DoushaMediaWorker;

/// <summary>The worker loop: register, heartbeat every 15 s, claim jobs into free slots, swap updates between jobs.</summary>
public sealed class WorkerHost(WorkerOptions options, string configPath, FfmpegPaths ffmpeg, IReadOnlyList<string> args)
{
    static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);

    readonly HttpClient apiHttp = new() { Timeout = TimeSpan.FromSeconds(60) };
    readonly HttpClient downloadHttp = new() { Timeout = Timeout.InfiniteTimeSpan };
    readonly ConcurrentDictionary<string, Task> running = new();
    readonly SemaphoreSlim wake = new(0);
    readonly SemaphoreSlim registerGate = new(1, 1);
    int? serverSlots;
    PendingCompletions pending = null!;

    string JobsRoot => Path.Combine(options.EffectiveWorkDir, "jobs");

    int Slots => serverSlots is > 0 ? serverSlots.Value : options.EffectiveSlots;

    public bool Busy => !running.IsEmpty;

    /// <summary>Runs until stopping; returns true when it stopped to restart into an update.</summary>
    public async Task<bool> RunAsync(CancellationToken stopping)
    {
        var dispatch = new DispatchClient(apiHttp, options.Server!) { Token = options.Token };
        pending = new PendingCompletions(dispatch,
            () => !string.IsNullOrEmpty(options.ReportUrl) && !string.IsNullOrEmpty(options.Token)
                ? new ReportClient(apiHttp, options.ReportUrl, options.Token)
                : null,
            JobsRoot);
        var runner = new JobRunner(dispatch, downloadHttp, ffmpeg, pending);
        ProcessRunner.CpuLimit = options.CpuLimit;
        Directory.CreateDirectory(JobsRoot);
        if (options.KeepAwake) SleepGuard.Start(() => Busy);

        Updater? updater = null;
        if (options.AutoUpdate)
        {
            updater = new Updater(apiHttp, options.UpdateRepo, TimeSpan.FromMinutes(Math.Max(1, options.UpdateIntervalMinutes)));
            _ = updater.LoopAsync(stopping);
        }

        await EnsureRegisteredAsync(dispatch, force: false, stopping).ConfigureAwait(false);
        Log.Info($"Worker {options.EffectiveName} 已连接 {options.Server}，槽位 {Slots}，版本 {Updater.CurrentVersion}");

        PurgeStale();
        pending.Restore();
        ResumeLocalJobs(runner, stopping);
        _ = HeartbeatLoopAsync(dispatch, stopping);
        _ = RetryLoopAsync(stopping);

        while (!stopping.IsCancellationRequested)
        {
            if (updater?.Staged is not null)
            {
                // Drain: take no new jobs, swap once the last one is done.
                if (running.IsEmpty)
                {
                    updater.SwapAndRestart(args);
                    return true;
                }
            }
            else if (running.Count < Slots)
            {
                try
                {
                    var job = await dispatch.ClaimAsync(Slots - running.Count, stopping).ConfigureAwait(false);
                    if (job is not null)
                    {
                        Start(runner, job, stopping);
                        continue;
                    }
                }
                catch (UnauthorizedException)
                {
                    await EnsureRegisteredAsync(dispatch, force: true, stopping).ConfigureAwait(false);
                    continue;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    Log.Warn("领取任务失败", e);
                }
            }

            try
            {
                await wake.WaitAsync(TimeSpan.FromSeconds(Math.Max(2, options.PollSeconds)), stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        Log.Info("正在停止，等待任务保存进度");
        await Task.WhenAll(running.Values).ConfigureAwait(false);
        return false;
    }

    void Start(JobRunner runner, Job job, CancellationToken stopping)
    {
        var dir = JobRunner.DirectoryFor(JobsRoot, job);
        var task = Task.Run(async () =>
        {
            try
            {
                await runner.RunAsync(job, dir, stopping).ConfigureAwait(false);
            }
            finally
            {
                running.TryRemove(job.Id, out _);
                wake.Release();
            }
        }, CancellationToken.None);
        running.TryAdd(job.Id, task);
    }

    /// <summary>Jobs left by a crash or stop carry on; the server answers 409 if they were reclaimed meanwhile.</summary>
    void ResumeLocalJobs(JobRunner runner, CancellationToken stopping)
    {
        foreach (var dir in Directory.EnumerateDirectories(JobsRoot))
        {
            var file = Path.Combine(dir, JobRunner.JobFile);
            if (!File.Exists(file) || File.Exists(Path.Combine(dir, PendingCompletions.CompleteFile))
                || File.Exists(Path.Combine(dir, PendingCompletions.FailFile))) continue;
            try
            {
                var job = JsonSerializer.Deserialize<Job>(File.ReadAllText(file), Json.Options);
                if (job is null || running.ContainsKey(job.Id)) continue;
                Log.Info($"继续未完成的任务 {job.Id}");
                Start(runner, job, stopping);
            }
            catch (JsonException e)
            {
                Log.Warn($"无法读取 {file}", e);
            }
        }
    }

    /// <summary>Removes job directories untouched for 3 days (sources of jobs that went elsewhere).</summary>
    void PurgeStale()
    {
        foreach (var dir in Directory.EnumerateDirectories(JobsRoot))
        {
            if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir) < TimeSpan.FromDays(3)) continue;
            // A finished upload waiting to be confirmed must survive a long MediaCenter outage.
            if (File.Exists(Path.Combine(dir, PendingCompletions.CompleteFile))
                || File.Exists(Path.Combine(dir, PendingCompletions.FailFile))) continue;
            try
            {
                Directory.Delete(dir, true);
                Log.Info($"清理过期工作目录 {dir}");
            }
            catch (IOException)
            {
            }
        }
    }

    async Task HeartbeatLoopAsync(DispatchClient dispatch, CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                var response = await dispatch.HeartbeatAsync(
                    new HeartbeatRequest(Slots, running.Keys.Union(pending.JobIds).ToList(), HostProbe.Read(), Updater.CurrentVersion), stopping).ConfigureAwait(false);
                if (response?.Settings is { } settings)
                {
                    if (settings.MaxSlots is > 0 && settings.MaxSlots != serverSlots)
                    {
                        serverSlots = settings.MaxSlots;
                        Log.Info($"服务器设定槽位 {serverSlots}");
                        wake.Release();
                    }

                    if (settings.CpuLimit is > 0 and var cpu && cpu != ProcessRunner.CpuLimit)
                    {
                        ProcessRunner.CpuLimit = Math.Clamp(cpu, 10, 100);
                        Log.Info($"服务器设定 CPU 上限 {ProcessRunner.CpuLimit}%");
                    }

                    if (settings.ReportUrl != options.ReportUrl)
                    {
                        options.ReportUrl = settings.ReportUrl;
                        options.Save(configPath);
                        Log.Info(settings.ReportUrl is null ? "后端报告地址已清除" : $"后端报告地址 {settings.ReportUrl}");
                    }
                }
            }
            catch (UnauthorizedException)
            {
                await EnsureRegisteredAsync(dispatch, force: true, stopping).ConfigureAwait(false);
                continue;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Log.Warn("心跳失败", e);
            }

            try
            {
                await Task.Delay(HeartbeatInterval, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Delivers pending results right away, then retries once a minute.</summary>
    async Task RetryLoopAsync(CancellationToken stopping)
    {
        var first = true;
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                if (!first) await Task.Delay(TimeSpan.FromSeconds(60), stopping).ConfigureAwait(false);
                first = false;
                await pending.RetryAllAsync(stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                Log.Warn("重试提交任务结果失败", e);
            }
        }
    }

    async Task EnsureRegisteredAsync(DispatchClient dispatch, bool force, CancellationToken stopping)
    {
        var rejected = dispatch.Token;
        await registerGate.WaitAsync(stopping).ConfigureAwait(false);
        try
        {
            if (!force && options.Token is not null) return;
            if (force && dispatch.Token != rejected) return; // the other loop has registered meanwhile

            if (string.IsNullOrEmpty(options.JoinSecret)) throw new InvalidOperationException("令牌失效且没有加入密钥，请用 --join 重新加入");

            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var response = await dispatch.RegisterAsync(
                        new RegisterRequest(options.JoinSecret, options.EffectiveName, HostProbe.Read()), stopping).ConfigureAwait(false);
                    options.WorkerId = response.WorkerId;
                    options.Token = response.Token;
                    dispatch.Token = response.Token;
                    options.Save(configPath);
                    Log.Info($"已注册，WorkerId = {response.WorkerId}");
                    return;
                }
                catch (HttpRequestException e) when (e.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                {
                    throw new InvalidOperationException("加入密钥被拒绝，请检查 --join", e);
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !stopping.IsCancellationRequested)
                {
                    Log.Warn($"注册失败，{Math.Min(60, attempt * 5)} 秒后重试", e);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, attempt * 5)), stopping).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            registerGate.Release();
        }
    }
}
