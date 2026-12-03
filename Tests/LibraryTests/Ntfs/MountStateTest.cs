using System;
using System.IO;
using DiscUtils.Ntfs;

namespace LibraryTests.Ntfs;

public class MountStateTest
{
    [Fact]
    public void FirstStructuralFailureBelongsToOneMount()
    {
        var mount = new NtfsContext();
        var other = new NtfsContext();
        var cause = new AggregateException(new IOException("write"), new IOException("cleanup"));

        using var operation = NtfsTransaction.Begin(other);
        mount.State.ThrowIfFaulted();
        mount.State.SetFault("bitmap release", cause);
        mount.State.SetFault("later report", new IOException());
        var error = Assert.Throws<IOException>(mount.State.ThrowIfFaulted);
        Assert.Contains("bitmap release", error.Message);
        Assert.Same(cause, error.InnerException!.InnerException);
        Assert.True(mount.State.IsFaulted);
        Assert.False(mount.ReadOnly);
        other.State.ThrowIfFaulted();
        Assert.NotNull(NtfsTransaction.CurrentFor(other));
    }
}
