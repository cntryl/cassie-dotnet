using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Data;
using Xunit;

namespace Cntryl.Cassie.Tests.Live;

[Collection(LiveEndpoint.CollectionName)]
public sealed class LiveDataContractTests : IAsyncLifetime
{
    private const string SourceDatabase = "postgres";
    private const string RestoredDatabase = "cassie_live_restore";

    private readonly LiveSession _live = new();

    public ValueTask InitializeAsync()
    {
        return _live.InitializeAsync();
    }

    public ValueTask DisposeAsync()
    {
        return _live.DisposeAsync();
    }

    [Fact]
    public async Task ShouldFillDataTableGivenSelectCommandWhenAdapterFills()
    {
        // Arrange
        using var select = _live.CreateCommand();
        select.CommandText = "SELECT 7 AS id, 'seven' AS label";
        using CassieDataAdapter adapter = new(select);
        using DataTable rows = new("probe");

        // Act
        _ = await Task.Run(() => adapter.Fill(rows), TestContext.Current.CancellationToken);

        // Assert
        var row = Assert.Single(rows.Rows.Cast<DataRow>());
        Assert.Equal(7, Convert.ToInt32(row["id"], CultureInfo.InvariantCulture));
        Assert.Equal("seven", row["label"]);
    }

    [Fact]
    public async Task ShouldFillNamedTableGivenSelectCommandWhenAdapterFillsDataSet()
    {
        // Arrange
        using var select = _live.CreateCommand();
        select.CommandText = "SELECT 7 AS id, 'seven' AS label";
        using CassieDataAdapter adapter = new(select);
        using DataSet dataSet = new();

        // Act
        _ = await Task.Run(() => adapter.Fill(dataSet, "probe"), TestContext.Current.CancellationToken);

        // Assert
        var table = Assert.IsType<DataTable>(dataSet.Tables["probe"]);
        var row = Assert.Single(table.Rows.Cast<DataRow>());
        Assert.Equal("seven", row["label"]);
    }

    [Fact]
    public async Task ShouldInsertAndAcceptRowGivenParameterizedInsertCommandWhenAdapterUpdates()
    {
        // Arrange
        await _live.CreateProbeTableAsync();
        using DataTable updates = new("updates");
        using CassieDataAdapter adapter = new();
        using var insert = _live.CreateCommand();
        insert.CommandText = $"INSERT INTO {LiveSession.ProbeTable} (id, label) VALUES (@id, @label)";
        _ = updates.Columns.Add("id", typeof(int));
        _ = updates.Columns.Add("label", typeof(string));
        var row = updates.Rows.Add(3, "gamma");
        _ = insert.Parameters.Add(new CassieParameter
        { ParameterName = "id", SourceColumn = "id", DbType = DbType.Int32 });
        _ = insert.Parameters.Add(new CassieParameter
        { ParameterName = "label", SourceColumn = "label", DbType = DbType.String });
        adapter.InsertCommand = insert;

        // Act
        var updated = await Task.Run(() => adapter.Update(updates), TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(1, updated);
        Assert.Equal(DataRowState.Unchanged, row.RowState);
        using var verify = _live.CreateCommand();
        verify.CommandText = $"SELECT label FROM {LiveSession.ProbeTable} WHERE id = 3";
        Assert.Equal("gamma", await verify.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ShouldInsertRowsGivenCsvStreamWhenCopyFromRuns()
    {
        // Arrange
        await _live.CreateProbeTableAsync();
        using var command = _live.CreateCommand();
        command.CommandText = $"COPY {LiveSession.ProbeTable} FROM STDIN WITH (FORMAT CSV)";
        await using MemoryStream source = new("1,alpha\n2,beta\n"u8.ToArray());

        // Act
        var copied = await command.CopyFromAsync(source, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, copied);
        using var countRows = _live.CreateCommand();
        countRows.CommandText = $"SELECT count(*) FROM {LiveSession.ProbeTable}";
        Assert.Equal(2L, await countRows.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ShouldRoundTripRowsGivenBinaryCopyStreamWhenExportedAndReimported()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        await _live.CreateProbeTableAsync();
        using var command = _live.CreateCommand();
        command.CommandText = $"INSERT INTO {LiveSession.ProbeTable} VALUES (1, 'café'), (2, NULL)";
        _ = await command.ExecuteNonQueryAsync(cancellationToken);
        await using MemoryStream binary = new();

        // Act
        command.CommandText = $"COPY {LiveSession.ProbeTable} (id, label) TO STDOUT WITH (FORMAT BINARY)";
        var exported = await command.CopyToAsync(binary, cancellationToken);
        command.CommandText = $"DELETE FROM {LiveSession.ProbeTable}";
        _ = await command.ExecuteNonQueryAsync(cancellationToken);
        binary.Position = 0;
        command.CommandText = $"COPY {LiveSession.ProbeTable} (id, label) FROM STDIN WITH (FORMAT BINARY)";
        var imported = await command.CopyFromAsync(binary, cancellationToken);
        command.CommandText = $"SELECT id, label FROM {LiveSession.ProbeTable} ORDER BY id";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        // Assert
        Assert.Equal(2, exported);
        Assert.Equal(2, imported);
        Assert.Equal("PGCOPY\n"u8.ToArray(), binary.ToArray()[..7]);
        Assert.True(await reader.ReadAsync(cancellationToken));
        Assert.Equal(1, reader.GetInt32(0));
        Assert.Equal("café", reader.GetString(1));
        Assert.True(await reader.ReadAsync(cancellationToken));
        Assert.Equal(2, reader.GetInt32(0));
        Assert.True(await reader.IsDBNullAsync(1, cancellationToken));
        Assert.False(await reader.ReadAsync(cancellationToken));
    }

    [Fact]
    public async Task ShouldStreamCsvGivenOrderedQueryWhenCopyToRuns()
    {
        // Arrange
        await _live.CreateProbeTableAsync();
        using var seed = _live.CreateCommand();
        seed.CommandText = $"INSERT INTO {LiveSession.ProbeTable} VALUES (2, 'beta'), (1, 'alpha')";
        _ = await seed.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        using var command = _live.CreateCommand();
        command.CommandText =
            $"COPY (SELECT id, label FROM {LiveSession.ProbeTable} ORDER BY id) TO STDOUT WITH (FORMAT CSV)";
        await using MemoryStream destination = new();

        // Act
        var copied = await command.CopyToAsync(destination, TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(2, copied);
        Assert.Equal("1,alpha\n2,beta\n", Encoding.UTF8.GetString(destination.ToArray()));
    }

    [Fact]
    public async Task ShouldReturnEveryRowGivenResultLargerThanOnePageWhenPortalIsPaged()
    {
        // Arrange
        await _live.CreatePortalTableAsync();
        using (var copy = _live.CreateCommand())
        {
            copy.CommandText = $"COPY {LiveSession.PortalTable} FROM STDIN WITH (FORMAT CSV)";
            await using MemoryStream source =
                new(Encoding.UTF8.GetBytes(string.Join('\n', Enumerable.Range(1, 260)) + "\n"));
            Assert.Equal(260, await copy.CopyFromAsync(source, TestContext.Current.CancellationToken));
        }

        using var select = _live.CreateCommand();
        select.CommandText = $"SELECT id, @marker::int4 AS marker FROM {LiveSession.PortalTable} ORDER BY id";
        _ = select.Parameters.Add(new CassieParameter { ParameterName = "marker", Value = 7 });

        // Act
        List<(int Id, int Marker)> rows = [];
        await using (var reader = await select.ExecuteReaderAsync(TestContext.Current.CancellationToken))
        {
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                rows.Add((reader.GetInt32(0), reader.GetInt32(1)));
            }
        }

        // Assert
        Assert.Equal(Enumerable.Range(1, 260).Select(id => (id, 7)), rows);
    }

    [Fact]
    public async Task ShouldKeepSnapshotGivenRepeatableReadWhenAnotherConnectionCommits()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        await _live.CreateProbeTableAsync();
        using var write = _live.CreateCommand();
        write.CommandText = $"INSERT INTO {LiveSession.ProbeTable} VALUES (1, 'initial')";
        _ = await write.ExecuteNonQueryAsync(cancellationToken);
        await using CassieConnection writer = new() { ConnectionString = _live.ConnectionString };
        await writer.OpenAsync(cancellationToken);
        using var count = _live.CreateCommand();
        count.CommandText = $"SELECT count(*) FROM {LiveSession.ProbeTable}";

        // Act
        await using var transaction =
            await _live.Connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var before = await count.ExecuteScalarAsync(cancellationToken);
        using var insert = _live.CreateCommand(writer);
        insert.CommandText = $"INSERT INTO {LiveSession.ProbeTable} VALUES (2, 'concurrent')";
        _ = await insert.ExecuteNonQueryAsync(cancellationToken);
        var during = await count.ExecuteScalarAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var after = await count.ExecuteScalarAsync(cancellationToken);

        // Assert
        Assert.Equal(1L, before);
        Assert.Equal(1L, during);
        Assert.Equal(2L, after);
    }

    [Fact]
    public async Task ShouldReportAllAffectedRowsGivenPagedReturningWhenMutationCompletes()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        await _live.CreateProbeTableAsync();
        CassieConnectionStringBuilder settings = new(_live.ConnectionString) { FetchSize = 2 };
        await using CassieConnection connection = new() { ConnectionString = settings.ConnectionString };
        await connection.OpenAsync(cancellationToken);
        using var command = _live.CreateCommand(connection);
        command.CommandText =
            $"INSERT INTO {LiveSession.ProbeTable} VALUES (1, @label), (2, @label) RETURNING id";
        _ = command.Parameters.Add(new CassieParameter { ParameterName = "label", Value = "value" });

        // Act
        var affected = await command.ExecuteNonQueryAsync(cancellationToken);

        // Assert
        Assert.Equal(2, affected);
    }

    [Fact]
    public async Task ShouldReadZeroColumnRowsGivenCurrentServerWhenExtendedQueryExecutes()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        await _live.CreateProbeTableAsync();
        using var command = _live.CreateCommand();
        command.CommandText = $"INSERT INTO {LiveSession.ProbeTable} VALUES (1, 'first'), (2, 'second')";
        _ = await command.ExecuteNonQueryAsync(cancellationToken);
        command.CommandText = $"SELECT FROM {LiveSession.ProbeTable} WHERE id > @start";
        _ = command.Parameters.Add(new CassieParameter { ParameterName = "start", Value = 0 });

        // Act
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var seen = 0;

        while (await reader.ReadAsync(cancellationToken))
        {
            seen++;
        }

        // Assert
        Assert.Equal(0, reader.FieldCount);
        Assert.Equal(2, seen);
    }

    [Fact]
    public async Task ShouldDiscardInsertGivenRollbackWhenTransactionEnds()
    {
        // Arrange
        await _live.CreateProbeTableAsync();
        using var seed = _live.CreateCommand();
        seed.CommandText = $"INSERT INTO {LiveSession.ProbeTable} VALUES (1, 'alpha')";
        _ = await seed.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

        // Act
        await using (DbTransaction transaction =
                     await _live.Connection.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            using var command = _live.CreateCommand();
            command.CommandText = $"INSERT INTO {LiveSession.ProbeTable} VALUES (3, 'gamma')";
            command.Transaction = (CassieTransaction?)transaction;
            _ = await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        }

        // Assert
        using var countRows = _live.CreateCommand();
        countRows.CommandText = $"SELECT count(*) FROM {LiveSession.ProbeTable}";
        Assert.Equal(1L, await countRows.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ShouldReportRollbackGivenFailedTransactionWhenCommitRuns()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        await _live.CreateProbeTableAsync();
        using var command = _live.CreateCommand();
        command.CommandText = $"CREATE UNIQUE INDEX cassie_live_probe_unique_id ON {LiveSession.ProbeTable} (id)";
        _ = await command.ExecuteNonQueryAsync(token);
        command.CommandText = $"INSERT INTO {LiveSession.ProbeTable} VALUES (1, 'committed')";
        _ = await command.ExecuteNonQueryAsync(token);
        await using var transaction = await _live.Connection.BeginTransactionAsync(token);
        command.CommandText = $"INSERT INTO {LiveSession.ProbeTable} VALUES (2, 'uncommitted')";
        _ = await command.ExecuteNonQueryAsync(token);
        command.CommandText = $"INSERT INTO {LiveSession.ProbeTable} VALUES (1, 'duplicate')";
        var duplicate = await Assert.ThrowsAsync<CassieException>(() => command.ExecuteNonQueryAsync(token));
        Assert.Equal("23505", duplicate.SqlState);

        // Act
        var failure = await Assert.ThrowsAsync<CassieException>(() => transaction.CommitAsync(token));

        // Assert
        Assert.Contains("rolled back", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(transaction.Connection);
        command.CommandText = $"SELECT count(*) FROM {LiveSession.ProbeTable}";
        Assert.Equal(1L, await command.ExecuteScalarAsync(token));
    }

    [Fact]
    public async Task ShouldDiscardUncommittedWriteGivenActiveReaderWhenTransactionIsDisposed()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        await _live.CreateProbeTableAsync();
        var transaction = await _live.Connection.BeginTransactionAsync(token);
        using var command = _live.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"INSERT INTO {LiveSession.ProbeTable} VALUES (1, 'uncommitted')";
        _ = await command.ExecuteNonQueryAsync(token);
        command.CommandText = $"SELECT id FROM {LiveSession.ProbeTable}";
        await using var reader = await command.ExecuteReaderAsync(token);

        // Act
        await transaction.DisposeAsync();

        // Assert
        Assert.Null(transaction.Connection);
        Assert.Equal(ConnectionState.Closed, _live.Connection.State);
        await _live.Connection.OpenAsync(token);
        using var countRows = _live.CreateCommand();
        countRows.CommandText = $"SELECT count(*) FROM {LiveSession.ProbeTable}";
        Assert.Equal(0L, await countRows.ExecuteScalarAsync(token));
    }

    [Fact]
    [Trait("Isolation", "Server")]
    public async Task ShouldRestoreTableRowsGivenBackupImageWhenRestoredIntoNewDatabase()
    {
        // Arrange
        Assert.SkipUnless(
            string.Equals(new CassieConnectionStringBuilder(_live.ConnectionString).Database, SourceDatabase,
                StringComparison.Ordinal),
            $"The database image test is written for Database={SourceDatabase}.");
        await _live.CreateProbeTableAsync();
        using var seed = _live.CreateCommand();
        seed.CommandText = $"INSERT INTO {LiveSession.ProbeTable} VALUES (1, 'alpha'), (2, 'beta'), (3, 'gamma')";
        _ = await seed.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        using MemoryStream image = new();
        using var backup = _live.CreateCommand();
        backup.CommandText = $"BACKUP DATABASE {SourceDatabase} TO STDOUT";
        var backupRows = await backup.CopyToAsync(image, TestContext.Current.CancellationToken);
        image.Position = 0;
        await _live.DropProbeTableAsync();
        using var restore = _live.CreateCommand();
        restore.CommandText = $"RESTORE DATABASE {RestoredDatabase} FROM STDIN";

        // Act
        CassieException? duplicate = null;

        try
        {
            _ = await restore.CopyFromAsync(image, TestContext.Current.CancellationToken);
        }
        catch (CassieException exception) when (exception.Message.Contains("already exists",
                                                    StringComparison.OrdinalIgnoreCase))
        {
            duplicate = exception;
        }


        Assert.SkipWhen(duplicate is not null,
            $"{RestoredDatabase} already exists and this server cannot drop restored databases; use a fresh server.");
        await using CassieConnection restored = new()
        {
            ConnectionString = new CassieConnectionStringBuilder(_live.ConnectionString)
            { Database = RestoredDatabase, Pooling = false }.ConnectionString
        };
        await restored.OpenAsync(TestContext.Current.CancellationToken);
        using var verify = _live.CreateCommand(restored);
        verify.CommandText = $"SELECT id, label FROM {LiveSession.ProbeTable} ORDER BY id";
        List<(int Id, string Label)> rows = [];
        await using var reader = await verify.ExecuteReaderAsync(TestContext.Current.CancellationToken);

        while (await reader.ReadAsync(TestContext.Current.CancellationToken))
        {
            rows.Add((reader.GetInt32(0), reader.GetString(1)));
        }

        // Assert

        Assert.Equal(0, backupRows);
        Assert.NotEqual(0, image.Length);
        Assert.Equal([(1, "alpha"), (2, "beta"), (3, "gamma")], rows);
    }
}
