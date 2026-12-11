#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetCqrsEventSourcing.ReadModels;
using Shared.Results;

namespace DotNetCqrsEventSourcing.Presentation.Controllers;

/// <summary>
/// HTTP API for replaying dead-lettered events back to their projection runners.
/// Provides endpoints for single-entry replay, bulk replay, and listing unresolved entries.
/// Honors per-stream ordering: an entry cannot be replayed while a later event for the
/// same aggregate stream has already been successfully applied to the same projection.
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Produces("application/json")]
public sealed class DeadLetterReplayController : BaseApiController
{
    private readonly DeadLetterReplayService _replayService;
    private readonly IDeadLetterStore _deadLetterStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="DeadLetterReplayController"/> class.
    /// </summary>
    /// <param name="replayService">The dead-letter replay service that coordinates re-dispatch.</param>
    /// <param name="deadLetterStore">The dead-letter store used to list unresolved entries.</param>
    /// <exception cref="ArgumentNullException">Thrown when any argument is <see langword="null"/>.</exception>
    public DeadLetterReplayController(DeadLetterReplayService replayService, IDeadLetterStore deadLetterStore)
    {
        _replayService = replayService ?? throw new ArgumentNullException(nameof(replayService));
        _deadLetterStore = deadLetterStore ?? throw new ArgumentNullException(nameof(deadLetterStore));
    }

    /// <summary>
    /// Replays a single dead-letter entry by its identifier.
    /// Re-dispatches the event to the projection runner, marks the entry resolved on success,
    /// and enforces per-stream ordering guarantees.
    /// </summary>
    /// <param name="entryId">Identifier of the dead-letter entry to replay.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// 200 OK with the result if the replay was successful,
    /// 400 BadRequest with error details if replay was refused or failed.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="entryId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="entryId"/> is empty.</exception>
    [HttpPost("replay/{entryId}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ReplayAsync(string entryId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(entryId);

        var result = await _replayService.ReplayAsync(entryId, cancellationToken);

        return Response(result);
    }

    /// <summary>
    /// Replays every eligible, unresolved dead-letter entry, optionally scoped to a single projection.
    /// Entries are processed oldest-first per aggregate stream so that ordering constraints are satisfied.
    /// </summary>
    /// <param name="projectionName">
    /// When supplied, only entries for this projection are replayed; otherwise all
    /// unresolved entries across every projection are attempted.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// 200 OK with a <see cref="DeadLetterReplayBatchResult"/> summary of succeeded and failed entries.
    /// </returns>
    [HttpPost("replay-all")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ReplayAllAsync(string? projectionName = null, CancellationToken cancellationToken = default)
    {
        var result = await _replayService.ReplayAllAsync(projectionName, cancellationToken);

        return Response(result);
    }

    /// <summary>
    /// Lists unresolved dead-letter entries without replaying them.
    /// Can be scoped to a single projection or show all projections.
    /// </summary>
    /// <param name="projectionName">
    /// When supplied, only entries for this projection are listed; otherwise all unresolved entries.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>
    /// 200 OK with the count and details of unresolved dead-letter entries.
    /// </returns>
    [HttpGet("list")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ListAsync(string? projectionName = null, CancellationToken cancellationToken = default)
    {
        var entries = string.IsNullOrWhiteSpace(projectionName)
            ? await _deadLetterStore.GetAllAsync(includeReprocessed: false, cancellationToken)
            : await _deadLetterStore.GetByProjectionAsync(projectionName, cancellationToken);

        return Ok(new
        {
            success = true,
            count = entries.Count,
            entries = entries.Select(e => new
            {
                e.Id,
                e.ProjectionName,
                e.Event.AggregateId,
                e.Event.AggregateVersion,
                e.AttemptCount,
                e.ErrorMessage
            })
        });
    }
}