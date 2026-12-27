using DiscUtils.Streams;
using DiscUtils.Streams.Compatibility;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace DiscUtils.Ext;

/// <summary>Verify requested data against the recorded root. Allocation and sparse coverage
/// remain projections of the visible file, independent of the hidden Merkle tree.</summary>
internal sealed class VerityBuffer(Context context, ExtentsFileBuffer storage, VerityDescriptor descriptor) : DiscUtils.Streams.Buffer
{
    // A single mount-wide observation. Keep the resident path through a first miss,
    // without retaining earlier visits or the file that supplied the descriptor.
    internal sealed class Visit(VerityDescriptor descriptor, long block, Snapshot resident)
    {
        internal Snapshot Resident { get; } = resident;

        internal bool IsRepeat(VerityDescriptor other, long bottom)
            => descriptor == other && block == bottom;
    }

    internal sealed class Snapshot(VerityDescriptor descriptor, long block, byte[] units)
    {
        internal int FirstSharedLevel(VerityDescriptor other, long bottom, int fanout)
        {
            if (descriptor != other)
            {
                return int.MaxValue;
            }

            var level = 0;
            for (var previous = block; previous != bottom; previous /= fanout)
            {
                bottom /= fanout;
                level++;
            }

            return level;
        }

        internal bool MatchesUnit(int level, ReadOnlySpan<byte> fresh)
            => fresh.SequenceEqual(units.AsSpan(level * fresh.Length, fresh.Length));
    }

    public override bool CanRead => true;

    public override bool CanWrite => false;

    public override long Capacity => storage.Capacity;

    public override IEnumerable<StreamExtent> GetExtentsInRange(long start, long count)
        => storage.GetExtentsInRange(start, count);

    public override void SetCapacity(long value) => throw new NotSupportedException();

    public override void Write(long pos, ReadOnlySpan<byte> buffer) => throw new NotSupportedException();

    public override int Read(long pos, Span<byte> buffer)
    {
        var total = 0;
        foreach (var (source, bytes) in ReadSteps(pos, buffer.Length, CancellationToken.None))
        {
            if (source != null)
            {
                source.ReadExactly(bytes.Span);
            }
            else
            {
                bytes.Span.CopyTo(buffer[total..]);
                total += bytes.Length;
            }
        }

        return total;
    }

    public override async ValueTask<int> ReadAsync(long pos, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        foreach (var (source, bytes) in ReadSteps(pos, buffer.Length, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source != null)
            {
                await source.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }
            else
            {
                bytes.CopyTo(buffer[total..]);
                total += bytes.Length;
            }
        }

        return total;
    }

    // A positioned source requests an exact fill of private scratch. A null source publishes
    // verified bytes. Both drivers complete the step before advancing or returning the rental.
    private IEnumerable<(Stream Source, Memory<byte> Bytes)> ReadSteps(long pos, int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (pos < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pos));
        }

        if (count == 0 || pos >= Capacity)
        {
            yield break;
        }

        var end = pos + Math.Min(count, Capacity - pos);
        var unit = descriptor.UnitSize;
        var width = descriptor.Root.Length;
        var fanout = unit / width;
        var depth = descriptor.Levels.Length;
        var eligible = depth > 0 && depth <= 32768 / unit && pos / unit == (end - 1) / unit;
        var previous = eligible ? context.LastVerityVisit : null;
        var shared = previous?.Resident?.FirstSharedLevel(descriptor, pos / unit / fanout, fanout) ?? int.MaxValue;
        var path = new long[depth];
        var cached = new long[depth];
        var prefix = descriptor.Salt.IsEmpty ? 0 : width * 2;
        var stride = prefix + unit;
        var tail = (int)(MathUtilities.RoundUp(Capacity, descriptor.BlockSize) - Capacity);
        using HashAlgorithm hash = width == 32 ? SHA256.Create() : SHA512.Create();
        var scratch = ArrayPool<byte>.Shared.Rent((depth * stride) + Math.Max(stride, tail));
        try
        {
            var first = true;
            while (pos < end)
            {
                token.ThrowIfCancellationRequested();
                var index = pos / unit;
                var start = index * unit;

                // Validate actual storage past EOF before publishing any part of the last
                // filesystem block. Entire units beyond EOF have no digest in the tree.
                if (tail != 0 && start >= Capacity + tail - descriptor.BlockSize)
                {
                    var padding = scratch.AsMemory(depth * stride, tail);
                    if (storage.PrepareVerityRead(Capacity, padding, false) is Stream source)
                    {
                        yield return (source, padding);
                    }

                    if (!BufferUtilities.IsAllZeros(padding.Span))
                    {
                        throw new IOException($"Nonzero ext verity padding after EOF at {Capacity}");
                    }

                    tail = 0;
                }

                for (var level = 0; level < depth; level++)
                {
                    path[level] = index;
                    index /= fanout;
                }

                // Multi-unit reads retain their own ascending path in scratch. For a single
                // unit, compare fresh blocks from the root down, including unused slots.
                var expected = descriptor.Root;
                for (var level = depth - 1; level >= 0; level--)
                {
                    token.ThrowIfCancellationRequested();
                    var block = path[level] / fanout;
                    var offset = level * stride;
                    var bytes = scratch.AsMemory(offset + prefix, unit);
                    if (first || cached[level] != block)
                    {
                        var address = checked(descriptor.Levels.Span[level] + (block * unit));
                        yield return (storage.PrepareVerityRead(address, bytes, true), bytes);
                        if (level < shared || !previous.Resident.MatchesUnit(level, bytes.Span))
                        {
                            // A changed ancestor invalidates reuse for every descendant.
                            shared = int.MaxValue;
                            if (!Matches(hash, scratch, offset, prefix, expected.Span))
                            {
                                throw new IOException($"Invalid ext verity tree digest at level {level}, block {block}");
                            }
                        }

                        cached[level] = block;
                    }

                    expected = bytes.Slice((int)(path[level] % fanout) * width, width);
                }

                first = false;
                var data = scratch.AsMemory((depth * stride) + prefix, unit);
                var visible = (int)Math.Min(unit, Capacity - start);
                if (storage.PrepareVerityRead(start, data[..visible], false) is Stream input)
                {
                    yield return (input, data[..visible]);
                }

                data.Span[visible..].Clear();
                if (!Matches(hash, scratch, depth * stride, prefix, expected.Span))
                {
                    throw new IOException($"Invalid ext verity data digest at block {start / unit}");
                }

                var next = Math.Min(end, start + unit);
                // Stage before copying, publish only when the driver has completed the copy.
                var visit = eligible ? NextVisit(previous, path[0] / fanout, shared == 0, scratch, prefix) : null;
                yield return (null, data.Slice((int)(pos - start), (int)(next - pos)));
                if (visit != null)
                {
                    context.LastVerityVisit = visit;
                }

                pos = next;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch, clearArray: true);
        }
    }

    private Visit NextVisit(Visit previous, long bottom, bool hit, byte[] scratch, int prefix)
    {
        if (previous == null || !previous.IsRepeat(descriptor, bottom))
        {
            return new Visit(descriptor, bottom, previous?.Resident);
        }

        if (hit)
        {
            return previous;
        }

        var unit = descriptor.UnitSize;
        var depth = descriptor.Levels.Length;
        var units = new byte[depth * unit];
        for (var level = 0; level < depth; level++)
        {
            Array.Copy(scratch, (level * (prefix + unit)) + prefix, units, level * unit, unit);
        }

        return new Visit(descriptor, bottom, new Snapshot(descriptor, bottom, units));
    }

    private bool Matches(HashAlgorithm hash, byte[] scratch, int offset, int prefix, ReadOnlySpan<byte> expected)
    {
        // Only nonempty salts contribute a compression block, including its zero padding.
        if (prefix != 0)
        {
            var salt = scratch.AsSpan(offset, prefix);
            salt.Clear();
            descriptor.Salt.Span.CopyTo(salt);
        }

        return expected.SequenceEqual(hash.ComputeHash(scratch, offset, prefix + descriptor.UnitSize));
    }
}