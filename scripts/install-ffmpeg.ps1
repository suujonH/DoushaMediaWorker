# Downloads a BtbN GPL ffmpeg build into <dir> (default: ffmpeg next to this script) and checks the encoders the worker needs.
param(
    [string]$Dir = (Join-Path $PSScriptRoot 'ffmpeg'),
    [string]$Url = 'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip'
)
$ErrorActionPreference = 'Stop'

$tmp = Join-Path ([IO.Path]::GetTempPath()) ("ffmpeg-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $tmp | Out-Null
try {
    $zip = Join-Path $tmp 'ffmpeg.zip'
    Write-Host "下载 $Url"
    Invoke-WebRequest -Uri $Url -OutFile $zip -UseBasicParsing
    Expand-Archive -Path $zip -DestinationPath (Join-Path $tmp 'x')
    $bin = Get-ChildItem -Path (Join-Path $tmp 'x') -Recurse -Filter 'ffmpeg.exe' | Select-Object -First 1
    if (-not $bin) { throw '压缩包里没有 ffmpeg.exe' }

    if (Test-Path $Dir) { Remove-Item -Recurse -Force $Dir }
    New-Item -ItemType Directory -Path $Dir | Out-Null
    Get-ChildItem -Path $bin.DirectoryName -File | Where-Object { $_.Name -in 'ffmpeg.exe', 'ffprobe.exe' -or $_.Extension -eq '.dll' } |
        Copy-Item -Destination $Dir
} finally {
    Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
}

$ffmpeg = Join-Path $Dir 'ffmpeg.exe'
$encoders = & $ffmpeg -hide_banner -encoders | Out-String
$filters = & $ffmpeg -hide_banner -filters | Out-String
$missing = @('libx265', 'libx264', 'aac' | Where-Object { $encoders -notmatch "\s$_\s" }) +
           @('loudnorm', 'zscale', 'bwdif' | Where-Object { $filters -notmatch "\s$_\s" })
if ($missing.Count -gt 0) { throw "ffmpeg 缺少: $($missing -join ', ')" }
Write-Host "ffmpeg 已安装到 $Dir"
