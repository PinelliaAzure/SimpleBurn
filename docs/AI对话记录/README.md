# AI 对话记录 · 简单刻录（AI 上下文恢复入口）

> **本目录是项目唯一的 AI 对话/协作记录目录**：阶段记录、`源转录/`、`会话归档/` 都在这里。
> **也是给 AI 看的入口**：新会话/换电脑后，先读本文件恢复项目背景，再按需读对应战役的完整对话。
> 协作惯例见 [协作惯例.md](<协作惯例.md>)。

> **路径变更（2026-12-04）**：项目根目录由 `/Users/pinelliaazure/Documents/项目开发/简单刻录`
> 改为 `/Users/pinelliaazure/Documents/Project Development/SimpleBurn`。
> `源转录/` 下的历史对话是当时的原始记录，正文未改写，其中的旧绝对路径已失效——
> **照此映射换算即可**，不代表文件丢失。产品显示名仍是「简单刻录」。

## 项目现状（截至 2026-12-13）

- 三端光盘刻录工具：.NET 10 + Avalonia 12.1.2，无 `#if` 平台分支，运行时判断 + 平台服务类
  （共享 `IDiscService`/`UdfWriterBase`/`IsoSessionReader`/`MacGrowisofsDriver`；平台类 `MacOsDiscService`/`LinuxDiscService`/`WindowsDiscService`）
- 版本 **1.0.1**（2026-12-13 首个正式版 1.0.0；1.0.1 修复文件夹徽标；再往前为 2.6.x）；
  macOS 与 Linux 已闭环（读取 / 追加 / 整盘重写 / 写后校验 / deb+dmg 打包）；
  Windows 已真机验收 DVD-R 首刻 + 连续 3 会话追加（IMAPI 合并续写，追加几十秒完成、全部文件可见）、
  +RW 未格式化判据、FORMAT UNIT 三档重试、IMAPI2 类型库接口差异修复，**+RW 仍待换新盘真机复测**
- mac 端 ISO 生成优先 `xorriso -as mkisofs -input-charset utf-8`（cdrtools 3.02a09 的 mkisofs
  带 charset 截断中文名、不带 charset 乱码）；`brew install xorriso`，诊断页会检查
- 构建：`dotnet build -p:UsedAvaloniaProducts=`（macOS 沙箱必须；Windows 直接 `dotnet build`）；测试 **132/132**；打包
  `scripts/package-linux.sh`、`scripts/package-deb.sh`、`scripts/package-dmg.sh`、`scripts/package-windows.ps1 -Rid win-x64|win-arm64`（Windows 产物是单文件 exe `dist/windows/SimpleBurn-1.0.1-win-{x64,arm64}.exe`；**每次改动后都重打包**）
- **状态矩阵**：[docs/功能状态.md](<../功能状态.md>) 按「一次性盘（DVD-R/DVD+R/CD-R/BD-R）」
  与「可重写盘（DVD-RW/DVD+RW/DVD-RAM/BD-RE）」分别列出已实现/未验证/未实现；
  验证步骤见 [docs/验证清单.md](<../验证清单.md>)。
- **遗留事项**：① Windows DVD+RW 新盘复测（最高优先；旧盘四条通道全被拒）② Linux 麒麟 1.0.1 真机
  ③ mac +RW 新盘 / DVD-RAM / BD-RE ④ Windows 多刻录机空白盘配对、锁卷卸载、CreateIsoFile startLba
  （低优先，详见状态矩阵）。mac 中文 Joliet 名已于 2026-12-13 21:24 真机验证通过。
  ⑤ 1.0.1 修复待写入列表把文件夹显示为「文件」的问题，文件夹徽标改为「目录」。

## 四场战役（完整对话在 源转录/）

| 战役 | 文件 | AI 需要知道的核心结论 |
|------|------|----------------------|
| Logo 设计 | [session-f46f369d](<源转录/session-f46f369d-logo设计.md>) | 多方案提案→选定落地；构建图标=`SimpleBurn/icon-macos.png`+`SimpleBurn/Assets/app-icon.png`；提案源稿 12-03 已删 |
| mac 开发 | [session-8782a5e3](<源转录/session-8782a5e3-mac平台开发.md>) | 三端架构基线：drutil+mkisofs+growisofs 多会话(-Z/-M)、UDF 2.01 整盘、SHA-256 写后校验、DMG 打包 |
| Linux 适配 | [session-2181d45d](<源转录/session-2181d45d-linux端适配.md>) | dvd+rw-mediainfo 轨道表、growisofs 会话写入（追加 `-M -C` 偏移）、xorriso 校验兜底、软件渲染、deb 打包；可擦写盘整盘重写（`DiscState.Rewritable` → `WriteRewritableAsync`）；麒麟真机验证到 2.6.10 |
| Linux 可擦写 + mac 回归（2.6.13） | [2026-12-04-linux可擦写整盘重写与mac回归.md](<2026-12-04-linux可擦写整盘重写与mac回归.md>) | +RW 不能手动 dd/format、`BG Format Status: suspended` 是正常态；mac 上 +RW 必须先 drutil 擦除（2.6.11/12 删除即回归），会弹盘属正常 |
| Windows 适配 | [session-cba9e012](<源转录/session-cba9e012-windows端适配.md>) | IMAPI2 COM+format.com+ISO9660/Joliet 多会话；关键根因：`IOCTL_CDROM_READ_TOC_EX.Format` 须 0x00(TOC)，0x01(SESSIONINFO)只回末两条="会话 2 个"假象；整盘设备=`\\.\CdRom{N}`；SCSI 直通逐轨枚举（VM 被封 50/1450）；设备枚举 15s 缓存 |
| Windows +RW 格式化失败（2.6.24） | [2026-12-06-windows-plusrw格式化失败排查与2.6.24修复.md](<2026-12-06-windows-plusrw格式化失败排查与2.6.24修复.md>) | 未格式化 +RW 占位轨（`start=16580608 size=0 nwa_v=0`）被算成 1 会话 → 改 `IsUnformattedPlaceholder`；空白盘沿用旧卷容量显示「已用满」→ 改用力标称容量；FORMAT UNIT 由单档改三档（`blocks IMMED 0x26` → `0 IMMED 0x26` → `0 基础 0x00`）+ 失败复位；真机两次实测 sense `03/73/03`/`03/0C/00`（次序随机）判旧盘/驱动层故障，需换新盘复测 |
| Windows DVD-R 追加（2.6.26） | [2026-12-13-windows-dvd-r多会话追加修复与2.6.26.md](<2026-12-13-windows-dvd-r多会话追加修复与2.6.26.md>) | 现象「追加成功但新文件看不见」；根因 SPTI 独立会话无跨会话文件系统指针、Windows 只挂首会话；`raw` 取证第 2 会话仅 `CD001` 无 `BEA01/NSR02`；修复：追加改走 IMAPI `MultisessionInterfaces`+`ImportFileSystem()` 合并续写（`if (plusRw || append)` 收窄为 `if (plusRw)`），真机三文件全可见、几十秒完成 |
| mac 中文名乱码（1.0.0 同日修复） | [2026-12-13-mac中文文件名乱码修复.md](<2026-12-13-mac中文文件名乱码修复.md>) | 1.0.0 去 `-input-charset` 后 Windows 能看到文件但名字乱码（`服务器性能优化可执行流程.html` → `æå¡å™¨…`）；根因 mkisofs 3.02a09 默认按 ISO-8859-1 解释 UTF-8；修复：ISO 生成改用 `xorriso -as mkisofs -input-charset utf-8`，覆盖 `BuildIsoAsync` 与 growisofs 的 MKISOFS 包装脚本 |
| 文件夹徽标（1.0.1） | [2026-12-15-文件夹徽标修复与1.0.1.md](<2026-12-15-文件夹徽标修复与1.0.1.md>) | 待写入列表只按扩展名算徽标，`IsDirectory` 被忽略 → 文件夹显示「文件」；新增 `BadgeFor(name, isDirectory)`，文件夹固定「目录」，补单测 |

## 源转录格式

从 `~/.dsh/sessions/` JSONL 事件流提取：用户消息全文、AI 回复全文、工具调用一行摘要。
换电脑后若需再生成，方法见会话库 `session-<id>/session.v4.jsonl.zstd`（zstdcat→按 type 过滤→按 time 排序）。

## 会话归档（2026-12-04 重导出，防"换工作区丢历史"）

DSH 会话按**工作目录**分桶存放在 `~/.dsh/sessions/--<路径编码>--/`，换到新路径新建会话后，
侧边栏看不到旧桶（磁盘文件仍在）。为避免混淆，已把旧桶完整归档到本仓库：

| 位置 | 内容 | 入库 |
|------|------|------|
| [会话归档/index.md](<会话归档/index.md>) | 4 个真实会话的索引（时间/轮数/首句） | ✅ |
| `会话归档/session-*.md` | 4 场战役的完整重导出转录（含全部 AI 正文与工具摘要） | ✅ |
| `会话归档/_raw/` | 全部 215 个 `session.v4.jsonl.zstd` 原始备份（含 211 个 memsearch 插件内部会话） | ❌ gitignore |

- 导出方式：`zstdcat` 解压 → 按事件类型过滤（user/message、assistant/message、tool/call）→ 剔除
  system-reminder / 环境注入 → 生成 Markdown。脚本逻辑见本节说明，可复现。
- 旧桶路径：`~/.dsh/sessions/--Users-pinelliaazure-Documents-~9879~76EE~5F00~53D1-~7B80~5355~523B~5F55--`
  （`项目开发/简单刻录` 的编码）。**旧桶未被删除，DSH 也不会自动清理**；彻底清理需在换新工作区会话后手动删除。
- 桥接软链：`~/Documents/项目开发/简单刻录` 现为指向新根目录的符号链接，仅用于让右击「打开文件夹」
  落到真实项目；确认新版会话正常后可删除整个 `~/Documents/项目开发`。
