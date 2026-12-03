using System.Data;
using Cntryl.Cassie.Data;
using Cntryl.Cassie.Protocol;
using Microsoft.Extensions.Logging;

namespace Cntryl.Cassie.Connection;

/// <summary>Adapts a connection's borrowed query stream to the reader's session contract.</summary>
internal sealed class ConnectionReaderSession(CassieConnection connection, PgSession session,
    Action<byte>? readyForQuery = null, Action<byte, byte[]>? observeFrame = null) : IReaderSession
{
    private SequentialDataRow? _sequentialRow;
    private readonly Guid _lease = connection.SessionIdentity;
    private readonly long _operation = connection.OperationSerial;

    public bool IsOpen => connection.State == ConnectionState.Open && connection.SessionIdentity == _lease;
    private bool OwnsOperation => IsOpen && connection.OperationSerial == _operation;

    public CassieDateStyle? DateStyle => session.DateStyle.Current;
    public int? VectorOid => session.VectorOid;
    public ILogger? Logger => connection.Logger;

    public SequentialDataRow EnableSequentialAccess(Func<Exception, CancellationToken, Exception> onFailure)
    {
        return _sequentialRow ??= new SequentialDataRow(session.Stream, () => OwnsOperation, AbortTransport, onFailure);
    }

    public ValueTask<(byte Tag, byte[] Payload)> ReadFrameAsync(RowPayloadBuffer? rowBuffer, CancellationToken cancellationToken)
    {
        var frame = _sequentialRow is null
            ? PgFraming.ReadBackendFrameAsync(session.Stream, rowBuffer, cancellationToken)
            : PgFraming.ReadSequentialFrameAsync(session.Stream, _sequentialRow, cancellationToken);
        return observeFrame is null ? frame : ObserveFrameAsync(frame, observeFrame);
    }

    private static async ValueTask<(byte Tag, byte[] Payload)> ObserveFrameAsync(
        ValueTask<(byte Tag, byte[] Payload)> frame,
        Action<byte, byte[]> observer
    )
    {
        var reply = await frame.ConfigureAwait(false);
        observer(reply.Tag, reply.Payload);
        return reply;
    }

    public Task<bool> CancelCurrentQueryAsync()
    {
        return connection.CancelCurrentQueryAsync(expectedOperation: _operation);
    }

    public void AbortTransport()
    {
        connection.AbortTransport(expectedOperation: _operation);
    }

    public ValueTask WritePortalPageAsync(ReadOnlyMemory<byte> frames, CancellationToken cancellationToken)
    {
        return session.WriteRawAsync(frames, cancellationToken);
    }

    public Task WriteExtendedSyncAsync(CancellationToken cancellationToken)
    {
        return session.WriteFrameAsync(FrontendMessage.Sync, [], cancellationToken);
    }

    public Task RejectCopyFromAsync()
    {
        return connection.RejectCopyFromAsync();
    }

    public void HandleParameterStatusMessage(byte[] payload)
    {
        if (OwnsOperation)
        {
            connection.HandleParameterStatusMessage(payload);
        }
    }

    public void HandleReadyForQuery(ReadOnlySpan<byte> payload)
    {
        if (!OwnsOperation)
        {
            throw new IOException("The reader no longer owns the connection.");
        }

        connection.HandleReadyForQuery(payload);
        readyForQuery?.Invoke(payload[0]);
    }

    public void ObserveCommandComplete(CommandTag tag)
    {
        if (OwnsOperation)
        {
            connection.ObserveCommandComplete(tag);
        }
    }

    public CleanupDeadline? StartCleanupDeadline()
    {
        return OwnsOperation ? new CleanupDeadline(session, connection.Clock) : null;
    }

    public Task ReaderClosedAsync(CleanupDeadline? drainDeadline)
    {
        return OwnsOperation ? connection.ReaderClosedAsync(drainDeadline) : Task.CompletedTask;
    }

    public Task CloseAsync()
    {
        return IsOpen ? connection.CloseAsync() : Task.CompletedTask;
    }

    public bool EnterSynchronous()
    {
        return IsOpen && connection.EnterSynchronous();
    }

    public void ExitSynchronous()
    {
        if (connection.SessionIdentity == _lease)
        {
            connection.ExitSynchronous();
        }
    }
}
