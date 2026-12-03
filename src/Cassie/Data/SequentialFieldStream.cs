using System.Buffers;
using Cntryl.Cassie.Protocol;

namespace Cntryl.Cassie.Data;

/// <summary>A forward-only view of the current sequential field, optionally decoding hex bytea.</summary>
internal sealed class SequentialFieldStream(SequentialDataRow row, int generation, int length, bool hex) : Stream
{
    private const int HexBufferSize = 4096;
    private byte[]? _encoded;
    private byte? _carry;
    private int _position;
    private bool _prefixRead;
    private bool _disposed;

    internal bool Matches(SequentialDataRow source)
    {
        return ReferenceEquals(row, source) && row.IsCurrent(generation);
    }

    public override bool CanRead => !_disposed && row.IsCurrent(generation);
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => length;

    public override long Position
    {
        get => _position;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        EnsureAvailable();

        if (buffer.IsEmpty)
        {
            return 0;
        }

        if (!hex)
        {
            var read = row.ReadField(generation, buffer);
            _position += read;
            return read;
        }

        EnsureHexPrefix();
        var encoded = GetHexBuffer();
        var start = PrefixCarry(encoded);
        var count = row.ReadField(generation, encoded.AsSpan(start, HexReadSize(buffer.Length, start)));

        if (start + count == 1)
        {
            count += row.ReadField(generation, encoded.AsSpan(1, 1));
        }

        return DecodeHex(encoded.AsSpan(0, start + count), buffer);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        EnsureAvailable();
        cancellationToken.ThrowIfCancellationRequested();

        if (buffer.IsEmpty)
        {
            return 0;
        }

        if (!hex)
        {
            var read = await row.ReadFieldAsync(generation, buffer, cancellationToken).ConfigureAwait(false);
            _position += read;
            return read;
        }

        await EnsureHexPrefixAsync(cancellationToken).ConfigureAwait(false);
        var encoded = GetHexBuffer();
        var start = PrefixCarry(encoded);
        var count = await row.ReadFieldAsync(generation, encoded.AsMemory(start, HexReadSize(buffer.Length, start)),
            cancellationToken).ConfigureAwait(false);

        if (start + count == 1)
        {
            count += await row.ReadFieldAsync(generation, encoded.AsMemory(1, 1), cancellationToken)
                .ConfigureAwait(false);
        }

        return DecodeHex(encoded.AsSpan(0, start + count), buffer.Span);
    }

    internal long ReadAt(long offset, Span<byte> buffer)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        EnsureAvailable();

        if (offset < _position)
        {
            throw new InvalidOperationException("A sequential field cannot be read at an earlier byte offset.");
        }

        Span<byte> skipped = stackalloc byte[256];

        while (_position < Math.Min(offset, length))
        {
            if (Read(skipped[..(int)Math.Min(offset - _position, skipped.Length)]) == 0)
            {
                return 0;
            }
        }

        var copied = 0;

        while (copied < buffer.Length)
        {
            var read = Read(buffer[copied..]);

            if (read == 0)
            {
                break;
            }

            copied += read;
        }

        return copied;
    }

    internal void EnsureAvailable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!row.IsCurrent(generation))
        {
            throw new InvalidOperationException("The reader has advanced past this field.");
        }
    }

    private byte[] GetHexBuffer()
    {
        return _encoded ??= new byte[HexBufferSize];
    }

    private int PrefixCarry(byte[] buffer)
    {
        if (_carry is not { } carry)
        {
            return 0;
        }

        buffer[0] = carry;
        return 1;
    }

    private static int HexReadSize(int targetSize, int start)
    {
        return (Math.Min(targetSize, HexBufferSize / 2) * 2) - start;
    }

    private int DecodeHex(ReadOnlySpan<byte> encoded, Span<byte> destination)
    {
        var complete = encoded.Length & ~1;
        _carry = complete < encoded.Length ? encoded[^1] : null;

        if (Convert.FromHexString(encoded[..complete], destination, out _, out var count) != OperationStatus.Done)
        {
            throw new FormatException("Cassie returned bytea outside the supported hex format.");
        }

        _position += count;
        return count;
    }

    private void EnsureHexPrefix()
    {
        if (_prefixRead)
        {
            return;
        }

        var header = GetHexBuffer().AsSpan(0, 2);
        var first = row.ReadField(generation, header);

        if (first == 1)
        {
            _ = row.ReadField(generation, header[1..]);
        }

        ConfirmHexPrefix(header);
    }

    private async ValueTask EnsureHexPrefixAsync(CancellationToken cancellationToken)
    {
        if (_prefixRead)
        {
            return;
        }

        var header = GetHexBuffer().AsMemory(0, 2);
        var first = await row.ReadFieldAsync(generation, header, cancellationToken).ConfigureAwait(false);

        if (first == 1)
        {
            _ = await row.ReadFieldAsync(generation, header[1..], cancellationToken).ConfigureAwait(false);
        }

        ConfirmHexPrefix(header.Span);
    }

    private void ConfirmHexPrefix(ReadOnlySpan<byte> header)
    {
        if (!header.SequenceEqual("\\x"u8))
        {
            throw new FormatException("Cassie returned bytea outside the supported hex format.");
        }

        _prefixRead = true;
    }

    public override void Flush()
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

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        base.Dispose(disposing);
    }
}
