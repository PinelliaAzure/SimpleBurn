# 迁移到 Windows 开发环境（三端版本统一为 1.0.x）

项目：简单刻录 / SimpleBurn（.NET 10 + Avalonia 12.1.2，三端共享代码）
当前状态：三端版本 **1.0.1**（2026-12-13 由 2.6.27 统一；同日追加修复 mac 中文 Joliet 名乱码，
版本号不变；历史修复记录里的 2.6.x 是当时的版本号）；
Windows 端 DVD-R 多会话追加已改为 IMAPI 合并续写并真机验收通过；
mac 端 ISO 生成已改走 xorriso（mkisofs 3.02a09 的 UTF-8 缺陷已绕开）；DVD+RW 复用 2.6.24 的三档格式化重试，仍待换新盘验收

> 按介质类型整理的已实现/未验证/未实现清单见 [docs/功能状态.md](<功能状态.md>)。
> 本文保留 Windows 迁移与真机排障记录。

## 一、先决条件

- **.NET 10 SDK**（x64 或 arm64，视 Windows 机器而定）：<https://dot.net>
  - 验证：`dotnet --version` 输出 10.x
- Git for Windows（可选；仓库没有远端，仅需本地提交）
- 无需 Avalonia 沙箱参数 —— 之前命令里的 `-p:UsedAvaloniaProducts=` 只是本机沙箱环境用的，
  **Windows 上直接 `dotnet build` 即可**（已在本机验证不带该参数可构建、130/130 测试通过）。

## 二、构建 / 测试

```powershell
dotnet build
dotnet test        # 基线 130/130
```

## 三、打包

```powershell
powershell -ExecutionPolicy Bypass -File scripts\package-windows.ps1 -Rid win-x64
powershell -ExecutionPolicy Bypass -File scripts\package-windows.ps1 -Rid win-arm64
```

产物：`dist/windows/SimpleBurn-<版本>-<RID>.exe`（单文件，自包含，双击即用，无需安装 .NET）。
1.0.0 起不再打 zip；macOS 上交叉打包用 `bash scripts/package-windows.sh <RID>`（同一套单文件参数）；
mac/linux 的 `package-dmg.sh` / `package-deb.sh` 在 Windows 上不需要。

## 四、迁移产物

- 本目录已清理：`dist/` 只保留当前版本的单文件 exe（历史 2.6.x 与旧 1.0.0 产物已全部删除），
  `bin/`、`obj/`、`.tmp/` 已删（Windows 上首次构建会重新生成）。
- 仓库没有配置远端。推荐用 **git bundle** 迁移：
  `dist/SimpleBurn-all.bundle`（`git bundle create ... --all`）。
  在 Windows 上：`git clone SimpleBurn-all.bundle SimpleBurn`，或直接拷贝整个目录。

## 五、Windows 真机测试注意

- SPTI 直通在 Windows 真机可用（沙箱环境曾把 SCSI 直通封掉，很多路径当时无法验证）。
- 打开日志：软件「打开日志文件」按钮；`[原生写入]` / `[Windows]` 开头的行最关键。
- **DVD-R 一次性写入三端验证通过（2026-12-13 11:08–11:11，2.6.25 真机）**：新 DVD-R（Verbatim 类）
  完全推入后 `State=Blank / MediaType=DVD-R / 4.7GB`；`WindowsDiscService.WriteAsync` 走 IMAPI
  `IDiscFormat2Data`，57KB ISO 写入耗时 91s（含关闭会话），随后「校验光盘」重读会话通过：
  `现为第 1 会话，盘片仍可追加`；盘上 `hello.txt`(69B)/`note.txt`(11B) 可正常读出，TOC 显示
  会话 1 数据轨（start=0 size=65264）+ 会话 2 空白占位轨（start=93952），与预期一致。
  注意：`probe` 对 DVD-R 也打印 `IsFormattedRewritable=True`（来自 TOC 已关闭会话的 formatted 位），
  仅用于可擦写判据、不影响 DVD-R 走一次写路径；空白 DVD-R 该字段为 False。
- 当前已知问题（2.6.25）：
  - DVD+RW 未格式化盘（2.6.24 真机两次实测，2026-12-06 18:02 / 18:04）：
    `READ FORMAT CAPACITIES(0x23)` 被该 USB 桥接以 `ioctl 失败（50）` 拒绝 → 轨道信息判定未格式化 →
    SPTI FORMAT UNIT 三档全败：`2295104 块 IMMED(0x26)` → `03/73/03` 或 `03/0C/00`（两次次序不同，
    说明失败带随机性，符合坏盘/写入校准失败）、`块数自动 IMMED(0x26)` → 另一个 03/xx/xx、
    `基础格式化(0x00)` → `05/24/00 INVALID FIELD IN CDB`（该驱动器不接受 0x00，属参数问题不代表介质）→
    IMAPI 擦除同样「驱动器返回无法恢复的错误」。结论：盘片/驱动器层拒绝格式化，不是写入算法问题；
    占位轨与空盘判据已修（该盘现显示「空白 / 4.7GB / 已用 0」）。**下一步必须换一张新 DVD+RW 再试**，
    换盘后仍出现 03/0C/00 或 03/73/03 即判该 USB 桥接/驱动不支持格式化盘片。
  - IMAPI 写入路径实测（同日 18:26–18:38，同一张盘）：`IDiscFormat2Data.Write` 先报 `0xC0AA0405`
    （需 `ForceOverwrite=VARIANT_TRUE`），设好后稳定报 `0xC0AA020F`（媒体速度与设备不兼容），
    指定 1x（1385 KB/s）也一样 —— 即 SPTI FORMAT UNIT、IMAPI 擦除、IMAPI 数据写入三条独立通道
    全部被拒，坐实介质/驱动器层不可写。顺带修掉 3 个 IMAPI2 接口真 bug（见下），其中
    `BurnImage` 里的 `DisableConsumerFirmwareSync`/`RequestedSpeed` 属性在本机类型库不存在，
    会让 **ISO 镜像刻录在设置阶段直接抛 RuntimeBinderException**（旧版本任何 ISO 刻录都会立即失败）。
  - 已修 IMAPI2 接口差异（`2.6.25`）：`DisableConsumerFirmwareSync` 加 try/catch（BurnTree 原有，BurnImage 补上）；
    `BurnImage` 增加 `forceOverwrite` 参数并设 `ForceOverwrite`（+RW 未格式化时 IMAPI 视为非空白）；
    新增 `TrySetWriteSpeed` 用 `SetWriteSpeed(speed, out rotationTypeIsSetBySpeed)` 代替不存在的
    `RequestedSpeed` 属性。
  - DVD-R 多会话追加（`2.6.26` 修复）：旧实现用 SPTI 以「独立会话」方式追加，新会话没有指向上一个
    会话的文件系统指针，**Windows 只挂载第一个会话 → 追加的文件在资源管理器里看不见**（真机实测：
    第 2 会话写入成功、`Sessions=2`，但只见到第 1 会话的两个文件；`probe raw` 复核第 2 会话开头只有
    ISO9660 的 `CD001`，没有 UDF 的 `BEA01/NSR02`）。现改为走 IMAPI `IDiscFormat2Data` +
    `MultisessionInterfaces` + `ImportFileSystem()` 合并续写（`SimpleBurn/Services/WindowsDiscService.cs`
    追加分支只对 `+RW` 保留 SPTI 整盘写入），第 2 张盘实测：第 1 会话后追加几十秒完成，三个文件
    同时可见、提示`现为第 2 会话，盘片仍可追加`。合并续写也顺带消除了 SPTI 关闭轨道/会话的长时间等待。
  - SPTI 关闭会话固定很慢（该驱动器 ~6–15 分钟，2.6.21/2.6.22 已把等待放宽到 30 分钟并加进度日志）；
    2.6.26 起追加不再走这条路径，旧盘残局仍建议整盘弃用。
  - **会话视图语义（2.6.26 三会话真机实测）**：IMAPI 合并续写每次追加写入的是「导入旧文件系统 +
    新文件」的完整目录树，所以**第 N 个会话的列表里能看到前几个会话的文件**，这是设计使然、不是 bug；
    旧文件的数据块仍在前一会话，目录项用绝对 LBA 引用，**不重复占空间**（实测第 3 轨只有 32 扇区/64KB，
    而列出的 4 个文件合计约 133KB）。mac/Linux 端 growisofs 追加是独立会话（每会话只含新文件），
    两端挂载后都能看到全部文件，仅「会话浏览」的统计口径不同。
  - **跨端验证（2026-12-13）**：Windows 端写了 3 个会话的 DVD-R 拿到 macOS，用同版本 `growisofs -M`
    继续追加成功 —— 说明 IMAPI 合并会话盘可以被 growisofs 继续追加（此前最大的风险项已排除）；
    mac 侧仍受系统限制，Finder 只挂第一会话，需用软件「会话浏览/导出」查看全部内容。
- 历史 zip（2.6.17 等）已删除，回退请看 git 历史；源码树即 **1.0.1** 状态。

## 七、Windows 单文件 exe 打包（1.0.x 起）

- 命令：`scripts\package-windows.ps1 -Rid win-x64|win-arm64`，产物 `dist/windows/SimpleBurn-1.0.1-win-{x64,arm64}.exe`
  （1.0.0 实测 62.6 MB / 60.3 MB）。
- 关键发布参数：`PublishSingleFile=true` + `IncludeNativeLibrariesForSelfExtract=true` +
  `EnableCompressionInSingleFile=true` + `DebugType=none`；Avalonia/Skia 的原生 dll 会被塞进 exe，
  首次启动解压到 `%TEMP%\.net\SimpleBurn\...`，冷启动比 zip 版慢 1–2 秒属正常。
- 冒烟测试：`Start-Process dist\windows\SimpleBurn-1.0.1-win-x64.exe -PassThru`，10 秒后进程仍存活即通过。
  注意 exe 清单是 `requireAdministrator`，应用会自提权，**普通权限的 `Stop-Process` 会被拒绝**（Access denied），
  需要手动关窗口。
- 踩坑（2026-12-13）：脚本用 `write` 工具写成 UTF-8 **无 BOM**，Windows PowerShell 5.1 按 ANSI 解析中文注释，
  多字节序列里的字节被当成引号/括号，报 `Unexpected token ')'`。修法：`.ps1` 一律存 **UTF-8 with BOM**。
- 清理策略：`dist/windows/` 只保留当前版本 exe；`dist/SHA256SUMS.txt` 覆盖 exe 与 zip。

## 八、从 Windows 迁回 mac 打包

仓库没有远端，两种方式二选一：

1. **git bundle**（推荐）：`git bundle create dist/SimpleBurn-all.bundle --all`，mac 上
   `git clone SimpleBurn-all.bundle SimpleBurn`，然后 `git checkout` 到需要的分支/提交。
2. **直接拷贝工作目录**（排除 `bin/`、`obj/`、`.tmp/`、`dist/`）。

mac 上出包：

```bash
dotnet build -p:UsedAvaloniaProducts=                 # 仅沙箱需要该参数，普通终端可省
dotnet test -p:UsedAvaloniaProducts=                  # 基线 130/130
./scripts/package-dmg.sh --rid osx-arm64 --output-dir dist/macos --no-attach   # → dist/macos/SimpleBurn-1.0.1-osx-arm64.dmg
./scripts/package-dmg.sh --rid osx-x64   --output-dir dist/macos --no-attach   # → dist/macos/SimpleBurn-1.0.1-osx-x64.dmg
```

- 版本号自动读 `SimpleBurn/SimpleBurn.csproj` 的 `<Version>`（当前 1.0.1），三端保持一致。
- 回归项：中文文件名追加盘（见上一节），插回 Windows 用资源管理器验证目录可枚举。

## 附：mac 端中文 Joliet 名（2026-12-13，1.0.0 已修复）

**现象 A（2.6.27 之前）：Windows 资源管理器列不出目录**

- Windows 写 3 会话 → macOS `growisofs -M` 追加 2 次（第 5 会话 空转服务清理清单.h）→ 插回 Windows：
  `E:` 挂成 CDFS、卷标 SIMPLEBURN、Size=382976，但 `dir E:\` 与资源管理器报
  「文件或目录损坏且无法读取」，一个条目都列不出来。
- 数据本身完好：本软件「会话浏览」读到 5 个会话、逐会话文件齐全，导出成功。
- 取证：第 5 会话 Joliet 根目录文件记录 `nl=26`，实际只写了 20 字节 UCS-2 + 6 字节 0 填充；
  ISO9660 层名字被压成 `________.HTM;1`。
- 根因：mkisofs 3.02a09 在 `-R -J -input-charset utf-8` 下把 UTF-8 字节数当成 Joliet 名字长度，
  中文名写成「内容截断 + 尾随 NUL」，Windows CDFS 解析失败。
- 临时修复（2.6.27）：去掉 `-input-charset utf-8`。目录能枚举了，但进入现象 B。

**现象 B（1.0.0）：能看到文件，中文名乱码**

- 真机：mac 用 1.0.0 追加含中文名的盘，Windows 资源管理器能列出文件，但
  `服务器性能优化可执行流程.html` 显示为 `æå¡å™¨æ§è½ä¼˜åŒ–å¯æ§è¡Œæµç¨‹.html`。
- 根因：去掉 charset 后 mkisofs 默认按 ISO-8859-1 解释输入，把 UTF-8 字节逐个当成 Latin-1
  字符写进 Joliet（每个字节一个 UCS-2 码元），文件名长度合法，但内容全是乱码。
- 也就是说 cdrtools 3.02a09 的 mkisofs 两条路都不可用：带 charset 截断，不带 charset 乱码。

**最终修复（1.0.0）：ISO 生成改走 xorriso**

- `SimpleBurn/Services/MacGrowisofsDriver.cs` 新增 `ResolveIsoBuilder()`：
  优先 `xorriso -as mkisofs -input-charset utf-8`，只有 xorriso 缺失时才回退 mkisofs。
- `BuildIsoAsync` 直接调用该生成器；growisofs 的 `MKISOFS` 包装脚本也带同样前缀，
  覆盖「合并模式回退」路径。
- 本机参数矩阵（`scripts/mac-joliet-probe.py`）：xorriso 对
  `空转服务清理清单.h`、`报名照片.jpg`、`中文名字`、`服务器性能优化可执行流程.html`
  全部 `nl` 与 UCS-2 长度一致、名字逐字符匹配；旧 mkisofs 路径复现截图中的乱码。
- 端到端验证：临时测试直接调用 `BuildIsoAsync` 生成 ISO，解析 Joliet 根目录，
  名字与源文件名一致、长度字段正确。
- 依赖：mac 端需 `brew install xorriso`；诊断页会显示「UTF-8 文件名（Joliet）」是否就绪。
- 影响：Windows 端本软件不受影响（走 SPTI 直读会话，不经 CDFS）；受影响的是资源管理器浏览。

**现象 C（1.0.0 + xorriso 后，2026-12-13 真机）：Windows 与软件自身都显示下划线**

- mac 用 1.0.0 追加 `博客设计稿-温柔手账.html`，Windows 资源管理器显示 `_____-____.html`
  （5 个下划线 + `-` + 4 个下划线 + `.html`）；软件自己的「会话浏览」和「导出本会话」也得到同样的下划线名。
- 直接读取盘上会话 7（LBA 165024）的 Joliet 目录：`nl=66`，内容是 33 个 UCS-2 码元，
  逐个对应原文件名的 UTF-8 字节（`E5 8D 9A …`），即“UTF-8 字节当 UCS-2”的乱码。
  这不是 Windows 代码页转换，盘上名字本身就不对。
- PVD/SVD 的 preparer 是 `XORRISO-1.5.8`，说明镜像由 xorriso 生成；但这次实际调用中
  `-input-charset utf-8` 没有生效（同一代码路径在本机单独复现时是正确的）。
- 1.0.0 追加生成后自检：`BuildIsoAsync` 写出 ISO 后立刻解析 Joliet，与暂存目录逐字比对；
  不一致就中止、不烧盘，并在日志打印完整 xorriso 命令、暂存文件名、缺失/异常名。
- 下次真机追加先看日志里的 `ISO 生成命令`、`暂存文件`、`ISO 文件名校验`：
  若校验失败，日志会指出是参数、暂存名还是 xorriso 行为；校验通过后再烧盘。

**验证通过（2026-12-13 21:24 真机）**

- 新包日志：
  ```
  ISO 生成命令：/opt/homebrew/bin/xorriso -as mkisofs -input-charset utf-8 -output-charset utf-8
                -R -J -V SIMPLEBURN -C 0,171376 -o …/session.iso …/stage
  暂存文件：SHA256SUMS.txt、博客风格选择墙.html
  ISO 文件名校验通过：SHA256SUMS.txt、博客风格选择墙.html
  写入完成：1 项，12.5 KB
  ```
- Windows 资源管理器和软件「会话浏览」都显示正确中文名。
- 结论：强制 UTF-8 环境 + `-output-charset utf-8` 后，xorriso 实际生成了正确的 Joliet 名；
  生成后校验作为保险，防止再烧出坏盘。版本号仍为 1.0.0。

## 六、与 mac 的差异（不要带过去）

- 本机桥接软链 `~/Documents/项目开发/简单刻录`、DSH 会话桶、`docs/AI对话记录/会话归档/_raw/`
  都是 mac 本机留档，迁移时拷贝项目目录即可，不需要 DSH 会话文件。
- `AGENTS.md` 中的「沙箱内必须加 `-p:UsedAvaloniaProducts=`」仅限该 mac 沙箱环境。
