#!/usr/bin/env bash
# No mount privileges or native FUSE runtime needed.
set -euo pipefail
source "$(dirname "$0")/mount-guard.sh"
work=$(mktemp -d "${TMPDIR:-/var/tmp}/mountfuse.XXXXXXXX")
trap 'unlink "$work/MARK.TXT"; rmdir "$work"' EXIT
point=$work
marker=${work##*/}
child=$$
calls=0

mount_table() {
    printf '%s\n' "$rows"
}

# Let cmp read the real fixture, but only record unmount requests.
timeout() {
    case $4 in
        cmp) command timeout "$@" ;;
        fusermount3|umount) calls=$((calls + 1)) ;;
        *) exit 1 ;;
    esac
}

reject() {
    if "$@"; then
        echo "Unexpected success for $system $* with $rows" >&2
        exit 1
    fi
}

for system in Linux FreeBSD; do
    identity=''
    if [[ $system == Linux ]]; then
        valid="42 1 0:7 / $point rw shared:2 - fuse.DiscUtils $marker rw"
        foreign="43 1 0:8 / $point rw - fuse other rw"
        wrong="42 1 0:7 / $point rw - ext4 $marker rw"
        replacement=${valid/#42/44}
    else
        valid="$marker $point fusefs rw 0 0"
        foreign="other $point fusefs rw 0 0"
        wrong="$marker $point ufs rw 0 0"
        replacement="$marker $point fusefs ro 0 0"
    fi
    rows=''
    vacant
    printf '%s\n' "$marker" > "$point/MARK.TXT"
    rows=$valid
    reject claim_mount "$valid"
    [[ -z $identity ]]
    reject unmount_owned
    printf %s "$marker" > "$point/MARK.TXT"
    claim_mount "$valid"
    for rows in "$foreign" "$wrong" "$valid"$'\n'"$foreign" "$valid"$'\n'"$valid"; do
        reject vacant
        reject claim_mount "$rows"
        reject unmount_owned
    done
    rows=$replacement
    reject unmount_owned
    rows=$valid
    child=''
    reject unmount_owned
    child=$$
    printf other > "$point/MARK.TXT"
    reject unmount_owned
    printf %s "$marker" > "$point/MARK.TXT"
    [[ $calls == 0 ]]
    unmount_owned
    [[ $calls == 1 ]]
    calls=0
    echo "$system guard checks passed"
done
