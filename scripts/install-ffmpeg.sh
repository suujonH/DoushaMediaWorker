#!/usr/bin/env sh
# Downloads a BtbN GPL ffmpeg build into <dir> (default: ffmpeg next to this script) and checks the encoders the worker needs.
set -eu

DIR="${1:-$(cd "$(dirname "$0")" && pwd)/ffmpeg}"
case "$(uname -m)" in
  aarch64|arm64) ARCH=linuxarm64 ;;
  *) ARCH=linux64 ;;
esac
URL="${FFMPEG_URL:-https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-${ARCH}-gpl.tar.xz}"

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

echo "下载 $URL"
curl -fL --retry 3 -o "$TMP/ffmpeg.tar.xz" "$URL"
mkdir -p "$TMP/x"
tar -xJf "$TMP/ffmpeg.tar.xz" -C "$TMP/x"
BIN="$(dirname "$(find "$TMP/x" -type f -name ffmpeg | head -n 1)")"

rm -rf "$DIR"
mkdir -p "$DIR"
cp "$BIN/ffmpeg" "$BIN/ffprobe" "$DIR/"
chmod +x "$DIR/ffmpeg" "$DIR/ffprobe"

ENCODERS="$("$DIR/ffmpeg" -hide_banner -encoders)"
FILTERS="$("$DIR/ffmpeg" -hide_banner -filters)"
MISSING=""
for e in libx265 libx264 aac; do
  echo "$ENCODERS" | grep -qE "[[:space:]]$e[[:space:]]" || MISSING="$MISSING $e"
done
for f in loudnorm zscale bwdif; do
  echo "$FILTERS" | grep -qE "[[:space:]]$f[[:space:]]" || MISSING="$MISSING $f"
done
if [ -n "$MISSING" ]; then
  echo "ffmpeg 缺少:$MISSING" >&2
  exit 1
fi
echo "ffmpeg 已安装到 $DIR"
