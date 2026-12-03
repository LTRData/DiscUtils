# DiscUtils contributor instructions

This repository is the LTRData fork of DiscUtils. Read [ARCHITECTURE.md](ARCHITECTURE.md) for the repository map, [BUILD.md](BUILD.md) for verification commands and [CONTRIBUTING.md](CONTRIBUTING.md) for contribution expectations.

For new or substantially extended filesystem and virtual disk format implementations, read [IMPLEMENTATION_GUIDELINES.md](IMPLEMENTATION_GUIDELINES.md) before planning or writing code. Use its architecture map, interface checklist, discovery/registration guidance, and test expectations. Inspect the current checkout for exact API signatures and honor existing target frameworks. Do not copy older DiscUtils implementations indiscriminately or introduce parallel shared abstractions without justification.

## Correctness and compatibility

- Consult authoritative format/protocol specifications, recording revision, relevant sections and ambiguities. Review the finished implementation against those requirements independently of the original implementation reasoning; do not infer standards from other implementations alone.
- Preserve the existing generic storage contracts, ownership, sparse extents, sector geometry, sync/async semantics and discovery paths. Reuse shared codecs and parsing helpers unless a genuine format-specific difference requires another implementation.
- Read-only operations must not alter source images. For writable formats, reason about allocation, persistence, crash/recovery ordering and unsupported features. Never invent metadata or silently claim a capability that is absent.
- Treat images and protocol inputs as untrusted: validate sizes, offsets, bounds and arithmetic before allocation or I/O. Prefer independently produced fixtures and negative tests.
- Preserve target frameworks and package/API compatibility; explain intentional breaking changes separately. Do not change defaults or remove older paths just because a modern API is available.
- Follow the implementation guide's shared transformation API policy: stateless thread-safe static methods, isolated configurable instances, one core algorithm and compatible existing entry points. Check actual native behavior as well as specifications before changing decoder defaults.
- Preserve meaningful failure/recovery evidence in deterministic permanent regression tests. Verify state after a failed operation, independent reopen and retry where applicable; distinguish ordinary publication from physical durability.
- For shared changes compare individual baseline test outcomes, public/protected assembly metadata and relevant precompiled consumers. Check actual async dispatch, ownership and concurrency contracts rather than assuming them from signatures.
- Respect the existing checkout and contributor history. Inspect the live branch before publication; stage intended paths explicitly and preserve unrelated local files, generated directories and linked build outputs. Do not create another checkout, rewrite history or force-push without authorization.
- Keep changes scoped to the requested work. Distinguish implemented, unsupported and deferred features, and state which tests actually ran. Do not merge pull requests or change release/signing policies unless explicitly requested.
