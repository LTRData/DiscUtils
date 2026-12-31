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

## DiscUtilsFs mount utility

[DiscUtilsFs](Utilities/DiscUtilsFs/README.md) builds as part of the solution with the in-tree mounting adapters. Its explicit targets are net11.0, net10.0, netstandard2.1 (compile only) and net48. The executable is unsigned and excluded from NuGet packaging. From the repository root:

```sh
dotnet msbuild Utilities/DiscUtilsFs/DiscUtilsFs.csproj -p:Configuration=Release -getProperty:TargetFrameworks,SignAssembly,GeneratePackageOnBuild,IsPackable
dotnet publish Utilities/DiscUtilsFs/DiscUtilsFs.csproj -c Release -f net11.0 -o ./publish/DiscUtilsFs
dotnet test Tests/LibraryTests/LibraryTests.csproj -c Release -f net11.0 --filter FullyQualifiedName~DiscUtilsFsTest
```

Repeat the managed tests for net10.0 and Windows net48. The Release build also supports the native opt-in tests below. On Linux and FreeBSD, `bash Tests/MountFuseTests/live-discutilsfs.sh net11.0` checks the actual CLI's help/version and failed mount; set `DISCUTILS_LIVE_FUSE=1` for foreground read-only and writable image mounts with disposable backing data. On Windows, use an unused drive letter and disposable images to check Dokan, Ctrl+C, read-only and direct-write behavior, NTFS streams and `-n`.

## Tests

After the solution build and package check, CI runs each project against its own assembly. Most projects share `Tests/Release/<framework>/`. The two registration plugin projects supply test dependencies. `NativeAotSmoke` and `ExFat.Generator` are executables built by the solution.

| Project | Windows | Linux and macOS |
| --- | --- | --- |
| LibraryTests, RegistrationTests | net46, net48, net10.0, net11.0 | net10.0, net11.0 |
| CorpusTests and CorpusTests.Ext4 (dataset-independent tests) | net10.0, net11.0 | net10.0, net11.0 |
| SourceGeneratorTests | net11.0 | net11.0 |
| MountFuseTests | Build only | net10.0, net11.0 on Linux. Build only on macOS. |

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
harness. Both retain raw logs and fail on tool errors. NativeAOT fails on
findings. ILVerify CI fails on new or increased findings against the reviewed
linux-x64 inventories in `Tests/NativeAotValidation/Baselines`. Local
`--ilverify` remains strict. See #123 for ILVerify classification. Do not
suppress diagnostics merely to obtain a green check. A historical compiler
probe is isolated from ordinary publication. See the [validation harness
README](Tests/NativeAotValidation/README.md) for local commands, scope and
compiler-version considerations.

### External reference fixtures

Large independently generated storage fixtures are maintained separately in [LTRData/Test-Fixtures](https://github.com/LTRData/Test-Fixtures). For the existing NTFS fixture tests, point `DISCUTILS_DATASET` at the directory containing the provider folders (for example `/path/to/Test-Fixtures/dataset`). Check the current test resolver for additional supported forms and provider-specific options. Do not assume CI has this dataset.

The optional LVM2 image-pair tests use the separate `LVM-fixtures.md` fixture set. Set `DISCUTILS_LVM_FIXTURES` to the directory containing both `lvm-<layout>-1.raw` and `lvm-<layout>-2.raw` for each of `linear`, `raid0` and `raid1`. Run with `--filter FullyQualifiedName~LibraryTests.Lvm` to check discovery, ext4 labels, space counts against Linux `statfs` and the SHA-256 hashes of `payload.txt`. Without this variable, the synthetic mapping tests still run.

Keep reference images read-only; use disposable images for mutation and native checker workloads. Report fixture revision, manifest coverage, actual reference comparisons, missing or excluded images and optional native dependencies. Unconfigured optional fixtures may skip; a configured but invalid dataset or required listed file missing must not silently turn a failed qualification into a pass. Compare portable manifest keys independently of host path separators while keeping original filesystem paths for I/O.

### Corpus sets

`Tests/CorpusTests.Btrfs`, `.ExFat`, `.Ext4`, `.Fat`, `.Iso9660`, `.Lvm`, `.Partitions`, `.SquashFs`, `.Udf` and `.Xfs` read a set of small images each, made with Linux, and compare every object with what Linux shows. [Tests/CorpusTests](Tests/CorpusTests) has the shared part and its self-tests. Regular build CI has no sets: it runs the shared self-tests and the dataset-independent Ext4 tests. The corpus cases in the Ext4 project are explicitly skipped without a set. The other format projects are built in CI and run separately during dataset qualification. They need modern .NET, so they say nothing about net46 and net48.

The sets come from [DiscUtils/Test-Fixtures](https://github.com/DiscUtils/Test-Fixtures): the manifests are in Git, and the listings and images are release files. In a checkout, `python tools/corpus/common/fetch.py squashfs` downloads those of one format beside its manifests. Its `docs/using-the-sets.md` says what a reader has to do with a fixture, and `Guide.cs` follows it.

| Variable | Meaning |
| --- | --- |
| `DISCUTILS_DATASET` | A checkout of Test-Fixtures that has the sets in `images/<format>`. |
| `DISCUTILS_CORPUS` | A folder with a subfolder for each format. It goes before `DISCUTILS_DATASET`. |
| `DISCUTILS_CORPUS_<FORMAT>` | The folder with one format's manifests, for example `DISCUTILS_CORPUS_EXT4`. It goes before both. |
| `DISCUTILS_CORPUS_<FORMAT>_IMAGES` | The folder with the listings and images, when they are not beside the manifests. |
| `DISCUTILS_CORPUS_ONLY` | Only these fixtures, separated by `;`. Unknown, duplicate or blank selections are errors. |
| `DISCUTILS_CORPUS_<FORMAT>_ONLY` | Select fixtures for one format, overriding the global selection. A format with this setting must have a dataset. |
| `DISCUTILS_CORPUS_<FORMAT>_REQUIRED` | `1`: fail when this format is absent instead of skipping and disallow writing the known-failure baseline. Use for qualification. |
| `DISCUTILS_CORPUS_COMPARISON` | `1`: explicit report-only comparison, never writes the project baseline; requires a pinned inventory, isolated worker and a fresh report folder. |
| `DISCUTILS_CORPUS_<FORMAT>_INVENTORY` / `_INVENTORY_SHA256` | JSONL inventory and its SHA-256 digest. Each row pins the format, fixture name, raw manifest SHA-256 and ordered case IDs. |
| `DISCUTILS_CORPUS_PARALLEL` | How many fixtures are read at a time. The default is half the processors. |
| `DISCUTILS_CORPUS_DIAGNOSTICS` | Set to `1` with `DISCUTILS_CORPUS_REPORT` for the optional [diagnostic report](#corpus-diagnostics). |
| `DISCUTILS_CORPUS_REPORT` | A folder for the report. `<format>/<framework>` in it gets `summary.md`, `results.tsv` with each case, and `differences/`. |
| `DISCUTILS_CORPUS_BASELINE` | `write`: write `known-failures.tsv` from this run instead of comparing with it. Not permitted for required qualification runs. |
| `DISCUTILS_CORPUS_INPROCESS` | `1`: read in the test process, for a debugger. A hang or crash then ends the run. |

```sh
dotnet test Tests/CorpusTests.SquashFs/CorpusTests.SquashFs.csproj -c Release -f net10.0
```

A test is a fixture. It is read in a child process, so a reader that hangs, crashes or takes too much memory costs one object and is named. Leave out `--blame-hang-timeout`: a shorter time than the whole set takes can end the run while its tests still go on. The largest ext4 fixture takes several minutes, and about 20 GB of memory in the test process. The cases that DiscUtils does not pass yet are in the project's `known-failures.tsv`. A test fails when a case is worse than the list says, fails in another way, or is right now. A change that fixes cases therefore updates the list: run the set with `DISCUTILS_CORPUS_BASELINE=write`, and review the diff of the file. The lists are those on Windows, where a name with a backslash reads differently than elsewhere: other systems can show a few more differences, and cannot write the list. Write it with one framework (`-f`). With a fixture selection only the lines of those fixtures change. For qualification, set the format's required flag (e.g. `DISCUTILS_CORPUS_EXT4_REQUIRED=1`), leave `DISCUTILS_CORPUS_BASELINE` unset, verify the pinned fixture inventory, and give each run a distinct report directory. A missing dataset then fails instead of producing skipped tests.

### Comparative Ext4 qualification

The draft Ext4 qualification PR has two separate CI comparisons: the deliberately small three-fixture smoke set and an 18-fixture representative set. The script `Tests/CorpusTests/Invoke-Ext4Comparison.ps1` uses temporary Git worktrees and the fixture checkout's existing fetcher, and checks the exact catalog revision and selected manifest blobs before fetching assets. It runs:

* A: base reader with the pinned PR #144 Ext4 adapter and the reconciled shared framework.
* B: candidate reader with the identical reference adapter and shared framework.
* E: candidate reader with its native Ext4 adapter and that shared framework.

A/B isolate reader changes, whereas E has different observable capabilities and must be reviewed independently. Each cell requires the exact selected fixture and case roster, both reference-validation facts, successful test execution, matching inventory and asset hashes, and complete matching report identity. `reader-changes.tsv` lists changed A/B verdict/kind/answer rows; `reader-field-changes.tsv` separately lists added and removed exact field-difference rows; per-cell `results.tsv`, complete differences, identity and completion records remain available. No baseline is updated. A green report-only job means evidence collection completed; wrong, untested and incomplete observations still require review. The CI smoke roster is not the full qualification inventory.

For other report-only runs, supply a separately reviewed inventory with uppercase manifest SHA-256 and cases in manifest order, sorted by fixture name ordinally; supply its SHA-256 independently. Set the format required flag, comparison mode, and a fresh report folder. The runner checks stored and decoded asset lengths and hashes, rejects ambiguous asset resolution, and rechecks input identities at completion. Do not equate complete evidence collection with a passing corpus or a release authorization.

### Full Ext4 corpus qualification

The draft Ext qualification PR also has an explicitly scoped full-catalog workflow. It pins the contributor fixture commit, enumerates **all 593 tracked manifests** using Git (never from downloaded assets), checks each manifest against its Git blob, and partitions the roster deterministically into 20 disjoint batches with at most six simultaneous CI runners. The largest reference listings are spread across batches and each process uses two fixture workers. Each batch executes the same A/B/E comparisons described above. Large or unavailable inputs are not silently excluded.

`New-Ext4QualificationPlan.ps1` writes the complete inventory and batch allocation before downloading payloads. `Collect-Ext4Qualification.ps1` reconciles all batch inventories, exact source identities, completion records and result hashes against that inventory, verifies declared-case coverage (with synthetic verdicts counted separately), and preserves the combined A/B case and distinct field-difference deltas. Missing, duplicate or incomplete evidence fails the collection. Corpus reports are report-only; neither a successful batch nor a complete aggregate approves its verdicts or publishes a baseline. Review the full per-batch diagnostics, especially hangs, timeouts, untested cases and differences, before accepting the reader. A resource-constrained batch must be repeated on a suitable host with the same pinned inputs; do not reduce the roster to obtain a green job.

### Non-Ext shared-framework parity (draft PR #154)

The separate parity workflow uses the pinned catalog revisions for FAT, SquashFS, XFS, LVM, UDF, exFAT, Btrfs, ISO 9660 and partition tables. It selects a fresh three-fixture cohort per format from tracked manifests (smallest all-valid, smallest adverse, then a distinct smallest fixture with declared cases), writes the exact roster and manifest hashes before fetching, and runs the same candidate reader and format projects against the original #144 shared framework and the reconciled shared framework. This is representative parity, not a reconstruction of the earlier 23-fixture selection or full coverage of these formats.

The original observer predates report-only mode, so it may fail a fixture against its tracked known-failure list; the artifact must still contain the exact executed roster, successful reference-validation facts and complete declared-case reports. The reconciled cell must complete its report-only run with matching pinned identities. The job compares exact verdict and field-difference rows, fails on unexplained differences or possible truncation, and preserves both reports and TRX evidence without publishing a baseline.

### Corpus diagnostics

Use a fresh report folder for each run. With both report variables set, the runner writes `diagnostics.jsonl` beside the usual files. This is supplementary evidence. Verdicts and baseline comparison use the same rules in both modes.

* **run** gives schema version 1, run identifier, format, runtime, selection scope and execution mode.
* **fixture** records each selected name once in ordinal order, including unmatched requests, missing files, cancelled work and failures. Check the stage, answer availability, reader opening, effective opening after format policy, completion, gaps, rows and distinct visible paths separately. A completed answer may include skips. An effective refusal can also arise from an empty volume list.
* **attempt** preserves each pass in order. `Starts` counts intact operation markers. The last marker is the last operation announced. A retry skips the operation and path from each earlier terminating event. An interrupted attempt can lack totals, even with usable rows. A done marker and the process exit are recorded independently. Debugger mode has no child exit.
* **case** retains the comparison branch, verdict, kinds, coverage reasons and baseline change. A strict or lenient answer names the branch used for comparison. Either can yield a wrong verdict. A dash identifies an unassigned row.
* **end** reconciles selection, states, attempts, cases and complete answers and indicates whether this run wrote the regular reports. Require matching run identifiers and a footer before using a report. A started run invalidates its old companion and publishes a replacement after closing the temporary file, even when every reader task faults. Discovery failure before startup or process termination may leave no current report.

Worker totals count operation calls, returns, exceptions, skips and explicit failures. Counts of hints, alternate hole sets and hole probes describe the observation procedure. They cannot establish field equality, filesystem recovery or complete verification of sparse data. The report retains up to eight sampled operations per fixture with at most 16 KiB of encoded examples. Check omission counts and truncation flags before interpreting paths or messages. Treat these reports as local diagnostic data since they can contain filenames and exception text.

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

### MountFuse verification

Run `dotnet test Tests/MountFuseTests -c Release` on Linux or FreeBSD for callback and disposable image tests. This project uses its own `bin/Release/<framework>` directory. The managed tests require no mount permissions. The CI runner includes these tests on supported hosts.

Run `bash Tests/MountFuseTests/mount-guard-tests.sh` to check cleanup against simulated Linux and FreeBSD mount tables without mounting anything. The live script requires an exact FUSE source name, a unique unchanged record, a running child and matching fixture bytes before unmounting. If the platform omits the source name, cleanup refuses to unmount.

After building, `bash Tests/MountFuseTests/live.sh net10.0` checks native mount failure handling. It requires a loadable libfuse3 and the timeout utility. Set `DISCUTILS_LIVE_FUSE=1` to also run foreground mount cycles with disposable FAT and NTFS volumes and the test-only rename provider. These checks require a C compiler, /dev/fuse, mount permissions and fusermount3 on Linux or umount on FreeBSD. Use a private local TMPDIR permitted by the host mount policy, such as a directory under `$XDG_RUNTIME_DIR` on Linux. Inspect any retained mount point reported by the script before cleanup.

The NTFS tests seed hard links directly in the image because the adapter does not implement `link(2)`. They check stream enumeration, data shared across names, link counts, alternate stream creation and deletion, and rejected mutations while a stream is open. The host reopens the writable image to compare file IDs and contents. A separate read-only mount checks rejected changes and byte-for-byte image preservation. FUSE can deliver release after close returns. The client allows up to 50 retries at 10 ms intervals for a transient `EBUSY` on a subsequent open or unlink. Conflict checks while the descriptor remains open must return `EBUSY` immediately.
