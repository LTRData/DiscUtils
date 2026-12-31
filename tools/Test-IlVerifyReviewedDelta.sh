#!/usr/bin/env bash
# Positive and negative controls for the exact reviewed-delta gate.
set -euo pipefail
tool="$(cd "$(dirname "$0")" && pwd)/Confirm-IlVerifyReviewedDelta.sh"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
cd "$work"
mkdir base candidate
base_sha=1111111111111111111111111111111111111111
candidate_sha=2222222222222222222222222222222222222222
printf 'Overall exit status: 0\n' > base/summary.txt
printf 'Overall exit status: 1\n' > candidate/summary.txt
echo '[{"assembly":"Sample","code":"Unverifiable","method":"Sample::Read()","detail":"Instruction cannot be verified.","offsets":["0x00000001"]}]' > candidate/new-diagnostics.json
echo '[]' > candidate/resolved-diagnostics.json
echo '[]' > candidate/changed-offsets.json
jq -n --arg base "$base_sha" --slurpfile added candidate/new-diagnostics.json '{
    schemaVersion:1, pullRequest:154, baseRevision:$base, sdkVersion:"11.0.101",
    verifiers:{"net11.0":"11.0.0"}, newDiagnostics:$added[0], resolvedDiagnostics:[], changedOffsets:[]
}' > review.json
jq -n --arg sha "$base_sha" '{
    schemaVersion:1, sourceRevision:$sha, targetFramework:"net11.0", runtimeIdentifier:"linux-x64",
    verifierVersion:"11.0.0", sdkVersion:"11.0.101", assemblies:["Sample"], diagnostics:[]
}' > base/candidate-baseline.json
jq --arg sha "$candidate_sha" --slurpfile added candidate/new-diagnostics.json \
    '.sourceRevision=$sha | .diagnostics=$added[0]' base/candidate-baseline.json > candidate/candidate-baseline.json
cp candidate/candidate-baseline.json tracked-baseline.json
check() {
    bash "$tool" review.json . 154 "$base_sha" "$candidate_sha" net11.0
}
reject() {
    if check; then
        echo "Unexpected acceptance at line $BASH_LINENO" >&2
        exit 1
    fi
}
check
for edit in '.pullRequest=155' '.baseRevision="other"' '.sdkVersion="11.0.102"' \
    '.verifiers["net11.0"]="11.0.1"' '.newDiagnostics[0].method="Other::Read()"' \
    '.newDiagnostics[0].offsets+=["0x00000002"]' '.newDiagnostics[0].offsets=["0x00000002"]' \
    '.newDiagnostics=[]' '.resolvedDiagnostics=[{}]' '.changedOffsets=[{}]'; do
    cp review.json original
    jq "$edit" original > review.json
    reject
    mv original review.json
done
for edit in '.sourceRevision="other"' '.diagnostics[0].offsets+=["0x00000002"]' \
    '.assemblies+=["Other"]' '.sdkVersion="11.0.102"'; do
    cp candidate/candidate-baseline.json original
    jq "$edit" original > candidate/candidate-baseline.json
    reject
    mv original candidate/candidate-baseline.json
done
# Missing evidence and incomplete verification cannot be accepted.
mv candidate/new-diagnostics.json original
reject
mv original candidate/new-diagnostics.json
echo 'Overall exit status: 2' > candidate/summary.txt
reject
echo 'Overall exit status: 1' > candidate/summary.txt
echo 'Overall exit status: 1' > base/summary.txt
reject
echo 'Overall exit status: 0' > base/summary.txt
check
echo "Reviewed-delta gate tests passed."
