# NTFS allocation ownership

A cluster reservation belongs to its request until an attribute installs the corresponding mapping. The volume bitmap counts confirmed physical transitions. The attribute's primary record accounts for installed physical runs. These two steps can complete at different times during one operation. Handle flush publishes the file record only while the mount can establish its structural state. [Allocator](../Library/DiscUtils.Ntfs/ClusterBitmap.cs) · [Run transitions](../Library/DiscUtils.Ntfs/RawClusterStream.cs)

## Reserving and releasing clusters

The existing contiguous, fragmented and MFT scans select LCNs. Before the first edit for a range, the allocator appends its start and an empty confirmed prefix to a request-local receipt. Each successfully written and flushed edit extends that prefix and increments a warm used-cluster count. The cold count stays cold until queried. A cold scan counts only eligible clusters through the last valid bit. Formatter bootstrap can mark known storage idempotently and invalidates the count. [Receipt](../Library/DiscUtils.Ntfs/ClusterReservation.cs) · [Bitmap](../Library/DiscUtils.Ntfs/Bitmap.cs)

| Receipt state | Responsibility |
| --- | --- |
| Pending | A slot records the next range's intent. All earlier confirmed prefixes remain the request's responsibility. |
| Confirmed | The slot contains the prefix whose bitmap mutation completed. More ranges can follow. |
| Installing | The next mapping segment has reserved its slots and prepared its descriptors, or a complete residency replacement is ready for its MFT slot. The first live list assignment starts the handoff. Allocator compensation is disabled. |
| Transferred | Cooked and raw mappings, following relative offsets, physical-size delta and record dirty state have been updated. The attribute owns the clusters. |
| Released | Cleanup successfully freed every confirmed prefix taken from the bitmap and handed every prefix taken from the file's held clusters back to that file. A completed release advances the corresponding slot before another cleanup edit begins. |
| Indeterminate | Submission or installation failed with insufficient evidence of the outcome, or required cleanup failed. The mount blocks access and publication. |

Sparse runs inherit their preceding LCN within the extent. The first mapping pair in a secondary extent starts with base LCN zero. Splits and replacements update the two lists together and rebase following runs within the owning extent. Normalization respects extent boundaries. The owner of a new secondary extent is identified before splitting the original. [Mapping pairs](../Library/DiscUtils.Ntfs/CookedDataRuns.cs) · [Record management](../Library/DiscUtils.Ntfs/File.cs)

Mapped release isolates at most one bitmap edit. The allocator prepares the proposed bit clear and verifies the old allocated bits, but submits nothing. The attribute detaches that segment, applies its physical-size delta and marks the record dirty. The clusters then belong to the file's held clusters. Failure after detachment with unresolved ownership retires the mount.

## Held clusters

A file record on disk can still map a cluster after the attribute has let go of it. Held clusters keep their bitmap bits and their place in the used-cluster count, so the allocator gives them to no other file. Publication writes every record of the file and then frees its held clusters, one bounded edit at a time from the highest range down. Deletion frees them after the last record has been reset. For a file with valid, disjoint ownership on a backing stream that preserves successful submissions in order, the old published FILE mapping keeps its bitmap protection through retirement. A multi-record update can expose a mixture of FILE versions. Retired nonresident runs of a residency change and the surplus of a smaller compressed encoding are held the same way. A reservation that never reached an attribute is still released at once. [Held ranges](../Library/DiscUtils.Ntfs/HeldClusters.cs) · [Deferred release tests](../Tests/LibraryTests/Ntfs/DeferredClusterReleaseTest.cs)

A file's own allocations take its held clusters before free ones, starting with a range that continues the preceding run. Taking them changes neither the bitmap nor the count. Truncating and rewriting a file on a full volume therefore still succeeds without publication, and writes no bitmap edit. The receipt records these ranges ahead of any bitmap reservation. Compensation hands them back to the file and marks its record dirty. It never clears their bits, because a record on disk may still map them.

Space released by one file becomes available to other files, to free-space queries and to MFT growth when that file is flushed, closed or deleted. Until then a request by another file can report a full volume. Once a file reuses its held clusters, an unpublished snapshot shows the old mapping over the new data. This is the existing exposure of an in-place overwrite. A file that is dropped without publication leaves its held clusters allocated and still mapped by its last published record. A mount that retires between the record write and the last bitmap edit leaves allocated clusters that no record maps.

These rules cover reuse of released clusters. In-place overwrites, publication of a file with several records, MFT record reuse and index updates keep their own windows. Durability across power loss still depends on the backing storage preserving write order.

Before the first physical detachment, the file checks its own loaded nonresident ranges for overlap and volume bounds. The held-range collection checks positive lengths and representable ends, orders its ranges, rejects intersections and combines adjacent ranges before allocation or release. A contradiction faults the mount with the uncertain bits still allocated. This check covers the file that owns the reservation. Cross-file corruption already present in an input image requires separate ownership analysis.

Publication submits the primary FILE records and any applicable MFT mirror writes before clearing held bitmap ranges. A preparation read can fail with ownership still known, and retry resumes at the first unconfirmed range. An opaque bitmap submission failure retires the mount. Final deletion resets records before releasing held storage. A failed reset or interrupted final release can leave a partly removed file or an allocation leak. These operations provide neither atomic multi-record deletion nor a physical power-loss barrier. [MFT publication](ntfs-mft-mirror-maintenance.md)

## Bitmap I/O and cancellation

An edit ends at the next logical bitmap sector. With a sector size of *S* bytes it covers at most *8S* clusters and snapshots at most *S* bytes. Neighboring bits in each boundary byte are preserved. The volume bitmap requires all proposed bits to have the expected previous value. The read-modify-write underneath a short logical write can involve an entire **volume cluster**. Changing one bitmap sector does not write the file data it describes.

The asynchronous allocator observes the caller token on entry, during scans, before submission and between edits. Submitted bitmap writes and their required stream flush run with a non-cancellable token. Receipt and count updates follow completion before the next cancellation check. Cancellation observed at the allocator return boundary triggers compensation even if the last reservation succeeded. Mapped release submits nothing, so it observes the token only between runs and completes synchronously. Freeing held clusters at publication is not cancellable. Necessary compensation runs to completion or to the first unresolvable failure. On a fragmented request cleanup can take many edits after cancellation. Ordinary flush has the backing stream's advertised semantics. [Bitmap submission](../Library/DiscUtils.Ntfs/Bitmap.cs) · [Allocation and cleanup](../Library/DiscUtils.Ntfs/ClusterBitmap.cs)

The formatter seeds known physical runs and sizes the volume allocation map during bootstrap. MFT record and index bitmaps may extend their attribute storage through the normal attribute allocator, including residency changes. A single-bit extension retains the rounded eight-byte growth and can entail additional metadata work. Normal volume reservations require existing initialized bitmap storage. An edit requiring materialization of the allocation map itself is rejected before submission. A contradiction in expected ownership retires the mount. The ordinary sector bound applies to established volume-map edits. Recursive metadata growth and total compensation time have separate costs.

## Accounting and failure evidence

A completed mapping change applies a checked signed 64-bit byte delta to the primary sparse or compressed record's physical size. Virtual allocated coverage, data length and initialized length retain separate meanings. Ordinary nonresident records only need their normal allocation and length fields. The file record becomes dirty at the ownership transition, including writes through a direct raw buffer. An already allocated overwrite has zero physical delta. Stable in-memory records remain dirty if MFT publication throws, so ordinary F21 retry can submit the full record set again. Existing placement logic can scan current allocated runs at the start of a new reservation. Physical-size completion adds no full run-list scan. [Attribute buffer](../Library/DiscUtils.Ntfs/NonResidentAttributeBuffer.cs) · [File publication](../Library/DiscUtils.Ntfs/File.cs)

| Observed outcome | Action |
| --- | --- |
| Entry cancellation, or read/preparation failure before any relevant submission | Propagate the original error. Reconcile any earlier independently confirmed work. |
| ENOSPC or cancellation with untransferred confirmed ranges | Release exactly the recorded prefixes. Prefixes taken from the file's held clusters return to it without a bitmap edit. A successful cleanup leaves the mount usable. |
| Failed sparse payload wholly beyond the initialized prefix | Keep the installed run, its bitmap bit, stored size and dirty evidence. Logical reads beyond initialized length return zeros. A successful retry can reuse the same storage. |
| Partial overwrite of already owned ordinary data | Keep the mapping and sizes. The backing stream may have accepted a byte prefix. |
| Opaque bitmap write or required flush error | Retire the mount, including when a test device privately knows it rejected every byte. Cached bits and a recount cannot identify the owner. |
| The same error while freeing held clusters at publication | Retire the mount. The file's records are already written. Ranges not yet freed stay allocated and unmapped. |
| Initial failure followed by failed compensation | Preserve both exceptions in order. Retire before attempting another release or publishing metadata. |
| Failure during private population | Compensate confirmed ownership. The original hole, resident record, or encoded prefix still serves reads. |
| Ambiguous in-place encoding, installation or retirement | Retire the mount and retain the first structural cause. |

The tests compare live queries, actual backing bytes, independently decoded extent offsets and read-only remounts. The same opaque write error covers zero, prefix and full acceptance. The production implementation uses completed stream calls as evidence and performs no recovery readback through caches. A new mount has its own state. The image may need external diagnosis. The implementation assumes coherent initial allocation metadata and the existing mounted filesystem concurrency contract. [Failure tests](../Tests/LibraryTests/Ntfs/AllocationOwnershipTest.cs) · [Multiple extents](../Tests/LibraryTests/Ntfs/SparseAllocationTest.cs) · [Fault containment](ntfs-structural-fault-containment.md)

## MFT record reservations

The MFT bitmap reserves a FILE index before extending the unnamed MFT data stream. A recoverable extension failure releases that index while the mount still has reliable ownership evidence and before the first new FILE is serialized. Ordinary publication can then persist the old length and a clear reservation bit. Freeing the missing cluster, and publishing the file that released it, permits retry at the same index. On a 32 MiB volume with 4 KiB clusters and 1 KiB records, growing from 576 to 640 records consumes exactly 16 clusters. A failed bitmap compensation retains the allocation and cleanup errors in the first structural fault. Later FILE writes and namespace publication have their own failure boundaries. [Allocator](../Library/DiscUtils.Ntfs/MasterFileTable.cs) · [Capacity, remount and compensation tests](../Tests/LibraryTests/Ntfs/MftAttributeTest.cs)

## Logical representation

Private population, initialized-prefix advancement, coherent truncation and replacement of resident and compressed data build on these ownership transitions. [Initialization and representation](ntfs-initialization-and-representation.md)

## Measured healthy paths

On a memory-backed .NET 11 Release comparison with phase I, the median initialized nonresident write took 876 ns and allocated 200 B/op, compared with 908 ns and 200 B/op before. Both cursor operations still allocated zero bytes. A secondary-extent overwrite took 2.75 µs and 96 B/op in both versions. A sparse first write took 35.2 µs versus 35.4 µs. A compressed-unit overwrite took 301 µs versus 298 µs. The 24 workloads used three interleaved rounds, with warm-up and seven samples per round. Corresponding samples issued identical backing read, write, flush and resize counts.

Constructing a one-range receipt cost 152 bytes versus 120 bytes for the earlier range list. Sparse release increased from 2.05 to 2.42 µs, at 280 B/op in both versions. Public write-and-flush increased from 8.74 to 9.72 µs across these samples, with variation between rounds. Fragmented 16-cluster grow/shrink took 815 µs versus 808 µs. Separate run-list counters confirmed zero full allocation-count scans on first- or secondary-extent overwrites in both versions. Secondary-hole materialization retained one existing scan, and the tested multi-extent truncate dropped from one scan to zero.

The figures above predate held clusters and have not been measured again. Sparse release, grow/shrink and write-and-flush changed shape: release no longer submits a bitmap edit, and publication submits one edit per held range and bitmap sector.

Cancelling after an accepted write in a 512-byte-sector, 4 KiB-cluster volume changed 4,095 bits in 512 bitmap bytes in one 4 KiB backing submission. On a 4 KiB-sector, 64 KiB-cluster volume, the measured free run covered 4,055 bits in 507 bytes and required one 64 KiB backing submission. Each experiment then compensated with an equal-sized write. Storage latency and complete cleanup time depend on the backing implementation and the number of confirmed ranges.
