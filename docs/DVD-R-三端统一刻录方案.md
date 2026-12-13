# 三端统一刻录方案（v2.4 · 麒麟端真机验证后修订）

> 目标：同一版本 SimpleBurn 在三端（macOS / Kylin ARM64 / Win11）之间，"任意一端写入后，另外两端都能追加"。
> 介质基线：一次性 DVD-R（可擦写 DVD-RW/+RW/RAM/BD-RE 复用同一刻录引擎）。
> 本版变更（2026-12-02）：**麒麟端读取与写入均已真机验证**——读取用 `dvd+rw-mediainfo` 的轨道起点 + `sbsector` 挂载/裸设备解析，写入改为 `mkisofs + growisofs -Z/-M`（追加时镜像带 `-C 0,<新会话LBA>`）。同时修复 macOS 追加写入镜像缺少 `-C` 的缺陷（2.1.7 前）。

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
| Kylin ARM64 端读取（会话列表 / 展开 / 导出） | ✅ 已验证（26 会话盘，导出 SHA-256 与源文件一致） |
| Kylin ARM64 端写入与追加 | ✅ 已验证（在已有 26 会话的 DVD-R 上追加为第 27、28 会话，macOS 读回正常） |
| **Windows 初始化 + 连续追加 → macOS 继续追加** | ✅ 已验证（2026-12-13，Windows 端 3 会话的合并续写盘拿到 mac 上追加成功——合并会话盘可被 growisofs `-M` 继续追加，此前列为最大风险项） |
| Kylin 初始化 → mac 追加 / Kylin 初始化 → Windows 追加 | ⚠️ 待测（代码路径同构，未真机验证） |
| macOS 直接挂载追加后的盘 | ⚠️ 系统限制：只挂第一会话，需用软件「会话浏览/导出」查看 |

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
| mac | `mkisofs 3.02a09` + `growisofs 7.1` | `growisofs -Z <dev> -R -J -V <label> <staging>` | `growisofs -M <dev> …`（包装 mkisofs 把 `-M -` 的 stdin 落临时文件） | 否 |
| Windows | IMAPI2FS / format.com | RW：format.com UDF 2.01 + 直写；一次性：IMAPI ISO9660+Joliet 多会话 | IMAPI 导入 | 否 |
| Kylin | `mkisofs` + `growisofs`（一次性介质）/ `mkudffs`（可擦写） | `growisofs -Z /dev/sr0=<iso>` | `growisofs -C <start>,<nwa> -M /dev/sr0=<iso>`，镜像先用 `mkisofs -C 0,<nwa>` 预偏移 | `pkexec` 一次（worker 以 root 执行） |

macOS 关键参数：

```
# 首会话（关键：不能加 -dvd-compat，否则封盘）
growisofs -Z /dev/rdisk4 -R -J -V SIMPLEBURN -input-charset utf-8 /staging

# 追加（growisofs 会调 mkisofs -C <start>,<nwa> -M -；cdrtools 的 mkisofs 不支持 stdin，
# 因此应用生成一个包装脚本，把 -M - 后的 stdin 保存为临时 ISO 再转调真 mkisofs）
MKISOFS=/path/to/wrapper growisofs -M /dev/rdisk4 -R -J -V SIMPLEBURN /staging
```

依赖安装：`brew install dvd+rw-tools cdrtools`（`growisofs`、`mkisofs`、`dvd+rw-mediainfo`）。应用内「诊断」会检查是否存在与版本。

### 2.1 麒麟（Kylin V10 SP1 arm64）实现要点

读取（实测 2026-12-02，26 会话 DVD-R）：

- 会话起点来自 `dvd+rw-mediainfo <dev>` 的 `Track Start Address`（权威段；缺失时退回 `FABRICATED TOC` 的 `Track#N` 减 16）；`/dev/srN` 上不做 macOS 的 DiscRecording 路径。
- 设备被 udisks2 自动挂载时独占打开会失败，读盘前必须先 `udisksctl unmount -b <dev>`（失败则按 `/proc/mounts` 找挂载点 `umount`）。
- 由应用自己的读取器按会话起点解析 ISO9660 卷结构（`IsoSessionReader.ReadViaSubprocess`），不依赖内核挂载；**内核 `mount -t iso9660` 默认只认第一会话**，要挂最后会话必须 `-o sbsector=<最后会话 LBA>`。
- 导出会话到目录后与源文件 SHA-256 逐字节一致（实测 `SimpleBurn-2.1.3-linux-arm64.tar.gz` = `72e6e009…`，49,215,926 字节）。

写入（实测 2026-12-02，同一张 26 会话盘追加第 27、28 会话）：

- 一次性介质（`MediaSemantics.IsRewritable == false`）走 `mkisofs + growisofs`：文件复制到 staging → `mkisofs -R -J -V <label>` 生成独立 ISO → 空白盘 `growisofs -Z /dev/sr0=<iso>`，已有会话 `growisofs -M`。
- **追加关键点**：先用 `dvd+rw-mediainfo` 的候选（NWA → 各 Track Start → READ CAPACITY）逐个 `growisofs -dry-run -C 0,<候选> -M …` 验证，拿到 `cparm = "<start>,<next>"`；镜像必须再用 `mkisofs -C 0,<next>` **重建**，否则卷内 extent 从 LBA 0 起算，内核挂载会回退到第一会话（macOS 2.0.1–2.1.6 的同类缺陷已修）。
- 可擦写介质（DVD-RW/+RW/RAM）仍走 `mkudffs` UDF 2.01 + 挂载写入。
- 提权：GUI 普通用户运行，写盘时 `pkexec` 拉起 `--elevated-worker` 一次（`ElevatedWriteRunner`），worker 内跑完整写链路并回写 JSON 进度。
- 已知环境约束：DVD-R 无法在 Linux 上按块设备挂载写入，只能走 growisofs；写前必须卸载自动挂载。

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
| 2026-12-02 | Kylin 读 26 会话盘（会话列表/展开/导出） | ✅ 导出 SHA-256 与源文件一致 |
| 2026-12-02 | Kylin 在已有 26 会话盘上追加第 27、28 会话 | ✅ 追加成功，GUI 正常列出，导出无误 |
| 2026-12-02 | macOS 读回 Kylin 追加后的盘（28 会话） | ✅ 会话 27/28 可见、可展开 |
| 2026-12-03 | Kylin 独立会话追加（`-C 0,<LBA>`，连续 6 次） | ✅ 每次新增会话只含本次文件，不并入旧会话 |
| 2026-12-03 | Kylin 写后 SHA-256 校验 | ✅ `xorriso -load sbsector` 抽取后逐文件比对一致；裸设备/挂载两条路在该盘不可用（见下） |
| 2026-12-03 | Kylin 写入完成弹盘 | ✅ 成功后弹出、失败保留盘片 |

已知限制：
- macOS 只挂载第一会话（系统行为），Linux 内核同样默认第一会话、需 `sbsector=` 挂最后会话；Windows 端读取需按 TOC 合并（资源管理器/我们的读取器均如此）。
- **growisofs 关会话后，内核块设备在盘尾直接返回 0 字节**（`dd … skip=<新会话 PVD LBA>` → `0 bytes copied`，非报错），故写后校验不能用 `/dev/sr0` 裸读，也不能用内核 `mount`；改用 `xorriso -indev /dev/sr0 -load sbsector <会话起点> -osirrox on -extract / <tmp>`（libburn SCSI 直读）抽取后比对。
- `dvd+rw-mediainfo` 的 `Number of Sessions` 会把"下一可写位置"算成一条轨道（多 1），会话数以 `xorriso -toc` 的 ISO session 表为准。

---

## 7. 里程碑

> 当前状态已迁移到 [功能状态.md](<功能状态.md>)（按一次性盘/可重写盘拆分）。
> 下面是 2.x 时期的规划记录，P1 多数已落地，未落地项以状态矩阵为准。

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

## 快照 2026-12-02 · 2.1.11：麒麟端读取 + 写入闭环

- **2.1.4** Linux 设备枚举改用 `dvd+rw-mediainfo`（状态：空白 / 可追加 / 已关闭），不再依赖 UDF 探测；`scripts/package-linux.sh` 修好 Avalonia 遥测任务在沙箱下的打包失败（`-p:UsedAvaloniaProducts=`）。
- **2.1.5** 会话扫描接上 Linux：`scan-sessions` 子进程 + `dvd+rw-mediainfo` 轨道起点（macOS 先试 DiscRecording 再回退）。
- **2.1.6** 麒麟 GL 驱动跑不动 Skia 合成（界面文字全为方块），Linux 默认 `X11RenderingMode.Software`（`SIMPLEBURN_RENDER=gpu` 可覆盖）。
- **2.1.7** 读盘前先卸载 udisks2 自动挂载（否则 `dvd+rw-mediainfo` 打不开设备报 0 会话）。
- **2.1.8** 会话列表接上 Linux 平台（此前只有 macOS 分支，Linux 恒为空）。
- **2.1.9** 导出目录改用跨平台 `StorageProvider.OpenFolderPickerAsync`（原先直接调 macOS NSOpenPanel，Linux 上抛异常被吞）。
- **2.1.10** 过滤 mediainfo 尾轨产生的"幽灵会话"；Linux 文本渲染开子像素抗锯齿。
- **2.1.11** Linux 一次性介质写入：`mkisofs + growisofs -Z/-M`，追加镜像带 `-C 0,<新会话LBA>`；可擦写介质保留 UDF 路径。真机在 26 会话盘上追加成功，macOS 读回正常。

剩余：Kylin 初始化 → macOS 追加、Windows 初始化 → macOS 追加；写后 SHA-256 校验增强。

## 快照 2026-12-03 · 2.1.23：麒麟端写后 SHA-256 校验落地

- **2.1.12** 写后校验：Linux 追加写入跟踪 `writtenSessionStart`，`VerifyAfterWrite` 先核对会话数再逐文件比 SHA-256（结构检查专门兜住"镜像缺 `-C` 偏移"）。
- **2.1.13** 麒麟字体：新增 `SimpleBurn/Infrastructure/LinuxFontResolver.cs`，按 `SIMPLEBURN_FONT` → `fc-match "sans-serif:lang=zh-cn"` → 候选中文字体族自动选择；`SIMPLEBURN_TEXT=gray|subpixel|alias|none`。
- **2.1.14** 设置页同样套用字体族；"打开日志文件"改用 `xdg-open`（原先硬编码 `/usr/bin/open`）；容量改用 mediainfo 轨道终点兜底。
- **2.1.15** 追加写入顺序修正：**先生成镜像、再解析 `-C` 地址、然后带 `-C` 重建镜像并烧**（此前先解析后建镜像，dry-run 全部失败 → 回退合并模式，新会话会带出上一会话的目录项）；容量改用 `Next Writable Address`；Linux 不再走合并回退（解析失败直接报错不写盘）。
- **2.1.16** 写后校验区分"校验做不了"与"校验不通过"；设备状态日志变化才记（不再每 4 秒刷屏）。
- **2.1.17** 只有写入成功才弹盘，失败保留盘片。
- **2.1.18** 校验前 `eject -t` 关托盘、等待设备可读最多 30 秒并每 5 秒记状态。
- **2.1.19** 挂载兜底校验（`mount -t iso9660 -o ro,sbsector=`）与更细的读失败诊断。
- **2.1.20** 所有 growisofs 调用加 `-use-the-force-luke=notray`——growisofs 默认写完就弹盘，导致校验读不到盘；改由应用控制弹盘。挂载校验命令失败不再中断写入。
- **2.1.21** 写后校验在 `-C` 提示点附近（±256 扇区）定位真实会话起点（`FindVolumeStartNear` / `ResolveSessionStartLenient`）。
- **2.1.22** 校验兜底改为 `xorriso -load sbsector` 抽取（内核块设备在盘尾返回 0 字节）。
- **2.1.23** 裸设备"读不到卷结构"（`VerificationUnavailableException`）也降级到 xorriso，不再把写入判失败。

真机结果（Kylin V10 SP1 / HL-DT-ST DVDRAM DB65SL1 / DVD-R 4.7GB）：连续多次独立会话追加全部正确；写后校验走 xorriso 抽取通过；写入完成正常弹盘。

剩余：Kylin 空白盘初始化 → macOS 追加；Windows 端初始化/追加；Windows 端读取并入同一份验证记录。

## 快照 2026-12-03 · 2.2.0：Windows 端适配完成

- **引擎**：`WindowsDiscService` 重写为与 mac/linux 同等能力。可擦写介质（DVD±RW / DVD-RAM / BD-RE）走 format.com 整盘 UDF 2.01 + File.Copy 直写；一次性介质（DVD-R / DVD+R / CD-R / BD-R）走系统内置 **IMAPI2/IMAPI2FS**（`WindowsImapi.cs`，dynamic COM）：空白首会话 / 追加时 `ImportFileSystem` 导入既有会话，产出 ISO9660+Joliet 多会话、保持 appendable，与 mac / 麒麟 growisofs 产出的盘互相追加。
- **新文件**：`SimpleBurn/Services/WindowsImapi.cs`（COM 封装：枚举/探测/擦除/多会话烧录/ISO 直烧/取消）、`SimpleBurn/Native/WindowsCdRom.cs`（IOCTL_CDROM_READ_TOC 解析数据轨与会话起点）。
- **会话读取并入同一份验证记录**：`ReadDiscSessions` / `ExportSession` 直接复用共享 `IsoSessionReader`（`\\.\D:` 裸设备），写后校验同 mac/linux 流程（会话数核对 + 逐文件 SHA-256 读回比对，SHA256SUMS.txt 落盘根）。
- **共享代码零改动原则**：MainWindowViewModel 6 处 dispatch、DoctorService 均为增量 Windows 分支；mac/linux 行为未动；`WindowsDiscService` 是平台服务类（与 MacOsDiscService/LinuxDiscService 同级），遵循 session-2181d45d（Linux 端适配）确立的共享代码 + 平台服务类模式。
- **修复**：`BuildFormatArguments` 盘符规范化（"D:\" / "D:" / "D:\\" → "D"，原实现对 "D:\\" 产生 "D::" 无效盘符）；`"/V:" + SanitizeLabel` 补上调用括号（C# 14 方法组隐式转委托导致卷标变成 "System.Func`2[…]"，2.1.27 以来一直带着、测试未断言 args[3] 故未暴露）。
- **诊断**：`DoctorService.CollectWindows` 从占位文案改为真实体检（IMAPI 可用性 / format.com / 管理员权限 / 光驱列表 / 媒体状态 / TOC 数据轨）。
- **打包**：`scripts/package-windows.sh [win-x64|win-arm64]` → `dist/windows/SimpleBurn-<版本>-<RID>.zip`，自包含。
- 测试：86/86 通过（新增/修复 WindowsFormat 断言链）。
- 真机验证项（待用户执行）：Windows 空白 DVD-R 首刻 → mac 追加；Windows 追加刻录 → Windows/mac 读全部会话；Windows 弹盘前安全移除提示。

剩余：Windows 真机端到端验证。

## 快照 2026-12-04 · 2.5.7：Linux 可擦写盘整盘重写（对齐 mac 2.5.1–2.5.6）

- **状态口径**：`LinuxDiscService.ListDevices` 新增 `StateFromMediaInfo`——空白 → `Blank`；仍可追加 → `ReadyUdf201`；已关闭的可擦写盘 → `Rewritable`（此前一律 `NotRewritable`，界面直接把 DVD±RW 判死刑）；其余已关闭介质 → `NotRewritable`。
- **整盘重写链路**：`WriteAsync` 新增 `Rewritable` 分支 → `WriteRewritableAsync`：
  1. 勾选「保留旧文件（整盘重写）」时，用 `xorriso -indev dev -load sbsector <最后会话起点> -osirrox on -extract / <staging>` 读回旧会话（起点取 `MacGrowisofsDriver.QueryMediaState` 的 `LastSessionStart`）；
  2. `CopyInto` 整理本次文件 + 可选 `SHA256SUMS.txt`；
  3. `mkisofs` 打包（保留旧文件时日志写「打包旧文件与本次新文件」）；
  4. 原地擦除：DVD-RW 用 `cdrecord -v dev=<dev> blank=fast gracetime=0`（不弹盘，擦完等 3 秒），+RW / RAM 跳过擦除由 `growisofs -Z` 自行初始化；
  5. `growisofs -Z` 整盘重建（`keepsAppendable:false`，本次写入后盘面只剩一个会话）；
  6. 写后校验：会话数核对 + `IsoSessionReader.VerifySession` 逐文件 SHA-256（读不到时 `VerifyViaXorrisoAsync` 兜底抽取）。
- **空白可擦写盘**：改走 ISO 首会话（`growisofs -Z`），不再依赖 UDF `mkudffs` 挂载链路；`ReadyUdf201` 的可擦写盘仍保留旧 UDF 追加路径。
- **托盘**：整条链路不自动开合托盘，只有写完且勾选「写完后弹出光盘」才弹；失败保留盘片。
- **测试**：新增 `StateFromMediaInfo` 四个映射用例 + `BuildBlankArguments` 断言，104/104 通过。
- 真机验证项（待用户执行）：DVD+RW / DVD-RW 各一张——保留旧文件重写、清除旧文件重写、重写后会话数为 1。

## 快照 2026-12-04 · 2.6.10：Linux +RW 整盘重写真机跑通（未提交登记补记）

- **2.6.7–2.6.10 的弯路**（都已回退或修正）：曾试图用 `dd` 清盘头、`dvd+rw-format -force/-blank=full` 清 +RW，并在 2.6.8/2.6.9 依据 `BG Format Status: suspended` 做自动格式化与恢复。真机证明：
  - `dvd+rw-format -force` 对已有数据的 +RW 只打印 `formatting 0.0` 就返回，数据与状态都不变；`-blank=full` 对 +RW 直接 `illegal command-line option for this media`。
  - **`BG Format Status: suspended` 是 +RW 的正常状态**——刚用 growisofs 写成功的新盘也显示 suspended，不能当故障判据（2.6.10 已删掉相关判断与自动格式化）。
  - 手动 `dd` 写 LBA 0 会让盘面停在半写状态，反而让后续 growisofs 在起始轨 OPC 失败。
- **最终方案**：+RW 不碰盘面 → `growisofs -Z` 覆写；非交互环境 growisofs 遇「盘上已有 ISO9660」会 `FATAL`，此时用 util-linux `script` 分配 pty 并预答 `y`（`BurnImageWithConfirmAsync`），等价用户手动确认，growisofs 会自己完成 pre-format/blank；OPC 或介质错误再按 自动→1x→2x 降速重试。
- **真机验证（2026-12-04）**：同一张曾被判定写不进去的旧 DVD+RW 与一张新 DVD+RW，用 2.6.10 都能正常整盘重写成功（勾「保留旧文件」）。
- **mac 侧同类现象**：旧盘在 macOS 上用 `cdrecord blank` 擦除时报 `Sense 0x73 Qual 0x03 (power calibration area error)`，随后 growisofs 报 `already carries isofs`（exit 144）——擦除失败的真实原因被后续错误掩盖，待改进：把擦除失败原因直接透出。
- 测试 110/110；提交 8d6e2a0（2.6.10）。

## 快照 2026-12-04 · 2.6.13：macOS +RW 整盘重写回归修复

- **回归**：2.6.11/2.6.12 把 +RW 的预擦除整段删掉（当时的判断是「drutil 只会弹盘、growisofs 会自己 pre-format」）。在 macOS 上，这会让 growisofs 在**未擦除**的 +RW 上覆写 0 号扇区，直接 `WRITE@LBA=0h failed with SK=3h/POWER CALIBRATION AREA ERROR`（exit 5）；失败后 USB 光驱还可能掉线，后续调用报 `unexpected errno:No such file or directory`。
- **真机验证（2026-12-04，MacBook Air + 扩展坞 + HL-DT-ST DVDRAM DB65SL1）**：

  ```text
  drutil -drive external erase quick   → RW Eraser … Erase completed.
  drutil status                        → Space Free 4.70GB / Writability: blank
  growisofs -Z /dev/rdiskN=<img>       → 4.1x / flushing cache / writing lead-out（成功）
  ```

  装机后新旧两张 DVD+RW 的整盘重写均成功（用户确认）。
- **修复**：恢复 `cdrecord 原地擦除 → 失败回退 drutil 擦除（会弹盘，塞回后自动继续）→ growisofs 写空白盘`；pty 确认路径保留为最后兜底；`WaitForMediaAsync` 等塞回最多 480 次。
- **教训**：mac 上 +RW 的擦除不能省。drutil 是 macOS 可用的擦除路径，弹盘是它的固定行为，不是故障；Linux 上由 growisofs/光驱完成的 +RW 复位，在 mac 上必须显式执行。
- 测试 110/110；提交 9732123；产物 `dist/macos/SimpleBurn-2.6.13-osx-arm64.dmg`、`dist/linux/SimpleBurn-2.6.13-linux-arm64.tar.gz`、`dist/linux/simpleburn_2.6.13_arm64.deb`。
