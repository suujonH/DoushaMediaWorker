# DoushaMedia 总体设计（2026-12-11 起草，所有 DoushaMedia* 子项目共用）

本文件是各子项目的共同约定。改动跨项目契约（调度协议、产物清单、catalog.db 结构、Backend 扩展 API）时，必须同步更新本文件。
参考代码：`E:\prj\DoushaMedia\refRepo`（Jellyfin 全家、metatube-community）。旧实现：`E:\prj\dousha-media`（admin-tools、worker、jellyfin 分支、plans），只参考流程，不照搬。

## 1. 组件与职责

| 项目 | 技术 | 职责 |
| --- | --- | --- |
| DoushaMediaCenter | .NET 10 + Avalonia，Windows 桌面 | 管理端全部：拖入、分析、编辑、码率选择、归档上传、**转码任务分发服务器**、结果登记、缩略图、VMAF、媒体库与刮削、生成 catalog.db 并发布给 Backend、MCP 服务 |
| DoushaMediaWorker | .NET 10 控制台，win-x64 / linux-x64 | 只做转码：轮询 MediaCenter 领任务 → 从 S3 分发桶下载源 → 转码 → 上传产物到 S3 媒体桶 → 上报文件清单。自更新（GitHub Release 轮询） |
| DoushaMediaBackend | .NET 10 ASP.NET Core，Linux/Docker | 播放服务：只读 catalog.db，提供 **Jellyfin 兼容 API（只到播放为止，不含管理端）**，加上 Web 用的扩展 API。不刮削、不实时转码 |
| DoushaMediaWeb | jellyfin-vue 分支（Vue 3 + Vite） | Web 客户端：Jellyfin 能力 + Dousha 扩展（Session 内图片/音乐、分类与子资源排序） |

不再存在：旧的 Jellyfin 分支服务器、AdminTools、Worker 内的 VMAF/缩略图、归档桶/转码桶之分（统一为“归档目录”）、Request 同步数据库。

## 2. 文件级流程（视频）

1. **拖入**：MediaCenter 计算 SHA-256（大小+修改时间相同则跳过）、ffprobe、读包分析（码率、可变帧率、**每秒码率**）、隔行检测（声明隔行时用 idet 抽样 500 帧，隔行帧 ≥2% 记为隔行 → plan.deinterlace）、HDR（color_transfer 为 PQ/HLG → plan.tonemapHdr）、提取内嵌图片。已登记文件缺少后加的检测项（Interlaced 为空）时，再次添加会重新分析。信息写本地 `resource.db`，拖入文件的本地路径记在 `File.LocalPath`（不显示，供之后优先使用本地资源）。读取时本地有原片用本地，没有直接读 NAS 归档；工作目录只放编辑时需要完整下载的文件。
2. **编辑（可选，流程化）**：编辑元数据（MediaCenter 元数据面板是选中视频的预览，按 文件/视频/章节/音频/字幕/额外数据 分组，只读查看（单选播放用的音轨与字幕，强制字幕始终显示；点章节时间跳转并暂停）；唯一的修改是「额外数据」的「删除属性和个人信息」：弹窗列出 ffprobe 读到的文件标签，确认后显示进度，无损重封装去掉这些标签（只写标准标签、不写 ffmpeg 自己的 encoder/创建时间，TS 转 MKV），同时更新本地原片（旧文件进回收站）与 NAS 归档，不上传分发桶；文件因此得到新 Sha256，resource.db 各表改指新 Sha256，未完成的任务回到待确认。需要重新编码的输出设置（编码、码率、保留/丢弃轨道等）在「转码设置」窗口编辑，存 `MediaEdit`，随文件改名保留。发布 catalog 时文件标题用作未分类条目名，发行商和其他标签写进 Item.Extra）、删除音轨、去广告（无损剪切）、去水印（任务列表右键「编辑…」窗口，任何任务状态、本地或 NAS 有文件即可打开）：左侧「选区」，每个选区可切换类型——目标（框选一次后自动标注并现场微调 RF-DETR 分割模型，按间隔扫描全片）、区域（框选区域本身为遮罩，按检测到的出现时段生效，用于跑马灯、固定或轮换的广告字）、马赛克（内置 rfdetr-v6，无需框选）；时间轴每个选区一行显示检测到的时段，右侧「范围」可跳转或删除；扫描间隔与阈值默认值在设置「编辑」。去除用 LTX-Video 13B distilled 按逐帧遮罩（采样间插值、扩展）重绘：「试看」只处理选中范围（或当前位置前后 10 秒）对比原片，「预览去除」输出整片到临时目录，确认后替换（与「删除属性和个人信息」一样替换本地原片与 NAS 归档、得到新 Sha256；文件正在归档、上传或转码时不能替换）。脚本 `Tools/delogo/edit.py`（JSON 行协议），模型路径在设置「编辑 › 高级」。）、字幕处理（校对、生成、时间轴对齐）。编辑产生新文件 = 新 Sha256，旧记录删旧插新（见 resource.db 约定）。
3. **选择码率**：用户选定阶梯（分辨率×编码×CRF/上限）后，加入转码列表。允许先转码，之后再分类、归档、入库。
4. **任务阶段**：每个转码任务分五个阶段，各自记录状态（未开始/进行中/暂停/完成/失败）与进度（`JobStage` 表）。失败不自动重试，由用户点该阶段重试；进行中的阶段可暂停、继续。
   - **归档**：加入转码列表即开始复制到 **NAS 归档目录**（永久，SHA-256 命名，大小一致视为已归档）。不阻塞后续阶段。
   - **已确认**（确认编码）：转码设置与编辑（去广告、去水印等）已定稿，Worker 可以领取。
   - **分发桶**：源文件上传到 **S3 分发桶**（临时）。设置「自动上传分发桶」开启时加入即上传，否则确认时上传，也可手动上传。已确认且已上传才进入 Worker 队列（排队不算开始）。
   - **转码**：Worker 领取到下载、转码、合并。
   - **资源处理**：Worker 上传 HLS 到媒体桶并上报完成，MediaCenter 登记产物、更新本地库。
   用户拖入的原片永不自动删除；工作目录里程序自己的副本在归档与分发桶都完成后删除。MediaCenter 里选中任务只读数据库显示元数据，播放时才打开文件：本地原片优先，没有则读 NAS 副本。
   - 本地没有文件而需要再编辑时：从 NAS 下载 → 修改 → 覆盖 NAS 归档 → 重新加入转码列表。
5. **分发**：Worker 轮询领取任务，按计划转码并上传产物，上报清单。
6. **收尾**：完成或失败后，删除 S3 分发桶里的源文件；NAS 归档保留。
7. **缩略图**（用户手动开始）：MediaCenter 通过 HTTP Range 拉取 HLS 产物截取原图，原图存本地 `resource.db`，按设置缩小后存进 catalog.db。
8. **VMAF**（按需）：MediaCenter 下载产物自行计算，永久保存在本地 `resource.db`。
9. **入库与发布**：媒体库、刮削信息、产物信息写进 catalog.db，上传到 Backend。

### 音频规则
- 响度归一化（EBU R128 两遍 loudnorm，目标 -16 LUFS / -1.5 dBTP，可设置）。
- 输出码率上限 = min(设定码率, 源音轨码率)，绝不高于源。

## 3. 两套 SQLite

| 库 | 所在 | 内容 |
| --- | --- | --- |
| `resource.db`（本地管理库） | MediaCenter 运行目录；结构随仓库提交，输出为 `schema/resource.db` 模板，启动时缺失则复制、user_version 变大则按同名列搬迁旧数据（旧文件留作 `resource.v{n}.db`） | 只供管理用：File / FileDerivation / MediaInfo / AudioInfo / SubtitleInfo / ImageInfo / Chapter、MediaEdit（转码输出设置）、每秒码率、转码记录与错误、转码阶段（JobStage）、媒体库（Library / Item / ItemFile / ItemImage，发布时转成 §6）、VMAF、原图缩略图、任务、日志（Log，每次运行的全部日志，界面只显示本次） |
| `catalog.db`（后台库） | MediaCenter 生成，发布到 Backend | 播放时需要的一切；结构见 §6。Backend 只读，整体替换 |

Backend 自己另有 `state.db`（用户、登录令牌、播放进度、收藏），不随 catalog 替换。

## 4. 调度协议（MediaCenter ⇄ Worker，HTTP+JSON，Worker 轮询）

- MediaCenter 内嵌 Kestrel，默认 `http://0.0.0.0:8780`，前缀 `/api/dispatch/v1`。JSON 用 camelCase，枚举为字符串。
- 鉴权：首次 `POST /workers/register {joinSecret, name, host}` → `{workerId, token}`；之后所有请求带 `Authorization: Bearer <token>`。
- `POST /workers/heartbeat {slots, running:[jobId], host:{cpu, memory, gpu?}, version}` → `{settings:{maxSlots, cpuLimit}}`（每 15 秒）。
- `POST /jobs/claim {freeSlots}` → `200 Job` 或 `204`（Worker 每 10 秒或空闲即调）。
- `POST /jobs/{id}/progress {phase: Downloading|Transcoding|Merging|Uploading, percent, speed?}`。
- `POST /jobs/{id}/complete {manifest}`；`POST /jobs/{id}/fail {error, log?}`。
- 任务 30 分钟无心跳/进度即收回，标为失败（不自动重新分配，由用户重试）。
- progress/complete/fail 在任务已不属于该 Worker（取消或收回）时返回 409；阶段无效或 manifest 的 sha 不符返回 400；令牌无效 401。
- 心跳中缺少某个已领取超过 2 分钟的任务 = Worker 重启，任务标为失败（Worker 失联）。`fail` 同样不自动重试。
- 用户暂停转码/资源处理时，任务收回，Worker 之后的 progress/complete 得到 409，应停止该任务；继续时重新排队。
- `Job.output.forcePathStyle`（bool）；AWS 时 `endpoint` 为 null；`sessionToken` 目前恒为 null。
- 任务状态在 MediaCenter 内另有 Pending（未确认或已暂停）；各阶段细节见 §2 第 4 步。

```jsonc
// Job
{
  "id": "uuid", "sourceSha256": "...", "sourceSize": 123,
  "source": { "url": "S3 预签名 GET（分发桶）", "fileName": "a.mkv" },
  "output": { "endpoint": "...", "region": "...", "bucket": "...", "accessKeyId": "...", "secretAccessKey": "...",
              "sessionToken": null, "prefix": "media/<sha256>/" },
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
               "bitRate": 4800000, "peakBitRate": 9000000, "key": "media/<sha>/video/1080-h265.mp4",
               "playlistKey": "media/<sha>/video/1080-h265.m3u8", "codecs": "hvc1.2.4.L120.90", "size": 123 } ],
  "audio": [ { "trackIndex": 0, "codec": "aac", "channels": 2, "bitRate": 192000, "language": "jpn", "title": null,
               "isDefault": true, "key": "media/<sha>/audio/0.mp4", "playlistKey": "media/<sha>/audio/0.m3u8",
               "codecs": "mp4a.40.2", "loudness": -16.0, "size": 123 } ],
  "subtitles": [ { "trackIndex": 0, "format": "webvtt", "language": "chi", "title": null, "isDefault": false,
                   "isForced": false, "key": "media/<sha>/subs/0.vtt", "size": 123 } ],
  "bitrateKey": "media/<sha>/bitrate.json",
  "files": [ { "key": "...", "size": 123, "sha256": "..." } ]
}
```

### bitrate.json（Worker 输出）
`{"intervalSeconds":1,"video":[{"id":"1080-h265","kbps":[...]}],"audio":[{"id":"0","kbps":[...]}]}`
trackIndex = 同类流中的序号（ffmpeg `0:a:N` / `0:s:N`），与 resource.db 的 AudioInfo/SubtitleInfo.TrackIndex 一致。progress.speed：转码时为倍速，下载/上传时为 B/s。音频编码可为 aac/opus/flac。
Worker 补充：409/404/410 = 丢弃任务，401 = 重新注册；心跳列出所有运行中任务（含重启后从磁盘恢复的）。不支持的位图字幕跳过并警告。

## 5. 存储

- **NAS 归档目录**：原始文件永久保存，路径由 MediaCenter 设置（如 `\\nas\MediaArchive`），按 `<sha256 前2位>/<sha256>.<ext>` 存放；可读性目录（作品名）由 MediaCenter 另行维护。
- **S3 分发桶**：仅放待转码源文件，键 `source/<sha256>`，任务结束即删除。
- **S3 媒体桶**：转码产物，键前缀 `media/<sha256>/`。Backend 用预签名 URL 或代理提供播放。
- 凭据只存在 MediaCenter 设置里（DPAPI 加密），通过任务下发给 Worker。

## 6. catalog.db 结构（MediaCenter 生成，Backend 只读）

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
    StoragePrefix  TEXT    NOT NULL,               -- media/<sha256>/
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

### MediaCenter 发布规则
- 只发布可播放内容：Video/Audio 需源文件已完成转码，Image 需原图在缓存中；没有可发布子项的 Collection/Session 不写入。
- 未进任何库的已转码视频放进「未分类」库；全部入库后该库消失。
- 图片按最长边缩放：海报等条目图片 1280，Image 条目本身的图片 2560；已是 JPEG/PNG/WebP 且够小则原样。输出 JPEG（透明时 WebP），`Image.Id` = 输出字节的 SHA-256。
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

## 7. Backend 扩展 API（给 DoushaMediaWeb）

前缀 `/dousha/v1`，鉴权同 Jellyfin 令牌（`Authorization: MediaBrowser Token="..."` 或 `X-Emby-Token`）。
- `GET /libraries` → [{id, name, category, sortOrder}]
- `GET /items/{id}` → 完整项目（含 kind、子项数、extra: [{name, value}]）
- `GET /items/{id}/children?kinds=&sort=` → 子项（含 Image/Audio，按 sortOrder）
- `GET /images/{imageId}` → 图片字节（长缓存）
- `GET /items/{id}/media` → 播放信息（master URL、音轨、字幕、章节、trickplay）
- `GET /catalog/version` → {version, generatedAt}
- `POST /catalog`：请求体为 catalog.db 原始字节，`X-Emby-Token` 为管理员令牌；原子替换并重新打开。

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
