using System;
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

    internal void ThrowIfFaulted()
    {
        if (Volatile.Read(ref _failure) is { } failure)
            throw new IOException(failure.Message, failure);
    }
}
