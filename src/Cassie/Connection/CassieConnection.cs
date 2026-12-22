using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using System.Text;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Data;
using Cntryl.Cassie.Diagnostics;
using Cntryl.Cassie.Protocol;
using Microsoft.Extensions.Logging;

namespace Cntryl.Cassie.Connection;

/// <summary>Represents an ADO.NET connection to Cassie.</summary>
/// <param name="timeProvider">The clock used for provider timeouts and pool lifetimes.</param>
public sealed partial class CassieConnection(TimeProvider timeProvider) : DbConnection
{
    private const int DefaultFetchSize = 128;
    private readonly Lock _abortGate = new();
    private readonly OperationGate _gate = new();
    private int? _defaultCommandTimeout;
    private string _connectionString = string.Empty;
    private bool _ownsPoolSlot;
    private CassieConnectionPool? _pool;
    private string? _poolKey;
    private byte[] _portalPageFrames = ExtendedQueryMessages.ExecutePageFrames(DefaultFetchSize);
    private PgSession? _session;
    private ConnectionState _state;
    private bool _synchronous;
    private bool _traceContext;
    private TimeSpan? _poolWait;

    /// <summary>Creates a closed connection using the system clock.</summary>
    public CassieConnection() : this(TimeProvider.System)
    {
    }

    /// <summary>Creates a closed connection for a connection string using the system clock.</summary>
    /// <param name="connectionString">The connection string to open with.</param>
    public CassieConnection(string? connectionString) : this(TimeProvider.System)
    {
        ConnectionString = connectionString;
    }

    internal Func<CancellationToken, ValueTask<string>>? PasswordProvider { get; init; }

    internal TimeProvider Clock { get; } = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    /// <inheritdoc />
    [AllowNull]
    public override string ConnectionString
    {
        get => _connectionString;
        set
        {
            if (_state != ConnectionState.Closed)
            {
                throw new InvalidOperationException(
                    "The connection string cannot be changed while the connection is open.");
            }

            var connectionString = value ?? string.Empty;

            if (_connectionString != connectionString)
            {
                _connectionString = connectionString;
                _defaultCommandTimeout = null;
            }
        }
    }

    /// <inheritdoc />
    public override string Database
    {
        get
        {
            CassieConnectionStringBuilder settings = [with(_connectionString)];
            return string.IsNullOrWhiteSpace(settings.Database) ? settings.Username : settings.Database;
        }
    }

    /// <inheritdoc />
    public override string DataSource => new CassieConnectionStringBuilder(_connectionString).Host;

    /// <inheritdoc />
    public override string ServerVersion => _state == ConnectionState.Open && _session is not null
        ? _session.ServerVersion
        : throw new InvalidOperationException("The connection is not open.");

    /// <inheritdoc />
    public override ConnectionState State => _state;

    /// <summary>Gets the provider factory, so <c>DbProviderFactories.GetFactory(connection)</c> resolves Cassie.</summary>
    protected override DbProviderFactory DbProviderFactory => CassieProviderFactory.Instance;

    /// <inheritdoc />
    public override int ConnectionTimeout => new CassieConnectionStringBuilder(_connectionString).Timeout;

    /// <summary>Gets or sets the logger factory used for sanitized provider lifecycle and failure logs.</summary>
    /// <remarks>
    ///     The factory is owned by the caller. Log messages exclude SQL, parameter values, credentials, and server error
    ///     details.
    /// </remarks>
    public ILoggerFactory? LoggerFactory { get; set; }

    internal Guid SessionIdentity { get; private set; }

    internal ILogger? Logger => LoggerFactory?.CreateLogger("Cntryl.Cassie.CassieConnection");

    /// <summary>Gets the session DateStyle, or null when the server reported a value this provider cannot parse.</summary>
    internal CassieDateStyle? DateStyle => _session is null ? CassieDateStyle.Default : _session.DateStyle.Current;

    private void SetState(ConnectionState state)
    {
        var originalState = _state;

        if (originalState == state)
        {
            return;
        }


        _state = state;
        OnStateChange(new StateChangeEventArgs(originalState, state));
    }

    /// <summary>
    ///     Switches the connection to blocking I/O for a synchronous call. Returns false when an enclosing
    ///     synchronous call already did, so only the outermost call switches back.
    /// </summary>
    internal bool EnterSynchronous()
    {
        if (_synchronous)
        {
            return false;
        }

        _synchronous = true;
        _session?.SynchronousIO = true;
        return true;
    }

    internal void ExitSynchronous()
    {
        _synchronous = false;
        _session?.SynchronousIO = false;
    }

    /// <summary>Runs an operation on the calling thread using blocking I/O.</summary>
    internal void RunSynchronously(Func<Task> operation)
    {
        var entered = EnterSynchronous();

        try
        {
            SynchronousCall.Wait(operation());
        }
        finally
        {
            if (entered)
            {
                ExitSynchronous();
            }
        }
    }

    /// <summary>Runs an operation on the calling thread using blocking I/O.</summary>
    internal T RunSynchronously<T>(Func<Task<T>> operation)
    {
        var entered = EnterSynchronous();

        try
        {
            return SynchronousCall.Wait(operation());
        }
        finally
        {
            if (entered)
            {
                ExitSynchronous();
            }
        }
    }

    /// <summary>Returns the live session, or throws when the connection is not open.</summary>
    private PgSession RequireSession(string message)
    {
        return _state == ConnectionState.Open && _session is not null
            ? _session
            : throw new InvalidOperationException(message);
    }

    /// <inheritdoc />
    public override void ChangeDatabase(string databaseName)
    {
        RunSynchronously(() => ChangeDatabaseAsync(databaseName, CancellationToken.None));
    }

    /// <inheritdoc />
    public override Task ChangeDatabaseAsync(string databaseName, CancellationToken cancellationToken = default)
    {
        return ChangeDatabaseCoreAsync(databaseName, cancellationToken);
    }

    private async Task ChangeDatabaseCoreAsync(string databaseName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(databaseName);

        if (databaseName.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("Database name cannot contain a NUL character.", nameof(databaseName));
        }


        if (_state != ConnectionState.Open)
        {
            throw new InvalidOperationException("The connection must be open to change databases.");
        }

        if (_gate.IsActive)
        {
            throw new InvalidOperationException("The database cannot be changed while a reader is active.");
        }

        if (ActiveTransaction is not null)
        {
            throw new InvalidOperationException("The database cannot be changed while a transaction is active.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        CassieConnectionStringBuilder settings = [with(_connectionString)];
        var currentDatabase = string.IsNullOrWhiteSpace(settings.Database) ? settings.Username : settings.Database;

        if (string.Equals(currentDatabase, databaseName, StringComparison.Ordinal))
        {
            return;
        }


        var previousConnectionString = _connectionString;
        settings.Database = databaseName;
        await CloseAsync().ConfigureAwait(false);
        ConnectionString = settings.ConnectionString;

        try
        {
            await OpenAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            ConnectionString = previousConnectionString;
            throw;
        }
    }

    /// <inheritdoc />
    public override void Open()
    {
        RunSynchronously(() => OpenAsync(CancellationToken.None));
    }

    /// <inheritdoc />
    public override Task OpenAsync(CancellationToken cancellationToken)
    {
        return CassieDiagnostics.MeasureAsync("connection.open", () => OpenCoreAsync(cancellationToken), Logger);
    }

    private async Task OpenCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_state != ConnectionState.Closed)
        {
            throw new InvalidOperationException("The connection is already open or opening.");
        }


        var settings = ValidateSettings();
        _portalPageFrames = ExtendedQueryMessages.ExecutePageFrames(settings.FetchSize);
        _traceContext = settings.TraceContext;
        _poolWait = null;
        _ = settings.IncludeQueryText;
        CassieConnectionPool? pool = null;
        string? poolKey = null;

        if (settings.Pooling)
        {
            (poolKey, pool) = CassieConnectionPools.Get(settings, Clock, PasswordProvider);
        }


        var duration = settings.Timeout > 0 ? TimeSpan.FromSeconds(settings.Timeout) : Timeout.InfiniteTimeSpan;
        using var deadline = new OperationTimeout(duration, Clock, cancellationToken);
        var holdsPoolSlot = false;
        var connecting = false;

        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            SetState(ConnectionState.Connecting);
            PgSession? session = null;

            if (pool is not null)
            {
                (session, poolKey, pool) = await RentFromPoolAsync(settings, poolKey!, pool, _synchronous, deadline.Token)
                    .ConfigureAwait(false);
                holdsPoolSlot = true;
                connecting = session is null;
            }


            if (session is null)
            {
                session = await ConnectPhysicalAsync(settings, deadline, cancellationToken).ConfigureAwait(false);
                pool?.CompleteConnectionOpen();
                connecting = false;
            }

            session.SynchronousIO = _synchronous;
            session.DateStyle.BeginLease();
            session.VectorOid = null;
            session.StatementsToClose = null;
            _session = session;
            _pool = pool;
            _poolKey = poolKey;
            _ownsPoolSlot = pool is not null;
            _pendingQueryCancel = null;
            SessionIdentity = Guid.NewGuid();
            SetState(ConnectionState.Open);
            CassieLogging.ConnectionOpened(Logger);
        }
        catch (OperationCanceledException) when (deadline.Elapsed && !cancellationToken.IsCancellationRequested)
        {
            await AbandonOpenAsync(pool, holdsPoolSlot, connecting).ConfigureAwait(false);
            throw new TimeoutException($"Opening a Cassie connection exceeded {settings.Timeout} seconds.");
        }
        catch
        {
            await AbandonOpenAsync(pool, holdsPoolSlot, connecting).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Connects, negotiates TLS and authenticates. Only this work, not a pooled checkout, gets a span.</summary>
    private async Task<PgSession> ConnectPhysicalAsync(
        CassieConnectionStringBuilder settings,
        OperationTimeout deadline,
        CancellationToken cancellationToken
    )
    {
        using var activity = CassieDiagnostics.StartConnect(settings);

        try
        {
            var password = PasswordProvider is { } provider
                ? await GetPasswordAsync(provider, deadline.Token).ConfigureAwait(false)
                : settings.Password;
            return await PgSessionConnector
                .ConnectAsync(settings, password, PasswordProvider is not null, _synchronous, Clock, deadline.Token)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            var timedOut = exception is OperationCanceledException && deadline.Elapsed &&
                           !cancellationToken.IsCancellationRequested;
            CassieDiagnostics.FailConnect(activity, exception, timedOut);
            throw;
        }
    }

    /// <summary>Keeps the time this open spent waiting for a pool slot until a command can report it.</summary>
    internal void NotePoolWait(TimeSpan duration)
    {
        _poolWait = duration;
    }

    /// <summary>Hands the pool wait to the first command after an open, and to no later one.</summary>
    internal TimeSpan? TakePoolWait()
    {
        var wait = _poolWait;
        _poolWait = null;
        return wait;
    }

    internal static void ValidatePasswordProviderSettings(CassieConnectionStringBuilder settings)
    {
        if (settings.ContainsKey("Password"))
        {
            throw new ArgumentException("A password provider cannot be combined with a Password connection string entry.");
        }
    }

    private async Task<string> GetPasswordAsync(
        Func<CancellationToken, ValueTask<string>> provider,
        CancellationToken cancellationToken
    )
    {
        string password;

        try
        {
            // A synchronous caller may be blocking a synchronization context needed by the callback.
            var pending = _synchronous
                ? Task.Run(async () => await provider(cancellationToken).ConfigureAwait(false), cancellationToken)
                : provider(cancellationToken).AsTask();
            password = await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Callback exceptions can contain credentials. Do not retain the original exception.
            throw new InvalidOperationException("The Cassie password provider failed to supply a password.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        return password is null || password.Contains('\0', StringComparison.Ordinal)
            ? throw new InvalidOperationException("The Cassie password provider returned an invalid password.")
            : password;
    }

    private CassieConnectionStringBuilder ValidateSettings()
    {
        CassieConnectionStringBuilder settings = [with(_connectionString)];

        if (PasswordProvider is not null)
        {
            ValidatePasswordProviderSettings(settings);
        }

        settings.ValidateKeywords();
        ValidateProtocolString(settings.Host, nameof(CassieConnectionStringBuilder.Host));
        ValidateProtocolString(settings.Username, nameof(CassieConnectionStringBuilder.Username));
        ValidateProtocolString(settings.Password, nameof(CassieConnectionStringBuilder.Password));
        ValidateProtocolString(settings.Database, nameof(CassieConnectionStringBuilder.Database));
        ValidateProtocolString(settings.ApplicationName, nameof(CassieConnectionStringBuilder.ApplicationName));
        _ = settings.Options;
        _ = settings.ProtocolVersion;
        ValidateProtocolString(settings.SslRootCertificate, nameof(CassieConnectionStringBuilder.SslRootCertificate));

        if (string.IsNullOrWhiteSpace(settings.Username))
        {
            throw new InvalidOperationException("Username is required.");
        }


        if (string.IsNullOrWhiteSpace(settings.Database))
        {
            settings.Database = settings.Username;
        }

        return settings;
    }

    private async Task<(PgSession? Session, string PoolKey, CassieConnectionPool Pool)> RentFromPoolAsync(
        CassieConnectionStringBuilder settings,
        string poolKey,
        CassieConnectionPool pool,
        bool synchronous,
        CancellationToken cancellationToken
    )
    {
        while (true)
        {
            try
            {
                var (session, _) = await pool.RentAsync(synchronous, cancellationToken, this).ConfigureAwait(false);
                return (session, poolKey, pool);
            }
            catch (ObjectDisposedException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // The pool was cleared while this opener waited; join the replacement pool.
                (poolKey, pool) = CassieConnectionPools.Get(settings, Clock, PasswordProvider);
            }
        }
    }

    private async Task AbandonOpenAsync(CassieConnectionPool? pool, bool holdsPoolSlot, bool connecting)
    {
        await DisposeTransportAsync().ConfigureAwait(false);

        if (holdsPoolSlot)
        {
            pool?.ReleaseReservedSlot(connecting);
        }


        _pool = null;
        _poolKey = null;
        _ownsPoolSlot = false;
        SetState(ConnectionState.Closed);
    }

    /// <inheritdoc />
    public override void Close()
    {
        RunSynchronously(CloseAsync);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && _state != ConnectionState.Closed)
        {
            try
            {
                Close();
            }
            catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException
                                                  or CassieException or TimeoutException)
            {
                // Disposal must not throw; tear the transport down instead.
                AbortTransport();
            }
        }

        base.Dispose(disposing);
    }

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        try
        {
            await CloseAsync().ConfigureAwait(false);
        }
        finally
        {
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public override Task CloseAsync()
    {
        return CassieDiagnostics.MeasureAsync("connection.close", CloseCoreAsync, Logger);
    }

    private async Task CloseCoreAsync()
    {
        PgSession session;
        CassieConnectionPool? pool;
        long serial;
        lock (_abortGate)
        {
            if (_gate.IsActive)
            {
                AbortTransport();
                return;
            }

            if (_session is not { } current || _state != ConnectionState.Open)
            {
                AbortTransport();
                return;
            }

            session = current;
            pool = _pool;
            _gate.Begin();
            serial = _cleanupOperation = _gate.Serial;
        }

        try
        {
            using CleanupDeadline deadline = new(session, Clock);

            if (pool is null)
            {
                await session.WriteFrameAsync(FrontendMessage.Terminate, [], CancellationToken.None)
                    .ConfigureAwait(false);
                return;
            }


            if (ActiveTransaction is not null || session.DateStyle.TransactionStatus != TransactionStatus.Idle)
            {
                await ExecuteSessionCleanupQueryAsync(session, "ROLLBACK").ConfigureAwait(false);
            }

            await ExecuteSessionCleanupQueryAsync(session, "DISCARD ALL").ConfigureAwait(false);
            deadline.Complete();

            lock (_abortGate)
            {
                if (!_gate.IsActive || _gate.Serial != serial)
                {
                    return;
                }

                ActiveTransaction?.MarkCompleted(CassieTransactionOutcome.RolledBack);
                _gate.End();
                _session = null;
                _pool = null;
                _poolKey = null;
                _ownsPoolSlot = false;
                session.SynchronousIO = false;
                SetState(ConnectionState.Closed);
            }

            await pool.ReturnAsync(session).ConfigureAwait(false);
        }
        catch (Exception exception) when (CleanupDeadline.IsTransportFailure(exception) || exception is TimeoutException)
        {
            // A failed reset ends the physical session and frees the reserved slot below.
        }
        finally
        {
            AbortTransport(expectedOperation: serial);
            CassieLogging.ConnectionClosed(Logger);
        }
    }

    private static async Task ExecuteSessionCleanupQueryAsync(PgSession session, string sql)
    {
        await session.WriteFrameAsync(FrontendMessage.Query, Encoding.UTF8.GetBytes(sql + "\0"), CancellationToken.None)
            .ConfigureAwait(false);
        var acknowledged = false;

        while (true)
        {
            var (tag, payload) = await session.ReadFrameAsync(CancellationToken.None).ConfigureAwait(false);

            switch (tag)
            {
                case BackendMessage.CommandComplete when !acknowledged && payload.Length == sql.Length + 1 &&
                                                         payload[^1] == 0 && CommandTag.FromPayload(payload).Matches(sql):
                    ObserveCommandComplete(session, new CommandTag(sql));
                    acknowledged = true;
                    break;
                case BackendMessage.ReadyForQuery when acknowledged &&
                                                       session.DateStyle.TryObserveReadyForQuery(payload) &&
                                                       session.DateStyle.TransactionStatus == TransactionStatus.Idle:
                    return;
                case BackendMessage.ParameterStatus:
                    var (name, value) = ParameterStatusMessage.Parse(payload);
                    session.DateStyle.ApplyParameterStatus(name, value);
                    break;
                case BackendMessage.NoticeResponse:
                case BackendMessage.NotificationResponse:
                    break;
                default:
                    throw new IOException($"Cassie did not confirm {sql} in an idle transaction state.");
            }
        }
    }

    /// <summary>Closes idle physical sessions held by the pool for the specified connection settings.</summary>
    /// <param name="connection">A Cassie connection containing the pool settings to clear.</param>
    public static void ClearPool(CassieConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var key = connection._poolKey ?? (connection._pool is null
            ? CassieConnectionPools.GetKey([with(connection.ConnectionString)])
            : throw new InvalidOperationException("The connection has no pool key."));
        SynchronousCall.Wait(CassieConnectionPools.ClearAsync(key, connection.Clock, connection.PasswordProvider));
    }

    /// <summary>Closes idle physical sessions held by every Cassie connection pool.</summary>
    public static void ClearAllPools()
    {
        SynchronousCall.Wait(CassieConnectionPools.ClearAllAsync());
    }

    internal static void ValidateSqlText(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);

        if (sql.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("SQL text cannot contain a NUL character.", nameof(sql));
        }
    }

    private static void ValidateProtocolString(string value, string parameterName)
    {
        if (value.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException($"{parameterName} cannot contain a NUL character.", parameterName);
        }
    }

    private async Task DisposeTransportAsync()
    {
        if (_session is not null)
        {
            await _session.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Creates a command associated with this connection.</summary>
    public new CassieCommand CreateCommand()
    {
        return (CassieCommand)CreateDbCommand();
    }

    /// <inheritdoc />
    protected override DbCommand CreateDbCommand()
    {
        return new CassieCommand(null, this);
    }
}
