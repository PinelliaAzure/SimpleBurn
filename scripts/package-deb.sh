#!/usr/bin/env bash
# 把最新的 linux-arm64 构建打成 Debian 安装包（kotlin? 不需要，python3 组装 ar）。
# 用法：./scripts/package-deb.sh            # 用 dist 里已有构建
#       ./scripts/package-deb.sh --publish  # 先重新 dotnet publish
set -euo pipefail
cd "$(dirname "$0")/.."

VERSION=$(grep -o '<Version>[^<]*' SimpleBurn/SimpleBurn.csproj | head -1 | cut -d'>' -f2)
RID=linux-arm64
SRC="dist/linux/SimpleBurn-$VERSION-$RID"
DEB="dist/linux/simpleburn_${VERSION}_arm64.deb"

if [[ "${1:-}" == "--publish" || ! -x "$SRC/app/SimpleBurn" ]]; then
  ./scripts/package-linux.sh "$RID"
fi

STAGE="dist/.deb-stage"
rm -rf "$STAGE"
mkdir -p "$STAGE/opt/simpleburn" "$STAGE/usr/bin" \
         "$STAGE/usr/share/applications" \
         "$STAGE/usr/share/icons/hicolor/256x256/apps" \
         "$STAGE/DEBIAN"

cp -a "$SRC/app" "$STAGE/opt/simpleburn/app"
chmod +x "$STAGE/opt/simpleburn/app/SimpleBurn"

cat > "$STAGE/usr/bin/simpleburn" <<'WRAP'
#!/bin/sh
# 简单刻录 launcher：自包含运行时，无需系统 .NET。
# 内网/精简系统常见没有 libicu：此时让 .NET 走不变文化（invariant）模式，
# 避免启动即崩（"Couldn't find a valid ICU package"）。
if ! ldconfig -p 2>/dev/null | grep -q 'libicu'; then
  export DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1
fi
export SIMPLEBURN_RENDER="${SIMPLEBURN_RENDER:-software}"
exec /opt/simpleburn/app/SimpleBurn "$@"
WRAP
chmod 0755 "$STAGE/usr/bin/simpleburn"

cp scripts/simpleburn.desktop "$STAGE/usr/share/applications/simpleburn.desktop"

# 图标：UKUI/peony 的桌面图标主要从 /usr/share/pixmaps 与 hicolor 按尺寸取，
# 只放 256x256 时部分版本会退化成通用图标，所以按常用尺寸各放一份。
if [[ -f SimpleBurn/Assets/app-icon.png ]]; then
  mkdir -p "$STAGE/usr/share/pixmaps"
  for size in 256 128 64 48 32; do
    dir="$STAGE/usr/share/icons/hicolor/${size}x${size}/apps"
    mkdir -p "$dir"
    sips -z "$size" "$size" SimpleBurn/Assets/app-icon.png --out "$dir/simpleburn.png" >/dev/null 2>&1 \
      || cp SimpleBurn/Assets/app-icon.png "$dir/simpleburn.png"
  done
  cp "$STAGE/usr/share/icons/hicolor/256x256/apps/simpleburn.png" "$STAGE/usr/share/pixmaps/simpleburn.png"
fi

INSTALLED_KB=$(python3 -c "
import os
root='$STAGE'
total=0
for d,subs,files in os.walk(root):
    if '/DEBIAN' in d: continue
    for f in files:
        try: total+=os.path.getsize(os.path.join(d,f))
        except OSError: pass
print(max(1,total//1024))")

cat > "$STAGE/DEBIAN/control" <<CTRL
Package: simpleburn
Version: $VERSION
Section: utils
Priority: optional
Architecture: arm64
Maintainer: SimpleBurn Project <simpleburn@localhost>
Installed-Size: $INSTALLED_KB
Depends: libc6 (>= 2.31), libx11-6, libice6, libsm6, libfontconfig1, libglib2.0-0, libxrandr2, libxrender1, libxi6, libxext6, libxcb1
Recommends: libicu63 | libicu66 | libicu70 | libicu72, xorriso, dvd+rw-tools
Description: 简单刻录 — 支持追加与重写的三端光盘刻录工具
 一次刻录、多端可读：macOS / 银河麒麟 / Windows 都能读到同一张盘的全部会话。
 DVD-R 多会话追加；DVD±RW 读回旧文件后整盘重写（可保留或清除旧文件）。
 每个会话独立成树、按会话导出，追加刻录不会破坏已有数据。
 读盘与写盘通过 xorriso / growisofs / mkisofs 完成，写盘时经 pkexec 单次提权。
CTRL

cat > "$STAGE/DEBIAN/postinst" <<'POST'
#!/bin/sh
set -e
if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database -q /usr/share/applications || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
  gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor || true
fi
# UKUI(peony) 会缓存图标查找结果，清掉让桌面重新解析
rm -f /root/.cache/icon-cache.kcache 2>/dev/null || true
for home in /home/*; do
  rm -f "$home/.cache/icon-cache.kcache" 2>/dev/null || true
done
POST
chmod 0755 "$STAGE/DEBIAN/postinst"

python3 - "$STAGE" "$DEB" <<'PYEOF'
import io, os, sys, tarfile

stage, out = sys.argv[1], sys.argv[2]


def tar_gz(entries):
    buf = io.BytesIO()
    with tarfile.open(fileobj=buf, mode="w:gz", format=tarfile.GNU_FORMAT) as tf:
        for e in entries:
            if e == "DEBIAN":
                for f in sorted(os.listdir(os.path.join(stage, "DEBIAN"))):
                    p = os.path.join(stage, "DEBIAN", f)
                    tf.addfile(tf.gettarinfo(p, arcname="./" + f), open(p, "rb"))
                continue
            full = os.path.join(stage, e)
            for root, dirs, files in os.walk(full):
                rel = "./" + os.path.relpath(root, stage)
                if rel != "./":
                    info = tf.gettarinfo(root, arcname=rel)
                    tf.addfile(info)
                for f in files:
                    p = os.path.join(root, f)
                    tf.addfile(tf.gettarinfo(p, arcname=rel + "/" + f), open(p, "rb"))
    return buf.getvalue()


control_tar = tar_gz(["DEBIAN"])
data_tar = tar_gz(["opt", "usr"])


def ar_archive(members):
    out = [b"!<arch>\n"]
    for name, data in members:
        header = (
            f"{name:<16}{0:<12}{0:<6}{0:<6}{'100644':<8}{len(data):<10}`\n".encode()
        )
        out.append(header + data)
        if len(data) % 2:
            out.append(b"\n")
    return b"".join(out)


blob = ar_archive(
    [
        ("debian-binary", b"2.0\n"),
        ("control.tar.gz", control_tar),
        ("data.tar.gz", data_tar),
    ]
)
with open(out, "wb") as f:
    f.write(blob)
print(f"deb written: {out} ({len(blob)} bytes)")
PYEOF

rm -rf "$STAGE"
echo "DEB_ARTIFACT=$DEB"
