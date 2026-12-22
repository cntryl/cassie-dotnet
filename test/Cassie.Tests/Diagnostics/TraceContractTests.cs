using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Diagnostics;
using Cntryl.Cassie.Tests.Commands;
using Xunit;

namespace Cntryl.Cassie.Tests.Diagnostics;

// A trace listener is process-wide. While one is attached every command in the process gets a span and sends its trace
// context, which other tests' scripted peers would see, so tests that register one run on their own.
[CollectionDefinition(nameof(TraceContractTests), DisableParallelization = true)]
[Collection(nameof(TraceContractTests))]
public sealed class TraceContractTests
{
    [Fact]
    public async Task ShouldTraceOnlyThePhysicalConnectionGivenWarmPoolWhenManyQueriesRun()
    {
        // Arrange
        const int queries = 100;
        var token = TestContext.Current.CancellationToken;
        using ScriptedServer server = new(static session => ServeAsync(session));
        using SpanRecorder recorder = new();

        // Act
        await using (CassieDataSource source = new(server.ConnectionString("Maximum Pool Size=1")))
        {
            for (var attempt = 0; attempt < queries; attempt++)
            {
                await using var connection = await source.OpenConnectionAsync(token);
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT value FROM t";
                _ = await command.ExecuteScalarAsync(token);
            }
        }

        // Assert
        var open = Assert.Single(recorder.Named("cassie.connection.open"));
        Assert.Equal(1, server.Accepted);
        Assert.Equal(queries, recorder.Named("cassie.query").Length);
        Assert.Equal(queries + 1, recorder.Spans.Length);
        Assert.Equal("127.0.0.1", open.GetTagItem("server.address"));
        Assert.Equal(server.Port, open.GetTagItem("server.port"));
        Assert.Equal("ledger", open.GetTagItem("db.namespace"));
        Assert.Null(open.GetTagItem("db.operation.name"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldSendEachSpanAsParentGivenDefaultSettingsWhenTransactionsAndCopyRun(bool enabled)
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        ConcurrentQueue<string> received = new();
        using ScriptedServer server = new(session => ServeAsync(session, received));
        using SpanRecorder recorder = new();
        await using CassieConnection connection = new()
        {
            ConnectionString = server.ConnectionString(enabled ? "Pooling=false" : "Pooling=false;Trace Context=false")
        };
        await connection.OpenAsync(token);

        // Act
        await using (var committed = await connection.BeginTransactionAsync(token))
        {
            await committed.CommitAsync(token);
        }

        await using (var abandoned = await connection.BeginTransactionAsync(token))
        {
            await abandoned.RollbackAsync(token);
        }

        await using CassieCommand copy = new() { CommandText = "COPY t FROM STDIN", Connection = connection };
        await using MemoryStream rows = new("1\n2\n"u8.ToArray());
        Assert.Equal(2, await copy.CopyFromAsync(rows, token));
        copy.CommandText = "COPY t TO STDOUT";
        await using MemoryStream output = new();
        Assert.Equal(1, await copy.CopyToAsync(output, token));

        // Assert
        string[] statements =
        [
            "BEGIN ISOLATION LEVEL READ COMMITTED", "COMMIT", "BEGIN ISOLATION LEVEL READ COMMITTED", "ROLLBACK",
            "COPY t FROM STDIN", "COPY t TO STDOUT"
        ];
        var spans = recorder.Spans.Where(static span => span.OperationName != "cassie.connection.open").ToArray();
        Assert.Equal(statements.Length, spans.Length);
        Assert.Equal(statements.Select((sql, index) => enabled ? $"/*traceparent='{spans[index].Id}'*/ {sql}" : sql),
            received);
        Assert.Equal(2L, spans[4].GetTagItem("cassie.response.affected_rows"));
    }

    [Fact]
    public async Task ShouldReportOnlyMeaningfulRowCountsGivenEachStatementKindWhenItCompletes()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        using ScriptedServer server = new(static session => session.ServeQueriesAsync(async sql =>
        {
            var (completion, rows) = sql[(sql.IndexOf("*/ ", StringComparison.Ordinal) + 3)..] switch
            {
                "UPDATE t SET value = 1" => ("UPDATE 2", -1),
                "UPDATE t SET value = 1 WHERE false" => ("UPDATE 0", -1),
                "SELECT value FROM t WHERE false" => ("SELECT 0", 0),
                "DELETE FROM t RETURNING value" => ("DELETE 1", 1),
                _ => ("CREATE TABLE", -1)
            };

            if (rows >= 0)
            {
                await session.WriteIntRowDescriptionAsync();
            }

            if (rows > 0)
            {
                await session.WriteTextRowAsync("7");
            }

            await session.WriteCommandCompleteAsync(completion);
        }));
        using SpanRecorder recorder = new();
        await using CassieConnection connection = new() { ConnectionString = server.ConnectionString("Pooling=false") };
        await connection.OpenAsync(token);
        await using CassieCommand command = new() { Connection = connection };

        // Act
        command.CommandText = "UPDATE t SET value = 1";
        _ = await command.ExecuteNonQueryAsync(token);
        command.CommandText = "UPDATE t SET value = 1 WHERE false";
        _ = await command.ExecuteNonQueryAsync(token);
        command.CommandText = "CREATE TABLE t (value int)";
        _ = await command.ExecuteNonQueryAsync(token);
        command.CommandText = "SELECT value FROM t WHERE false";
        _ = await command.ExecuteNonQueryAsync(token);
        command.CommandText = "DELETE FROM t RETURNING value";
        _ = await command.ExecuteNonQueryAsync(token);

        // Assert
        (object? Affected, object? Returned)[] expected = [(2L, null), (0L, null), (null, null), (null, 0L), (1L, 1L)];
        Assert.Equal(expected, recorder.Named("cassie.query").Select(static span =>
            (span.GetTagItem("cassie.response.affected_rows"), span.GetTagItem("db.response.returned_rows"))));
    }

    [Theory]
    [InlineData("INSERT INTO b SELECT 1", "INSERT INTO a SELECT 1", "BATCH INSERT", "BATCH INSERT")]
    [InlineData("UPDATE b SET x = 1", "DELETE FROM c", "BATCH", "BATCH DELETE INSERT UPDATE")]
    public async Task ShouldDescribeSizeAndDistinctOperationsGivenThreeCommandsWhenBatchRuns(
        string second,
        string third,
        string operation,
        string summary
    )
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        BatchPeer peer = new();
        using ScriptedServer server = new(peer.Serve(static async (_, session) =>
        {
            for (var command = 0; command < 3; command++)
            {
                await BatchPeer.ReplyWithCommandAsync(session, "INSERT 0 2");
            }
        }));
        using SpanRecorder recorder = new();
        await using CassieConnection connection = new() { ConnectionString = server.ConnectionString("Pooling=false") };
        await connection.OpenAsync(token);
        await using CassieBatch batch = new(connection);
        _ = batch.BatchCommands.Add("INSERT INTO a SELECT 1");
        _ = batch.BatchCommands.Add(second);
        _ = batch.BatchCommands.Add(third);

        // Act
        _ = await batch.ExecuteNonQueryAsync(token);

        // Assert
        var span = Assert.Single(recorder.Named("cassie.batch"));
        Assert.Equal(3, span.GetTagItem("db.operation.batch.size"));
        Assert.Equal(operation, span.GetTagItem("db.operation.name"));
        Assert.Equal(summary, span.GetTagItem("db.query.summary"));
        Assert.Equal(summary, span.DisplayName);
        Assert.Equal(6L, span.GetTagItem("cassie.response.affected_rows"));
        Assert.Equal("ledger", span.GetTagItem("db.namespace"));
        Assert.Equal(server.Port, span.GetTagItem("server.port"));
    }

    [Fact]
    public async Task ShouldDescribeTheStatementWithoutValuesGivenOneCommandWhenBatchRuns()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        BatchPeer peer = new();
        using ScriptedServer server = new(peer.Serve(static (_, session) => BatchPeer.ReplyWithRowsAsync(session, "7")));
        using SpanRecorder recorder = new();
        await using CassieConnection connection = new() { ConnectionString = server.ConnectionString("Pooling=false") };
        await connection.OpenAsync(token);
        await using CassieBatch batch = new(connection);
        var command = batch.BatchCommands.Add("SELECT @secret");
        _ = command.Parameters.Add(new CassieParameter { ParameterName = "secret", Value = "hunter2" });

        // Act
        _ = await batch.ExecuteScalarAsync(token);

        // Assert
        var span = Assert.Single(recorder.Named("cassie.batch"));
        var tags = string.Join(';', span.TagObjects.Select(static tag => tag.Key + "=" + tag.Value));
        Assert.NotEqual(ActivityStatusCode.Error, span.Status);
        Assert.Equal("SELECT", span.GetTagItem("db.operation.name"));
        Assert.Null(span.GetTagItem("db.operation.batch.size"));
        Assert.DoesNotContain("@secret", tags, StringComparison.Ordinal);
        Assert.DoesNotContain("$1", tags, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", tags, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldReportPoolWaitOnFirstCommandOnlyGivenFullPoolWhenConnectionIsReleased()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        using ScriptedServer server = new(static session => ServeAsync(session));
        using SpanRecorder recorder = new();
        await using CassieDataSource source = new(server.ConnectionString("Maximum Pool Size=1"));
        var holder = await source.OpenConnectionAsync(token);
        var waiting = source.OpenConnectionAsync(token).AsTask();
        Assert.False(waiting.IsCompleted);

        // Act
        await holder.DisposeAsync();
        await using var connection = await waiting;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT value FROM t";
            _ = await command.ExecuteScalarAsync(token);
        }

        // Assert
        var queries = recorder.Named("cassie.query");
        Assert.Equal(2, queries.Length);
        Assert.True(Assert.IsType<double>(queries[0].GetTagItem("db.client.connection.wait_time")) > 0);
        Assert.Null(queries[1].GetTagItem("db.client.connection.wait_time"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShouldMarkTheConnectionSpanFailedWithoutSecretsGivenServerThatNeverAnswersWhenOpening(bool hangsUp)
    {
        // Arrange
        using TcpListener silent = new(IPAddress.Loopback, 0);
        silent.Start();
        using ScriptedServer closing = new(static _ => Task.CompletedTask,
            observePassword: static _ => throw new IOException("Close without an answer."));
        var port = hangsUp ? closing.Port : ((IPEndPoint)silent.LocalEndpoint).Port;
        using SpanRecorder recorder = new();
        await using CassieConnection connection = new()
        {
            ConnectionString =
                $"Host=127.0.0.1;Port={port};Database=ledger;Username=app;Password=hunter2;SSL Mode=Disable;Timeout=1;Pooling=false"
        };

        // Act
        var failure = await Record.ExceptionAsync(() => connection.OpenAsync(TestContext.Current.CancellationToken));

        // Assert
        Assert.NotNull(failure);
        Assert.Equal(hangsUp, failure is not TimeoutException);
        var span = Assert.Single(recorder.Spans);
        Assert.Equal("cassie.connection.open", span.OperationName);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Equal(failure.GetType().Name, span.GetTagItem("error.type"));
        Assert.DoesNotContain(span.TagObjects, static tag => tag.Value is string value &&
            value.Contains("hunter2", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ShouldKeepConnectionWorkOutOfDatabaseMetricsGivenVersionedMeterWhenConnectionOpens()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        ConcurrentQueue<(string Instrument, string Tags)> measurements = new();
        using MeterListener listener = new();
        listener.InstrumentPublished = static (instrument, attached) =>
        {
            if (instrument.Meter.Name == CassieDiagnostics.Name)
            {
                attached.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) => measurements.Enqueue((instrument.Name,
            string.Join(';', tags.ToArray().Select(static tag => tag.Key + "=" + tag.Value)))));
        listener.Start();
        using ScriptedServer server = new(static session => ServeAsync(session));
        await using CassieConnection connection = new() { ConnectionString = server.ConnectionString("Pooling=false") };

        // Act
        await connection.OpenAsync(token);
        await connection.CloseAsync();

        // Assert
        Assert.Contains(measurements, static item => item.Instrument == "cassie.client.operation.duration" &&
                                                     item.Tags.Contains("connection.open", StringComparison.Ordinal));
        Assert.DoesNotContain(measurements, static item => item.Instrument == "db.client.operation.duration" &&
                                                           item.Tags.Contains("CONNECTION", StringComparison.Ordinal));
        Assert.Matches(@"^\d+\.\d+\.\d+", CassieDiagnostics.ActivitySource.Version);
        Assert.Equal(CassieDiagnostics.ActivitySource.Version, CassieDiagnostics.Meter.Version);
    }

    /// <summary>Answers simple queries, transactions and COPY, ignoring a leading trace comment as Cassie does.</summary>
    private static async Task ServeAsync(ScriptedSession session, ConcurrentQueue<string>? received = null)
    {
        var status = 'I';

        while (true)
        {
            var (tag, payload) = await session.ReadFrameAsync();

            if (tag == (byte)'X')
            {
                return;
            }

            Assert.Equal((byte)'Q', tag);
            var sql = Encoding.UTF8.GetString(payload, 0, payload.Length - 1);
            received?.Enqueue(sql);
            var statement = sql.StartsWith("/*", StringComparison.Ordinal)
                ? sql[(sql.IndexOf("*/ ", StringComparison.Ordinal) + 3)..]
                : sql;

            switch (statement)
            {
                case "SELECT value FROM t":
                    await session.WriteIntRowDescriptionAsync();
                    await session.WriteTextRowAsync("7");
                    await session.WriteCommandCompleteAsync("SELECT 1");
                    break;
                case "COPY t FROM STDIN":
                    await session.WriteAsync((byte)'G', [0, 0, 0]);

                    while ((await session.ReadFrameAsync()).Tag != (byte)'c')
                    {
                    }

                    await session.WriteCommandCompleteAsync("COPY 2");
                    break;
                case "COPY t TO STDOUT":
                    await session.WriteAsync((byte)'H', [0, 0, 0]);
                    await session.WriteAsync((byte)'d', "1\n"u8.ToArray());
                    await session.WriteAsync((byte)'c', []);
                    await session.WriteCommandCompleteAsync("COPY 1");
                    break;
                default:
                    status = statement.StartsWith("BEGIN", StringComparison.Ordinal) ? 'T' : 'I';
                    await session.WriteCommandCompleteAsync(status == 'T' ? "BEGIN" : statement);
                    break;
            }

            await session.WriteReadyAsync(status);
        }
    }
}
