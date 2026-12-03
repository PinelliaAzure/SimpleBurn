# AI 对话记录 · 简单刻录（AI 上下文恢复入口）

> **本目录是给 AI 看的**：新会话/换电脑后，AI 先读本文件恢复项目背景，再按需读对应战役的完整对话。
> 协作惯例见 [docs/AI协作惯例.md](<../AI协作惯例.md>)。

## 项目现状（截至 2026-12-03）

- 三端光盘刻录工具：.NET 10 + Avalonia 12.1.2，无 `#if` 平台分支，运行时判断 + 平台服务类
  （共享 `IDiscService`/`UdfWriterBase`/`IsoSessionReader`；平台类 `MacOsDiscService`/`LinuxDiscService`/`WindowsDiscService`）
- 版本 2.2.7（csproj），git 工作区有 Windows 适配代码 + 90 个清理删除**未提交**
- 构建：`dotnet build -p:UsedAvaloniaProducts=`（沙箱必须）；测试 91/91；打包 `scripts/package-windows.sh`
  （本机需 `NUGET_PACKAGES=/tmp/nuget-sb`）
- **遗留事项**：① 用户 VM 复测 2.2.7（期望 47 会话/167 文件/981MB；此前可能误测 2.2.6）② Windows 真机验收
  （VM 封 SCSI 直通，错误 50/1450，真机才算数）③ git 提交待确认

## 四场战役（完整对话在 源转录/）

| 战役 | 文件 | AI 需要知道的核心结论 |
|------|------|----------------------|
| Logo 设计 | [session-f46f369d](<源转录/session-f46f369d-logo设计.md>) | 多方案提案→选定落地；构建图标=`SimpleBurn/icon-macos.png`+`SimpleBurn/Assets/app-icon.png`；提案源稿 12-03 已删 |
| mac 开发 | [session-8782a5e3](<源转录/session-8782a5e3-mac平台开发.md>) | 三端架构基线：drutil+mkisofs+growisofs 多会话(-Z/-M)、UDF 2.01 整盘、SHA-256 写后校验、DMG 打包 |
| Linux 适配 | [session-2181d45d](<源转录/session-2181d45d-linux端适配.md>) | dvd+rw-mediainfo 轨道表、growisofs 会话写入（追加 -M -C 偏移）、xorriso 校验兜底、软件渲染、deb 打包；麒麟真机 47 会话验证过 |
| Windows 适配 | [session-cba9e012](<源转录/session-cba9e012-windows端适配.md>) | IMAPI2 COM+format.com+ISO9660/Joliet 多会话；关键根因：`IOCTL_CDROM_READ_TOC_EX.Format` 须 0x00(TOC)，0x01(SESSIONINFO)只回末两条="会话 2 个"假象；整盘设备=`\\.\CdRom{N}`；SCSI 直通逐轨枚举（VM 被封 50/1450）；设备枚举 15s 缓存 |

## 源转录格式

从 `~/.dsh/sessions/` JSONL 事件流提取：用户消息全文、AI 回复全文、工具调用一行摘要。
换电脑后若需再生成，方法见会话库 `session-<id>/session.v4.jsonl.zstd`（zstdcat→按 type 过滤→按 time 排序）。
