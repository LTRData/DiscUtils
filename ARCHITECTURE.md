# DiscUtils architecture

DiscUtils exposes logical storage through streams and shared contracts rather than requiring an operating-system mount. See [README.md](README.md) for packages and [IMPLEMENTATION_GUIDELINES.md](IMPLEMENTATION_GUIDELINES.md) for detailed format implementation requirements.

```text
backing stream / transport
    -> virtual disk logical content
        -> partition / volume stream
            -> filesystem
                -> file streams and metadata
```

| Area | Responsibility |
| --- | --- |
| [DiscUtils.Streams](Library/DiscUtils.Streams) | Sparse streams, buffers, extents and stream composition. |
| [DiscUtils.Core](Library/DiscUtils.Core) | Disk/filesystem contracts, partitions, volume discovery and VFS infrastructure. |
| [Library](Library) | Format-specific implementations, protocols and package aggregations. |
| [SourceGenerators](SourceGenerators) | Generated registration infrastructure. |
| [Integrations](Integrations) | Host-specific adapters (Dokan, FUSE and related integrations). |
| [Utilities](Utilities) | Applications and command-line consumers of library functionality. |
| [Tests](Tests) | Contract, format, registration and generator verification. |

A disk container exposes logical sector data, not container headers. A filesystem normally receives its own volume stream, not a whole partitioned disk. Generic consumers must be able to discover and use format capabilities without format-specific casts where an existing contract applies. Meta-packages aggregate functionality; do not move host mount or UI dependencies into portable parsers.

Keep ownership, access mode, allocation mappings and unsupported behavior explicit. Read-only inspection is distinct from recovery or mutation. Writable metadata updates must preserve allocation and consistency invariants, including failure and reopen behavior. See [NTFS durability notes](docs/ntfs-journal-replay-durability.md) for an example, not a universal algorithm.

## Shared transformations and consistency boundaries

Keep reusable compression, checksum, hash and cryptographic algorithm implementations in the appropriate shared library. Format implementations own framing, mapping and format-specific policy; they should not fork an algorithm solely to obtain different default settings. Prefer stateless thread-safe static convenience methods, isolated configuration and common algorithm cores. Preserve existing source and binary entry points. See [the implementation guidelines](IMPLEMENTATION_GUIDELINES.md#54-compression-hashing-and-other-data-transformations).

Separate logical data, initialized data, physical allocation and metadata publication. Writable operations need explicit ownership transfer and failure boundaries, including retained and cached views. Ordinary flush is not a universal durability barrier, and an error does not imply complete rollback. The NTFS-specific notes in [docs](docs/) illustrate mount-local operation context, fault containment, allocation compensation, representation changes and async forwarding; other formats should establish their own equivalent contracts where applicable.

## Protocol and transport boundaries

Protocol implementations should separate transport framing and directional limits, connection/session state and negotiation, command semantics, and the logical storage/stream contract. A transport's maximum payload or burst size does not automatically define a device's maximum command size. Keep units, scope and ownership explicit and advertise only implemented capabilities. Distinguish normative behavior from intentional interoperability accommodations. See [protocol implementation guidelines](docs/protocol-implementation-guidelines.md) for state machines, failure handling and test-peer design.

Where operations have parallel synchronous/asynchronous, framework-specific or optimized/fallback paths, prefer shared deterministic validation and state-transition logic, with I/O appropriate to each path. Preserve equivalent logical results and failure semantics rather than conflating I/O mechanisms. See [the implementation guidelines](IMPLEMENTATION_GUIDELINES.md#53-async-concurrency-and-flushing-required-where-applicable).

Use the current source for API signatures and [registration notes](docs/native-aot-format-registration.md) for discovery changes. The implementation guide is the normative repository-specific checklist; this map is intentionally shorter.
