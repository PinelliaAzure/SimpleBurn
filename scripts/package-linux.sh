#!/usr/bin/env bash
# 打包 Linux 版（面向银河麒麟 V10 SP1 / 飞腾 arm64，也支持 x86_64）。
#
#   ./scripts/package-linux.sh --rid linux-arm64   # 飞腾 D2000 / 鲲鹏（默认按本机架构）
#   ./scripts/package-linux.sh --rid linux-x64     # x86_64 机器
#
# 产物：dist/SimpleBurn-<version>-<rid>.tar.gz
#   - 自包含 .NET 应用（目标机器无需装 .NET）
#   - tools/ 目录放 udftools 的 mkudffs（麒麟内网机器可能没网装不了包）
#
# 麒麟注意：麒麟"安全中心 → 应用控制与保护"可能拦截未签名程序，需管理员放行。

set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
APP_PROJECT="$ROOT_DIR/SimpleBurn/SimpleBurn.csproj"
DIST_DIR="$ROOT_DIR/dist"

RID=""
CONFIGURATION="Release"
CD "$ROOT_DIR"

while [ $# -gt 0 ]; do
  case "$1" in
    --rid) RID="$2"; shift 2 ;;
    --rid=*) RID="${1#*=}"; shift ;;
    -c|--configuration) CONFIGURATION="$2"; shift 2 ;;
    *) echo "未知参数：$1" >&2; exit 2 ;;
  esac
done

if [ -z "$RID" ]; then
  case "$(uname -m)" in
    aarch64|arm64) RID="linux-arm64" ;;
    x86_64) RID="linux-x64" ;;
    *) echo "未知架构 $(uname -m)，请显式指定 --rid" >&2; exit 2 ;;
  esac
fi

VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$APP_PROJECT" | head -n 1 | tr -d '[:space:]')"
[ -n "$VERSION" ] || { echo "读不到版本号" >&2; exit 1; }

STAGE="$(mktemp -d /tmp/simpleburn-linux.XXXXXX)"
trap 'rm -rf "$STAGE"' EXIT

echo "==> 发布 $RID（self-contained）"
dotnet publish "$APP_PROJECT" -c "$CONFIGURATION" -r "$RID" \
  --self-contained true -p:PublishSingleFile=false \
  -p:PublishReadyToRun=false -p:PublishTrimmed=false \
  -o "$STAGE/app"

echo "==> 准备 tools 目录（mkudffs / dvd+rw-format）"
mkdir -p "$STAGE/app/tools"
# 若系统有对应工具，一并带上；内网机器缺包时请手动把对应架构的二进制放进来。
#   mkudffs        —— udftools，格式化 UDF 2.01
#   udfinfo        —— udftools，探测盘面
#   dvd+rw-format —— dvd+rw-tools，DVD-RW 转 Restricted Overwrite / DVD+RW 补后台格式化
for t in mkudffs udfinfo dvd+rw-format; do
  p="$(command -v "$t" 2>/dev/null || true)"
  if [ -n "$p" ] && [ -f "$p" ]; then
    cp "$p" "$STAGE/app/tools/" && echo "  带上 $t"
  else
    echo "  警告：本机没有 $t，安装包不含该工具；麒麟目标机需自行安装（udftools / dvd+rw-tools）" >&2
  fi
done

echo "==> 写启动脚本"
cat > "$STAGE/app/简单刻录" <<'LAUNCH'
#!/usr/bin/env bash
cd "$(dirname "$0")"
# GUI 以普通用户运行；点「写入」时应用自己会弹一次 polkit 授权框，
# 仅把写盘 worker 以 root 执行，不再整体提权整个 GUI。
exec ./SimpleBurn "$@"
LAUNCH
chmod +x "$STAGE/app/简单刻录"

echo "==> 打包 tar.gz"
mkdir -p "$DIST_DIR"
OUT="$DIST_DIR/SimpleBurn-$VERSION-$RID.tar.gz"
tar -czf "$OUT" -C "$STAGE/app" .
echo "完成：$OUT（$(du -h "$OUT" | cut -f1)）"
echo "安装：解压到任意目录，运行 ./简单刻录；麒麟若拦截请在安全中心放行。"
