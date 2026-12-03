using Cntryl.Cassie.Commands;

namespace Cntryl.Cassie.Connection;

/// <summary>Adapts a one-pass row source to a readable binary COPY stream.</summary>
internal sealed class CassieBinaryCopyStream<T>(
    IAsyncEnumerable<T> rows,
    int[] typeOids,
    Action<T, CassieBinaryCopyRow> writeRow
) : Stream
{
    private static readonly byte[] Header = [.. "PGCOPY\n"u8, 255, 13, 10, 0, 0, 0, 0, 0, 0, 0, 0, 0];
    private static readonly byte[] Trailer = [255, 255];
    private readonly CassieBinaryCopyRow _writer = new(typeOids);
    private IAsyncEnumerator<T>? _enumerator;
    private ReadOnlyMemory<byte> _pending = Header;
    private bool _finished;
    private bool _disposed;

    public override bool CanRead => !_disposed;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default
    )
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var written = 0;

        while (written < buffer.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (_pending.IsEmpty)
            {
                if (_finished)
                {
                    break;
                }

                _enumerator ??= rows.GetAsyncEnumerator(cancellationToken);

                if (await _enumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    _pending = _writer.Encode(_enumerator.Current, writeRow);
                }
                else
                {
                    // Cleanup is part of consuming the source. Do it before the server can commit COPY.
                    await DisposeRowsAsync().ConfigureAwait(false);
                    _writer.Clear();
                    _pending = Trailer;
                    _finished = true;
                }
            }

            var count = Math.Min(buffer.Length - written, _pending.Length);
            _pending[..count].CopyTo(buffer[written..]);
            _pending = _pending[count..];
            written += count;
        }

        return written;
    }

    public override async ValueTask DisposeAsync()
    {
        _disposed = true;
        _pending = default;
        _writer.Clear();

        try
        {
            await DisposeRowsAsync().ConfigureAwait(false);
        }
        finally
        {
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal async ValueTask DisposeAfterFailedCopyAsync()
    {
        try
        {
            await DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or AccessViolationException))
        {
            // Preserve the failure that caused COPY to abort if source cleanup also fails.
        }
    }

    private async ValueTask DisposeRowsAsync()
    {
        if (_enumerator is { } enumerator)
        {
            _enumerator = null;
            await enumerator.DisposeAsync().ConfigureAwait(false);
        }
    }

    public override void Flush()
    {
        throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException();
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        throw new NotSupportedException();
    }

    public override void SetLength(long value)
    {
        throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException();
    }
}
