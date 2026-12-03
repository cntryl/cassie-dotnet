using System.Buffers.Binary;

namespace Cntryl.Cassie.Protocol;

/// <summary>Messages exchanged outside the normal tagged-frame flow: TLS request, startup, and cancel request.</summary>
internal static class SessionMessages
{
    public const int ProtocolVersion3 = 196608;
    public const int ProtocolVersion32 = 196610;
    private const int SslRequestCode = 80877103;
    private const int CancelRequestCode = 80877102;

    public static byte[] SslRequest()
    {
        var packet = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(packet, packet.Length);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(4), SslRequestCode);
        return packet;
    }

    public static byte[] CancelRequest(int backendProcessId, ReadOnlySpan<byte> backendSecretKey)
    {
        var packet = new byte[12 + backendSecretKey.Length];
        BinaryPrimitives.WriteInt32BigEndian(packet, packet.Length);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(4), CancelRequestCode);
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(8), backendProcessId);
        backendSecretKey.CopyTo(packet.AsSpan(12));
        return packet;
    }

    public static bool IsBackendKeyDataLengthValid(int protocolVersion, int length)
    {
        return protocolVersion == ProtocolVersion32 ? length is >= 8 and <= 260 : length == 8;
    }

    public static void ValidateNegotiatedVersion(ReadOnlySpan<byte> payload, int requested)
    {
        if (payload.Length < 8)
        {
            throw new IOException("Invalid pgwire protocol negotiation frame.");
        }


        if (BinaryPrimitives.ReadInt32BigEndian(payload) != requested)
        {
            throw new NotSupportedException($"Cassie did not accept the required pgwire version 3.{requested & 0xffff}.");
        }


        if (payload.Length != 8 || BinaryPrimitives.ReadInt32BigEndian(payload[4..]) != 0)
        {
            throw new IOException("Cassie rejected pgwire startup options.");
        }
    }

    public static byte[] Startup(
        string user,
        string database,
        string applicationName,
        string options,
        int protocolVersion = ProtocolVersion3
    )
    {
        using MemoryStream body = new();
        PgWriter.WriteInt32(body, protocolVersion);
        PgWriter.WriteCString(body, "user");
        PgWriter.WriteCString(body, user);
        PgWriter.WriteCString(body, "database");
        PgWriter.WriteCString(body, database);
        PgWriter.WriteCString(body, "client_encoding");
        PgWriter.WriteCString(body, "UTF8");
        PgWriter.WriteCString(body, "application_name");
        PgWriter.WriteCString(body, applicationName);

        if (options.Length > 0)
        {
            PgWriter.WriteCString(body, "options");
            PgWriter.WriteCString(body, options);
        }


        body.WriteByte(0);
        var packet = new byte[checked((int)body.Length + sizeof(int))];
        BinaryPrimitives.WriteInt32BigEndian(packet, packet.Length);
        body.GetBuffer().AsSpan(0, (int)body.Length).CopyTo(packet.AsSpan(sizeof(int)));
        return packet;
    }
}
