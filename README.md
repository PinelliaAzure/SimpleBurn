# 简单刻录 · SimpleBurn

把可擦写光盘当 U 盘用：三端（macOS / Windows 11 / 银河麒麟 V10）都能追加、重写和读取的极简光盘刻录工具。

**首个正式版本 1.0.0（2026-12-13）· 当前补丁 1.0.1（2026-12-15）**

[下载 Release](https://github.com/PinelliaAzure/SimpleBurn/releases/tag/v1.0.1) ·
[功能状态](docs/功能状态.md) ·
[验证清单](docs/验证清单.md) ·
[MIT License](LICENSE)

## 核心承诺

> 在任意一端把空白光盘格式化后，另外两端都能正常追加刻录、读取。

三端产出同一种结构：

| 要素 | 取值 | 原因 |
|---|---|---|
| UDF 版本 | **2.01** | Windows / macOS / Linux（含麒麟内核）的最大公约数；2.50 在 Mac 与麒麟上只能读 |
| 分区结构 | **整盘 UDF，无 MBR** | 有分区表 macOS 侧会变只读 |
| 缺陷管理 | **VAT / sparing** | 文件级追加的前提 |
| 包大小 | **32 KB（16 块）** | 与 Windows Live File System 对齐 |
| 一次性盘 | **ISO9660 + Joliet 多会话** | DVD-R / DVD+R / CD-R / BD-R 可多次追加，三端可读 |

## 下载

| 平台 | 文件 |
|---|---|
| macOS Apple Silicon | `SimpleBurn-1.0.1-osx-arm64.dmg` |
| macOS Intel | `SimpleBurn-1.0.1-osx-x64.dmg` |
| 麒麟 V10 / 飞腾 arm64 | `SimpleBurn-1.0.1-linux-arm64.tar.gz` |
| 麒麟 V10 / 飞腾 arm64 | `simpleburn_1.0.1_arm64.deb` |
| Windows x64（安装版，推荐） | `SimpleBurn-1.0.1-win-x64-setup.exe` |
| Windows arm64（安装版，推荐） | `SimpleBurn-1.0.1-win-arm64-setup.exe` |
| Windows x64（便携版） | `SimpleBurn-1.0.1-win-x64.exe` |
| Windows arm64（便携版） | `SimpleBurn-1.0.1-win-arm64.exe` |
| 校验 | `SHA256SUMS.txt` |

三端均为自包含发布，目标机无需安装 .NET。macOS DMG 为 ad-hoc 签名，首次打开如被 Gatekeeper 拦截，右键 → 打开。

## 支持介质

### 一次性盘（DVD-R / DVD+R / CD-R / BD-R）

写入 ISO9660 + Joliet 多会话，每次追加只新增一个会话、不覆盖旧文件。

- mac / Linux：`growisofs -Z` 首会话，追加时用 `-C 0,<新会话起点>` 重建镜像后 `-M`
- Windows：IMAPI2 合并续写（`MultisessionInterfaces` + `ImportFileSystem()`）
- 已验证：DVD-R 首写、多会话追加、Windows 盘拿到 mac 继续追加、Windows → mac → Windows 回读、中文文件名
- 待验证：DVD+R、CD-R、BD-R

### 可重写盘（DVD-RW / DVD+RW / DVD-RAM / BD-RE）

整盘 UDF 2.01 重写：读回旧文件（可选保留）→ 擦除 → 单会话写入 → 写后校验。

- mac：`newfs_udf`，DVD-RW/CD-RW 用 fix-packet，DVD+RW/DVD-RAM/BD-RE 用块写
- Linux：`dvd+rw-format` + `mkudffs --udfrev 0x0201`
- Windows：原生 BLANK/格式化 + 写入；`+RW` 未格式化盘仍待换新盘复测
- mac 上 DVD-RAM / BD-RE 可能只读，优先在 Windows / 麒麟上写

完整状态见 [docs/功能状态.md](docs/功能状态.md)，验证步骤见 [docs/验证清单.md](docs/验证清单.md)。

## 功能

- 单窗口界面，跟随系统深浅色；插盘/换盘自动探测
- 拖放文件或文件夹，自动计算总大小，容量不足禁止写入
- 空白盘直接初始化并写入；非 UDF 盘有数据时弹窗确认格式化
- 同名文件自动加短后缀，绝不覆盖
- 按会话浏览/导出：系统只挂第一会话时也能看到全部历史内容
- 中文文件名：mac 端用 xorriso 生成 UTF-8 Joliet 名，并在写盘前自检
- 写后校验、SHA-256 清单、速度选择、写完后弹出
- 诊断页：工具路径/版本、驱动器状态、权限检查、冲突进程
- 权限模型：GUI 普通用户运行，只在写入时提权一个 worker（macOS `osascript` / Linux `pkexec` / Windows manifest 自提权）

## 使用流程

1. 插入光盘，应用自动识别「空白 / 可追加 / 需要格式化 / 可重写」
2. 拖入文件或文件夹，确认容量和卷标
3. 点主按钮写入；追加盘会保留旧会话，可擦写盘可整盘重写
4. 写完可自动弹出；拿到另一端直接读取或继续追加

## 平台依赖

### macOS

```bash
brew install dvd+rw-tools cdrtools xorriso
```

`xorriso` 用于生成正确的 UTF-8 Joliet 文件名；缺失时会回退 `mkisofs`，但中文名可能乱码，应用会在写盘前校验并中止。

### 麒麟 V10 / Linux

安装 `.deb` 后命令为 `simpleburn`；tar 包解压后运行 `app/SimpleBurn`。包内尽量附带 `mkudffs`、`udfinfo`、`dvd+rw-format`。

### Windows 11

推荐使用 `*-setup.exe`：双击后先选择安装文件夹（默认 `Program Files`，自动创建 `SimpleBurn` 子目录），再创建开始菜单/桌面快捷方式和卸载项；写入和读盘依赖管理员权限。

安装器日志在 `%TEMP%\SimpleBurnSetup.log`。若双击无反应，先看这个日志；没有日志通常是被 SmartScreen/杀毒软件拦截，右键属性勾选「解除锁定」或加入白名单后再试。

也可以直接用便携版单文件 exe，双击运行；manifest 声明管理员权限，启动时由 UAC 提权。exe 已嵌入应用图标。

## 构建与测试

macOS（沙箱环境需加 `-p:UsedAvaloniaProducts=`）：

```bash
dotnet build -p:UsedAvaloniaProducts=
dotnet test -p:UsedAvaloniaProducts=    # 132/132
```

Windows：

```powershell
dotnet build
dotnet test                              # 132/132
```

## 打包

```bash
# macOS
scripts/package-dmg.sh --rid osx-arm64 --output-dir dist/macos --no-attach
scripts/package-dmg.sh --rid osx-x64   --output-dir dist/macos --no-attach

# Linux arm64
scripts/package-linux.sh linux-arm64
scripts/package-deb.sh

# Windows（macOS 交叉打包 / Windows 本机）
scripts/package-windows.sh win-x64
scripts/package-windows.sh win-arm64

# Windows 安装版 setup.exe（先打便携 exe，再嵌入安装器）
scripts/package-windows-installer.sh win-x64
scripts/package-windows-installer.sh win-arm64
```

产物在 `dist/`，校验清单是 `dist/SHA256SUMS.txt`。版本号唯一来源：`SimpleBurn/SimpleBurn.csproj` 的 `<Version>`。

## 项目结构

```
SimpleBurn/             Avalonia 应用、平台服务、原生调用
SimpleBurn.Installer/   Windows setup.exe 安装器
SimpleBurn.Tests/       xUnit 测试（132）
scripts/                DMG / deb / Windows 打包，介质探针
docs/                架构、功能状态、验证清单、AI 对话记录
dist/                本地构建产物（gitignore）
```

## 文档

- [功能状态：一次性盘 / 可重写盘](docs/功能状态.md)
- [验证清单](docs/验证清单.md)
- [DVD-R 三端统一刻录方案](docs/DVD-R-三端统一刻录方案.md)
- [迁移到 Windows](docs/迁移到Windows.md)
- [AI 对话记录（项目上下文）](docs/AI对话记录/README.md)

## 许可证

[MIT](LICENSE) © 2026 PinelliaAzure
