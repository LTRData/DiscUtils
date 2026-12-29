# Building and testing DiscUtils

## Prerequisites

Use Git (including Git LFS when applicable), the .NET 10 and 11 SDKs, and PowerShell 7 for the package README check. CI uses Windows 2025 x64, Ubuntu 24.04 x64 and macOS 15 ARM64. See the [Windows/Linux workflow](.github/workflows/build-test.yml) and [macOS workflow](.github/workflows/build-test-macos.yml). The shared [library properties](Library/Directory.Build.props) target .NET Framework 4.6/4.8, .NET Standard 2.0/2.1 and .NET 8–11; individual projects may override these. Legacy runtime tests require an appropriate host/runtime. Native codec dependencies and optional mount integrations have additional platform requirements.

From the repository root:

```sh
git fetch --tags
dotnet restore DiscUtils.slnx
dotnet build DiscUtils.slnx -c Release --no-restore
pwsh -File tools/Verify-PackageReadmes.ps1
```

## Tests

After the solution build and package check, CI runs each project against its own assembly in `Tests/Release/<framework>/`. The two registration plugin projects supply test dependencies. `NativeAotSmoke` and `ExFat.Generator` are executables built by the solution.

| Project | Windows | Linux and macOS |
| --- | --- | --- |
| LibraryTests, RegistrationTests | net46, net48, net10.0, net11.0 | net10.0, net11.0 |
| CorpusTests (its self-tests) | net10.0, net11.0 | net10.0, net11.0 |
| SourceGeneratorTests | net11.0 | net11.0 |

To reproduce a CI framework group after the Release build, use a fresh results directory, for example `pwsh -File tools/Invoke-CiTests.ps1 -Framework net10.0 -ResultsDirectory ./TestResults/local-run`. To verify its summary after running **all** frameworks for the host, pass `-Summary` with the same directory. For portable targeted verification:

```sh
dotnet test Tests/LibraryTests/LibraryTests.csproj -c Release -f net10.0
dotnet test Tests/RegistrationTests/RegistrationTests.csproj -c Release -f net10.0
dotnet test DiscUtils.slnx -c Release -f net11.0
```

Use a test filter for focused regression work and then run affected broader suites. Exercise equivalent sync/async and other affected implementation paths, including relevant boundary and repeated-state cases; record the actual cases executed and any negative-control results. See [test design](IMPLEMENTATION_GUIDELINES.md#82-test-dimensions-and-state-transitions) and [protocol test guidelines](docs/protocol-implementation-guidelines.md#5-deterministic-protocol-tests). See the workflow for hang diagnostics. Source generator, registration and native AOT behavior require separate attention when changing discovery; see [native AOT format registration](docs/native-aot-format-registration.md). For storage changes, use disposable images and independent fixtures; see [implementation guidelines](IMPLEMENTATION_GUIDELINES.md) and format-specific notes in [docs](docs/).

### GitHub Actions

Both workflows validate PR updates and pushes to `LTRData.DiscUtils-initial`. Use a draft PR for automatic development-branch CI. Validate iteratively on your machine, then push related commits together. A newer revision cancels unfinished validation for the same PR or default branch. Each manual run has its own concurrency group. The tag-triggered package workflow has separate triggers.

Framework steps run sequentially on each runner. Expand the project groups in the failed step or open the job summary for counts and durations. After a successful build, remaining groups and artifact uploads run even when an earlier project fails. Cancellation stops further work. Restore, build and each framework group have 15, 20 and 15 minutes respectively. VSTest allows 300 seconds for testhost connection and requests a mini dump after a five-minute hang. Dump availability depends on the collector, host and remaining job time. Modern runtimes support managed hang collection. On Windows the VSTest collector has a native minidump path for desktop testhosts. [VSTest options](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-test-vstest) · [Collector implementation](https://github.com/microsoft/vstest/blob/main/src/Microsoft.TestPlatform.Extensions.BlameDataCollector/HangDumperFactory.cs)

Download `test-results-<OS>-<arch>-<run>-<attempt>` for per-project TRX files (seven days). The diagnostic upload selects VSTest’s collector output and omits the TRX logger’s duplicate `In/` attachment copies. Available sequences, dumps and diagnostic logs are in `test-diagnostics-…` (two days). Manual dispatch can enable detailed VSTest logs. Use public test data only. Logs and memory dumps can contain paths, arguments and test data and are available to repository readers.

Check runner assignment and step timestamps before retrying. A macOS job with no runner and no executed steps provides no test result. Retry only the affected job, at most twice more on the same revision for a confirmed provisioning failure, then report the run URL and remaining gap. Investigate test assertions and testhost failures using the TRX, step log and available diagnostics before retrying.

In **Actions → CI macOS → Run workflow**, select a standard ARM64 (`macos-15`, `macos-26`) or Intel (`macos-15-intel`, `macos-26-intel`) image. Automatic jobs use `macos-15`. Treat each architecture as separate evidence. Manual dispatch becomes available once the workflow definition exists on the default branch.

### Whole-library NativeAOT and ILVerify validation

The independent [NativeAOT workflow](.github/workflows/native-aot-validation.yml)
roots all library projects and publishes a minimal application on net10.0 and
net11.0. It runs on PRs, default-branch pushes, weekly and on demand. The
[ILVerify workflow](.github/workflows/il-validation.yml) separately verifies
untrimmed implementation assemblies weekly, on demand and for changes to the
harness. Both preserve diagnostic logs and fail on findings or tool errors;
neither is a required merge check initially. The known iSCSI trimming
warnings are tracked in #121 and ILVerify classification in #123. Do not
suppress diagnostics merely to obtain a green check. A historical compiler
probe is isolated from ordinary publication. See the [validation harness
README](Tests/NativeAotValidation/README.md) for local commands, scope and
compiler-version considerations.

### External reference fixtures

Large independently generated storage fixtures are maintained separately in [LTRData/Test-Fixtures](https://github.com/LTRData/Test-Fixtures). For the existing NTFS fixture tests, point `DISCUTILS_DATASET` at the directory containing the provider folders (for example `/path/to/Test-Fixtures/dataset`). Check the current test resolver for additional supported forms and provider-specific options. Do not assume CI has this dataset.

The optional LVM2 image-pair tests use the separate `LVM-fixtures.md` fixture set. Set `DISCUTILS_LVM_FIXTURES` to the directory containing both `lvm-<layout>-1.raw` and `lvm-<layout>-2.raw` for each of `linear`, `raid0` and `raid1`. Run with `--filter FullyQualifiedName~LibraryTests.Lvm` to check discovery, ext4 labels, space counts against Linux `statfs` and the SHA-256 hashes of `payload.txt`. Without this variable, the synthetic mapping tests still run.

Keep reference images read-only; use disposable images for mutation and native checker workloads. Report fixture revision, manifest coverage, actual reference comparisons, missing or excluded images and optional native dependencies. Unconfigured optional fixtures may skip; a configured but invalid dataset or required listed file missing must not silently turn a failed qualification into a pass. Compare portable manifest keys independently of host path separators while keeping original filesystem paths for I/O.

### Corpus sets

`Tests/CorpusTests.Ext4`, `.Fat`, `.Lvm`, `.SquashFs`, `.Udf` and `.Xfs` read a set of small images each, made with Linux, and compare every object with what Linux shows. [Tests/CorpusTests](Tests/CorpusTests) has the shared part and its self-tests. CI has no sets: it runs the self-tests, and the format projects are skipped without a set. They need modern .NET, so they say nothing about net46 and net48.

The sets come from [DiscUtils/Test-Fixtures](https://github.com/DiscUtils/Test-Fixtures): the manifests are in Git, and the listings and images are release files. In a checkout, `python tools/corpus/common/fetch.py squashfs` downloads those of one format beside its manifests. Its `docs/using-the-sets.md` says what a reader has to do with a fixture, and `Guide.cs` follows it.

| Variable | Meaning |
| --- | --- |
| `DISCUTILS_DATASET` | A checkout of Test-Fixtures that has the sets in `images/<format>`. |
| `DISCUTILS_CORPUS` | A folder with a subfolder for each format. It goes before `DISCUTILS_DATASET`. |
| `DISCUTILS_CORPUS_<FORMAT>` | The folder with one format's manifests, for example `DISCUTILS_CORPUS_EXT4`. It goes before both. |
| `DISCUTILS_CORPUS_<FORMAT>_IMAGES` | The folder with the listings and images, when they are not beside the manifests. |
| `DISCUTILS_CORPUS_ONLY` | Select an exact subset of fixtures in each configured format, separated by `;`. |
| `DISCUTILS_CORPUS_PARALLEL` | How many fixtures are read at a time. The default is half the processors. |
| `DISCUTILS_CORPUS_REPORT` | A folder for the report. `<format>/<framework>/<run-id>` in it gets `summary.md`, `results.tsv` with each case, and `differences/`. |
| `DISCUTILS_CORPUS_DIAGNOSTICS` | Set to `1` with a report folder for an optional operation and coverage companion. Leave unset for candidate generation. |
| `DISCUTILS_CORPUS_BASELINE` | Leave unset. Tests never publish baselines. Use the separate candidate and promotion workflow below. |
| `DISCUTILS_CORPUS_<FORMAT>_REQUIRED` | Set to 1 to fail if this format has no dataset. |
| `DISCUTILS_CORPUS_<FORMAT>_ONLY` | A format-specific selection takes precedence over the global selection and requires the format. |
| `DISCUTILS_CORPUS_<FORMAT>_INVENTORY` | A reviewed coverage.jsonl for one isolated, unfiltered qualification. Set by the script below. |
| `DISCUTILS_CORPUS_INPROCESS` | `1`: read in the test process, for a debugger. A hang or crash then ends the run. |

```sh
dotnet test Tests/CorpusTests.SquashFs/CorpusTests.SquashFs.csproj -c Release -f net10.0
```

A test is a fixture. It is read in a child process, so a reader that hangs, crashes or takes too much memory costs one object and is named. Leave out `--blame-hang-timeout`: a shorter time than the whole set takes can end the run while its tests still go on. The largest ext4 fixture takes several minutes, and about 20 GB of memory in the test process. The cases that DiscUtils does not pass yet are in the project's `known-failures.tsv`. A test fails when a case is worse than the list says, fails in another way, or is right now. The lists describe Windows behaviour. Other hosts can differ, for example on backslashes in names.

Unconfigured formats skip in ordinary CI. To exercise one format use its own folder or mark it required. Every requested name must match once. Empty tokens, duplicates and missing files fail even when running only the theory. Matching known hangs and crashes may pass regression comparison with incomplete execution. In-process debugging and filtered runs never qualify.

Use a report directory to retain evidence. Each GUID directory is exclusive. A started.json without completion.json means interruption or unknown status. Read the completion record for selection errors, per-fixture states, attempts, cases and comparison deltas. The adjacent known-failures.tsv is a report-only projection. Runs with incomplete execution or unverified identity retain all prior failures, including changed or unselected rows. See the individual comparison deltas for current observations. Retention does not certify reproduction. Do not copy it over the project baseline. Only the separate Windows promotion command can publish a reviewed candidate.

An expected refusal or operation failure describes observable behaviour. Even a data exception or I/O error cannot prove that a particular check ran. Unsupported operations and uncertain causes remain visible while the guide compares the observed behaviour. Explicit adapter errors have their own category. Clear programming faults, unsolicited cancellation, resource or dependency failures, known backing failures and framework faults invalidate the evidence. Inspect completion.json for worker and parent faults, per-attempt category counts and examples. An interrupted attempt can report only the examples delivered before termination. The worker retains up to three examples per category and limits their messages to 512 characters.

Verdicts from invalid observations in results.tsv are diagnostic only. They cannot establish agreement or replace prior entries in the proposed list, even after a successful retry. Use matched worker and parent framework versions. The internal worker protocol now carries failure evidence separately from guide events.

Review coverage.jsonl against the intended complete fixture generation and allowed exclusions before pinning it independently. Each line identifies one fixture by name and manifest SHA-256, with its ordered case IDs, open state, gap declarations, hidden and blocked counts, case exclusions and untested cases. Verify the actual assets separately against their manifests. Without an approved inventory coverage remains unverified. A changed inventory warrants review even if the failure list still agrees.

For explicit qualification set the dataset and run one built format project per invocation with PowerShell 7. Use a reviewed inventory outside the fresh output and leave filters, debug mode and baseline-writing mode unset.

    pwsh -File Tests/CorpusTests/Invoke-CorpusQualification.ps1 -Assembly Tests/Release/net10.0/CorpusTests.Ext4.dll -Inventory /path/to/approved/coverage.jsonl -Reports /path/to/reports

Keep a reviewed, read-only coverage.jsonl outside the reports. Review its format, complete ordinal fixture roster, manifest SHA-256 values, ordered case occurrences, gaps and exclusions against an independently approved dataset and reference run. Never approve a roster merely because the same run produced it. Additions, removals, renames, repacked manifests and expectation or coverage changes need explicit review. Optionally supply DISCUTILS_CORPUS_REVISION as a provenance label. The manifest hashes are authoritative.

Qualification requires a stable read-only dataset throughout execution. Use one unambiguous copy of each selected first view and image in the configured folders. Each needs logical bytes and sha256 in the manifest. A .zst also needs published bytes and sha256. Preflight checks the roster and hashes each distinct selected asset, including decoded bytes. Final reconciliation checks resolution and stored bytes again before reusing that verification. Keep inputs immutable even between checks. Ordinary development runs avoid these scans. identity.json records the host, assembly identities, budgets, policy and prior baseline SHA-256. Qualification also records the inventory SHA-256 and a corpus digest over ordered fixture identities including raw manifest hashes, cases and chosen view and image roles.

Run below the solution with an existing reviewed baseline. Missing files compare as empty only for development. A header-only list represents an explicit empty baseline. Use UTF-8, the exact four-column header and unique fixture/case pairs with wrong, hang or crash and nonempty comma-separated kinds. Stale keys block qualification. An untested or obscured failure cannot count as fixed. Prior terminations need separate review even on a clean retry. No automatic bootstrap or termination waiver is available.

The script assigns a fresh run ID and checks runner exit, completion identity, matching inventory, baseline agreement, both facts and each distinct passing fixture row in the TRX. Require successful script exit. Execution with reviewed exclusions still reports fully observed as false. Known terminations preclude qualification. Sharded reports may be compared externally as a disjoint union for analysis only.

### Inspect optional corpus diagnostics

Set `DISCUTILS_CORPUS_DIAGNOSTICS=1` and `DISCUTILS_CORPUS_REPORT` together. This works for a subset, a debugger run or a pinned qualification. An unconfigured format still skips. Candidate generation rejects diagnostics. The switch is off by default. It adds no reader calls and gives the worker no extra time. Reports can include paths, error messages and mount options. Keep them private.

Use `diagnostics.jsonl` in the same run directory as `completion.json`. Ignore partial files. Require a version 2 run row and an end row with the same RunId, matching fixture, attempt and case totals, ReportsWritten true and InvalidSummaries zero. The companion cannot authorize promotion or replace the ordinary reports, coverage inventory, TRX or runner receipt. A requested diagnostic failure can fail the test run independently of conformance.

* Version 2 uses the mandatory RunId and selected fixture states. This replaces version 1's separate Run and LegacyWritten flag. Join to completion.json for classified failures, events and baseline changes, including removals. Check the run's selection problems even if there are no fixture rows.
* Within each fixture, attempts and actual cases have separate one-based ordinals. Keep the fixture name with each case ID. The conditional dash row has no named expectation. Split denotes eligibility, Answer records the held alternative where applicable. Coverage flags may overlap. Reason is the existing primary explanation. Missing counts mean unavailable evidence.
* Attempt elapsed milliseconds use a monotonic clock from immediately before launch through process cleanup, or around the in-process read and transcript parsing for a debug pass. Debug has no child exit. Keep retries separate. Starts counts intact markers including one initial mount marker. The mount operation counters count actual opener calls, which can differ. A received summary can precede a crash. Check Stop and Done separately. An interrupted attempt may have unavailable totals.
* Returned includes calls reporting an explicit error. Skips never enter the reader. Samples retain operation and path at the decision site, with volume row zero and file rows starting at one. Up to eight clipped examples are kept across attempts with omissions counted. Worker detail is bounded to 16 KiB of samples and a 32,768-character summary payload. This limit applies after line framing. Hole samples describe content only.

### Review and promote a corpus baseline

Use the qualification command above with `-Candidate` and a private report root. Each run gets a new directory. Never set `DISCUTILS_CORPUS_CANDIDATE` yourself. The runner binds it to a fresh run ID. Ordinary qualification still requires baseline agreement. Candidate mode allows observed comparison changes while retaining all execution and inventory checks. An untested case, prior termination, unconfirmed removal, changed pin or incomplete run blocks generation. Existing reviewed gaps remain visible. A passing candidate run says nothing about baseline agreement or complete observation.

Inspect `completion.json` for the per-fixture Changes, execution and coverage, compare `candidate.tsv` against the prior list, and review the TRX, `identity.json` and pin. Only a successful runner reconciliation emits `runner.json`. Treat reports without that receipt as incomplete. Use a trusted runner and private, immutable evidence. The receipt binds the hashes of completion, identity and TRX. It is not a signature. Human approval must cover this exact receipt and both TSV hashes independently. Never automatically feed generated hashes back into a promotion job.

Run the same built adapter in the original checkout and runtime, with the original dataset variables. Use absolute paths and uppercase SHA-256 values from the reviewed evidence. This read-only command repeats the dataset preflight and checks the receipt and candidate.

    dotnet Tests/Release/net10.0/CorpusTests.Ext4.dll --check-baseline <runner.json> <approved-inventory> <prior-sha256> <candidate-sha256> <receipt-sha256>

After review, use `--promote-baseline` in place of `--check-baseline` with the same arguments on Windows. The destination is derived from the adapter project under the solution. Only an existing baseline on a local fixed NTFS volume is supported. Use a private checkout without redirection, links or concurrent editors. Hold the exclusive sibling lock through revalidation and replacement. No bootstrap, unchanged candidate, network share, copy fallback or acceptance of a stale baseline is supported.

The command flushes and checks a unique sibling, replaces the existing file and verifies both destination and unique prior backup. No power-loss durability guarantee. Before replacement, failures may leave an uncommitted .new file. On interruption or ambiguous errors, preserve the .new and .bak files, compare all available bytes against both approved digests and investigate before retrying or restoring anything. A reporting error after verified replacement does not undo the operation. Review the resulting local diff separately. There is no automatic commit.

### Baseline and hosted verification

For shared-library or large integration changes, record the baseline revision, preserve individual test outcomes and run affected modern and legacy targets. Verify all relevant target-framework builds; a modern build is not evidence that the desktop or .NET Standard targets compile. On Linux, suitable Mono-based execution may supplement desktop verification; record the actual runtime and selection, and do not claim Windows-native coverage from it. Compare published API metadata and representative precompiled consumers when changing shared APIs.

Distinguish product failures from runner acquisition, approval, testhost startup and dependency failures. A queued or unexecuted job is not a passing test. Inspect actual logs and failed assertions before retrying; do not weaken tests or change target declarations to obtain green CI. Preserve local working files and linked build outputs when redirecting build artifacts or cleaning intermediates.

### Cross-target consumer checks

When public or protected contracts vary by target, including conditional types, interface members and extension methods, check two independent cases. First compare the base and proposed assemblies for the same target using metadata and a caller compiled against the base. Also check that a consumer built for an older target works when a host selects another compatible asset of the **same package version**.

- Pick a representative pair for each affected difference, for example a `netstandard2.0` library in a `net11.0` application or a `net46` library in a `net48` application. Inspect the selected reference and runtime assets.
- Compile a small caller or external interface implementation once against the older target. Run that unchanged binary with the matching asset as a control and with the asset selected by the newer host. Verify the assembly actually loaded, type loading, member resolution and behavior, including dispatch where relevant.
- Separately compile representative source on affected targets to check overload resolution and extension ambiguity. Compare failures against the base under the same conditions. Record the targets, runtime, selected assets, results and any checks that could not be run.

### Compiler, analyzer and style verification

For code changes, inspect build output for affected library, utility and test projects on the relevant frameworks, not only test pass/fail summaries. Ensure compilation actually occurred; an incremental no-op build is not evidence that changed code is diagnostic-free. Compare baseline and changed builds under equivalent SDK, framework, configuration and analyzer settings when needed, recording diagnostic IDs, locations and causes rather than total counts alone. Fix newly introduced or newly exposed diagnostics attributable to the change (including consumers); report unavoidable residual warnings and pre-existing warnings separately. There is no requirement to clean unrelated historical diagnostics as part of a focused PR.

Follow [.editorconfig](.editorconfig) even for style rules configured as suggestions or silent. Review changed C# code for style and documentation; use a scoped editor/analyzer/formatter check where feasible, not an unrestricted solution-wide rewrite. A clean compiler log is not proof of style compliance or complete documentation: [Directory.Build.props](Directory.Build.props) currently enables XML documentation generation but suppresses CS1591 and CS0649. Preserve existing severity settings unless changing them is explicitly in scope. [LibraryTests.csproj](Tests/LibraryTests/LibraryTests.csproj) enables nullable analysis; verify test fixtures and helpers as well as production code. Do not disable nullable analysis or introduce suppressions merely to hide new warnings. See [code quality requirements](IMPLEMENTATION_GUIDELINES.md#code-style-documentation-and-diagnostic-hygiene).

## Outputs and packages

Build output paths and package generation are defined in the shared MSBuild props/targets, including `LocalNuGetPath` when configured. Release library builds generate packages with the LTRData.DiscUtils prefix. The [publish workflow](.github/workflows/publish-nuget.yml) is the authoritative automation entry point; building packages does not authorize publishing, signing policy changes or release tags.

Report the SDK, OS, configuration, target framework, exact commands and skipped tests. Compilation alone does not demonstrate format interoperability, crash durability or actual mounted behavior.
