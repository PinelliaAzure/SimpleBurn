# 2026-12-13 · Windows DVD-R 多会话追加修复（2.6.26）

> 战役：Windows 适配（第三阶段：真实 DVD-R 一次性盘的多会话追加）
> 环境：Windows 11 真机 + USB 外置 DVD 刻录机（`E:`，TOC 型 `DVD-RW` 芯片 `krtz5gd3231`），
> Verbatim 类 DVD-R 4.7GB 三张新盘。开发机仓库 `D:\ProjectDevelopment\SimpleBurn`。

## 一、背景与现象

- macOS/Linux 端 DVD-R 追加早已可用（growisofs「多会话、每会话独立文件系统」语义）。
- Windows 端 2.6.25 首次真机写入 DVD-R 第 1 会话成功（91s，IMAPI `IDiscFormat2Data`），
  但**追加第 2 会话后，资源管理器里只看到第 1 会话的文件**，第 2 会话的文件（`second-session.txt`）不可见。
- 追加时 UI 卡在 `[校验光盘] 重新读取会话状态` 很久（实为 SPTI `CLOSE TRACK`/`CLOSE SESSION`
  各等待 30 分钟超时后命令才返回成功），并出现过「第 2 会话写入成功但盘点后消失」的假象。

## 二、真机取证（探针 `C:\Users\turin\AppData\Local\Temp\sbprobe`）

- `probe`：轨道表 `tracks=2`（start=0 size=65264 数据轨；start=93952 size=32 空白占位轨），
  `Sessions=1` → 与 Windows 只挂首个会话一致。
- `raw 93952 32`（直接 SCSI `READ(10)`）：偏移 16 是 `CD001`（ISO9660 PVD），**没有 UDF 的
  `BEA01/NSR02`**；第 1 会话同样是纯 ISO9660 —— 说明 Windows 端写的一直是 ISO9660+Joliet 独立会话。
- 结论：SPTI 路径写入的「独立会话」没有指向上一个会话的文件系统指针，
  Windows 的 UDF/ISO 挂载器只认第一个会话 → 新会话不可见。**不是刻录失败，是会话可见性问题。**

## 三、能力确认

- 反射调 `WindowsImapi.EnumerateRecorders` + `IDiscFormat2Data::MultisessionInterfaces`：
  两次读取均返回 2 个接口，其中 `NextWritableAddress=100144`（= TOC leadOut）→ **该驱动器支持 IMAPI 续写**。
- `WindowsImapi.BurnTree(..., append:true, ...)` 本来就实现了合并续写：
  `fsi.MultisessionInterfaces = data.MultisessionInterfaces` → `fsi.ImportFileSystem()` →
  `fsi.Root.AddTree(...)` → `data.Write(result.ImageStream)`（`ForceMediaToBeClosed=false`）。
  旧代码只在「+RW 未格式化整盘写」分支之后用 `!nativeDone` 兜底调它，DVD-R 追加则被前面的
  `if (plusRw || append)` 分支截走去走 SPTI 独立会话。

## 四、修复（`SimpleBurn/Services/WindowsDiscService.cs`）

- 追加分支条件由 `if (plusRw || append)` 收窄为 `if (plusRw)`：只有 `+RW` 继续走
  `CreateIsoFile + WindowsCdRom.WriteImage` 的 SPTI 整盘写入；`append=true` 不再走 SPTI。
- 追加随后落到 `if (!nativeDone)` 的 IMAPI `BurnTree(..., append:true, ...)` 合并续写；
  原「复查盘面」条件 `if (!nativeDone)` 改为 `if (!nativeDone && !append)`，避免追加时按轨数误判失败。
- 构建 + 测试：`dotnet build SimpleBurn.sln` 成功；`dotnet test` **130/130**。

## 五、真机验证（第 2 张空白 DVD-R）

| 步骤 | 结果 |
|------|------|
| 插入空白盘 | `State=Blank`，4.7GB |
| 第 1 会话（`burn`：hello.txt 69B + note.txt 11B） | IMAPI 写入成功，`Sessions=1` |
| 追加（`burn2`：second-session.txt） | **几十秒完成**（不再有 30 分钟 CLOSE 等待），`BURN2 OK`、`现为第 2 会话，盘片仍可追加` |
| 合并可见性 | `Get-ChildItem E:\` 三个文件全在；`Get-Content E:\second-session.txt` 内容正确 |
| TOC | `tracks=2`（start=0 size=65264；start=93952 size=32，nwa=0） |

## 六、副产品与教训

- `probe`/`burn2`/`raw`/`msi`/`rec` 探针模式：`SimpleBurn.csproj` 引用的独立控制台程序，
  可绕过 UI 直接调用 `WindowsDiscService`/`WindowsCdRom`/`WindowsImapi`，真机排障首选。
- UAC：`Start-Process -Verb RunAs` 在本机多次被取消，改由用户在管理员 PowerShell 单行执行；
  PowerShell 5.1 粘贴多行会被拼成一行导致 ParserError，命令必须单行、不带变量赋值/heredoc。
- `probe` 对 DVD-R 也会打印 `IsFormattedRewritable=True`（TOC formatted 位），仅用于可擦写判据。

## 七、三会话实测：会话视图语义

用户用真实文件（含中文名 docx/jpg）连做 2 次追加，`Sessions=3`，四个文件全部可读，但「会话浏览」
里第 3 会话显示了前一会话的文件。实测轨道：

| 轨道 | start | size（扇区） | 折算 |
|------|-------|--------------|------|
| 1 | 0 | 65264 | ~133 MB |
| 2 | 93952 | 64 | 128 KB |
| 3 | 100176 | 32 | 64 KB |

盘上 4 个文件合计约 133KB > 第 3 轨 64KB → 数据不可能被复制，目录项用绝对 LBA 引用前一会话的扇区。
结论：**IMAPI 合并续写的每个会话都是「当前完整文件系统」的目录快照**，旧文件出现在新会话列表里
是预期行为，不重复占用空间；与 mac/Linux growisofs 的「独立会话」只在会话浏览统计口径上不同。
用户确认保持现状，不做「只显示新增文件」的差分改动。

**跨端追加闭环（同日补测）**：用户把这张 Windows 端写了 3 个会话的合并续写盘拿到 macOS，
用 2.6.26 的 `growisofs -M` **追加成功**——此前列为最高风险项的「IMAPI 合并会话盘 → mac 继续追加」
成立。macOS 侧仍受系统限制（Finder 只挂第一会话），需用软件的会话浏览/导出查看全部内容。
已补（2026-12-13）：这张盘回到 Windows 端后，资源管理器与软件会话浏览都能正常读取。

## 八、遗留

1. DVD+RW 未格式化盘（2.6.24 那张）仍待换新盘复测 —— 旧盘四通道被拒（`03/73/03`、`03/0C/00`、
   IMAPI 擦除「无法恢复的错误」、IMAPI 写入 `0xC0AA020F`），判介质/驱动层。
2. Linux 麒麟真机复测（代码自 2.6.10 未变）。
3. 追加语义差异：Windows 为「单文件系统合并」（IMAPI），mac/Linux 为「每会话独立文件系统」；
   两端都能看到全部文件，但会话浏览视图不同，文档已注明。
