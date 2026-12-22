using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Data;
using Cntryl.Cassie.Diagnostics;
using Cntryl.Cassie.Types;
using Xunit;

namespace Cntryl.Cassie.Tests.Live;

// These tests register a trace listener, which is process-wide, so the live collection does not overlap any other.
[CollectionDefinition(LiveEndpoint.CollectionName, DisableParallelization = true)]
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
    public async Task ShouldLoadTypedSourcesGivenRowsWhenBinaryCopyRuns()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        await _live.CreateProbeTableAsync(quotedLabel: true);
        using DataTable table = new() { Locale = CultureInfo.InvariantCulture };
        _ = table.Columns.Add("id", typeof(int));
        _ = table.Columns.Add("Event Label", typeof(string));
        _ = table.Rows.Add(5, "café");
        _ = table.Rows.Add(6, DBNull.Value);
        var deleted = table.Rows.Add(7, "deleted");
        table.AcceptChanges();
        deleted.Delete();
        (int Id, string? Label)[] rows = [(1, "one"), (2, null)];
        (string Column, Func<(int Id, string? Label), object?> Value)[] columns =
            [("Event Label", static item => item.Label), ("id", static item => item.Id)];

        // Act
        var syncCount = await _live.Connection.BulkCopyAsync($"public.{LiveSession.ProbeTable}", rows, columns,
            cancellationToken);
        var asyncCount = await _live.Connection.BulkCopyAsync(LiveSession.ProbeTable, GetAsyncRowsAsync(), columns,
            cancellationToken);
        var tableCount = await _live.Connection.BulkCopyAsync(LiveSession.ProbeTable, table,
            cancellationToken: cancellationToken);

        // Assert
        Assert.Equal(2, syncCount);
        Assert.Equal(2, asyncCount);
        Assert.Equal(2, tableCount);
        using var check = _live.CreateCommand();
        check.CommandText = $"SELECT id, \"Event Label\" FROM {LiveSession.ProbeTable} ORDER BY id";
        await using var reader = await check.ExecuteReaderAsync(cancellationToken);
        List<(int Id, string? Label)> actual = [];

        while (await reader.ReadAsync(cancellationToken))
        {
            var missingLabel = await reader.IsDBNullAsync(1, cancellationToken);
            actual.Add((reader.GetInt32(0), missingLabel ? null : reader.GetString(1)));
        }

        Assert.Equal([(1, "one"), (2, null), (3, "three"), (4, null), (5, "café"), (6, null)], actual);
    }

    [Fact]
    public async Task ShouldLoadVectorRowsGivenInstalledExtensionWhenTypedBulkLoadRuns()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        await _live.CreateProbeTableAsync();
        using var command = _live.CreateCommand();
        command.CommandText = "CREATE EXTENSION IF NOT EXISTS vector";
        _ = await command.ExecuteNonQueryAsync(cancellationToken);
        command.CommandText = $"ALTER TABLE {LiveSession.ProbeTable} ADD COLUMN embedding VECTOR(3)";
        _ = await command.ExecuteNonQueryAsync(cancellationToken);
        CassieVector[] vectors = [new(1f, 2f, 3f)];

        // Act
        var copied = await _live.Connection.BulkCopyAsync(LiveSession.ProbeTable, vectors,
            [("id", static _ => 1), ("embedding", static value => value)], cancellationToken);
        command.CommandText = $"SELECT embedding FROM {LiveSession.ProbeTable}";
        command.BinaryResults = true;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        // Assert
        Assert.Equal(1, copied);
        Assert.True(await reader.ReadAsync(cancellationToken));
        var vector = await reader.GetFieldValueAsync<CassieVector>(0, cancellationToken);
        Assert.Equal(vectors[0].Values, vector.Values);
    }

    [Fact]
    public async Task ShouldDiscardTypedBulkLoadGivenBadRowAfterFirstChunkWhenSourceEncodingFails()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        await _live.CreateProbeTableAsync();
        object[] ids = [1, 2, 2.5f];

        // Act
        _ = await Assert.ThrowsAsync<ArgumentException>(() =>
            _live.Connection.BulkCopyAsync(LiveSession.ProbeTable, ids,
                [("id", static item => item), ("label", static item => item is 1 ? "complete first row" : new string('x', 70_000))],
                cancellationToken));

        // Assert
        using var check = _live.CreateCommand();
        check.CommandText = $"SELECT count(*) FROM {LiveSession.ProbeTable}";
        Assert.Equal(0L, await check.ExecuteScalarAsync(cancellationToken));
    }

    private static async IAsyncEnumerable<(int Id, string? Label)> GetAsyncRowsAsync()
    {
        yield return (3, "three");
        await Task.Yield();
        yield return (4, null);
    }

    [Fact]
    public async Task ShouldDiscardTypedBulkLoadGivenSourceDisposalFailureWhenEnumerationEnds()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        await _live.CreateProbeTableAsync();

        // Act
        var failure = await Assert.ThrowsAsync<IOException>(() => _live.Connection.BulkCopyAsync(
            LiveSession.ProbeTable, new RowsWithFailedDisposal(), [("id", static item => item)], cancellationToken));
        using var command = _live.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {LiveSession.ProbeTable}";
        var count = await command.ExecuteScalarAsync(cancellationToken);

        // Assert
        Assert.Equal("fixture source cleanup failed", failure.Message);
        Assert.Equal(0L, count);
    }

    [Fact]
    public async Task ShouldKeepReplacementSessionUsableGivenReopenAfterDestinationLookupWhenTypedCopyStarts()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        await _live.CreateProbeTableAsync();
        var connection = _live.Connection;
        var reopened = 0;
        using Activity parent = new("copy-fixture");
        _ = parent.SetIdFormat(ActivityIdFormat.W3C).Start();
        using ActivityListener listener = new()
        {
            ShouldListenTo = static source => source.Name == CassieDiagnostics.Name,
            Sample = static (ref _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "cassie.query" && activity.ParentSpanId == parent.SpanId &&
                    Interlocked.Exchange(ref reopened, 1) == 0)
                {
                    connection.Close();
                    connection.Open();
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        int[] rows = [1];

        // Act
        var error = await Record.ExceptionAsync(() => connection.BulkCopyAsync(
            LiveSession.ProbeTable, rows, [("id", static item => item)], cancellationToken));

        // Assert
        Assert.Equal(1, reopened);
        _ = Assert.IsType<InvalidOperationException>(error);
        using var check = _live.CreateCommand();
        check.CommandText = $"SELECT count(*) FROM {LiveSession.ProbeTable}";
        Assert.Equal(0L, await check.ExecuteScalarAsync(cancellationToken));
    }

    [Fact]
    public async Task ShouldDiscardTypedBulkLoadGivenAsyncSourceWaitingWhenCanceled()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        await _live.CreateProbeTableAsync();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        TaskCompletionSource waitingForSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var copying = _live.Connection.BulkCopyAsync(LiveSession.ProbeTable,
            GetWaitingRowsAsync(waitingForSource, cancellationToken),
            [("id", static item => item.Id), ("label", static item => item.Label)], cancel.Token);
        await waitingForSource.Task.WaitAsync(cancellationToken);

        // Act
        await cancel.CancelAsync();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => copying);

        // Assert
        using var check = _live.CreateCommand();
        check.CommandText = $"SELECT count(*) FROM {LiveSession.ProbeTable}";
        Assert.Equal(0L, await check.ExecuteScalarAsync(cancellationToken));
    }

    private static async IAsyncEnumerable<(int Id, string Label)> GetWaitingRowsAsync(
        TaskCompletionSource waitingForSource,
        [EnumeratorCancellation] CancellationToken cancellationToken = default
    )
    {
        yield return (1, "complete first row");
        yield return (2, new string('x', 70_000));
        waitingForSource.SetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    private sealed class RowsWithFailedDisposal : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        private bool _yielded;

        public int Current => 1;

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return this;
        }

        public ValueTask<bool> MoveNextAsync()
        {
            var hasRow = !_yielded;
            _yielded = true;
            return ValueTask.FromResult(hasRow);
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.FromException(new IOException("fixture source cleanup failed"));
        }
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
