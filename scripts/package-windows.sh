#!/usr/bin/env bash
# 交叉发布 Windows x64 自包含 zip（在 macOS 上执行）。
set -euo pipefail
cd "$(dirname "$0")/.."
RID="${1:-win-x64}"
VERSION=$(grep -o '<Version>[^<]*' SimpleBurn/SimpleBurn.csproj | head -1 | cut -d'>' -f2)
OUT="dist/windows/SimpleBurn-$VERSION-$RID"
rm -rf "$OUT" && mkdir -p "$OUT"
dotnet publish SimpleBurn/SimpleBurn.csproj -c Release -p:UsedAvaloniaProducts= -p:NuGetAudit=false -r "$RID" --self-contained true -o "$OUT/app"
cat > "$OUT/README.txt" <<TXT
简单刻录 $VERSION ($RID) — Windows 预览包

运行：
  进入 app 目录，双击 SimpleBurn.exe

说明：
  - 可擦写盘（DVD±RW / DVD-RAM / BD-RE）：整盘 UDF 2.01（与 Windows Live File System 互通）
  - 一次性盘（DVD-R / DVD+R / CD-R / BD-R）：ISO9660+Joliet 多会话（系统内置 IMAPI）
  - 追加刻录、会话浏览与导出、写后 SHA256 校验均已支持
TXT
mkdir -p dist/windows && (cd dist/windows && zip -qr "SimpleBurn-$VERSION-$RID.zip" "SimpleBurn-$VERSION-$RID")
echo "WINDOWS_ARTIFACT=dist/windows/SimpleBurn-$VERSION-$RID.zip"
