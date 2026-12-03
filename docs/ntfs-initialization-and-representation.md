# NTFS initialization and representation changes

Logical reads through an attribute return its initialized prefix followed by zeros up to its data length. Allocated length describes virtual coverage. The primary sparse or compressed record also stores the byte count of physically mapped clusters. The file owning that record becomes dirty at each completed structural change, including progress made by an operation that later throws. [Attribute reader](../Library/DiscUtils.Ntfs/NtfsAttributeBuffer.cs) · [Nonresident mutations](../Library/DiscUtils.Ntfs/NonResidentAttributeBuffer.cs)

## Sparse storage and initialized length

A write into an initialized hole reserves physical clusters with the volume allocator. The confirmed receipt writes the replacement through the guarded volume stream in logical order across its LCN ranges. A full-cluster write uses the supplied bytes directly. A short write starts with the valid logical bytes of the cluster, zeros its uninitialized suffix and applies the change. A hole supplies its own logical zeros. Old physical bytes in a newly reserved cluster never provide the untouched data.

At handoff, the run lists prepare slots and relative offsets for the next extent-local segment. The first live mapping assignment enters the installing state. Installation accounts for the stored-size delta and marks the owner dirty. A receipt can span physical ranges and extent boundaries. The installing state lasts through the final segment. Before handoff, an opaque payload error can be recovered by freeing the receipt's confirmed ranges. An error after installation starts can require restricting the mount. A failed cleanup retains both causes. [Receipt](../Library/DiscUtils.Ntfs/ClusterReservation.cs) · [Private writes](../Library/DiscUtils.Ntfs/RawClusterStream.cs) · [Mapping installation](../Library/DiscUtils.Ntfs/CookedDataRuns.cs)

For example, the backing stream can accept 137 bytes written into a privately reserved cluster and then throw. The original hole continues to read as zero after compensation. Beyond initialized length a sparse file may instead retain a confirmed, installed mapping after a payload failure. It remains hidden by the initialized bound and a retry can reuse it. If the device accepts 137 bytes over an existing **encoded** prefix and then throws, the mapping alone cannot identify any valid logical contents. The mount rejects further ordinary access in that case.

The mutation loop first initializes any gap from the old prefix to the requested position. It advances initialized length after each complete contiguous zero or payload group. A short operation preserves already initialized bytes and clears the unused part of its working cluster. A sparse gap can cross an entire unallocated run without writing payload. An ordinary allocated gap writes zeros in groups of up to 16 clusters. New initialized payload follows physical runs with a limit of 1 MiB, or one cluster on a larger-cluster volume. A compressed group ends at its compression-unit boundary. The bulk initialized raw overwrite path retains ordinary write semantics. A failed operation reports its real exception. The caller does not receive a synthesized byte count.

## Capacity

Ordinary growth first extends the virtual run list and obtains ownership for the new coverage. A pre-handoff allocation failure removes that tentative suffix. Sparse and compressed growth can establish virtual holes. After successful expansion the primary record receives the actual virtual coverage and new logical length. Initialization can then progress independently. Subsequent payload failure can leave a valid longer file.

Shrink walks backwards. Each completed step detaches a suffix, updates its owner, caps initialized and logical length, and retires empty secondary extents and their attribute-list entries. A physical suffix is bounded by the last run and bitmap-sector boundary, rounded down as necessary to keep an encoding unit intact. A sparse-only suffix can cover a longer logical interval. The final sparse unit can release stored clusters after the new end. A compressed final unit retains the storage necessary to decode the retained prefix. Regrowth sees zeros beyond the established initialized length. A failure during the dependent record or bitmap work after a mapping change restricts the mount. Cancellation between steps can expose a shorter, fully covered file.

## Residency

Promotion copies the retained resident prefix, constructs a detached nonresident record and prepares its complete mapping and payload. Ordinary payload is padded through the last stored cluster. Sparse coverage is rounded and compressed attributes use the same unit encoder as normal writes. One reservation covers the required physical prefix or prefixes. An empty promotion needs no reservation. The original attribute serves reads until preparation and private population succeed.

Demotion builds the complete retained resident value and verifies that replacing the old primary fits its containing MFT record. A crowded record can keep nonresident storage and use the normal truncation path. The replacement occupies the same record slot, with the original identifier, type and name. The existing logical attribute receives the replacement extent. Old secondary extents leave the attribute list. Only then can retirement free the captured old physical ranges. A failure in assignment, dependent attribute-list work or retirement restricts the mount. A stable complete dirty record still uses the existing F21 publication retry. [Residency and MFT pressure](../Library/DiscUtils.Ntfs/File.cs)

Existing logical handles resolve their current buffer through the same attribute. Record-specific buffers tied to retired records reject subsequent storage access. Previously copied diagnostic values and separately opened image snapshots describe their point in time. Public acquisition of broader consistency across concurrent same-mount operations is outside the filesystem's contract. The formatter and MFT can use the same promotion code under record pressure. The volume allocator retains its guard against recursively materializing its own bitmap.

## Compressed units

A partial change loads the complete old logical unit. It invalidates the cache tag before editing the working buffer and zeros bytes beyond initialized length. A complete replacement can use the caller's slice directly. The compressor classifies the replacement, validates a reported compressed length, and zeros the rounded physical payload's last-cluster padding. A sparse suffix distinguishes a compressed prefix from a full raw unit. A failed decode leaves the tag invalid. A modified cache entry becomes readable again only after installation succeeds. [Unit transitions](../Library/DiscUtils.Ntfs/CompressedClusterStream.cs)

| Current and target shapes | Physical work | Outcome of an opaque failure |
| --- | --- | --- |
| Sparse to stored | Populate the complete new prefix privately. Install it after successful preparation. | Successful compensation preserves the old sparse unit. |
| Stored to a larger encoding or to raw | Prepare only the additional suffix privately. Complete the reused prefix after handoff. | Failure before handoff can recover. Uncertainty after handoff restricts the mount. |
| Same-size encoded replacement | Overwrite the owned encoded prefix in place. | Restrict on uncertain payload acceptance. |
| Smaller encoding, including raw to compressed | Write the prepared encoded prefix in place, then retire surplus clusters. | Restrict if the intended encoding and final mapping cannot both be established. |
| Stored to sparse | Retire the stored prefix through the ordinary mapped-release mechanism. | Restrict after ambiguous retirement. |
| Raw to raw | Write ordinary payload in the existing mapping. | The mount can remain usable with partially changed bytes. |
| Sparse to sparse | Keep the zero representation. | No payload or allocation is necessary. |

The storage requirement for a transition with old and target stored counts *O* and *T* is at most *max(0, T − O)* additional data clusters. The codec uses its existing logical and physical unit buffers. Tests verified stored counts of 0, 3, 7 and 16 clusters on 4 KiB geometry. Every same-size and shrinking combination succeeded at zero free clusters. Every growing combination preserved the old unit on ENOSPC and succeeded after freeing exactly the difference. Full logical bytes, sparse suffix, bitmap ownership and stored-size fields were checked on a fresh reader. [Transition and recovery tests](../Tests/LibraryTests/Ntfs/AllocationOwnershipTest.cs)

## Cancellation and publication

| Boundary | Caller token and protected work |
| --- | --- |
| Allocation bitmap | Observe during scans and between sector edits. A submitted write, required stream flush and accounting complete together. Compensation can require many edits. |
| Private sparse population | Observe between groups and physical submissions and immediately before handoff. The source remains authoritative throughout cancellable preparation. Complete mapping installation without another token observation. |
| Prefix and gaps | Observe before the next contiguous group. Preserve completed initialization. Reads and ordinary payload submissions can also observe the token. |
| Capacity | Growth uses the allocator's receipt boundaries. Shrink observes the token before starting the next independently coherent suffix. Complete that suffix's bitmap, mapping, bounds and metadata updates together. |
| Residency | Async write preparation checks before the swap and between private payload ranges. Record-pressure promotion and resize are synchronous. Installation, list maintenance and retirement finish or fault. |
| Compressed mutation | Observe on entry, during old-unit reads and private growth, before destructive work, and between units. Reused encoded payload and dependent surplus releases run without caller cancellation. A raw-to-raw write can pass through cancellation. |

An outstanding storage call, synchronous allocation scan, metadata recursion, or necessary compensation has no elapsed-time bound. Bitmap edits can require a full volume-cluster read-modify-write. Physical release establishes live ownership ordering. A pre-publication snapshot can still contain an older file record referencing released storage. Ordinary flush, MFT mirror eligibility and journal durability retain their established semantics. [Allocation and bitmap bounds](ntfs-allocation-ownership.md) · [Fault containment](ntfs-structural-fault-containment.md)

## Public asynchronous operations

The built-in stream adapter now reaches the current attribute representation for asynchronous reads, writes and clears. Completed groups can survive a failed public mutation while the adapter cursor stays at the original position. Large sparse initialization uses checked 64-bit prefix arithmetic and can skip an entire logical hole. [Forwarding contract and G6 considerations](ntfs-asynchronous-forwarding.md) · [Sparse gap tests](../Tests/LibraryTests/Ntfs/SparseAllocationTest.cs)

### Windows attributes with both compressed and sparse flags

Windows retains compression-unit encoding when a compressed file is subsequently marked sparse. For an existing attribute with both bits set, DiscUtils now selects `CompressedClusterStream`. A unit with no physical clusters supplies zeros, a partial stored prefix supplies encoded data, and a fully allocated unit supplies literal data. Six Windows Server fixtures from 2016 through the 2028 preview matched their manifest lengths, allocated ranges, stored sizes and SHA-256 through synchronous and asynchronous public reads. On writable synthetic volumes, the same G4 allocation and initialized-prefix rules apply through partial writes, clear, truncate, regrowth, cancellation and private-growth recovery. Creating this combination through the public attribute setters remains outside their supported transitions. [Combined-attribute regressions](../Tests/LibraryTests/Ntfs/CombinedAttributeTest.cs) · [Failure and cancellation regressions](../Tests/LibraryTests/Ntfs/AllocationOwnershipTest.cs)

The replay digests predate these reads. A unique path with a historical unnamed-stream `unreadable` marker can now match a complete read of the recorded length if every other listing field agrees, including timestamps and named streams. Existing hashes and structural digests still compare exactly. These historical markers supply no independent content hash. [Digest comparison](../Tests/LibraryTests/Ntfs/Journal/WindowsReplayDigest.cs)

### WOF file-provider reads

WOF uses a separate named data stream and its own chunk table. A literal chunk supplies exactly its logical byte count. Encoded chunks must decode successfully into the logical region, including a partial final chunk. The reader bounds the remaining length in 64-bit arithmetic, reads physical payloads completely, and reports a decode failure to both read and writable-open callers. Materialization retains the named source until the logical copy completes. Windows-created fixtures exercise XPRESS Huffman 4, 8 and 16 KiB and LZX 32 KiB. All observed tails decoded into the remaining logical region. The sampled tables contained no zero-byte stored chunks. Reads of such chunks report an unsupported representation while native Windows behavior remains open. [WOF regressions](../Tests/LibraryTests/Ntfs/WofChunkTest.cs) · [Independent NTFS-3G reader](https://github.com/ebiggers/ntfs-3g-system-compression/blob/master/src/system_compression.c)

## Issue 110 reconciliation

The contributor identified the combined Windows representation in finding 2 and the ignored WOF decoder result in finding 7. Finding 1 is covered by F15 and G5 cold asynchronous reads. PR #101 handles unresolved references in finding 3. Finding 4 maps to F01 unit slicing, F02 and G4 cache invalidation, F04 clear-unit selection, prepared payload padding, extent-local LCN rebasing, F28 run collapse and F05 release from inside a hole. F20 reconciles sparse run serialization and size in finding 5. The follow-up adds direct tests for stale index references and for clearing a prefilled encoded cluster's padding. [Contributor’s issue](https://github.com/LTRData/DiscUtils/issues/110) · [Contributor’s code and tests](https://github.com/ldy985/DiscUtils/commit/8548a03d358b422b8d5c1ea063733162cc8d9b35) · [Compression unit tests](../Tests/LibraryTests/Ntfs/CompressionUnitTest.cs) · [Namespace tests](../Tests/LibraryTests/Ntfs/NamespaceOperationTest.cs)

## Measured costs

A .NET 11 Release comparison with phase II measured 29 memory-backed workloads in three interleaved rounds, with warm-up and seven samples per round. Position assignment and seek still allocated zero bytes. A 32-byte initialized nonresident write took 953 ns and 200 B/op, compared with 943 ns and 200 B/op before. Secondary-extent overwrite fell from 2.80 µs to 0.81 µs after bounding run lookups. A 128 KiB sequential write took 8.39 µs versus 8.51 µs. Ordinary write-and-flush took 9.15 µs versus 8.67 µs.

The full- and partial-cluster initialized-hole materialize/release cycles each used 4,982 B/op and three backing writes per operation on both revisions. The final times were 10.51 and 4.62 µs, respectively. A resident promotion/demotion cycle increased from 22.50 to 26.81 µs and from 12,454 to 16,510 managed bytes. The padded private copy protects the original data through handoff. Both versions performed one backing read and four writes per cycle. Gap regrowth increased from 23.63 to 25.80 µs, with 48 fewer managed bytes per cycle. An encoded-to-raw-to-encoded cycle measured 5.97 ms versus 6.06 ms. Device read, write, flush and resize counts agreed across all corresponding samples.

On 4 KiB clusters, cancelling a 2 MiB initialized-hole write during its first private payload produced one 1 MiB payload write, one 4 KiB bitmap reservation write and one 4 KiB compensation write. The original hole retained zero stored bytes. Cancelling during an encoded shrink from two raw 64 KiB units produced a 4 KiB encoded write and a 4 KiB bitmap retirement write, leaving 17 clusters stored and the second unit intact. A full allocation-count scan was unnecessary for overwrite, release and progressive truncate on the measured multi-extent file.
