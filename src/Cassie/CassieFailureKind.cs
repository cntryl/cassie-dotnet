namespace Cntryl.Cassie;

/// <summary>Classifies a Cassie SQLSTATE for selecting a recovery policy.</summary>
public enum CassieFailureKind
{
    /// <summary>There is no dedicated classification for the error.</summary>
    Other,

    /// <summary>The server reported a resource limit or capacity rejection.</summary>
    Capacity,

    /// <summary>The server reported a serialization failure or a deadlock.</summary>
    TransactionConflict,

    /// <summary>The server reported query cancellation.</summary>
    Canceled,

    /// <summary>The server reported a protocol violation.</summary>
    Protocol,

    /// <summary>The server or connection is unavailable.</summary>
    Connection,

    /// <summary>The server cannot confirm the write or reported a storage error that may hide its outcome.</summary>
    OutcomeUncertain
}
