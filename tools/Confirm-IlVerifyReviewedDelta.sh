#!/usr/bin/env bash
# Confirm an explicitly reviewed exact-base delta, never a tool failure or a
# wildcard diagnostic allowance. The ordinary tracked-baseline gate is separate.
set -euo pipefail

if [[ $# != 6 ]]; then
    echo "Usage: $0 <review.json> <results> <pr-number> <base-sha> <candidate-sha> <framework>" >&2
    exit 2
fi
review=$1
results=$2
pr=$3
base=$4
candidate=$5
framework=$6

# These summaries and JSON files are produced only after the verifier has
# collected and parsed the complete assembly inventory in fresh directories.
grep -Fxq 'Overall exit status: 0' "$results/base/summary.txt"
grep -Fxq 'Overall exit status: 1' "$results/candidate/summary.txt"
jq -en \
    --arg pr "$pr" --arg base "$base" --arg candidate "$candidate" --arg framework "$framework" \
    --slurpfile review "$review" \
    --slurpfile before "$results/base/candidate-baseline.json" \
    --slurpfile after "$results/candidate/candidate-baseline.json" \
    --slurpfile tracked "$results/tracked-baseline.json" \
    --slurpfile added "$results/candidate/new-diagnostics.json" \
    --slurpfile resolved "$results/candidate/resolved-diagnostics.json" \
    --slurpfile moved "$results/candidate/changed-offsets.json" '
    ($review | length == 1) and ($before | length == 1) and
    ($after | length == 1) and ($tracked | length == 1) and
    ($added | length == 1) and ($resolved | length == 1) and ($moved | length == 1) and
    ($review[0] as $r | $before[0] as $b | $after[0] as $a | $tracked[0] as $t |
        $r.schemaVersion == 1 and ($r.pullRequest | tostring) == $pr and
        $r.baseRevision == $base and $b.sourceRevision == $base and
        $a.sourceRevision == $candidate and
        $b.targetFramework == $framework and $a.targetFramework == $framework and
        $b.runtimeIdentifier == "linux-x64" and $a.runtimeIdentifier == "linux-x64" and
        $b.sdkVersion == $r.sdkVersion and $a.sdkVersion == $r.sdkVersion and
        $b.verifierVersion == $r.verifiers[$framework] and $a.verifierVersion == $r.verifiers[$framework] and
        ($a | del(.sourceRevision)) == ($t | del(.sourceRevision)) and
        ($added[0] | type == "array" and length > 0) and
        $added[0] == $r.newDiagnostics and
        $resolved[0] == $r.resolvedDiagnostics and
        $moved[0] == $r.changedOffsets)
    ' >/dev/null
echo "Exact-base diagnostic delta matches the explicitly reviewed inventory for PR #$pr ($framework)."
