#!/usr/bin/env bash
# Integration control for the one additional unmanaged-constraint caller in #148.
set -euo pipefail
if [[ $# != 1 ]]; then
    echo "Usage: bash tools/Test-IlVerifyHistory.sh <new-results-directory>" >&2
    exit 2
fi
repo=$(cd "$(dirname "$0")/.." && pwd)
parent=84a068d2411ddb1952aefed2cb97c576bfeb5349
merge=89b69e53409fe1efaf1d9c53e27b8efa928257ff
[[ $(git -C "$repo" rev-parse "$merge^") == "$parent" ]]
mkdir "$1"
results=$(cd "$1" && pwd)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT

# Keep the original sources and project graphs, substituting only the harness under test.
for revision in "$parent" "$merge"; do
    git clone --quiet --local --no-checkout "$repo" "$work/$revision"
    cd "$work/$revision"
    GIT_LFS_SKIP_SMUDGE=1 git checkout --quiet --detach "$revision"
    echo '{"sdk":{"version":"11.0.101","rollForward":"disable"}}' > global.json
    cp "$repo/tools/Invoke-IlValidation.sh" tools/
    mkdir -p tools/Compare-IlVerifyDiagnostics Tests/NativeAotValidation/Baselines
    cp "$repo"/tools/Compare-IlVerifyDiagnostics/*.{cs,csproj} tools/Compare-IlVerifyDiagnostics/
    for tf in net10.0 net11.0; do
        out="$results/$revision-$tf"
        if [[ $revision == "$parent" ]]; then
            bash tools/Invoke-IlValidation.sh "$tf" linux-x64 "$out" --ilverify-generate-baseline
            continue
        fi

        cp "$results/$parent-$tf/candidate-baseline.json" "Tests/NativeAotValidation/Baselines/$tf-linux-x64.json"
        status=0
        bash tools/Invoke-IlValidation.sh "$tf" linux-x64 "$out" --ilverify-baseline || status=$?
        jq -e -s 'length == 2 and all(. == [])' "$out/resolved-diagnostics.json" "$out/changed-offsets.json"
        if [[ $tf == net10.0 ]]; then
            [[ $status == 0 ]]
            jq -e '. == []' "$out/new-diagnostics.json"
        else
            [[ $status == 1 ]]
            jq -e 'length == 1 and (.[0] |
                .assembly == "DiscUtils.VirtualFileSystem" and .code == "BadTypeSpec" and
                (.method | startswith("DiscUtils.VirtualFileSystem.CabFileSystem+")) and
                (.method | contains("::<.ctor>b__")) and (.offsets | length == 1))' "$out/new-diagnostics.json"
        fi
    done
done
echo "Verified #148: no net10.0 changes and one new net11.0 CAB BadTypeSpec."
