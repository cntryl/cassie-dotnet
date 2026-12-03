using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Tests.Connection;
using Xunit;

namespace Cntryl.Cassie.Tests.Data;

public sealed class ReaderBehaviorContractTests
{
    private static readonly TimeSpan HangGuard = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task ShouldRejectKeyInfoBeforeDispatchGivenMissingOriginSupportWhenReaderIsRequested()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        var executed = 0;
        using ScriptedServer server = new(session => session.ServeQueriesAsync(async sql =>
        {
            Assert.Equal("SELECT id FROM records", sql);
            _ = Interlocked.Increment(ref executed);
            await session.WriteIntRowDescriptionAsync("id");
            await session.WriteTextRowAsync("9");
            await session.WriteCommandCompleteAsync("SELECT 1");
        }));
        await using DbConnection connection = new CassieConnection { ConnectionString = server.ConnectionString("Pooling=false") };
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM records";

        // Act
        var failure = await Record.ExceptionAsync(async () =>
        {
            await using var reader = await command.ExecuteReaderAsync(CommandBehavior.KeyInfo, token);
        });

        // Assert
        Assert.Contains("KeyInfo", Assert.IsType<NotSupportedException>(failure).Message, StringComparison.Ordinal);
        Assert.Equal(0, Volatile.Read(ref executed));
        Assert.Equal(9, await command.ExecuteScalarAsync(token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReadFieldPrefixGivenWithheldDataRowTailWhenSequentialStreamIsUsed(bool text)
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        TaskCompletionSource releaseTail = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var tail = text ? "rest"u8.ToArray() : "040506"u8.ToArray();
        var prefix = text ? "é"u8.ToArray() : "\\x010203"u8.ToArray();
        using ScriptedServer server = new(async session =>
        {
            Assert.Equal((byte)'Q', (await session.ReadFrameAsync()).Tag);
            await session.WriteAsync((byte)'T', ColumnDescription(text ? 25 : 17));
            await session.Stream.WriteAsync(PartialDataRow(prefix, tail.Length));
            await releaseTail.Task;
            await session.Stream.WriteAsync(tail);
            await session.WriteCommandCompleteAsync("SELECT 1");
            await session.WriteReadyAsync();
            await session.ServeQueriesAsync(async _ =>
            {
                await session.WriteIntRowDescriptionAsync();
                await session.WriteTextRowAsync("9");
                await session.WriteCommandCompleteAsync("SELECT 1");
            });
        });
        await using DbConnection connection = new CassieConnection { ConnectionString = server.ConnectionString("Pooling=false") };
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload";
        await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token))
        {
            try
            {
                // Act
                var hasRow = await reader.ReadAsync(token).WaitAsync(HangGuard, token);

                // Assert
                Assert.True(hasRow);

                if (text)
                {
                    using var field = reader.GetTextReader(0);
                    var first = new char[1];
                    Assert.Equal(1, await field.ReadBlockAsync(first, token).AsTask().WaitAsync(HangGuard, token));
                    Assert.Equal('é', first[0]);
                }
                else
                {
                    await using var field = reader.GetStream(0);
                    var first = new byte[3];
                    await field.ReadExactlyAsync(first, token).AsTask().WaitAsync(HangGuard, token);
                    Assert.Equal(new byte[] { 1, 2, 3 }, first);
                }
            }
            finally
            {
                releaseTail.SetResult();
            }

            Assert.False(await reader.ReadAsync(token));
        }

        Assert.Equal(9, await command.ExecuteScalarAsync(token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldRejectKeyInfoWithoutOpeningConnectionGivenDataSourceWhenBatchReaderIsRequested(bool synchronous)
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        using ScriptedServer server = new(session => session.StayVerySilentAsync());
        await using DbDataSource source = new CassieDataSource(server.ConnectionString("Pooling=false"));
        await using var batch = source.CreateBatch();
        var command = batch.CreateBatchCommand();
        command.CommandText = "SELECT id FROM records";
        batch.BatchCommands.Add(command);

        // Act
        var failure = await Record.ExceptionAsync(async () =>
        {
            await using var reader = synchronous
                ? await Task.Run(() => batch.ExecuteReader(CommandBehavior.KeyInfo), token)
                : await batch.ExecuteReaderAsync(CommandBehavior.KeyInfo, token);
        });

        // Assert
        Assert.Contains("KeyInfo", Assert.IsType<NotSupportedException>(failure).Message, StringComparison.Ordinal);
        Assert.Equal(0, server.Accepted);
    }

    [Fact]
    public async Task ShouldRetireTransportGivenCanceledFieldReadWhenDataRowIsIncomplete()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        var clients = 0;
        using ScriptedServer server = new(async session =>
        {
            if (Interlocked.Increment(ref clients) > 1)
            {
                await session.ServeQueriesAsync(session.WriteCommandCompleteAsync);
                return;
            }

            Assert.Equal((byte)'Q', (await session.ReadFrameAsync()).Tag);
            await session.WriteAsync((byte)'T', ColumnDescription(17));
            await session.Stream.WriteAsync(PartialDataRow("\\x01"u8.ToArray(), 4));
            await session.StayVerySilentAsync();
        });
        await using DbConnection connection = new CassieConnection
        {
            ConnectionString = server.ConnectionString("Pooling=true;Maximum Pool Size=1;Command Timeout=0")
        };
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload";
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
        Assert.True(await reader.ReadAsync(token).WaitAsync(HangGuard, token));
        await using var field = reader.GetStream(0);
        var first = new byte[1];
        await field.ReadExactlyAsync(first, token).AsTask().WaitAsync(HangGuard, token);
        Assert.Equal(1, first[0]);
        using CancellationTokenSource caller = new();
        var waiting = field.ReadAsync(new byte[2], caller.Token).AsTask();
        Assert.False(waiting.IsCompleted);

        // Act
        await caller.CancelAsync();
        var failure = await Record.ExceptionAsync(() => waiting.WaitAsync(HangGuard, token));

        // Assert
        Assert.Equal(caller.Token, Assert.IsType<OperationCanceledException>(failure, exactMatch: false).CancellationToken);
        Assert.Equal(ConnectionState.Closed, connection.State);
        await connection.OpenAsync(token);
        Assert.Equal(2, server.Accepted);
    }

    [Fact]
    public async Task ShouldObserveCallerCancellationGivenWithheldLineTailWhenReadingTextAsync()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        TaskCompletionSource releaseTail = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ScriptedServer server = new(async session =>
        {
            Assert.Equal((byte)'Q', (await session.ReadFrameAsync()).Tag);
            await session.WriteAsync((byte)'T', ColumnDescription(25));
            await session.Stream.WriteAsync(PartialDataRow("unfinished"u8.ToArray(), 1));
            await releaseTail.Task;
            await session.Stream.WriteAsync("\n"u8.ToArray());
            await session.WriteCommandCompleteAsync("SELECT 1");
            await session.WriteReadyAsync();
        });
        await using DbConnection connection = new CassieConnection
        {
            ConnectionString = server.ConnectionString("Pooling=false;Command Timeout=0")
        };
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload";
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
        Assert.True(await reader.ReadAsync(token).WaitAsync(HangGuard, token));
        using var field = reader.GetTextReader(0);
        using CancellationTokenSource caller = new();
        var waiting = field.ReadLineAsync(caller.Token).AsTask();

        try
        {
            Assert.False(waiting.IsCompleted);

            // Act
            await caller.CancelAsync();
            var failure = await Record.ExceptionAsync(() => waiting.WaitAsync(HangGuard, token));

            // Assert
            Assert.Equal(caller.Token, Assert.IsType<OperationCanceledException>(failure, exactMatch: false).CancellationToken);
            Assert.Equal(ConnectionState.Closed, connection.State);
        }
        finally
        {
            releaseTail.SetResult();
        }
    }

    [Fact]
    public async Task ShouldReportCommandTimeoutGivenSilentPeerWhenSequentialFieldReadStalls()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        using var clock = new DeadlineClock();
        TaskCompletionSource canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ScriptedServer server = new(async session =>
        {
            Assert.Equal((byte)'Q', (await session.ReadFrameAsync()).Tag);
            await session.WriteAsync((byte)'T', ColumnDescription(17));
            await session.Stream.WriteAsync(PartialDataRow("\\x01"u8.ToArray(), 4));
            await session.StayVerySilentAsync();
        }, acknowledgeCancel: () =>
        {
            canceled.SetResult();
            return Task.CompletedTask;
        });
        await using DbConnection connection = new CassieConnection(clock)
        {
            ConnectionString = server.ConnectionString("Pooling=false;Timeout=0")
        };
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload";
        command.CommandTimeout = 1;
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
        Assert.True(await reader.ReadAsync(token).WaitAsync(HangGuard, token));
        await using var field = reader.GetStream(0);
        await field.ReadExactlyAsync(new byte[1], token).AsTask().WaitAsync(HangGuard, token);
        var waiting = field.ReadAsync(new byte[2], token).AsTask();
        Assert.False(waiting.IsCompleted);

        // Act
        clock.Advance(TimeSpan.FromSeconds(1));
        await canceled.Task.WaitAsync(HangGuard, token);
        await clock.WaitForTimerAsync(TimeSpan.FromSeconds(5), token).WaitAsync(HangGuard, token);
        clock.Advance(TimeSpan.FromSeconds(5));
        var failure = await Record.ExceptionAsync(() => waiting.WaitAsync(HangGuard, token));

        // Assert
        _ = Assert.IsType<TimeoutException>(failure);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact]
    public async Task ShouldKeepFieldReadableGivenInvalidBufferWhenSequentialGetBytesIsCalled()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        using ScriptedServer server = new(async session =>
        {
            Assert.Equal((byte)'Q', (await session.ReadFrameAsync()).Tag);
            await session.WriteAsync((byte)'T', ColumnDescription(17));
            await session.WriteTextRowAsync("\\x0102");
            await session.WriteCommandCompleteAsync("SELECT 1");
            await session.WriteReadyAsync();
            await session.ServeQueriesAsync(session.WriteCommandCompleteAsync);
        });
        await using DbConnection connection = new CassieConnection
        {
            ConnectionString = server.ConnectionString("Pooling=false")
        };
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload";
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
        Assert.True(await reader.ReadAsync(token));

        // Act
        var failure = Record.Exception(() => reader.GetBytes(0, 0, new byte[1], -1, 1));

        // Assert
        _ = Assert.IsType<ArgumentOutOfRangeException>(failure);
        Assert.Equal(new byte[] { 1, 2 }, await reader.GetFieldValueAsync<byte[]>(0, token));
    }

    [Fact]
    public async Task ShouldRetireTransportGivenOversizedFieldLengthWhenSequentialMetadataIsRead()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        using ScriptedServer server = new(async session =>
        {
            Assert.Equal((byte)'Q', (await session.ReadFrameAsync()).Tag);
            await session.WriteAsync((byte)'T', ColumnDescription(25));
            await session.WriteAsync((byte)'D', [0, 1, .. Int32(5)]);
            await session.WriteCommandCompleteAsync("SELECT 1");
            await session.WriteReadyAsync();
        });
        await using DbConnection connection = new CassieConnection
        {
            ConnectionString = server.ConnectionString("Pooling=false")
        };
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload";
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
        Assert.True(await reader.ReadAsync(token));

        // Act
        var failure = await Record.ExceptionAsync(() => reader.IsDBNullAsync(0, token));

        // Assert
        _ = Assert.IsType<IOException>(failure);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact]
    public async Task ShouldReadChunksAndAdvanceGivenMixedFieldsWhenSequentialGettersAreUsed()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        byte[] description = [0, 3, .. ColumnDescription(17).AsSpan(2), .. ColumnDescription(25).AsSpan(2),
            .. ColumnDescription(23).AsSpan(2)];
        byte[] row = [0, 3, .. Int32(10), .. "\\x01020304"u8, .. Int32(6), .. "aébcd"u8, .. Int32(2), .. "42"u8];
        using ScriptedServer server = new(async session =>
        {
            Assert.Equal((byte)'Q', (await session.ReadFrameAsync()).Tag);
            await session.WriteAsync((byte)'T', description);
            await session.WriteAsync((byte)'D', row);
            await session.WriteCommandCompleteAsync("SELECT 1");
            await session.WriteReadyAsync();
            await session.ServeQueriesAsync(session.WriteCommandCompleteAsync);
        });
        await using DbConnection connection = new CassieConnection
        {
            ConnectionString = server.ConnectionString("Pooling=false")
        };
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT bytes, text, value";
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token);
        Assert.True(await reader.ReadAsync(token));
        var bytes = new byte[2];
        var chars = new char[2];

        // Act
        var byteLength = reader.GetBytes(0, 0, null, 0, 0);
        var byteCount = reader.GetBytes(0, 1, bytes, 0, 2);
        var charCount = reader.GetChars(1, 1, chars, 0, 2);
        var value = await reader.GetFieldValueAsync<int>(2, token);

        // Assert
        Assert.Equal(4, byteLength);
        Assert.Equal(2, byteCount);
        Assert.Equal(new byte[] { 2, 3 }, bytes);
        Assert.Equal(2, charCount);
        Assert.Equal("éb", new string(chars));
        Assert.Equal(42, value);
        Assert.False(await reader.ReadAsync(token));
    }

    private static byte[] ColumnDescription(int oid)
    {
        return [0, 1, .. "payload\0"u8, 0, 0, 0, 0, 0, 0, .. Int32(oid), 255, 255, .. Int32(-1), 0, 0];
    }

    private static byte[] PartialDataRow(byte[] prefix, int tailLength)
    {
        var fieldLength = prefix.Length + tailLength;
        return [(byte)'D', .. Int32(10 + fieldLength), 0, 1, .. Int32(fieldLength), .. prefix];
    }

    private static byte[] Int32(int value)
    {
        var bytes = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }
}
