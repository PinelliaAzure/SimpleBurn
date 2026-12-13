# 2026-12-06 · Windows 端 DVD+RW 刻录失败排查与 2.6.24 修复

> 给 AI 的上下文记录。读者是未来的 AI 会话：要精确路径、错误原文、参数、决策理由。
> 上一份 Windows 战役记录见 `源转录/session-cba9e012-windows端适配.md`（2.6.13~2.6.23 的 IMAPI/SPTI 建设过程）。

## 一、背景

- 项目：简单刻录 SimpleBurn，.NET 10 + Avalonia 12.1.2，三端光盘刻录。
- 起点版本 **2.6.23**，终点 **2.6.24**。
- 平台现状：macOS / Linux 已闭环；Windows 读写在真机推进，2.6.23 时 DVD-R 多会话可用，DVD+RW 未格式化盘整盘重写失败。
- 用户约束（AGENTS.md）：共享 `IDiscService` + 平台服务类，无 `#if`；改共享代码只做增量分支，保护 mac/linux。
- 环境：Windows 开发机（`LIN-WINPC\turin`），外置 USB 刻录机 `DVD RW USB Device`，盘符 `E:`；当前插入一张**旧的** DVD+RW。
- 本次会话起 pwsh 工具曾因沙箱 ACL 失败不可用（`SetNamedSecurityInfoW failed (Win32 5)`），后会话切 `danger-full-access` 恢复。

## 二、排查过程与结论

### 2.1 拿到 2.6.23 真机失败日志（`%APPDATA%\SimpleBurn\simpleburn.log`，64 行）

关键片段（原文）：

```
SPT 轨 1（描述符轨号 1 会话 1）：start=16580608 size=0 fps=16 blank=0 nwa_v=0
刻录判定（Windows 可擦写）：sessions=1 hasData=True appendable=False rewritable=True
读取旧会话（LBA 16580608）失败：无法识别这个会话的卷结构（可能是空白或已损坏）。
读取格式容量失败：ioctl 失败（50）（改用轨道信息判定）
轨道信息：介质未格式化
开始 FORMAT UNIT（2295104 块，后台进行）…
FORMAT UNIT 失败：SCSI 状态 0x02 sense 03/73/03
SPTI 格式化未完成，退回 IMAPI 擦除
IMAPI 擦除失败：写入失败，因为驱动器返回无法恢复的错误信息。
写入失败：整盘重写失败：DVD+RW 未能完成格式化
```

### 2.2 根因判定（按确定性排序）

1. **【硬件层，根因】该盘无法在驱动器上格式化**。`03/73/03` = MEDIUM ERROR + `END OF DATA`（ASCQ 0x03 "end of user area encountered on this track"），与方案文档 2.6.10 里 mac 端 `Sense 0x73 Qual 0x03` 同组；SPTI FORMAT UNIT 与 IMAPI 擦除两条独立通道都失败。→ 介质老化/坏盘，或该 USB 桥接的写入校准失败。**代码无法修复**，需换新盘验证。
2. **【代码缺陷 A，已修】未格式化 +RW 的占位轨被当成「1 个会话」**。`EnumerateScsiTracks` 只把 `blank=1` 的轨当占位，漏了 `blank=0 size=0 nwa_v=0 start=16580608` 这种「未格式化占位轨」，于是 `Sessions=1 / hasData=True`，后续去读一个根本不存在的会话。
3. **【代码缺陷 B，已修】FORMAT UNIT 只有一种参数**，失败即放弃并降级 IMAPI，没有「块数自动」「基础格式化」等变体，也未在失败后复位驱动器再试。

### 2.3 修复（2.6.24，全部为 Windows 专属文件 + 一处平台无关测试）

| # | 文件/位置 | 改动 |
|---|-----------|------|
| ① | `SimpleBurn/Native/WindowsCdRom.cs` `EnumerateScsiTracks` | 新增占位轨判据 `IsUnformattedPlaceholder(startLba, sizeLba, nwaValid) => sizeLba == 0 && !nwaValid && startLba != 0`；第三返回值 `UnformattedPlaceholder`；`GetDiscTracks` 里 `if (scsi.Count == 0 && !unformattedPlaceholder)` 才回填 TOC |
| ② | `SimpleBurn/Services/WindowsDiscService.cs` `BuildDevice` | 可擦写盘 `Sessions==0` 且媒体状态无 appendable/nonEmptySession/finalized 时回落 `DiscState.Blank` |
| ③ | `SimpleBurn/Native/WindowsCdRom.cs` `PrepareRewritableFormat`/`FormatRewritable`/`BuildFormatUnit` | `BuildFormatUnit` 增加 `formatType` 参数（数据缓冲 `param[8] = formatType << 2`）；三档重试：`blocks IMMED(0x26)` → `0 块 IMMED(0x26)` → `0 块基础格式化(0x00)`，每档失败 `WaitUntilReady(fs, 60)` 复位 |
| ④ | 同上，错误汇报 | 记录每档错误，最终「判定用错误」跳过 `05/24/00`（那是参数被拒，不是介质结论） |
| ⑤ | `SimpleBurn/Services/WindowsDiscService.cs` `BuildDevice` 容量段 | 空白盘不再沿用旧挂载卷：`State==Blank` 时 `CapacityBytes = NominalCapacityBytes(mediaType)`、`UsedBytes = 0`（修前空白盘显示「已用 47MB / 满」） |
| ⑥ | `SimpleBurn.Tests/WindowsTocTests.cs` | 两条 `IsUnformattedPlaceholder` 回归用例 |
| ⑦ | `SimpleBurn/SimpleBurn.csproj` | 版本 2.6.23 → 2.6.24 |

### 2.4 真机实测（修复后，2026-12-06 18:02 与 18:04 两次）

临时探针（不在仓库）：`C:\Users\turin\AppData\Local\Temp\sbprobe`，以 `ProjectReference` 引主工程，提权后调真实 `WindowsDiscService.WriteAsync` 写两个小文件、卷标 `SB264TEST`。

- 盘片判定已正确：`tracks=0 leadOut=16726858 | State=Blank MediaType=DVD+RW Sessions=0 CapacityBytes=4707319808 UsedBytes=0`（修前 `Sessions=1`，容量/已用均为旧卷的 47MB）。
- 三档 FORMAT UNIT 全败，sense 依次 `03/73/03`、`03/0C/00`、`05/24/00`；**两次运行第 1/2 档的 03 码次序互换** → 失败带随机性，坐实坏盘/校准失败。
- `05/24/00` 是 INVALID FIELD IN CDB：该驱动器不接受 format type 0x00，属参数问题。因此曾提交的「`0x00 块数` 且 IMMED=0」变体已改为「`0x00` 且 IMMED=1」，且不参与最终结论。
- IMAPI 擦除仍失败，最终抛新文案（明确指向介质/驱动层并要求换盘）。
- 结论：**代码侧失败点已收敛，剩余失败 100% 在介质/驱动器**。必须换新 DVD+RW 复测。

## 三、决策及理由

- **为什么先改判据而不是先改格式化**：日志里 2.6.23 比 2.6.19 多走了 18 秒、且更早一步报错（读不存在的会话），用户体感是「更早失败、更慢」；判据错会让所有可擦写盘多走一次无效卷读取，必须先修。
- **为什么保留 IMAPI 擦除兜底**：SPTI 只能发 FORMAT UNIT，若桥接不支持则只能退回 IMAPI2 的 `IDiscFormat2Erase`；两条路互补，不删。
- **为什么不在 `FormatRewritable` 里提交 IMMED=0**：实测该驱动器对 IMMED=0 一律 `05/24/00`，提交即固定失败；`immed:true` 是这类 USB 桥接唯一接受的语义。
- **为什么 `IsUnformattedPlaceholder` 判据是 `startLba != 0`**：已格式化 +RW 首轨 `start=0`（`IsFormattedRewritable` 同判据）；未格式化首轨在 0xFD0000 附近（本轮实测 16580608=0xFD0000）。三条件同时成立才排除，避免误伤有数据但 NWA 失效的盘。
- **为什么不改 mac/Linux**：问题只在 Windows SPTI/IMAPI 路径；mac 侧 `cdrecord -format`、Linux 侧 `growisofs` 各有成熟实现，无同样症状。

## 三·补 · IMAPI 写入路径实测（2026-12-06 18:26–18:38，2.6.25）

用户回报「还是报错」后，为排除「SPTI 不支持、但 IMAPI 能行」的可能，逐层做了 6 次提权实验（探针 `sbprobe.exe imapi`，调用 `WindowsImapi.CreateIsoFile` + `BurnImage` 写一张 57 KB 的 ISO）：

| 次 | 代码状态 | 结果 |
|----|----------|------|
| 1 | 原样 | `RuntimeBinderException：'__ComObject' does not contain a definition for 'DisableConsumerFirmwareSync'`（0 秒） |
| 2 | 该属性加 try/catch | `0xC0AA0405`：非空白介质必须 `ForceOverwrite=VARIANT_TRUE`（0 秒） |
| 3 | 设 `ForceOverwrite=true` | `0xC0AA020F`：媒体速度与设备不兼容（17–20 秒） |
| 4 | 加 `RequestedSpeed=1385` | `RuntimeBinderException：'RequestedSpeed'` 不存在 |
| 5 | 改 `SetWriteSpeed(1385)` 单参 | `TargetParameterCountException`（真实签名是两个参数） |
| 6 | `SetWriteSpeed(speed, out rot)` | 速度设置成功，写入仍在 20–41 秒后报 `0xC0AA020F`（0 与 1x 都一样） |

结论：SPTI FORMAT UNIT（3 档）、IMAPI 擦除、IMAPI 数据写入（2 种速度）**三条独立通道全部被拒**，且错误码分属「介质错误」「非空白」「速度不兼容」三类 —— 只能判该盘/该驱动器不可写。

顺带修掉 3 个真实的 IMAPI2 接口 bug（2.6.25）：

- `SimpleBurn/Services/WindowsImapi.cs` `BurnImage`：`data.DisableConsumerFirmwareSync = true` 无保护 → 本机类型库无此属性，**任何 ISO 镜像刻录都会在设置阶段立即抛 RuntimeBinderException**（`BurnTree` 早有 try/catch，`BurnImage` 漏了）。
- 同上：新增 `bool forceOverwrite` 参数并设 `data.ForceOverwrite`，否则 +RW/非空白盘直接 `0xC0AA0405`。
- 同上：新增 `TrySetWriteSpeed(dynamic data, int speedKbps, Action<string>? log)`，用 `data.SetWriteSpeed(speedKbps, out bool rotationTypeIsSetBySpeed)` 取代并不存在的 `RequestedSpeed` 属性（两处调用点都改）。

版本随之上到 **2.6.25**（csproj）。`dotnet test` 仍 130/130。

## 四、遗留事项（Open）
1. **换一张新 DVD+RW 复测**（最高优先）。成功标志：日志出现 `FORMAT UNIT 完成` 且随后 `[SPTI] 数据区映射`、`会话关闭`、`校验通过`。
2. 若新盘仍报 `03/0C/00` 或 `03/73/03` → 判该 USB 桥接/驱动不支持格式化，需换刻录机（届时是硬件结论）。
3. DVD-R 多会话：关会话很慢（该驱动器 ~6–15 分钟），2.6.21/2.6.22 已放宽到 30 分钟；旧盘残局不建议追加。
4. 低优先项现状（2026-12-13 复核）：
   - `ResolveRecorderId`：已加「单刻录机且盘未挂载」回退；多刻录机且都未挂载时仍无法可靠配对；
   - 追加会话镜像（`WindowsImapi.CreateIsoFile`）仍无 startLba 偏移参数；追加已改走 IMAPI 合并续写，风险降低；
   - DVD-RW RESERVE TRACK：**已实现**（`WindowsCdRom.ReserveTrack` / `BuildReserveTrack`）；
   - 写入后锁卷/卸载：仍未实现；
   - 长路径：`app.manifest` 已加 `longPathAware`，待真机超长路径验证（系统还需启用 `LongPathsEnabled`）。
5. `docs/AI对话记录/README.md` 项目现状段仍写 2.6.13 / 测试 110，本次已在该文件补一行 2.6.24 状态（见下）。

## 五、关键文件索引

- `SimpleBurn/Native/WindowsCdRom.cs` — SPTI 直通全在这一层：`GetDiscTracks`（轨表/TOC 合成）、`EnumerateScsiTracks`（READ TRACK INFORMATION 轮询）、`WriteImage`（分轨写入 + 关会话 + 校验）、`BlankDisc`、`FormatRewritable`/`PrepareRewritableFormat`（+RW 格式化）、`BuildFormatUnit`/`TryReadFormatCapacities`。
- `SimpleBurn/Services/WindowsDiscService.cs` — `IDiscService` 实现：`ListDevices`（IMAPI 枚举 + `\\.\CdRom{N}` 配对）、`BuildDevice`（状态/容量/媒体类型）、`WriteAsync`（提权门禁 + 写入/整盘重写分派）、`Eject`。
- `SimpleBurn/Services/WindowsImapi.cs` — IMAPI2 COM 镜像与擦除（`BurnTree`/`CreateIsoFile`/`DiscFormat2Erase`）。
- `SimpleBurn/Services/MediaSemantics.cs` — `IsRewritable`/`IsWriteOnce`/`IsPacketMedia`/`NominalCapacityBytes`。
- `SimpleBurn/app.manifest` — `requireAdministrator`（无 longPathAware）。
- `docs/DVD-R-三端统一刻录方案.md` — 三端刻录方案主文档，含 sense 码表与 2.6.10 的 mac 现象。
- `docs/迁移到Windows.md` — Windows 迁移与真机状态（本次已更新 2.6.24 已知问题段）。
