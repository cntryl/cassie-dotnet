using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Diagnostics;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Cntryl.Cassie.Tests.Diagnostics;

[Collection(nameof(TraceContractTests))]
public sealed class DiagnosticsContractTests
{
    [Theory]
    [InlineData(null, true, true)]
    [InlineData(null, false, true)]
    [InlineData(null, true, false)]
    [InlineData(null, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    public async Task ShouldSendParentOnlyForEnabledSupportedCommandsGivenTraceContextWhenExecuted(
        bool? enabled,
        bool capability,
        bool extended
    )
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        using Activity parent = new("fixture");
        _ = parent.SetIdFormat(ActivityIdFormat.W3C).Start();
        string? sentParent = null;
        using ActivityListener source = new()
        {
            ShouldListenTo = static activitySource => activitySource.Name == CassieDiagnostics.Name,
            Sample = SampleActivity,
            ActivityStarted = activity =>
            {
                if (activity.ParentSpanId == parent.SpanId && activity.OperationName == "cassie.query")
                {
                    sentParent = activity.Id;
                }
            }
        };
        ActivitySource.AddActivityListener(source);
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(cancellationToken);
            return await ServeTracedQueryAsync(client.GetStream(), capability, extended);
        }, cancellationToken);
        await using CassieConnection connection = new()
        {
            ConnectionString =
                $"Host=127.0.0.1;Port={port};Database=ledger;Username=app;SSL Mode=Disable;Pooling=false{(enabled is null ? string.Empty : $";Trace Context={enabled}")}"
        };
        await connection.OpenAsync(cancellationToken);
        using var command = connection.CreateCommand();

        if (extended)
        {
            command.CommandText = "SELECT @value::int";
            _ = command.Parameters.Add(new CassieParameter { ParameterName = "value", Value = 7 });
        }
        else
        {
            command.CommandText = "SELECT 7";
        }

        // Act
        var scalar = await command.ExecuteScalarAsync(cancellationToken);

        // Assert
        var carrier = await peer;
        Assert.Equal(7, scalar);

        if (enabled != false && (!extended || capability))
        {
            if (extended)
            {
                Assert.StartsWith("_cassie.traceparent\0", carrier, StringComparison.Ordinal);
            }


            Assert.NotNull(sentParent);
            Assert.Contains($"/*traceparent='{sentParent}'*/", carrier, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("traceparent", carrier, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ShouldMeasurePoolWaitingGivenFullPoolWhenReservationBecomesAvailable()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        ConcurrentQueue<string> metrics = new();
        using MeterListener listener = new();
        listener.InstrumentPublished = static (instrument, attached) =>
        {
            if (instrument.Meter.Name == CassieDiagnostics.Name)
            {
                attached.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, _, _, _) => metrics.Enqueue(instrument.Name));
        listener.SetMeasurementEventCallback<int>((instrument, _, _, _) => metrics.Enqueue(instrument.Name));
        listener.Start();
        CassieConnectionPool pool = new(1, TimeSpan.Zero, TimeSpan.Zero, TimeProvider.System);
        _ = await pool.RentAsync(false, cancellationToken);
        var waiting = pool.RentAsync(false, cancellationToken);
        Assert.False(waiting.IsCompleted);
        var snapshot = pool.GetDiagnosticsSnapshot();

        // Act
        listener.RecordObservableInstruments();
        pool.ReleaseReservedSlot(connecting: true);
        var (_, reserved) = await waiting;
        pool.ReleaseReservedSlot(connecting: true);
        await pool.ClearAsync();

        // Assert
        Assert.True(reserved);
        Assert.Equal(0, snapshot?.Used);
        Assert.Contains("db.client.connection.count", metrics);
        Assert.Contains("db.client.connection.max", metrics);
        Assert.Contains("db.client.connection.wait_time", metrics);
    }

    [Fact]
    public async Task ShouldKeepPoolUsableGivenThrowingMetricListenerWhenWaiterWakes()
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        CassieConnectionPool pool = new(1, TimeSpan.Zero, TimeSpan.Zero, TimeProvider.System);
        var poolName = CassiePoolDiagnostics.Register(pool);
        using MeterListener listener = new();
        listener.InstrumentPublished = static (instrument, attached) =>
        {
            if (instrument.Name == "db.client.connection.wait_time" && instrument.Meter.Name == CassieDiagnostics.Name)
            {
                attached.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (Equals(tag.Value, poolName))
                {
                    throw new InvalidOperationException("fixture metric listener failure");
                }
            }
        });
        listener.Start();
        _ = await pool.RentAsync(false, cancellationToken);
        var waiting = pool.RentAsync(false, cancellationToken);

        // Act
        pool.ReleaseReservedSlot(connecting: true);
        var (_, reserved) = await waiting;
        pool.ReleaseReservedSlot(connecting: true);
        await pool.ClearAsync();

        // Assert
        Assert.True(reserved);
    }

    [Theory]
    [InlineData("CREATE TABLE IF NOT EXISTS ledger.entries (id int)", "CREATE TABLE ledger.entries", "ledger.entries")]
    [InlineData("/* read */ SELECT trim(BOTH 'x' FROM name) FROM ledger.entries", "SELECT ledger.entries", "ledger.entries")]
    [InlineData("SELECT * FROM foo JOIN bar ON foo.id = bar.id", "SELECT", null)]
    [InlineData("SELECT * FROM ledger.entries ORDER BY id, name", "SELECT ledger.entries", "ledger.entries")]
    [InlineData("SELECT * FROM GRAPH_TABLE (ledger.links MATCH (a) COLUMNS (a.id AS id))", "GRAPH_TABLE ledger.links", "ledger.links")]
    public void ShouldDescribeOnlyOneVerifiedRelationGivenSqlShapeWhenQueryIsObserved(
        string sql,
        string displayName,
        string? relation
    )
    {
        // Arrange
        using Activity parent = new("fixture");
        _ = parent.SetIdFormat(ActivityIdFormat.W3C).Start();
        Activity? query = null;
        using ActivityListener listener = new()
        {
            ShouldListenTo = static source => source.Name == CassieDiagnostics.Name,
            Sample = SampleActivity,
            ActivityStopped = activity =>
            {
                if (activity.ParentSpanId == parent.SpanId)
                {
                    query = activity;
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        // Act
        using (var operation = CassieDiagnostics.StartOperation("query"))
        {
            operation.SetQueryDetails(sql, "localhost", 5432);
            operation.Fail(new CassieException("constraint check", "23505"));
            operation.Fail(new TimeoutException("reader cleanup"));
        }

        // Assert
        Assert.NotNull(query);
        Assert.Equal(displayName, query.DisplayName);
        Assert.Equal(relation, query.GetTagItem("db.collection.name"));
        Assert.Equal(displayName, query.GetTagItem("db.query.summary"));
        Assert.Equal("23505", query.GetTagItem("db.response.status_code"));
        Assert.Equal("23505", query.GetTagItem("error.type"));
        Assert.Null(query.GetTagItem("db.query.text"));
    }

    [Fact]
    public async Task ShouldEmitSanitizedActivitiesAndLowCardinalityMetricsGivenProviderOperationsWhenObserved()
    {
        // Arrange
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            await ReadStartupAsync(stream);
            await WriteFrameAsync(stream, (byte)'R', Int32(0));
            await WriteFrameAsync(stream, (byte)'Z', [(byte)'I']);

            var (queryTag, query) = await ReadFrontendFrameAsync(stream);
            Assert.Equal((byte)'Q', queryTag);
            Assert.Equal("SELECT 1 AS value", CString(query));
            await WriteFrameAsync(stream, (byte)'T', RowDescription("value", 23, 4));
            await WriteFrameAsync(stream, (byte)'D', DataRow(Encoding.UTF8.GetBytes("1")));
            await WriteFrameAsync(stream, (byte)'C', CStringBytes("SELECT 1"));
            await WriteFrameAsync(stream, (byte)'Z', [(byte)'I']);

            var (copyTag, copySql) = await ReadFrontendFrameAsync(stream);
            Assert.Equal((byte)'Q', copyTag);
            Assert.Equal("COPY ledger FROM STDIN WITH (FORMAT csv)", CString(copySql));
            await WriteFrameAsync(stream, (byte)'G', [0, 0, 0]);
            using MemoryStream copiedData = new();

            while (true)
            {
                var (dataTag, payload) = await ReadFrontendFrameAsync(stream);

                if (dataTag == (byte)'c')
                {
                    break;
                }


                Assert.Equal((byte)'d', dataTag);
                copiedData.Write(payload);
            }


            Assert.Equal("1,alpha\n", Encoding.UTF8.GetString(copiedData.ToArray()));
            await WriteFrameAsync(stream, (byte)'C', CStringBytes("COPY 1"));
            await WriteFrameAsync(stream, (byte)'Z', [(byte)'I']);
            Assert.Equal("BEGIN ISOLATION LEVEL READ COMMITTED", CString((await ReadFrontendFrameAsync(stream)).Payload));
            await WriteFrameAsync(stream, (byte)'C', CStringBytes("BEGIN"));
            await WriteFrameAsync(stream, (byte)'Z', [(byte)'T']);
            Assert.Equal("ROLLBACK", CString((await ReadFrontendFrameAsync(stream)).Payload));
            await WriteFrameAsync(stream, (byte)'C', CStringBytes("ROLLBACK"));
            await WriteFrameAsync(stream, (byte)'Z', [(byte)'I']);
            var (terminateTag, _) = await ReadFrontendFrameAsync(stream);
            Assert.Equal((byte)'X', terminateTag);
        }, TestContext.Current.CancellationToken);

        ConcurrentQueue<(string Name, string DisplayName, ActivityStatusCode Status, KeyValuePair<string, object?>[] Tags)> activities =
            new();
        using ActivityListener activityListener = new()
        {
            ShouldListenTo = static source => source.Name == CassieDiagnostics.Name,
            Sample = SampleActivity,
            ActivityStopped = activity =>
                activities.Enqueue((activity.OperationName, activity.DisplayName, activity.Status, activity.TagObjects.ToArray()))
        };
        ActivitySource.AddActivityListener(activityListener);

        ConcurrentQueue<(string Name, double Value, KeyValuePair<string, object?>[] Tags)> measurements = new();
        using MeterListener meterListener = new();
        meterListener.InstrumentPublished = static (instrument, measurementListener) =>
        {
            if (instrument.Meter.Name == CassieDiagnostics.Name)
            {
                measurementListener.EnableMeasurementEvents(instrument);
            }
        };
        meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            measurements.Enqueue((instrument.Name, value, tags.ToArray())));
        meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            measurements.Enqueue((instrument.Name, value, tags.ToArray())));
        meterListener.Start();

        await using CassieConnection connection = new()
        {
            ConnectionString =
                $"Host=127.0.0.1;Port={port};Database=ledger;Username=app;Password=secret-value;SSL Mode=Disable;Timeout=3;Pooling=false;Trace Context=false"
        };

        // Act
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        using (var queryCommand = connection.CreateCommand())
        {
            queryCommand.CommandText = "SELECT 1 AS value";
            Assert.Equal(1, await queryCommand.ExecuteScalarAsync(TestContext.Current.CancellationToken));
        }

        using (var copyCommand = connection.CreateCommand())
        {
            copyCommand.CommandText = "COPY ledger FROM STDIN WITH (FORMAT csv)";
            await using MemoryStream source = new("1,alpha\n"u8.ToArray());
            Assert.Equal(1, await copyCommand.CopyFromAsync(source, TestContext.Current.CancellationToken));
        }

        await using (var transaction = await connection.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        }

        await connection.CloseAsync();
        await peer;

        // Assert
        string[] expectedActivities =
        [
            "cassie.connection.open",
            "cassie.query",
            "cassie.copy.from"
        ];

        foreach (var expectedActivity in expectedActivities)
        {
            var expectedOperation = expectedActivity["cassie.".Length..];
            Assert.Contains(
                activities,
                activity => activity.Name == expectedActivity
                            && activity.Status == ActivityStatusCode.Unset
                            && activity.Tags.Any(tag =>
                                tag.Key == "db.operation" && Equals(tag.Value, expectedOperation)));
        }


        Assert.Contains(measurements, measurement => measurement.Name == "cassie.client.operations");
        Assert.Contains(measurements, measurement => measurement.Name == "cassie.client.operation.duration");

        Assert.DoesNotContain(activities, activity => activity.Name == "cassie.connection.close");

        foreach (var expectedOperation in expectedActivities.Select(static name => name["cassie.".Length..])
                     .Append("connection.close"))
        {
            Assert.Contains(measurements,
                measurement =>
                    measurement.Tags.Any(tag => tag.Key == "db.operation" && Equals(tag.Value, expectedOperation)));
        }


        var diagnostics = string.Join(
            Environment.NewLine,
            activities.SelectMany(activity =>
                    new[] { activity.Name }.Concat(activity.Tags.Select(static tag => $"{tag.Key}={tag.Value}")))
                .Concat(measurements.Select(measurement =>
                    $"{measurement.Name}:{measurement.Value}:{string.Join(',', measurement.Tags.Select(static tag => $"{tag.Key}={tag.Value}"))}")));
        Assert.DoesNotContain("SELECT 1", diagnostics, StringComparison.Ordinal);
        Assert.Contains(activities, activity => activity.DisplayName == "COPY ledger"
            && activity.Tags.Any(tag => tag.Key == "db.operation.name" && Equals(tag.Value, "COPY")));
        Assert.Contains(activities, activity => activity.DisplayName == "BEGIN"
            && activity.Tags.Any(tag => tag.Key == "cassie.transaction.isolation_level" && Equals(tag.Value, "read_committed")));
        Assert.Contains(activities, activity => activity.DisplayName == "ROLLBACK"
            && activity.Tags.Any(tag => tag.Key == "db.namespace" && Equals(tag.Value, "ledger")));
        Assert.DoesNotContain("FROM STDIN", diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value", diagnostics, StringComparison.Ordinal);
        Assert.Contains("db.collection.name=ledger", diagnostics, StringComparison.Ordinal);
        Assert.Contains("db.namespace=ledger", diagnostics, StringComparison.Ordinal);
        Assert.Contains("db.response.returned_rows=1", diagnostics, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldEmitSanitizedLifecycleLogsGivenLoggerFactoryWhenConnectionOpensAndCloses()
    {
        // Arrange
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var startupHeader = new byte[8];
            await stream.ReadExactlyAsync(startupHeader);
            var startupLength = BinaryPrimitives.ReadInt32BigEndian(startupHeader);
            await stream.ReadExactlyAsync(new byte[startupLength - startupHeader.Length]);
            await WriteFrameAsync(stream, (byte)'R', Int32(0));
            await WriteFrameAsync(stream, (byte)'Z', [(byte)'I']);
            var (tag, _) = await ReadFrontendFrameAsync(stream);
            Assert.Equal((byte)'X', tag);
        }, TestContext.Current.CancellationToken);
        using CapturingLoggerFactory loggerFactory = new();
        using CassieConnection connection = new()
        {
            ConnectionString =
                $"Host=127.0.0.1;Port={port};Database=ledger;Username=app;Password=secret-value;SSL Mode=Disable;Timeout=3;Pooling=false"
        };
        var loggerFactoryProperty = typeof(CassieConnection).GetProperty("LoggerFactory")
                                    ?? throw new InvalidOperationException(
                                        "CassieConnection.LoggerFactory is not exposed.");
        loggerFactoryProperty.SetValue(connection, loggerFactory);

        // Act
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await connection.CloseAsync();
        await peer;

        // Assert
        var messages = string.Join(Environment.NewLine, loggerFactory.Messages);
        Assert.Contains("Cassie connection opened.", loggerFactory.Messages);
        Assert.Contains("Cassie connection closed.", loggerFactory.Messages);
        Assert.DoesNotContain("secret-value", messages, StringComparison.Ordinal);
        Assert.DoesNotContain("ledger", messages, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldLogFailureCategoryWithoutServerDetailGivenRejectedPasswordWhenConnectionOpens()
    {
        // Arrange
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            var startupHeader = new byte[8];
            await stream.ReadExactlyAsync(startupHeader);
            var startupLength = BinaryPrimitives.ReadInt32BigEndian(startupHeader);
            await stream.ReadExactlyAsync(new byte[startupLength - startupHeader.Length]);
            await WriteFrameAsync(stream, (byte)'R', Int32(3));
            var (passwordTag, _) = await ReadFrontendFrameAsync(stream);
            Assert.Equal((byte)'p', passwordTag);
            byte[] error =
            [
                (byte)'S', .. Encoding.UTF8.GetBytes("FATAL"), 0, (byte)'C', .. Encoding.UTF8.GetBytes("28P01"), 0,
                (byte)'M', .. Encoding.UTF8.GetBytes("server-detail-secret"), 0, 0
            ];
            await WriteFrameAsync(stream, (byte)'E', error);
        }, TestContext.Current.CancellationToken);
        using CapturingLoggerFactory loggerFactory = new();
        using CassieConnection connection = new()
        {
            ConnectionString =
                $"Host=127.0.0.1;Port={port};Database=ledger;Username=app;Password=secret-value;SSL Mode=Disable;Timeout=3;Pooling=false"
        };
        var loggerFactoryProperty = typeof(CassieConnection).GetProperty("LoggerFactory")
                                    ?? throw new InvalidOperationException(
                                        "CassieConnection.LoggerFactory is not exposed.");
        loggerFactoryProperty.SetValue(connection, loggerFactory);

        // Act
        var exception = await Assert.ThrowsAsync<CassieException>(connection.OpenAsync);
        await peer;

        // Assert
        var messages = string.Join(Environment.NewLine, loggerFactory.Messages);
        Assert.Equal("28P01", exception.SqlState);
        Assert.Contains("connection.open", messages, StringComparison.Ordinal);
        Assert.Contains(nameof(CassieException), messages, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value", messages, StringComparison.Ordinal);
        Assert.DoesNotContain("server-detail-secret", messages, StringComparison.Ordinal);
    }

    private static byte[] Int32(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    private static async Task<string> ServeTracedQueryAsync(NetworkStream stream, bool capability, bool extended)
    {
        await ReadStartupAsync(stream);
        await WriteFrameAsync(stream, (byte)'R', Int32(0));

        if (capability)
        {
            await WriteFrameAsync(stream, (byte)'S', "cassie_traceparent\u00001\0"u8.ToArray());
        }

        await WriteFrameAsync(stream, (byte)'Z', [(byte)'I']);
        var (tag, payload) = await ReadFrontendFrameAsync(stream);
        string carrier;

        if (extended)
        {
            Assert.Equal((byte)'P', tag);
            await WriteFrameAsync(stream, (byte)'1', []);
            (tag, payload) = await ReadFrontendFrameAsync(stream);
            carrier = string.Empty;

            if (tag == (byte)'P')
            {
                carrier = Encoding.UTF8.GetString(payload);
                await WriteFrameAsync(stream, (byte)'1', []);
                (tag, _) = await ReadFrontendFrameAsync(stream);
            }


            Assert.Equal((byte)'B', tag);
            Assert.Equal((byte)'D', (await ReadFrontendFrameAsync(stream)).Tag);
            Assert.Equal((byte)'E', (await ReadFrontendFrameAsync(stream)).Tag);
            Assert.Equal((byte)'H', (await ReadFrontendFrameAsync(stream)).Tag);
            await WriteFrameAsync(stream, (byte)'2', []);
        }
        else
        {
            Assert.Equal((byte)'Q', tag);
            carrier = CString(payload);
        }


        await WriteFrameAsync(stream, (byte)'T', RowDescription("value", 23, 4));
        await WriteFrameAsync(stream, (byte)'D', DataRow("7"u8.ToArray()));
        await WriteFrameAsync(stream, (byte)'C', CStringBytes("SELECT 1"));

        if (extended)
        {
            Assert.Equal((byte)'S', (await ReadFrontendFrameAsync(stream)).Tag);
        }

        await WriteFrameAsync(stream, (byte)'Z', [(byte)'I']);
        return carrier;
    }

    private static async Task ReadStartupAsync(NetworkStream stream)
    {
        var length = new byte[4];
        await stream.ReadExactlyAsync(length);
        var messageLength = BinaryPrimitives.ReadInt32BigEndian(length);
        await stream.ReadExactlyAsync(new byte[messageLength - length.Length]);
    }

    private static ActivitySamplingResult SampleActivity(ref ActivityCreationOptions<ActivityContext> options)
    {
        return ActivitySamplingResult.AllDataAndRecorded;
    }

    private static byte[] Int16(short value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteInt16BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] RowDescription(string name, int oid, short typeSize)
    {
        using MemoryStream payload = new();
        payload.Write(Int16(1));
        payload.Write(CStringBytes(name));
        payload.Write(Int32(0));
        payload.Write(Int16(0));
        payload.Write(Int32(oid));
        payload.Write(Int16(typeSize));
        payload.Write(Int32(-1));
        payload.Write(Int16(0));
        return payload.ToArray();
    }

    private static byte[] DataRow(byte[] value)
    {
        using MemoryStream payload = new();
        payload.Write(Int16(1));
        payload.Write(Int32(value.Length));
        payload.Write(value);
        return payload.ToArray();
    }

    private static byte[] CStringBytes(string value)
    {
        return [.. Encoding.UTF8.GetBytes(value), 0];
    }

    private static string CString(byte[] value)
    {
        var terminator = Array.IndexOf(value, (byte)0);
        return Encoding.UTF8.GetString(value, 0, terminator < 0 ? value.Length : terminator);
    }

    private static async Task<(byte Tag, byte[] Payload)> ReadFrontendFrameAsync(NetworkStream stream)
    {
        var header = new byte[5];
        await stream.ReadExactlyAsync(header);
        var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1));
        var payload = new byte[length - 4];
        await stream.ReadExactlyAsync(payload);
        return (header[0], payload);
    }

    private static async Task WriteFrameAsync(NetworkStream stream, byte tag, byte[] payload)
    {
        var frame = new byte[payload.Length + 5];
        frame[0] = tag;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), payload.Length + 4);
        payload.CopyTo(frame, 5);
        await stream.WriteAsync(frame);
    }

    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        private readonly ConcurrentQueue<string> _messages = new();

        internal string[] Messages => [.. _messages];

        public ILogger CreateLogger(string categoryName)
        {
            return new CapturingLogger(_messages);
        }

        public void AddProvider(ILoggerProvider provider)
        {
            ArgumentNullException.ThrowIfNull(provider);
        }

        public void Dispose()
        {
        }
    }

    private sealed class CapturingLogger(ConcurrentQueue<string> messages) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            messages.Enqueue(formatter(state, exception));
        }
    }
}
