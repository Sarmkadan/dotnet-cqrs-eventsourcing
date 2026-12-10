#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetCqrsEventSourcing.Application.Services;
using DotNetCqrsEventSourcing.Domain.AggregateRoots;
using DotNetCqrsEventSourcing.Infrastructure.Health;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DotNetCqrsEventSourcing.Infrastructure.Workers;

/// <summary>
/// Background worker that periodically creates snapshots of aggregate states.
/// Snapshots are used to avoid replaying all events when reconstructing an aggregate.
/// Without snapshots, reading an old aggregate requires replaying 1000s of events.
/// With snapshots, only recent events need replay (e.g., last 100 events since snapshot).
/// Runs on a schedule (default every 5 minutes) and only processes aggregates that exceed the event threshold.
/// </summary>
public interface ISnapshotWorker : IHostedService, IHealthContributor
{
    /// <summary>
    /// Manually triggers snapshot creation for a specific aggregate.
    /// </summary>
    Task CreateSnapshotAsync(string aggregateId, CancellationToken cancellationToken = default);
}

public class SnapshotWorker : BackgroundService, ISnapshotWorker
{
    private const int DefaultSnapshotIntervalMinutes = 5;
    private const int DefaultEventsThresholdForSnapshot = 100;

    private readonly Application.Services.IEventStore _eventStore;
    private readonly ISnapshotService _snapshotService;
    private readonly ILogger<SnapshotWorker> _logger;
    private readonly TimeSpan _snapshotInterval;
    private readonly int _eventsThresholdForSnapshot;
    private readonly object _healthLock = new();
    private bool _isRunning;
    private DateTime? _lastHeartbeatUtc;
    private int _consecutiveErrors;

    private const string HealthComponentName = "snapshot-worker";

    public SnapshotWorker(
        Application.Services.IEventStore eventStore,
        ISnapshotService snapshotService,
        ILogger<SnapshotWorker> logger,
        TimeSpan? snapshotInterval = null,
        int eventsThresholdForSnapshot = DefaultEventsThresholdForSnapshot)
    {
        ArgumentNullException.ThrowIfNull(eventStore);
        ArgumentNullException.ThrowIfNull(snapshotService);
        ArgumentNullException.ThrowIfNull(logger);
        _eventStore = eventStore;
        _snapshotService = snapshotService;
        _logger = logger;
        _snapshotInterval = snapshotInterval ?? TimeSpan.FromMinutes(DefaultSnapshotIntervalMinutes);
        _eventsThresholdForSnapshot = eventsThresholdForSnapshot;
    }

    /// <summary>
    /// Runs the snapshot worker on a periodic schedule.
    /// Finds aggregates with many events since last snapshot and creates new snapshots.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Snapshot worker started with interval: {Interval}s", _snapshotInterval.TotalSeconds);
        SetRunning(true);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                RecordHeartbeat();

                try
                {
                    await ProcessSnapshotsAsync(stoppingToken);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in snapshot worker processing");
                    RecordFailedCycle();
                }

                // Wait for the next interval before processing again
                try
                {
                    await Task.Delay(_snapshotInterval, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        finally
        {
            SetRunning(false);
        }

        _logger.LogInformation("Snapshot worker stopped");
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Reports one <c>snapshot-worker</c> component. The worker is unhealthy when its loop is not running
    /// or has not heartbeated for three intervals, and degraded when the last cycle failed at the store level.
    /// </remarks>
    public Task<IReadOnlyList<ComponentHealth>> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        bool isRunning;
        DateTime? lastHeartbeat;
        int consecutiveErrors;

        lock (_healthLock)
        {
            isRunning = _isRunning;
            lastHeartbeat = _lastHeartbeatUtc;
            consecutiveErrors = _consecutiveErrors;
        }

        var component = WorkerLiveness.Describe(
            HealthComponentName,
            isRunning,
            isPaused: false,
            lastHeartbeat,
            _snapshotInterval * 3,
            consecutiveErrors,
            DateTime.UtcNow);

        return Task.FromResult<IReadOnlyList<ComponentHealth>>([component]);
    }

    private void SetRunning(bool isRunning)
    {
        lock (_healthLock)
        {
            _isRunning = isRunning;
        }
    }

    private void RecordHeartbeat()
    {
        lock (_healthLock)
        {
            _lastHeartbeatUtc = DateTime.UtcNow;
        }
    }

    private void RecordSuccessfulCycle()
    {
        lock (_healthLock)
        {
            _consecutiveErrors = 0;
        }
    }

    private void RecordFailedCycle()
    {
        lock (_healthLock)
        {
            _consecutiveErrors++;
        }
    }

    public async Task CreateSnapshotAsync(string aggregateId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNullOrWhiteSpace(aggregateId);

        _logger.LogInformation("Creating snapshot for aggregate {AggregateId}", aggregateId);

        await TryCreateSnapshotAsync(aggregateId, cancellationToken);
    }

    /// <summary>
    /// Rebuilds the aggregate from its stored events and persists a snapshot stamped with the replayed version.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when a snapshot was persisted; <see langword="false"/> when the stream is empty,
    /// the snapshot could not be saved, or an exception was raised (logged, not rethrown).
    /// </returns>
    private async Task<bool> TryCreateSnapshotAsync(string aggregateId, CancellationToken cancellationToken)
    {
        try
        {
            var events = await _eventStore.GetEventsAsync(aggregateId, cancellationToken);

            if (events.Count == 0)
            {
                _logger.LogWarning("No events found for aggregate {AggregateId}, skipping snapshot", aggregateId);
                return false;
            }

            // Rebuild aggregate state from events
            var account = new Account(aggregateId);
            account.ReplayEvents(events);

            // Stamp with the aggregate version, not the event count: after compaction the stream
            // no longer starts at version 1, so the count understates the version.
            var result = await _snapshotService.CreateSnapshotAsync(account, aggregateId, account.Version, cancellationToken);

            if (!result.IsSuccess)
            {
                _logger.LogError("Failed to save snapshot for aggregate {AggregateId}: {Error}", aggregateId, result.Error);
                return false;
            }

            _logger.LogInformation(
                "Snapshot created for aggregate {AggregateId} at event version {Version}",
                aggregateId,
                account.Version
            );
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating snapshot for aggregate {AggregateId}", aggregateId);
            return false;
        }
    }

    /// <summary>
    /// Processes all aggregates that need snapshots.
    /// Finds aggregates where the number of events since the last snapshot exceeds the threshold,
    /// then creates new snapshots for those aggregates.
    /// </summary>
    private async Task ProcessSnapshotsAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("Processing snapshots - interval cycle");

        try
        {
            // Get all aggregate IDs that have events
            // In a production system, this would query a registry or aggregate repository
            // For this implementation, we'll query the event store for distinct aggregate IDs
            var result = await _eventStore.GetEventsByTypeAsync("AccountCreatedEvent", cancellationToken);

            if (!result.IsSuccess || result.Data == null)
            {
                _logger.LogWarning("Failed to retrieve aggregate IDs for snapshot processing: {Error}", result.Error);
                RecordFailedCycle();
                return;
            }

            RecordSuccessfulCycle();

            // Get distinct aggregate IDs from events
            var aggregateIds = result.Data
                .Select(e => e.AggregateId)
                .Distinct()
                .ToList();

            if (aggregateIds.Count == 0)
            {
                _logger.LogDebug("No aggregates found for snapshot processing");
                return;
            }

            _logger.LogInformation("Processing {Count} aggregates for snapshots", aggregateIds.Count);

            // Process each aggregate
            var snapshotsCreated = 0;
            var snapshotsFailed = 0;
            foreach (var aggregateId in aggregateIds)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    // Check if aggregate already has a snapshot
                    var hasSnapshotResult = await _snapshotService.HasSnapshotAsync(aggregateId, cancellationToken);
                    if (!hasSnapshotResult.IsSuccess)
                    {
                        _logger.LogWarning(
                            "Failed to check for existing snapshot for aggregate {AggregateId}: {Error}",
                            aggregateId,
                            hasSnapshotResult.Error
                        );
                        continue;
                    }

                    // Get current aggregate version
                    var versionResult = await _eventStore.GetAggregateVersionAsync(aggregateId, cancellationToken);
                    if (!versionResult.IsSuccess)
                    {
                        _logger.LogWarning(
                            "Failed to get version for aggregate {AggregateId}: {Error}",
                            aggregateId,
                            versionResult.Error
                        );
                        continue;
                    }

                    var currentVersion = versionResult.Data;
                    long lastSnapshotVersion = 0;

                    if (hasSnapshotResult.Data)
                    {
                        // Get latest snapshot to determine events since snapshot
                        var snapshotResult = await _snapshotService.GetLatestSnapshotAsync(aggregateId, cancellationToken);
                        if (snapshotResult.IsSuccess)
                        {
                            lastSnapshotVersion = snapshotResult.Data.Version;
                        }
                    }

                    // Calculate events since last snapshot
                    var eventsSinceSnapshot = currentVersion - lastSnapshotVersion;

                    _logger.LogDebug(
                        "Aggregate {AggregateId}: Current version={CurrentVersion}, Last snapshot={LastSnapshotVersion}, Events since snapshot={EventsSinceSnapshot}",
                        aggregateId,
                        currentVersion,
                        lastSnapshotVersion,
                        eventsSinceSnapshot
                    );

                    // Create snapshot if threshold exceeded
                    if (eventsSinceSnapshot >= _eventsThresholdForSnapshot)
                    {
                        _logger.LogInformation(
                            "Creating snapshot for aggregate {AggregateId} - {EventsSinceSnapshot} events since last snapshot (threshold: {Threshold})",
                            aggregateId,
                            eventsSinceSnapshot,
                            _eventsThresholdForSnapshot
                        );

                        if (await TryCreateSnapshotAsync(aggregateId, cancellationToken))
                        {
                            snapshotsCreated++;
                        }
                        else
                        {
                            snapshotsFailed++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error processing aggregate {AggregateId} for snapshots", aggregateId);
                }
            }

            if (snapshotsFailed > 0)
            {
                RecordFailedCycle();
            }

            _logger.LogInformation("Snapshot processing complete. Created {Count} new snapshots", snapshotsCreated);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error in ProcessSnapshotsAsync");
            RecordFailedCycle();
        }
    }
}
