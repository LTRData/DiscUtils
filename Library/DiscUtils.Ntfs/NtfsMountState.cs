using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace DiscUtils.Ntfs;

internal sealed class NtfsMountState
{
    private IOException _failure;
    private readonly Dictionary<FileRecordReference, Dictionary<NtfsAttribute, int>> _openFiles = [];

    internal bool IsClosed { get; private set; }

    internal bool IsUnavailable => IsClosed || IsFaulted;

    internal void Close()
    {
        IsClosed = true;
        _openFiles.Clear();
    }

    internal void CheckCanUnlink(FileRecordReference file, int remainingNames)
    {
        if (remainingNames == 0 && _openFiles.ContainsKey(file))
        {
            throw new IOException("Cannot remove the final link to an open NTFS file.");
        }
    }

    internal void CheckCanRemoveAttribute(FileRecordReference file, NtfsAttribute attribute)
    {
        if (_openFiles.TryGetValue(file, out var attributes) &&
            (attributes.ContainsKey(attribute) || attribute.Type == AttributeType.StandardInformation))
        {
            throw new IOException("Cannot remove an NTFS attribute in use by an open stream.");
        }
    }

    // Only public stream factories take leases. Internal metadata I/O uses the
    // normal attribute streams without taking ownership of a namespace link.
    internal IDisposable Acquire(FileRecordReference file, NtfsAttribute attribute)
    {
        ThrowIfFaulted();
        if (!_openFiles.TryGetValue(file, out var attributes))
        {
            _openFiles.Add(file, attributes = []);
        }

        attributes.TryGetValue(attribute, out var count);
        attributes[attribute] = count + 1;
        return new OpenLease(this, file, attribute);
    }

    private void Release(FileRecordReference file, NtfsAttribute attribute)
    {
        if (!_openFiles.TryGetValue(file, out var attributes))
        {
            return;
        }

        if (attributes[attribute] > 1)
        {
            attributes[attribute]--;
        }
        else
        {
            attributes.Remove(attribute);
            if (attributes.Count == 0)
            {
                _openFiles.Remove(file);
            }
        }
    }

    private sealed class OpenLease(NtfsMountState state, FileRecordReference file, NtfsAttribute attribute) : IDisposable
    {
        private NtfsMountState _state = state;

        public void Dispose()
        {
            var owner = _state;
            _state = null;
            owner?.Release(file, attribute);
        }
    }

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

    internal IEnumerable<T> GuardEnumeration<T>(IEnumerable<T> source, Action validate = null)
    {
        ThrowIfFaulted();
        validate?.Invoke();
        using var iterator = source.GetEnumerator();
        while (true)
        {
            ThrowIfFaulted();
            validate?.Invoke();
            if (!iterator.MoveNext())
                yield break;
            yield return iterator.Current;
        }
    }

    // A structural fault remains the first cause even after the mount is closed.
    internal void ThrowIfFaulted()
    {
        if (Volatile.Read(ref _failure) is { } failure)
            ThrowFailure(failure);

        if (IsClosed)
        {
            throw new ObjectDisposedException(nameof(NtfsFileSystem));
        }
    }

    private static void ThrowFailure(IOException failure) => throw new IOException(failure.Message, failure);
}
