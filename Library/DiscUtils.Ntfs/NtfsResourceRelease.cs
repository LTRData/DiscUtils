using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.ExceptionServices;

namespace DiscUtils.Ntfs;

// Collect close failures when each independent owner must get its release attempt.
internal sealed class NtfsResourceRelease(NtfsMountState state)
{
    private List<Exception> _errors;

    internal void Close(IDisposable resource)
    {
        if (resource != null)
        {
            Attempt(resource.Dispose);
        }
    }

    internal void Attempt(Action release)
    {
        try
        {
            release();
        }
        catch (IOException error) when (state.IsFaultRejection(error)) { }
        catch (Exception error)
        {
            (_errors ??= []).Add(error);
        }
    }

    internal void ThrowIfFailed()
    {
        if (_errors?.Count == 1)
            ExceptionDispatchInfo.Capture(_errors[0]).Throw();
        if (_errors != null)
            throw new AggregateException("Errors releasing NTFS mount resources", _errors);
    }
}
