# AI 对话记录 · 简单刻录（AI 上下文恢复入口）

> **本目录是给 AI 看的**：新会话/换电脑后，AI 先读本文件恢复项目背景，再按需读对应战役的完整对话。
> 协作惯例见 [docs/AI协作惯例.md](<../AI协作惯例.md>)。

## 项目现状（截至 2026-12-04）

- 三端光盘刻录工具：.NET 10 + Avalonia 12.1.2，无 `#if` 平台分支，运行时判断 + 平台服务类
  （共享 `IDiscService`/`UdfWriterBase`/`IsoSessionReader`/`MacGrowisofsDriver`；平台类 `MacOsDiscService`/`LinuxDiscService`/`WindowsDiscService`）
- 版本 **2.6.13**（csproj）；macOS 与 Linux 已闭环（读取 / 追加 / 整盘重写 / 写后校验 / deb+dmg 打包），
  Windows 读写在另一会话推进、待真机验收
- 构建：`dotnet build -p:UsedAvaloniaProducts=`（沙箱必须）；测试 **110/110**；打包
  `scripts/package-linux.sh`、`scripts/package-deb.sh`、`scripts/package-dmg.sh`、`scripts/package-windows.sh`（后者需 `NUGET_PACKAGES=/tmp/nuget-sb`）
- **遗留事项**：① Windows 端到端真机验收（VM 封 SCSI 直通，错误 50/1450，真机才算数）
  ② 麒麟真机复测 2.6.13（Linux 代码自 2.6.10 未变，只有版本号）
  ③ mac 上 +RW 整盘重写必须走 drutil 擦除、会弹盘，体验可优化（`cdrecord blank` 在该光驱报 `non Ricoh based drive`）

## 四场战役（完整对话在 源转录/）

| 战役 | 文件 | AI 需要知道的核心结论 |
|------|------|----------------------|
| Logo 设计 | [session-f46f369d](<源转录/session-f46f369d-logo设计.md>) | 多方案提案→选定落地；构建图标=`SimpleBurn/icon-macos.png`+`SimpleBurn/Assets/app-icon.png`；提案源稿 12-03 已删 |
| mac 开发 | [session-8782a5e3](<源转录/session-8782a5e3-mac平台开发.md>) | 三端架构基线：drutil+mkisofs+growisofs 多会话(-Z/-M)、UDF 2.01 整盘、SHA-256 写后校验、DMG 打包 |
| Linux 适配 | [session-2181d45d](<源转录/session-2181d45d-linux端适配.md>) | dvd+rw-mediainfo 轨道表、growisofs 会话写入（追加 `-M -C` 偏移）、xorriso 校验兜底、软件渲染、deb 打包；可擦写盘整盘重写（`DiscState.Rewritable` → `WriteRewritableAsync`）；麒麟真机验证到 2.6.10 |
| Linux 可擦写 + mac 回归（2.6.13） | [2026-12-04-linux可擦写整盘重写与mac回归.md](<2026-12-04-linux可擦写整盘重写与mac回归.md>) | +RW 不能手动 dd/format、`BG Format Status: suspended` 是正常态；mac 上 +RW 必须先 drutil 擦除（2.6.11/12 删除即回归），会弹盘属正常 |
| Windows 适配 | [session-cba9e012](<源转录/session-cba9e012-windows端适配.md>) | IMAPI2 COM+format.com+ISO9660/Joliet 多会话；关键根因：`IOCTL_CDROM_READ_TOC_EX.Format` 须 0x00(TOC)，0x01(SESSIONINFO)只回末两条="会话 2 个"假象；整盘设备=`\\.\CdRom{N}`；SCSI 直通逐轨枚举（VM 被封 50/1450）；设备枚举 15s 缓存 |

## 源转录格式

从 `~/.dsh/sessions/` JSONL 事件流提取：用户消息全文、AI 回复全文、工具调用一行摘要。
换电脑后若需再生成，方法见会话库 `session-<id>/session.v4.jsonl.zstd`（zstdcat→按 type 过滤→按 time 排序）。
