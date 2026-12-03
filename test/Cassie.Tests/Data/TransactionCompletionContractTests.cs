using System.Data;
using System.Text;
using Cntryl.Cassie.Connection;
using Cntryl.Cassie.Data;
using Cntryl.Cassie.Tests.Connection;
using Xunit;

namespace Cntryl.Cassie.Tests.Data;

public sealed class TransactionCompletionContractTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(3);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldDiscardSessionGivenActiveReaderWhenTransactionIsDisposed(bool synchronous)
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        using ScriptedServer server = new(async session =>
        {
            await BeginAsync(session);
            await ExpectQueryAsync(session, "SELECT 1");
            await session.WriteIntRowDescriptionAsync();
            await session.WriteCommandCompleteAsync("SELECT 0");
            await session.WriteReadyAsync('T');
            await session.StayVerySilentAsync();
        });
        await using CassieConnection connection = new() { ConnectionString = server.ConnectionString("Pooling=false") };
        await connection.OpenAsync(token);
        var transaction = await connection.BeginTransactionAsync(token);
        using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText = "SELECT 1";
        await using var reader = await query.ExecuteReaderAsync(token);

        // Act
        var closing = synchronous ? Task.Run(transaction.Dispose, token) : transaction.DisposeAsync().AsTask();
        await closing.WaitAsync(TestTimeout, token);

        // Assert
        Assert.Null(transaction.Connection);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldDiscardSessionGivenSilentRollbackWhenTransactionDisposalDeadlineExpires(bool synchronous)
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        using DeadlineClock clock = new();
        TaskCompletionSource<ScriptedSession> rollback = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ScriptedServer server = new(async session =>
        {
            await BeginAsync(session);
            await ExpectQueryAsync(session, "ROLLBACK");
            rollback.SetResult(session);
            await session.StayVerySilentAsync();
        });
        await using CassieConnection connection = new(clock)
        {
            ConnectionString = server.ConnectionString("Pooling=false;Command Timeout=0;Timeout=0")
        };
        await connection.OpenAsync(token);
        var transaction = await connection.BeginTransactionAsync(token);

        // Act
        var closing = synchronous ? Task.Run(transaction.Dispose, token) : transaction.DisposeAsync().AsTask();

        try
        {
            _ = await rollback.Task.WaitAsync(TestTimeout, token);
            clock.Advance(TimeSpan.FromSeconds(5));
            await closing.WaitAsync(TestTimeout, token);

            // Assert
            Assert.Null(transaction.Connection);
            Assert.Equal(ConnectionState.Closed, connection.State);
        }
        finally
        {
            if (rollback.Task.IsCompletedSuccessfully)
            {
                (await rollback.Task).Close();
            }
            else
            {
                await connection.CloseAsync();
            }

            await closing;
        }
    }

    [Fact]
    public async Task ShouldFlushDeferredStatementCloseGivenRollbackInFlightWhenTransactionIsDisposed()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        TaskCompletionSource rollbackReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finishRollback = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource closeReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finishClose = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ScriptedServer server = new(async session =>
        {
            await BeginAsync(session);
            await ExpectQueryAsync(session, "ROLLBACK");
            rollbackReceived.SetResult();
            await finishRollback.Task;
            await session.WriteCommandCompleteAsync("ROLLBACK");
            await session.WriteReadyAsync();
            var (tag, _) = await session.ReadFrameAsync();

            if (tag == (byte)'X')
            {
                return;
            }


            Assert.Equal((byte)'C', tag);
            Assert.Equal((byte)'S', (await session.ReadFrameAsync()).Tag);
            closeReceived.SetResult();
            await finishClose.Task;
            await session.WriteAsync((byte)'3', []);
            await session.WriteReadyAsync();
            await session.ServeQueriesAsync(session.WriteCommandCompleteAsync);
        });
        await using CassieConnection connection = new() { ConnectionString = server.ConnectionString("Pooling=false") };
        await connection.OpenAsync(token);
        var transaction = await connection.BeginTransactionAsync(token);

        // Act
        var disposing = transaction.DisposeAsync().AsTask();

        try
        {
            await rollbackReceived.Task.WaitAsync(TestTimeout, token);
            await connection.CloseServerStatementAsync("prepared_statement", connection.SessionIdentity, token);
            finishRollback.SetResult();
            await closeReceived.Task.WaitAsync(TestTimeout, token);

            // Assert
            Assert.False(disposing.IsCompleted);
            finishClose.SetResult();
            await disposing.WaitAsync(TestTimeout, token);
            Assert.Null(transaction.Connection);
            Assert.Equal(ConnectionState.Open, connection.State);
        }
        finally
        {
            _ = finishRollback.TrySetResult();
            _ = finishClose.TrySetResult();
            await disposing;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShouldReportRollbackAndKeepIdleSessionGivenRollbackAcknowledgementWhenCommitRuns(bool synchronous)
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        using ScriptedServer server = new(async session =>
        {
            await BeginAsync(session);
            await ExpectQueryAsync(session, "COMMIT");
            await session.WriteCommandCompleteAsync("ROLLBACK");
            await session.WriteReadyAsync();
            await session.ServeQueriesAsync(session.WriteCommandCompleteAsync);
        });
        await using CassieConnection connection = new() { ConnectionString = server.ConnectionString("Pooling=false") };
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        var lease = connection.SessionIdentity;

        // Act
        var failure = await Record.ExceptionAsync(() => synchronous ? Task.Run(transaction.Commit, token) :
            transaction.CommitAsync(token));

        // Assert
        Assert.Contains("rolled back", Assert.IsType<CassieException>(failure).Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(CassieTransactionOutcome.RolledBack, transaction.Outcome);
        Assert.Null(transaction.Connection);
        Assert.Equal(ConnectionState.Open, connection.State);
        Assert.Equal(lease, connection.SessionIdentity);
        using var followUp = connection.CreateCommand();
        followUp.CommandText = "SELECT 1";
        _ = await followUp.ExecuteNonQueryAsync(token);
    }

    [Theory]
    [InlineData(null, 'I')]
    [InlineData("COMMIT", 'T')]
    [InlineData("COMMIT\0", 'I')]
    [InlineData("UPDATE 1", 'I')]
    public async Task ShouldDiscardSessionGivenUnconfirmedOutcomeWhenCommitRuns(string? completionTag, char status)
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        using ScriptedServer server = new(async session =>
        {
            await BeginAsync(session);
            await ExpectQueryAsync(session, "COMMIT");

            if (completionTag is not null)
            {
                await session.WriteCommandCompleteAsync(completionTag);
            }


            await session.WriteReadyAsync(status);
            await session.StayVerySilentAsync();
        });
        await using CassieConnection connection = new() { ConnectionString = server.ConnectionString("Pooling=false") };
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);

        // Act
        var failure = await Record.ExceptionAsync(() => transaction.CommitAsync(token));

        // Assert
        _ = Assert.IsType<IOException>(failure);
        Assert.Equal(CassieTransactionOutcome.Unconfirmed, transaction.Outcome);
        Assert.Null(transaction.Connection);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact]
    public async Task ShouldRetireTransactionGivenIdleReplyWhenCancellationRacesCommit()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        TaskCompletionSource commitReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cancelReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ScriptedServer server = new(async session =>
        {
            await BeginAsync(session);
            await ExpectQueryAsync(session, "COMMIT");
            commitReceived.SetResult();
            await cancelReceived.Task.WaitAsync(TestTimeout);
            await session.WriteCommandCompleteAsync("COMMIT");
            await session.WriteReadyAsync();
            await session.ServeQueriesAsync(session.WriteCommandCompleteAsync);
        }, acknowledgeCancel: () =>
        {
            cancelReceived.SetResult();
            return Task.CompletedTask;
        });
        await using CassieConnection connection = new() { ConnectionString = server.ConnectionString("Pooling=false") };
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        using CancellationTokenSource cancellation = new();
        var committing = transaction.CommitAsync(cancellation.Token);
        await commitReceived.Task.WaitAsync(TestTimeout, token);

        // Act
        await cancellation.CancelAsync();
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => committing);

        // Assert
        Assert.Equal(CassieTransactionOutcome.Committed, transaction.Outcome);
        Assert.Null(transaction.Connection);
        Assert.Equal(ConnectionState.Open, connection.State);
    }

    [Fact]
    public async Task ShouldAbortSilentCommitGivenCallerCancellationWhenClockAdvances()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        using var clock = new DeadlineClock();
        TaskCompletionSource commitReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ScriptedServer server = new(async session =>
        {
            await BeginAsync(session);
            await ExpectQueryAsync(session, "COMMIT");
            commitReceived.SetResult();
            await session.StayVerySilentAsync();
        });
        await using CassieConnection connection = new(clock)
        {
            ConnectionString = server.ConnectionString("Pooling=false;Timeout=0;Command Timeout=0")
        };
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        using CancellationTokenSource caller = new();
        var committing = transaction.CommitAsync(caller.Token);
        await commitReceived.Task.WaitAsync(TestTimeout, token);

        // Act
        await caller.CancelAsync();
        await clock.WaitForTimerAsync(TimeSpan.FromSeconds(5), token).WaitAsync(TestTimeout, token);
        clock.Advance(TimeSpan.FromSeconds(5));
        var failure = await Record.ExceptionAsync(() => committing.WaitAsync(TestTimeout, token));

        // Assert
        Assert.Equal(caller.Token, Assert.IsType<OperationCanceledException>(failure, exactMatch: false).CancellationToken);
        Assert.Equal(CassieTransactionOutcome.Unconfirmed, transaction.Outcome);
        Assert.Null(transaction.Connection);
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    [Fact]
    public async Task ShouldLeaveTransactionActiveGivenCanceledTokenWhenCommitStarts()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        using ScriptedServer server = new(async session =>
        {
            await BeginAsync(session);
            await ExpectQueryAsync(session, "ROLLBACK");
            await session.WriteCommandCompleteAsync("ROLLBACK");
            await session.WriteReadyAsync();
            await session.ServeQueriesAsync(session.WriteCommandCompleteAsync);
        });
        await using CassieConnection connection = new() { ConnectionString = server.ConnectionString("Pooling=false") };
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);

        // Act
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => transaction.CommitAsync(new CancellationToken(canceled: true)));

        // Assert
        Assert.Equal(CassieTransactionOutcome.Active, transaction.Outcome);
        await transaction.RollbackAsync(token);
        Assert.Equal(CassieTransactionOutcome.RolledBack, transaction.Outcome);
    }

    [Theory]
    [InlineData("40001", CassieTransactionOutcome.RolledBack, CassieFailureOutcome.StatementFailed)]
    [InlineData("58030", CassieTransactionOutcome.Unconfirmed, CassieFailureOutcome.Unconfirmed)]
    public async Task ShouldClassifyCommitOutcomeGivenSqlStateWhenServerReturnsToIdle(
        string sqlState,
        CassieTransactionOutcome outcome,
        CassieFailureOutcome failureOutcome
    )
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        using ScriptedServer server = new(async session =>
        {
            await BeginAsync(session);
            await ExpectQueryAsync(session, "COMMIT");
            await session.WriteAsync((byte)'E', Encoding.UTF8.GetBytes($"SERROR\0C{sqlState}\0MCommit failed\0\0"));
            await session.WriteReadyAsync();
            await session.ServeQueriesAsync(session.WriteCommandCompleteAsync);
        });
        await using CassieConnection connection = new() { ConnectionString = server.ConnectionString("Pooling=false") };
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);

        // Act
        var error = await Assert.ThrowsAsync<CassieException>(() => transaction.CommitAsync(token));

        // Assert
        Assert.Equal(sqlState, error.SqlState);
        Assert.Equal(failureOutcome, error.Outcome);
        Assert.Equal(outcome, transaction.Outcome);
        Assert.Null(transaction.Connection);
    }

    [Theory]
    [InlineData("SERROR\0C40001\0\0trailing")]
    [InlineData("SERROR\0C58030\0C40001\0\0")]
    public async Task ShouldLeaveCommitUnconfirmedGivenMalformedConflictWhenSessionReceivesIdle(string payload)
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        using ScriptedServer server = new(async session =>
        {
            await BeginAsync(session);
            await ExpectQueryAsync(session, "COMMIT");
            await session.WriteAsync((byte)'E', Encoding.UTF8.GetBytes(payload));
            await session.WriteReadyAsync();
            await session.ServeQueriesAsync(session.WriteCommandCompleteAsync);
        });
        await using CassieConnection connection = new() { ConnectionString = server.ConnectionString("Pooling=false") };
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);

        // Act
        var error = await Record.ExceptionAsync(() => transaction.CommitAsync(token));

        // Assert
        _ = Assert.IsType<IOException>(error);
        Assert.Equal(ConnectionState.Closed, connection.State);
        Assert.Equal(CassieTransactionOutcome.Unconfirmed, transaction.Outcome);
    }

    [Fact]
    public async Task ShouldUseCheckpointGivenLostCommitReplyWhenProjectorReconciles()
    {
        // Arrange
        var token = TestContext.Current.CancellationToken;
        var checkpoint = 0;
        var publications = 0;
        using ScriptedServer server = new(async session =>
        {
            var (_, payload) = await session.ReadFrameAsync();
            var sql = Encoding.UTF8.GetString(payload.AsSpan(0, payload.Length - 1));

            if (sql == "BEGIN ISOLATION LEVEL READ COMMITTED")
            {
                await session.WriteCommandCompleteAsync("BEGIN");
                await session.WriteReadyAsync('T');
                await ExpectQueryAsync(session, "UPDATE projector_checkpoint SET position = 17");
                await session.WriteCommandCompleteAsync("UPDATE 1");
                await session.WriteReadyAsync('T');
                await ExpectQueryAsync(session, "COMMIT");
                _ = Interlocked.Increment(ref publications);
                Volatile.Write(ref checkpoint, 17);
                return;
            }

            Assert.Equal("SELECT position FROM projector_checkpoint", sql);
            await session.WriteIntRowDescriptionAsync("position");
            await session.WriteTextRowAsync(Volatile.Read(ref checkpoint).ToString(System.Globalization.CultureInfo.InvariantCulture));
            await session.WriteCommandCompleteAsync("SELECT 1");
            await session.WriteReadyAsync();
            await session.ServeQueriesAsync(session.WriteCommandCompleteAsync);
        });
        await using CassieConnection connection = new()
        {
            ConnectionString = server.ConnectionString("Pooling=true;Maximum Pool Size=1")
        };
        await connection.OpenAsync(token);
        var oldLease = connection.SessionIdentity;
        await using var transaction = await connection.BeginTransactionAsync(token);
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "UPDATE projector_checkpoint SET position = 17";
            Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
        }

        // Act
        _ = await Assert.ThrowsAnyAsync<IOException>(() => transaction.CommitAsync(token));
        Assert.Equal(CassieTransactionOutcome.Unconfirmed, transaction.Outcome);
        Assert.Equal(ConnectionState.Closed, connection.State);
        await connection.OpenAsync(token);
        using var read = connection.CreateCommand();
        read.CommandText = "SELECT position FROM projector_checkpoint";
        var recoveredPosition = await read.ExecuteScalarAsync(token);

        // Assert
        Assert.Equal(17, recoveredPosition);
        Assert.Equal(1, Volatile.Read(ref publications));
        Assert.NotEqual(oldLease, connection.SessionIdentity);
        Assert.Equal(2, server.Accepted);
    }

    private static async Task BeginAsync(ScriptedSession session)
    {
        await ExpectQueryAsync(session, "BEGIN ISOLATION LEVEL READ COMMITTED");
        await session.WriteCommandCompleteAsync("BEGIN");
        await session.WriteReadyAsync('T');
    }

    private static async Task ExpectQueryAsync(ScriptedSession session, string sql)
    {
        var (tag, payload) = await session.ReadFrameAsync();
        Assert.Equal((byte)'Q', tag);
        Assert.Equal(sql + "\0", Encoding.UTF8.GetString(payload));
    }
}
