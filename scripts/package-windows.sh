#!/usr/bin/env bash
# 交叉发布 Windows 单文件 exe（在 macOS 上执行）。
# 产物：dist/windows/SimpleBurn-<版本>-<Rid>.exe（单个文件，双击即用）
set -euo pipefail
cd "$(dirname "$0")/.."
RID="${1:-win-x64}"
VERSION=$(grep -o '<Version>[^<]*' SimpleBurn/SimpleBurn.csproj | head -1 | cut -d'>' -f2)
PUB=".tmp/publish-$RID"
rm -rf "$PUB"
mkdir -p dist/windows
dotnet publish SimpleBurn/SimpleBurn.csproj -c Release -p:UsedAvaloniaProducts= -p:NuGetAudit=false \
  -r "$RID" --self-contained true \
  -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true \
  -p:DebugType=none \
  -o "$PUB"
cp "$PUB/SimpleBurn.exe" "dist/windows/SimpleBurn-$VERSION-$RID.exe"
echo "WINDOWS_ARTIFACT=dist/windows/SimpleBurn-$VERSION-$RID.exe"
