#!/usr/bin/env python3
"""mac 端 Joliet 中文文件名探针（不烧盘、不改代码，30 秒出结论）。

背景：cdrtools 3.02a09 的 mkisofs 不能正确处理 UTF-8 文件名，先后表现为：
  1) 带 -input-charset utf-8：中文 Joliet 名被截断并补 NUL（nl 与 UCS-2 长度不符），
     Windows CDFS 解析失败，资源管理器整个目录都列不出来；
  2) 去掉 -input-charset：UTF-8 字节被逐个当成 Latin-1 字符写进 Joliet，
     Windows 能列出文件，但中文名显示成「æå¡å™¨…」这种乱码。
当前 1.0.0 已改用 `xorriso -as mkisofs -input-charset utf-8`，两种问题都消失。

本脚本默认验证新路径；加 --legacy 用旧 mkisofs 参数复现乱码，便于对照。
为每组文件名各生成一个 ISO，解析 Joliet 根目录，比较长度字段与实际名字。

用法：
    python3 scripts/mac-joliet-probe.py
    python3 scripts/mac-joliet-probe.py --legacy

判读：
    [OK]   nl == 2×字符数、名字与源文件名完全一致；
    [BUG]  出现 NUL / 长度不符 / 名字不一致 → 该路径有问题。
"""

import argparse
import os
import shutil
import subprocess
import sys
import tempfile

CASES = [
    ("ascii", "ascii-name.h"),
    ("cjk", "空转服务清理清单.h"),
    ("mixed", "报名照片.jpg"),
    ("cjk-noext", "中文名字"),
    ("real-world", "服务器性能优化可执行流程.html"),
]

SECTOR = 2048


def find_tool(name):
    for candidate in shutil.which(name), f"/opt/homebrew/bin/{name}", f"/usr/local/bin/{name}", f"/usr/bin/{name}":
        if candidate and os.path.exists(candidate):
            return candidate
    return None


def build_iso(tool, legacy, workdir, filename):
    staging = os.path.join(workdir, "stage-" + str(abs(hash(filename)) % 10**8))
    os.makedirs(staging, exist_ok=True)
    with open(os.path.join(staging, filename), "w", encoding="utf-8") as fh:
        fh.write("probe\n")
    iso = os.path.join(workdir, "probe.iso")
    if os.path.exists(iso):
        os.remove(iso)
    if legacy:
        # 旧路径：cdrtools mkisofs 不带 charset（1.0.0 的行为，Windows 显示乱码）
        cmd = [tool, "-R", "-J", "-V", "JOLIETPROBE", "-o", iso, staging]
    else:
        # 新路径：xorriso 的 mkisofs 兼容模式，显式 UTF-8
        cmd = [tool, "-as", "mkisofs", "-input-charset", "utf-8",
               "-R", "-J", "-V", "JOLIETPROBE", "-o", iso, staging]
    proc = subprocess.run(cmd, capture_output=True, text=True)
    if proc.returncode != 0:
        raise RuntimeError(f"{tool} 失败（exit {proc.returncode}）：{(proc.stderr or proc.stdout).strip()[:400]}")
    return iso


def read_svd_root(iso):
    with open(iso, "rb") as fh:
        data = fh.read()
    svd = None
    for sector in range(16, 64):
        off = sector * SECTOR
        if off + SECTOR > len(data):
            break
        vd_type = data[off]
        ident = data[off + 1 : off + 6]
        if vd_type == 255:
            break
        if vd_type == 2 and ident == b"CD001":
            svd = off
            break
    if svd is None:
        raise RuntimeError("ISO 里没有 Joliet 卷描述符（type 2）")
    root = svd + 156
    return data, data[root: root + 34]


def parse_dir_records(data, lba, size):
    start = lba * SECTOR
    out = []
    off = 0
    while off < size and start + off < len(data):
        length = data[start + off]
        if length == 0:
            off += 1
            continue
        rec = data[start + off: start + off + length]
        if len(rec) < 34:
            break
        name_len = rec[32]
        raw = rec[33: 33 + name_len]
        flags = rec[25]
        out.append({"ext": int.from_bytes(rec[2:6], "little"), "size": int.from_bytes(rec[10:14], "little"),
                    "flags": flags, "nl": name_len, "raw": raw})
        off += length
    return out


def describe(raw):
    if len(raw) % 2 == 1:
        return {"chars": -1, "nul": 0, "text": raw.hex()}
    text = raw.decode("utf-16-be", errors="replace")
    return {"chars": len(raw) // 2, "nul": text.count("\ufffd") + text.count("\x00"), "text": text}


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--legacy", action="store_true",
                        help="用 1.0.0 的旧 mkisofs 参数复现中文乱码（默认验证 xorriso 新路径）")
    args = parser.parse_args()

    tool = find_tool("mkisofs" if args.legacy else "xorriso")
    if not tool:
        print("找不到 mkisofs：请 brew install cdrtools" if args.legacy
              else "找不到 xorriso：请 brew install xorriso")
        return 2
    print(f"工具 = {tool}（{'旧 mkisofs 路径' if args.legacy else 'xorriso -as mkisofs 新路径'}）")
    try:
        version = subprocess.run([tool, "-version"], capture_output=True, text=True)
        print((version.stdout or version.stderr).strip().splitlines()[0])
    except Exception as exc:  # noqa: BLE001
        print(f"版本读取失败：{exc}")

    failures = 0
    with tempfile.TemporaryDirectory(prefix="joliet-probe-") as workdir:
        for label, filename in CASES:
            try:
                iso = build_iso(tool, args.legacy, workdir, filename)
                data, root = read_svd_root(iso)
                root_lba = int.from_bytes(root[2:6], "little")
                root_size = int.from_bytes(root[10:14], "little")
                entries = parse_dir_records(data, root_lba, root_size)
                files = [e for e in entries if e["flags"] & 0x02 == 0]
                print(f"\n[{label}] {filename}")
                if not files:
                    print("  [WARN] Joliet 根目录里没有文件条目")
                    failures += 1
                    continue
                expected_nl = len(filename.encode("utf-16-be"))
                for entry in files:
                    info = describe(entry["raw"])
                    # Joliet 名字长度字段应为该文件名的 UCS-2 字节数（不含 ;1 版本后缀）
                    verdict = "OK"
                    if info["nul"] or entry["nl"] != expected_nl or info["text"] != filename:
                        verdict = "BUG"
                        failures += 1
                    print(f"  {verdict}  nl={entry['nl']} expect_nl={expected_nl} ucs2_chars={info['chars']} "
                          f"nul={info['nul']} name={info['text']!r}")
            except Exception as exc:  # noqa: BLE001
                print(f"\n[{label}] {filename}\n  [ERROR] {exc}")
                failures += 1

    print()
    if failures:
        print(f"结论：{failures} 处异常 —— 当前路径不能正确写入中文 Joliet 名。")
        return 1
    print("结论：全部正常 —— Joliet 名字与源文件名一致。")
    return 0


if __name__ == "__main__":
    sys.exit(main())
