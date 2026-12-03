using System.Text;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Protocol;

namespace Cntryl.Cassie.Data;

public sealed partial class CassieDataReader
{
    private const int ByteaOid = 17;
    private readonly SequentialDataRow? _sequentialRow;
    private SequentialFieldStream? _fieldStream;
    private StreamReader? _fieldTextReader;
    private long _charactersRead;
    private bool _textReaderIssued;

    /// <inheritdoc />
    public override async Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_sequentialRow is null)
        {
            return IsDBNull(ordinal);
        }

        ValidateFieldPosition(ordinal);
        return await _sequentialRow.MoveToAsync(ordinal, cancellationToken).ConfigureAwait(false) == -1;
    }

    /// <inheritdoc />
    public override async Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_sequentialRow is not null)
        {
            ValidateFieldPosition(ordinal);

            if (await _sequentialRow.MoveToAsync(ordinal, cancellationToken).ConfigureAwait(false) >= 0)
            {
                _ = await _sequentialRow.MaterializeAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        return GetFieldValue<T>(ordinal);
    }

    private T RunSequential<TState, T>(TState state, Func<SequentialDataRow, TState, ValueTask<T>> read)
    {
        var entered = _session.EnterSynchronous();

        try
        {
            var pending = read(_sequentialRow!, state);
            return pending.IsCompletedSuccessfully ? pending.Result : SynchronousCall.Wait(pending.AsTask());
        }
        finally
        {
            if (entered)
            {
                _session.ExitSynchronous();
            }
        }
    }

    private Exception SequentialFailure(Exception exception, CancellationToken cancellationToken)
    {
        var failure = exception switch
        {
            _ when cancellationToken.IsCancellationRequested && CleanupDeadline.IsTransportFailure(exception) &&
                   exception is not OperationCanceledException =>
                new OperationCanceledException("The sequential read was canceled.", exception, cancellationToken),
            _ when !cancellationToken.IsCancellationRequested && _cancellation.IsTimeoutTransportFailure(exception) =>
                ReaderCancellation.CreateTimeoutException(exception),
            _ => exception
        };
        MarkOperationFailed(failure);
        return failure;
    }

    private long GetSequentialBytes(int ordinal, long offset, byte[]? buffer, int bufferOffset, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var destination = buffer is null ? default : SequentialDestination(buffer, bufferOffset, length);
        var fieldLength = GetFieldLength(ordinal);

        if (_sequentialRow!.IsMaterialized)
        {
            return CopyFieldData((byte[])GetValue(ordinal), offset, buffer, bufferOffset, length);
        }

        var valueLength = ByteaLength(ordinal, fieldLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(offset, valueLength);

        return buffer is null
            ? valueLength
            : OpenSequentialBinaryStream(ordinal, fieldLength).ReadAt(offset, destination);
    }

    private SequentialFieldStream OpenSequentialBinaryStream(int ordinal, int wireLength)
    {
        var length = ByteaLength(ordinal, wireLength);
        var hex = _formatCodes[ordinal] == 0;
        return OpenFieldStream(length, hex);
    }

    private int ByteaLength(int ordinal, int wireLength)
    {
        return (wireLength, _formatCodes[ordinal]) switch
        {
            ( < 0, _) => throw new InvalidCastException("The column does not contain binary data."),
            (_, 1) => wireLength,
            ( >= 2, _) when wireLength % 2 == 0 => (wireLength - 2) / 2,
            _ => throw new FormatException("Cassie returned bytea outside the supported hex format.")
        };
    }

    private bool CanStreamText(int ordinal)
    {
        var column = GetColumn(ordinal);
        return column.FormatCode == 0
            ? column.FieldType == typeof(string)
            : column.TypeOid is 18 or 19 or 25 or 114 or 1042 or 1043;
    }

    private StreamReader OpenSequentialTextReader(int wireLength)
    {
        if (wireLength < 0)
        {
            throw new InvalidCastException("The column does not contain text data.");
        }

        var stream = OpenFieldStream(wireLength, hex: false);
        return _fieldTextReader ??= new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
    }

    private long ReadSequentialChars(int wireLength, long offset, Span<char> destination)
    {
        if (_textReaderIssued)
        {
            throw new InvalidOperationException("Use the text reader to continue reading this sequential field.");
        }

        if (offset < _charactersRead)
        {
            throw new InvalidOperationException("A sequential field cannot be read at an earlier character offset.");
        }

        var reader = OpenSequentialTextReader(wireLength);
        Span<char> skipped = stackalloc char[256];

        while (_charactersRead < offset)
        {
            var read = reader.Read(skipped[..(int)Math.Min(offset - _charactersRead, skipped.Length)]);

            if (read == 0)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            _charactersRead += read;
        }

        var count = reader.ReadBlock(destination);
        _charactersRead += count;
        return count;
    }

    private SequentialFieldStream OpenFieldStream(int length, bool hex)
    {
        var row = _sequentialRow!;

        if (_fieldStream is { } existing && existing.Matches(row))
        {
            return existing;
        }

        ReleaseFieldStreams();
        _fieldStream = new SequentialFieldStream(row, row.OpenFieldStream(), length, hex);
        return _fieldStream;
    }

    private void ReleaseFieldStreams()
    {
        _fieldTextReader?.Dispose();
        _fieldTextReader = null;
        _fieldStream?.Dispose();
        _fieldStream = null;
        _charactersRead = 0;
        _textReaderIssued = false;
    }

    private static Span<T> SequentialDestination<T>(T[] buffer, int offset, int length)
    {
        return offset < 0 || length < 0 || offset > buffer.Length - length
            ? throw new ArgumentOutOfRangeException(nameof(offset))
            : buffer.AsSpan(offset, length);
    }
}
