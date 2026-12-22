using System.Diagnostics.CodeAnalysis;
using Cntryl.Cassie.Diagnostics;

namespace Cntryl.Cassie.Connection;

[SuppressMessage("Reliability", "CA1001",
    Justification = "Pool semaphores remain live while any lease can be returned or waiting to rent.")]
internal sealed class CassieConnectionPool(
    int maximumPoolSize,
    TimeSpan idleLifetime,
    TimeSpan maximumLifetime,
    TimeProvider clock)
{
    private readonly SemaphoreSlim _changed = new(0);
    private readonly Lock _gate = new();
    private readonly Queue<PgSession> _idle = new();
    private bool _cleared;
    private int _physicalCount;
    private int _connecting;
    private int _waiters;

    internal Task<(PgSession? Session, bool ReservedSlot)> RentAsync(
        bool synchronous,
        CancellationToken cancellationToken,
        CassieConnection? renter = null
    )
    {
        var name = CassiePoolDiagnostics.Register(this);
        return synchronous
            ? Task.FromResult(Rent(name, renter, cancellationToken))
            : RentCoreAsync(name, renter, cancellationToken);
    }

    private async Task<(PgSession? Session, bool ReservedSlot)> RentCoreAsync(
        string name,
        CassieConnection? renter,
        CancellationToken cancellationToken
    )
    {
        long? waitStarted = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (outcome, session) = TryRent();

            switch (outcome)
            {
                case RentOutcome.Rented:
                    RecordSuccessfulWait(name, waitStarted, renter);
                    return (session, session is null);
                case RentOutcome.Stale:
                    await session!.DisposeAsync().ConfigureAwait(false);
                    break;
                default:
                    waitStarted ??= clock.GetTimestamp();
                    try
                    {
                        await _changed.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        StopWaiting();
                    }

                    break;
            }
        }
    }

    /// <summary>The blocking form, used by synchronous opens: it waits on the calling thread.</summary>
    private (PgSession? Session, bool ReservedSlot) Rent(
        string name,
        CassieConnection? renter,
        CancellationToken cancellationToken
    )
    {
        long? waitStarted = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (outcome, session) = TryRent();

            switch (outcome)
            {
                case RentOutcome.Rented:
                    RecordSuccessfulWait(name, waitStarted, renter);
                    return (session, session is null);
                case RentOutcome.Stale:
                    session!.Dispose();
                    break;
                default:
                    waitStarted ??= clock.GetTimestamp();
                    try
                    {
                        _changed.Wait(cancellationToken);
                    }
                    finally
                    {
                        StopWaiting();
                    }

                    break;
            }
        }
    }

    private void RecordSuccessfulWait(string name, long? waitStarted, CassieConnection? renter)
    {
        if (waitStarted is { } started)
        {
            var waited = clock.GetElapsedTime(started);
            renter?.NotePoolWait(waited);
            CassiePoolDiagnostics.RecordWait(name, waited);
        }
    }

    private void StopWaiting()
    {
        lock (_gate)
        {
            _waiters--;
        }
    }

    /// <summary>Takes an idle session, reserves a slot for a new one (a null session), or registers a waiter.</summary>
    private (RentOutcome Outcome, PgSession? Session) TryRent()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_cleared, this);

            if (_idle.TryDequeue(out var available))
            {
                if (!IsUnusable(available))
                {
                    return (RentOutcome.Rented, available);
                }

                _physicalCount--;
                return (RentOutcome.Stale, available);
            }


            if (_physicalCount < maximumPoolSize)
            {
                _physicalCount++;
                _connecting++;
                return (RentOutcome.Rented, null);
            }

            _waiters++;
            return (RentOutcome.MustWait, null);
        }
    }

    internal (int Idle, int Used, int Max)? GetDiagnosticsSnapshot()
    {
        lock (_gate)
        {
            return _cleared ? null : (_idle.Count, _physicalCount - _connecting - _idle.Count, maximumPoolSize);
        }
    }

    private bool IsUnusable(PgSession session)
    {
        var now = clock.GetTimestamp();
        return (idleLifetime > TimeSpan.Zero && clock.GetElapsedTime(session.ReturnedTimestamp, now) > idleLifetime)
               || (maximumLifetime > TimeSpan.Zero &&
                   clock.GetElapsedTime(session.CreatedTimestamp, now) > maximumLifetime)
               || !session.IsTransportAlive();
    }

    internal async ValueTask ReturnAsync(PgSession session)
    {
        session.ReturnedTimestamp = clock.GetTimestamp();
        lock (_gate)
        {
            if (!_cleared)
            {
                _idle.Enqueue(session);

                if (_waiters > 0)
                {
                    _ = _changed.Release();
                }


                return;
            }

            _physicalCount--;
        }

        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            SignalWaiter();
        }
    }

    /// <summary>Marks a reserved slot as a physical session after successful startup.</summary>
    internal void CompleteConnectionOpen()
    {
        lock (_gate)
        {
            _connecting--;
        }
    }

    internal void ReleaseReservedSlot(bool connecting = false)
    {
        lock (_gate)
        {
            _physicalCount--;

            if (connecting)
            {
                _connecting--;
            }
        }

        SignalWaiter();
    }

    internal async Task ClearAsync()
    {
        List<PgSession> sessions;
        lock (_gate)
        {
            _cleared = true;
            sessions = [.. _idle];
            _idle.Clear();
            _physicalCount -= sessions.Count;

            if (_waiters > 0)
            {
                _ = _changed.Release(_waiters);
            }
        }

        foreach (var session in sessions)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void SignalWaiter()
    {
        lock (_gate)
        {
            if (_waiters > 0)
            {
                _ = _changed.Release();
            }
        }
    }

    private enum RentOutcome
    {
        /// <summary>An idle session was taken, or a slot was reserved for a new one.</summary>
        Rented,

        /// <summary>An unusable idle session was removed and must be closed before trying again.</summary>
        Stale,

        /// <summary>The pool is full; the caller is registered as a waiter.</summary>
        MustWait
    }
}
