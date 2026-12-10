using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using DoushaMediaWorker.Infrastructure;

namespace DoushaMediaWorker.Storage;

/// <summary>Downloads a presigned URL to a file, resuming a partial .part file with a Range request.</summary>
public static class Downloader
{
    public static async Task DownloadAsync(HttpClient http, string url, string path, long expectedSize, string? expectedSha256,
        Action<long, long, double>? progress, CancellationToken ct)
    {
        if (File.Exists(path)) return;
        var part = path + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await DownloadOnceAsync(http, url, part, expectedSize, progress, ct).ConfigureAwait(false);
                break;
            }
            catch (Exception e) when (e is IOException or HttpRequestException && attempt < 6 && !ct.IsCancellationRequested)
            {
                Log.Warn($"下载中断，{attempt * 5} 秒后续传", e);
                await Task.Delay(TimeSpan.FromSeconds(attempt * 5), ct).ConfigureAwait(false);
            }
        }

        var size = new FileInfo(part).Length;
        if (expectedSize > 0 && size != expectedSize)
        {
            File.Delete(part);
            throw new InvalidDataException($"源文件大小不符：{size} ≠ {expectedSize}");
        }

        if (!string.IsNullOrEmpty(expectedSha256))
        {
            var actual = await Sha256Async(part, ct).ConfigureAwait(false);
            if (!actual.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(part);
                throw new InvalidDataException($"源文件 SHA-256 不符：{actual}");
            }
        }

        File.Move(part, path, true);
    }

    static async Task DownloadOnceAsync(HttpClient http, string url, string part, long expectedSize, Action<long, long, double>? progress,
        CancellationToken ct)
    {
        var have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (expectedSize > 0 && have == expectedSize) return;
        if (expectedSize > 0 && have > expectedSize)
        {
            File.Delete(part);
            have = 0;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && have > 0) return;
        response.EnsureSuccessStatusCode();

        var append = have > 0 && response.StatusCode == HttpStatusCode.PartialContent;
        if (!append) have = 0;
        var total = expectedSize > 0 ? expectedSize : have + (response.Content.Headers.ContentLength ?? 0);

        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = new FileStream(part, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 20);
        var buffer = new byte[1 << 20];
        var started = DateTime.UtcNow;
        long received = 0;
        var lastReport = DateTime.MinValue;
        int read;
        while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            received += read;
            if (DateTime.UtcNow - lastReport > TimeSpan.FromSeconds(2))
            {
                lastReport = DateTime.UtcNow;
                var seconds = Math.Max(0.001, (DateTime.UtcNow - started).TotalSeconds);
                progress?.Invoke(have + received, total, received / seconds);
            }
        }

        if (expectedSize > 0 && have + received < expectedSize) throw new IOException("连接提前关闭");
    }

    public static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
    }
}
