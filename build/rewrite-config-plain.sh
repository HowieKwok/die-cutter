#!/usr/bin/env bash
# 用法: rewrite-config-plain.sh <输出目录>
# 绿盾透明加密：bash/cat 读到的是明文，写回磁盘也是明文。
# 按字节原样重写，不做编码转换；用于修复构建复制后落在输出目录的密文配置。
set -u

root="${1:-}"
if [ -z "$root" ]; then
    echo "[config] rewrite: no output dir"
    exit 2
fi

# PowerShell 传来的可能是反斜杠路径，统一成正斜杠
root="${root//\\//}"
if [ ! -d "$root" ]; then
    echo "[config] rewrite: output dir not found: $root"
    exit 0
fi

count=0
failed=0

while IFS= read -r -d '' f; do
    case "$f" in
        *.bak|*.tmp|*.rwtmp) continue ;;
    esac

    tmp="$f.rwtmp"
    if cat -- "$f" > "$tmp" 2>/dev/null; then
        if mv -f -- "$tmp" "$f" 2>/dev/null; then
            count=$((count + 1))
        else
            rm -f -- "$tmp"
            failed=$((failed + 1))
            echo "[config] WARN rewrite failed: $f"
        fi
    else
        rm -f -- "$tmp"
        failed=$((failed + 1))
        echo "[config] WARN cannot read: $f"
    fi
done < <(find "$root/ZSystemConfigurationFile" "$root/AIModel" -type f \
    \( -name '*.json' -o -name '*.xml' -o -name '*.txt' \) -print0 2>/dev/null)

echo "[config] bash plain rewrite: $count files, failed $failed"
[ "$failed" -eq 0 ]
