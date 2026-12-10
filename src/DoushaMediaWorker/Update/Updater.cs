using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using DoushaMediaWorker.Infrastructure;

namespace DoushaMediaWorker.Update;

/// <summary>
/// Self-update, separate from the work: polls GitHub Releases, downloads the platform asset into a staging directory as soon as
/// a newer version appears, and swaps the executable when the host says no job is running.
/// </summary>
public sealed class Updater(HttpClient http, string repo, TimeSpan interval)
{
    public static string CurrentVersion
    {
        get
        {
            var v = typeof(Updater).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
            var plus = v.IndexOf('+');
            return plus >= 0 ? v[..plus] : v;
        }
    }

    public static string Rid => (OperatingSystem.IsWindows() ? "win" : "linux") + "-" +
                                (RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64");

    /// <summary>The release asset of this platform: dousha-worker-&lt;rid&gt;.zip (Windows) or .tar.gz (Linux).</summary>
    public static string AssetName => $"dousha-worker-{Rid}" + (OperatingSystem.IsWindows() ? ".zip" : ".tar.gz");

    static string ExeName => OperatingSystem.IsWindows() ? "dousha-worker.exe" : "dousha-worker";

    static string StagingDir => Path.Combine(AppContext.BaseDirectory, "update");

    /// <summary>The staged new executable, ready to swap in.</summary>
    public string? Staged { get; private set; }

    public string? StagedVersion { get; private set; }

    /// <summary>Is a (a.b.c) newer than b? A pre-release or dev build of the same numbers counts as older.</summary>
    public static bool IsNewer(string candidate, string current)
    {
        static (Version V, bool Pre) Split(string s)
        {
            s = s.TrimStart('v', 'V');
            var dash = s.IndexOf('-');
            var core = dash >= 0 ? s[..dash] : s;
            return (Version.TryParse(core, out var v) ? v : new Version(0, 0), dash >= 0);
        }

        var (cv, cPre) = Split(candidate);
        var (uv, uPre) = Split(current);
        var cmp = cv.CompareTo(uv);
        return cmp > 0 || (cmp == 0 && uPre && !cPre);
    }

    public async Task LoopAsync(CancellationToken ct)
    {
        if (CurrentVersion.Contains("-dev", StringComparison.Ordinal))
        {
            Log.Info("开发版本，不自动更新");
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await CheckAsync(ct).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Log.Warn("检查更新失败", e);
            }

            await Task.Delay(interval, ct).ConfigureAwait(false);
        }
    }

    async Task CheckAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases/latest");
        request.Headers.UserAgent.ParseAdd("dousha-worker-updater");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return;
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
        if (!IsNewer(tag, StagedVersion ?? CurrentVersion)) return;

        var asset = doc.RootElement.GetProperty("assets").EnumerateArray()
            .FirstOrDefault(a => a.GetProperty("name").GetString() == AssetName);
        if (asset.ValueKind == JsonValueKind.Undefined) return;
        var url = asset.GetProperty("browser_download_url").GetString()!;

        Log.Info($"发现新版本 {tag}，下载中");
        var dir = Path.Combine(StagingDir, tag);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        var archive = Path.Combine(dir, AssetName);
        using (var download = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            download.EnsureSuccessStatusCode();
            await using var file = File.Create(archive);
            await download.Content.CopyToAsync(file, ct).ConfigureAwait(false);
        }

        var extracted = Path.Combine(dir, "x");
        Directory.CreateDirectory(extracted);
        if (archive.EndsWith(".zip", StringComparison.Ordinal))
        {
            await ZipFile.ExtractToDirectoryAsync(archive, extracted, ct).ConfigureAwait(false);
        }
        else
        {
            await using var gz = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
            await TarFile.ExtractToDirectoryAsync(gz, extracted, true, ct).ConfigureAwait(false);
        }

        var exe = Directory.EnumerateFiles(extracted, ExeName, SearchOption.AllDirectories).FirstOrDefault()
                  ?? throw new InvalidDataException($"{AssetName} 里没有 {ExeName}");
        Staged = exe;
        StagedVersion = tag;
        Log.Info($"新版本 {tag} 已就绪，等任务间隙切换");
    }

    /// <summary>
    /// Replaces the running executable with the staged one and starts it with the same arguments. Renaming a running
    /// executable is allowed on both Windows and Linux; the old one is removed on the next start.
    /// </summary>
    public void SwapAndRestart(IReadOnlyList<string> args)
    {
        var current = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, ExeName);
        var old = current + ".old";
        if (File.Exists(old)) File.Delete(old);
        File.Move(current, old);
        try
        {
            File.Copy(Staged!, current);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(current, File.GetUnixFileMode(old));
        }
        catch
        {
            File.Move(old, current, true);
            throw;
        }

        Log.Info($"已更新到 {StagedVersion}，重启");

        // Under systemd the service manager restarts us; elsewhere start the new process ourselves.
        if (Environment.GetEnvironmentVariable("INVOCATION_ID") is null)
        {
            var start = new ProcessStartInfo(current) { UseShellExecute = false, WorkingDirectory = Environment.CurrentDirectory };
            foreach (var a in args.Where(a => a != "--updated")) start.ArgumentList.Add(a);
            start.ArgumentList.Add("--updated");
            Process.Start(start);
        }
    }

    /// <summary>Removes what an earlier swap left behind.</summary>
    public static void CleanUp()
    {
        try
        {
            var current = Environment.ProcessPath;
            if (current is not null && File.Exists(current + ".old")) File.Delete(current + ".old");
            if (Directory.Exists(StagingDir)) Directory.Delete(StagingDir, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The old process may still be exiting; next start will try again.
        }
    }
}
