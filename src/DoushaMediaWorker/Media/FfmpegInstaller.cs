using System.IO.Compression;
using System.Runtime.InteropServices;
using DoushaMediaWorker.Infrastructure;

namespace DoushaMediaWorker.Media;

/// <summary>The ffmpeg and ffprobe the worker runs.</summary>
public sealed record FfmpegPaths(string Ffmpeg, string Ffprobe);

/// <summary>Finds, downloads (BtbN GPL build) and checks ffmpeg in &lt;exe&gt;/ffmpeg. ffmpeg is never bundled.</summary>
public static class FfmpegInstaller
{
    public static readonly string[] RequiredEncoders = ["libx265", "libx264", "aac"];
    public static readonly string[] RequiredFilters = ["loudnorm", "scale", "zscale", "bwdif"];

    static string Exe(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    public static string DefaultUrl()
    {
        const string root = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/";
        var arm = RuntimeInformation.OSArchitecture == Architecture.Arm64;
        if (OperatingSystem.IsWindows()) return root + (arm ? "ffmpeg-master-latest-winarm64-gpl.zip" : "ffmpeg-master-latest-win64-gpl.zip");
        if (OperatingSystem.IsLinux()) return root + (arm ? "ffmpeg-master-latest-linuxarm64-gpl.tar.xz" : "ffmpeg-master-latest-linux64-gpl.tar.xz");
        throw new PlatformNotSupportedException("只支持 Windows 与 Linux");
    }

    /// <summary>The installed tools in dir, after downloading them if missing (or forced), checked for the required encoders.</summary>
    public static async Task<FfmpegPaths> EnsureAsync(string dir, string? url, bool force, HttpClient http, CancellationToken ct)
    {
        var paths = new FfmpegPaths(Path.Combine(dir, Exe("ffmpeg")), Path.Combine(dir, Exe("ffprobe")));
        if (force || !File.Exists(paths.Ffmpeg) || !File.Exists(paths.Ffprobe))
            await InstallAsync(dir, url ?? DefaultUrl(), http, ct).ConfigureAwait(false);

        var missing = await MissingFeaturesAsync(paths.Ffmpeg, ct).ConfigureAwait(false);
        if (missing.Count > 0)
            throw new InvalidOperationException($"ffmpeg ({paths.Ffmpeg}) 缺少: {string.Join(", ", missing)}");
        return paths;
    }

    /// <summary>The required encoders and filters this ffmpeg lacks.</summary>
    public static async Task<IReadOnlyList<string>> MissingFeaturesAsync(string ffmpeg, CancellationToken ct)
    {
        var encoders = await ProcessRunner.RunAsync(ffmpeg, ["-hide_banner", "-encoders"], ct, lowPriority: false).ConfigureAwait(false);
        var filters = await ProcessRunner.RunAsync(ffmpeg, ["-hide_banner", "-filters"], ct, lowPriority: false).ConfigureAwait(false);
        static bool Listed(string text, string name) =>
            text.Split('\n').Any(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).FirstOrDefault() == name);
        return
        [
            .. RequiredEncoders.Where(e => !Listed(encoders.StdOut, e)),
            .. RequiredFilters.Where(f => !Listed(filters.StdOut, f)),
        ];
    }

    static async Task InstallAsync(string dir, string url, HttpClient http, CancellationToken ct)
    {
        Log.Info($"下载 ffmpeg: {url}");
        var parent = Path.GetDirectoryName(Path.GetFullPath(dir))!;
        var staging = Path.Combine(parent, "ffmpeg.download");
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        Directory.CreateDirectory(staging);
        var archive = Path.Combine(staging, url.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? "ffmpeg.zip" : "ffmpeg.tar.xz");

        using (var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            await using var file = File.Create(archive);
            await response.Content.CopyToAsync(file, ct).ConfigureAwait(false);
        }

        var extracted = Path.Combine(staging, "x");
        Directory.CreateDirectory(extracted);
        if (archive.EndsWith(".zip", StringComparison.Ordinal))
        {
            await ZipFile.ExtractToDirectoryAsync(archive, extracted, ct).ConfigureAwait(false);
        }
        else
        {
            // .NET has no xz decoder; tar is on every Linux.
            await ProcessRunner.RunCheckedAsync("tar", ["-xJf", archive, "-C", extracted], ct).ConfigureAwait(false);
        }

        var ffmpeg = Directory.EnumerateFiles(extracted, Exe("ffmpeg"), SearchOption.AllDirectories).FirstOrDefault()
                     ?? throw new InvalidOperationException("压缩包里没有 ffmpeg");
        var bin = Path.GetDirectoryName(ffmpeg)!;
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
        foreach (var name in new[] { "ffmpeg", "ffprobe" })
        {
            var target = Path.Combine(dir, Exe(name));
            File.Copy(Path.Combine(bin, Exe(name)), target, true);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                             UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        // Shared builds keep their libraries next to the binaries.
        foreach (var lib in Directory.EnumerateFiles(bin).Where(f => f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || f.Contains(".so", StringComparison.Ordinal)))
            File.Copy(lib, Path.Combine(dir, Path.GetFileName(lib)), true);

        Directory.Delete(staging, true);
        Log.Info($"ffmpeg 已安装到 {dir}");
    }
}
