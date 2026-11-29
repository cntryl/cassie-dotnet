using System.Diagnostics;
using System.Diagnostics.Metrics;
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

    private static readonly Histogram<double> SemanticDuration =
        Meter.CreateHistogram<double>("db.client.operation.duration", "s");

    internal static OperationScope StartOperation(string operation)
    {
        return new OperationScope(operation);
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
        private bool _disposed;
        private bool _failed;
        private bool _failureLogged;

        internal OperationScope(string operation)
        {
            _operation = operation;
            _activity = ActivitySource.StartActivity($"cassie.{operation}", ActivityKind.Client);
            _ = _activity?.SetTag("db.system", "cassie");
            _ = _activity?.SetTag("db.system.name", "cassie");
            _ = _activity?.SetTag("db.operation", operation);
            _ = _activity?.SetTag("db.operation.name", operation.ToUpperInvariant());
        }

        internal void SetQueryDetails(string sql, string? serverAddress, int? serverPort)
        {
            if (_activity is null)
            {
                return;
            }

            var operation = GetSqlOperation(sql);
            var collection = GetCollectionName(sql);
            var name = collection is null ? operation : $"{operation} {collection}";

            _activity.DisplayName = name;
            _ = _activity.SetTag("db.operation.name", operation);
            _ = _activity.SetTag("db.collection.name", collection);

            if (serverAddress is not null)
            {
                _ = _activity.SetTag("server.address", serverAddress);
            }

            if (serverPort is not null)
            {
                _ = _activity.SetTag("server.port", serverPort.Value);
            }
        }

        private static string GetSqlOperation(string sql)
        {
            var trimmed = sql.TrimStart();
            var separator = trimmed.IndexOfAny([' ', '\t', '\r', '\n']);
            var token = separator >= 0 ? trimmed[..separator] : trimmed;

            return token.ToUpperInvariant() switch
            {
                "SELECT" or "INSERT" or "UPDATE" or "DELETE" or "COPY" or "BEGIN" or "COMMIT" or "ROLLBACK"
                    => token.ToUpperInvariant(),
                _ => "QUERY"
            };
        }

        private static string? GetCollectionName(string sql)
        {
            if (GetSqlOperation(sql) is "COPY")
            {
                return null;
            }

            char[] separators = [' ', '\t', '\r', '\n', ',', '(', ')', ';'];
            var words = sql.Split(separators,
                StringSplitOptions.RemoveEmptyEntries);

            for (var index = 0; index < words.Length - 1; index++)
            {
                if (words[index].Equals("FROM", StringComparison.OrdinalIgnoreCase)
                    || words[index].Equals("INTO", StringComparison.OrdinalIgnoreCase)
                    || words[index].Equals("UPDATE", StringComparison.OrdinalIgnoreCase)
                    || words[index].Equals("TABLE", StringComparison.OrdinalIgnoreCase))
                {
                    var candidate = words[index + 1].Trim('"');
                    return candidate;
                }

            }

            return null;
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
            Duration.Record(Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds, tags);
            SemanticDuration.Record(
                Stopwatch.GetElapsedTime(_startedAt).TotalSeconds,
                new("db.system.name", "cassie"),
                new("db.operation.name", _operation.ToUpperInvariant()),
                new("outcome", outcome));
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
    }
}
