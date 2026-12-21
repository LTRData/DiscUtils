#!/usr/bin/env bash
# Run independently of the functional test suite; preserve all diagnostics.
set -euo pipefail

if [[ $# -lt 3 || $# -gt 4 ]]; then
    echo "Usage: bash tools/Invoke-IlValidation.sh <net10.0|net11.0> <linux-x64|linux-arm64> <new-results-directory> [--native-aot|--ilverify|--ilverify-baseline|--ilverify-generate-baseline|--probe]" >&2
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
mode=both
if [[ $# -eq 4 ]]; then
    case "$4" in
        --native-aot) mode=native-aot ;;
        --ilverify) mode=ilverify ;;
        --ilverify-baseline) mode=baseline ;;
        --ilverify-generate-baseline) mode=generate ;;
        --probe) mode=probe ;;
        *) echo "Unknown option: $4" >&2; exit 2 ;;
    esac
fi
probe=false
if [[ "$mode" == probe ]]; then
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

revision=$(git rev-parse HEAD)
report "Revision: $revision"
report "Framework: $framework; RID: $rid; ILVerify: $verifier_version; mode: $mode; probe: $probe"
run_logged "$results/dotnet-info.log" dotnet --info
common=(-c Release -f "$framework" -r "$rid" --self-contained true
        -p:GeneratePackageOnBuild=false -p:IncludeInvalidIlProbe="$probe"
        -p:PublishSingleFile=false --nologo)

# Record the same project set used by the publish harness. The historical
# probe is deliberately isolated from all ordinary library publications.
shopt -s nullglob
if [[ "$probe" == true ]]; then
    projects=(Tests/NativeAotValidationProbe/NativeAotValidationProbe.csproj)
else
    projects=(Library/*/*.csproj)
fi
if [[ ${#projects[@]} -eq 0 || ! -f "${projects[0]}" ]]; then
    report "ERROR: no validation projects discovered"
    exit 1
fi
printf '%s\n' "${projects[@]}" > "$results/library-projects.txt"
report "Expected implementation assemblies: ${#projects[@]}"

if [[ "$mode" != native-aot && "$mode" != probe ]]; then
    # Use a self-contained, untrimmed managed publish as the implementation assembly
    # and reference set. Reference assemblies cannot validate method bodies.
    if run_logged "$results/managed-publish.log" dotnet publish "$project" "${common[@]}" \
            -p:WholeLibraryNativeAot=false -p:PublishTrimmed=false -o "$managed"; then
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
                # ILVerify exits 2 for findings. Keep the actual status separate
                # from tee failures and validate it against the complete log below.
                statuses=(0 0)
                "$work/tools/ilverify" "$assembly" --system-module System.Private.CoreLib \
                    --reference "$managed/*.dll" 2>&1 | tee "$results/ilverify-$name.log" \
                    || statuses=("${PIPESTATUS[@]}")
                printf '%s\n' "${statuses[0]}" > "$results/ilverify-$name.exit"
                if [[ ${statuses[1]} != 0 ]]; then
                    report "ERROR: could not record verifier output for $name"
                    failed=1
                elif [[ ${statuses[0]} == 0 ]]; then
                    report "ILVerify $name: passed"
                elif [[ ${statuses[0]} == 2 && ( "$mode" == baseline || "$mode" == generate ) ]]; then
                    report "ILVerify $name: findings pending validation"
                else
                    report "ILVerify $name: findings or tool failure (see log)"
                    failed=1
                fi
            done
            report "ILVerify attempted: $checked / ${#projects[@]}"
            if [[ "$mode" == baseline || "$mode" == generate ]]; then
                sdk=$(dotnet --version)
                baseline="Tests/NativeAotValidation/Baselines/$framework-$rid.json"
                if [[ $failed == 0 ]]; then
                    dotnet run --project tools/Compare-IlVerifyDiagnostics -c Release -- \
                        "$mode" "$results" "$managed" "$framework" "$rid" "$verifier_version" \
                        "$sdk" "$revision" "$baseline" 2>&1 | tee -a "$summary" || failed=1
                fi
            fi
        else
            report "ERROR: ILVerify installation failed"
            failed=1
        fi
    else
        report "ERROR: managed publish failed; ILVerify not run"
        failed=1
    fi
fi

if [[ "$mode" == both || "$mode" == native-aot || "$mode" == probe ]]; then
    # Attempt AOT independently of any managed verification findings.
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
        if [[ "$probe" == true ]] && grep -Eq 'error CS9404:' "$results/native-publish.log"; then
            report "Historical probe rejected by Roslyn (CS9404); reassess compiler eligibility. ILC coverage was not exercised."
        fi
        failed=1
    fi

    # ILC can emit unnumbered diagnostics and still exit successfully.
    # No warning suppression or baseline allowlist is applied.
    if grep -Ei 'warning[[:space:]]+IL[0-9]{4}|will always throw because|invalid IL or CLR metadata' \
            "$results/native-publish.log" > "$results/native-findings.log"; then
        report "NativeAOT diagnostic lines: $(wc -l < "$results/native-findings.log") (see native-findings.log)"
        if [[ "$probe" != true ]]; then
            failed=1
        fi
    else
        status=$?
        if [[ $status -ne 1 ]]; then
            report "ERROR: NativeAOT diagnostic extraction failed"
            failed=1
        fi
    fi

    if [[ "$probe" == true ]]; then
        probe_pattern='NativeAotValidationProbe.*PrintMembers.*will always throw|will always throw.*NativeAotValidationProbe.*PrintMembers'
        if grep -Ei "$probe_pattern" "$results/native-findings.log"; then
            report "Negative control: ILC diagnosed the uncalled probe PrintMembers"
            # Only the deliberate probe diagnostic is expected. Other findings
            # and publication/launch failures still fail this isolated check.
            if grep -Eiv "$probe_pattern" "$results/native-findings.log"; then
                report "ERROR: unexpected NativeAOT findings in the probe"
                failed=1
            else
                status=$?
                if [[ $status -ne 1 ]]; then
                    report "ERROR: probe diagnostic comparison failed"
                    failed=1
                fi
            fi
        else
            report "Negative control: expected ILC finding not observed (check compiler version, coverage and logs)"
            failed=1
        fi
    fi
fi

report "Overall exit status: $failed"
exit "$failed"
