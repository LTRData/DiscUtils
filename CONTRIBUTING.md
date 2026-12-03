# Contributing

Contributions and reproducible bug reports are welcome. Read [README.md](README.md), [ARCHITECTURE.md](ARCHITECTURE.md) and [BUILD.md](BUILD.md) before making changes. AI-assisted contributions should also follow [AGENTS.md](AGENTS.md); contributors are responsible for understanding and verifying submitted code.

## Issues and proposals

For ordinary bugs include the affected version, environment, minimal reproduction, expected and actual behavior. Discuss substantial features or breaking changes before investing in implementation. Avoid sharing confidential data or production credentials.

## Pull requests

Keep PRs focused and separate unrelated refactoring. Explain why the change is needed, how it fits existing abstractions, and any compatibility impact. Include relevant regression tests and update documentation for changed behavior.

For storage changes, describe the format version, relevant specification sections, capabilities and interoperability evidence. Add tests through generic DiscUtils APIs as well as format-specific paths. Read [IMPLEMENTATION_GUIDELINES.md](IMPLEMENTATION_GUIDELINES.md) for new or substantially extended formats. Describe unsupported variants and any risk of source-image modification or data loss. For public contract or shared codec changes, explain impact on other formats and consumers.

Check authoritative specifications where applicable, identify relevant sections and distinguish known behavior from assumptions. State the actual build/test commands, results, platforms and limitations; do not describe unrun tests as passed. Disclose the origin and license of reused code and fixtures. Follow [LICENSE.txt](LICENSE.txt) and retain applicable notices.

Maintainers decide acceptance, merging and release/publishing changes; a passing CI run does not by itself establish correctness.
