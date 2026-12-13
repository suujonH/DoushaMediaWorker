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

/// <summary>
/// Finished jobs whose result MediaCenter has not yet accepted. Each is kept on disk (complete.json) and retried;
/// while MediaCenter is unreachable the result is also handed to the backend report API.
/// </summary>
public sealed class PendingCompletions(DispatchClient dispatch, Func<ReportClient?> report, string jobsRoot)
{
    public const string CompleteFile = "complete.json";

    sealed record Stored(string JobId, string Prefix, Manifest Manifest, bool Reported);

    sealed class Entry(string dir, Stored stored)
    {
        public string Dir { get; } = dir;
        public Stored Stored { get; set; } = stored;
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
            var file = Path.Combine(dir, CompleteFile);
            if (!File.Exists(file)) continue;
            try
            {
                var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(file), Json.Options);
                if (stored is null || string.IsNullOrEmpty(stored.JobId)) continue;
                entries[stored.JobId] = new Entry(dir, stored);
                Log.Info($"任务 {stored.JobId} 已完成但尚未得到 MediaCenter 确认，继续等待");
            }
            catch (Exception e) when (e is JsonException or IOException)
            {
                Log.Warn($"无法读取 {file}", e);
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

    public async Task RetryAllAsync(CancellationToken stopping)
    {
        foreach (var entry in entries.Values.ToList())
        {
            if (stopping.IsCancellationRequested) return;
            await AttemptAsync(entry, stopping).ConfigureAwait(false);
        }
    }

    async Task<bool> AttemptAsync(Entry entry, CancellationToken ct)
    {
        await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var id = entry.Stored.JobId;
            if (!entries.ContainsKey(id)) return true;
            try
            {
                await dispatch.CompleteAsync(id, entry.Stored.Manifest, ct).ConfigureAwait(false);
                Settle(entry);
                return true;
            }
            catch (JobGoneException)
            {
                // After a backend report, 409 usually means MediaCenter already applied that report.
                if (entry.Stored.Reported) Log.Info($"任务 {id} 的结果已经由后端转交，MediaCenter 不再需要");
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
            await client.CompleteAsync(stored.JobId, new ReportCompleteRequest(stored.Prefix, stored.Manifest), ct).ConfigureAwait(false);
            entry.Stored = stored with { Reported = true };
            Write(entry);
            Log.Info($"MediaCenter 无法连接，已把任务 {stored.JobId} 的结果交给后端");
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log.Warn($"把任务 {stored.JobId} 的结果交给后端失败", e);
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

    static void Write(Entry entry)
    {
        try
        {
            Directory.CreateDirectory(entry.Dir);
            var path = Path.Combine(entry.Dir, CompleteFile);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(entry.Stored, Json.Options));
            File.Move(tmp, path, true);
        }
        catch (IOException e)
        {
            Log.Warn($"无法写入 {CompleteFile}", e);
        }
    }
}
