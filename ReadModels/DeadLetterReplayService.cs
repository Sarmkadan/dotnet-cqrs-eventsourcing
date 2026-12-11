#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetCqrsEventSourcing.Application.Services;
using DotNetCqrsEventSourcing.Infrastructure.Utilities;
using DotNetCqrsEventSourcing.Shared;
using DotNetCqrsEventSourcing.Shared.Results;

namespace DotNetCqrsEventSourcing.ReadModels;

/// <summary>
/// Outcome of a bulk dead-letter replay run, capturing which entries were
/// successfully re-dispatched and which were skipped or failed, with reasons.
/// </summary>
/// <param name="Succeeded">Identifiers of entries that were re-dispatched and marked resolved.</param>
/// <param name="Failed">Identifiers paired with the reason replay did not succeed.</param>
public sealed record DeadLetterReplayBatchResult(
    IReadOnlyList<string> Succeeded,
    IReadOnlyList<(string EntryId, string Reason)> Failed);

/// <summary>
/// Re-dispatches dead-lettered events back to their originating projection runner,
/// marking them resolved on success. Enforces per-stream ordering: an entry cannot
/// be replayed while a later event for the same aggregate stream has already been
/// successfully applied to the same projection, since that would let the projection
/// regress past state it has already moved beyond.
/// </summary>
public sealed class DeadLetterReplayService
{
    private readonly IDeadLetterStore _deadLetterStore;
    private readonly IEventStore _eventStore;
    private readonly IReadOnlyList<IReadModelProjectionRunner> _runners;
    private readonly ILogger<DeadLetterReplayService> _logger;

    /// <summary>Initializes the service with the stores and projection runners it coordinates.</summary>
    /// <exception cref="ArgumentNullException">Any constructor argument is <see langword="null"/>.</exception>
    public DeadLetterReplayService(
        IDeadLetterStore deadLetterStore,
        IEventStore eventStore,
        IEnumerable<IReadModelProjectionRunner> runners,
        ILogger<DeadLetterReplayService> logger)
    {
        ArgumentNullException.ThrowIfNull(deadLetterStore);
        ArgumentNullException.ThrowIfNull(eventStore);
        ArgumentNullException.ThrowIfNull(runners);
        ArgumentNullException.ThrowIfNull(logger);

        _deadLetterStore = deadLetterStore;
        _eventStore = eventStore;
        _runners = runners.ToList();
        _logger = logger;
    }

    /// <summary>
    /// Replays a single dead-letter entry by re-dispatching its event to the projection
    /// runner that originally failed to process it, then marks the entry resolved.
    /// </summary>
    /// <param name="entryId">Identifier of the dead-letter entry to replay.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// A successful <see cref="Result"/> when the event was re-applied and the entry marked
    /// resolved; otherwise a failure describing why replay was refused or the projector failed.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="entryId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="entryId"/> is empty.</exception>
    public async Task<Result> ReplayAsync(string entryId, CancellationToken cancellationToken = default)
    {
        Guard.NotNullOrEmpty(entryId);

        var allEntries = await _deadLetterStore.GetAllAsync(includeReprocessed: true, cancellationToken);
        var entry = allEntries.FirstOrDefault(e => e.Id == entryId);

        if (entry is null)
        {
            return Result.Failure("NOT_FOUND", $"Dead-letter entry '{entryId}' not found.");
        }

        if (entry.IsReprocessed)
        {
            return Result.Failure("ALREADY_REPROCESSED", $"Dead-letter entry '{entryId}' was already reprocessed.");
        }

        var runner = _runners.FirstOrDefault(r => r.ProjectionName == entry.ProjectionName);
        if (runner is null)
        {
            return Result.Failure(
                "PROJECTION_NOT_FOUND",
                $"No registered projection runner named '{entry.ProjectionName}' is available to replay this entry.");
        }

        var orderingResult = await CheckOrderingAsync(entry, runner, cancellationToken);
        if (!orderingResult.IsSuccess)
        {
            return orderingResult;
        }

        var runResult = await runner.RunAsync(entry.Event, cancellationToken);
        if (!runResult.IsSuccess)
        {
            _logger.LogWarning(
                "Dead-letter replay failed for entry {EntryId}: {Error}",
                entryId, runResult.ErrorMessage);

            return Result.Failure(
                "REPLAY_FAILED",
                runResult.ErrorMessage ?? "Projection runner rejected the replayed event.");
        }

        var markResult = await _deadLetterStore.MarkReprocessedAsync(entryId, cancellationToken);

        _logger.LogInformation(
            "Dead-letter entry {EntryId} replayed successfully for projection {Projection}.",
            entryId, entry.ProjectionName);

        return markResult;
    }

    /// <summary>
    /// Replays every eligible, unresolved dead-letter entry, optionally scoped to a single
    /// projection. Entries are processed oldest-first per aggregate stream so that ordering
    /// constraints are satisfied naturally as earlier entries resolve.
    /// </summary>
    /// <param name="projectionName">
    /// When supplied, only entries for this projection are replayed; otherwise all
    /// unresolved entries across every projection are attempted.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A summary of which entries succeeded and which were skipped or failed, with reasons.</returns>
    public async Task<Result<DeadLetterReplayBatchResult>> ReplayAllAsync(
        string? projectionName = null,
        CancellationToken cancellationToken = default)
    {
        var entries = string.IsNullOrWhiteSpace(projectionName)
            ? await _deadLetterStore.GetAllAsync(includeReprocessed: false, cancellationToken)
            : await _deadLetterStore.GetByProjectionAsync(projectionName, cancellationToken);

        var ordered = entries
            .OrderBy(e => e.Event.AggregateId, StringComparer.Ordinal)
            .ThenBy(e => e.Event.AggregateVersion)
            .ToList();

        var succeeded = new List<string>();
        var failed = new List<(string EntryId, string Reason)>();

        foreach (var entry in ordered)
        {
            var result = await ReplayAsync(entry.Id, cancellationToken);
            if (result.IsSuccess)
            {
                succeeded.Add(entry.Id);
            }
            else
            {
                failed.Add((entry.Id, result.ErrorMessage ?? "unknown error"));
            }
        }

        return Result<DeadLetterReplayBatchResult>.Success(new DeadLetterReplayBatchResult(succeeded, failed));
    }

    // -------------------------------------------------------------------------
    // Private helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Enforces per-stream ordering for an entry about to be replayed into <paramref name="runner"/>.
    /// Refuses when an earlier version of the same aggregate is still unresolved for this projection
    /// (applying this entry first would reorder the stream), or when a later version the projection
    /// handles has already been applied (it is in the stream but no longer dead-lettered for this
    /// projection, so replaying this entry would move the projection backward). Fails closed if the
    /// stream cannot be read, since ordering then cannot be verified.
    /// </summary>
    private async Task<Result> CheckOrderingAsync(
        DeadLetterEntry entry,
        IReadModelProjectionRunner runner,
        CancellationToken cancellationToken)
    {
        var aggregateId = entry.Event.AggregateId;
        var version = entry.Event.AggregateVersion;

        var pendingForAggregate = await _deadLetterStore.GetByAggregateAsync(aggregateId, cancellationToken);
        var pendingVersions = pendingForAggregate
            .Where(e => e.ProjectionName == entry.ProjectionName && e.Id != entry.Id)
            .Select(e => e.Event.AggregateVersion)
            .ToHashSet();

        var earlierPending = pendingVersions.Where(v => v < version).OrderBy(v => v).ToList();
        if (earlierPending.Count > 0)
        {
            return Result.Failure(
                "ORDERING_VIOLATION",
                $"Cannot replay version {version} of aggregate '{aggregateId}' for projection " +
                $"'{entry.ProjectionName}': earlier version(s) {string.Join(", ", earlierPending)} are still unresolved. " +
                "Replay them first.");
        }

        var streamResult = await _eventStore.GetEventStreamAsync(aggregateId, cancellationToken);
        if (!streamResult.IsSuccess)
        {
            return Result.Failure(
                "ORDERING_CHECK_FAILED",
                $"Cannot verify ordering for aggregate '{aggregateId}': {streamResult.ErrorMessage}");
        }

        // Only events this projection consumes can have been applied to it; events it ignores are not a regression.
        var alreadyApplied = streamResult.Data!
            .Where(e => e.AggregateVersion > version && runner.CanHandle(e))
            .Select(e => e.AggregateVersion)
            .Where(v => !pendingVersions.Contains(v))
            .OrderBy(v => v)
            .ToList();

        if (alreadyApplied.Count > 0)
        {
            return Result.Failure(
                "ORDERING_VIOLATION",
                $"Cannot replay version {version} of aggregate '{aggregateId}' for projection " +
                $"'{entry.ProjectionName}': later version(s) {string.Join(", ", alreadyApplied)} were already applied.");
        }

        return Result.Success();
    }
}
