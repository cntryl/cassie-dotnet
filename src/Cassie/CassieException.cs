using System.Data.Common;

namespace Cntryl.Cassie;

/// <summary>Represents an error returned by Cassie.</summary>
public sealed class CassieException(
    string message,
    string? sqlState = null,
    Exception? innerException = null,
    string? severity = null,
    string? detail = null,
    string? hint = null,
    string? position = null,
    string? schemaName = null,
    string? tableName = null,
    string? columnName = null,
    string? constraintName = null,
    string? file = null,
    string? line = null,
    string? routine = null) : DbException(message, innerException)
{
    private DbBatchCommand? _batchCommand;

    /// <summary>Creates an exception with an inner exception and no SQLSTATE.</summary>
    public CassieException(string message, Exception innerException) : this(message, null, innerException)
    {
    }

    /// <summary>Creates an exception with no message.</summary>
    public CassieException() : this("Cassie returned an unspecified error.")
    {
    }

    /// <summary>Gets the five-character SQLSTATE returned by Cassie, when available.</summary>
    public override string? SqlState { get; } = sqlState;

    /// <summary>Gets the SQLSTATE category for recovery decisions.</summary>
    public CassieFailureKind Kind => SqlState switch
    {
        "08007" or "40003" or "58030" => CassieFailureKind.OutcomeUncertain,
        "08P01" => CassieFailureKind.Protocol,
        "40001" or "40P01" => CassieFailureKind.TransactionConflict,
        "57014" => CassieFailureKind.Canceled,
        "57P01" or "57P02" or "57P03" => CassieFailureKind.Connection,
        { } state when state.StartsWith("08", StringComparison.Ordinal) => CassieFailureKind.Connection,
        { } state when state.StartsWith("53", StringComparison.Ordinal) => CassieFailureKind.Capacity,
        _ => CassieFailureKind.Other
    };

    /// <summary>Gets the dispatch or completion information available for this error.</summary>
    public CassieFailureOutcome Outcome { get; private set; }

    /// <summary>Gets whether the underlying fault may clear. This alone does not make replay safe.</summary>
    public override bool IsTransient => Kind is CassieFailureKind.Connection or CassieFailureKind.Capacity
        or CassieFailureKind.TransactionConflict;

    internal CassieException SetOutcome(CassieFailureOutcome outcome)
    {
        Outcome = outcome;
        return this;
    }

    /// <summary>Gets the server error severity.</summary>
    public string? Severity { get; } = severity;

    /// <summary>Gets additional server error detail.</summary>
    public string? Detail { get; } = detail;

    /// <summary>Gets a server-provided suggestion for resolving the error.</summary>
    public string? Hint { get; } = hint;

    /// <summary>Gets the character position in the query text, when available.</summary>
    public string? Position { get; } = position;

    /// <summary>Gets the schema associated with the error.</summary>
    public string? SchemaName { get; } = schemaName;

    /// <summary>Gets the table associated with the error.</summary>
    public string? TableName { get; } = tableName;

    /// <summary>Gets the column associated with the error.</summary>
    public string? ColumnName { get; } = columnName;

    /// <summary>Gets the constraint associated with the error.</summary>
    public string? ConstraintName { get; } = constraintName;

    /// <summary>Gets the server source file.</summary>
    public string? File { get; } = file;

    /// <summary>Gets the server source line.</summary>
    public string? Line { get; } = line;

    /// <summary>Gets the server routine.</summary>
    public string? Routine { get; } = routine;

    /// <inheritdoc />
    /// <remarks>
    ///     Set when the error came from a command of a <see cref="DbBatch" />; that command is exposed through
    ///     <see cref="DbException.BatchCommand" />.
    /// </remarks>
    protected override DbBatchCommand? DbBatchCommand => _batchCommand;

    internal void AttachBatchCommand(DbBatchCommand command)
    {
        _batchCommand = command;
    }
}
