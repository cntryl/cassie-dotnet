using System.Buffers.Binary;

namespace Cntryl.Cassie.Protocol;

/// <summary>Tracks a DataRow on the transport without reading past the current field.</summary>
internal sealed class SequentialDataRow(
    Stream transport,
    Func<bool> ownsOperation,
    Action abortTransport,
    Func<Exception, CancellationToken, Exception> onFailure)
{
    private readonly byte[] _header = new byte[sizeof(int)];
    private readonly RowPayloadBuffer _valueBuffer = new();
    private byte[]? _skipBuffer;
    private byte[]? _cachedField;
    private int _rowBytesLeft;
    private int _fieldBytesLeft;
    private int _fieldLength;
    private int _ordinal = -1;
    private bool _active;
    private bool _streamOpened;

    internal int ColumnCount { get; private set; }
    internal bool IsMaterialized => _cachedField is not null;
    internal int Generation { get; private set; }

    internal bool IsCurrent(int generation)
    {
        return _active && generation == Generation && ownsOperation();
    }

    internal async ValueTask BeginAsync(int payloadLength, CancellationToken cancellationToken)
    {
        if (payloadLength < sizeof(short))
        {
            throw InvalidFrame("Truncated DataRow column count.", cancellationToken);
        }

        await ReadExactlyAsync(_header.AsMemory(0, sizeof(short)), cancellationToken).ConfigureAwait(false);
        ColumnCount = BinaryPrimitives.ReadInt16BigEndian(_header);

        if (ColumnCount < 0)
        {
            throw InvalidFrame("DataRow contained an invalid negative column count.", cancellationToken);
        }

        _active = true;
        _rowBytesLeft = payloadLength - sizeof(short);
        _ordinal = -1;
        _fieldBytesLeft = 0;
        InvalidateField();

        if (ColumnCount == 0)
        {
            ValidateEnd();
        }
    }

    internal async ValueTask<int> MoveToAsync(int ordinal, CancellationToken cancellationToken)
    {
        if (!_active || ordinal < _ordinal || ordinal >= ColumnCount)
        {
            throw new InvalidOperationException("The requested column is no longer available for sequential reading.");
        }

        while (_ordinal < ordinal)
        {
            await SkipFieldAsync(cancellationToken).ConfigureAwait(false);
            await ReadFieldHeaderAsync(cancellationToken).ConfigureAwait(false);
        }

        return _fieldLength;
    }

    internal async ValueTask<byte[]> MaterializeAsync(CancellationToken cancellationToken)
    {
        if (_streamOpened)
        {
            throw new InvalidOperationException("A sequential field cannot be read again after opening its stream.");
        }

        if (_cachedField is not null)
        {
            return _cachedField;
        }

        var buffer = _valueBuffer.GetBuffer(_fieldLength);
        await ReadExactlyAsync(buffer.AsMemory(0, _fieldLength), cancellationToken).ConfigureAwait(false);
        Consumed(_fieldLength);
        _cachedField = buffer;
        return buffer;
    }

    internal int OpenFieldStream()
    {
        if (_streamOpened || _cachedField is not null)
        {
            throw new InvalidOperationException("A sequential field can only be opened once.");
        }

        _streamOpened = true;
        return Generation;
    }

    internal int ReadField(int generation, Span<byte> buffer)
    {
        var count = ReadSize(generation, buffer.Length);

        if (count == 0)
        {
            return 0;
        }

        int read;

        try
        {
            read = transport.Read(buffer[..count]);
        }
        catch (Exception exception)
        {
            HandleReadFailure(exception, CancellationToken.None);
            throw;
        }

        return ConfirmRead(read, CancellationToken.None);
    }

    internal async ValueTask<int> ReadFieldAsync(int generation, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var count = ReadSize(generation, buffer.Length);

        if (count == 0)
        {
            return 0;
        }

        int read;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            read = await transport.ReadAsync(buffer[..count], cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            HandleReadFailure(exception, cancellationToken);
            throw;
        }

        return ConfirmRead(read, cancellationToken);
    }

    internal async ValueTask DrainAsync(CancellationToken cancellationToken)
    {
        if (!_active)
        {
            return;
        }

        await SkipFieldAsync(cancellationToken).ConfigureAwait(false);

        while (_ordinal + 1 < ColumnCount)
        {
            await ReadFieldHeaderAsync(cancellationToken).ConfigureAwait(false);
            await SkipFieldAsync(cancellationToken).ConfigureAwait(false);
        }

        ValidateEnd();
        _active = false;
        InvalidateField();
    }

    internal void Release()
    {
        _active = false;
        InvalidateField();
        _valueBuffer.Release();
        _skipBuffer = null;
    }

    private async ValueTask ReadFieldHeaderAsync(CancellationToken cancellationToken)
    {
        if (_rowBytesLeft < sizeof(int))
        {
            throw InvalidFrame("Truncated DataRow field length.", cancellationToken);
        }

        await ReadExactlyAsync(_header, cancellationToken).ConfigureAwait(false);
        _rowBytesLeft -= sizeof(int);
        _fieldLength = BinaryPrimitives.ReadInt32BigEndian(_header);

        if (_fieldLength < -1 || _fieldLength > _rowBytesLeft)
        {
            throw InvalidFrame("DataRow contained an invalid field length.", cancellationToken);
        }

        _ordinal++;
        _fieldBytesLeft = Math.Max(0, _fieldLength);
        InvalidateField();
        Consumed(0);
    }

    private async ValueTask SkipFieldAsync(CancellationToken cancellationToken)
    {
        while (_fieldBytesLeft != 0)
        {
            _skipBuffer ??= new byte[ReadBufferedStream.DefaultBufferSize];
            var count = Math.Min(_fieldBytesLeft, _skipBuffer.Length);
            await ReadExactlyAsync(_skipBuffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            Consumed(count);
        }
    }

    private async ValueTask ReadExactlyAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (!ownsOperation())
        {
            throw new InvalidOperationException("The reader no longer owns the connection.");
        }

        try
        {
            await transport.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            HandleReadFailure(exception, cancellationToken);
            throw;
        }
    }

    private void HandleReadFailure(Exception exception, CancellationToken cancellationToken)
    {
        abortTransport();
        var failure = onFailure(exception, cancellationToken);

        if (!ReferenceEquals(failure, exception))
        {
            throw failure;
        }
    }

    private int ReadSize(int generation, int requested)
    {
        return IsCurrent(generation)
            ? Math.Min(requested, _fieldBytesLeft)
            : throw new InvalidOperationException("The reader has advanced past this field.");
    }

    private int ConfirmRead(int read, CancellationToken cancellationToken)
    {
        if (read == 0)
        {
            throw InvalidFrame("Truncated DataRow value.", cancellationToken);
        }

        Consumed(read);
        return read;
    }

    private void Consumed(int count)
    {
        _rowBytesLeft -= count;
        _fieldBytesLeft -= count;

        if (_fieldBytesLeft == 0 && _ordinal + 1 == ColumnCount)
        {
            ValidateEnd();
        }
    }

    private void ValidateEnd()
    {
        if (_rowBytesLeft != 0)
        {
            throw InvalidFrame("DataRow payload contained trailing bytes.");
        }
    }

    private void InvalidateField()
    {
        Generation++;
        _cachedField = null;
        _streamOpened = false;
    }

    private Exception InvalidFrame(string message, CancellationToken cancellationToken = default)
    {
        abortTransport();
        return onFailure(new IOException(message), cancellationToken);
    }
}
