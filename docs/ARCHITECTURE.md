# DoushaMedia 总体设计（2026-12-11 起草，所有 DoushaMedia* 子项目共用）

本文件是各子项目的共同约定。改动跨项目契约（调度协议、产物清单、同步协议、远端报告、Backend 扩展 API；旧 catalog.db 结构仅作遗留）时，必须同步更新本文件。
参考代码：`E:\prj\DoushaMedia\refRepo`（Jellyfin 全家、metatube-community）。旧实现：`E:\prj\dousha-media`（admin-tools、worker、jellyfin 分支、plans），只参考流程，不照搬。

## 1. 组件与职责

| 项目 | 技术 | 职责 |
| --- | --- | --- |
| DoushaMediaCenter | .NET 10 + Avalonia，Windows 桌面 | 管理端全部：拖入、分析、编辑、码率选择、归档上传、**转码任务分发服务器**、结果登记、缩略图、VMAF、媒体库与刮削、把同步表推送给 Backend（§10）、一键部署 Cloudflare Worker（§12）、MCP 服务 |
| DoushaMediaWorker | .NET 10 控制台，win-x64 / linux-x64 | 只做转码：轮询 MediaCenter 领任务 → 从预签名 URL 下载源（归档对象或暂存 `source/<sha256>`）→ 转码 → 上传产物到 MediaCenter 指定的流媒体存储 → 上报文件清单；MediaCenter 不可达时把结果交给 Backend（§11）。自更新（GitHub Release 轮询） |
| DoushaMediaBackend | `server/`：TypeScript（零依赖，自写路由），Cloudflare Worker + D1 + KV，或 Node + SQLite（`node:sqlite`） | 播放服务：读 MediaCenter 同步来的表（§3、§10），提供 **Jellyfin 兼容 API（只到播放为止，不含管理端）**、Web 用的扩展 API `/dousha/v1`、同步 `/sync/v1`、远端报告 `/report/v1`、用户管理 `/admin/v1/users`、存储代理 `/media/…`，并托管 Web（`/web/`）。不刮削、不实时转码。**遗留**：旧的 .NET 10 版本（读 `catalog.db`，§6）暂留在仓库中，是否退役待用户决定 |
| DoushaMediaWeb | jellyfin-vue 分支（Vue 3 + Vite） | Web 客户端：Jellyfin 能力 + Dousha 扩展（Session 内图片/音乐、分类与子资源排序） |

不再存在：旧的 Jellyfin 分支服务器、AdminTools、Worker 内的 VMAF/缩略图、归档桶/转码桶之分（统一为“归档目录”）、Request 同步数据库。

## 2. 文件级流程（视频）

1. **拖入**：MediaCenter 计算 SHA-256（大小+修改时间相同则跳过）、ffprobe、读包分析（码率、可变帧率、**每秒码率**）、隔行检测（声明隔行时用 idet 抽样 500 帧，隔行帧 ≥2% 记为隔行 → plan.deinterlace）、HDR（color_transfer 为 PQ/HLG → plan.tonemapHdr）、提取内嵌图片。已登记文件缺少后加的检测项（Interlaced 为空）时，再次添加会重新分析。信息写本地 `resource.db`，拖入文件的本地路径记在 `File.LocalPath`（不显示，供之后优先使用本地资源）。读取时本地有原片用本地，没有直接读 NAS 归档；工作目录只放编辑时需要完整下载的文件。
2. **编辑（可选，流程化）**：编辑元数据（MediaCenter 元数据面板是选中视频的预览，按 文件/视频/章节/音频/字幕/额外数据 分组，只读查看（单选播放用的音轨与字幕，强制字幕始终显示；点章节时间跳转并暂停）；唯一的修改是「额外数据」的「删除属性和个人信息」：弹窗列出 ffprobe 读到的文件标签，确认后显示进度，无损重封装去掉这些标签（只写标准标签、不写 ffmpeg 自己的 encoder/创建时间，TS 转 MKV），同时更新本地原片（旧文件进回收站）与 NAS 归档，不上传分发桶；文件因此得到新 Sha256，resource.db 各表改指新 Sha256，未完成的任务回到待确认。需要重新编码的输出设置（编码、码率、保留/丢弃轨道等）在「转码设置」窗口编辑，存 `MediaEdit`，随文件改名保留。发布 catalog 时文件标题用作未分类条目名，发行商和其他标签写进 Item.Extra）、删除音轨、去广告（无损剪切）、去水印（任务列表右键「编辑…」窗口，任何任务状态、本地或 NAS 有文件即可打开）：左侧「选区」，每个选区可切换类型——目标（框选一次后自动标注并现场微调 RF-DETR 分割模型，按间隔扫描全片）、区域（框选区域本身为遮罩，按检测到的出现时段生效，用于跑马灯、固定或轮换的广告字）、马赛克（内置 rfdetr-v6，无需框选）；时间轴每个选区一行显示检测到的时段，右侧「范围」可跳转或删除；扫描间隔与阈值默认值在设置「编辑」。去除用 LTX-Video 13B distilled 按逐帧遮罩（采样间插值、扩展）重绘：「试看」只处理选中范围（或当前位置前后 10 秒）对比原片，「预览去除」输出整片到临时目录，确认后替换（与「删除属性和个人信息」一样替换本地原片与 NAS 归档、得到新 Sha256；文件正在归档、上传或转码时不能替换）。脚本 `Tools/delogo/edit.py`（JSON 行协议），模型路径在设置「编辑 › 高级」。）、字幕处理（校对、生成、时间轴对齐）。编辑产生新文件 = 新 Sha256，旧记录删旧插新（见 resource.db 约定）。
3. **选择码率**：用户选定阶梯（分辨率×编码×CRF/上限）后，加入转码列表。允许先转码，之后再分类、归档、入库。
4. **任务阶段**：每个转码任务分五个阶段，各自记录状态（未开始/进行中/暂停/完成/失败）与进度（`JobStage` 表）。失败不自动重试，由用户点该阶段重试；进行中的阶段可暂停、继续。任务状态在 MediaCenter 内另有 Pending（未确认或已暂停）、Queued（等待领取）。
5. **目标流程**：全部以本地 DB 为准——归档完成后只信 `File.ArchivePath`，不再检查 NAS；不考虑多个 MediaCenter 同时更新，也不考虑归档目录被外部修改（所有修改都经过 MediaCenter）。

| 步骤 | 谁做 | 结果 / 状态 |
| --- | --- | --- |
| 添加 | MediaCenter | 未设置归档存储 → 提示「未设置归档存储，无法添加媒体。」并可前往设置，不添加。否则登记文件（`File` 行自动得到 `Uid`），建 Pending 任务，立即开始归档。 |
| 归档 | MediaCenter | 写入归档存储，键 = `File.ArchivePath`；新文件为 `未分类/<Uid>.<ext>`（对象存储前面加归档前缀）。成功后写 `File.ArchiveStorageId / ArchivePath`。失败 → 阶段 Failed，用户点重试。用户拖入的原片永不自动删除；工作目录里程序自己的副本在归档与分发都完成后删除。 |
| 确认编码 | 用户 | 转码设置与编辑（去广告、去水印等）已定稿，Confirm = Done。 |
| 分发（Bucket 阶段） | MediaCenter | 归档存储是 R2/S3 → 归档完成即 Done（Worker 直接读归档对象）。归档存储是本地目录 → 上传 `source/<sha256>` 到默认流媒体存储，记 `TranscodeJob.SourceStorageId`。设置「自动上传分发桶」开启时加入即上传，否则确认时上传，也可手动上传。 |
| 排队 | MediaCenter | Confirm + Bucket 完成 → Queued。没有默认流媒体存储时不发任务（「未设置默认流媒体存储」）。 |
| 领取 | 转码 Worker | 源 URL = 预签名（归档对象或 `source/<sha256>`）；输出存储 = 该媒体单独指定的流媒体存储，否则默认流媒体存储（由 MediaCenter 决定）；输出前缀 `media/<jobId>-<attempt>/`（每次领取不同）。记 `TranscodeJob.OutputStorageId`。 |
| 完成 | MediaCenter | 一个事务：任务 Completed；新增 `TranscodeOutput`（Id = `<jobId>-<attempt>`）；`File.OutputId` 指向新产物，旧产物 Retired 并排入清理（1 小时后删前缀）；释放等待该 sha 的旧归档回收站；文件不在任何条目 → 在「未分类」库建 Video 条目（真实 uuid，替换后不变）。删除 `source/<sha256>`。触发发布。 |
| 失败 / 失联 / 暂停 / 取消 | MediaCenter | 状态同 §4 约定；本次领取的输出前缀排入清理（10 分钟后删除，等 Worker 收到 409 停手）。 |
| 整理 | 用户 | 媒体库面板：「未分类」只含已转码条目；拖入媒体后归档按固定格式重命名（`ArchiveOrganizer`，只按 DB 计算，移动后改 DB，规则见 §5）。 |
| 替换（编辑窗口 / 删除属性） | MediaCenter | 任何状态都可以：停掉本地归档/上传，运行中的任务收回（409）并清理部分产物；旧归档移到 `.replaced/` 回收站，新内容写到同一命名位置；`FileRekey` 迁到新 sha（`Uid`、`OutputId`、条目都跟着走）；旧产物继续提供播放；没有未完成任务时自动加一个 Pending 任务（仍需用户确认编码）。新产物完成 → 旧产物与回收站清理。 |
| 缩略图（用户手动开始） | MediaCenter | 通过 HTTP Range 拉取 HLS 产物截取原图，原图存本地 `resource.db`，按设置缩小后存进 catalog.db。 |
| VMAF（按需） | MediaCenter | 下载产物自行计算，永久保存在本地 `resource.db`。 |
| 发布 | MediaCenter | 媒体库、刮削信息、产物信息变更后，由 `SyncService` 按同步协议（§10）把同步表推送给 Backend（图片先上传到默认流媒体存储，§5）。旧 C# Backend 的「生成 catalog.db 并上传」（§6）为遗留。 |
| 断连 | — | 归档存储不可达：归档/上传阶段失败，用户重试；转码 Worker 失联：沿用 §4 的失联规则；远端不可达：变更留在 `ChangeLog`，重连后续推；MediaCenter 不可达时，转码 Worker 把完成/失败结果交给 Backend（§11），MediaCenter 下次同步时拉取并落地；另一台 MediaCenter 持有租约：只显示状态，不推送。 |
| 启动 | MediaCenter | 继续未完成的任务；`PurgeService` 处理到期清理；`ArchiveOrganizer` 把命名不符的归档改名。 |

- 本地没有文件而需要再编辑时：从归档存储下载 → 修改 → 按替换流程写回归档 → 重新加入转码列表。MediaCenter 里选中任务只读数据库显示元数据，播放时才打开文件：本地原片优先，没有则读归档副本。

### 音频规则
- 响度归一化（EBU R128 两遍 loudnorm，目标 -16 LUFS / -1.5 dBTP，可设置）。
- 输出码率上限 = min(设定码率, 源音轨码率)，绝不高于源。

## 3. 数据库：resource.db / app.db / 远端

本地两个库都遵守模板规则：结构随仓库提交（`resource.db`、`app.db`），输出为 `schema/<name>` 模板；代码不建表；启动时缺失则复制模板，user_version 变大则旧文件改名为 `<name>.v{n}.db` 并按同名列搬迁数据（通用实现 `SqliteTemplate`）。

| 库 | 所在 | 内容 |
| --- | --- | --- |
| `app.db`（MediaCenter 库，与媒体无关） | MediaCenter 运行目录 | `Setting`（pipeline / app / mcp 三份设置的 JSON，密钥为 `dpapi:` 前缀的 DPAPI 字符串）、`Storage`（存储表，含外部访问配置，见 §5）、`Worker`（转码 Worker 注册表）、`Log`（每次运行的全部日志，界面只显示本次）。窗口与界面状态（`ui.json`、`layout.json`）仍是文件 |
| `resource.db`（媒体资源库，本地权威） | MediaCenter 运行目录 | 同步的表（见下）+ 本地专用表：`TranscodeJob`、`JobStage`（转码任务与阶段，按文件 sha 关联，替换时随文件改键）、`ChangeLog`、`SyncState`、`PendingPurge`（待清理的对象 / 前缀，带到期时间）、`ImageUpload`（已上传到流媒体存储的图片记录，v15）；另有 FileDerivation、每秒码率、原图缩略图、VMAF 等只供管理用的数据 |
| 远端（D1 或 SQLite，Backend 持有） | Cloudflare Worker / Node 进程 | 12 个同步表，列与 `resource.db` 相同（本地专用列为 NULL），**无类型、无外键、无触发器**（每表 `WITHOUT ROWID`，主键同本地）；另有同列无主键的暂存表 `Snap_<表>`（快照用）、`SyncMeta`（`AppliedSeq`、`SchemaVersion`、`CatalogVersion`、`LastSyncAt` 等）、`SyncLease`、`RemoteChange`（远端报告等待 MediaCenter 拉取），以及 Jellyfin 用的 `User`、`Token`、`UserData`、`DisplayPreferences`。只接受 1 个 MediaCenter（租约），见 §10 |
| `catalog.db`（**遗留**，旧 C# Backend 用） | MediaCenter 曾生成并上传 | 结构见 §6；新后端不使用，旧版是否退役待用户决定 |

**同步的表与主键**：`File(Sha256)`、`MediaInfo(Sha256)`、`AudioInfo(Sha256, TrackIndex)`、`SubtitleInfo(Sha256, TrackIndex)`、`ImageInfo(Sha256)`、`Chapter(Sha256, ChapterIndex)`、`MediaEdit(Sha256, Stream, TrackIndex, Field)`、`Library(Id)`、`Item(Id)`、`ItemFile(ItemId, Role)`、`ItemImage(ItemId, Type, Ordinal)`、`TranscodeOutput(Id)`。本地专用列（不推送）：`File.LocalPath`、`File.Imported`、`File.ArchiveStorageId`、`File.ArchivePath`。每个同步表有 insert / update / delete 三个触发器写入 `ChangeLog(Seq, TableName, RowKey, Op)`（File 的 update 触发器只监视 Uid、Size、Mime、OutputId）。

**关键列**：
- `File`：`Uid`（随机、唯一，替换后不变，用于未分类归档命名与稳定标识）、`ArchiveStorageId / ArchivePath`（归档位置，只信 DB）、`OutputId`（当前播放用的产物，指向 `TranscodeOutput.Id`）。
- `TranscodeOutput`：`Id = <jobId>-<attempt>`、`Sha256`、`StorageId`（产物所在的存储）、`Prefix`（`media/<jobId>-<attempt>/`；旧数据为 `media/<sha256>/`）、`Manifest`、`Retired`。同一内容可有多份产物，`File.OutputId` 指向当前的一份，新产物完成前继续用旧产物。
- `Item.StreamingStorageId`：该媒体单独指定的流媒体存储（空 = 默认流媒体存储）；`Item.Number`：季号等序号，用于归档命名。
- `TranscodeJob.SourceStorageId / OutputStorageId`：本次任务的源暂存存储与输出存储。

库内任何资源只通过 MediaCenter 修改；MediaCenter 本地为准，断连后重新连上时先拉取远端在断连期间的变更（目前只有转码 Worker 的远端报告 `JobReport`，§11），再推送本地变更。

Backend 的用户、登录令牌、播放进度、收藏在远端库的自有表里，不随同步表快照替换。旧 C# Backend 另有 `state.db`（遗留）。

## 4. 调度协议（MediaCenter ⇄ Worker，HTTP+JSON，Worker 轮询）

- MediaCenter 内嵌 Kestrel，默认 `http://0.0.0.0:8780`，前缀 `/api/dispatch/v1`。JSON 用 camelCase，枚举为字符串。
- 鉴权：首次 `POST /workers/register {joinSecret, name, host}` → `{workerId, token}`；之后所有请求带 `Authorization: Bearer <token>`。
- `POST /workers/heartbeat {slots, running:[jobId], host:{cpu, memory, gpu?}, version}` → `{settings:{maxSlots, cpuLimit, reportUrl}}`（每 15 秒；`reportUrl` 为 Backend 的 `/report/v1` 基址，未配置远端时为空，见 §11）。
- `POST /jobs/claim {freeSlots}` → `200 Job` 或 `204`（Worker 每 10 秒或空闲即调）。
- `POST /jobs/{id}/progress {phase: Downloading|Transcoding|Merging|Uploading, percent, speed?}`。
- `POST /jobs/{id}/complete {manifest}`；`POST /jobs/{id}/fail {error, log?}`。
- 任务 30 分钟无心跳/进度即收回，标为失败（不自动重新分配，由用户重试）。只计 MediaCenter 调度服务运行期间的沉默：MediaCenter 关闭期间 Worker 无法上报，重新启动后要再等满 30 分钟才收回。
- progress/complete/fail 在任务已不属于该 Worker（取消或收回）时返回 409；阶段无效或 manifest 的 sha 不符返回 400；令牌无效 401。
- 心跳中缺少某个已领取超过 2 分钟的任务 = Worker 重启，任务标为失败（Worker 失联）。`fail` 同样不自动重试。
- 用户暂停转码/资源处理时，任务收回，Worker 之后的 progress/complete 得到 409，应停止该任务；继续时重新排队。
- `Job.output.endpoint` 是完整 URL（`https://host` 或 `http://host`，由存储的「使用 HTTP」决定）；`Job.output.forcePathStyle`（bool）；`sessionToken` 有则下发。
- **输出存储与前缀由 MediaCenter 决定**：该媒体单独指定了流媒体存储则用它，否则用默认流媒体存储；前缀为 `media/<jobId>-<attempt>/`（每次领取不同，重新转码不会覆盖正在播放的产物）。Worker 只管往 `output` 里写。
- 源 URL 是预签名 GET：归档存储是对象存储时直接指向归档对象，否则指向暂存的 `source/<sha256>`。
- Worker 的 complete/fail 结果先持久化到磁盘（「待完成」，`complete.json` / `fail.json`），MediaCenter 不可达时重试并改投 `reportUrl`（§11，只投一次），投递成功后才删除；重启后立即续投。网络类失败（存储不可达、超时等）不算任务失败，保留工作目录：MediaCenter 可达时照常上报失败（用户重试时复用目录）；MediaCenter 不可达时任务仍算运行中（占槽位、留在心跳列表），Worker 按退避（30 秒、1、2、4、5 分钟封顶）从工作目录在本机续做，直到完成、真正失败或 MediaCenter 回 409/404/410；不改投后端。
- 任务状态在 MediaCenter 内另有 Pending（未确认或已暂停）；各阶段与目标流程见 §2 第 4、5 步。

```jsonc
// Job
{
  "id": "uuid", "sourceSha256": "...", "sourceSize": 123,
  "source": { "url": "S3 预签名 GET（归档对象或 source/<sha256>）", "fileName": "a.mkv" },
  "output": { "endpoint": "https://host", "region": "...", "bucket": "...", "accessKeyId": "...", "secretAccessKey": "...",
              "sessionToken": null, "prefix": "media/<jobId>-<attempt>/" },
  "plan": {
    "segmentSeconds": 6, "preset": "slow",
    "video": [ { "id": "1080-h265", "codec": "h265", "width": 1920, "height": 1080, "crf": 22, "maxKbps": 6000 } ],
    "audio": [ { "trackIndex": 0, "codec": "aac", "kbps": 192, "channels": 2, "normalize": true,
                 "loudnessTarget": -16, "truePeak": -1.5 } ],
    "subtitles": [ { "trackIndex": 0, "format": "webvtt" } ],
    "tonemapHdr": false, "deinterlace": false
  }
}
```

### Worker 转码方式
- 每个 I 帧（每 `segmentSeconds` 强制 IDR，闭合 GOP）为一段 HLS，先在本地工作目录逐段保存（可断点续做），最后合并为**每个产物一个 fMP4 文件**，HLS 播放列表用 `#EXT-X-BYTERANGE` 指向该文件。
- 上传的成果：每个视频阶梯一个文件、每条音轨一个文件、每条字幕一个 `.vtt`（PGS 原样 `.sup`）、各自的 media playlist、`bitrate.json`（每秒码率）、`manifest.json`。**不做缩略图、不做 VMAF。**
- ffmpeg/ffprobe 不随包分发：首次运行与更新时自动下载（jellyfin-ffmpeg 或 BtbN 构建），校验所需编码器（libx265、libx264、libfdk/aac、loudnorm）。
- 更新与下载分离：独立的 updater 轮询 GitHub Release（`suujonH/DoushaMediaWorker`），发现新版本立即下载并在任务间隙切换。

```jsonc
// manifest（上传到 <prefix>manifest.json，并作为 complete 的请求体）
{
  "jobId": "uuid", "sourceSha256": "...", "durationMs": 1234567,
  "video": [ { "id": "1080-h265", "codec": "h265", "width": 1920, "height": 1080, "frameRate": 23.976,
               "bitRate": 4800000, "peakBitRate": 9000000, "key": "media/<jobId>-<attempt>/video/1080-h265.mp4",
               "playlistKey": "media/<jobId>-<attempt>/video/1080-h265.m3u8", "codecs": "hvc1.2.4.L120.90", "size": 123 } ],
  "audio": [ { "trackIndex": 0, "codec": "aac", "channels": 2, "bitRate": 192000, "language": "jpn", "title": null,
               "isDefault": true, "key": "media/<jobId>-<attempt>/audio/0.mp4", "playlistKey": "media/<jobId>-<attempt>/audio/0.m3u8",
               "codecs": "mp4a.40.2", "loudness": -16.0, "size": 123 } ],
  "subtitles": [ { "trackIndex": 0, "format": "webvtt", "language": "chi", "title": null, "isDefault": false,
                   "isForced": false, "key": "media/<jobId>-<attempt>/subs/0.vtt", "size": 123 } ],
  "bitrateKey": "media/<jobId>-<attempt>/bitrate.json",
  "files": [ { "key": "...", "size": 123, "sha256": "..." } ]
}
```

### bitrate.json（Worker 输出）
`{"intervalSeconds":1,"video":[{"id":"1080-h265","kbps":[...]}],"audio":[{"id":"0","kbps":[...]}]}`
trackIndex = 同类流中的序号（ffmpeg `0:a:N` / `0:s:N`），与 resource.db 的 AudioInfo/SubtitleInfo.TrackIndex 一致。progress.speed：转码时为倍速，下载/上传时为 B/s。音频编码可为 aac/opus/flac。
Worker 补充：409/404/410 = 丢弃任务，401 = 重新注册；心跳列出所有运行中任务（含重启后从磁盘恢复的）。不支持的位图字幕跳过并警告。

## 5. 存储

存储是 `app.db` 的 `Storage` 表（可多个），取代原来的「NAS 归档目录 / S3 分发桶 / S3 媒体桶」三个固定位置。

- **类型（Kind）**：`R2`、`Local`（本地目录或 NAS，可为 UNC）、`S3`（Amazon S3 或兼容存储）。Endpoint 只存主机名，协议由 `UseHttp` 决定（下发给 Worker 时拼成完整 URL）。密钥为 DPAPI 字符串，凭据只存在 MediaCenter 设置里，通过任务下发给 Worker。
- **角色**：0 或 1 个**归档**存储（任何类型，`IsArchive`）；0 或 1 个**默认流媒体**存储（`IsDefaultStreaming`，只能是开启了外部访问的 R2/S3）。本地目录只能做归档（Worker 无法上传到本机目录）。添加存储时若还没有归档存储，自动设为归档。媒体可单独指定流媒体存储（`Item.StreamingStorageId`），否则用默认。
- **外部访问**（每个存储单独设置）：`AccessMode` = `None`（不提供）/ `Backend`（由 Backend 提供）/ `Worker`（由 Cloudflare Worker 提供）；`Delivery` = `Hmac`（签发 HMAC，仅 R2/S3）/ `Proxy`（代理转发）；`HmacTtlSeconds`、`CacheControl`。`None` 时不能作默认流媒体存储。
- **键布局**：

| 内容 | 键 |
| --- | --- |
| 归档 | `File.ArchivePath`（对象存储在前面加归档前缀，默认 `archive/`，由存储的 Path 设定） |
| 源暂存（仅归档在本地目录时） | `source/<sha256>`，在默认流媒体存储中，任务结束即删除 |
| 图片（MediaCenter 缩小后上传，只在默认流媒体存储） | `images/<sha256>/1280`、`images/<sha256>/2560`（`<sha256>` 为图片字节的 SHA-256；Image 条目本身用 2560） |
| 转码产物 | `media/<jobId>-<attempt>/`（旧数据为 `media/<sha256>/`，以 `TranscodeOutput.Prefix` 为准） |
| 回收站 | `.replaced/<旧sha256>.<ext>`（对象存储同样在归档前缀之下） |

- **归档命名**（`ArchiveNaming`，只按 DB 的媒体库树计算，从不读磁盘；段内非法字符换成 `_`，每段不超过 100 字符）：
  - 未分类或尚未整理：`未分类/<Uid>.<ext>`（扩展名小写）。
  - 单片（库直属视频）：`片名 (年份)/片名 (年份).ext`。
  - 剧集（媒体 > 季）：`媒体名/Season 01/媒体名 - S01E03.ext`（季号取自 `Item.Number`，否则从名称识别「第 N 季 / Season N / S N」）。
  - 媒体下的其他分组：`媒体名/分组名/媒体名 - 分组名 - 03.ext`。
  - 媒体直属视频：`媒体名/媒体名 - 03.ext`；只有分组没有媒体时分组代替媒体：`分组名/分组名 - 03.ext`。
  - 序号为同级视频的位置（两位）；名称冲突在 DB 内加 ` (2)`。拖入媒体库后由 `ArchiveOrganizer` 移动归档并改 DB，启动时把命名不符的改名。
- **替换与回收站**：替换文件时旧归档先移到 `.replaced/`，新内容写到同一命名位置；回收站文件在该内容的新产物完成后才清理（延迟清理，到期由 `PurgeService` 每 5 分钟处理 `PendingPurge`，失败按指数退避重试）。被淘汰的旧产物前缀在新产物完成 1 小时后删除；失败/取消/收回的本次输出前缀 10 分钟后删除。
- **删除存储**：15 秒内测得为空 → 确认后删除；无法连接 → 「无法连接，仍要删除？」；不为空 → 「目录不为空，请先迁移资源。」。删除后清除指向它的 `File.Archive*`。默认不读取目录内容。
- **Backend 提供外部访问**：`Delivery = Hmac` 时 Backend 对存储键签发 SigV4 预签名 GET URL 并重定向（TTL 取 `HmacTtlSeconds`，默认 21600 秒；URL 在 Backend 内缓存）；`Proxy` 时发 `/media/<storageId>/<key>?e=<到期秒>&s=<HMAC>`，Backend 用凭据签名后向存储拉取并透传 Range/ETag（`CacheControl` 缺省 `public, max-age=31536000, immutable`）；`/media` 的签名密钥由 `ADMIN_SECRET` 派生。播放列表、产物文件与图片（`/dousha/v1/images/{id}`，`?full=1` 取 2560）都走这一机制。
- **凭据**：Backend 只收到 `PUT /sync/v1/config` 的公开配置（§10）；密钥由 MediaCenter 写成 Worker 秘密键 `STORAGE_<存储 Id 去掉连字符并大写>`，值为 JSON `{"accessKeyId","secretAccessKey","sessionToken"}`（`sessionToken` 可为 null）。只为 `AccessMode = Worker` 的存储写入；Node 部署时同名环境变量。


## 6. catalog.db 结构（**遗留**：旧 C# Backend 专用，新后端不使用，待用户决定是否退役）

MediaCenter 曾生成 catalog.db 并 `POST /dousha/v1/catalog` 上传给旧 Backend；新后端没有该接口，直接读同步表（§3），Jellyfin 映射规则（下）仍适用于新后端。

时间为 Unix 毫秒；JSON 列为文本。`PRAGMA user_version` = catalog 结构版本（当前 2；Backend 也读 1，没有 Item.Extra）。

```sql
CREATE TABLE CatalogInfo (Key TEXT NOT NULL PRIMARY KEY, Value TEXT NOT NULL) WITHOUT ROWID;
-- Keys: Version (发布序号), GeneratedAt, MediaBaseUrl (可选)

CREATE TABLE Library (
    Id        TEXT    NOT NULL PRIMARY KEY,        -- uuid
    Name      TEXT    NOT NULL,
    Category  TEXT    NOT NULL,                    -- 只影响界面：Video / Music / Photo / Mixed
    SortOrder INTEGER NOT NULL DEFAULT 0
) WITHOUT ROWID;

CREATE TABLE Item (
    Id           TEXT    NOT NULL PRIMARY KEY,     -- uuid
    LibraryId    TEXT    NOT NULL REFERENCES Library (Id) ON DELETE CASCADE,
    ParentId     TEXT    REFERENCES Item (Id) ON DELETE CASCADE,
    Kind         TEXT    NOT NULL,                 -- Collection / Session / Video / Image / Audio
    Name         TEXT    NOT NULL,
    SortName     TEXT,
    SortOrder    INTEGER NOT NULL DEFAULT 0,       -- 同级排序（分类与子资源排序）
    Overview     TEXT,
    Year         INTEGER,
    PremiereDate INTEGER,
    OfficialRating TEXT,
    CommunityRating REAL,
    Genres       TEXT,                             -- JSON 数组
    Studios      TEXT,                             -- JSON 数组
    People       TEXT,                             -- JSON [{name, role, type}]
    ProviderIds  TEXT,                             -- JSON {"Tmdb": "...", "MetaTube": "..."}
    Extra        TEXT,                             -- JSON [{name, value}]：源文件的发行商和用户在「额外数据」里设置的字段（v2）
    DateCreated  INTEGER NOT NULL,
    DateModified INTEGER NOT NULL
) WITHOUT ROWID;
CREATE INDEX Item_Parent ON Item (ParentId, SortOrder);
CREATE INDEX Item_Library ON Item (LibraryId, SortOrder);

CREATE TABLE Media (                               -- Video / Audio 项目的播放源
    ItemId         TEXT    NOT NULL PRIMARY KEY REFERENCES Item (Id) ON DELETE CASCADE,
    SourceSha256   TEXT    NOT NULL,
    Duration       INTEGER NOT NULL,               -- ms
    StoragePrefix  TEXT    NOT NULL,               -- TranscodeOutput.Prefix，如 media/<jobId>-<attempt>/
    BitrateKey     TEXT
) WITHOUT ROWID;

CREATE TABLE VideoRendition (
    ItemId      TEXT    NOT NULL REFERENCES Item (Id) ON DELETE CASCADE,
    RenditionId TEXT    NOT NULL,                  -- 1080-h265
    Codec       TEXT    NOT NULL,                  -- h264 / h265
    Codecs      TEXT    NOT NULL,                  -- RFC 6381，如 hvc1.2.4.L120.90
    Width       INTEGER NOT NULL,
    Height      INTEGER NOT NULL,
    FrameRate   REAL    NOT NULL,
    BitRate     INTEGER NOT NULL,
    PeakBitRate INTEGER NOT NULL,
    Key         TEXT    NOT NULL,
    PlaylistKey TEXT    NOT NULL,
    PRIMARY KEY (ItemId, RenditionId)
) WITHOUT ROWID;

CREATE TABLE AudioTrack (
    ItemId      TEXT    NOT NULL REFERENCES Item (Id) ON DELETE CASCADE,
    TrackIndex  INTEGER NOT NULL,
    Codec       TEXT    NOT NULL,
    Codecs      TEXT    NOT NULL,
    Channels    INTEGER NOT NULL,
    BitRate     INTEGER NOT NULL,
    Language    TEXT,
    Title       TEXT,
    IsDefault   INTEGER NOT NULL,
    Key         TEXT    NOT NULL,
    PlaylistKey TEXT    NOT NULL,
    PRIMARY KEY (ItemId, TrackIndex)
) WITHOUT ROWID;

CREATE TABLE SubtitleTrack (
    ItemId     TEXT    NOT NULL REFERENCES Item (Id) ON DELETE CASCADE,
    TrackIndex INTEGER NOT NULL,
    Format     TEXT    NOT NULL,                   -- webvtt / pgs
    Language   TEXT,
    Title      TEXT,
    IsDefault  INTEGER NOT NULL,
    IsForced   INTEGER NOT NULL,
    Key        TEXT    NOT NULL,
    PRIMARY KEY (ItemId, TrackIndex)
) WITHOUT ROWID;

CREATE TABLE Chapter (
    ItemId       TEXT    NOT NULL REFERENCES Item (Id) ON DELETE CASCADE,
    ChapterIndex INTEGER NOT NULL,
    Start        INTEGER NOT NULL,                 -- ms
    Name         TEXT,
    ImageId      TEXT    REFERENCES Image (Id) ON DELETE SET NULL,
    PRIMARY KEY (ItemId, ChapterIndex)
) WITHOUT ROWID;

CREATE TABLE Image (                               -- 已缩小的图片（封面、海报、章节图、缩略图）
    Id     TEXT    NOT NULL PRIMARY KEY,           -- 图片字节的 sha256
    Mime   TEXT    NOT NULL,
    Width  INTEGER NOT NULL,
    Height INTEGER NOT NULL,
    Data   BLOB    NOT NULL
) WITHOUT ROWID;

CREATE TABLE ItemImage (
    ItemId    TEXT    NOT NULL REFERENCES Item (Id) ON DELETE CASCADE,
    Type      TEXT    NOT NULL,                    -- Primary / Backdrop / Thumb / Logo / Banner
    Ordinal   INTEGER NOT NULL DEFAULT 0,
    ImageId   TEXT    NOT NULL REFERENCES Image (Id),
    PRIMARY KEY (ItemId, Type, Ordinal)
) WITHOUT ROWID;

CREATE TABLE Trickplay (                           -- 进度条缩略图（拼图）
    ItemId     TEXT    NOT NULL REFERENCES Item (Id) ON DELETE CASCADE,
    Width      INTEGER NOT NULL,
    TileIndex  INTEGER NOT NULL,
    IntervalMs INTEGER NOT NULL,
    TileColumns INTEGER NOT NULL,
    TileRows   INTEGER NOT NULL,
    ImageId    TEXT    NOT NULL REFERENCES Image (Id),
    PRIMARY KEY (ItemId, Width, TileIndex)
) WITHOUT ROWID;
```

### MediaCenter 发布规则（图片尺寸、默认海报、Item.Extra 等规则同样适用于同步到新后端的数据）
- 只发布可播放内容：Video/Audio 需源文件已完成转码，Image 需原图在缓存中；没有可发布子项的 Collection/Session 不写入。
- 未进任何库的已转码视频放进「未分类」库；全部入库后该库消失。
- 图片按最长边缩放：海报等条目图片 1280，Image 条目本身的图片 2560；已是 JPEG/PNG/WebP 且够小则原样。输出 JPEG（透明时 WebP），图片 id = 输出字节的 SHA-256。旧 catalog.db 把字节存进 `Image` 表；新方式上传到默认流媒体存储 `images/<sha256>/1280|2560`（§5），后端不在服务端缩放。
- 没有 Primary 图片的视频条目，入库时自动设默认海报：视频内嵌封面，没有则截取第一帧（去隔行、方形像素）。之后可在条目编辑里改选：引用视频内的图片（封面或其他内嵌图片，直接引用同一文件），或上传图片（视频外的图片或视频截图都按上传处理，不与视频建立关联）。MediaCenter 转码列表的预览图同样是「封面，否则第一帧」，缓存在 cache/frames。
- 剧集/季的 SortOrder 默认等于集号/季号，用户可重排。
- ProviderIds：TMDb 电影与剧集都用 `"Tmdb"`；MetaTube 为 `"MetaTube": "provider:id"`。
- 文件标签：Item.Extra 依次是发行商（用户修改过的值，否则片源自带的值）和用户设置过的其他字段（不含标题，已删除的不写），名称用 MediaCenter 显示的中文名，自定义字段用用户起的名字。只供后续处理和关联推荐使用，Jellyfin 接口和 Web 都不显示，也不并入 Studios。

### Jellyfin 映射（Backend）
- Library → CollectionFolder（View）。Category 只决定 CollectionType（Video→movies/tvshows 由内容判断，Music→music，Photo→photos，Mixed→mixed）。
- Item.Kind：Collection 含 Session → Series/Season；Library 直属 Video → Movie；Session 下 Video → Episode（IndexNumber = 同级 Video 的序号）；Collection 直属 Video → Movie（BoxSet 子项）。
- 补充（Backend 实现）：不含 Session 的 Collection 在库根为 BoxSet、嵌套时为 Folder；不在 Collection 下的 Session 为 Folder；Session 外的 Image/Audio 为 Photo/Audio；Mixed 库 CollectionType 为 null（Kotlin SDK 无 mixed）；字幕以 External 流提供，不进 master playlist。
- Session 下的 Image / Audio：**Jellyfin 兼容接口不返回**（手机/TV 回退为只显示视频的 Season）；扩展 API 返回完整内容。
- 播放：`/Items/{id}/PlaybackInfo` 返回单一 HLS 源；`/Videos/{id}/master.m3u8` 由 VideoRendition/AudioTrack/SubtitleTrack 生成，media playlist 与文件走 S3 预签名或代理。

## 7. Backend 扩展 API（给 DoushaMediaWeb；新后端与旧 Backend 共有，`POST /catalog` 仅旧版）

前缀 `/dousha/v1`，鉴权同 Jellyfin 令牌（`Authorization: MediaBrowser Token="..."` 或 `X-Emby-Token`）。
- `GET /libraries` → [{id, name, category, sortOrder}]
- `GET /items/{id}` → 完整项目（含 kind、子项数、extra: [{name, value}]）
- `GET /items/{id}/children?kinds=&sort=` → 子项（含 Image/Audio，按 sortOrder）
- `GET /images/{imageId}` → 图片：Hmac 时 302 到预签名 URL，Proxy 时由后端透传；`?full=1` 取 2560 大图（没有则回退 1280），默认 1280
- `GET /items/{id}/media` → 播放信息（master URL、音轨、字幕、章节；新后端的 `trickplay` 恒为空）
- `GET /catalog/version` → {version, generatedAt}；新后端的 `version` = `SyncMeta.CatalogVersion`（每次推送/快照 +1），`generatedAt` 为上次同步时间
- `POST /catalog`（**遗留，仅旧 C# Backend**）：请求体为 catalog.db 原始字节，`X-Emby-Token` 为管理员令牌；原子替换并重新打开。新后端已移除。

响应约定（Web 已按此实现）：
- Library.id 与 Jellyfin CollectionFolder id 相同（比较时忽略大小写和连字符）。
- children 返回 `{items:[{id, kind, name, sortOrder, overview?, duration?(ms), images:[{type, imageId}]}]}`。
- 所有 `/dousha/v1` 请求都接受 `?api_key=` / `?ApiKey=`（`<img>` 无法带请求头）。
- 返回的 id 为 Jellyfin "N" 格式（32 位十六进制，无连字符）；另带 jellyfinType、width/height、userData、indexNumber。
- Jellyfin `SortBy=Default` = 按 SortOrder 升序。
- Session 内音频可通过普通 Jellyfin Items / PlaybackInfo 接口按 id 播放（只是不出现在列表里）。

## 8. MediaCenter 其余功能（与旧 AdminTools 对齐并扩展）
- 媒体库：新建库 → 添加媒体（窗口：手动输入，或选“自动”+ 刮削站点（MetaTube 提供者、TMDb 等 Jellyfin 默认刮削源）+ ID 先行刮削）；预存封面等图片到本地；进入项目后右侧可确认/选择已编码的数据。
- 转码列表、Worker 列表（在线、槽位、进度、错误）、错误列表、无损剪切、合并/拆分、片头片尾、字幕编辑与测试、封面选帧、重复检测（来自旧 AdminTools 的功能清单）。
- 字幕组式流水线：字幕校对、ASR 生成、时间轴对齐、压制前后质量比对（VMAF/SSIM/PSNR）。
- MCP 服务：把上述能力（查询文件/媒体信息、入队转码、查任务、库与刮削、字幕工具、质量比对）提供给 Agent 调用。

## 9. 通用约定（所有子项目）
- 代码注释英文、只写关键处；面向用户的界面文字中文；README 简略。
- 每个仓库有 CI（GitHub Actions）：push/PR 时构建与测试；打 `v*` 标签时出 Release 产物。
- 及时 Commit 并 Push；信息简短，无署名行。
- 外部二进制（ffmpeg 等）不进包，由脚本/程序自动下载安装。
- 更新走 GitHub Release，不再单独抓取。
- **用户体验优先**：所有选项都在设置界面中可见、可改，但日常操作尽量简单、智能：
  - 能推算的信息不让用户输入（分辨率阶梯、码率上限、语言、路径等）；
  - 用可修改的预设（带合理默认值）驱动流程，常用操作一键完成；
  - 高级项折叠在“高级”里；设置按少量清晰的分类组织。

## 10. 同步协议（MediaCenter ⇄ Backend；客户端 `SyncService`，服务端 `DoushaMediaBackend/server/src/sync/`）

- 目的：把本地 `resource.db` 的同步表（§3）推送到远端（Cloudflare Worker + D1，或 Node + SQLite），远端同一时间只接受 1 个 MediaCenter（租约）。本地为准；重新连上时先拉取远端在断连期间产生的变更（目前只有远端报告 `JobReport`，§11），再推送。不做多 MediaCenter 合并，也不做冲突解决。
- 基址 `<BackendUrl>/sync/v1`，`Authorization: Bearer <ADMIN_SECRET>`（错误 → 401）。JSON camelCase；**例外**：同步行对象（`row`、快照 `tables` 下的行）的键是列名原样（如 `"Sha256"`），`tables` 的键是表名原样（如 `"File"`）。所有响应体都是 JSON（成功至少 `{}`）；错误体 `{"error":"中文说明"}`；时间为 Unix 毫秒。
- 远端表结构：无类型、无外键、无触发器（§3）。`ChangeReader` 按「当前内容」发送行，跨批次可能先到引用方（如 `File.OutputId` 先于其 `TranscodeOutput`），远端外键会让该批永远失败；本地删除的级联会触发子表 DELETE 触发器，`ChangeLog` 已带上每一行的 `D`，远端无需级联。
- `POST /lease {centerId, token?}`（`token` 可为 null）→ 200 `{token, expiresAt, appliedSeq, schemaVersion}`；409 `{holder, expiresAt}`（其他 MediaCenter 持有未过期租约）。租约 300 秒，每个带 token 的合法请求都顺延到 now + 300 秒；MediaCenter 每 60 秒同步一次即续租；同一 `centerId` 可直接重取（重启后无需等过期）。`schemaVersion` 在第一次快照完成前为 0，之后为后端编译常量 `SYNC_SCHEMA_VERSION`。
- `POST /push {token, baseSeq, upToSeq, changes:[{table, key:[…], op:"U"|"D", row:{列:值}|null}]}` → 200 `{appliedSeq}`（= upToSeq）；409 租约失效；412 `{appliedSeq}`（baseSeq ≠ 远端 appliedSeq）；`changes.length > 2000` 或 `upToSeq < baseSeq` → 400。`changes` 可为空（ChangeLog 里只有非同步表的条目时仍推进 upToSeq）。同一批里同 (表, 键) 只保留最后一次，行按当前内容读取，已不存在则 op 为 `D`。后端先删后写，每条语句用 `json_each(?)` 一次处理一批行（避开 D1 每语句 100 个绑定参数的上限），可分多次 batch，**最后一个 batch 才写 `AppliedSeq`**——中途失败时客户端以同一 baseSeq 重推，upsert/delete 幂等，结果收敛。
- `POST /snapshot {token, part, last, upToSeq, tables:{表:[行]}}`：每个分片只带 1 个表、≤ 500 行，分片号跨表连续递增，不连续 → 400；空库只发一个 `{part:0, last:true, tables:{}}`。各分片写入 `Snap_<表>`；`last = true` 的分片在一个 batch 内清空正式表、从暂存表复制、清空暂存表、写 `AppliedSeq = upToSeq` 与 `SchemaVersion`，读者不会看到半空的库。→ 200 `{appliedSeq}`。
- `GET /remote-changes?after=<seq>&token=<t>` → `{changes:[{seq, table, key, op, row}], lastSeq}`，每次最多 500 条，`lastSeq` 为最后一条的 seq（没有则等于 after）；`POST /ack {token, seq}` → 删除 `Seq ≤ seq` 的远端变更，200 `{}`。本地应用规则：同一键在本地有未推送变更 → 本地为准，跳过。
- `PUT /config {token, storages:[…], workers:[…]}` → 200 `{}`。`storages` 只含 `AccessMode ≠ None` 的 R2/S3 存储：`{id, kind, bucket?, endpoint?, region?, useHttp, forcePathStyle, accessMode: "Backend"|"Worker", delivery: "Hmac"|"Proxy", hmacTtlSeconds, cacheControl?, isDefaultStreaming}`（R2 已填实际值 `<accountId>.r2.cloudflarestorage.com` / `auto`；`endpoint` 为 null 表示 AWS，主机 `s3.<region>.amazonaws.com`）。`workers` 为 `[{id, name, tokenHash}]`，`tokenHash` = 调度令牌 UTF-8 的 SHA-256 小写十六进制，供 §11 鉴权。密钥不在其中（§5）。
- 图片：推送 `ItemImage` / `ImageInfo` 前，`ImagePublisher` 把引用到的图片缩小后上传到默认流媒体存储 `images/<sha256>/1280|2560`，用 `ImageUpload` 记录已上传的（§5）。
- 客户端流程（`SyncService`）：取租约 → `appliedSeq < PushedSeq` 或 `schemaVersion` 不符 → 发送快照；`appliedSeq > PushedSeq` → 以远端为准对齐 → `PUT /config` → 拉取远端变更、应用、`ack` → 循环推送（412 回到对齐步骤）。变更来自 `ChangeLog`（本地序号 `Seq`），`SyncState` 记 `PushedSeq / PulledSeq / LastError`；每批成功后清理已推送的 `ChangeLog`。网络错误显示「离线」并保留变更，下次重试；租约被占用时只显示状态、不推送；后端 `syncSchemaVersion` 与本机不一致时提示更新后端。
- 同步表结构版本 `SyncSchema.Version`（当前 14）只在同步表结构变化时提升，与 `resource.db` 的 user_version（当前 15）脱钩；后端 `SYNC_SCHEMA_VERSION`、Worker 包的 `manifest.json`（`syncSchemaVersion`）都要与之一致。

## 11. 远端报告（转码 Worker → Backend，MediaCenter 离线期间）

- 转码 Worker 完成/失败时先报给 MediaCenter（§4）；MediaCenter 不可达时，把结果 POST 到心跳返回的 `settings.reportUrl`（Backend 的 `/report/v1`）。Worker 不读响应体，任何 2xx 视为成功；结果在 Worker 磁盘上保留到投递成功。
- 鉴权：`Authorization: Bearer <Worker 的调度令牌>`；Backend 取令牌的 SHA-256 小写十六进制，与 `PUT /config` 的 `workers[].tokenHash` 比对；不认识 → 401；格式错 → 400。
- `POST /report/v1/jobs/{jobId}/complete {prefix, manifest}`：`prefix` = `media/<jobId>-<attempt>/`，`manifest` 为 §4 的 manifest。`POST /report/v1/jobs/{jobId}/fail {prefix, error, log?}`。→ 200 `{seq}`；`jobId` 经 URL 转义，后端解码。同一 (jobId, prefix) 只记第一份，重复报告返回同一 seq。
- 后端写入 `RemoteChange`，对应远端变更 `{seq, table:"JobReport", key:[jobId, prefix], op:"U", row:{workerId, kind:"complete"|"fail", prefix, manifest|null, error|null, log|null, reportedAt}}`。MediaCenter 下次同步经 `remote-changes` 拉取，由 `DispatchService.ApplyReports` 落地（等同 §2 的「完成」/「失败」），然后 `ack`。
- 报告只是转交结果：前缀（`media/<jobId>-<attempt>/`）或 WorkerId 与当前任务不符、任务已取消或不在运行，报告直接忽略，该前缀由收回/取消时已排队的清理删除。例外：任务因「Worker 失联」被标为失败，而同一 Worker 的同一次输出完成报告到达时，撤销该前缀的清理并恢复任务，按正常完成处理。

## 12. Cloudflare 部署（MediaCenter 一键完成）

- 部署包：`DoushaMediaBackend` Release 的 `dousha-backend-worker.zip`（根目录只有单文件 ES 模块 `worker.js`，无外部 import，加 `manifest.json` = `{version, syncSchemaVersion, compatibilityDate}`）与 `DoushaMediaWeb` Release 的 `dousha-web.zip`；也可在设置里指定本地包目录（`worker/worker.js`、`worker/manifest.json`、`web/**`）代替下载。`manifest.json` 的 `syncSchemaVersion` 与本机不一致时拒绝部署。
- 资源命名：D1 数据库 `<name>-db`，KV 命名空间 `<name>-web`，Worker 名 `<name>`。
- 绑定：`DB`（D1）、`WEB`（KV）、`SERVER_NAME`（plain_text，`DoushaMedia`）；秘密键 `ADMIN_SECRET`（同步管理授权，`/media` 签名派生也用它）、`STORAGE_<ID>`（§5，只为 `AccessMode = Worker` 的存储写）；`keep_bindings` 保留已有 secret_text。
- Web 托管：文件存入 KV，键 `web/<版本>/<路径>`，`web/current` 为当前版本（Release tag 或本地目录内容哈希前 12 位）；后端在 `/web/` 提供，`/` 与 `/web` 302 到 `/web/`，`/web/config.json` 由后端生成。Node 部署从 `DOUSHA_WEB_DIR` 目录读取。
- 部署后健康检查：`GET <Url>/System/Info/Public`（无鉴权、新建的空库）必须返回 200。首次同步时 `schemaVersion` 为 0，MediaCenter 发送快照。
- Node 部署（Docker/自建）：`node server.mjs`，环境变量 `ADMIN_SECRET`、`DOUSHA_DB`（SQLite 路径）、`DOUSHA_WEB_DIR`、`DOUSHA_PUBLIC_URL`、`STORAGE_<ID>` 等，见 `DoushaMediaBackend/server/README.md`。

## 13. 用户管理

Jellyfin/Web 用户只在 MediaCenter「外部访问 › 用户」管理（Web 不再有管理页，首个管理员仍由 `/wizard` 创建）。MediaCenter 用发布设置里的 `BackendUrl` 与令牌（`Authorization: Bearer <AdminSecret>`）调用：

- `GET /admin/v1/users` → `{users:[{id, name, isAdmin, hasPassword, lastLoginAt}]}`（`lastLoginAt` 毫秒或 null，按名字排序）。
- `POST /admin/v1/users {name, password?, isAdmin?}` → `{id}`；名字为空 400，重名（不分大小写）409。
- `PUT /admin/v1/users/{id} {name?, password?, isAdmin?}` → `{}`；`password` 为 `""` 清除密码；改密码会注销该用户所有令牌；不存在 404；重名 409；取消最后一个管理员 409。
- `DELETE /admin/v1/users/{id}` → `{}`；同时删除令牌、播放状态与显示偏好；删除最后一个管理员 409。
- 错误体统一为 `{error}`；未设置 `ADMIN_SECRET` 时 503，令牌错误 401。
