using System.Buffers;
using System.Buffers.Binary;
using Cntryl.Cassie.Types;

namespace Cntryl.Cassie.Commands;

/// <summary>Writes fields in destination column order during a binary COPY row projection.</summary>
internal sealed class CassieBinaryCopyRow
{
    private readonly ArrayBufferWriter<byte> _buffer = new();
    private readonly int[] _typeOids;
    private int _index;
    private bool _active;

    internal CassieBinaryCopyRow(int[] typeOids)
    {
        _typeOids = typeOids;
    }

    /// <summary>Writes a value using the destination column's binary codec. Null and DBNull write SQL NULL.</summary>
    internal void Write(object? value)
    {
        if (!_active)
        {
            throw new InvalidOperationException("The COPY row writer is valid only during the row projection.");
        }


        if (_index == _typeOids.Length)
        {
            throw new ArgumentException("The COPY row contains more fields than destination columns.", nameof(value));
        }

        if (value is null or DBNull)
        {
            WriteLength(-1);
        }
        else
        {
            var oid = _typeOids[_index];
            var payload = CassieParameterCodec.GetBinaryParameter(value, oid) ??
                          throw new ArgumentException(
                              $"The CLR type '{value.GetType().Name}' cannot be encoded for COPY field {_index + 1} (PostgreSQL OID {oid}).",
                              nameof(value));
            WriteLength(payload.Length);
            _buffer.Write(payload);
        }

        _index++;
    }

    internal ReadOnlyMemory<byte> Encode<T>(T row, Action<T, CassieBinaryCopyRow> writeRow)
    {
        _buffer.Clear();
        _index = 0;
        BinaryPrimitives.WriteInt16BigEndian(_buffer.GetSpan(sizeof(short)), checked((short)_typeOids.Length));
        _buffer.Advance(sizeof(short));
        _active = true;

        try
        {
            writeRow(row, this);
            return _index == _typeOids.Length
                ? _buffer.WrittenMemory
                : throw new ArgumentException("The COPY row contains fewer fields than destination columns.",
                    nameof(writeRow));
        }
        finally
        {
            _active = false;
        }
    }

    internal void Clear()
    {
        _buffer.Clear();
    }

    private void WriteLength(int length)
    {
        BinaryPrimitives.WriteInt32BigEndian(_buffer.GetSpan(sizeof(int)), length);
        _buffer.Advance(sizeof(int));
    }
}
