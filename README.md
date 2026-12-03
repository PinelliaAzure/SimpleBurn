# 简单刻录

一个只做一件事的极简工具：**把文件写进一张能在 Windows 11 / macOS / 银河麒麟 V10 之间来回接力的 UDF 2.01 光盘**。

把 DVD-RW 当 U 盘用——第一次放进去自动格式化，之后每次都是追加，从不封盘。没有模式下拉框、没有向导、没有高级设置，软件自动判断该格式化还是该追加。

## 核心承诺

> 在任意一端把空白光盘格式化后，另外两端都能正常追加刻录、读取。

这要求三端产出完全同一种结构：

| 要素 | 取值 | 为什么 |
|---|---|---|
| UDF 版本 | **2.01** | Windows / macOS / Linux(含麒麟内核) 的最大公约数；2.50 在 Mac 与麒麟上只能读 |
| 分区结构 | **整盘 UDF，无 MBR** | 有分区表 macOS 侧会变只读 |
| 缺陷管理 | **VAT / sparing** | 文件级追加的前提 |
| 包大小 | **32 KB（16 块）** | 与 Windows Live File System 对齐 |

## 三端命令（软件内部，用户不可见）

| 平台 | 格式化 | 挂载写入 |
|---|---|---|
| macOS | `newfs_udf -r 2.01 -d -m fix-packet -p 16`（包写介质）<br>`newfs_udf -r 2.01 -d -m blk`（DVD+RW / DVD-RAM / BD-RE 等覆写介质） | `mount_udf -o rw [-p 16]` |
| Linux（麒麟） | `dvd+rw-format`（DVD±RW 先转可覆写）→ `mkudffs --media-type … --udfrev 0x0201 --spartable --packetlen 16 --bootarea erase` | `mount -t udf -o rw` |
| Windows 11 | `format /FS:UDF /R:2.01 /Y`（完整格式化，绝不加 `/Q`） | 盘符直写 |

macOS 按介质类型自动选参：DVD-RW / CD-RW 走 fix-packet 包写，覆写介质走 blk（`newfs_udf` 的 `-m` 只有这几种媒体模型，对 DVD+RW 这类直接覆写介质传包写参数反而无效）。

麒麟 V10 内核的 `udf.ko` 最高可写版本正好是 2.01，与本工具完全匹配。

## 界面

单窗口毛玻璃设计（跟随系统深浅色），四区块：

1. **状态卡**：自动显示「空白光盘 / 可追加 / 需要格式化 / 不可反复写」四种状态
2. **拖放区**：拖入文件或文件夹，或点击选择（普通权限的系统文件面板，能看到自己主目录里的文件）
3. **文件列表**：总大小实时计算，容量不足时禁止写入
4. **底部动作**：「写完后弹出光盘」勾选框 + 主按钮（文案随状态变化）

插盘 / 换盘自动探测（约 4 秒刷新一次），无需手动刷新。

写入前的安全策略：

- 空白盘：直接初始化并写入，不弹窗
- 非 UDF 盘有数据：**弹窗确认**格式化会清空原文件
- 同名文件：自动加短后缀，绝不覆盖
- 写完：卸载让 VAT 落盘，可选立即弹出

## 权限模型（重要）

GUI **始终以普通用户身份运行**，文件选择、拖拽与系统面板完全正常。

只在点「写入」的那一刻弹**一次**系统授权框，把一个独立的写盘 worker 进程以 root 执行（格式化 → 挂载 → 拷贝 → 卸载 → 弹出整条链路），进度通过临时状态文件回传界面：

- **macOS**：`osascript "do shell script … with administrator privileges"` 弹系统授权框
- **Linux（麒麟）**：`pkexec` 弹 polkit 授权框
- **Windows**：manifest 声明管理员权限，启动时由 UAC 提权（进程内直写）

取消写入通过取消标记文件通知 worker，worker 自行终止并卸载挂载点。

## 使用流程（三端接力）

1. Mac 放入空白 DVD-RW → 拖入文件 →「初始化并写入」
2. 拿到 Windows 11 → 资源管理器里直接拖文件进盘符 → **安全弹出**
3. 拿到麒麟 → 运行本工具 →「追加文件」
4. 回 Mac →「追加文件」→ 如此循环

**铁律**：UDF 2.01、整盘无 MBR、每次正常卸载/弹出、不同时并发写。

## 平台与打包

- macOS：`scripts/package-dmg.sh --rid osx-arm64` → `dist/macos/SimpleBurn-<版本>-osx-arm64.dmg`
- Linux（麒麟）tar 包：`scripts/package-linux.sh linux-arm64` → `dist/linux/SimpleBurn-<版本>-linux-arm64.tar.gz`
- Linux 安装包：`scripts/package-deb.sh`（复用上面的构建）→ `dist/linux/simpleburn_<版本>_arm64.deb`，装到 `/opt/simpleburn`
- Windows zip 包：`scripts/package-windows.sh win-x64` → `dist/windows/SimpleBurn-<版本>-win-x64.zip`（自包含，无需安装 .NET）

安装包按平台分目录：`dist/macos/`、`dist/linux/`、`dist/windows/`，校验清单是 `dist/SHA256SUMS.txt`（相对 `dist/` 的路径）。两条线共用 `SimpleBurn/SimpleBurn.csproj` 里的 `<Version>`，发布前先确认版本一致。

三端均为自包含发布，目标机无需安装 .NET。Linux 包的 `tools/` 目录会尽量带上 `mkudffs`、`udfinfo`（udftools）与 `dvd+rw-format`（dvd+rw-tools），内网机器缺包也能用。

## 技术栈

.NET 10 + Avalonia 12.1.2，原生调用各平台命令，无第三方刻录库。

## 已知约束

- 一次性介质（DVD-R / DVD+R）走 ISO9660 多会话：首会话 `growisofs -Z`，追加 `-C 0,<新会话起点>` 重建镜像后 `-M`；macOS / 麒麟 / Windows 都能读到全部会话
- UDF 包写入只支持可擦写介质（DVD-RW / DVD+RW / DVD-RAM / BD-RE）；DVD-RW 需处于 Restricted Overwrite 模式，Linux 上自动调用 `dvd+rw-format` 切换
- 麒麟端读盘在 growisofs 关会话后内核容量不刷新，写后校验与会话目录改用 xorriso（`-load sbsector` / `-find / -exec lsdl`）
- macOS 的 `mount_udf` 官方只承诺块设备 / DVD-RW / DVD+RW 可写；DVD-RAM / BD-RE 在 Mac 上可能只读（Apple udf 驱动未列入写支持清单），这几类盘请优先在麒麟或 Windows 上写
- 命令构造与状态判定由 86 个单测覆盖；mac → 麒麟追加 → mac 读回已在真机（华为鲲鹏麒麟 V10）验证

## 版本

- 1.1.0：收窄提权模型（GUI 普通用户 + 一次授权框 worker）；全新毛玻璃界面；插盘自动探测；macOS 按介质选择 newfs 参数；Linux 增加 DVD±RW 预格式化；修复 root 下文件面板看不到文件的问题
