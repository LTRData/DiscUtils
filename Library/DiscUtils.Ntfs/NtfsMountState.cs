using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace DiscUtils.Ntfs;

internal sealed class NtfsMountState
{
    private IOException _failure;

    internal bool IsFaulted => Volatile.Read(ref _failure) != null;

    // The operation may identify an attribute or range. Only the first report is retained.
    internal void SetFault(string operation, Exception cause)
    {
        if (cause == null)
            throw new ArgumentNullException(nameof(cause));

        Interlocked.CompareExchange(ref _failure,
            new IOException($"The NTFS mount is structurally faulted during {operation}.", cause), null);
    }

    internal bool IsFaultRejection(IOException error) =>
        error.InnerException != null && ReferenceEquals(error.InnerException, Volatile.Read(ref _failure));

    internal IEnumerable<T> GuardEnumeration<T>(IEnumerable<T> source)
    {
        ThrowIfFaulted();
        using var iterator = source.GetEnumerator();
        while (true)
        {
            ThrowIfFaulted();
            if (!iterator.MoveNext())
                yield break;
            yield return iterator.Current;
        }
    }

    internal void ThrowIfFaulted()
    {
        if (Volatile.Read(ref _failure) is { } failure)
            ThrowFailure(failure);
    }

    private static void ThrowFailure(IOException failure) => throw new IOException(failure.Message, failure);
}
