using Cntryl.Cassie.Data;
using Cntryl.Cassie.Protocol;

namespace Cntryl.Cassie.Connection;

/// <summary>Collects completion evidence on both the normal read and the cancellation drain.</summary>
internal sealed class TransactionCompletionReply(string request)
{
    private CassieTransactionOutcome _completion = CassieTransactionOutcome.Unconfirmed;
    private bool _hasCompletion;
    private bool _commitConflict;

    internal bool HasError { get; private set; }
    internal bool IsInvalid { get; private set; }

    internal CassieTransactionOutcome Outcome => IsInvalid ? CassieTransactionOutcome.Unconfirmed
        : _commitConflict ? CassieTransactionOutcome.RolledBack
        : _completion;

    internal void Observe(byte tag, byte[] payload)
    {
        switch (tag)
        {
            case BackendMessage.CommandComplete:
                IsInvalid |= _hasCompletion || HasError;
                _hasCompletion = true;
                _completion = payload.AsSpan() switch
                {
                    var bytes when bytes.SequenceEqual("ROLLBACK\0"u8) => CassieTransactionOutcome.RolledBack,
                    var bytes when request == "COMMIT" && bytes.SequenceEqual("COMMIT\0"u8) =>
                        CassieTransactionOutcome.Committed,
                    _ => CassieTransactionOutcome.Unconfirmed
                };
                IsInvalid |= _completion == CassieTransactionOutcome.Unconfirmed;
                break;
            case BackendMessage.ErrorResponse:
                IsInvalid |= HasError || _hasCompletion;
                HasError = true;
                _commitConflict = request == "COMMIT" &&
                    (ServerErrorParser.HasSqlState(payload, "40001"u8) ||
                     ServerErrorParser.HasSqlState(payload, "40P01"u8));
                break;
            case BackendMessage.ReadyForQuery:
            case BackendMessage.ParameterStatus:
            case BackendMessage.NoticeResponse:
            case BackendMessage.NotificationResponse:
                break;
            default:
                IsInvalid = true;
                break;
        }
    }
}
