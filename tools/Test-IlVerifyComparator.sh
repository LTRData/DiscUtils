#!/usr/bin/env bash
# Exercise the real CLI, including parser boundaries, baseline validation and reports.
set -euo pipefail
cd "$(dirname "$0")/.."
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
dotnet build tools/Compare-IlVerifyDiagnostics -c Release -o "$work/tool"
tool="$work/tool/Compare-IlVerifyDiagnostics.dll"
results="$work/results"
managed="$work/managed files"
path="$managed/Sample.dll"
baseline="$work/reviewed.json"
revision=89b69e53409fe1efaf1d9c53e27b8efa928257ff
log="$results/ilverify-Sample.log"
mkdir "$results"
echo 'Library/Sample/Sample.csproj' > "$results/library-projects.txt"

check() {
    local expected=$1 status=0
    dotnet "$tool" "$2" "$results" "$managed" net11.0 linux-x64 11.0.0 11.0.101 "$revision" "$baseline" \
        >"$work/output" 2>&1 || status=$?
    if [[ $status != "$expected" ]]; then
        cat "$work/output"
        echo "Expected $expected, got $status at line $BASH_LINENO" >&2
        exit 1
    fi
}

write_log() {
    echo 2 > "$results/ilverify-Sample.exit"
    {
        for entry in "$@"; do
            echo "[IL]: Error [BadTypeSpec]: [$path : Example::Read(int32)][offset $entry] Invalid. ([Streams]0x1B000015)"
        done
        echo "$# Error(s) Verifying $path"
    } > "$log"
}

a=0x00000001
b=0x00000002
write_log "$a" "$a"
check 2 baseline # Missing file
check 0 generate
[[ ! -e $baseline ]]
cp "$results/candidate-baseline.json" "$baseline"
check 0 baseline
cmp "$results/candidate-baseline.json" "$baseline"
jq -e '.diagnostics | length == 1 and .[0].offsets == ["0x00000001","0x00000001"]' "$baseline"
write_log "$a" "$b"
sed -i 's/0x1B000015/0x1B000016/g' "$log"
check 0 baseline
jq -e 'length == 1 and .[0].current.offsets == ["0x00000002"]' "$results/changed-offsets.json"
write_log "$a" "$a" "$b"
check 1 baseline
jq -e 'length == 1 and .[0].offsets == ["0x00000002"]' "$results/new-diagnostics.json"
write_log "$a"
check 0 baseline
jq -e '.[0].offsets | length == 1' "$results/resolved-diagnostics.json"

# Equal totals cannot hide a new method, overload, code, stack type or token owner.
for edit in 's/Read/Write/' 's/int32/int64/' 's/BadTypeSpec/Unverifiable/' \
            's/Invalid./[expected Byte] Invalid./' 's/Streams/Core/'; do
    write_log "$a" "$a"
    sed -i "1$edit" "$log"
    check 1 baseline
    jq -e 'length == 1' "$results/new-diagnostics.json"
    jq -e 'length == 1' "$results/resolved-diagnostics.json"
done

write_log "$a"
cp "$baseline" "$work/original"
for edit in '.schemaVersion=2' '.targetFramework="net10.0"' '.runtimeIdentifier="linux-arm64"' \
            '.verifierVersion="11.0.1"' '.assemblies+=["Missing"]' '.diagnostics+=.diagnostics' \
            'del(.diagnostics)' '.diagnostics[0].offsets=[]'; do
    jq "$edit" "$work/original" > "$baseline"
    check 2 baseline
done
jq '.sdkVersion="11.0.100"' "$work/original" > "$baseline"
check 0 baseline
grep -q 'SDK changed' "$results/summary.md"

for edit in '1d' '2d' '2s/1 Error/2 Error/' '1s/Sample.dll/Other.dll/' '1s/Error/Exception/'; do
    write_log "$a"
    sed -i "$edit" "$log"
    check 2 generate
done
write_log "$a"
sed -i 's/BadTypeSpec/FileLoadErrorGeneric/' "$log"
check 2 generate
sed -i 's/\[offset 0x00000001\] Invalid.*/ Failed to load assembly Library/' "$log"
check 2 generate
write_log "$a"
echo 'unexpected output' >> "$log"
check 2 generate
write_log "$a"
for status in 0 1 134; do
    echo "$status" > "$results/ilverify-Sample.exit"
    check 2 baseline
done
echo 0 > "$results/ilverify-Sample.exit"
echo "All Classes and Methods in $path Verified." > "$log"
check 0 baseline
jq -e '.[0].offsets | length == 2' "$results/resolved-diagnostics.json"
rm "$log"
check 2 baseline
echo "ILVerify comparator tests passed."
