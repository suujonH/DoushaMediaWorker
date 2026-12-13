using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.Runtime;
using DoushaMediaWorker.Infrastructure;
using DoushaMediaWorker.Media;
using DoushaMediaWorker.Protocol;
using DoushaMediaWorker.Storage;

namespace DoushaMediaWorker.Jobs;

/// <summary>Runs one job end to end: download, transcode, merge, upload, report, clean up.</summary>
public sealed class JobRunner(DispatchClient dispatch, HttpClient downloadHttp, FfmpegPaths ffmpeg, PendingCompletions pending)
{
    /// <summary>Test seams: the delay between in-process retries, and the download-to-upload pipeline.</summary>
    internal Func<int, TimeSpan>? Backoff { get; init; }

    internal Func<Job, string, ProgressReporter, CancellationToken, Task<Manifest>>? Pipeline { get; init; }

    public const string JobFile = "job.json";
    const string UploadedFile = "uploaded.json";

    /// <summary>The work directory of a job: the same source and plan map to the same directory, so a re-claim resumes.</summary>
    public static string DirectoryFor(string jobsRoot, Job job)
    {
        var plan = JsonSerializer.Serialize(job.Plan, Json.Options);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(plan)))[..8];
        var sha = job.SourceSha256.Length >= 16 ? job.SourceSha256[..16] : job.SourceSha256;
        return Path.Combine(jobsRoot, $"{sha}-{hash}");
    }

    /// <summary>30 s, 1 min, 2 min, 4 min, then 5 min between in-process retries.</summary>
    public static TimeSpan DefaultBackoff(int attempt) => TimeSpan.FromSeconds(Math.Min(300, 30 * Math.Pow(2, Math.Min(attempt, 4))));

    /// <summary>
    /// Network and storage trouble (and timeouts that are not our own cancellation) keep the segments and the job;
    /// a broken source or plan does not.
    /// </summary>
    public static bool IsTransient(Exception e, CancellationToken ours) => e switch
    {
        HttpRequestException or AmazonServiceException or IOException or TimeoutException => true,
        OperationCanceledException => !ours.IsCancellationRequested,
        _ => false,
    };

    /// <summary>
    /// Runs the job. A transient failure while MediaCenter is unreachable keeps the job (slot and heartbeat entry)
    /// and retries it from the kept directory with backoff, until it completes, fails for real or is taken away.
    /// </summary>
    public async Task RunAsync(Job job, string jobDir, CancellationToken stopping)
    {
        for (var attempt = 0; ; attempt++)
        {
            bool retry;
            try
            {
                retry = await RunOnceAsync(job, jobDir, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                Log.Info($"任务 {job.Id} 暂停，下次启动继续");
                return;
            }

            if (!retry) return;
            var delay = (Backoff ?? DefaultBackoff)(attempt);
            Log.Warn($"任务 {job.Id} 遇到网络问题且 MediaCenter 不可达，{delay.TotalSeconds:0} 秒后在本机重试");
            try
            {
                await Task.Delay(delay, stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Log.Info($"任务 {job.Id} 暂停，下次启动继续");
                return;
            }
        }
    }

    /// <summary>One pass over the job; true when it should be retried in-process.</summary>
    async Task<bool> RunOnceAsync(Job job, string jobDir, CancellationToken stopping)
    {
        Directory.CreateDirectory(jobDir);
        File.WriteAllText(Path.Combine(jobDir, JobFile), JsonSerializer.Serialize(job, Json.Options));
        using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var ct = jobCts.Token;
        var reporter = new ProgressReporter(dispatch, job.Id, jobCts);
        Log.Info($"开始任务 {job.Id}（{job.Source.FileName}）");

        try
        {
            var manifest = await (Pipeline ?? PipelineAsync)(job, jobDir, reporter, ct).ConfigureAwait(false);
            await reporter.FlushAsync().ConfigureAwait(false);
            if (await pending.CompleteAsync(job, jobDir, manifest, stopping).ConfigureAwait(false)) Log.Info($"任务 {job.Id} 完成");
            else Log.Warn($"任务 {job.Id} 已完成，等待 MediaCenter 确认");
        }
        catch (JobGoneException)
        {
            Log.Warn($"任务 {job.Id} 已被服务器取消或收回，丢弃");
            Delete(jobDir);
        }
        catch (OperationCanceledException) when (jobCts.IsCancellationRequested && !stopping.IsCancellationRequested)
        {
            Log.Warn($"任务 {job.Id} 已被服务器取消或收回，丢弃");
            Delete(jobDir);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            Log.Info($"任务 {job.Id} 暂停，下次启动继续");
        }
        catch (Exception e)
        {
            Log.Error($"任务 {job.Id} 失败", e);
            var log = e is ProcessFailedException p ? p.Log : e.ToString();
            if (log.Length > PendingCompletions.MaxLog) log = log[^PendingCompletions.MaxLog..];
            var transient = IsTransient(e, stopping);
            // Undeliverable real failures are persisted and retried; their directory must stay.
            switch (await pending.ReportFailAsync(job, jobDir, e.Message, log, stopping, transient).ConfigureAwait(false))
            {
                case FailOutcome.Persisted:
                    return false;
                case FailOutcome.Unreachable:
                    // Transient and MediaCenter unreachable: still this worker's job, keep the directory and try again.
                    return true;
                case FailOutcome.Gone:
                    // Canceled or taken away meanwhile: nobody will retry it here, so nothing is worth keeping.
                    Delete(jobDir);
                    return false;
            }

            // Delivered: a transient failure keeps its directory for the user's retry.
            if (!transient) Delete(jobDir);
        }

        return false;
    }

    async Task<Manifest> PipelineAsync(Job job, string jobDir, ProgressReporter reporter, CancellationToken ct)
    {
        // ---- download ----
        var ext = Path.GetExtension(job.Source.FileName ?? "");
        if (ext.Length is 0 or > 10) ext = ".bin";
        var source = Path.Combine(jobDir, "source" + ext);
        reporter.Report(JobPhase.Downloading, 0, null, force: true);
        await Downloader.DownloadAsync(downloadHttp, job.Source.Url, source, job.SourceSize, job.SourceSha256,
            (done, total, speed) => reporter.Report(JobPhase.Downloading, total > 0 ? 100.0 * done / total : 0, speed), ct).ConfigureAwait(false);

        // ---- transcode + merge ----
        var result = await new Transcoder(ffmpeg).RunAsync(job.Plan, source, jobDir,
            (phase, percent, speed) => reporter.Report(phase, percent, speed), ct).ConfigureAwait(false);

        // ---- upload ----
        reporter.Report(JobPhase.Uploading, 0, null, force: true);
        var files = await UploadAsync(job, jobDir, result, reporter, ct).ConfigureAwait(false);
        var manifest = ManifestBuilder.Build(job, result, files);
        var manifestPath = Path.Combine(result.OutDir, ManifestBuilder.ManifestName);
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, Json.Indented));
        using (var s3 = new S3Uploader(job.Output))
            await s3.UploadAsync(ManifestBuilder.KeyOf(job.Output.Prefix, result.OutDir, manifestPath), manifestPath, null, ct).ConfigureAwait(false);
        return manifest;
    }

    static async Task<List<ManifestFile>> UploadAsync(Job job, string jobDir, TranscodeResult result, ProgressReporter reporter, CancellationToken ct)
    {
        var statePath = Path.Combine(jobDir, UploadedFile);
        var uploaded = File.Exists(statePath)
            ? JsonSerializer.Deserialize<Dictionary<string, ManifestFile>>(File.ReadAllText(statePath), Json.Options) ?? []
            : [];

        var paths = Directory.EnumerateFiles(result.OutDir, "*", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith(".tmp", StringComparison.Ordinal) && Path.GetFileName(f) != ManifestBuilder.ManifestName)
            .Order(StringComparer.Ordinal)
            .ToList();
        var total = paths.Sum(f => new FileInfo(f).Length);
        long done = 0;
        var files = new List<ManifestFile>();
        var started = DateTime.UtcNow;

        using var s3 = new S3Uploader(job.Output);
        foreach (var path in paths)
        {
            var key = ManifestBuilder.KeyOf(job.Output.Prefix, result.OutDir, path);
            var size = new FileInfo(path).Length;
            var sha = await Downloader.Sha256Async(path, ct).ConfigureAwait(false);
            var file = new ManifestFile(key, size, sha);
            if (!(uploaded.TryGetValue(key, out var previous) && previous == file))
            {
                var before = done;
                await s3.UploadAsync(key, path, sent =>
                {
                    var seconds = Math.Max(0.001, (DateTime.UtcNow - started).TotalSeconds);
                    reporter.Report(JobPhase.Uploading, total > 0 ? 100.0 * (before + sent) / total : 0, (before + sent) / seconds);
                }, ct).ConfigureAwait(false);
                uploaded[key] = file;
                File.WriteAllText(statePath, JsonSerializer.Serialize(uploaded, Json.Options));
            }

            done += size;
            files.Add(file);
            reporter.Report(JobPhase.Uploading, total > 0 ? 100.0 * done / total : 100, null);
        }

        return files;
    }

    static void Delete(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"无法删除 {dir}", e);
        }
    }

    /// <summary>Sends progress at most every 5 s (or on a phase change); a 409 cancels the job.</summary>
    internal sealed class ProgressReporter(DispatchClient dispatch, string jobId, CancellationTokenSource jobCts)
    {
        readonly Lock gate = new();
        DateTime last = DateTime.MinValue;
        JobPhase? lastPhase;
        Task pending = Task.CompletedTask;

        public void Report(JobPhase phase, double percent, double? speed, bool force = false)
        {
            lock (gate)
            {
                var now = DateTime.UtcNow;
                if (!force && phase == lastPhase && now - last < TimeSpan.FromSeconds(5)) return;
                if (!pending.IsCompleted) return;
                last = now;
                lastPhase = phase;
                var request = new ProgressRequest(phase, Math.Round(Math.Clamp(percent, 0, 100), 1),
                    speed is { } s && double.IsFinite(s) ? Math.Round(s, 2) : null);
                pending = SendAsync(request);
            }
        }

        public Task FlushAsync()
        {
            lock (gate) return pending;
        }

        async Task SendAsync(ProgressRequest request)
        {
            try
            {
                await dispatch.ProgressAsync(jobId, request, CancellationToken.None).ConfigureAwait(false);
            }
            catch (JobGoneException)
            {
                await jobCts.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Log.Warn("进度上报失败", e);
            }
        }
    }
}
