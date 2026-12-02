# 三端统一刻录方案（v2.2 · 真机验证后修订）

> 目标：同一版本 SimpleBurn 在三端（macOS / Kylin ARM64 / Win11）之间，"任意一端写入后，另外两端都能追加"。
> 介质基线：一次性 DVD-R（可擦写 DVD-RW/+RW/RAM/BD-RE 复用同一刻录引擎）。
> 本版变更：macOS 引擎从 DiscRecording（drutil/hdiutil）切换为 **mkisofs + growisofs**；补充文件选择器、TCC 权限、介质体检卡、诊断工具与取消刻录；记录 2026-12-01 真机验证结果。

---

## 0. 摘要与关键结论

macOS 系统的 DiscRecording（drutil / hdiutil，含 `-noforceclose`）对 DVD-R **一律 finalize**，无法保持可追加——已两次真机验证。改用 **growisofs（dvd+rw-tools）** 后：

- `growisofs -Z` 写首会话，不封盘，`dvd+rw-mediainfo` 显示 `Disc status: appendable`；
- `growisofs -M` 追加会话，macOS 只挂载第一会话（系统限制），Windows 读取时按 TOC 合并全部会话；
- **无需管理员权限**：growisofs 走 Apple SCSI/IOKit 传输，不依赖 `/dev/rdisk*` 写权限。

| 要求 | 状态 |
|---|---|
| macOS 初始化端可持续追加 | ✅ 已验证（3 会话，剩余 4.5 GB） |
| Windows 端可读取追加后的合并内容 | ✅ 用户真机验证 |
| Kylin ARM64 端 | ⏳ 待真机验证 |
| 任意端初始化 → 任意端追加 | ⚠️ 部分成立（mac↔Win 已验证；Kylin 与「Win 初始化 + mac 追加」待测） |

---

## 1. 格式选型

- 主格式：**ISO9660（Level 3）+ Joliet**，Rock Ridge 可选（由 mkisofs `-R` 提供）。
- 多区段：ISO9660 原生支持，mac/Linux/Windows 挂载器都按 TOC 读取。
- 不单独用 UDF：UDF 多区段依赖挂载器实现（macOS UDF 驱动不保证 appendable），且 Windows 原生格式化 UDF 多会话导入无可靠 API。
- Windows 端仍以 IMAPI2FS 产出 UDF 2.01（历史实现），macOS 可正常读取；如需严格同构，后续可把 Windows 端切到 ISO+Joliet 多区段（P1 候选）。

---

## 2. 三端引擎

| 端 | 引擎 | 首会话 | 追加 | 提权 |
|---|---|---|---|---|
| macOS | `mkisofs 3.02a09` + `growisofs 7.1` | `growisofs -Z <dev> -R -J -V <label> <staging>` | `growisofs -M <dev> …`（包装 mkisofs 把 `-M -` 的 stdin 落临时文件） | 否 |
| Windows | IMAPI2FS | 格式化 UDF 2.01 + 写入 | IMAPI 多区段导入 | 否 |
| Kylin | `mkudffs` + `growisofs`/`xorriso` | UDF 2.01 packet | 待验证 | 否 |

macOS 关键参数：

```
# 首会话（关键：不能加 -dvd-compat，否则封盘）
growisofs -Z /dev/rdisk4 -R -J -V SIMPLEBURN -input-charset utf-8 /staging

# 追加（growisofs 会调 mkisofs -C <start>,<nwa> -M -；cdrtools 的 mkisofs 不支持 stdin，
# 因此应用生成一个包装脚本，把 -M - 后的 stdin 保存为临时 ISO 再转调真 mkisofs）
MKISOFS=/path/to/wrapper growisofs -M /dev/rdisk4 -R -J -V SIMPLEBURN /staging
```

依赖安装：`brew install dvd+rw-tools cdrtools`（`growisofs`、`mkisofs`、`dvd+rw-mediainfo`）。应用内「诊断」会检查是否存在与版本。

---

## 3. 写入流程（macOS）

1. 卸载已挂载的光盘卷（`DRUtil`/`hdiutil`）。
2. `drutil list` 找驱动器编号，`dvd+rw-mediainfo` 读 `Disc status / Mounted Media / Track / Next Writable Address`。
3. 判定：`appendable` → 追加；`complete` → 直接报「光盘已关闭」；空白 → 新会话；可擦写且需重置 → `drutil erase quick`（或后续 `dvd+rw-format -force`）。
4. 复制到临时 staging（保持目录层级与中文名）。
5. `growisofs -Z` / `-M`（包装 `MKISOFS`）写入，进度按大小估算（首会话含约 130–600 MB 会话开销，追加约 4 MB）。
6. 写后重新探测；显示「已追加为第 N 会话」；默认弹出光盘。

---

## 4. 文件选择器与权限（macOS 特有）

- Avalonia 12 自带的 macOS 存储选择器在本机渲染为空白（系统缺陷），改为**进程内调用原生 `NSOpenPanel`**（P/Invoke ObjC 运行时）：
  - 可选文件与文件夹、允许多选；标题「选择要写入的文件或文件夹」；返回完整路径。
- TCC 注意事项：
  - 首次启动可能提示「SimpleBurn.app 想访问可移除宗卷上的文件」→ 允许；
  - 项目若位于「文稿」等受保护目录，首次选择后会提示「文件与文件夹」授权；
  - 授权异常时：`tccutil reset All com.pinelliaazure.simpleburn` 后重启应用。
- 设备枚举已改为纯 `drutil` + `dvd+rw-mediainfo`，避免 `diskutil info /dev/diskN` 在无授权时卡死。

---

## 5. 界面能力（P0）

- **介质体检卡**：选好文件后显示「本次将追加为第 N 会话 / 新建第 1 会话」、所需空间、可用空间；不足或已关闭时阻止写入并给出建议。
- **一键诊断（Doctor）**：检查 growisofs/mkisofs/dvd+rw-mediainfo、drutil 驱动器、占用进程、挂载点、`/dev` 权限，可复制或导出报告。
- **取消写入**：进度条旁的取消按钮会终止 growisofs 并刷新设备状态（半写盘会提示盘状态异常）。
- 日志：`~/Library/Application Support/SimpleBurn/simpleburn.log`。

---

## 6. 验证记录

| 日期 | 场景 | 结果 |
|---|---|---|
| 2026-12-01 | drutil burn `-appendable` | ❌ 封盘（complete） |
| 2026-12-01 | hdiutil burn `-noforceclose` | ❌ 仍 finalize（`Disc status: complete`） |
| 2026-12-01 | growisofs `-Z`（2 MB） | ✅ appendable，Space Free 4.51 GB |
| 2026-12-01 | growisofs `-M` + 包装 mkisofs | ✅ 第 2 会话，appendable，Free 4.50 GB |
| 2026-12-01 | 应用内首会话 + 追加 | ✅ 应用内完成，`Sessions` 递增 |
| 2026-12-01 | Windows 端读取 | ✅ 用户验证可见合并内容 |
| 待定 | Kylin ARM64 | ⏳ |

已知限制：macOS 只挂载第一会话（系统行为）；Windows 端读取需按 TOC 合并（资源管理器/我们的读取器均如此）。

---

## 7. 里程碑

- P0（已完成）：growisofs 引擎、体检卡、取消、Doctor、选择器修复、文档。
- P1（候选）：ISO 直接烧录、会话历史面板、文件名/长度兼容性检查、速度选择与写后校验。
- P2（候选）：SHA-256 清单、卷标模板、universal binary、自动更新。

---

## 8. 决策记录

- D1 选 ISO9660+Joliet 多区段，不选 UDF 作为 mac 主格式：growisofs 只写 ISO 会话；UDF 多区段在 macOS 无可靠挂载支持。
- D2 macOS 引擎 = mkisofs+growisofs：DiscRecording 无法保持 appendable（两次实测）；growisofs 无需提权。
- D3 追加时用包装 mkisofs：cdrtools 的 mkisofs 不支持 `-M -`（stdin）。
- D4 文件选择器用原生 NSOpenPanel：Avalonia 12 托管对话框在本机空白。
- D5 设备枚举用 drutil/dvd+rw-mediainfo：diskutil info 在 TCC 未授权时会挂起。

---

## 9. 风险

| 风险 | 影响 | 缓解 |
|---|---|---|
| growisofs 对非标准驱动器的兼容性 | 个别 USB 光驱写失败 | Doctor 报告 + 明确错误文案；建议换盘/换口 |
| macOS 只挂载首会话 | 用户以为文件丢了 | UI 明确提示「Windows 端可读全部会话」 |
| TCC 权限提示不可见 | 选择器/枚举失败 | 原生面板自带权限提示；文档 + tccutil 重置指引 |
| 取消写入产生半写盘 | 盘不可继续追加 | 取消后提示「该盘可能已损坏，建议更换」 |

## 快照 2026-12-02 · 2.0.1：独立会话写入打通

- **独立会话模式**（默认）：每次写入只把本次文件打成镜像、`growisofs -M <盘>=<镜像> -C <解析出的下一会话地址>` 直接落到预留轨道，不再 `mkisofs -M` 读回整盘旧目录；实测 1 个文件写入 **20 s**（旧合并模式约 4 分 20 秒）。
- 下一会话地址的解析：`dvd+rw-mediainfo -dvd_compat` 的 `Track Start Address` / `READ CAPACITY` 作候选，逐个跑 `growisofs -dry-run -C 0,<候选> -M <盘>=<镜像>` 验证，取第一个通过的值；失败回退到合并模式并写清日志。
- 代价与语义：独立会话只包含本次文件；Windows 资源管理器、Linux 默认挂载只读**最后一个会话**，更早会话仍保留在盘上，由本软件列出/校验/导出（会话面板、导出、SHA-256 清单）。
- 首次写入仍走 `growisofs -Z ...=<镜像>` + `-use-the-force-luke=dao`。
- 目录读取兼容两种 LBA：合并镜像内是绝对地址，独立镜像内相对会话起点（读取时按根目录 LBA 与会话起点比较自动加偏移）。
- 已知限制：macOS / Linux 挂载第一会话，只有本软件能完整列出全部会话；DVD-R 每次写入会关闭会话，多会话盘的容量开销约每次 1–2 MB。
