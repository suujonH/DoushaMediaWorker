using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DoushaMediaWorker.Protocol;

namespace DoushaMediaWorker;

/// <summary>Settings from worker.json (next to the executable) overlaid by the command line. Anything unset is inferred.</summary>
public sealed class WorkerOptions
{
    public string? Server { get; set; }
    public string? JoinSecret { get; set; }
    public string? Name { get; set; }
    public int? Slots { get; set; }
    public string? WorkDir { get; set; }
    public string? FfmpegDir { get; set; }
    public string? FfmpegUrl { get; set; }
    public int CpuLimit { get; set; } = 100;
    public int PollSeconds { get; set; } = 10;
    public bool AutoUpdate { get; set; } = true;
    public string UpdateRepo { get; set; } = "suujonH/DoushaMediaWorker";
    public int UpdateIntervalMinutes { get; set; } = 10;
    public bool KeepAwake { get; set; } = true;

    // Written by the worker after registering.
    public string? WorkerId { get; set; }
    public string? Token { get; set; }

    /// <summary>Backend report address, written from the heartbeat response.</summary>
    public string? ReportUrl { get; set; }

    [JsonIgnore]
    public static string BaseDir => AppContext.BaseDirectory;

    public static string DefaultConfigPath => Path.Combine(BaseDir, "worker.json");

    [JsonIgnore]
    public string EffectiveName => string.IsNullOrWhiteSpace(Name) ? Environment.MachineName : Name;

    [JsonIgnore]
    public string EffectiveWorkDir => Path.GetFullPath(string.IsNullOrWhiteSpace(WorkDir) ? Path.Combine(BaseDir, "work") : WorkDir);

    [JsonIgnore]
    public string EffectiveFfmpegDir => Path.GetFullPath(string.IsNullOrWhiteSpace(FfmpegDir) ? Path.Combine(BaseDir, "ffmpeg") : FfmpegDir);

    /// <summary>x265 slow uses about 8-16 threads well; one job per 8 logical cores, 1..4.</summary>
    public static int DefaultSlots(int cores) => Math.Clamp(cores / 8, 1, 4);

    [JsonIgnore]
    public int EffectiveSlots => Slots is > 0 ? Slots.Value : DefaultSlots(Environment.ProcessorCount);

    public static WorkerOptions Load(string path)
    {
        if (!File.Exists(path)) return new WorkerOptions();
        return JsonSerializer.Deserialize<WorkerOptions>(File.ReadAllText(path), Json.Options) ?? new WorkerOptions();
    }

    public void Save(string path)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json.Indented));
        File.Move(tmp, path, true);
    }
}

/// <summary>The parsed command line.</summary>
public sealed class CommandLine
{
    public string ConfigPath { get; private set; } = WorkerOptions.DefaultConfigPath;
    public bool Help { get; private set; }
    public bool ShowVersion { get; private set; }
    public bool InstallFfmpegOnly { get; private set; }
    public bool UpdatedFrom { get; private set; }

    /// <summary>Options given on the command line, as JSON properties of worker.json.</summary>
    public JsonObject Overrides { get; } = [];

    public const string Usage = """
        用法: dousha-worker --server http://主机:8780 --join <加入密钥> [选项]

          --server <url>          MediaCenter 调度地址
          --join <secret>         加入密钥（别名 --join-secret）
          --name <name>           Worker 名称（默认主机名）
          --slots <n>             并发任务数（默认按 CPU 核数推算）
          --work-dir <dir>        工作目录（默认 <程序目录>/work）
          --ffmpeg-dir <dir>      ffmpeg 目录（默认 <程序目录>/ffmpeg，缺失时自动下载）
          --ffmpeg-url <url>      ffmpeg 压缩包下载地址（默认 BtbN GPL 构建）
          --cpu-limit <percent>   CPU 上限 10..100（默认 100）
          --poll-seconds <n>      领取任务间隔（默认 10）
          --no-update             关闭自动更新
          --no-keep-awake         工作时不阻止系统睡眠
          --config <path>         配置文件（默认 <程序目录>/worker.json）
          --install-ffmpeg        只安装/校验 ffmpeg 后退出
          --version               显示版本
        命令行给出的选项会写入 worker.json，下次直接运行即可。
        """;

    public static CommandLine Parse(IReadOnlyList<string> args)
    {
        var line = new CommandLine();
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            string Value()
            {
                if (i + 1 >= args.Count) throw new ArgumentException($"{arg} 需要一个值");
                return args[++i];
            }

            int Int() => int.Parse(Value(), CultureInfo.InvariantCulture);

            switch (arg)
            {
                case "--server": line.Overrides["server"] = Value().TrimEnd('/'); break;
                case "--join" or "--join-secret": line.Overrides["joinSecret"] = Value(); break;
                case "--name": line.Overrides["name"] = Value(); break;
                case "--slots": line.Overrides["slots"] = Int(); break;
                case "--work-dir": line.Overrides["workDir"] = Value(); break;
                case "--ffmpeg-dir": line.Overrides["ffmpegDir"] = Value(); break;
                case "--ffmpeg-url": line.Overrides["ffmpegUrl"] = Value(); break;
                case "--cpu-limit": line.Overrides["cpuLimit"] = Int(); break;
                case "--poll-seconds": line.Overrides["pollSeconds"] = Int(); break;
                case "--no-update": line.Overrides["autoUpdate"] = false; break;
                case "--no-keep-awake": line.Overrides["keepAwake"] = false; break;
                case "--config": line.ConfigPath = Path.GetFullPath(Value()); break;
                case "--install-ffmpeg": line.InstallFfmpegOnly = true; break;
                case "--updated": line.UpdatedFrom = true; break;
                case "--version" or "-v": line.ShowVersion = true; break;
                case "--help" or "-h" or "/?": line.Help = true; break;
                default: throw new ArgumentException($"未知参数: {arg}");
            }
        }

        return line;
    }

    /// <summary>worker.json overlaid by the command line; returns whether anything changed (to save it).</summary>
    public (WorkerOptions Options, bool Changed) Resolve()
    {
        var file = File.Exists(ConfigPath) ? JsonNode.Parse(File.ReadAllText(ConfigPath))?.AsObject() ?? [] : [];
        var changedKeys = new List<string>();
        foreach (var (key, value) in Overrides)
        {
            if (JsonNode.DeepEquals(file[key], value)) continue;
            file[key] = value?.DeepClone();
            changedKeys.Add(key);
        }

        var changed = changedKeys.Count > 0;

        // A new server or join secret means a new registration.
        if (changedKeys.Contains("server") || changedKeys.Contains("joinSecret"))
        {
            file.Remove("workerId");
            file.Remove("token");
        }

        var options = file.Deserialize<WorkerOptions>(Json.Options) ?? new WorkerOptions();
        options.CpuLimit = Math.Clamp(options.CpuLimit, 10, 100);
        return (options, changed);
    }
}
