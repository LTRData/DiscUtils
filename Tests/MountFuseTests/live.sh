#!/usr/bin/env bash
# Run explicitly after building MountFuseTests in Release. This script never elevates.
set -euo pipefail
host="$(dirname "$0")/bin/Release/${1:-net10.0}/MountFuseTests.dll"
work=$(mktemp -d "${TMPDIR:-/var/tmp}/mountfuse.XXXXXXXX")
work=$(realpath "$work")
point="$work/mount"
mkdir "$point"
marker=${work##*/}
child=''
identity=''
system=$(uname -s)

source "$(dirname "$0")/mount-guard.sh"

cleanup() {
    if [[ -n $child ]]; then
        unmount_owned || true
        kill "$child" 2>/dev/null || true
    fi
    if vacant; then
        if [[ -f $work/client ]]; then unlink "$work/client"; fi
        rmdir "$point" "$work" || true
    else
        echo "Inspect remaining mount at $point" >&2
    fi
}
trap cleanup EXIT
[[ $system == Linux || $system == FreeBSD ]]
[[ $point != *[[:space:]]* && $point != *\\* ]] && vacant || exit 1
for operation in create truncate; do
    timeout -k 3 30 dotnet "$host" missing-layout "$operation"
done
timeout -k 3 15 dotnet "$host" failure "$point" "$marker"
vacant
bash "$(dirname "$0")/live-discutilsfs.sh" "${1:-net10.0}"
if [[ ${DISCUTILS_LIVE_FUSE:-0} != 1 || ! -c /dev/fuse ]]; then
    echo "Live mounts skipped. Require DISCUTILS_LIVE_FUSE=1 and /dev/fuse."
    exit 0
fi

cc -std=c11 -Wall -Wextra -Werror "$(dirname "$0")/descriptor.c" -o "$work/client"
for mode in rw ro identity ntfs ntfs-ro; do
    marker="${work##*/}.$mode"
    vacant
    timeout -k 5 90 dotnet "$host" "$mode" "$point" "$marker" &
    child=$!
    for ((attempt=0; attempt<100; attempt++)); do
        kill -0 "$child"
        current=$(mount_record)
        if [[ -n $current ]]; then
            claim_mount "$current"
            break
        fi
        sleep 0.1
    done
    [[ -n $identity ]]
    timeout -k 3 30 bash -eu -c '
        cd "$1"
        if [[ $2 == identity ]]; then
            "$3"
        elif [[ $2 == ntfs || $2 == ntfs-ro ]]; then
            cd ./DATA
            export LC_ALL=C
            streams=(*:extra)
            if [[ ${streams[*]} != "ALIAS.TXT:extra BASE.TXT:extra DROP.TXT:extra" ]]; then
                echo "Unexpected NTFS stream listing: ${streams[*]}" >&2
                exit 1
            fi
            "$3" "$2"
        elif [[ $2 == rw ]]; then
            printf abc > DATA.TXT
            printf d >> DATA.TXT
            mv DATA.TXT FINAL.TXT
            [[ $(cat FINAL.TXT) == abcd ]]
            "$3" fat
            mkdir SUB
            rmdir SUB
        else
            if printf x > MARK.TXT; then exit 1; fi
        fi
    ' live "$point" "$mode" "$work/client"
    unmount_owned
    identity=''
    wait "$child"
    child=''
    vacant
    echo "$mode passed"
done
