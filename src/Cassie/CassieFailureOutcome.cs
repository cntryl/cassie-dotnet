namespace Cntryl.Cassie;

/// <summary>Indicates what a Cassie error establishes about dispatch and statement completion.</summary>
public enum CassieFailureOutcome
{
    /// <summary>The exception carries no information about dispatch or completion.</summary>
    Unspecified,

    /// <summary>Startup was rejected before the connection could dispatch SQL.</summary>
    RejectedBeforeDispatch,

    /// <summary>The server reported a statement failure. Earlier statements may have taken effect.</summary>
    StatementFailed,

    /// <summary>A request was dispatched and its effect cannot be determined from the error.</summary>
    Unconfirmed
}
