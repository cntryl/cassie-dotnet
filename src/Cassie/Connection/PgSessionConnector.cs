using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Cntryl.Cassie.Protocol;

namespace Cntryl.Cassie.Connection;

/// <summary>Opens a new physical session: TCP connect, optional TLS, startup, and authentication.</summary>
internal static class PgSessionConnector
{
    private const int AuthenticationOk = 0;
    private const int AuthenticationCleartextPassword = 3;
    private const string RejectedStartup = "Cassie rejected the connection during startup.";

    public static async Task<PgSession> ConnectAsync(
        CassieConnectionStringBuilder settings,
        string password,
        bool redactStartupErrors,
        bool synchronous,
        TimeProvider clock,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(settings);
        PgSession session = new(new DateStyleTracker(), clock.GetTimestamp());

        try
        {
            await session.ConnectAsync(settings.Host, settings.Port, synchronous, cancellationToken)
                .ConfigureAwait(false);

            if (settings.SslMode != CassieSslMode.Disable)
            {
                if (synchronous)
                {
                    session.UseStream(TlsNegotiator.NegotiateBlocking(session.Stream, settings, cancellationToken));
                }
                else
                {
                    session.UseStream(await TlsNegotiator.NegotiateAsync(session.Stream, settings, cancellationToken)
                        .ConfigureAwait(false));
                }
            }

            // Buffer only once the final transport is in place: TLS negotiation must see the raw socket bytes.

            session.UseStream(new ReadBufferedStream(session.Stream) { Synchronous = synchronous });

            var protocolVersion = settings.WireProtocolVersion;
            await session.Stream
                .WriteAsync(
                    SessionMessages.Startup(settings.Username, settings.Database, settings.ApplicationName,
                        settings.Options, protocolVersion), cancellationToken).ConfigureAwait(false);
            var (serverVersion, processId, secretKey, supportsTraceContext) =
                await AuthenticateAsync(session.Stream, password, redactStartupErrors, session.DateStyle, protocolVersion,
                        cancellationToken)
                    .ConfigureAwait(false);
            session.Identify(serverVersion, processId, secretKey, supportsTraceContext);
            session.DateStyle.CompleteStartup();
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<(string ServerVersion, int ProcessId, ReadOnlyMemory<byte> SecretKey, bool TraceContext)>
        AuthenticateAsync(
        Stream stream,
        string password,
        bool redactStartupErrors,
        DateStyleTracker dateStyle,
        int protocolVersion,
        CancellationToken cancellationToken
    )
    {
        var authenticated = false;
        var serverVersion = string.Empty;
        var processId = 0;
        ReadOnlyMemory<byte> secretKey = default;
        var supportsTraceContext = false;

        while (true)
        {
            var (tag, payload) = await PgFraming.ReadBackendFrameAsync(stream, cancellationToken).ConfigureAwait(false);

            switch (tag)
            {
                case BackendMessage.Authentication:
                    authenticated |= await HandleAuthenticationAsync(stream, password, payload, cancellationToken)
                        .ConfigureAwait(false);
                    break;
                case BackendMessage.ParameterStatus:
                    var (name, value) = ParameterStatusMessage.Parse(payload);
                    if (name == "server_version")
                    {
                        serverVersion = value;
                    }
                    else if (name == "cassie_traceparent")
                    {
                        supportsTraceContext = value == "1";
                    }

                    dateStyle.ApplyParameterStatus(name, value);
                    break;
                case BackendMessage.BackendKeyData:
                    if (!SessionMessages.IsBackendKeyDataLengthValid(protocolVersion, payload.Length))
                    {
                        throw new IOException("Invalid backend key data frame.");
                    }

                    processId = BinaryPrimitives.ReadInt32BigEndian(payload);
                    secretKey = payload.AsMemory(sizeof(int));
                    break;
                case BackendMessage.NegotiateProtocolVersion:
                    SessionMessages.ValidateNegotiatedVersion(payload, protocolVersion);
                    break;
                case BackendMessage.ErrorResponse:
                    throw redactStartupErrors ? ParseRedactedStartupError(payload) :
                        ServerErrorParser.Parse(payload).SetOutcome(CassieFailureOutcome.RejectedBeforeDispatch);
                case BackendMessage.ReadyForQuery:
                    if (!authenticated)
                    {
                        throw new IOException("The server became ready before authentication completed.");
                    }


                    if (protocolVersion == SessionMessages.ProtocolVersion32 && secretKey.IsEmpty)
                    {
                        throw new IOException("Cassie did not supply the required pgwire 3.2 cancellation key.");
                    }


                    return dateStyle.TryObserveReadyForQuery(payload)
                        ? (serverVersion, processId, secretKey, supportsTraceContext)
                        : throw new IOException("Cassie returned an invalid ReadyForQuery transaction status.");
            }
        }
    }

    private static Exception ParseRedactedStartupError(byte[] payload)
    {
        return ServerErrorParser.HasSqlState(payload, "53300"u8)
            ? new CassieException(RejectedStartup, "53300").SetOutcome(CassieFailureOutcome.RejectedBeforeDispatch)
            : new IOException(RejectedStartup);
    }

    /// <summary>Answers an authentication request; returns true once the server reports success.</summary>
    private static async Task<bool> HandleAuthenticationAsync(
        Stream stream,
        string password,
        byte[] payload,
        CancellationToken cancellationToken
    )
    {
        if (payload.Length != 4)
        {
            throw new IOException("Invalid authentication frame from server.");
        }

        var method = BinaryPrimitives.ReadInt32BigEndian(payload);

        if (method == AuthenticationOk)
        {
            return true;
        }


        if (method != AuthenticationCleartextPassword)
        {
            throw new NotSupportedException($"Cassie requested unsupported authentication method {method}.");
        }

        var passwordPayload = new byte[Encoding.UTF8.GetByteCount(password) + 1];
        _ = Encoding.UTF8.GetBytes(password, passwordPayload);

        try
        {
            await PgFraming
                .WriteFrontendFrameAsync(stream, FrontendMessage.PasswordMessage, passwordPayload, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordPayload);
        }


        return false;
    }
}
