using System.Diagnostics;
using System.Diagnostics.Metrics;
using Cntryl.Cassie.Commands;
using Microsoft.Extensions.Logging;

namespace Cntryl.Cassie.Diagnostics;

/// <summary>OpenTelemetry-compatible diagnostics for Cassie provider operations.</summary>
/// <remarks>Instrumentation records operation names and outcomes. It never records SQL, parameter values, or credentials.</remarks>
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

    private static readonly Histogram<double> OperationDuration =
        Meter.CreateHistogram<double>("db.client.operation.duration", "s");

    internal static OperationScope StartOperation(string operation)
    {
        return new OperationScope(operation);
    }

    internal static OperationScope StartOperation(
        string operation,
        string? sql,
        string? serverAddress,
        int? serverPort,
        string? database
    )
    {
        return new OperationScope(operation, sql, serverAddress, serverPort, database);
    }

    internal static async Task<T> ObserveAsync<T>(string operation, Func<Task<T>> action, ILogger? logger = null)
    {
        using var scope = StartOperation(operation);

        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            scope.Fail(exception, logger);
            throw;
        }
    }

    internal static async Task ObserveAsync(string operation, Func<Task> action, ILogger? logger = null)
    {
        using var scope = StartOperation(operation);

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
        private readonly string? _database;
        private readonly string? _collection;
        private readonly string? _operationName;
        private bool _disposed;
        private bool _failed;
        private bool _failureLogged;
        private string? _sqlState;

        internal OperationScope(string operation)
            : this(operation, null, null, null, null)
        {
        }

        internal OperationScope(
            string operation,
            string? sql,
            string? serverAddress,
            int? serverPort,
            string? database
        )
        {
            _operation = operation;
            _database = database;
            (_operationName, _collection) = DescribeSql(operation, sql);
            var spanName = _collection is null
                ? _operationName
                : $"{_operationName} {_collection}";
            _activity = ActivitySource.StartActivity(
                string.IsNullOrEmpty(spanName) ? $"cassie.{operation}" : spanName,
                ActivityKind.Client);
            _ = _activity?.SetTag("db.system", "cassie");
            _ = _activity?.SetTag("db.system.name", "cassie");
            _ = _activity?.SetTag("db.operation", operation);
            _ = _activity?.SetTag("db.operation.name", _operationName);

            if (!string.IsNullOrEmpty(_database))
            {
                _ = _activity?.SetTag("db.namespace", _database);
            }

            if (!string.IsNullOrEmpty(_collection))
            {
                _ = _activity?.SetTag("db.collection.name", _collection);
            }

            if (!string.IsNullOrEmpty(sql))
            {
                var summary = GetQuerySummary(sql);

                if (!string.IsNullOrEmpty(summary))
                {
                    _ = _activity?.SetTag("db.query.summary", summary);
                }
            }

            if (!string.IsNullOrEmpty(serverAddress))
            {
                _ = _activity?.SetTag("server.address", serverAddress);
            }

            if (serverPort is > 0)
            {
                _ = _activity?.SetTag("server.port", serverPort);
            }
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

            KeyValuePair<string, object?>[] tags =
            [
                new("db.system", "cassie"),
                new("db.operation", _operation),
                new("outcome", outcome)
            ];
            Operations.Add(1, tags);
            var elapsed = Stopwatch.GetElapsedTime(_startedAt);
            Duration.Record(elapsed.TotalMilliseconds, tags);
            KeyValuePair<string, object?>[] semanticTags =
            [
                new("db.system.name", "cassie"),
                new("db.operation.name", _operationName ?? _operation),
                new("db.collection.name", _collection ?? ""),
                new("error.type", _sqlState ?? (outcome == "error" ? "exception" : "")),
                new("server.address", "")
            ];
            OperationDuration.Record(elapsed.TotalSeconds, semanticTags);
            _activity?.Dispose();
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
                _sqlState = exception is CassieException cassieException
                    ? cassieException.SqlState
                    : null;

                if (!string.IsNullOrEmpty(_sqlState))
                {
                    _ = _activity?.SetTag("db.response.status_code", _sqlState);
                    _ = _activity?.SetTag("error.type", _sqlState);
                }
                else
                {
                    _ = _activity?.SetTag("error.type", exception.GetType().Name);
                }

                _ = _activity?.SetStatus(ActivityStatusCode.Error, exception.GetType().Name);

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

        private static (string Operation, string? Collection) DescribeSql(string operation, string? sql)
        {
            if (string.IsNullOrWhiteSpace(sql))
            {
                return (operation.ToUpperInvariant(), null);
            }

            foreach (var token in SqlLexicalTraversal.Read(sql))
            {
                if (token.Kind != SqlTokenKind.Identifier)
                {
                    continue;
                }

                var keyword = sql.AsSpan(token.Start, token.Length);

                if (keyword.Equals("select", StringComparison.OrdinalIgnoreCase))
                {
                    return ("SELECT", FindCollection(sql, "from"));
                }

                if (keyword.Equals("insert", StringComparison.OrdinalIgnoreCase))
                {
                    return ("INSERT", FindCollection(sql, "into"));
                }

                if (keyword.Equals("update", StringComparison.OrdinalIgnoreCase))
                {
                    return ("UPDATE", FindCollectionAfterFirst(sql));
                }

                if (keyword.Equals("delete", StringComparison.OrdinalIgnoreCase))
                {
                    return ("DELETE", FindCollection(sql, "from"));
                }

                if (keyword.Equals("copy", StringComparison.OrdinalIgnoreCase))
                {
                    return ("COPY", FindCollectionAfterFirst(sql));
                }

                if (keyword.Equals("begin", StringComparison.OrdinalIgnoreCase))
                {
                    return ("BEGIN", null);
                }

                if (keyword.Equals("commit", StringComparison.OrdinalIgnoreCase))
                {
                    return ("COMMIT", null);
                }

                if (keyword.Equals("rollback", StringComparison.OrdinalIgnoreCase))
                {
                    return ("ROLLBACK", null);
                }
            }

            return (operation.ToUpperInvariant(), null);
        }

        private static string? FindCollection(string sql, string marker)
        {
            var tokens = SqlLexicalTraversal.Read(sql).ToArray();

            for (var i = 0; i < tokens.Length - 1; i++)
            {
                if (tokens[i].Kind != SqlTokenKind.Identifier)
                {
                    continue;
                }

                var text = sql.AsSpan(tokens[i].Start, tokens[i].Length);

                if (text.Equals(marker, StringComparison.OrdinalIgnoreCase))
                {
                    var candidate = tokens[i + 1];

                    if (candidate.Kind is SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier)
                    {
                        return sql.Substring(candidate.Start, candidate.Length).Trim('"');
                    }
                }
            }

            return null;
        }

        private static string? FindCollectionAfterFirst(string sql)
        {
            var sawKeyword = false;

            foreach (var token in SqlLexicalTraversal.Read(sql))
            {
                if (token.Kind != SqlTokenKind.Identifier)
                {
                    continue;
                }

                if (!sawKeyword)
                {
                    sawKeyword = true;
                    continue;
                }

                return sql.Substring(token.Start, token.Length).Trim('"');
            }

            return null;
        }

        private static string GetQuerySummary(string sql)
        {
            foreach (var token in SqlLexicalTraversal.Read(sql))
            {
                if (token.Kind == SqlTokenKind.Identifier)
                {
                    var text = sql.AsSpan(token.Start, token.Length);

                    if (text.Equals("select", StringComparison.OrdinalIgnoreCase))
                    {
                        return "SELECT";
                    }

                    if (text.Equals("insert", StringComparison.OrdinalIgnoreCase))
                    {
                        return "INSERT";
                    }

                    if (text.Equals("update", StringComparison.OrdinalIgnoreCase))
                    {
                        return "UPDATE";
                    }

                    if (text.Equals("delete", StringComparison.OrdinalIgnoreCase))
                    {
                        return "DELETE";
                    }
                }
            }

            return string.Empty;
        }
    }
}
