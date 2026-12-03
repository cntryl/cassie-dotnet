using System.Data;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Cntryl.Cassie.Connection;
using Microsoft.Extensions.Logging;

namespace Cntryl.Cassie.Diagnostics;

/// <summary>OpenTelemetry-compatible diagnostics for Cassie provider operations.</summary>
/// <remarks>Instrumentation records operation names and outcomes. Sanitized SQL text requires an explicit opt-in.</remarks>
public static class CassieDiagnostics
{
    /// <summary>The name of the provider activity source.</summary>
    public const string Name = "Cntryl.Cassie";

    /// <summary>Activities emitted for provider operations.</summary>
    public static ActivitySource ActivitySource { get; } = new(Name);

    /// <summary>Metrics emitted for provider operations.</summary>
    public static Meter Meter { get; } = new(Name);

    private static readonly Counter<long> Operations = Meter.CreateCounter<long>("cassie.client.operations");

    private static readonly Histogram<double> Duration =
        Meter.CreateHistogram<double>("cassie.client.operation.duration", "ms");

    private static readonly Histogram<double> SemanticDuration =
        Meter.CreateHistogram<double>("db.client.operation.duration", "s");

    internal static OperationScope StartOperation(string operation)
    {
        return new OperationScope(operation);
    }

    internal static async Task<int> ObserveCopyAsync(
        string operation,
        CassieConnection connection,
        string sql,
        Func<Task<int>> action
    )
    {
        using var scope = StartOperation(operation);

        try
        {
            scope.SetCommandDetails(connection, sql);
            return await action().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            scope.Fail(exception, connection.Logger);
            throw;
        }
    }

    internal static Task ObserveTransactionAsync(
        string command,
        IsolationLevel isolation,
        Func<Task> action,
        CassieConnection connection
    )
    {
        var span = command switch
        {
            "BEGIN" => "transaction.begin",
            "COMMIT" => "transaction.commit",
            _ => "transaction.rollback"
        };
        return ObserveAsync(span, action, connection.Logger, connection, command, isolation);
    }

    internal static async Task ObserveAsync(
        string operation,
        Func<Task> action,
        ILogger? logger = null,
        CassieConnection? connection = null,
        string? transactionCommand = null,
        IsolationLevel isolation = IsolationLevel.Unspecified
    )
    {
        using var scope = StartOperation(operation);

        if (transactionCommand is not null && connection is not null)
        {
            scope.SetCommandDetails(connection, transactionCommand);
            scope.SetTransactionDetails(transactionCommand, isolation);
        }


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
        private readonly string _operation;
        private readonly long _startedAt = Stopwatch.GetTimestamp();
        private string _operationName;
        private string? _collection;
        private string? _address;
        private string? _errorType;
        private string? _sqlState;
        private long _returnedRows;
        private bool _disposed;
        private bool _failed;
        private bool _failureLogged;

        internal OperationScope(string operation)
        {
            _operation = operation;
            _operationName = operation.ToUpperInvariant();
            _activity = ActivitySource.StartActivity($"cassie.{operation}", ActivityKind.Client);
            _ = _activity?.SetTag("db.system", "cassie");
            _ = _activity?.SetTag("db.system.name", "cassie");
            _ = _activity?.SetTag("db.operation", operation);
            _ = _activity?.SetTag("db.operation.name", _operationName);
        }

        internal bool ShouldDescribeQuery => _activity?.IsAllDataRequested == true || SemanticDuration.Enabled;

        internal bool ObserveRows => _activity?.IsAllDataRequested == true && _operation == "query";

        internal void RecordReturnedRow()
        {
            _returnedRows++;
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
            if (!ShouldDescribeQuery)
            {
                return;
            }

            CassieConnectionStringBuilder settings = [with(connection.ConnectionString)];
            var database = string.IsNullOrEmpty(settings.Database) ? settings.Username : settings.Database;
            SetQueryDetails(sql, settings.Host, settings.Port, database, hasParameters && settings.IncludeQueryText);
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


            if (SemanticDuration.Enabled)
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


            if (ObserveRows && outcome == "success")
            {
                _ = _activity?.SetTag("db.response.returned_rows", _returnedRows);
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
                var sqlState = exception is CassieException { SqlState: { Length: 5 } state } &&
                               state.All(static character => character is (>= '0' and <= '9') or (>= 'A' and <= 'Z'))
                    ? state
                    : null;
                _sqlState ??= sqlState;
                _errorType = _sqlState ?? exception.GetType().Name;
                _ = _activity?.SetStatus(ActivityStatusCode.Error, _errorType);
                _ = _activity?.SetTag("error.type", _errorType);
                _ = _activity?.SetTag("db.response.status_code", _sqlState);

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
