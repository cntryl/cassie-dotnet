namespace Cntryl.Cassie.Protocol;

/// <summary>Parses an ErrorResponse payload into a <see cref="CassieException" />.</summary>
internal static class ServerErrorParser
{
    private const string FallbackMessage = "Cassie returned an error without a message.";

    /// <summary>Checks a SQLSTATE without decoding error messages or other server-provided text.</summary>
    public static bool HasSqlState(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> expected)
    {
        var matches = false;
        var hasSqlState = false;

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
                if (hasSqlState)
                {
                    return false;
                }

                hasSqlState = true;
                matches = payload[..end].SequenceEqual(expected);
            }


            payload = payload[(end + 1)..];
        }

        return payload.Length == 1 && matches;
    }

    public static CassieException Parse(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        Dictionary<byte, string> fields = [];
        var offset = 0;

        while (offset < payload.Length && payload[offset] != 0)
        {
            var field = payload[offset++];

            if (field == (byte)'C' && fields.ContainsKey(field))
            {
                throw new IOException("Cassie returned multiple SQLSTATE fields in one error response.");
            }

            fields[field] = PgPayload.ReadCString(payload, ref offset);
        }


        if (offset != payload.Length - 1)
        {
            throw new IOException("Cassie returned an invalid error response terminator.");
        }

        CassieException error = new(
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
        return error.SetOutcome(error.Kind is CassieFailureKind.OutcomeUncertain or CassieFailureKind.Connection
            or CassieFailureKind.Protocol ? CassieFailureOutcome.Unconfirmed : CassieFailureOutcome.StatementFailed);
    }
}
