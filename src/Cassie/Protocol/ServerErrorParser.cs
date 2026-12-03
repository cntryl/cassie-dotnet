namespace Cntryl.Cassie.Protocol;

/// <summary>Parses an ErrorResponse payload into a <see cref="CassieException" />.</summary>
internal static class ServerErrorParser
{
    private const string FallbackMessage = "Cassie returned an error without a message.";

    /// <summary>Checks a SQLSTATE without decoding error messages or other server-provided text.</summary>
    public static bool HasSqlState(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> expected)
    {
        var matches = false;

        while (!payload.IsEmpty && payload[0] != 0)
        {
            var tag = payload[0];
            payload = payload[1..];
            var end = payload.IndexOf((byte)0);

            if (end < 0)
            {
                return false;
            }


            if (tag == (byte)'C')
            {
                matches = payload[..end].SequenceEqual(expected);
            }


            payload = payload[(end + 1)..];
        }

        return !payload.IsEmpty && matches;
    }

    public static CassieException Parse(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        Dictionary<byte, string> fields = [];
        var offset = 0;

        while (offset < payload.Length && payload[offset] != 0)
        {
            var field = payload[offset++];
            fields[field] = PgPayload.ReadCString(payload, ref offset);
        }


        return new CassieException(
            fields.GetValueOrDefault((byte)'M') ?? FallbackMessage,
            fields.GetValueOrDefault((byte)'C'),
            severity: fields.GetValueOrDefault((byte)'V') ?? fields.GetValueOrDefault((byte)'S'),
            detail: fields.GetValueOrDefault((byte)'D'),
            hint: fields.GetValueOrDefault((byte)'H'),
            position: fields.GetValueOrDefault((byte)'P'),
            schemaName: fields.GetValueOrDefault((byte)'s'),
            tableName: fields.GetValueOrDefault((byte)'t'),
            columnName: fields.GetValueOrDefault((byte)'c'),
            constraintName: fields.GetValueOrDefault((byte)'n'),
            file: fields.GetValueOrDefault((byte)'F'),
            line: fields.GetValueOrDefault((byte)'L'),
            routine: fields.GetValueOrDefault((byte)'R'));
    }
}
