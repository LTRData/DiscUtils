# NTFS operation timestamps and asynchronous file flush

## Which updates share a timestamp?

A logical NTFS operation samples UTC once for the MFT change time. When the file is dirty, both the standard-information writer and the filename updater consult that operation. Creation, access and modification times follow their existing rules. The formatter uses its own mount context during bootstrap. [Operation context](../Library/DiscUtils.Ntfs/NtfsTransaction.cs) · [Metadata writers](../Library/DiscUtils.Ntfs/File.cs)

Each `NtfsContext` owns a distinct identity object. An immutable operation holds only this object and the timestamp, so a captured operation can outlive its scope without keeping the filesystem or disk stream alive. An `AsyncLocal` carries the active operation across an await. Entering the active mount reuses the operation. Entering another mount installs a fresh operation and lexical disposal restores the previous binding, including during exception and cancellation unwinding. Thus A → B → A creates three operations, and unwinding restores B and then the original A. A metadata writer consults the active operation only when the mount identities match. [Mount identity](../Library/DiscUtils.Ntfs/NtfsContext.cs)

A child task started inside the scope inherits its immutable timestamp, even if it runs after the parent's scope exits. Rebinding in one execution context leaves its siblings' bindings intact. Independently initiated operations start with their caller's binding. Filesystems and streams retain their existing concurrency limits. A timestamp scope provides neither locking nor rollback. [Context regressions](../Tests/LibraryTests/Ntfs/OperationContextTest.cs)

The public directory, file and filesystem-entry iterators perform lazy lookups. Keep operation scopes inside individual steps if a future step needs one. A consumer can run arbitrary code, stop early, or resume the enumerator in another execution context after any yield. [Enumeration](../Library/DiscUtils.Ntfs/NtfsFileSystem.cs)

## Which cursor operations need a scope?

An ordinary attribute stream sets its position in `BufferStream`. Seek uses the same position and, for an end-relative seek, the length in the current attribute record. Neither requires backing I/O. The NTFS file wrapper therefore skips scope entry for these two operations when the stream was constructed on the built-in attribute path. A reparse handler can return its own stream, including one with overridden cursor methods. Its position and seek callbacks retain the mount scope. [Stream selection](../Library/DiscUtils.Ntfs/File.cs) · [Cursor tests](../Tests/LibraryTests/Ntfs/CursorOperationTest.cs)

Reads retain the scope because they can reach caller-supplied storage or decompression code. Even simple path queries such as length and attributes can read an uncached directory index or MFT record. Mutation, flush, disposal and formatter scopes continue to cover their metadata work. On .NET 11, Release, with a memory-backed volume, median built-in position assignment fell from 147 to 10 ns and end-relative seek from 154 to 15 ns. Both eliminated 104 managed bytes per root operation. Setting the position and reading 32 resident bytes still establishes one read scope and fell from 208 to 104 bytes. These measurements describe the in-memory workload.

## What happens before a read, write or clear?

Both NTFS file wrappers validate access before write preparation. The inner wrapper also checks the requested access and mount writability when used directly. A valid pre-canceled read, write or clear returns a canceled operation carrying the caller's token before data access, residency conversion, dirtying or buffer rental. Valid empty writes and clears leave the position, allocation, initialized length and prior dirty state intact, including beyond EOF. A later successful flush or close still performs its ordinary metadata update. Open-time truncation on a writable volume can initialize a nonempty attribute with a separate write handle before returning the requested read handle. [Entry tests](../Tests/LibraryTests/Ntfs/OperationEntryTest.cs)

Array ranges are checked without signed addition overflow. The outer array write checks for disposal before validating the slice. The inherited array read validates its slice first. Negative clear counts are rejected before allocation. The default `SparseStream` and `Buffer` memory operations honor pre-cancellation and otherwise call the existing synchronous span overrides inline. Nonempty generic async clear continues to use virtual asynchronous write with zero-filled data. [Fallback tests](../Tests/LibraryTests/Streams/AsyncFallbackTest.cs)

Logical and raw attribute buffers check pre-cancellation at entry. Sparse allocation ownership, initialized holes, bitmap write/flush interruption and compressed-unit recovery still require G4. Public asynchronous forwarding and specialized sparse clear belong to G5, and ordinary shared-buffer flush to G6.

## When does FlushAsync publish metadata?

On a writable mount, `NtfsFileStream.FlushAsync` validates the handle and returns a canceled task carrying the caller's token if cancellation has already been requested. It then enters the file's mount scope and awaits the ordinary inner flush with that token. A fault or cancellation from the inner flush leaves publication pending. On success it completes the same synchronous metadata update as `Flush`, even if the token has since been canceled. [File stream](../Library/DiscUtils.Ntfs/NtfsFileStream.cs)

A dirty handle updates modification and access times. A clean handle updates access time and preserves modification time. Both refresh the opening filename, its parent index entry and the file's MFT record. Directory sizes describe the unnamed data stream, including when a named stream was open. The handle clears its dirty flag after publication completes. Pre-close remount tests confirm retry after a write rejected before acceptance at the first metadata write, the parent record or the child record. Recovery after a partially accepted multi-record write remains unqualified. [Flush regressions](../Tests/LibraryTests/Ntfs/AsyncFlushTest.cs)

An independent reader of a backing-image snapshot can observe published metadata. Persistence across power loss depends on the backing storage and its durability barriers. Persistent journal replay has a separate write and flush order. [Replay durability](ntfs-journal-replay-durability.md)
