# Sourced by live.sh and the mount-free guard tests. Requires bash and pipefail.
mount_table() {
    if [[ $system == Linux ]]; then
        cat /proc/self/mountinfo
    else
        mount -p
    fi
}

# Empty output means vacant. A foreign or stacked mount is an error, never vacant.
# Keep the entire row including the Linux mount ID and any optional fields.
mount_record() {
    mount_table | awk -v p="$point" -v src="$marker" -v os="$system" '
        os == "Linux" && $5 == p {
            count++
            if (NF >= 10 && $1 ~ /^[0-9]+$/ && $(NF-3) == "-" &&
                $(NF-2) ~ /^fuse([.].+)?$/ && $(NF-1) == src) row = $0
        }
        os == "FreeBSD" && $2 == p {
            count++
            if ($1 == src && $3 == "fusefs") row = $0
        }
        END {
            if (count > 1 || (count && !length(row))) exit 1
            if (count) print row
        }'
}

vacant() {
    local row
    row=$(mount_record) && [[ -z $row && ! -L $point ]]
}

verify_mount() {
    local expected=$1 row
    [[ -n $expected && -n $child && ! -L $point ]] || return 1
    kill -0 "$child" || return 1
    row=$(mount_record) && [[ $row == "$expected" ]] || return 1
    printf %s "$marker" | timeout -k 2 5 cmp -s - "$point/MARK.TXT" || return 1
    row=$(mount_record) && [[ $row == "$expected" && ! -L $point ]] && kill -0 "$child"
}

claim_mount() {
    verify_mount "$1" || return 1
    identity=$1
}

unmount_owned() {
    verify_mount "$identity" || return 1
    if [[ $system == Linux ]]; then
        timeout -k 2 10 fusermount3 -u "$point"
    else
        timeout -k 2 10 umount "$point"
    fi
}
