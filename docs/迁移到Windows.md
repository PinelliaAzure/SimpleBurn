# 迁移到 Windows 开发环境（三端版本统一为 1.0.0）

项目：简单刻录 / SimpleBurn（.NET 10 + Avalonia 12.1.2，三端共享代码）
当前状态：三端版本 **1.0.0**（2026-12-13 由 2.6.27 统一；历史修复记录里的 2.6.x 是当时的版本号）；
Windows 端 DVD-R 多会话追加已改为 IMAPI 合并续写并真机验收通过；
mac 端 mkisofs 参数修正中文 Joliet 名，待真机回归；DVD+RW 复用 2.6.24 的三档格式化重试，仍待换新盘验收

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

- 本目录已清理：`dist/` 只保留 1.0.0 的单文件 exe（历史 2.6.x 的 zip 与解包目录已全部删除），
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
- 历史 zip（2.6.17 等）已删除，回退请看 git 历史；源码树即 **1.0.0** 状态。

## 七、Windows 单文件 exe 打包（1.0.0 起）

- 命令：`scripts\package-windows.ps1 -Rid win-x64|win-arm64`，产物 `dist/windows/SimpleBurn-1.0.0-win-{x64,arm64}.exe`
  （实测 62.6 MB / 60.3 MB）。
- 关键发布参数：`PublishSingleFile=true` + `IncludeNativeLibrariesForSelfExtract=true` +
  `EnableCompressionInSingleFile=true` + `DebugType=none`；Avalonia/Skia 的原生 dll 会被塞进 exe，
  首次启动解压到 `%TEMP%\.net\SimpleBurn\...`，冷启动比 zip 版慢 1–2 秒属正常。
- 冒烟测试：`Start-Process dist\windows\SimpleBurn-1.0.0-win-x64.exe -PassThru`，10 秒后进程仍存活即通过。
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
./scripts/package-dmg.sh --rid osx-arm64              # 产物 dist/YinKe-1.0.0-osx-arm64.dmg
./scripts/package-dmg.sh --rid osx-x64
```

- 版本号自动读 `SimpleBurn/SimpleBurn.csproj` 的 `<Version>`（当前 1.0.0），三端保持一致。
- 回归项：中文文件名追加盘（见上一节），插回 Windows 用资源管理器验证目录可枚举。

## 附：跨端追加后 Windows 资源管理器列不出目录（2026-12-13，2.6.27 已修）

- 现象：Windows 写 3 会话 → macOS `growisofs -M` 追加 2 次（第 4 会话 SimpleBurn-2.6.26-win-x64.zip，
  第 5 会话 空转服务清理清单.h）→ 插回 Windows：`E:` 挂成 CDFS、卷标 SIMPLEBURN、Size=382976
  （= 第 5 会话卷大小、只含 1 个文件），但 `dir E:\` 与资源管理器报「文件或目录损坏且无法读取」/「File Not Found」，
  一个条目都列不出来。
- 数据本身完好：本软件「会话浏览」读到 5 个会话、逐会话文件齐全（第 5 会话 = 空转服务清理清单.h，10789 B），
  导出成功，用户界面可见。
- 取证：第 5 会话 Joliet 根目录（LBA 152349）的文件记录 `nl=26`，实际只写了 20 字节 UCS-2
  （10 个字符「空转服务清理清单.h」）+ 6 字节 0 填充，且无 `;1` 版本后缀；对比第 4 会话（同为 mac 写入的合并会话）中文名
  记录长度与 UCS-2 字符数一致并带 `;1`。ISO9660 层名字被压成 `________.HTM;1`。
- 根因（mac 本机已复现）：mac 端 mkisofs 3.02a09 在 `-R -J -input-charset utf-8` 下，把 UTF-8 字节数当成
  Joliet 名字长度，中文名被写成「内容截断 + 尾随 NUL」（`空转服务清理清单.h` → `空转服务清理清\0\0\0`，
  `中文名字` → `中文名\0`），Windows CDFS 解析该目录项失败，整个目录枚举失败。
  参数矩阵实测：`-R -J`（不带 charset）与 `-R -J -iso-level 4` 均正常，带 `-input-charset utf-8` 必坏。
- 修复（2.6.27）：`SimpleBurn/Services/MacGrowisofsDriver.cs` 三处生成参数
  （`BuildFirstSessionArguments` / `BuildAppendSessionArguments` / `BuildIsoArguments`）去掉
  `-input-charset utf-8`；`SimpleBurn.Tests/CommandArgumentTests.cs` 断言改为 `DoesNotContain("-input-charset")`。
- 探针：`scripts/mac-joliet-probe.py`（不烧盘，生成 ISO 后解析 Joliet 目录项，`nl` 与 UCS-2 长度不符即 BUG）。
- 真机回归待做：mac 上用 2.6.27 追加一张含中文文件名的盘，插回 Windows 看资源管理器能否列出目录。
- 影响：Windows 端本软件不受影响（走 SPTI 直读会话，不经 CDFS）；受影响的是资源管理器浏览。

## 六、与 mac 的差异（不要带过去）

- 本机桥接软链 `~/Documents/项目开发/简单刻录`、DSH 会话桶、`docs/AI对话记录/会话归档/_raw/`
  都是 mac 本机留档，迁移时拷贝项目目录即可，不需要 DSH 会话文件。
- `AGENTS.md` 中的「沙箱内必须加 `-p:UsedAvaloniaProducts=`」仅限该 mac 沙箱环境。
