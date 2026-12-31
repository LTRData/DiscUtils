# Whole-library IL validation

This diagnostic harness complements the existing [NativeAotSmoke](../NativeAotSmoke)
functional registration test. It is not a package, is not added to the normal
solution/test matrix, and makes no library-wide AOT compatibility claim.
Motivation: [DiscUtils #116](https://github.com/LTRData/DiscUtils/issues/116)
and [Roslyn #86722](https://github.com/dotnet/roslyn/issues/86722).

## Run locally

Use a Linux x64 or ARM64 host, .NET 10 and 11 SDKs/runtimes, Bash, clang and
zlib development headers (on Ubuntu: `sudo apt-get install clang zlib1g-dev`).
From the repository root, use a fresh results directory for each run:

```sh
bash tools/Invoke-IlValidation.sh net10.0 linux-x64 TestResults/il-net10
bash tools/Invoke-IlValidation.sh net11.0 linux-x64 TestResults/il-net11

# Independent checks (the default above runs both):
bash tools/Invoke-IlValidation.sh net10.0 linux-x64 TestResults/aot-net10 --native-aot
bash tools/Invoke-IlValidation.sh net11.0 linux-x64 TestResults/verify-net11 --ilverify
```

The current workflow uses the newest installed SDK for both target frameworks,
not two independent C# compiler versions. The target frameworks select the
runtime implementations and corresponding native toolchain. ILVerify versions
are explicitly pinned to the respective runtime major versions. A native host
matching the RID is required; change to linux-arm64 on ARM64.

The managed stage publishes without trimming, self-contained, to obtain real
method bodies and runtime/dependency references. It verifies every expected
library implementation DLL separately with ILVerify, using all published
managed DLLs as references and System.Private.CoreLib as the system module.
A missing library DLL or failed tool invocation is a failure, not a skip.

The native stage roots all projects under Library/*/*.csproj with
TrimmerRootAssembly and publishes NativeAOT. The minimal entry point does
not call the libraries. Project filenames currently match expected assembly
names; if that changes, update the project/root and script mapping together.
Neither reflection-only reachability, open generic instantiations, every
conditional implementation nor all platforms can be guaranteed by rooting.
ILVerify is complementary, and unverifiable unsafe code or verifier defects
are not necessarily invalid runtime IL.

In the default combined mode both stages run even if an earlier stage reports findings. Independent modes execute only the selected stage. Full output, a
project inventory, per-assembly verifier logs, native diagnostic excerpts and
a summary are preserved. The temporary published binaries and tool installation
are removed. The default and strict modes return nonzero for tool failures, verification findings,
native warnings with IL diagnostic IDs, and unnumbered ILC messages indicating
methods that will always throw or invalid IL/CLR metadata, even if publish
itself succeeds. Existing findings are intentionally not suppressed.

## ILVerify regression checks

Run the same comparison as CI from the repository root with the .NET 11 SDK
and both runtimes installed. Use fresh result directories.

```sh
bash tools/Invoke-IlValidation.sh net10.0 linux-x64 TestResults/check10 --ilverify-baseline
bash tools/Invoke-IlValidation.sh net11.0 linux-x64 TestResults/check11 --ilverify-baseline
```

The [reviewed inventories](Baselines) start at 89b69e53409fe1efaf1d9c53e27b8efa928257ff
with 392 and 431 findings respectively. See [#123](https://github.com/LTRData/DiscUtils/issues/123#issuecomment-7914018506)
for the additional CAB caller of the shared unmanaged helper. These inventories
describe observed output, without certifying the validity of any method.
The current inventories include the reviewed Ext/Core changes and the exact-base
FAT/VHDX signature migrations recorded below.

The comparator groups by assembly, diagnostic code, full method signature
(including generated names) and diagnostic detail. For BadTypeSpec it keeps
the token owner and drops the numeric row value. Each entry's offsets array
records every occurrence, including duplicates. Matching offsets cancel first.
The comparator pairs remaining offsets in sorted order for reporting only.
Excess current occurrences fail the check. Decreases and offset changes are
advisory. A replacement within the same identity and count can look like an
offset change, so review those changes too.

The schema, framework, RID and verifier version must match. SDK changes appear
in the summary. The check rejects missing baseline assemblies, missing files,
unexpected exit codes, unknown log formats and inconsistent verifier counts.
New assemblies are checked even when absent from the baseline. Use strict
mode on platforms without a reviewed baseline.

Keep the raw logs and exit codes. `diagnostics.json` contains the normalized
inventory. `new-diagnostics.json`, `resolved-diagnostics.json` and
`changed-offsets.json` describe the differences. See `summary.md` for the
comparison and `summary.txt` for the complete run status.

### Reviewing an update

Each successful parse writes `candidate-baseline.json` in the results directory,
even when new findings fail the comparison. To collect an inventory independently
of an existing baseline (for example after a verifier upgrade), run:

```sh
bash tools/Invoke-IlValidation.sh net11.0 linux-x64 TestResults/candidate11 --ilverify-generate-baseline
diff -u Tests/NativeAotValidation/Baselines/net11.0-linux-x64.json TestResults/candidate11/candidate-baseline.json
```

Generate from a clean, identified source revision. Review the diff, including
resolved findings, before manually replacing a baseline in a PR. Remove
resolved entries so a recurrence will fail. Explain any accepted increases
and link the investigation. For verifier updates, compare both versions on
the same source and investigate diagnostics exposed by earlier parser failures.
CI never writes to the checked-in baselines.

### Exact-base review: PR #154

The independent [comparison run 52892561361](https://github.com/LTRData/DiscUtils/actions/runs/52892561361)
used base `8da1177d77b814b928e58cc905a9bf4bdfa6bf9b`, merge candidate
`77188d73f99eb1b3485586d86391e2566b0c9a35`, SDK 11.0.101 and ILVerify
10.0.15 / 11.0.0. All 37 implementation assemblies were checked for each
framework. The candidate inventories from the tracked-baseline job and the
independent exact-base jobs matched byte for byte.

The exact-base totals are 392 → 419 (net10.0) and 431 → 458 (net11.0):
31 added occurrences, four resolved and one changed offset on each framework.
The [review record](ReviewedDeltas/154.json) preserves all three exact normalized
arrays, including duplicate occurrences, full signatures, detail and offsets.
The [source review](https://github.com/LTRData/DiscUtils/pull/154#issuecomment-8242798653)
classified the additions as follows:

| Diagnostic | Occurrences | Review |
| --- | ---: | --- |
| InitOnly | 5 | Read-only CRC table reads and compiler-generated static UTF-8 literals; no mutation of the readonly backing data. |
| StackUnexpected | 4 | Compiler-generated UTF-8 literal static-data addresses consumed as spans. |
| ReturnPtrToStack | 5 | Directory leaf enumerator and lookup/read slices of input spans or managed arrays, not a local stack allocation. |
| Unverifiable | 17 | Bounded stack scratch for checksums, directory hashing and casefolding, inode/verity metadata and extent-depth validation; large scratch buffers use rented storage. |

These are observed verifier limitations or valid-but-unverifiable patterns,
not a claim that every method or every C# compiler version is formally verified.
The distinct NativeAOT workflow passed both frameworks. No verifier error code
or assembly is suppressed. The old Ext method identities are removed from the
tracked inventory so their recurrence is detectable.

The prior integration inventory (`0bc671673b7deda24fbc72c87c9029762447cca0`)
already contained the Ext additions. Relative to that inventory, later base
changes migrated existing findings to the new `Vhdx.LogEntry.TryRead` overload
(fixed-size header stack buffer, now with `Guid expectedLogGuid`) on both
frameworks and the `Fat.ClusterStream` constructor (added `bool detectLength`,
existing `BadTypeSpec` referencing DiscUtils.Streams) on net11.0. Both findings
are identical in the exact base and candidate logs and their source methods
are identical. These are not new Ext regressions. The remaining five offset
changes reflect the Ext inode checks and existing FAT directory operations.
The updated inventories use the observed candidate revision, retiring the
old method identities; the FAT `BadTypeSpec` remains tracked under #123.

In the separate exact-base CI job, a nonzero verifier comparison remains a
failure unless the PR-number-specific review record matches the exact base,
SDK, verifier, full added/resolved/moved arrays and complete checked-in
candidate inventory (apart from source revision). The original comparison
status, summary and diagnostics remain in the artifact. Missing files, tool
failures, unexpected occurrences/offsets, stale base or tool versions, and
unreviewed PRs are not accepted. The strict mode, historical negative control
and independent tracked-baseline regression gate are unchanged. This record
is evidence for PR #154 only; it cannot authorize differences in another PR.


### Comparator tests

The following checks require Bash and jq. The second also requires the two
commits in local Git history, SDK 11.0.101 and a Linux x64 host.

```sh
bash tools/Test-IlVerifyComparator.sh
bash tools/Test-IlVerifyReviewedDelta.sh
bash tools/Test-IlVerifyHistory.sh TestResults-ILVerifyHistory
```

The historical check builds 84a068d2 and 89b69e53 in disposable local clones
using the current validation tooling. It generates an independent baseline
from the parent, then requires no net10.0 changes and exactly one new net11.0
BadTypeSpec in the CAB constructor lambda. The expected inner failure is
checked explicitly. Revisit this control when changing verifier versions.

## Negative control

```sh
bash tools/Invoke-IlValidation.sh net11.0 linux-x64 TestResults/il-probe --probe
```

The historical probe mode publishes only a separate library containing the
minimal Roslyn #86722 reproduction through the same rooting mechanism. Nothing
calls its generated PrintMembers. It succeeds only if native publication and
launch succeed and ILC reports the expected invalid PrintMembers diagnostic;
other diagnostics or tool failures still fail. It is not a production library
and is not included in ordinary validation or the solution.

[Roslyn PR #86779](https://github.com/dotnet/roslyn/pull/86779) proposes rejecting
this source with CS9404 during compilation. The change depends on the selected
C# compiler, not the target framework. Once an SDK containing the fix is
identified, restrict this historical probe to affected compiler/toolset versions
and document the threshold; do not guess a release cutoff. If CS9404 occurs
before that adjustment, the probe fails explicitly with a message that the ILC
negative control was not exercised. Keep the original source for historical
reproduction with an affected compiler. Normal library validation never
compiles it.

## CI and follow-up

- [NativeAOT](../../.github/workflows/native-aot-validation.yml): every PR and
  default-branch push, weekly and manual. Both modern TFMs run on Ubuntu x64.
  Warnings and invalid-IL diagnostics fail this independent check. No
  allowlist or warning suppression is introduced.
- [ILVerify](../../.github/workflows/il-validation.yml): weekly, manual and
  PR changes to the harness. Runs regression checks and comparator tests.
  Manual and harness PR runs also exercise the historical #148 comparison.
- The historical probe is an independent job for harness-changing PRs or
  explicit manual opt-in, not part of ordinary NativeAOT or ILVerify runs.

No disk fixtures or Git LFS downloads are needed. Both modern framework
stages run even when the first reports findings. Full logs and summaries are
uploaded for seven days; manual dispatch is available after the workflows
reach the default branch. Distinguish tool failures from diagnostic findings;
do not claim a green functional test run establishes AOT or IL validity.

Official references:
[Native AOT](https://learn.microsoft.com/dotnet/core/deploying/native-aot/),
[library rooting](https://learn.microsoft.com/dotnet/core/deploying/trimming/prepare-libraries-for-trimming),
[ILVerify](https://github.com/dotnet/runtime/tree/main/src/coreclr/tools/ILVerify),
[ILC diagnostic behavior](https://github.com/dotnet/runtime/issues/95932).
