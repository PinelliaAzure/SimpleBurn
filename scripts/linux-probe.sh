#!/usr/bin/env bash
# 在目标机（麒麟 V10 SP1 arm64）上运行本脚本，把输出整段发回。
set -u
echo "===== 系统 ====="
uname -a
cat /etc/os-release 2>/dev/null | head -6
echo "arch=$(uname -m)  glibc=$(ldd --version 2>/dev/null | head -1)"
echo
echo "===== 用户与权限 ====="
id
echo "groups=$(id -Gn)"
echo
echo "===== 光驱 ====="
ls -l /dev/sr* 2>/dev/null
for d in /dev/sr*; do
  [ -e "$d" ] || continue
  echo "--- $d"
  echo "model=$(cat /sys/block/$(basename "$d")/device/model 2>/dev/null)"
  echo "vendor=$(cat /sys/block/$(basename "$d")/device/vendor 2>/dev/null)"
  cat /proc/sys/dev/cdrom/info 2>/dev/null | sed -n '1,12p'
done
echo
echo "===== 裸读权限（关键）====="
for d in /dev/sr*; do
  [ -e "$d" ] || continue
  if dd if="$d" of=/dev/null bs=2048 count=1 2>/tmp/dd_err; then echo "$d raw-read=OK"; else echo "$d raw-read=FAIL: $(cat /tmp/dd_err | tail -1)"; fi
done
echo
echo "===== 工具 ====="
for t in readcd cdrecord growisofs genisoimage mkisofs xorriso mkudffs dvd+rw-format dvd+rw-mediainfo udevadm pkexec mount umount lsblk; do
  printf "%-18s %s\n" "$t" "$(command -v $t 2>/dev/null || echo '-' )"
done
echo
echo "===== 挂载 / 桌面 ====="
grep -E "sr[0-9]" /proc/mounts 2>/dev/null
echo "DISPLAY=${DISPLAY:--}  WAYLAND_DISPLAY=${WAYLAND_DISPLAY:--}"
echo "desktop=$(echo ${XDG_CURRENT_DESKTOP:-unknown})"
echo "fonts=$(fc-list 2>/dev/null | wc -l)"
echo
echo "===== 磁盘布局 ====="
lsblk -o NAME,SIZE,TYPE,MOUNTPOINT 2>/dev/null | head -15
