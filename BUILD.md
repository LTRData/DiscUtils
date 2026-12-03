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

## Outputs and packages

Build output paths and package generation are defined in the shared MSBuild props/targets, including `LocalNuGetPath` when configured. Release library builds generate packages with the LTRData.DiscUtils prefix. The [publish workflow](.github/workflows/publish-nuget.yml) is the authoritative automation entry point; building packages does not authorize publishing, signing policy changes or release tags.

Report the SDK, OS, configuration, target framework, exact commands and skipped tests. Compilation alone does not demonstrate format interoperability, crash durability or actual mounted behavior.
