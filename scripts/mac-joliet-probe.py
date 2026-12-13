#!/usr/bin/env python3
"""mac 端 mkisofs Joliet 名字长度探针（不烧盘、不改代码，30 秒出结论）。

背景：2026-12-13 在 Windows 上发现，mac 追加写入的会话里中文文件名在 Joliet
目录项中的长度字段等于 UTF-8 字节数（26），而实际 UCS-2 只写了 18 字节，
尾部多出 4 个空字符，导致 Windows CDFS 解析失败、资源管理器列不出目录。

本脚本在本机复现该现象：为每组文件名各生成一个 ISO，解析其 Joliet 根目录，
比较「长度字段」与「UCS-2 字符数 × 2」。

用法：
    python3 scripts/mac-joliet-probe.py
    python3 scripts/mac-joliet-probe.py --mkisofs /opt/homebrew/bin/mkisofs

判读：
    [OK]   nl == 2×字符数 且无内嵌 0 → 该名字正常
    [BUG]  nl > 2×字符数 或名字里出现 0 字符 → 复现，需修 mac 侧 mkisofs 参数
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
]

SECTOR = 2048


def find_mkisofs(explicit=None):
    if explicit:
        return explicit
    for candidate in shutil.which("mkisofs"), "/opt/homebrew/bin/mkisofs", "/usr/local/bin/mkisofs", "/usr/bin/mkisofs":
        if candidate and os.path.exists(candidate):
            return candidate
    return None


def build_iso(mkisofs, workdir, filename):
    staging = os.path.join(workdir, "stage-" + str(abs(hash(filename)) % 10**8))
    os.makedirs(staging, exist_ok=True)
    with open(os.path.join(staging, filename), "w", encoding="utf-8") as fh:
        fh.write("probe\n")
    iso = os.path.join(workdir, "probe.iso")
    if os.path.exists(iso):
        os.remove(iso)
    # 与 SimpleBurn mac 端 BurnTree 参数保持一致：-R -J -input-charset utf-8
    cmd = [mkisofs, "-R", "-J", "-V", "JOLIETPROBE", "-input-charset", "utf-8", "-o", iso, staging]
    proc = subprocess.run(cmd, capture_output=True, text=True)
    if proc.returncode != 0:
        raise RuntimeError(f"mkisofs 失败（exit {proc.returncode}）：{(proc.stderr or proc.stdout).strip()[:400]}")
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
    parser.add_argument("--mkisofs", default=None)
    args = parser.parse_args()

    mkisofs = find_mkisofs(args.mkisofs)
    if not mkisofs:
        print("找不到 mkisofs：请 brew install cdrtools 或传 --mkisofs <路径>")
        return 2
    print(f"mkisofs = {mkisofs}")
    try:
        version = subprocess.run([mkisofs, "-version"], capture_output=True, text=True)
        print((version.stdout or version.stderr).strip().splitlines()[0])
    except Exception as exc:  # noqa: BLE001
        print(f"版本读取失败：{exc}")

    failures = 0
    with tempfile.TemporaryDirectory(prefix="joliet-probe-") as workdir:
        for label, filename in CASES:
            try:
                iso = build_iso(mkisofs, workdir, filename)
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
                    if info["nul"] or entry["nl"] != expected_nl:
                        verdict = "BUG"
                        failures += 1
                    print(f"  {verdict}  nl={entry['nl']} expect_nl={expected_nl} ucs2_chars={info['chars']} "
                          f"nul={info['nul']} name={info['text']!r}")
            except Exception as exc:  # noqa: BLE001
                print(f"\n[{label}] {filename}\n  [ERROR] {exc}")
                failures += 1

    print()
    if failures:
        print(f"结论：{failures} 处异常 —— mac 侧 mkisofs 的 Joliet 名字长度有问题，可复现。")
        return 1
    print("结论：全部正常 —— Joliet 名字长度与 UCS-2 一致，Windows 资源管理器问题另有原因。")
    return 0


if __name__ == "__main__":
    sys.exit(main())
