using System.Collections.Concurrent;
using System.Text.Json;
using DoushaMediaWorker.Infrastructure;
using DoushaMediaWorker.Protocol;

namespace DoushaMediaWorker.Jobs;

public static class Transport
{
    /// <summary>MediaCenter could not be reached: no HTTP status, 5xx, timeout or socket error.</summary>
    public static bool IsUnreachable(Exception e, CancellationToken ct) => e switch
    {
        HttpRequestException h => h.StatusCode is null || (int)h.StatusCode >= 500,
        TaskCanceledException => !ct.IsCancellationRequested,
        IOException => true,
        _ => false,
    };
}

/// <summary>What became of a failure report: delivered, the job is gone (409/404/410), persisted for retry, or not deliverable but still ours.</summary>
public enum FailOutcome { Delivered, Gone, Persisted, Unreachable }

/// <summary>
/// Finished jobs whose result MediaCenter has not yet accepted. Each is kept on disk (complete.json) and retried;
/// while MediaCenter is unreachable the result is also handed to the backend report API.
/// </summary>
public sealed class PendingCompletions(DispatchClient dispatch, Func<ReportClient?> report, string jobsRoot)
{
    public const string CompleteFile = "complete.json";
    public const string FailFile = "fail.json";
    public const int MaxError = 2000;
    public const int MaxLog = 64_000;

    /// <summary>A finished job (Manifest set) or a failed one (Error set).</summary>
    sealed record Stored(string JobId, string Prefix, Manifest? Manifest, bool Reported, string? Error = null, string? Log = null)
    {
        public bool IsFail => Manifest is null;
    }

    sealed class Entry(string dir, Stored stored)
    {
        public string Dir { get; } = dir;
        public Stored Stored { get; set; } = stored;
        public string FileName => Stored.IsFail ? FailFile : CompleteFile;
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    readonly ConcurrentDictionary<string, Entry> entries = new();

    public IReadOnlyCollection<string> JobIds => entries.Keys.ToList();

    public ReportClient? Report => report();

    /// <summary>Loads jobsRoot/*/complete.json left by an earlier run.</summary>
    public void Restore()
    {
        if (!Directory.Exists(jobsRoot)) return;
        foreach (var dir in Directory.EnumerateDirectories(jobsRoot))
        {
            foreach (var name in new[] { CompleteFile, FailFile })
            {
                var file = Path.Combine(dir, name);
                if (!File.Exists(file)) continue;
                try
                {
                    var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(file), Json.Options);
                    if (stored is null || string.IsNullOrEmpty(stored.JobId)) continue;
                    if (name == FailFile) stored = stored with { Manifest = null, Error = stored.Error ?? "" };
                    else if (stored.Manifest is null) continue;
                    entries[stored.JobId] = new Entry(dir, stored);
                    Log.Info(stored.IsFail
                        ? $"任务 {stored.JobId} 已失败但尚未得到 MediaCenter 确认，继续等待"
                        : $"任务 {stored.JobId} 已完成但尚未得到 MediaCenter 确认，继续等待");
                    break;
                }
                catch (Exception e) when (e is JsonException or IOException)
                {
                    Log.Warn($"无法读取 {file}", e);
                }
            }
        }
    }

    /// <summary>Records the finished job and tries to deliver it once; true when settled.</summary>
    public async Task<bool> CompleteAsync(Job job, string jobDir, Manifest manifest, CancellationToken stopping)
    {
        var entry = new Entry(jobDir, new Stored(job.Id, job.Output.Prefix, manifest, false));
        Write(entry);
        entries[job.Id] = entry;
        return await AttemptAsync(entry, stopping).ConfigureAwait(false);
    }

    /// <summary>
    /// Reports a failed job to MediaCenter. When MediaCenter is unreachable the failure is persisted (fail.json),
    /// handed to the backend and retried like a completion; returns true then (the job directory must be kept).
    /// A transient (network) failure is only reported to MediaCenter, never persisted or relayed: the job resumes locally.
    /// </summary>
    public async Task<FailOutcome> ReportFailAsync(Job job, string jobDir, string error, string? log, CancellationToken stopping, bool transient = false)
    {
        if (error.Length > MaxError) error = error[..MaxError];
        if (log is not null && log.Length > MaxLog) log = log[^MaxLog..];
        try
        {
            await dispatch.FailAsync(job.Id, new FailRequest(error, log), stopping).ConfigureAwait(false);
            return FailOutcome.Delivered;
        }
        catch (JobGoneException)
        {
            Log.Warn($"任务 {job.Id} 已被服务器取消或收回，丢弃");
            return FailOutcome.Gone;
        }
        catch (Exception e) when (Transport.IsUnreachable(e, stopping))
        {
            Log.Warn("上报失败时出错", e);
            if (transient) return FailOutcome.Unreachable;
            var entry = new Entry(jobDir, new Stored(job.Id, job.Output.Prefix, null, false, error, log ?? ""));
            if (!Write(entry)) return FailOutcome.Delivered;
            entries[job.Id] = entry;
            await entry.Gate.WaitAsync(stopping).ConfigureAwait(false);
            try
            {
                await TryReportAsync(entry, stopping).ConfigureAwait(false);
            }
            finally
            {
                entry.Gate.Release();
            }

            return FailOutcome.Persisted;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Warn("上报失败时出错", e);
            return FailOutcome.Delivered;
        }
    }

    public async Task<bool> FailAsync(Job job, string jobDir, string error, string? log, CancellationToken stopping, bool transient = false)
        => await ReportFailAsync(job, jobDir, error, log, stopping, transient).ConfigureAwait(false) == FailOutcome.Persisted;

    public async Task RetryAllAsync(CancellationToken stopping)
    {
        foreach (var entry in entries.Values.ToList())
        {
            if (stopping.IsCancellationRequested) return;
            await AttemptAsync(entry, stopping, retry: true).ConfigureAwait(false);
        }
    }

    async Task<bool> AttemptAsync(Entry entry, CancellationToken ct, bool retry = false)
    {
        await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var id = entry.Stored.JobId;
            if (!entries.ContainsKey(id)) return true;
            try
            {
                if (entry.Stored.IsFail)
                    await dispatch.FailAsync(id, new FailRequest(entry.Stored.Error ?? "", entry.Stored.Log), ct).ConfigureAwait(false);
                else
                    await dispatch.CompleteAsync(id, entry.Stored.Manifest!, ct).ConfigureAwait(false);
                if (retry) Log.Info($"已把待处理的任务 {id} 的{(entry.Stored.IsFail ? "失败" : "结果")}送达 MediaCenter");
                Settle(entry);
                return true;
            }
            catch (JobGoneException)
            {
                // After a backend report, 409 usually means MediaCenter already applied that report.
                if (entry.Stored.Reported) Log.Info($"任务 {id} 的{(entry.Stored.IsFail ? "失败" : "结果")}已经由后端转交，MediaCenter 不再需要");
                else Log.Warn($"任务 {id} 已被服务器取消或收回，丢弃");
                Settle(entry);
                return true;
            }
            catch (Exception e) when (Transport.IsUnreachable(e, ct))
            {
                await TryReportAsync(entry, ct).ConfigureAwait(false);
                return false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception e)
            {
                Log.Warn($"提交任务 {id} 的结果失败", e);
                return false;
            }
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    async Task TryReportAsync(Entry entry, CancellationToken ct)
    {
        var stored = entry.Stored;
        if (stored.Reported || report() is not { } client) return;
        try
        {
            if (stored.IsFail)
                await client.FailAsync(stored.JobId, new ReportFailRequest(stored.Prefix, stored.Error ?? "", stored.Log), ct).ConfigureAwait(false);
            else
                await client.CompleteAsync(stored.JobId, new ReportCompleteRequest(stored.Prefix, stored.Manifest!), ct).ConfigureAwait(false);
            entry.Stored = stored with { Reported = true };
            Write(entry);
            Log.Info($"MediaCenter 无法连接，已把任务 {stored.JobId} 的{(stored.IsFail ? "失败" : "结果")}交给后端");
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log.Warn($"把任务 {stored.JobId} 的{(stored.IsFail ? "失败" : "结果")}交给后端失败", e);
        }
    }

    void Settle(Entry entry)
    {
        entries.TryRemove(entry.Stored.JobId, out _);
        try
        {
            if (Directory.Exists(entry.Dir)) Directory.Delete(entry.Dir, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"无法删除 {entry.Dir}", e);
        }
    }

    static bool Write(Entry entry)
    {
        try
        {
            Directory.CreateDirectory(entry.Dir);
            var path = Path.Combine(entry.Dir, entry.FileName);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(entry.Stored, Json.Options));
            File.Move(tmp, path, true);
            return true;
        }
        catch (IOException e)
        {
            Log.Warn($"无法写入 {entry.FileName}", e);
            return false;
        }
    }
}
