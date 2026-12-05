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

Both stages run even if an earlier stage reports findings. Full output, a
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

This opt-in run references and roots a separate library containing the
minimal Roslyn #86722 reproduction; nothing calls its generated PrintMembers.
The expected result on an affected compiler is a nonzero exit and a specific
ILC diagnostic naming the probe's PrintMembers in native-findings.log.
The summary explicitly reports whether that diagnostic was observed.
If the compiler is fixed, the probe may no longer be valid as a negative
control; reassess it rather than silently accepting missing coverage.
The probe is never compiled into or distributed with the production libraries.

## CI and follow-up

The independent workflow runs weekly, on manual dispatch, and for changes to
the validation harness itself. It does not need the external disk fixtures
or Git LFS downloads. It runs both modern TFMs sequentially on Ubuntu x64,
retaining logs even on failure. Manual dispatch is available after the
workflow definition reaches the default branch. The first runs establish
resource costs and a baseline; investigate findings individually in separate
PRs before considering a required check or broader runner matrix.

Official references:
[Native AOT](https://learn.microsoft.com/dotnet/core/deploying/native-aot/),
[library rooting](https://learn.microsoft.com/dotnet/core/deploying/trimming/prepare-libraries-for-trimming),
[ILVerify](https://github.com/dotnet/runtime/tree/main/src/coreclr/tools/ILVerify),
[ILC diagnostic behavior](https://github.com/dotnet/runtime/issues/95932).
