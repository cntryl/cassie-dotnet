using System.Collections.Concurrent;
using System.Diagnostics;
using Cntryl.Cassie.Diagnostics;

namespace Cntryl.Cassie.Tests.Diagnostics;

/// <summary>Records the provider spans that belong to one parent trace.</summary>
internal sealed class SpanRecorder : IDisposable
{
    private readonly Activity _parent = new("fixture");
    private readonly ActivityListener _listener;
    private readonly ConcurrentQueue<Activity> _spans = new();

    internal SpanRecorder()
    {
        _ = _parent.SetIdFormat(ActivityIdFormat.W3C).Start();
        _listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name == CassieDiagnostics.Name,
            Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == _parent.TraceId)
                {
                    _spans.Enqueue(activity);
                }
            }
        };
        ActivitySource.AddActivityListener(_listener);
    }

    internal Activity[] Spans => [.. _spans];

    internal Activity[] Named(string name)
    {
        return [.. _spans.Where(span => span.OperationName == name)];
    }

    public void Dispose()
    {
        _listener.Dispose();
        _parent.Dispose();
    }
}
