# Contributing

Contributions and reproducible bug reports are welcome. Read [README.md](README.md), [ARCHITECTURE.md](ARCHITECTURE.md) and [BUILD.md](BUILD.md) before making changes. AI-assisted contributions should also follow [AGENTS.md](AGENTS.md); contributors are responsible for understanding and verifying submitted code.

## Issues and proposals

For ordinary bugs include the affected version, environment, minimal reproduction, expected and actual behavior. Discuss substantial features or breaking changes before investing in implementation. Avoid sharing confidential data or production credentials.

## Pull requests

Keep PRs focused and separate unrelated refactoring. Explain why the change is needed, how it fits existing abstractions, and any compatibility impact. Include relevant regression tests and update documentation for changed behavior.

If the PR adds local helpers or compatibility code, briefly identify the closest existing alternatives and explain any differences that justify separate code. Include [cross-target consumer evidence](BUILD.md#cross-target-consumer-checks) when the exposed API varies by target.

For storage changes, describe the format version, relevant specification sections, capabilities and interoperability evidence. Add tests through generic DiscUtils APIs as well as format-specific paths. Read [IMPLEMENTATION_GUIDELINES.md](IMPLEMENTATION_GUIDELINES.md) for new or substantially extended formats. Describe unsupported variants and any risk of source-image modification or data loss. For public contract or shared codec changes, explain impact on other formats and consumers.

Check authoritative specifications where applicable, identify relevant sections and distinguish known behavior from assumptions. State the actual build/test commands, results, platforms and limitations; do not describe unrun tests as passed. Disclose the origin and license of reused code and fixtures. Follow [LICENSE.txt](LICENSE.txt) and retain applicable notices.

For shared transformation changes, follow the [compression and data transformation guidelines](IMPLEMENTATION_GUIDELINES.md#54-compression-hashing-and-other-data-transformations): preserve existing static APIs and binary signatures, isolate mutable configuration, reuse the algorithm core and qualify native compatibility rather than silently changing defaults.

For failure-handling fixes, preserve a focused regression that checks the remaining state and, where meaningful, independent reopen and retry. For substantial integrations, compare baseline test identities and outcomes on both sides, distinguish pre-existing failures from integration regressions, and document intended behavioral changes and unverified assumptions. Report performance costs as well as improvements when a hot path changes.

When maintainers and contributors update an existing PR, preserve its attribution and review history; integrate the current base deliberately, inspect semantic interactions beyond textual conflicts, and avoid rewriting published history or overwriting independent contributor changes. Keep corrections independently reviewable.

The shared correctness, compatibility, testing and review expectations in [AGENTS.md](AGENTS.md) and [IMPLEMENTATION_GUIDELINES.md](IMPLEMENTATION_GUIDELINES.md) apply to incremental fixes as well as new formats. For protocol/transport work, follow [the protocol implementation guidelines](docs/protocol-implementation-guidelines.md).

For affected operations, report which equivalent code paths were inspected (sync/async, overloads, framework variants, wrappers or fallbacks), how their logical behavior was compared, and any intentional differences or unresolved findings. Describe relevant boundary, repeated-state and failure cases exercised, including negative controls where practical. For substantial standardized changes, map applicable specification requirements to implementation locations and regression/interoperability evidence. Review the finished patch separately against the requirements; successful execution against one reference implementation is not proof of protocol or format conformance. Keep this evidence proportionate to the change.

Follow the repository's [.editorconfig](.editorconfig), XML documentation and nullable-code expectations for both production and test code. Review compiler/analyzer diagnostics on affected target frameworks, including warnings introduced in consumers; resolve new warnings attributable to the change or report and justify unavoidable exceptions separately from pre-existing diagnostics. Do not suppress warnings or reformat unrelated code to make a PR appear clean. See [code quality requirements](IMPLEMENTATION_GUIDELINES.md#code-style-documentation-and-diagnostic-hygiene) and [verification guidance](BUILD.md#compiler-analyzer-and-style-verification).

Maintainers decide acceptance, merging and release/publishing changes; a passing CI run does not by itself establish correctness.
