#!/usr/bin/env bash
# Run independently of the functional test suite; preserve all diagnostics.
set -euo pipefail

if [[ $# -lt 3 || $# -gt 4 ]]; then
    echo "Usage: bash tools/Invoke-IlValidation.sh <net10.0|net11.0> <linux-x64|linux-arm64> <new-results-directory> [--probe]" >&2
    exit 2
fi
framework=$1
rid=$2
case "$framework" in
    net10.0) verifier_version=10.0.15 ;;
    net11.0) verifier_version=11.0.0 ;;
    *) echo "Unsupported framework: $framework" >&2; exit 2 ;;
esac
case "$rid" in
    linux-x64|linux-arm64) ;;
    *) echo "Unsupported RID: $rid" >&2; exit 2 ;;
esac
probe=false
if [[ $# -eq 4 ]]; then
    [[ "$4" == --probe ]] || { echo "Unknown option: $4" >&2; exit 2; }
    probe=true
fi
if [[ -e "$3" ]]; then
    echo "Use a fresh results directory: $3" >&2
    exit 2
fi
mkdir -p "$3"
results=$(cd "$3" && pwd)
repo=$(cd "$(dirname "$0")/.." && pwd)
cd "$repo"
project=Tests/NativeAotValidation/NativeAotValidation.csproj
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
managed="$work/managed"
native="$work/native"
summary="$results/summary.txt"
failed=0

run_logged() {
    local log=$1
    shift
    "$@" 2>&1 | tee "$log"
}

report() {
    printf '%s\n' "$*" | tee -a "$summary"
}

report "Revision: $(git rev-parse HEAD)"
report "Framework: $framework; RID: $rid; ILVerify: $verifier_version; probe: $probe"
run_logged "$results/dotnet-info.log" dotnet --info
common=(-c Release -f "$framework" -r "$rid" --self-contained true
        -p:GeneratePackageOnBuild=false -p:IncludeInvalidIlProbe="$probe"
        -p:PublishSingleFile=false --nologo)

# Use a self-contained, untrimmed managed publish as the implementation assembly
# and reference set. Reference assemblies cannot validate method bodies.
if run_logged "$results/managed-publish.log" dotnet publish "$project" "${common[@]}" \
        -p:WholeLibraryNativeAot=false -p:PublishTrimmed=false -o "$managed"; then
    shopt -s nullglob
    projects=(Library/*/*.csproj)
    if [[ ${#projects[@]} -eq 0 ]]; then
        report "ERROR: no library projects discovered"
        failed=1
    fi
    if [[ "$probe" == true ]]; then
        projects+=(Tests/NativeAotValidationProbe/NativeAotValidationProbe.csproj)
    fi
    printf '%s\n' "${projects[@]}" > "$results/library-projects.txt"
    report "Expected implementation assemblies: ${#projects[@]}"
    if [[ ! -f "$managed/System.Private.CoreLib.dll" ]]; then
        report "ERROR: managed runtime implementation assemblies missing"
        failed=1
    elif run_logged "$results/ilverify-install.log" dotnet tool install dotnet-ilverify \
            --version "$verifier_version" --tool-path "$work/tools"; then
        checked=0
        for library in "${projects[@]}"; do
            name=$(basename "$library" .csproj)
            assembly="$managed/$name.dll"
            if [[ ! -f "$assembly" ]]; then
                report "ERROR: expected implementation assembly missing: $name.dll"
                failed=1
                continue
            fi
            checked=$((checked + 1))
            # Pass the glob literally: ILVerify expands reference patterns itself.
            if run_logged "$results/ilverify-$name.log" "$work/tools/ilverify" "$assembly" \
                    --system-module System.Private.CoreLib --reference "$managed/*.dll"; then
                report "ILVerify $name: passed"
            else
                report "ILVerify $name: findings or tool failure (see log)"
                failed=1
            fi
        done
        report "ILVerify attempted: $checked / ${#projects[@]}"
    else
        report "ERROR: ILVerify installation failed"
        failed=1
    fi
else
    report "ERROR: managed publish failed; ILVerify not run"
    failed=1
fi

# Always attempt AOT even if the managed verification found problems.
# Keep warnings visible, and let resilient ILC continue collecting diagnostics.
if run_logged "$results/native-publish.log" dotnet publish "$project" "${common[@]}" \
        -p:WholeLibraryNativeAot=true -o "$native"; then
    if run_logged "$results/native-run.log" "$native/NativeAotValidation"; then
        report "NativeAOT publish and executable launch: passed"
    else
        report "ERROR: native executable launch failed"
        failed=1
    fi
else
    report "ERROR: NativeAOT publish failed"
    failed=1
fi

# ILC can emit unnumbered diagnostics and still exit successfully.
# No warning suppression or baseline allowlist is applied.
if grep -Ei 'warning[[:space:]]+IL[0-9]{4}|will always throw because|invalid IL or CLR metadata' \
        "$results/native-publish.log" > "$results/native-findings.log"; then
    report "NativeAOT diagnostic lines: $(wc -l < "$results/native-findings.log") (see native-findings.log)"
    failed=1
else
    status=$?
    if [[ $status -ne 1 ]]; then
        report "ERROR: NativeAOT diagnostic extraction failed"
        failed=1
    fi
fi

if [[ "$probe" == true ]]; then
    if grep -Ei 'NativeAotValidationProbe.*PrintMembers.*will always throw|will always throw.*NativeAotValidationProbe.*PrintMembers' \
            "$results/native-findings.log"; then
        report "Negative control: ILC diagnosed the uncalled probe PrintMembers"
    else
        report "Negative control: expected ILC finding not observed (check compiler version, coverage and logs)"
        failed=1
    fi
fi

report "Overall exit status: $failed"
exit "$failed"
