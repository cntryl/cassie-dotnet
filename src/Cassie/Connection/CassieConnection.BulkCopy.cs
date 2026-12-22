using System.Data;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Diagnostics;
using Cntryl.Cassie.Types;

namespace Cntryl.Cassie.Connection;

public sealed partial class CassieConnection
{
    private const string CopyColumnTypes = """
        SELECT attname, atttypid FROM pg_catalog.pg_attribute
        WHERE attrelid = to_regclass(@relation) AND attnum > 0 AND NOT attisdropped
        """;

    /// <summary>Streams rows into a table using binary COPY and returns the server's row count.</summary>
    /// <param name="table">The destination table name, optionally schema-qualified.</param>
    /// <param name="rows">The rows to enumerate once.</param>
    /// <param name="columns">Destination column names and their source value selectors.</param>
    /// <param name="cancellationToken">Cancels source iteration and COPY.</param>
    public Task<int> BulkCopyAsync<T>(
        string table,
        IEnumerable<T> rows,
        IReadOnlyList<(string ColumnName, Func<T, object?> Value)> columns,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(rows);
        return BulkCopyAsync(table, rows.ToAsyncEnumerable(), columns, cancellationToken);
    }

    /// <summary>Streams a sequence of rows into a table using binary COPY.</summary>
    public Task<int> BulkCopyAsync<T>(
        string table,
        IEnumerable<T> rows,
        IReadOnlyList<(string ColumnName, Func<T, object?> Value)> columns
    )
    {
        return BulkCopyAsync(table, rows, columns, CancellationToken.None);
    }

    /// <summary>Streams asynchronously produced rows into a table using binary COPY.</summary>
    /// <param name="table">The destination table name, optionally schema-qualified.</param>
    /// <param name="rows">The rows to enumerate once.</param>
    /// <param name="columns">Destination column names and their source value selectors.</param>
    /// <param name="cancellationToken">Cancels source iteration and COPY.</param>
    public async Task<int> BulkCopyAsync<T>(
        string table,
        IAsyncEnumerable<T> rows,
        IReadOnlyList<(string ColumnName, Func<T, object?> Value)> columns,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(rows);
        var mappings = columns.ToArray();

        if (mappings.Any(static column => column.Value is null))
        {
            throw new ArgumentException("Each bulk copy column must have a value selector.", nameof(columns));
        }

        var relation = SqlIdentifier.QuoteQualified(table, "Specify a table name, optionally qualified by schema.",
            nameof(table));
        var names = mappings.Select(static column => column.ColumnName).ToArray();
        ValidateCopyColumns(names);
        var projectedColumns = string.Join(", ", names.Select(SqlIdentifier.Quote));
        Guid lease;

        lock (_abortGate)
        {
            _ = RequireSession("The connection is not open.");
            lease = SessionIdentity;
        }

        var typeOids = await ReadCopyColumnTypesAsync(relation, names, cancellationToken).ConfigureAwait(false);

        if (typeOids.Any(static oid => !CassieTypeMap.SupportsBinaryResult(oid)))
        {
            await ResolveCopyVectorOidAsync(typeOids, cancellationToken).ConfigureAwait(false);
        }

        CassieBinaryCopyStream<T> stream = new(rows, typeOids, (item, fields) =>
        {
            foreach (var (_, readValue) in mappings)
            {
                fields.Write(readValue(item));
            }
        });
        await using var ownedStream = stream.ConfigureAwait(false);
        var sql = $"COPY {relation} ({projectedColumns}) FROM STDIN WITH (FORMAT BINARY)";

        try
        {
            return await CassieDiagnostics.ObserveCopyAsync("copy.from", this, sql,
                scope => ExecuteCopyFromOnLeaseAsync(sql, stream, DefaultCommandTimeout(), lease, scope,
                    cancellationToken))
                .ConfigureAwait(false);
        }
        catch
        {
            await stream.DisposeAfterFailedCopyAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task ResolveCopyVectorOidAsync(int[] typeOids, CancellationToken cancellationToken)
    {
        var budget = StartCommandBudget(DefaultCommandTimeout(), cancellationToken);
        var vectorOid = await DiscoverVectorOidAsync(budget, cancellationToken).ConfigureAwait(false);

        if (vectorOid == 0)
        {
            return;
        }


        for (var index = 0; index < typeOids.Length; index++)
        {
            if (typeOids[index] == vectorOid)
            {
                typeOids[index] = CassieTypeMap.VectorParameterOid;
            }
        }
    }

    /// <summary>Streams asynchronously produced rows into a table using binary COPY.</summary>
    public Task<int> BulkCopyAsync<T>(
        string table,
        IAsyncEnumerable<T> rows,
        IReadOnlyList<(string ColumnName, Func<T, object?> Value)> columns
    )
    {
        return BulkCopyAsync(table, rows, columns, CancellationToken.None);
    }

    /// <summary>Bulk loads the current rows of a DataTable by matching its column names.</summary>
    /// <param name="table">The destination table name, optionally schema-qualified.</param>
    /// <param name="data">The source table. Deleted rows are skipped.</param>
    /// <param name="cancellationToken">Cancels row iteration and COPY.</param>
    public Task<int> BulkCopyAsync(
        string table,
        DataTable data,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(data);
        (string ColumnName, Func<DataRow, object?> Value)[] columns =
            [.. data.Columns.Cast<DataColumn>().Select(static column =>
                (column.ColumnName, (Func<DataRow, object?>)(row => row[column, DataRowVersion.Current])))];
        var rows = data.Rows.Cast<DataRow>().Where(static row => row.HasVersion(DataRowVersion.Current));
        return BulkCopyAsync(table, rows, columns, cancellationToken);
    }

    /// <summary>Bulk loads the current rows of a DataTable by matching its column names.</summary>
    public Task<int> BulkCopyAsync(string table, DataTable data)
    {
        return BulkCopyAsync(table, data, CancellationToken.None);
    }

    private static void ValidateCopyColumns(string[] names)
    {
        if (names.Length is 0 or > short.MaxValue)
        {
            throw new ArgumentException("Binary COPY requires between 1 and 32767 columns.", nameof(names));
        }


        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length)
        {
            throw new ArgumentException("Binary COPY destination columns must be unique.", nameof(names));
        }
    }

    private async Task<int[]> ReadCopyColumnTypesAsync(
        string relation,
        string[] columns,
        CancellationToken cancellationToken
    )
    {
        var command = CreateCommand();
        await using var ownedCommand = command.ConfigureAwait(false);
        command.CommandText = CopyColumnTypes;
        _ = command.Parameters.Add(new CassieParameter { ParameterName = "relation", Value = relation });
        var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await using var ownedReader = reader.ConfigureAwait(false);
        Dictionary<string, int> types = [with(StringComparer.Ordinal)];

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var oid = await reader.GetFieldValueAsync<uint>(1, cancellationToken).ConfigureAwait(false);
            types.Add(reader.GetString(0), unchecked((int)oid));
        }


        return [.. columns.Select(column => types.TryGetValue(column, out var oid)
            ? oid
            : throw new ArgumentException($"Destination column '{column}' was not found in {relation}.", nameof(columns)))];
    }
}
