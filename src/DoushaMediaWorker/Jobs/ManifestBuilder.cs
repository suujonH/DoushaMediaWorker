using DoushaMediaWorker.Protocol;

namespace DoushaMediaWorker.Jobs;

/// <summary>Builds manifest.json (ARCHITECTURE §4) from the transcode result and the uploaded files.</summary>
public static class ManifestBuilder
{
    public const string ManifestName = "manifest.json";

    /// <summary>The prefix with exactly one trailing slash.</summary>
    public static string NormalizePrefix(string prefix)
    {
        var p = prefix.Replace('\\', '/').Trim('/');
        return p.Length == 0 ? "" : p + "/";
    }

    /// <summary>The object key of a file under the output directory.</summary>
    public static string KeyOf(string prefix, string outDir, string file) =>
        NormalizePrefix(prefix) + Path.GetRelativePath(outDir, file).Replace('\\', '/');

    public static Manifest Build(Job job, TranscodeResult result, IReadOnlyList<ManifestFile> files)
    {
        string Key(string file) => KeyOf(job.Output.Prefix, result.OutDir, file);

        return new Manifest
        {
            JobId = job.Id,
            SourceSha256 = job.SourceSha256,
            DurationMs = (long)Math.Round(result.Probe.DurationSeconds * 1000),
            Video = result.Video.Select(v => new VideoOutput
            {
                Id = v.Rung.Id,
                Codec = v.Rung.Codec,
                Width = v.Width,
                Height = v.Height,
                FrameRate = v.FrameRate,
                BitRate = v.Merged.BitRate,
                PeakBitRate = v.Merged.PeakBitRate,
                Key = Key(v.Merged.File),
                PlaylistKey = Key(v.Merged.Playlist),
                Codecs = v.Codecs,
                Size = v.Merged.Size,
            }).ToList(),
            Audio = result.Audio.Select(a => new AudioOutput
            {
                TrackIndex = a.Plan.TrackIndex,
                Codec = a.Plan.Codec,
                Channels = a.Channels,
                BitRate = a.Kbps * 1000L,
                Language = a.Source.Language,
                Title = a.Source.Title,
                IsDefault = a.Source.IsDefault,
                Key = Key(a.Merged.File),
                PlaylistKey = Key(a.Merged.Playlist),
                Codecs = Media.CodecStrings.Audio(a.Plan.Codec),
                Loudness = a.Loudness,
                Size = a.Merged.Size,
            }).ToList(),
            Subtitles = result.Subtitles.Select(s => new SubtitleOutput
            {
                TrackIndex = s.TrackIndex,
                Format = s.Format,
                Language = s.Source.Language,
                Title = s.Source.Title,
                IsDefault = s.Source.IsDefault,
                IsForced = s.Source.IsForced,
                Key = Key(s.File),
                Size = new FileInfo(s.File).Length,
            }).ToList(),
            BitrateKey = Key(result.BitrateFile),
            Files = files,
        };
    }
}
