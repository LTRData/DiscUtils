# Building and testing DiscUtils

## Prerequisites

Use Git (including Git LFS when applicable), the .NET 10 and 11 SDKs, and PowerShell 7 for the package README check. CI uses Windows 2025, Ubuntu 24.04 and macOS 15. Consult [build-test.yml](.github/workflows/build-test.yml) for the exact current commands. The shared [library properties](Library/Directory.Build.props) target .NET Framework 4.6/4.8, .NET Standard 2.0/2.1 and .NET 8–11; individual projects may override these. Legacy runtime tests require an appropriate host/runtime. Native codec dependencies and optional mount integrations have additional platform requirements.

From the repository root:

```sh
git fetch --tags
dotnet restore DiscUtils.slnx
dotnet build DiscUtils.slnx -c Release --no-restore
pwsh -File tools/Verify-PackageReadmes.ps1
```

## Tests

On Windows, CI runs the solution tests. For portable targeted verification:

```sh
dotnet test Tests/LibraryTests/LibraryTests.csproj -c Release -f net10.0
dotnet test Tests/RegistrationTests/RegistrationTests.csproj -c Release -f net10.0
dotnet test DiscUtils.slnx -c Release -f net11.0
```

Use a test filter for focused regression work and then run affected broader suites. See the workflow for hang diagnostics. Source generator, registration and native AOT behavior require separate attention when changing discovery; see [native AOT format registration](docs/native-aot-format-registration.md). For storage changes, use disposable images and independent fixtures; see [implementation guidelines](IMPLEMENTATION_GUIDELINES.md) and format-specific notes in [docs](docs/).

### External reference fixtures

Large independently generated storage fixtures are maintained separately in [LTRData/Test-Fixtures](https://github.com/LTRData/Test-Fixtures). For the existing NTFS fixture tests, point `DISCUTILS_DATASET` at the directory containing the provider folders (for example `/path/to/Test-Fixtures/dataset`). Check the current test resolver for additional supported forms and provider-specific options. Do not assume CI has this dataset.

Keep reference images read-only; use disposable images for mutation and native checker workloads. Report fixture revision, manifest coverage, actual reference comparisons, missing or excluded images and optional native dependencies. Unconfigured optional fixtures may skip; a configured but invalid dataset or required listed file missing must not silently turn a failed qualification into a pass. Compare portable manifest keys independently of host path separators while keeping original filesystem paths for I/O.

### Baseline and hosted verification

For shared-library or large integration changes, record the baseline revision, preserve individual test outcomes and run affected modern and legacy targets. Verify all relevant target-framework builds; a modern build is not evidence that the desktop or .NET Standard targets compile. On Linux, suitable Mono-based execution may supplement desktop verification; record the actual runtime and selection, and do not claim Windows-native coverage from it. Compare published API metadata and representative precompiled consumers when changing shared APIs.

Distinguish product failures from runner acquisition, approval, testhost startup and dependency failures. A queued or unexecuted job is not a passing test. Inspect actual logs and failed assertions before retrying; do not weaken tests or change target declarations to obtain green CI. Preserve local working files and linked build outputs when redirecting build artifacts or cleaning intermediates.

## Outputs and packages

Build output paths and package generation are defined in the shared MSBuild props/targets, including `LocalNuGetPath` when configured. Release library builds generate packages with the LTRData.DiscUtils prefix. The [publish workflow](.github/workflows/publish-nuget.yml) is the authoritative automation entry point; building packages does not authorize publishing, signing policy changes or release tags.

Report the SDK, OS, configuration, target framework, exact commands and skipped tests. Compilation alone does not demonstrate format interoperability, crash durability or actual mounted behavior.
