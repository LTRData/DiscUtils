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
are removed. The script returns nonzero for tool failures, verification findings,
native warnings with IL diagnostic IDs, and unnumbered ILC messages indicating
methods that will always throw or invalid IL/CLR metadata, even if publish
itself succeeds. Existing findings are intentionally not suppressed.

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
  Warnings and invalid-IL diagnostics fail this independent check; it remains
  non-required until the known iSCSI warnings in #121 are resolved. No
  allowlist or warning suppression is introduced.
- [ILVerify](../../.github/workflows/il-validation.yml): weekly, manual and
  PR changes to the harness. A separate non-required check reports all
  diagnostics and tool failures with a nonzero result. Investigate and
  classify the baseline in #123 before adopting a regression gate.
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
