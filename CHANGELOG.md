# Changelog

## 0.5.1

- Stream binary and text fields incrementally with `CommandBehavior.SequentialAccess`. Preserve cancellation and timeout handling during field reads.
- Reject `CommandBehavior.KeyInfo` before dispatch because Cassie result columns lack origin metadata.

## 0.5.0

- Add typed binary bulk copy from `IEnumerable<T>`, `IAsyncEnumerable<T>`, and `DataTable`.
- Add opt-in pgwire 3.2, W3C trace propagation, and repeatable-read transactions. Preserve affected row counts across paged writes and expose zero-column results through ADO.NET.
- Add OpenTelemetry registration for traces and metrics, with opt-in sanitized query text.
- Report startup rejection, acknowledged transaction outcomes, and unconfirmed writes. Classify SQLSTATE `08P01` and `08007` as non-transient.

## 0.4.2

- Improve Cassie database spans and semantic duration metrics.
- Add the NuGet package icon.
