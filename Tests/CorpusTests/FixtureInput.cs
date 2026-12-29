using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CorpusTests;

/// <summary>
/// Observe backing failures before a reader can translate or swallow them. Short reads and EOF remain ordinary results.
/// This wraps the raw compressed or plain file below the virtual disk and follows its ownership.
/// </summary>
internal sealed class FixtureInput(Stream source, Observation into) : Stream
{
    public override bool CanRead => source.CanRead;
    public override bool CanSeek => source.CanSeek;
    public override bool CanWrite => false;

    public override long Length
    {
        get
        {
            try
            {
                return source.Length;
            }
            catch (Exception e)
            {
                Record(e);
                throw;
            }
        }
    }

    public override long Position
    {
        get
        {
            try
            {
                return source.Position;
            }
            catch (Exception e)
            {
                Record(e);
                throw;
            }
        }
        set
        {
            try
            {
                source.Position = value;
            }
            catch (Exception e)
            {
                Record(e);
                throw;
            }
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        try
        {
            return source.Seek(offset, origin);
        }
        catch (Exception e)
        {
            Record(e);
            throw;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        try
        {
            return source.Read(buffer, offset, count);
        }
        catch (Exception e)
        {
            Record(e);
            throw;
        }
    }

    public override int Read(Span<byte> buffer)
    {
        try
        {
            return source.Read(buffer);
        }
        catch (Exception e)
        {
            Record(e);
            throw;
        }
    }

    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        try
        {
            return await source.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Record(e);
            throw;
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            return await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Record(e);
            throw;
        }
    }

    private void Record(Exception error) =>
        into.Record(FailureEvidence.From(error, "backing", into.Place.Operation, into.Place.Path) with { Kind = FailureKind.Backing });

    public override void Flush() => source.Flush();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            source.Dispose();
        }

        base.Dispose(disposing);
    }
}
