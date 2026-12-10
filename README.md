# DoushaMediaWorker

DoushaMedia 的转码 Worker：从 MediaCenter 轮询领取任务 → 下载源文件 → 按计划转码（HLS 分段，断点续做）→ 每个产物合并为一个 fMP4 + `EXT-X-BYTERANGE` 播放列表 → 上传 S3 → 上报清单。设计见 [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)。

## 安装与加入

从 [Releases](https://github.com/suujonH/DoushaMediaWorker/releases) 下载 `dousha-worker-win-x64.zip` 或 `dousha-worker-linux-x64.tar.gz`，解压后运行一条命令即可：

```sh
dousha-worker --server http://<MediaCenter 地址>:8780 --join <加入密钥>
```

- 名称默认是主机名，并发数按 CPU 核数推算，工作目录在程序旁的 `work/`。
- 首次运行会自动下载 ffmpeg（BtbN GPL 构建）到程序旁的 `ffmpeg/` 并校验 libx265 / libx264 / aac / loudnorm。也可手动执行 `install-ffmpeg.ps1` / `install-ffmpeg.sh`。
- 命令行参数会写进 `worker.json`，以后直接运行 `dousha-worker` 即可。
- 自动更新：每 10 分钟检查一次 GitHub Release，下载好后在没有任务时切换并重启。
- ffmpeg 以低优先级运行；Windows 上工作期间阻止系统睡眠。

## 选项

命令行与 `worker.json`（程序目录下）等价，命令行优先：

| 命令行 | worker.json | 默认 |
| --- | --- | --- |
| `--server` | `server` | — |
| `--join` / `--join-secret` | `joinSecret` | — |
| `--name` | `name` | 主机名 |
| `--slots` | `slots` | 核数/8，1~4（服务器可下发覆盖） |
| `--work-dir` | `workDir` | `<程序目录>/work` |
| `--ffmpeg-dir` | `ffmpegDir` | `<程序目录>/ffmpeg` |
| `--ffmpeg-url` | `ffmpegUrl` | BtbN master-latest GPL |
| `--cpu-limit` | `cpuLimit` | 100（%，服务器可下发覆盖） |
| `--poll-seconds` | `pollSeconds` | 10 |
| `--no-update` | `autoUpdate` | true |
| — | `updateRepo` / `updateIntervalMinutes` | `suujonH/DoushaMediaWorker` / 10 |
| `--no-keep-awake` | `keepAwake` | true |
| `--config` | — | `<程序目录>/worker.json` |
| `--install-ffmpeg` | — | 只安装 ffmpeg 后退出 |

`worker.json` 里还会保存注册得到的 `workerId` / `token`，不要提交或分享。

Linux 下作为 systemd 服务运行时，更新后程序会退出，由 systemd（`Restart=always`）拉起新版本。

## 开发

```sh
dotnet test DoushaMediaWorker.slnx       # PATH 上有 ffmpeg 时会跑一个 4 秒转码集成测试
dotnet publish src/DoushaMediaWorker -c Release -r win-x64     # 或 linux-x64，单文件自包含
```

打 `v*` 标签会由 GitHub Actions 发布 Release。
