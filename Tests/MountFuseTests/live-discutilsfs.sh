#!/usr/bin/env bash
# Exercises the actual DiscUtilsFs executable, independently of the adapter test host.
# Requires a Release build; does not elevate or alter non-test images.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
tfm=${1:-net10.0}
host="$here/bin/Release/$tfm/MountFuseTests.dll"
cli="$root/Utilities/Release/$tfm/DiscUtilsFs.dll"
work=$(realpath "$(mktemp -d "${TMPDIR:-/var/tmp}/discutilsfs.XXXXXXXX")")
point="$work/mount"
mkdir "$point"
marker=${work##*/}
child=''
identity=''
system=$(uname -s)
source "$here/mount-guard.sh"

cleanup() {
    local result=$?
    if [[ $result != 0 ]]; then
        for log in "$work/stdout" "$work/stderr"; do
            if [[ -f $log ]]; then cat "$log" >&2; fi
        done
    fi
    if [[ -n $child ]]; then
        unmount_owned || true
        kill "$child" 2>/dev/null || true
    fi
    if vacant; then
        rm -f -- "$work/image with spaces.img" "$work/original.img" "$work/stdout" "$work/stderr"
        rmdir "$point" "$work" || true
    else
        echo "Inspect remaining mount at $point" >&2
    fi
}
trap cleanup EXIT
[[ $system == Linux || $system == FreeBSD ]]
[[ $point != *[[:space:]]* && $point != *\\* ]] && vacant || exit 1

# Test the no-source forwarding path without requiring a mount.
timeout -k 3 15 dotnet "$cli" -h > "$work/stdout" 2> "$work/stderr"
grep -Fi 'usage: DiscUtilsFs' "$work/stdout"
timeout -k 3 15 dotnet "$cli" -V > "$work/stdout" 2> "$work/stderr"
grep -F 'DiscUtilsFs version:' "$work/stdout"
grep -Fi 'FUSE library version' "$work/stdout"
status=0
timeout -k 3 15 dotnet "$cli" "$work/nonexistent" > "$work/stdout" 2> "$work/stderr" || status=$?
[[ $status == 1 ]] # libfuse rejects the nonexistent mountpoint during argument parsing.
vacant

# Exercise the real failed-mount path. A generic HResult or a false success is incorrect.
status=0
timeout -k 3 15 dotnet "$cli" --tmp -f -o invalid_discutils_mount_option "$point" \
    > "$work/stdout" 2> "$work/stderr" || status=$?
[[ $status -gt 0 && $status -lt 124 ]]
grep -F "libfuse exited with code $status:" "$work/stderr"
if grep -F 'Dismounted.' "$work/stdout"; then exit 1; fi
vacant

if [[ ${DISCUTILS_LIVE_FUSE:-0} != 1 || ! -c /dev/fuse ]]; then
    echo "DiscUtilsFs live mounts skipped. Require DISCUTILS_LIVE_FUSE=1 and /dev/fuse."
    exit 0
fi

image="$work/image with spaces.img"
timeout -k 3 15 dotnet "$host" cli-seed "$image" "$marker"
cp "$image" "$work/original.img"
for mode in ro rw; do
    vacant
    options=("--fs=$image")
    if [[ $mode == rw ]]; then
        # The whole-disk detection path also exercises virtual-disk/raw fallback.
        options=("--vhd=$image" --part=0 -w)
    fi
    timeout -k 5 90 dotnet "$cli" "${options[@]}" -f -o "fsname=$marker" "$point" &
    child=$!
    for ((attempt=0; attempt<100; attempt++)); do
        kill -0 "$child"
        current=$(mount_record)
        if [[ -n $current ]] && claim_mount "$current"; then
            break
        fi
        sleep 0.1
    done
    [[ -n $identity ]]
    if [[ $mode == ro ]]; then
        if timeout -k 3 10 bash -c 'printf x > "$1/MARK.TXT"' live "$point"; then exit 1; fi
    else
        timeout -k 3 10 bash -eu -c 'printf abcd > "$1/DATA.TXT"; [[ $(cat "$1/DATA.TXT") == abcd ]]' live "$point"
    fi
    unmount_owned
    identity=''
    wait "$child"
    child=''
    vacant
    if [[ $mode == ro ]]; then
        cmp "$image" "$work/original.img"
    else
        timeout -k 3 15 dotnet "$host" cli-verify "$image"
    fi
    echo "DiscUtilsFs $mode passed"
done
