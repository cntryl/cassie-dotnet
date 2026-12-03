using System.Text;

namespace Cntryl.Cassie.Data;

/// <summary>Decodes one sequential UTF-8 field and invalidates buffered characters when its row advances.</summary>
internal sealed class SequentialFieldTextReader(SequentialFieldStream stream) : TextReader
{
    private readonly StreamReader _reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
    private long _position;

    public override int Peek()
    {
        stream.EnsureAvailable();
        return _reader.Peek();
    }

    public override int Read()
    {
        stream.EnsureAvailable();
        var character = _reader.Read();
        _position += character >= 0 ? 1 : 0;
        return character;
    }

    public override int Read(char[] buffer, int index, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return Read(buffer.AsSpan(index, count));
    }

    public override int Read(Span<char> buffer)
    {
        stream.EnsureAvailable();
        var count = _reader.Read(buffer);
        _position += count;
        return count;
    }

    public override Task<int> ReadAsync(char[] buffer, int index, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return ReadAsync(buffer.AsMemory(index, count)).AsTask();
    }

    public override async ValueTask<int> ReadAsync(Memory<char> buffer, CancellationToken cancellationToken = default)
    {
        stream.EnsureAvailable();
        var count = await _reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        _position += count;
        return count;
    }

    internal long ReadAt(long offset, Span<char> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        if (offset < _position)
        {
            throw new InvalidOperationException("A sequential field cannot be read at an earlier character offset.");
        }

        Span<char> skipped = stackalloc char[256];

        while (_position < offset)
        {
            if (Read(skipped[..(int)Math.Min(offset - _position, skipped.Length)]) == 0)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }
        }

        return ReadBlock(destination);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _reader.Dispose();
        }

        base.Dispose(disposing);
    }
}
