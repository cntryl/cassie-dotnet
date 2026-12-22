using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace Cntryl.Cassie.Commands;

/// <summary>Represents a parameter in a Cassie command.</summary>
public sealed class CassieParameter : DbParameter
{
    /// <summary>Creates an unnamed parameter with no value.</summary>
    public CassieParameter()
    {
    }

    /// <summary>Creates an input parameter with a name and a value.</summary>
    /// <param name="parameterName">The parameter name, with or without a leading <c>@</c>.</param>
    /// <param name="value">The value. Null and <see cref="DBNull" /> bind SQL <c>NULL</c>.</param>
    public CassieParameter(string parameterName, object? value)
    {
        ArgumentNullException.ThrowIfNull(parameterName);
        ParameterName = parameterName;
        Value = value;
    }

    /// <inheritdoc />
    public override DbType DbType { get; set; } = DbType.Object;

    /// <inheritdoc />
    public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;

    /// <inheritdoc />
    public override bool IsNullable { get; set; }

    /// <inheritdoc />
    [AllowNull]
    public override string ParameterName { get; set; } = string.Empty;

    /// <inheritdoc />
    [AllowNull]
    public override string SourceColumn { get; set; } = string.Empty;

    /// <inheritdoc />
    public override object? Value { get; set; }

    /// <inheritdoc />
    public override bool SourceColumnNullMapping { get; set; }

    /// <inheritdoc />
    public override int Size { get; set; }

    /// <summary>
    ///     Gets or sets an explicit PostgreSQL type OID; zero lets Cassie infer the type. Negative values are rejected
    ///     when the command is prepared.
    /// </summary>
    public int PostgresTypeOid { get; set; }

    /// <summary>
    ///     Gets or sets the pgwire format used for this parameter. The default automatically selects binary when a codec
    ///     is available.
    /// </summary>
    public CassieParameterFormat ParameterFormat { get; set; }

    /// <inheritdoc />
    public override void ResetDbType()
    {
        DbType = DbType.Object;
    }
}
