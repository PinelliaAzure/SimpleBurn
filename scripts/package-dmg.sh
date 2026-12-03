#!/usr/bin/env bash
# Copyright (c) 2026 SvenGDK
# SPDX-License-Identifier: BSD-2-Clause
#
# 打一个标准 macOS 安装包：.app → 签名 → .dmg（内含拖拽到 /Applications 的软链）。
#
#   ./scripts/package-dmg.sh                          # 按本机架构自动选 RID，ad-hoc 签名
#   ./scripts/package-dmg.sh --rid osx-arm64           # 指定 Intel / Apple Silicon
#   ./scripts/package-dmg.sh -c Release                # 指定构建配置（默认就是 Release）
#   ./scripts/package-dmg.sh --identity "Developer ID Application: Foo (TEAMID)"
#                                                      # 用正式证书签名（hardened runtime + timestamp）
#   ./scripts/package-dmg.sh --no-attach               # 打完不自动打开 DMG 窗口
#   ./scripts/package-dmg.sh --with-probe              # 额外把诊断工具 DriveProbe 塞进包里（默认不带）
#   ./scripts/package-dmg.sh --output-dir out          # 产物目录（默认 dist/），CI 用它收集上传
#   ./scripts/package-dmg.sh --version 1.2.0           # 覆盖版本号（默认读 csproj 的 <Version>）
#   ./scripts/package-dmg.sh --dry-run                 # 只解析参数并打印将要做什么，不执行任何构建
#
# 产物（macOS 只出这一种安装包）：
#   <output-dir>/YinKe-<version>-<rid>.dmg
#
# CI 用法：.github/workflows/build-macOS.yml 直接调用本脚本，不再自己拼 .app / hdiutil。
# 这样「本地打出来的包」与「CI 打出来的包」是同一条命令、同一份 Info.plist、同一套签名逻辑；
# 此前 CI 手写了一套，结果是本地能签、CI 出裸包。
#

# 与 scripts/package-macos.sh 的分工：
#   package-macos.sh  → 便携版目录 + zip（解压后双击 .command 启动，无需安装）
#   package-dmg.sh    → 真正的 .app 包 + DMG 安装映像（拖进 /Applications）
#   两者共用同一份版本号来源（YinKe.csproj 的 <Version>）与同一条 publish 命令。
#
# 为什么是 self-contained：目标机器上不能假设装了 .NET 运行时。
# 为什么不用 PublishSingleFile：单文件模式下原生库要在运行时解包到临时目录，
#   首次启动慢，且 .app 里的 Mach-O 越少越容易签名/公证；目录形态更可控。
#
# 脚本按 SCRIPT_DIR 定位仓库，可从任何当前目录调用，不写死用户名与绝对路径。

set -euo pipefail

# ──────────────────────────── 失败定位 ────────────────────────────
CURRENT_STEP="初始化"

on_error() {
  local code=$?
  printf '\n\033[1;31m✗ 打包失败（退出码 %s），出错步骤：%s\033[0m\n' "$code" "$CURRENT_STEP" >&2
  printf '  上面的最后一条命令就是失败点。\033[0m\n' >&2
  if [ -n "${STAGE_DIR:-}" ] && [ -d "${STAGE_DIR:-}" ]; then
    printf '  中间产物保留在：%s（排查完可手动删）\n' "$STAGE_DIR" >&2
  fi
  exit "$code"
}
trap on_error ERR

step() {
  CURRENT_STEP="$1"
  printf '\n\033[1;36m==> %s\033[0m\n' "$1"
}

say() { printf '    %s\n' "$1"; }
warn() { printf '    \033[1;33m! %s\033[0m\n' "$1"; }

die() {
  printf '\033[1;31m✗ %s\033[0m\n' "$1" >&2
  exit "${2:-1}"
}

usage() {
  # 打印文件头注释块（跳过 shebang，遇到第一行非注释就停）——不用写死行号，改了注释也不会失配。
  awk 'NR > 1 { if ($0 !~ /^#/) exit; sub(/^# ?/, ""); print }' "$0"
  exit 0
}

# ──────────────────────────── 路径 ────────────────────────────
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
APP_PROJECT="$ROOT_DIR/SimpleBurn/SimpleBurn.csproj"
PROBE_PROJECT=""
ICON_SRC="$ROOT_DIR/SimpleBurn/icon-macos.png"
DIST_DIR="$ROOT_DIR/dist"

APP_NAME="SimpleBurn"                            # CFBundleExecutable / 可执行文件名
APP_DISPLAY_NAME="简单刻录"                    # Finder 里显示的名字
BUNDLE_ID="com.pinelliaazure.simpleburn"         # 分支自有的 ID，避免与上游同 ID 互相覆盖
ICON_BASENAME="AppIcon"                     # Resources/AppIcon.icns

# ──────────────────────────── 参数 ────────────────────────────
RID=""
CONFIGURATION="Release"
IDENTITY=""          # 空 = ad-hoc
DO_ATTACH=1
WITH_PROBE=0
OUT_DIR=""           # 空 = 默认 $ROOT_DIR/dist
VERSION_OVERRIDE=""
DRY_RUN=0

while [ $# -gt 0 ]; do
  case "$1" in
    --rid)
      [ $# -ge 2 ] || die "--rid 需要一个值（osx-arm64 / osx-x64）" 2
      RID="$2"; shift 2 ;;
    --rid=*)
      RID="${1#*=}"; shift ;;
    -c|--configuration)
      [ $# -ge 2 ] || die "$1 需要一个值（通常是 Release）" 2
      CONFIGURATION="$2"; shift 2 ;;
    --configuration=*)
      CONFIGURATION="${1#*=}"; shift ;;
    --identity)
      [ $# -ge 2 ] || die "--identity 需要一个值（证书 Common Name）" 2
      IDENTITY="$2"; shift 2 ;;
    --identity=*)
      IDENTITY="${1#*=}"; shift ;;
    --output-dir)
      [ $# -ge 2 ] || die "--output-dir 需要一个路径" 2
      OUT_DIR="$2"; shift 2 ;;
    --output-dir=*)
      OUT_DIR="${1#*=}"; shift ;;
    --version)
      [ $# -ge 2 ] || die "--version 需要一个值（例如 1.2.0）" 2
      VERSION_OVERRIDE="$2"; shift 2 ;;
    --version=*)
      VERSION_OVERRIDE="${1#*=}"; shift ;;
    --with-probe)
      WITH_PROBE=1; shift ;;
    --dry-run)
      DRY_RUN=1; shift ;;
    --no-attach)
      DO_ATTACH=0; shift ;;
    -h|--help)
      usage ;;
    *)
      die "未知参数：$1（用 --help 看用法）" 2 ;;
  esac
done

# --output-dir 允许相对当前目录，也允许绝对路径；统一转成绝对路径再往下用，
# 否则后面 cd 到别的目录会算错。
if [ -n "$OUT_DIR" ]; then
  mkdir -p "$OUT_DIR"
  OUT_DIR="$(cd "$OUT_DIR" && pwd)"
else
  OUT_DIR="$DIST_DIR/macos"
  mkdir -p "$OUT_DIR"
fi


if [ -z "$RID" ]; then
  case "$(uname -m)" in
    arm64)  RID="osx-arm64" ;;
    x86_64) RID="osx-x64" ;;
    *) die "不认识的架构 $(uname -m)，请显式指定 --rid osx-arm64|osx-x64" 2 ;;
  esac
  say "未指定 --rid，按本机架构使用 $RID"
fi

case "$RID" in
  osx-arm64|osx-x64) ;;
  *) die "只支持 osx-arm64 与 osx-x64，收到：$RID" 2 ;;
esac

[ -f "$APP_PROJECT" ] || die "找不到工程文件 $APP_PROJECT"

# ──────────────────────────── 工具链 ────────────────────────────
step "检查工具链"
for tool in dotnet sips iconutil codesign hdiutil lipo plutil ditto otool security; do
  command -v "$tool" >/dev/null 2>&1 || die "缺少命令行工具：$tool"
done
say "dotnet $(dotnet --version) / macOS $(sw_vers -productVersion) / $(uname -m)"

# ──────────────────────────── 版本号 ────────────────────────────
step "读取版本号（来源：--version 或 YinKe.csproj 的 <Version>）"
if [ -n "$VERSION_OVERRIDE" ]; then
  VERSION="$VERSION_OVERRIDE"
  say "版本 = ${VERSION}（来自 --version）"
else
  VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$APP_PROJECT" | head -n 1 | tr -d '[:space:]')"
  [ -n "$VERSION" ] || die "没能从 $APP_PROJECT 读到 <Version>"
  say "版本 = $VERSION"
fi

# LSMinimumSystemVersion 的依据：不是猜的，是读 .NET 运行库自己声明的 Mach-O 最低系统版本。
# 自包含发布里的 libcoreclr.dylib 带 LC_BUILD_VERSION / minos，发布后下面会实测并打印出来。
LS_MIN_SYSTEM_VERSION="12.0"

# ──────────────────────────── 输出路径 ────────────────────────────
DMG_PATH="$OUT_DIR/$APP_NAME-$VERSION-$RID.dmg"

# --dry-run：只回答"这条命令会做什么"，不碰工具链、不发布、不签名。
# CI 与本地排查都靠它确认参数解析（尤其是 --output-dir / --version 是否生效）。
if [ "$DRY_RUN" -eq 1 ]; then
  step "演练模式（--dry-run）：以下参数已解析，未执行任何构建"
  say "RID            = $RID"
  say "配置           = $CONFIGURATION"
  say "版本           = $VERSION"
  say "签名身份       = ${IDENTITY:-（ad-hoc）}"
  say "输出目录       = $OUT_DIR"
  say "DMG            = $DMG_PATH"
  if [ "$WITH_PROBE" -eq 1 ]; then say "附带 DriveProbe = 是"; else say "附带 DriveProbe = 否"; fi
  exit 0
fi

# 中间产物放系统临时目录，不放 dist/ 里面：
#   本仓库常常放在 ~/Desktop 这类被 File Provider（iCloud/微云/坚果云）托管的目录下，
#   文件一落盘就会被回贴 com.apple.FinderInfo 扩展属性，而 codesign 见到这个属性会直接报
#   "resource fork, Finder information, or similar detritus not allowed"。
#   在 $TMPDIR 里组装 .app 就完全绕开这个托管层；DMG 最后一次落盘到 dist/。
STAGE_DIR="$(mktemp -d "${TMPDIR:-/tmp}/simpleburn-dmg-$RID.XXXXXX")"
PUBLISH_DIR="$STAGE_DIR/publish"
APP_BUNDLE="$STAGE_DIR/$APP_NAME.app"
DMG_STAGE="$STAGE_DIR/dmg"
ICONSET_DIR="$STAGE_DIR/$ICON_BASENAME.iconset"

# ──────────────────────────── 签名身份 ────────────────────────────
step "确认代码签名身份"
if [ -n "$IDENTITY" ]; then
  if ! security find-identity -v -p codesigning 2>/dev/null | grep -Fq "$IDENTITY"; then
    printf '\n当前可用签名身份：\n' >&2
    security find-identity -v -p codesigning >&2 || true
    die "找不到签名证书「${IDENTITY}」。装好证书或改用默认的 ad-hoc 签名（去掉 --identity）。"
  fi
  SIGN_MODE="Developer ID"
  say "使用证书：${IDENTITY}（hardened runtime + timestamp）"
else
  SIGN_MODE="ad-hoc"
  if security find-identity -v -p codesigning 2>/dev/null | grep -q '0 valid identities found'; then
    say "本机没有代码签名证书 → 使用 ad-hoc 签名（codesign --sign -）"
  else
    say "未指定 --identity → 使用 ad-hoc 签名（codesign --sign -）"
  fi
  warn "ad-hoc 签名只保证本机能跑；分发给别人会触发 Gatekeeper「无法验证开发者」。"
fi

# ──────────────────────────── 清理 ────────────────────────────
step "准备干净的中间目录"
mkdir -p "$OUT_DIR"
if [ -f "$DMG_PATH" ]; then say "删除旧的 $DMG_PATH"; rm -rf "$DMG_PATH"; fi
mkdir -p "$PUBLISH_DIR" "$APP_BUNDLE/Contents/MacOS" "$APP_BUNDLE/Contents/Resources"
say "中间目录：$STAGE_DIR"

# ──────────────────────────── 发布 ────────────────────────────
step "发布主程序（self-contained，${RID}）"
say "dotnet publish -c $CONFIGURATION -r $RID --self-contained true -p:PublishReadyToRun=true"
dotnet publish "$APP_PROJECT" \
  -c "$CONFIGURATION" \
  -r "$RID" \
  --self-contained true \
  -p:PublishSingleFile=false \
  -p:PublishReadyToRun=true \
  -p:PublishTrimmed=false \
  -p:UseAppHost=true \
  -p:UsedAvaloniaProducts= \
  -p:NuGetAudit=false \
  -o "$PUBLISH_DIR"

[ -f "$PUBLISH_DIR/$APP_NAME" ] || die "发布目录里没有可执行文件 $APP_NAME"

# ──────────────────────────── 组装 .app ────────────────────────────
step "组装 $APP_NAME.app"
# publish 产物整体放进 Contents/MacOS/：apphost 与 .dll / 运行库必须同目录。
# 用 ditto 而不是 cp -R：见下面 DMG_STAGE 处的说明（扩展属性会被 cp -R 吃掉）。
ditto "$PUBLISH_DIR" "$APP_BUNDLE/Contents/MacOS"
chmod +x "$APP_BUNDLE/Contents/MacOS/$APP_NAME"
say "Contents/MacOS/ ← $(ls -1 "$APP_BUNDLE/Contents/MacOS" | wc -l | tr -d ' ') 个文件"

# LSMinimumSystemVersion 的实测依据
CORECLR="$APP_BUNDLE/Contents/MacOS/libcoreclr.dylib"
if [ -f "$CORECLR" ]; then
  MINOS="$(otool -l "$CORECLR" 2>/dev/null | awk '/LC_BUILD_VERSION/{f=1} f&&/minos/{print $2; exit}')"
  if [ -n "${MINOS:-}" ]; then
    LS_MIN_SYSTEM_VERSION="$MINOS"
    say "运行时要求的最低系统版本（libcoreclr.dylib 的 minos）= $MINOS"
  fi
fi

if [ "$WITH_PROBE" -eq 1 ]; then
  step "发布诊断工具 DriveProbe（可选）"
  [ -f "$PROBE_PROJECT" ] || die "找不到 $PROBE_PROJECT"
  dotnet publish "$PROBE_PROJECT" \
    -c "$CONFIGURATION" \
    -r "$RID" \
    --self-contained true \
    -p:PublishSingleFile=false \
    -o "$APP_BUNDLE/Contents/MacOS/tools/DriveProbe"
  chmod +x "$APP_BUNDLE/Contents/MacOS/tools/DriveProbe/DriveProbe"
  say "Contents/MacOS/tools/DriveProbe/DriveProbe"
fi

# ──────────────────────────── 图标 ────────────────────────────
step "生成图标（$ICONSET_DIR → Resources/$ICON_BASENAME.icns）"
HAVE_ICON=0
if [ -f "$ICON_SRC" ]; then
  # icon-macos.png 是 1024×1024 的原生素材，按 Big Sur 网格留了 100px 边，
  # 由 tools/IconExport 从同一份矢量化几何栅格化而来（不是把 128px 放大）。
  # 除 16/32 外各档都是原生分辨率，不再有「大图标靠放大」的画质问题。
  rm -rf "$ICONSET_DIR"
  mkdir -p "$ICONSET_DIR"
  for spec in \
    "16   icon_16x16" \
    "32   icon_16x16@2x" \
    "32   icon_32x32" \
    "64   icon_32x32@2x" \
    "128  icon_128x128" \
    "256  icon_128x128@2x" \
    "256  icon_256x256" \
    "512  icon_256x256@2x" \
    "512  icon_512x512" \
    "1024 icon_512x512@2x" ; do
    size="${spec%% *}"
    name="${spec##* }"
    sips -z "$size" "$size" "$ICON_SRC" --out "$ICONSET_DIR/$name.png" >/dev/null 2>&1 \
      || die "sips 生成 $name.png 失败"
  done
  iconutil -c icns "$ICONSET_DIR" -o "$APP_BUNDLE/Contents/Resources/$ICON_BASENAME.icns" \
    || die "iconutil 生成 icns 失败"
  HAVE_ICON=1
  say "源图 ${ICON_SRC}（$(sips -g pixelWidth -g pixelHeight "$ICON_SRC" 2>/dev/null | awk '/pixelWidth|pixelHeight/{printf "%s ", $2}')）"
  say "产物 Resources/$ICON_BASENAME.icns（$(du -h "$APP_BUNDLE/Contents/Resources/$ICON_BASENAME.icns" | cut -f1)）"
else
  warn "没有找到 $ICON_SRC → 未设置图标（Info.plist 不写 CFBundleIconFile），Finder 里显示通用可执行图标。"
fi

# ──────────────────────────── Info.plist ────────────────────────────
step "生成 Contents/Info.plist"
# CFBundleDisplayName 用中文商品名 "简单刻录"；
# CFBundleExecutable 用无空格的二进制名 SimpleBurn。两者不同是正常的。
if [ "$HAVE_ICON" -eq 1 ]; then
  ICON_PLIST_KEY="  <key>CFBundleIconFile</key>
  <string>$ICON_BASENAME</string>"
else
  ICON_PLIST_KEY=""
fi

cat > "$APP_BUNDLE/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key>
  <string>$APP_DISPLAY_NAME</string>
  <key>CFBundleDisplayName</key>
  <string>$APP_DISPLAY_NAME</string>
  <key>CFBundleIdentifier</key>
  <string>$BUNDLE_ID</string>
  <key>CFBundleInfoDictionaryVersion</key>
  <string>6.0</string>
  <key>CFBundleExecutable</key>
  <string>$APP_NAME</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleSignature</key>
  <string>????</string>
  <key>CFBundleShortVersionString</key>
  <string>$VERSION</string>
  <key>CFBundleVersion</key>
  <string>$VERSION</string>
$ICON_PLIST_KEY
  <key>LSMinimumSystemVersion</key>
  <string>$LS_MIN_SYSTEM_VERSION</string>
  <key>LSApplicationCategoryType</key>
  <string>public.app-category.utilities</string>
  <key>NSHighResolutionCapable</key>
  <true/>
  <key>NSSupportsAutomaticGraphicsSwitching</key>
  <true/>
  <key>NSPrincipalClass</key>
  <string>NSApplication</string>
  <key>NSSystemAdministrationUsageDescription</key>
  <string>SimpleBurn needs administrator privileges to format and write UDF discs.</string>
  <key>NSRemovableVolumesUsageDescription</key>
  <string>SimpleBurn needs access to removable volumes to detect and write optical discs.</string>
</dict>
</plist>
PLIST

plutil -lint "$APP_BUNDLE/Contents/Info.plist" >/dev/null || die "Info.plist 语法错误"
say "CFBundleIdentifier = $BUNDLE_ID"
say "CFBundleExecutable = $APP_NAME / 显示名 = $APP_DISPLAY_NAME"
say "CFBundleShortVersionString = CFBundleVersion = $VERSION"
say "LSMinimumSystemVersion = $LS_MIN_SYSTEM_VERSION"

# ──────────────────────────── entitlements ────────────────────────────
step "生成 Contents/Resources/entitlements.plist"
cat > "$APP_BUNDLE/Contents/Resources/entitlements.plist" <<'ENTITLEMENTS'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>com.apple.security.cs.allow-jit</key>
  <true/>
  <key>com.apple.security.cs.allow-unsigned-executable-memory</key>
  <true/>
  <key>com.apple.security.cs.disable-library-validation</key>
  <true/>
</dict>
</plist>
ENTITLEMENTS

cat <<'WHY'
    为什么需要这三条（仅 hardened runtime / 正式签名时生效）：
      allow-jit                        —— CoreCLR 的 JIT 要在运行时把 IL 编译成机器码并执行，没有这条会被
                                          hardened runtime 直接杀掉（报 "Failed to map execution memory"）。
      allow-unsigned-executable-memory —— JIT 生成的代码页没有签名，需要放开可写+可执行的匿名内存。
      disable-library-validation       —— 自包含发布的原生库（libAvaloniaNative / libSkiaSharp 等）
                                          不是同一 TeamID 签出的，校验不过就加载失败。
    ReadyToRun 只是把 IL 预编译成机器码，跑起来仍有部分代码走 JIT，所以这三条不能省。
WHY
plutil -lint "$APP_BUNDLE/Contents/Resources/entitlements.plist" >/dev/null || die "entitlements.plist 语法错误"

# ──────────────────────────── 签名 ────────────────────────────
step "签名（${SIGN_MODE}）"
# codesign 对扩展属性零容忍：只要包里有 com.apple.FinderInfo（macOS 在 Finder 里看过/被文件托管层回贴过就会有），
# 直接报 "resource fork, Finder information, or similar detritus not allowed"。
# dot_clean 是 Apple 给的专门解法（清 ._ 影子文件 + FinderInfo），xattr 再兜一遍。
strip_xattrs() {
  local target="$1"
  if command -v dot_clean >/dev/null 2>&1; then
    dot_clean -m "$target" >/dev/null 2>&1 || true
  fi
  xattr -rc "$target" >/dev/null 2>&1 || true
}
strip_xattrs "$APP_BUNDLE"

if xattr -lr "$APP_BUNDLE" 2>/dev/null | grep -q 'FinderInfo'; then
  warn "包内仍有 FinderInfo 扩展属性，再清一遍"
  strip_xattrs "$APP_BUNDLE"
  if xattr -lr "$APP_BUNDLE" 2>/dev/null | grep -q 'FinderInfo'; then
    die "清不掉 FinderInfo 扩展属性，签名一定失败。把仓库换到非 iCloud/网盘同步目录后重试。"
  fi
fi
say "扩展属性已清理（dot_clean + xattr -rc）"

if [ -n "$IDENTITY" ]; then
  say "codesign --force --deep --options runtime --timestamp --entitlements … --sign \"$IDENTITY\""
  codesign --force --deep \
    --options runtime \
    --timestamp \
    --entitlements "$APP_BUNDLE/Contents/Resources/entitlements.plist" \
    --sign "$IDENTITY" \
    "$APP_BUNDLE"
else
  # ad-hoc 不加 --options runtime：没有公证，加 hardened runtime 只会多一层 JIT 受阻的风险，
  # 而 ad-hoc 本身也过不了 Gatekeeper，收益为 0。
  say "codesign --force --deep --sign -"
  codesign --force --deep --sign - "$APP_BUNDLE"
fi

step "验证签名"
# --verbose=2 会给包内每个文件打一行 --prepared/--validated，几百行噪音；
# 先落盘再筛，但要保住退出码，否则管道会让验签失败被吞掉。
VERIFY_LOG="$STAGE_DIR/codesign-verify.log"
if ! codesign --verify --deep --strict --verbose=2 "$APP_BUNDLE" >"$VERIFY_LOG" 2>&1; then
  grep -vE '^--(prepared|validated):' "$VERIFY_LOG" | sed 's/^/    /' >&2
  die "codesign --verify --deep --strict 未通过"
fi
grep -E 'valid on disk|satisfies its Designated Requirement' "$VERIFY_LOG" | sed 's/^/    /' || true
say "codesign --verify --deep --strict 通过（$(grep -cE '^--validated:' "$VERIFY_LOG" || echo 0) 个嵌套 Mach-O 已校验）"

if [ -n "$IDENTITY" ]; then
  # spctl 的结论只在已公证时才为 accepted；未公证被拒是预期行为，不算打包失败。
  if spctl -a -vvv -t exec "$APP_BUNDLE" 2>&1 | sed 's/^/    /'; then
    say "Gatekeeper 评估通过"
  else
    warn "Gatekeeper 未接受（未公证时的正常结果）——发布前需要 notarytool 提交公证并 staple。"
  fi
fi

# ──────────────────────────── DMG ────────────────────────────
step "制作 DMG（hdiutil，UDZO / HFS+）"
mkdir -p "$DMG_STAGE"
# 必须用 ditto，绝不能用 cp -R：
#   codesign 给 .dll 这类非 Mach-O 的嵌套代码签的是「分离式签名」，签名本体不在文件里，
#   而是存在扩展属性 com.apple.cs.CodeDirectory / CodeRequirements / CodeSignature 上。
#   cp -R 只搬文件数据、把这些扩展属性丢掉（连 com.apple.provenance 都留了，偏偏 cs.* 丢），
#   结果就是复制出来的包 codesign --verify 报 "code object is not signed at all"，
#   而 ditto 会完整保留扩展属性与执行位。（这也是 package-macos.sh 用 ditto 打 zip 的原因。）
ditto "$APP_BUNDLE" "$DMG_STAGE/$APP_NAME.app"
ln -s /Applications "$DMG_STAGE/Applications"
say "DMG 内容：$APP_NAME.app + Applications -> /Applications"

# 复制完立刻验一次：真出问题能定位到「复制」这一步，而不是到挂载之后才发现。
codesign --verify --deep --strict "$DMG_STAGE/$APP_NAME.app" \
  || die "ditto 复制后签名失效（扩展属性可能被破坏），请检查目标目录所在文件系统"
say "复制到 DMG 暂存区后签名仍然有效"

VOL_NAME="$APP_NAME $VERSION"
say "hdiutil create -format UDZO -fs HFS+ -volname \"$VOL_NAME\""
hdiutil create \
  -volname "$VOL_NAME" \
  -srcfolder "$DMG_STAGE" \
  -fs HFS+ \
  -format UDZO \
  -ov \
  "$DMG_PATH"

[ -f "$DMG_PATH" ] || die "DMG 没有生成：$DMG_PATH"
# dist/ 可能在被同步的目录里，DMG 落盘后同样会被回贴 FinderInfo —— 对外分发前清掉。
xattr -c "$DMG_PATH" >/dev/null 2>&1 || true

# 校验：能挂载、里面 app 的签名在挂载后依然有效，再干净卸载。
# 注意：窗口布局故意用「默认图标排列」而不是 AppleScript 摆位 ——
#   osascript 驱动 Finder 需要「自动化」TCC 授权，在无人值守/CI/首次运行的机器上会弹窗或直接超时，
#   把打包脚本变成不可靠的东西，代价大于收益。拖拽软链本身已经够用了。
step "校验 DMG（只读挂载 → 验签 → 卸载）"
MOUNT_DIR="$(mktemp -d "${TMPDIR:-/tmp}/simpleburn-dmg-mount.XXXXXX")"
hdiutil attach "$DMG_PATH" -readonly -nobrowse -noverify -mountpoint "$MOUNT_DIR" >/dev/null
ON_DMG_APP="$MOUNT_DIR/$APP_NAME.app"
[ -d "$ON_DMG_APP" ] || { hdiutil detach "$MOUNT_DIR" >/dev/null 2>&1 || true; die "DMG 里没有 $APP_NAME.app"; }
[ -L "$MOUNT_DIR/Applications" ] || { hdiutil detach "$MOUNT_DIR" >/dev/null 2>&1 || true; die "DMG 里缺少 Applications 软链"; }
codesign --verify --deep --strict "$ON_DMG_APP" || { hdiutil detach "$MOUNT_DIR" >/dev/null 2>&1 || true; die "DMG 内 .app 验签失败"; }
hdiutil detach "$MOUNT_DIR" >/dev/null
rmdir "$MOUNT_DIR" 2>/dev/null || true
say "挂载 / 目录结构 / 签名 均正常"

# ──────────────────────────── 汇总 ────────────────────────────
step "完成"
APP_EXE="$APP_BUNDLE/Contents/MacOS/$APP_NAME"
# 先把结论抓下来，再删中间产物 —— 删完就没得看了。
ARCHS="$(lipo -archs "$APP_EXE" 2>/dev/null || echo '（无法读取）')"
CODESIGN_SUMMARY="$(codesign -dv --verbose=2 "$APP_BUNDLE" 2>&1 | grep -E '^(Identifier|Format|CodeDirectory|CDHash|Signature|Authority|TeamIdentifier|Sealed Resources|Timestamp)' || true)"

rm -rf "$STAGE_DIR"

say "DMG：$DMG_PATH"
say "大小：$(du -h "$DMG_PATH" | cut -f1 | tr -d "[:space:]")"
say "架构：$ARCHS  ← 必须与 --rid $RID 对应"
say "签名：$( [ -n "$IDENTITY" ] && printf 'Developer ID（%s）' "$IDENTITY" || printf 'ad-hoc（无证书，未公证）' )"
printf '    codesign -dv 摘要：\n'
printf '%s\n' "$CODESIGN_SUMMARY" | sed 's/^/      /'
printf '\n'
say "安装：双击 DMG，把「${APP_DISPLAY_NAME}」拖到 Applications 文件夹。"
say "首次打开：被 Gatekeeper 拦下时，右键点图标 → 打开 → 再点「打开」（只需一次）。"
say "卸载：从 Applications 里把「${APP_DISPLAY_NAME}」拖到废纸篓（配置留在 ~/Library/Application Support）。"

# --no-attach 的落点：默认打完就把 DMG 挂到 Finder 里，方便直接拖。
# 非交互场景（CI / 重定向输出）自动跳过，否则会白等 Finder 起来。
if [ "$DO_ATTACH" -eq 1 ]; then
  if [ -t 1 ]; then
    say "打开 DMG 窗口（不想要就加 --no-attach）"
    open "$DMG_PATH" >/dev/null 2>&1 || warn "open 失败，手动双击 $DMG_PATH 即可"
  else
    warn "当前不是交互终端，跳过自动打开 DMG（手动双击即可）"
  fi
else
  say "已按 --no-attach 跳过自动打开 DMG"
fi

# ──────────────────────────── 机器可读产物路径 ────────────────────────────
# CI 不靠猜文件名：直接 grep 这几行取值，改名时不用同步改 workflow。
printf 'SIMPLEBURN_ARTIFACT_DMG=%s\n' "$DMG_PATH"
