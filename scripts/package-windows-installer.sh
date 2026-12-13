#!/usr/bin/env bash
# 交叉打包 Windows 安装程序（在 macOS 上执行）。
# 先打单文件 exe，再把它嵌入 setup.exe；产物：
#   dist/windows/SimpleBurn-<版本>-<Rid>-setup.exe
set -euo pipefail
cd "$(dirname "$0")/.."
RID="${1:-win-x64}"
VERSION=$(grep -o '<Version>[^<]*' SimpleBurn/SimpleBurn.csproj | head -1 | cut -d'>' -f2)
EXE="dist/windows/SimpleBurn-$VERSION-$RID.exe"
OUT="dist/windows/SimpleBurn-$VERSION-$RID-setup.exe"
PUB=".tmp/installer-$RID"

bash scripts/package-windows.sh "$RID"
[ -f "$EXE" ] || { echo "找不到 $EXE" >&2; exit 1; }

rm -rf "$PUB"
dotnet publish SimpleBurn.Installer/SimpleBurn.Installer.csproj -c Release -p:UsedAvaloniaProducts= -p:NuGetAudit=false \
  -r "$RID" --self-contained true \
  -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true \
  -p:DebugType=none \
  -p:PayloadPath="$PWD/$EXE" \
  -o "$PUB"

cp "$PUB/SimpleBurnSetup.exe" "$OUT"
echo "WINDOWS_INSTALLER=$OUT"
