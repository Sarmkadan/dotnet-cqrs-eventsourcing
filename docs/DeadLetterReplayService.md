# DeadLetterReplayService

The `DeadLetterReplayService` coordinates the re-dispatch of dead-lettered events back to their originating projection runners. It enforces per-stream ordering guarantees to prevent a projection from regressing past state it has already successfully applied.

## Purpose

When a projection runner fails to process an event after all retry attempts are exhausted, the event is written to the dead-letter store via `IDeadLetterStore`. The `DeadLetterReplayService` provides two primary operations:

1. **Single-entry replay** (`ReplayAsync`) — Re-dispatches one specific dead-letter entry by its ID.
2. **Bulk replay** (`ReplayAllAsync`) — Replays every eligible unresolved entry, optionally scoped to a single projection.

Both operations honor a critical ordering constraint: an entry cannot be replayed if a later event for the same aggregate stream has already been successfully applied to the same projection. This prevents the projection from moving backward in time.

## API

### `DeadLetterReplayService` (Constructor)

```csharp
public DeadLetterReplayService(
    IDeadLetterStore deadLetterStore,
    IEventStore eventStore,
    IEnumerable<IReadModelProjectionRunner> runners,
    ILogger<DeadLetterReplayService> logger)
```

Initializes the service with the stores and projection runners it coordinates.

**Parameters:**
- `deadLetterStore` — Store for reading and marking dead-letter entries.
- `eventStore` — Used to fetch the full event stream for ordering checks.
- `runners` — Registered projection runners; the service locates the runner matching `entry.ProjectionName`.
- `logger` — Structured logger for replay outcomes.

**Throws:** `ArgumentNullException` if any argument is `null`.

---

### `Task<Result> ReplayAsync(string entryId, CancellationToken cancellationToken = default)`

Replays a single dead-letter entry by re-dispatching its event to the projection runner that originally failed to process it, then marks the entry resolved.

**Parameters:**
- `entryId` — Identifier of the dead-letter entry to replay.
- `cancellationToken` — Cancellation token.

**Returns:**
- `Result.Success()` — Event was re-applied and the entry marked resolved.
- `Result.Failure("NOT_FOUND", ...)` — No entry with the given ID exists.
- `Result.Failure("ALREADY_REPROCESSED", ...)` — Entry was already marked reprocessed.
- `Result.Failure("ORDERING_VIOLATION", ...)` — A later version of the same aggregate was already applied to this projection; replay would regress state.
- `Result.Failure("PROJECTION_NOT_FOUND", ...)` — No registered runner matches `entry.ProjectionName`.
- `Result.Failure("REPLAY_FAILED", ...)` — The projection runner rejected the replayed event (original error message preserved).

**Throws:** `ArgumentNullException` if `entryId` is `null`; `ArgumentException` if `entryId` is empty.

---

### `Task<Result<DeadLetterReplayBatchResult>> ReplayAllAsync(string? projectionName = null, CancellationToken cancellationToken = default)`

Replays every eligible, unresolved dead-letter entry, optionally scoped to a single projection. Entries are processed oldest-first per aggregate stream so that ordering constraints are satisfied naturally as earlier entries resolve.

**Parameters:**
- `projectionName` — When supplied, only entries for this projection are replayed; otherwise all unresolved entries across every projection are attempted.
- `cancellationToken` — Cancellation token.

**Returns:** `Result<DeadLetterReplayBatchResult>` containing:
- `Succeeded` — Identifiers of entries that were re-dispatched and marked resolved.
- `Failed` — Identifiers paired with the reason replay did not succeed (ordering violation, runner missing, projector failure, etc.).

**Note:** The batch operation continues through all entries even when individual replays fail. The overall `Result` is successful if the batch completes; inspect `DeadLetterReplayBatchResult.Failed` for partial failures.

---

### `DeadLetterReplayBatchResult` (Record)

```csharp
public sealed record DeadLetterReplayBatchResult(
    IReadOnlyList<string> Succeeded,
    IReadOnlyList<(string EntryId, string Reason)> Failed);
```

Outcome of a bulk dead-letter replay run.

- `Succeeded` — Identifiers of entries that were re-dispatched and marked resolved.
- `Failed` — Identifiers paired with the reason replay did not succeed.

---

## Ordering Guarantee

The service enforces **per-stream ordering**: an entry at aggregate version `V` for projection `P` cannot be replayed if any event with version `> V` for the same aggregate has already been successfully applied to projection `P` (i.e., is no longer dead-lettered for `P`).

### How It Works

1. When `ReplayAsync` is called, `CheckOrderingAsync` first queries the dead-letter store for any *unresolved* entries for the same aggregate and projection.
2. If an unresolved entry with a lower version exists, replaying this entry would reorder the stream — the service refuses with `ORDERING_VIOLATION`.
3. Otherwise it fetches the full event stream for the aggregate from `IEventStore`. If the stream cannot be read, the service refuses with `ORDERING_CHECK_FAILED` rather than replaying unverified.
4. It identifies events with `AggregateVersion > entry.Event.AggregateVersion` that the projection handles (`IReadModelProjectionRunner.CanHandle`). Events the projection ignores are not counted.
5. If such a later version is **not** present in the unresolved dead-letter set for that projection, the projection has already consumed it successfully. Replaying the earlier version would move the projection backward — the service refuses with `ORDERING_VIOLATION`.

### Example Scenario

| Aggregate Version | Event | Dead-Letter Status (Projection: AccountSummary) |
|-------------------|-------|--------------------------------------------------|
| 1 | AccountCreated | ✅ Resolved (replayed earlier) |
| 2 | MoneyDeposited | ❌ **Unresolved** (current entry) |
| 3 | MoneyWithdrawn | ✅ Resolved (applied successfully) |

Replaying version 2 would regress the projection past version 3. The service blocks this with `ORDERING_VIOLATION`.

**Resolution:** Replay version 3 first (if it were also dead-lettered), or manually resolve the ordering conflict by ensuring later versions are replayed before earlier ones. `ReplayAllAsync` processes entries in version order, so this situation resolves naturally when the full batch runs.

---

## Usage

### Example 1: Replay a Single Entry via CLI

```bash
dotnet run -- dead-letter-replay --id "dlq-abc123"
```

### Example 2: Replay All Unresolved Entries for a Projection

```bash
dotnet run -- dead-letter-replay --all --projection "AccountSummaryProjection"
```

### Example 3: List Unresolved Entries Without Replaying

```bash
dotnet run -- dead-letter-replay --list --projection "AccountSummaryProjection"
```

### Example 4: Programmatic Replay

```csharp
var replayService = serviceProvider.GetRequiredService<DeadLetterReplayService>();

// Single entry
var result = await replayService.ReplayAsync("dlq-abc123");
if (result.IsSuccess)
{
    Console.WriteLine("Entry replayed and marked resolved.");
}
else
{
    Console.WriteLine($"Replay failed: {result.ErrorCode} - {result.ErrorMessage}");
}

// Bulk replay (all projections)
var batchResult = await replayService.ReplayAllAsync();
if (batchResult.IsSuccess)
{
    var batch = batchResult.Data!;
    Console.WriteLine($"Succeeded: {batch.Succeeded.Count}, Failed: {batch.Failed.Count}");
    foreach (var (entryId, reason) in batch.Failed)
    {
        Console.WriteLine($"  {entryId}: {reason}");
    }
}
```

---

## Integration with ReadModelProjectionEngine

The `ReadModelProjectionEngine` writes to the dead-letter store when a projector fails permanently (after all retries):

```csharp
// Inside ReadModelProjectionEngine.ApplyWithRetryAsync
if (_options.EnableDeadLetterStore && _deadLetterStore is not null)
{
    var entry = new DeadLetterEntry
    {
        Event = @event,
        ProjectionName = runner.ProjectionName,
        ErrorMessage = ex.Message,
        AttemptCount = attempt + 1
    };
    await _deadLetterStore.WriteAsync(entry, cancellationToken);
}
```

The `DeadLetterReplayService` is the counterpart that reads from this store and re-dispatches to the same runner (`runner.RunAsync(entry.Event)`).

---

## Notes

- **Idempotency:** `ReplayAsync` is idempotent for already-reprocessed entries (returns `ALREADY_REPROCESSED`). `MarkReprocessedAsync` on the store is also idempotent.
- **Thread safety:** The service is safe for concurrent use. The dead-letter store implementation (`InMemoryDeadLetterStore` or a persistent variant) must handle concurrent reads/writes correctly.
- **No automatic retries:** `ReplayAsync` attempts the projection once. If it fails, the entry remains unresolved in the dead-letter store with its original error (not incremented). Callers may retry manually.
- **Projection runner must exist:** The runner registered at engine startup must still be available. If a projection was removed from DI, replay will fail with `PROJECTION_NOT_FOUND`.
- **Checkpoint interaction:** Successful replay advances the projection's checkpoint via the normal `AdvanceCheckpoint` path inside `ReadModelProjectionEngine.RouteAsync` (since `runner.RunAsync` is called directly, the engine's routing logic is bypassed; however, the runner itself typically updates its own state). For full checkpoint consistency, consider using `ReadModelProjectionEngine.RebuildAsync` instead when many entries are involved.
- **Cancellation:** Both methods respect `CancellationToken`. A cancelled bulk replay returns results for entries processed up to that point.