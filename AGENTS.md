# AGENTS.md · 简单刻录

给任何 AI 协作者的项目入口。

## 恢复上下文（先做）

新会话开始工作前，先读 [docs/AI对话记录/README.md](<docs/AI对话记录/README.md>)：
项目现状、版本、遗留事项、四场战役（logo 设计 / mac 开发 / Linux 适配 / Windows 适配）的
完整对话转录与核心结论都在那里。

## 项目速览

- 三端（macOS/Linux/Windows）光盘刻录：.NET 10 + Avalonia 12.1.2；**当前版本 1.0.0**
  （2026-12-13 起三端版本号统一为 1.0.0，此前为 2.6.x；同日追加修复 mac 端中文 Joliet 名乱码，版本号不变）
- 架构：共享 `IDiscService` + 平台服务类，无 `#if`，运行时判断；Windows 专属逻辑只在
  `SimpleBurn/Services/WindowsDiscService.cs`、`WindowsImapi.cs`、`SimpleBurn/Native/WindowsCdRom.cs`
- 硬约束：改动共享代码必须保护 mac/linux 行为（只做增量分支）
- 状态矩阵：[docs/功能状态.md](<docs/功能状态.md>)（一次性盘 / 可重写盘 × 已实现/未验证/未实现）；
  验证步骤：[docs/验证清单.md](<docs/验证清单.md>)
- mac 端 ISO 生成优先 `xorriso -as mkisofs -input-charset utf-8 -output-charset utf-8`，并给子进程
  设 `LANG/LC_ALL=en_US.UTF-8`；生成后比对 Joliet 名与暂存目录，不一致中止不烧盘。
  cdrtools 3.02a09 的 `mkisofs` 处理 UTF-8 文件名有缺陷（不带 charset 乱码，带 charset 截断）；
  `brew install xorriso`

## 常用命令

macOS 沙箱环境（本机）：

```bash
dotnet build -p:UsedAvaloniaProducts=          # 沙箱内必须加此参数
dotnet test -p:UsedAvaloniaProducts=           # 基线 131/131
NUGET_PACKAGES=/tmp/nuget-sb bash scripts/package-windows-installer.sh win-x64   # 交叉打安装版
```

Windows 开发机（2026-12 起迁到 Windows）：

```powershell
dotnet build
dotnet test                                     # 基线 131/131
powershell -ExecutionPolicy Bypass -File scripts\package-windows-installer.ps1 -Rid win-x64
powershell -ExecutionPolicy Bypass -File scripts\package-windows-installer.ps1 -Rid win-arm64
```

**每次代码改动后都要重新打包**（用户 2026-12-06 明确要求）：两个 rid 都打，
Windows 产物是单文件 exe `dist/windows/SimpleBurn-1.0.0-win-{x64,arm64}.exe` 和安装版 `-setup.exe` + 更新 `dist/SHA256SUMS.txt`，
并清掉上一版的 exe 与解包目录（`dist/windows/` 只留当前版本）。

迁移细节见 [docs/迁移到Windows.md](<docs/迁移到Windows.md>)。

## 存档惯例

阶段性工作结束时，把完整对话整理进 `docs/AI对话记录/`（给 AI 恢复上下文用，不是给人看的），
规则见 [docs/AI对话记录/协作惯例.md](<docs/AI对话记录/协作惯例.md>)，随 git 提交。
