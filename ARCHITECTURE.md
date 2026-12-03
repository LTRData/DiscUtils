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

Use the current source for API signatures and [registration notes](docs/native-aot-format-registration.md) for discovery changes. The implementation guide is the normative repository-specific checklist; this map is intentionally shorter.
