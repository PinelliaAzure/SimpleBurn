# 更新记录

## 1.0.1 — 2026-12-15

- 修复待写入列表把文件夹显示成「文件」的问题；文件夹徽标改为「目录」。

## 1.0.0 — 2026-12-13

首个正式版本，三端版本号统一为 1.0.0。

### 新增 / 改进

- **macOS / Linux**：DVD-R、DVD+R 等一次性介质走 ISO9660 + Joliet 多会话；DVD-RW、DVD+RW、DVD-RAM、BD-RE 走 UDF 2.01 整盘重写。
- **Windows 11**：DVD-R 首写与多会话追加改走 IMAPI2 合并续写；可重写介质走原生 BLANK/格式化 + 写入。
- **中文文件名**：mac 端 ISO 生成改用 `xorriso -as mkisofs -input-charset utf-8 -output-charset utf-8`，并在写盘前解析 Joliet 与暂存目录逐字校验；不一致中止、不烧盘。
- **会话浏览/导出**：直读裸设备，系统只挂第一会话时也能看到全部历史内容。
- **写后校验**：支持写后校验、SHA-256 清单、速度选择、写完后弹出。
- **诊断页**：工具路径/版本、驱动器状态、权限检查、冲突进程；mac 增加 xorriso/Joliet 检查。
- **打包**：macOS arm64/x64 DMG、Linux arm64 tar/deb、Windows x64/arm64 单文件 exe；`SHA256SUMS.txt`。
- **Windows 安装版**：新增 `*-setup.exe`，启动时可选择安装文件夹（默认 `Program Files\SimpleBurn`），创建开始菜单/桌面快捷方式和卸载项；选择框失败/取消时回退默认路径，并写 `%TEMP%\SimpleBurnSetup.log` 便于排障。
- **Windows exe 图标**：嵌入 `ApplicationIcon`，资源管理器不再显示默认图标。
- **Windows 长路径**：manifest 增加 `longPathAware`。
- **Windows 空白/未挂载盘**：单刻录机场景增加回退识别。

### 已知限制 / 待验证

- Windows DVD+RW 未格式化盘仍需换新盘复测；旧盘多条通道被介质/驱动层拒绝。
- Linux 麒麟 1.0.0 包、mac DVD+RW 新盘、mac DVD-RAM/BD-RE、DVD+R/CD-R/BD-R 仍待真机验证。
- Windows 写入后锁卷/卸载、多刻录机空白盘配对、`CreateIsoFile` startLba 偏移尚未实现。
- Windows 安装器已确认安装流程可用；卸载流程仍待完整复测。
- universal binary、自动更新、Linux x64 包尚未提供。

完整状态见 [docs/功能状态.md](docs/功能状态.md)，验证步骤见 [docs/验证清单.md](docs/验证清单.md)。
