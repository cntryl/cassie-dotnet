using System.Data.Common;

namespace Cntryl.Cassie.Commands;

/// <summary>Binds Cassie parameters where code sees only the provider-neutral ADO.NET types.</summary>
public static class CassieParameterExtensions
{
    /// <summary>Adds an input parameter with a name and a value to a Cassie command's parameters.</summary>
    /// <param name="parameters">The <see cref="DbCommand.Parameters" /> of a Cassie command.</param>
    /// <param name="parameterName">The parameter name, with or without a leading <c>@</c>.</param>
    /// <param name="value">The value. Null and <see cref="DBNull" /> bind SQL <c>NULL</c>.</param>
    /// <returns>The added parameter.</returns>
    /// <exception cref="ArgumentException">The collection belongs to another provider.</exception>
    public static CassieParameter AddWithValue(
        this DbParameterCollection parameters,
        string parameterName,
        object? value
    )
    {
        ArgumentNullException.ThrowIfNull(parameters);
        return parameters is CassieParameterCollection collection
            ? collection.AddWithValue(parameterName, value)
            : throw new ArgumentException("The parameters do not belong to a Cassie command.", nameof(parameters));
    }
}
