# SimpleBurn Logo 设计交付

**最终方案：AB3-B · 渐变徽章 + 进度环**（2026-12-01 定稿）

满幅 squircle 本身即图标：亮蓝 → 靛蓝 → 亮紫渐变画布，中央一道橙色 75% 进度环环绕一枚白色发光点。
橙色进度环 = 写入任务进行中；白点 = 写入光标；渐变徽章 = 苹果系现代工具气质。
整体传达「简单、进行中、跨平台现代感」，无光盘、无火焰等具象元素。

设计过程：AI 生成定稿图（2048×2048）→ 四角白底 flood-fill 抠透明 → 按 Big Sur 网格
（1024 画布、图形 824 居中）生成主图 → 全套资产派生。

## 文件清单

```
logo-提案/
├── 方案*.png                       设计过程存档（各轮提案，未选用）
└── 图标套件/
    ├── SimpleBurn-1024.png         ★ 主图（1024、透明底、Big Sur 网格）
    ├── SimpleBurn.icns             macOS 图标（16→1024 全尺寸，iconutil 生成）
    ├── SimpleBurn.ico              Windows 图标（256/128/64/48/32/16 PNG-in-ICO）
    ├── SimpleBurn.iconset/         iconset 中间产物（重新生成 icns 用）
    └── png/                        16/24/32/48/64/128/256/512/1024 全尺寸
```

## 项目接入状态

- **macOS**：✅ 已接入。`SimpleBurn/icon-macos.png`（1024×1024、透明底、Big Sur 网格）已放到
  `scripts/package-dmg.sh:77` 期望的路径，打包时脚本自动生成 `AppIcon.icns`，无需其它改动。
- **Windows**：`图标套件/SimpleBurn.ico` 备好。接入方式：`SimpleBurn.csproj` 加
  `<ApplicationIcon>..\logo-提案\图标套件\SimpleBurn.ico</ApplicationIcon>`。
- **Linux**：`图标套件/png/{32,48,64,128,256}.png` 备好，接入 .desktop 文件 `Icon=` 时使用。

## 配色（定稿图色值参考）

| 用途 | 色值 |
|---|---|
| 渐变顶（亮蓝） | ≈ `#3dc4ff` |
| 渐变中段（靛蓝） | ≈ `#3e5bff` |
| 渐变底（亮紫） | ≈ `#c02cff` |
| 进度环 / 弧 | ≈ `#f5a623 → #ffcf4d` |
| 中央光点 | `#ffffff`（带柔光晕） |

## 备选方案存档（未选用，供回溯）

- 早期具象方向：方案 A–P（光盘/火焰/流光盘等，`logo-提案/方案X-*.png`）——被否：不要光盘火焰元素。
- 抽象方向：Q–T（S 流线/轨道写入点/三片层叠/能量拖尾）。
- 苹果风概念：U–X（开口环+点变体）、Y（写入瞬间）、Z（三端接力块）、AA（能量光球）。
- AB 系列细化：AB1 经典版 / AB2 深色版 / AB3 满幅版及其 AB3a/AB3b/AB3c 配色与形态 A（贴缘弧）/ C（进度条）变体。

## 再生成方式

改定稿 AI 图（`/Users/pinelliaazure/Documents/deepseek-harness/插件/out/logo-ab3-ring-dot.png`）
或换新图后重跑 `/tmp/build_icon_suite.py`（Pillow + numpy venv：`/tmp/logoenv`）：

```bash
/tmp/logoenv/bin/python /tmp/build_icon_suite.py
# 自动完成：抠透明底 → Big Sur 主图 → png 全尺寸 → iconset/icns → ico → 替换 icon-macos.png
```
