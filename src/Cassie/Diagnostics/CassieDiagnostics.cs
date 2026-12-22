using System.Data;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using Cntryl.Cassie.Commands;
using Cntryl.Cassie.Connection;
using Microsoft.Extensions.Logging;

namespace Cntryl.Cassie.Diagnostics;

/// <summary>OpenTelemetry-compatible diagnostics for Cassie provider operations.</summary>
/// <remarks>Instrumentation records operation names and outcomes. Sanitized SQL text requires an explicit opt-in.</remarks>
public static class CassieDiagnostics
{
    /// <summary>The name of the provider activity source.</summary>
    public const string Name = "Cntryl.Cassie";

    private static readonly string? Version = ReadVersion();

    /// <summary>Activities emitted for provider operations.</summary>
    public static ActivitySource ActivitySource { get; } = new(Name, Version);

    /// <summary>Metrics emitted for provider operations.</summary>
    public static Meter Meter { get; } = new(Name, Version);

    private static readonly Counter<long> Operations = Meter.CreateCounter<long>("cassie.client.operations");

    private static readonly Histogram<double> Duration =
        Meter.CreateHistogram<double>("cassie.client.operation.duration", "ms");

    private static readonly Histogram<double> SemanticDuration =
        Meter.CreateHistogram<double>("db.client.operation.duration", "s");

    internal static OperationScope StartOperation(string operation)
    {
        return new OperationScope(operation);
    }

    /// <summary>Starts the span for opening one physical connection.</summary>
    internal static Activity? StartConnect(CassieConnectionStringBuilder settings)
    {
        var activity = ActivitySource.StartActivity("cassie.connection.open", ActivityKind.Client);

        if (activity is { IsAllDataRequested: true })
        {
            _ = activity.SetTag("db.system", "cassie");
            _ = activity.SetTag("db.system.name", "cassie");
            _ = activity.SetTag("db.operation", "connection.open");
            _ = activity.SetTag("db.namespace", settings.Database);
            _ = activity.SetTag("server.address", settings.Host);
            _ = activity.SetTag("server.port", settings.Port);
        }

        return activity;
    }

    internal static void FailConnect(Activity? activity, Exception exception, bool timedOut)
    {
        var sqlState = ReadSqlState(exception);
        SetError(activity, timedOut ? nameof(TimeoutException) : sqlState ?? exception.GetType().Name, sqlState);
    }

    private static void SetError(Activity? activity, string errorType, string? sqlState)
    {
        _ = activity?.SetStatus(ActivityStatusCode.Error, errorType);
        _ = activity?.SetTag("error.type", errorType);
        _ = activity?.SetTag("db.response.status_code", sqlState);
    }

    private static string? ReadSqlState(Exception exception)
    {
        return exception is CassieException { SqlState: { Length: 5 } state } &&
               state.All(static character => character is (>= '0' and <= '9') or (>= 'A' and <= 'Z'))
            ? state
            : null;
    }

    /// <summary>The package version, without the source revision the build may append.</summary>
    private static string? ReadVersion()
    {
        return typeof(CassieDiagnostics).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0];
    }

    internal static async Task<int> ObserveCopyAsync(
        string operation,
        CassieConnection connection,
        string sql,
        Func<OperationScope, Task<int>> action
    )
    {
        using var scope = StartOperation(operation);

        try
        {
            scope.SetCommandDetails(connection, sql);
            var rows = await action(scope).ConfigureAwait(false);

            if (operation == "copy.from")
            {
                scope.RecordAffectedRows(rows);
            }

            return rows;
        }
        catch (Exception exception)
        {
            scope.Fail(exception, connection.Logger);
            throw;
        }
    }

    internal static async Task ObserveTransactionAsync(
        string command,
        IsolationLevel isolation,
        Func<OperationScope, Task> action,
        CassieConnection connection
    )
    {
        using var scope = StartOperation(command switch
        {
            "BEGIN" => "transaction.begin",
            "COMMIT" => "transaction.commit",
            _ => "transaction.rollback"
        });
        scope.SetCommandDetails(connection, command);
        scope.SetTransactionDetails(command, isolation);

        try
        {
            await action(scope).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            scope.Fail(exception, connection.Logger);
            throw;
        }
    }

    /// <summary>Counts, times and logs connection work that is not a database operation and gets no span.</summary>
    internal static async Task MeasureAsync(string operation, Func<Task> action, ILogger? logger)
    {
        using OperationScope scope = new(operation, isDatabaseOperation: false);

        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            scope.Fail(exception, logger);
            throw;
        }
    }

    internal sealed class OperationScope : IDisposable
    {
        private readonly Activity? _activity;
        private readonly Lock _gate = new();
        private readonly bool _isDatabaseOperation;
        private readonly string _operation;
        private readonly long _startedAt = Stopwatch.GetTimestamp();
        private string _operationName;
        private string? _collection;
        private string? _address;
        private string? _errorType;
        private string? _sqlState;
        private long? _affectedRows;
        private long? _returnedRows;
        private bool _disposed;
        private bool _failed;
        private bool _failureLogged;

        internal OperationScope(string operation, bool isDatabaseOperation = true)
        {
            _operation = operation;
            _operationName = operation.ToUpperInvariant();
            _isDatabaseOperation = isDatabaseOperation;

            if (!isDatabaseOperation)
            {
                return;
            }

            _activity = ActivitySource.StartActivity($"cassie.{operation}", ActivityKind.Client);
            _ = _activity?.SetTag("db.system", "cassie");
            _ = _activity?.SetTag("db.system.name", "cassie");
            _ = _activity?.SetTag("db.operation", operation);
            _ = _activity?.SetTag("db.operation.name", _operationName);
        }

        internal bool ShouldDescribeQuery => _activity?.IsAllDataRequested == true || SemanticDuration.Enabled;

        internal bool ObserveRows => _activity?.IsAllDataRequested == true && _operation == "query";

        /// <summary>Notes that the statement returns rows, even if none follow.</summary>
        internal void RecordResultSet()
        {
            _returnedRows ??= 0;
        }

        internal void RecordReturnedRow()
        {
            _returnedRows = (_returnedRows ?? 0) + 1;
        }

        /// <summary>Adds the rows one statement reports as changed. A write that matched nothing adds zero.</summary>
        internal void RecordAffectedRows(int count)
        {
            _affectedRows = (_affectedRows ?? 0) + count;
        }

        internal string? GetTraceComment()
        {
            var activity = _activity ?? Activity.Current;
            return activity is { IdFormat: ActivityIdFormat.W3C, Id: { Length: 55 } parent }
                ? $"/*traceparent='{parent}'*/"
                : null;
        }

        internal void SetCommandDetails(CassieConnection connection, string sql, bool hasParameters = false)
        {
            ReportPoolWait(connection);

            if (!ShouldDescribeQuery)
            {
                return;
            }

            CassieConnectionStringBuilder settings = [with(connection.ConnectionString)];
            var database = string.IsNullOrEmpty(settings.Database) ? settings.Username : settings.Database;
            SetQueryDetails(sql, settings.Host, settings.Port, database, hasParameters && settings.IncludeQueryText);
        }

        /// <summary>Names a batch by its distinct operations. A batch of one is described as that statement.</summary>
        internal void SetBatchCommands(IReadOnlyList<CassiePreparedCommand> commands)
        {
            if (!ShouldDescribeQuery || commands.Count == 0)
            {
                return;
            }

            if (commands.Count == 1)
            {
                SetQueryDetails(commands[0].Sql, null, null);
                return;
            }

            // Ordering the names keeps two batches with the same operations under one span name.
            string[] operations =
            [
                .. commands.Select(static command => SqlQuerySummary.Read(command.Sql).Operation)
                    .Distinct(StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
            ];
            _operationName = operations.Length == 1 ? "BATCH " + operations[0] : "BATCH";

            if (_activity is { IsAllDataRequested: true })
            {
                var summary = "BATCH " + string.Join(' ', operations);
                _activity.DisplayName = summary;
                _ = _activity.SetTag("db.operation.name", _operationName);
                _ = _activity.SetTag("db.operation.batch.size", commands.Count);
                _ = _activity.SetTag("db.query.summary", summary);
            }
        }

        internal void SetConnectionDetails(CassieConnection connection)
        {
            ReportPoolWait(connection);

            if (!ShouldDescribeQuery)
            {
                return;
            }

            CassieConnectionStringBuilder settings = [with(connection.ConnectionString)];
            _address = settings.Host;

            if (_activity is { IsAllDataRequested: true })
            {
                _ = _activity.SetTag("db.namespace",
                    string.IsNullOrEmpty(settings.Database) ? settings.Username : settings.Database);
                _ = _activity.SetTag("server.address", settings.Host);
                _ = _activity.SetTag("server.port", settings.Port);
            }
        }

        private void ReportPoolWait(CassieConnection connection)
        {
            if (connection.TakePoolWait() is { } wait)
            {
                _ = _activity?.SetTag("db.client.connection.wait_time", wait.TotalSeconds);
            }
        }

        internal void SetQueryDetails(
            string sql,
            string? serverAddress,
            int? serverPort,
            string? database = null,
            bool includeQueryText = false
        )
        {
            var summary = SqlQuerySummary.Read(sql);
            _operationName = summary.Operation;
            _collection = summary.Collection;
            _address = serverAddress;

            if (_activity is { IsAllDataRequested: true })
            {
                _activity.DisplayName = summary.DisplayName;
                _ = _activity.SetTag("db.operation.name", _operationName);
                _ = _activity.SetTag("db.collection.name", _collection);
                _ = _activity.SetTag("db.query.summary", summary.DisplayName);
                var databaseNamespace = database is not null && summary.Schema is { } schema
                    ? $"{database}.{schema}" : database;
                _ = _activity.SetTag("db.namespace", databaseNamespace);

                if (includeQueryText && SqlQueryText.Sanitize(sql) is { } text)
                {
                    _ = _activity.SetTag("db.query.text", text);
                }

                _ = _activity.SetTag("server.address", serverAddress);
                _ = _activity.SetTag("server.port", serverPort);
            }
        }

        internal void SetTransactionDetails(string command, IsolationLevel isolation)
        {
            _operationName = command;
            _ = _activity?.SetTag("db.operation.name", command);
            _ = _activity?.SetTag("cassie.transaction.isolation_level",
                isolation is IsolationLevel.RepeatableRead or IsolationLevel.Snapshot ? "repeatable_read" : "read_committed");
        }

        public void Dispose()
        {
            string outcome;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                outcome = _failed ? "error" : "success";
            }

            if (Operations.Enabled || Duration.Enabled)
            {
                TagList tags = new()
                {
                    { "db.system", "cassie" },
                    { "db.operation", _operation },
                    { "outcome", outcome }
                };
                Operations.Add(1, tags);
                Duration.Record(Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds, tags);
            }


            if (_isDatabaseOperation && SemanticDuration.Enabled)
            {
                TagList tags = new()
                {
                    { "db.system.name", "cassie" },
                    { "db.operation.name", _operationName },
                    { "outcome", outcome }
                };
                AddTag(ref tags, "db.collection.name", _collection);
                AddTag(ref tags, "server.address", _address);
                AddTag(ref tags, "error.type", _errorType);
                SemanticDuration.Record(Stopwatch.GetElapsedTime(_startedAt).TotalSeconds, tags);
            }


            if (outcome == "success" && _activity is { IsAllDataRequested: true })
            {
                // Setting a null value adds nothing, so each count appears only when the server reported one.
                _ = _activity.SetTag("db.response.returned_rows", _returnedRows);
                _ = _activity.SetTag("cassie.response.affected_rows", _affectedRows);
            }

            _activity?.Dispose();
        }

        private static void AddTag(ref TagList tags, string name, string? value)
        {
            if (value is not null)
            {
                tags.Add(name, value);
            }
        }

        internal void Fail(Exception exception, ILogger? logger = null)
        {
            var shouldLog = false;
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _failed = true;
                _sqlState ??= ReadSqlState(exception);
                _errorType = _sqlState ?? exception.GetType().Name;
                SetError(_activity, _errorType, _sqlState);

                if (logger is not null && !_failureLogged)
                {
                    _failureLogged = true;
                    shouldLog = true;
                }
            }

            if (shouldLog)
            {
                CassieLogging.OperationFailed(logger, _operation, exception.GetType().Name);
            }
        }
    }
}
