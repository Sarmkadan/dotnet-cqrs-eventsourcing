#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotNetCqrsEventSourcing.Data.Repositories;

using System.Text.Json;
using Application.Upcasting;
using Domain.AggregateRoots;
using Domain.Events;
using Shared.Exceptions;
using Shared.Results;

/// <summary>
/// Repository for Account aggregates using event sourcing pattern.
/// </summary>
public class AccountRepository : IRepository<Account>
{
    private readonly IEventRepository _eventRepository;
    private readonly EventUpcastingPipeline? _upcastingPipeline;

    /// <summary>
    /// Initializes a new instance of the <see cref="AccountRepository"/> class.
    /// </summary>
    /// <param name="eventRepository">Event repository used to read and append account events.</param>
    /// <param name="upcastingPipeline">
    /// Pipeline that upgrades stored payloads to the current schema version before rehydration (optional).
    /// When <see langword="null"/>, payloads are deserialized exactly as stored.
    /// </param>
    public AccountRepository(IEventRepository eventRepository, EventUpcastingPipeline? upcastingPipeline = null)
    {
        ArgumentNullException.ThrowIfNull(eventRepository);

        _eventRepository = eventRepository;
        _upcastingPipeline = upcastingPipeline;
    }

    /// <summary>
    /// Rehydrates the account with the specified identifier from its event stream.
    /// </summary>
    /// <param name="id">The account identifier.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>A result containing the rehydrated account, or a failure if it does not exist or cannot be loaded.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="id"/> is <see langword="null"/>.</exception>
    public async Task<Result<Account>> GetByIdAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);

        try
        {
            // Always rehydrate from the event stream. Caching aggregate instances here
            // would hand the same mutable object to concurrent callers and serve stale
            // state whenever another writer appends events to the stream.

            // Get events from event store
            var eventsResult = await _eventRepository.GetEventsByAggregateIdAsync(id, cancellationToken);
            eventsResult.ThrowIfFailure();

            if (eventsResult.Data!.Count == 0)
            {
                return Result<Account>.Failure("NOT_FOUND", $"Account {id} not found");
            }

            // Reconstruct account from events
            var account = new Account(id);
            var domainEvents = DeserializeEvents(eventsResult.Data);
            account.LoadFromHistory(domainEvents);

            return Result<Account>.Success(account);
        }
        catch (Exception ex)
        {
            return Result<Account>.Failure("RETRIEVE_FAILED", ex.Message);
        }
    }

    /// <summary>
    /// Rehydrates the account with the specified identifier from its event stream starting from a specific version.
    /// Uses streaming to avoid materializing the full event list in memory.
    /// </summary>
    /// <param name="id">The account identifier.</param>
    /// <param name="fromVersion">The version to start from (exclusive). Events with version greater than this will be replayed.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>A result containing the rehydrated account, or a failure if it does not exist or cannot be loaded.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="id"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="fromVersion"/> is less than or equal to zero.</exception>
    public async Task<Result<Account>> GetByIdFromVersionAsync(string id, long fromVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fromVersion);

        try
        {
            // Get events from event store starting from the specified version
            var eventsResult = await _eventRepository.GetEventsByAggregateIdAndVersionAsync(id, fromVersion + 1, cancellationToken);
            eventsResult.ThrowIfFailure();

            if (eventsResult.Data!.Count == 0)
            {
                return Result<Account>.Failure("NOT_FOUND", $"Account {id} not found or no events after version {fromVersion}");
            }

            // Reconstruct account from events
            var account = new Account(id);
            var domainEvents = DeserializeEvents(eventsResult.Data);
            account.LoadFromHistory(domainEvents);

            return Result<Account>.Success(account);
        }
        catch (Exception ex)
        {
            return Result<Account>.Failure("RETRIEVE_FAILED", ex.Message);
        }
    }

    /// <summary>
    /// Rehydrates the account with the specified identifier from its event stream starting from a specific version using streaming.
    /// Uses IAsyncEnumerable to avoid materializing the full event list in memory.
    /// </summary>
    /// <param name="id">The account identifier.</param>
    /// <param name="fromVersion">The version to start from (exclusive). Events with version greater than this will be replayed.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>A result containing the rehydrated account, or a failure if it does not exist or cannot be loaded.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="id"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="fromVersion"/> is less than or equal to zero.</exception>
    public async Task<Result<Account>> GetByIdFromVersionStreamingAsync(string id, long fromVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fromVersion);

        try
        {
            // Check if aggregate exists by getting its version
            var versionResult = await _eventRepository.GetAggregateVersionAsync(id, cancellationToken);
            versionResult.ThrowIfFailure();

            if (versionResult.Data == 0)
            {
                return Result<Account>.Failure("NOT_FOUND", $"Account {id} not found");
            }

            // Reconstruct account from streamed events
            var account = new Account(id);
            var stream = _eventRepository.StreamEventsByAggregateIdAndVersionAsync(id, fromVersion + 1, cancellationToken);
            await account.LoadFromHistoryAsync(DeserializeEventsStream(stream), cancellationToken);

            return Result<Account>.Success(account);
        }
        catch (Exception ex)
        {
            return Result<Account>.Failure("RETRIEVE_FAILED", ex.Message);
        }
    }

    /// <summary>
    /// Deserializes a stream of event envelopes to domain events.
    /// </summary>
    private async IAsyncEnumerable<DomainEvent> DeserializeEventsStream(IAsyncEnumerable<EventEnvelope> envelopes, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var envelope in envelopes.WithCancellation(cancellationToken))
        {
            var payload = _upcastingPipeline is null
                ? envelope.EventData
                : _upcastingPipeline.UpcastToCurrentVersion(envelope);

            DomainEvent? domainEvent = envelope.EventType switch
            {
                "AccountCreated" => JsonSerializer.Deserialize<AccountCreatedEvent>(payload),
                "MoneyDeposited" => JsonSerializer.Deserialize<MoneyDepositedEvent>(payload),
                "MoneyWithdrawn" => JsonSerializer.Deserialize<MoneyWithdrawnEvent>(payload),
                "BalanceUpdated" => JsonSerializer.Deserialize<BalanceUpdatedEvent>(payload),
                "AccountClosed" => JsonSerializer.Deserialize<AccountClosedEvent>(payload),
                _ => throw new DomainException($"Unknown event type: {envelope.EventType}", "UNKNOWN_EVENT_TYPE")
            };

            if (domainEvent is not null)
            {
                yield return domainEvent;
            }
        }
    }

    /// <summary>
    /// Appends the uncommitted events of the account to the event store and clears them on success.
    /// </summary>
    /// <param name="aggregate">The account whose uncommitted events should be persisted.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>A success result when the events are persisted or there is nothing to save, or a failure otherwise.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="aggregate"/> is <see langword="null"/>.</exception>
    public async Task<Result> SaveAsync(Account aggregate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(aggregate);

        try
        {
            var uncommittedEvents = aggregate.GetUncommittedEvents();
            if (uncommittedEvents.Count == 0)
            {
                return Result.Success();
            }

            // Serialize and wrap events
            var envelopes = uncommittedEvents
                .Select(e => new EventEnvelope(e, SerializeEvent(e)))
                .ToList();

            // Persist to event store
            var saveResult = await _eventRepository.SaveEventsAsync(envelopes, cancellationToken);
            if (!saveResult.IsSuccess)
            {
                return saveResult;
            }

            aggregate.ClearUncommittedEvents();

            return Result.Success();
        }
        catch (Exception ex)
        {
            return Result.Failure("SAVE_FAILED", ex.Message);
        }
    }

    /// <summary>
    /// Reports a deletion request for the account. Event streams are never removed, so this always succeeds without modifying stored events.
    /// </summary>
    /// <param name="id">The account identifier.</param>
    /// <param name="cancellationToken">Token to cancel the operation (not used).</param>
    /// <returns>A completed task containing a success result.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="id"/> is <see langword="null"/>.</exception>
    public Task<Result> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);

        // Note: In event sourcing, we don't delete events; we handle deletion through aggregate logic
        return Task.FromResult(Result.Success());
    }

    /// <summary>
    /// Rehydrates all accounts found in the event store.
    /// </summary>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>A result containing the accounts that could be rehydrated, or a failure if event retrieval fails.</returns>
    public async Task<Result<List<Account>>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var allEventsResult = await _eventRepository.GetAllEventsAsync(1, 10000, cancellationToken);
            allEventsResult.ThrowIfFailure();

            var accountIds = allEventsResult.Data!
                .GroupBy(e => e.AggregateId)
                .Select(g => g.Key)
                .ToList();

            var accounts = new List<Account>();
            foreach (var accountId in accountIds)
            {
                var result = await GetByIdAsync(accountId, cancellationToken);
                if (result.IsSuccess)
                {
                    accounts.Add(result.Data!);
                }
            }

            return Result<List<Account>>.Success(accounts);
        }
        catch (Exception ex)
        {
            return Result<List<Account>>.Failure("RETRIEVE_FAILED", ex.Message);
        }
    }

    /// <summary>
    /// Determines whether an account with the specified identifier can be loaded.
    /// </summary>
    /// <param name="id">The account identifier to check.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns><see langword="true"/> if the account exists; otherwise, <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="id"/> is <see langword="null"/>.</exception>
    public async Task<bool> ExistsAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(id);

        var result = await GetByIdAsync(id, cancellationToken);
        return result.IsSuccess;
    }

    // Deserialize event envelopes back to domain events
    private List<DomainEvent> DeserializeEvents(List<EventEnvelope> envelopes)
    {
        var events = new List<DomainEvent>();

        foreach (var envelope in envelopes)
        {
            var payload = _upcastingPipeline is null
                ? envelope.EventData
                : _upcastingPipeline.UpcastToCurrentVersion(envelope);

            DomainEvent? domainEvent = envelope.EventType switch
            {
                "AccountCreated" => JsonSerializer.Deserialize<AccountCreatedEvent>(payload),
                "MoneyDeposited" => JsonSerializer.Deserialize<MoneyDepositedEvent>(payload),
                "MoneyWithdrawn" => JsonSerializer.Deserialize<MoneyWithdrawnEvent>(payload),
                "BalanceUpdated" => JsonSerializer.Deserialize<BalanceUpdatedEvent>(payload),
                "AccountClosed" => JsonSerializer.Deserialize<AccountClosedEvent>(payload),
                _ => throw new DomainException($"Unknown event type: {envelope.EventType}", "UNKNOWN_EVENT_TYPE")
            };

            if (domainEvent is not null)
            {
                events.Add(domainEvent);
            }
        }

        return events;
    }

    // Serialize domain events to JSON
    private string SerializeEvent(DomainEvent @event)
    {
        return JsonSerializer.Serialize(@event, @event.GetType());
    }
}
