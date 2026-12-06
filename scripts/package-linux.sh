#!/usr/bin/env bash
# 交叉发布 Linux arm64 自包含包（在 macOS 上执行）。
set -euo pipefail
cd "$(dirname "$0")/.."
RID="${1:-linux-arm64}"
VERSION=$(grep -o '<Version>[^<]*' SimpleBurn/SimpleBurn.csproj | head -1 | cut -d'>' -f2)
OUT="dist/linux/SimpleBurn-$VERSION-$RID"
rm -rf "$OUT" && mkdir -p "$OUT"
dotnet publish SimpleBurn/SimpleBurn.csproj -c Release -p:UsedAvaloniaProducts= -p:NuGetAudit=false -r "$RID" --self-contained true -o "$OUT/app"
chmod +x "$OUT/app/SimpleBurn"
cp scripts/linux-probe.sh "$OUT/"
cat > "$OUT/README.txt" <<TXT
简单刻录 $VERSION ($RID) — 麒麟 V10 SP1 / 飞腾 arm64 预览包

运行：
  cd app && ./SimpleBurn

若界面文字显示成方块/花屏（部分国产 GPU 的 GL 驱动有问题，
在麒麟上表现为所有软件都花屏），强制走 CPU 软件渲染：
  LIBGL_ALWAYS_SOFTWARE=1 ./SimpleBurn

先做环境探测（把输出发回）：
  ./linux-probe.sh
TXT
mkdir -p dist/linux && tar -czf "dist/linux/SimpleBurn-$VERSION-$RID.tar.gz" -C dist/linux "SimpleBurn-$VERSION-$RID"
echo "LINUX_ARTIFACT=dist/linux/SimpleBurn-$VERSION-$RID.tar.gz"
