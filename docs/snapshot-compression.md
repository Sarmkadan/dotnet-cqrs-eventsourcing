# SnapshotCompressionService

The `SnapshotCompressionService` provides GZip-based compression and decompression of aggregate snapshot data, reducing storage footprint for large serialized aggregate states. It implements the `ISnapshotCompressionService` interface and is designed for use with the event sourcing snapshot infrastructure.

## Purpose

When using event sourcing with snapshots, aggregate state is periodically serialized and stored to avoid replaying the entire event history. For aggregates with large state (e.g., accounts with many transactions, complex domain objects), the serialized JSON can become substantial. `SnapshotCompressionService` transparently compresses this data using GZip, typically achieving 60–90% size reduction, and tracks cumulative statistics for monitoring.

## Architecture

The compression system consists of:

1. **`ISnapshotCompressionService`** — Interface defining the contract for compression, decompression, and statistics.
2. **`SnapshotCompressionService`** — GZip-backed implementation; thread-safe with `Interlocked` counters.
3. **`SnapshotCompressionStats`** — Immutable record of cumulative compression metrics.
4. **`AggregateSnapshot`** (Domain) — The entity that holds compressed/uncompressed data and metadata (`IsCompressed`, `CompressedSize`, `UncompressedSize`, `Checksum`).

## API

### `ISnapshotCompressionService` (Interface)

```csharp
public interface ISnapshotCompressionService
{
    Task<Result<AggregateSnapshot>> CompressAsync(
        AggregateSnapshot snapshot,
        CompressionLevel level = CompressionLevel.Optimal,
        CancellationToken cancellationToken = default);

    Task<Result<string>> DecompressAsync(
        AggregateSnapshot snapshot,
        CancellationToken cancellationToken = default);

    SnapshotCompressionStats GetStats();
}
```

### `SnapshotCompressionService` (Implementation)

#### Constructor

```csharp
public SnapshotCompressionService(ILogger<SnapshotCompressionService> logger)
```

Initializes the service with a required logger. Statistics counters start at zero.

**Parameters:**
- `logger` — Structured logger for compression/decompression outcomes.

**Throws:** `ArgumentNullException` if `logger` is `null`.

---

#### `Task<Result<AggregateSnapshot>> CompressAsync(AggregateSnapshot snapshot, CompressionLevel level = CompressionLevel.Optimal, CancellationToken cancellationToken = default)`

Compresses the snapshot's `AggregateData` in-place using GZip and updates the size metadata on the snapshot. No-ops if already compressed.

**Parameters:**
- `snapshot` — The snapshot to compress. Must have non-null, non-whitespace `AggregateData`.
- `level` — GZip compression level (`Optimal` by default; `Fastest` for speed, `SmallestSize` for maximum reduction).
- `cancellationToken` — Cancellation token.

**Returns:**
- `Result.Success(snapshot)` — Snapshot was compressed (or was already compressed). The snapshot is mutated: `AggregateData` becomes Base64-encoded compressed bytes, `IsCompressed = true`, `CompressedSize` and `UncompressedSize` are set, and `Checksum` is recomputed.
- `Result.Failure("EMPTY_DATA", ...)` — `AggregateData` is `null`, empty, or whitespace-only.
- `Result.Failure("COMPRESSION_FAILED", ...)` — An exception occurred during compression (logged).

**Throws:** `ArgumentNullException` if `snapshot` is `null`.

**Side effects:** Increments internal statistics counters (`_snapshotsProcessed`, `_totalOriginalBytes`, `_totalCompressedBytes`) atomically.

---

#### `Task<Result<string>> DecompressAsync(AggregateSnapshot snapshot, CancellationToken cancellationToken = default)`

Decompresses the snapshot's `AggregateData` and returns the original JSON string. Returns the raw data unchanged if the snapshot is not compressed.

**Parameters:**
- `snapshot` — The snapshot to decompress. If `IsCompressed`, `AggregateData` must be valid Base64-encoded GZip data.
- `cancellationToken` — Cancellation token.

**Returns:**
- `Result.Success(jsonString)` — The decompressed aggregate data (or original data if not compressed).
- `Result.Failure("EMPTY_DATA", ...)` — `AggregateData` is `null`, empty, or whitespace-only on a compressed snapshot.
- `Result.Failure("DECOMPRESSION_FAILED", ...)` — Base64 decoding or GZip decompression failed (logged).

**Throws:** `ArgumentNullException` if `snapshot` is `null`.

---

#### `SnapshotCompressionStats GetStats()`

Returns cumulative compression statistics across all snapshots processed by this service instance.

**Returns:** `SnapshotCompressionStats` with:
- `SnapshotsProcessed` — Total snapshots compressed.
- `TotalOriginalBytes` — Sum of uncompressed byte sizes.
- `TotalCompressedBytes` — Sum of compressed byte sizes.
- `OverallCompressionRatio` — Overall storage saving as percentage (0–100). Returns 0 if no snapshots processed.

---

### `SnapshotCompressionStats` (Record)

```csharp
public sealed class SnapshotCompressionStats
{
    public int SnapshotsProcessed { get; init; }
    public long TotalOriginalBytes { get; init; }
    public long TotalCompressedBytes { get; init; }
    public double OverallCompressionRatio { get; init; }

    public override string ToString()
        => $"SnapshotCompressionStats {{ Processed={SnapshotsProcessed}, " +
           $"Original={TotalOriginalBytes}B, Compressed={TotalCompressedBytes}B, " +
           $"Ratio={OverallCompressionRatio:F1}% }}";
}
```

Immutable statistics snapshot emitted by `GetStats()`.

---

## Integration with AggregateSnapshot

The `AggregateSnapshot` entity (in `Domain/Snapshots/`) cooperates with the compression service:

| Property / Method | Role |
|-------------------|------|
| `IsCompressed` | `true` after successful compression; `DecompressAsync` returns raw data if `false`. |
| `AggregateData` | Holds JSON string (uncompressed) or Base64-encoded GZip bytes (compressed). |
| `UncompressedSize` | Byte length of original JSON (UTF-8). Set during construction and compression. |
| `CompressedSize` | Byte length of compressed data. Set by `MarkCompressed()`. |
| `MarkCompressed(int compressedSize)` | Called by `CompressAsync` to flip `IsCompressed` and record `CompressedSize`. |
| `ComputeChecksum()` | Computes SHA-256 over `AggregateId:Version:AggregateType:AggregateData` for integrity. Called after compression. |
| `VerifyChecksum()` | Recomputes and compares; returns `true` if data unchanged. |
| `GetCompressionRatio()` | Returns percentage reduction: `100 * (1 - CompressedSize / UncompressedSize)`. |
| `GetSizeInKilobytes()` | Returns `CompressedSize / 1024` if compressed, else `UncompressedSize / 1024`. |

---

## Usage

### Example 1: Compress a Snapshot Before Persistence

```csharp
var compressionService = serviceProvider.GetRequiredService<ISnapshotCompressionService>();

// Snapshot created by snapshotter (uncompressed JSON in AggregateData)
var snapshot = new AggregateSnapshot(
    aggregateId: "account-123",
    aggregateType: "Account",
    version: 42,
    aggregateData: JsonSerializer.Serialize(accountState));

// Compress before saving to event store
var result = await compressionService.CompressAsync(snapshot, CompressionLevel.Optimal);
if (result.IsSuccess)
{
    await eventStore.SaveSnapshotAsync(result.Data!);
    Console.WriteLine($"Compressed: {result.Data.GetCompressionRatio():F1}% reduction");
}
```

### Example 2: Decompress When Loading a Snapshot

```csharp
var snapshot = await eventStore.GetLatestSnapshotAsync("account-123");
if (snapshot is not null)
{
    var decompressResult = await compressionService.DecompressAsync(snapshot);
    if (decompressResult.IsSuccess)
    {
        var accountState = JsonSerializer.Deserialize<AccountState>(decompressResult.Data!);
        // Use accountState to hydrate aggregate
    }
}
```

### Example 3: Monitor Compression Effectiveness

```csharp
var stats = compressionService.GetStats();
Console.WriteLine(stats);
// Output: SnapshotCompressionStats { Processed=147, Original=12,450,321B, Compressed=2,189,445B, Ratio=82.4% }

// Log periodically or expose via diagnostics endpoint
_logger.LogInformation("Snapshot compression stats: {Stats}", stats);
```

### Example 4: Custom Compression Level for Large Snapshots

```csharp
// For very large snapshots where CPU is less constrained than storage
var result = await compressionService.CompressAsync(
    snapshot,
    CompressionLevel.SmallestSize); // Maximum compression, slower

// For high-throughput scenarios where latency matters more
var result = await compressionService.CompressAsync(
    snapshot,
    CompressionLevel.Fastest); // Lower compression, minimal CPU
```

---

## Registration

The service is registered automatically via `AddInfrastructure` in `Infrastructure/Extensions/InfrastructureConfiguration.cs`:

```csharp
// Inside AddInfrastructure
services.AddSingleton<ISnapshotCompressionService, SnapshotCompressionService>();
```

No additional configuration is required. The service is a singleton; statistics accumulate for the process lifetime.

---

## Notes

- **Thread Safety**: All public methods are thread-safe. Statistics counters use `Interlocked` operations; `CompressAsync`/`DecompressAsync` can be called concurrently on different snapshots.
- **Idempotency**: `CompressAsync` is idempotent — calling it on an already-compressed snapshot returns `Success` without re-compressing.
- **Checksum Integrity**: After compression, `ComputeChecksum()` is called, so `VerifyChecksum()` will validate the compressed data. If you decompress and re-compress, the checksum changes (different Base64 encoding).
- **Base64 Encoding**: Compressed bytes are stored as Base64 strings to remain compatible with JSON/text-based event stores. This adds ~33% overhead vs. raw bytes, but GZip typically still yields net 60–90% reduction.
- **Cancellation**: Both async methods respect `CancellationToken` during the GZip stream operations.
- **Empty Data Handling**: Snapshots with `null`, empty, or whitespace-only `AggregateData` are rejected with `EMPTY_DATA` to avoid storing meaningless compressed blobs.
- **Statistics Lifetime**: Stats are in-memory only and reset on application restart. For persistent metrics, poll `GetStats()` and export to your observability stack (Prometheus, etc.).
- **CompressionLevel**: Defaults to `Optimal` (balanced). `SmallestSize` uses maximum compression (slower). `Fastest` uses minimal compression (lowest CPU). Choose based on your storage vs. CPU trade-off.