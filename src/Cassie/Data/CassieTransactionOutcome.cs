namespace Cntryl.Cassie.Data;

/// <summary>Describes the outcome observed for an explicit Cassie transaction.</summary>
public enum CassieTransactionOutcome
{
    /// <summary>The transaction is still associated with the connection.</summary>
    Active,

    /// <summary>Cassie acknowledged COMMIT followed by an idle ReadyForQuery.</summary>
    Committed,

    /// <summary>Cassie acknowledged rollback or confirmed a conflict prevented commit.</summary>
    RolledBack,

    /// <summary>The transaction ended without sufficient evidence to determine its outcome.</summary>
    Unconfirmed
}
