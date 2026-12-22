using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Diagnostics;
using Cntryl.Cassie.Tests.Diagnostics;
using Xunit;

namespace Cntryl.Cassie.Tests.Data;

[Collection(nameof(TraceContractTests))]
public sealed class TransactionContractTests
{
    [Theory]
    [InlineData(IsolationLevel.RepeatableRead)]
    [InlineData(IsolationLevel.Snapshot)]
    public async Task ShouldStartRepeatableReadGivenSnapshotIsolationWhenTransactionBegins(IsolationLevel isolation)
    {
        // Arrange
        var cancellationToken = TestContext.Current.CancellationToken;
        using Activity parent = new("fixture");
        _ = parent.SetIdFormat(ActivityIdFormat.W3C).Start();
        ConcurrentQueue<Activity> activities = new();
        using ActivityListener listenerSource = new()
        {
            ShouldListenTo = static source => source.Name == CassieDiagnostics.Name,
            Sample = static (ref _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.ParentSpanId == parent.SpanId)
                {
                    activities.Enqueue(activity);
                }
            }
        };
        ActivitySource.AddActivityListener(listenerSource);
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () => await ServeRepeatableReadAsync(listener, cancellationToken), cancellationToken);
        await using CassieConnection connection = new()
        {
            ConnectionString =
                $"Host=127.0.0.1;Port={port};Database=ledger;Username=app;SSL Mode=Disable;Timeout=3;Pooling=false;Trace Context=false"
        };
        await connection.OpenAsync(cancellationToken);

        // Act
        await using var transaction = await connection.BeginTransactionAsync(isolation, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        // Assert
        Assert.Equal(isolation, transaction.IsolationLevel);
        await peer;
        var transactionSpans = activities.Where(static activity => activity.OperationName.StartsWith("cassie.transaction.", StringComparison.Ordinal)).ToArray();
        Assert.Equal(["BEGIN", "COMMIT"], transactionSpans.Select(activity => activity.GetTagItem("db.operation.name")));
        Assert.All(transactionSpans, static activity => Assert.Equal("repeatable_read", activity.GetTagItem("cassie.transaction.isolation_level")));
    }

    [Fact]
    public async Task ShouldExecuteSavepointLifecycleGivenReadCommittedTransactionWhenCompleted()
    {
        // Arrange
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () => await ServeTransactionAsync(listener), TestContext.Current.CancellationToken);
        await using CassieConnection connection = new()
        {
            ConnectionString =
                $"Host=127.0.0.1;Port={port};Database=ledger;Username=app;Password=secret;SSL Mode=Disable;Timeout=3;Pooling=false"
        };
        await connection.OpenAsync(TestContext.Current.CancellationToken);

        // Act
        await using DbTransaction transaction =
            await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, TestContext.Current.CancellationToken);
        using DbCommand unassignedCommand = connection.CreateCommand();
        unassignedCommand.CommandText = "SELECT 1";
        var implicitlyEnlistedResult =
            await unassignedCommand.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await transaction.SaveAsync("safe name", TestContext.Current.CancellationToken);
        await transaction.RollbackAsync("safe name", TestContext.Current.CancellationToken);
        await transaction.ReleaseAsync("safe name", TestContext.Current.CancellationToken);
        await transaction.CommitAsync(TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(IsolationLevel.ReadCommitted, transaction.IsolationLevel);
        Assert.Equal(-1, implicitlyEnlistedResult);
        await connection.CloseAsync();
        await peer;
    }

    [Theory]
    [InlineData(IsolationLevel.Chaos)]
    [InlineData(IsolationLevel.Serializable)]
    public void ShouldRejectUnsupportedIsolationGivenIsolationLevelWhenTransactionBegins(IsolationLevel isolation)
    {
        // Arrange
        using CassieConnection connection = new();

        // Act
        var exception = Assert.Throws<NotSupportedException>(() => connection.BeginTransaction(isolation));

        // Assert
        Assert.Contains("Isolation", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(nameof(IsolationLevel.RepeatableRead), exception.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(IsolationLevel.ReadCommitted), exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShouldInvalidateTransactionGivenConnectionClosesWhenTransactionIsActive()
    {
        // Arrange
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peer = Task.Run(async () => await ServeBeginThenCloseAsync(listener),
            TestContext.Current.CancellationToken);
        await using CassieConnection connection = new()
        {
            ConnectionString =
                $"Host=127.0.0.1;Port={port};Database=ledger;Username=app;Password=secret;SSL Mode=Disable;Timeout=3;Pooling=false"
        };
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using DbTransaction transaction =
            await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, TestContext.Current.CancellationToken);

        // Act
        await connection.CloseAsync();
        var exception =
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                transaction.CommitAsync(TestContext.Current.CancellationToken));

        // Assert
        Assert.Contains("no longer active", exception.Message, StringComparison.Ordinal);
        await peer;
    }

    [Fact]
    public async Task ShouldCancelTransactionStartGivenServerWaitsForBeginWhenCancellationIsRequested()
    {
        // Arrange
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        TaskCompletionSource<bool> beginReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = Task.Run(async () => await ServeCancelableBeginAsync(listener, beginReceived),
            TestContext.Current.CancellationToken);
        await using CassieConnection connection = new()
        {
            ConnectionString =
                $"Host=127.0.0.1;Port={port};Database=ledger;Username=app;Password=secret;SSL Mode=Disable;Timeout=3;Pooling=false"
        };
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        using CancellationTokenSource cancellation = new();
        var begin = Task.Run(async () =>
            await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellation.Token));
        _ = await beginReceived.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

        // Act
        await cancellation.CancelAsync();
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            begin.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));
        var state = connection.State;

        // Assert
        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(ConnectionState.Closed, state);
        Assert.NotNull(exception);
        await peer;
    }

    [Fact]
    public async Task ShouldReturnPendingDisposalGivenServerWaitsForRollbackWhenTransactionIsDisposedAsync()
    {
        // Arrange
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        TaskCompletionSource<bool> rollbackReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseRollback = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var peer = Task.Run(async () => await ServeDelayedRollbackAsync(listener, rollbackReceived, releaseRollback),
            TestContext.Current.CancellationToken);
        await using CassieConnection connection = new()
        {
            ConnectionString =
                $"Host=127.0.0.1;Port={port};Database=ledger;Username=app;Password=secret;SSL Mode=Disable;Timeout=3;Pooling=false"
        };
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using DbTransaction transaction =
            await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, TestContext.Current.CancellationToken);

        // Act
        var disposeCall = Task.Run(transaction.DisposeAsync);
        _ = await rollbackReceived.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        ValueTask disposal;

        try
        {
            disposal = await disposeCall.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        }
        catch
        {
            _ = releaseRollback.TrySetResult(true);
            _ = await disposeCall.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
            throw;
        }


        _ = releaseRollback.TrySetResult(true);
        var disposalCompletedBeforeServerResponse = disposal.IsCompleted;
        await disposal;
        await connection.CloseAsync();

        // Assert
        Assert.False(disposalCompletedBeforeServerResponse);
        await peer;
    }

    private static async Task ServeRepeatableReadAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        using var client = await listener.AcceptTcpClientAsync(cancellationToken);
        var stream = client.GetStream();
        var startup = new byte[8];
        await stream.ReadExactlyAsync(startup, cancellationToken);
        await ReadStartupPacketAsync(stream, startup);
        await WriteFrameAsync(stream, (byte)'R', BitConverter.GetBytes(0));
        await WriteFrameAsync(stream, (byte)'Z', [(byte)'I']);
        var begin = await ReadFrontendFrameAsync(stream);
        Assert.Equal("BEGIN ISOLATION LEVEL REPEATABLE READ\0", Encoding.UTF8.GetString(begin.AsSpan(1)));
        await WriteFrameAsync(stream, (byte)'C', "BEGIN\0"u8.ToArray());
        await WriteFrameAsync(stream, (byte)'Z', [(byte)'T']);
        var commit = await ReadFrontendFrameAsync(stream);
        Assert.Equal("COMMIT\0", Encoding.UTF8.GetString(commit.AsSpan(1)));
        await WriteFrameAsync(stream, (byte)'C', "COMMIT\0"u8.ToArray());
        await WriteFrameAsync(stream, (byte)'Z', [(byte)'I']);
    }

    private static async Task ServeTransactionAsync(TcpListener listener)
    {
        using var client = await listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        var startup = new byte[8];
        await stream.ReadExactlyAsync(startup);
        await ReadStartupPacketAsync(stream, startup);
        await WriteFrameAsync(stream, (byte)'R', BitConverter.GetBytes(IPAddress.HostToNetworkOrder(0)));
        await WriteFrameAsync(stream, (byte)'Z', [(byte)'I']);
        string[] expected =
        [
            "BEGIN ISOLATION LEVEL READ COMMITTED", "SELECT 1", "SAVEPOINT \"safe name\"",
            "ROLLBACK TO SAVEPOINT \"safe name\"", "RELEASE SAVEPOINT \"safe name\"", "COMMIT"
        ];

        foreach (var sql in expected)
        {
            var query = await ReadFrontendFrameAsync(stream);
            Assert.Equal(sql + "\0", Encoding.UTF8.GetString(query, 1, query.Length - 1));
            await WriteFrameAsync(stream, (byte)'C', [.. Encoding.UTF8.GetBytes(sql.Split(' ')[0]), 0]);
            await WriteFrameAsync(stream, (byte)'Z', [(byte)'I']);
        }
    }

    private static async Task ServeBeginThenCloseAsync(TcpListener listener)
    {
        using var client = await listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        var startup = new byte[8];
        await stream.ReadExactlyAsync(startup);
        await ReadStartupPacketAsync(stream, startup);
        await WriteFrameAsync(stream, (byte)'R', BitConverter.GetBytes(IPAddress.HostToNetworkOrder(0)));
        await WriteFrameAsync(stream, (byte)'Z', [(byte)'I']);
        var begin = await ReadFrontendFrameAsync(stream);
        Assert.Equal("BEGIN ISOLATION LEVEL READ COMMITTED\0", Encoding.UTF8.GetString(begin, 1, begin.Length - 1));
        await WriteFrameAsync(stream, (byte)'C', [.. Encoding.UTF8.GetBytes("BEGIN"), 0]);
        await WriteFrameAsync(stream, (byte)'Z', [(byte)'T']);
        var terminate = await ReadFrontendFrameAsync(stream);
        Assert.Equal((byte)'X', terminate[0]);
    }

    private static async Task ServeCancelableBeginAsync(TcpListener listener, TaskCompletionSource<bool> beginReceived)
    {
        using var client = await listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        var startup = new byte[8];
        await stream.ReadExactlyAsync(startup);
        await ReadStartupPacketAsync(stream, startup);
        await WriteFrameAsync(stream, (byte)'R', BitConverter.GetBytes(IPAddress.HostToNetworkOrder(0)));
        await WriteFrameAsync(stream, (byte)'Z', [(byte)'I']);
        var begin = await ReadFrontendFrameAsync(stream);
        Assert.Equal("BEGIN ISOLATION LEVEL READ COMMITTED\0", Encoding.UTF8.GetString(begin, 1, begin.Length - 1));
        _ = beginReceived.TrySetResult(true);

        var buffer = new byte[1];

        try
        {
            var received = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromMilliseconds(250));
            Assert.Equal(0, received);
        }
        catch (TimeoutException)
        {
            await WriteFrameAsync(stream, (byte)'C', [.. Encoding.UTF8.GetBytes("BEGIN"), 0]);
            await WriteFrameAsync(stream, (byte)'Z', [(byte)'T']);
            var terminate = await ReadFrontendFrameAsync(stream).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal((byte)'X', terminate[0]);
        }
        catch (IOException)
        {
        }
    }

    private static async Task ServeDelayedRollbackAsync(
        TcpListener listener,
        TaskCompletionSource<bool> rollbackReceived,
        TaskCompletionSource<bool> releaseRollback
    )
    {
        using var client = await listener.AcceptTcpClientAsync();
        var stream = client.GetStream();
        var startup = new byte[8];
        await stream.ReadExactlyAsync(startup);
        await ReadStartupPacketAsync(stream, startup);
        await WriteFrameAsync(stream, (byte)'R', BitConverter.GetBytes(IPAddress.HostToNetworkOrder(0)));
        await WriteFrameAsync(stream, (byte)'Z', [(byte)'I']);

        var begin = await ReadFrontendFrameAsync(stream);
        Assert.Equal("BEGIN ISOLATION LEVEL READ COMMITTED\0", Encoding.UTF8.GetString(begin, 1, begin.Length - 1));
        await WriteFrameAsync(stream, (byte)'C', [.. Encoding.UTF8.GetBytes("BEGIN"), 0]);
        await WriteFrameAsync(stream, (byte)'Z', [(byte)'T']);

        var rollback = await ReadFrontendFrameAsync(stream);
        Assert.Equal("ROLLBACK\0", Encoding.UTF8.GetString(rollback, 1, rollback.Length - 1));
        _ = rollbackReceived.TrySetResult(true);
        _ = await releaseRollback.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await WriteFrameAsync(stream, (byte)'C', [.. Encoding.UTF8.GetBytes("ROLLBACK"), 0]);
        await WriteFrameAsync(stream, (byte)'Z', [(byte)'I']);
        var terminate = await ReadFrontendFrameAsync(stream);
        Assert.Equal((byte)'X', terminate[0]);
    }

    private static async Task ReadStartupPacketAsync(NetworkStream stream, byte[] prefix)
    {
        var length = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(prefix, 0));
        await stream.ReadExactlyAsync(new byte[length - prefix.Length]);
    }

    private static async Task<byte[]> ReadFrontendFrameAsync(NetworkStream stream)
    {
        var header = new byte[5];
        await stream.ReadExactlyAsync(header);
        var length = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(header, 1));
        var payload = new byte[length - 4];
        await stream.ReadExactlyAsync(payload);
        return [header[0], .. payload];
    }

    private static async Task WriteFrameAsync(NetworkStream stream, byte tag, byte[] payload)
    {
        var frame = new byte[payload.Length + 5];
        frame[0] = tag;
        BitConverter.GetBytes(IPAddress.HostToNetworkOrder(payload.Length + 4)).CopyTo(frame, 1);
        payload.CopyTo(frame, 5);
        await stream.WriteAsync(frame);
    }
}
