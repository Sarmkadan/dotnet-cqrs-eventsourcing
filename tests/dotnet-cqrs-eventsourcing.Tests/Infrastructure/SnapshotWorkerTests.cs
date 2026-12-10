#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Reflection;
using DotNetCqrsEventSourcing.Application.Services;
using DotNetCqrsEventSourcing.Data.Repositories;
using DotNetCqrsEventSourcing.Domain.AggregateRoots;
using DotNetCqrsEventSourcing.Domain.Events;
using DotNetCqrsEventSourcing.Infrastructure.Events;
using DotNetCqrsEventSourcing.Infrastructure.Workers;
using DotNetCqrsEventSourcing.Shared.Results;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DotNetCqrsEventSourcing.Tests.Infrastructure;

/// <summary>
/// Contains tests for <see cref="SnapshotWorker"/> that verify the snapshot version after event
/// compaction and that failed snapshot writes are reported as cycle errors.
/// </summary>
/// <remarks>
/// Runs against the in-memory stack: <see cref="InMemoryEventRepository"/>, <see cref="EventStore"/>,
/// <see cref="SnapshotService"/> and <see cref="EventStoreCompactionService"/>. The
/// <c>ProcessSnapshotsAsync</c> cycle is private and is invoked via reflection.
/// </remarks>
public sealed class SnapshotWorkerTests
{
    private const string CreatedEventType = "AccountCreatedEvent";

    private readonly InMemoryEventRepository _repository = new();
    private readonly EventStore _eventStore;
    private readonly SnapshotService _snapshotService = new(NullLogger<SnapshotService>.Instance);
    private readonly EventStoreCompactionService _compaction;

    public SnapshotWorkerTests()
    {
        _eventStore = new EventStore(_repository, NullLogger<EventStore>.Instance, CreateRegistry());
        _compaction = new EventStoreCompactionService(
            _repository,
            _snapshotService,
            NullLogger<EventStoreCompactionService>.Instance);
    }

    [Fact]
    public async Task CreateSnapshotAsync_AfterCompaction_StampsReplayedAggregateVersion()
    {
        var aggregateId = await SeedAccountAsync(eventCount: 120);
        var compactResult = await _compaction.CompactToVersionAsync(aggregateId, 50);
        compactResult.IsSuccess.Should().BeTrue();

        var stream = await _eventStore.GetEventStreamAsync(aggregateId);
        stream.Data!.Should().HaveCount(71);
        stream.Data![0].AggregateVersion.Should().Be(50);

        var worker = CreateWorker(_eventStore, _snapshotService);
        await worker.CreateSnapshotAsync(aggregateId);

        var latest = await _snapshotService.GetLatestSnapshotAsync(aggregateId);
        latest.IsSuccess.Should().BeTrue();
        latest.Data.Version.Should().Be(120);
    }

    [Fact]
    public async Task ProcessSnapshots_SecondCycleAfterCompaction_CreatesNoNewSnapshot()
    {
        var aggregateId = await SeedAccountAsync(eventCount: 120);
        var creationEvent = (await _eventStore.GetEventStreamAsync(aggregateId)).Data![0];
        var compactResult = await _compaction.CompactToVersionAsync(aggregateId, 50);
        compactResult.IsSuccess.Should().BeTrue();

        var snapshots = new RecordingSnapshotService(_snapshotService);
        var discovery = new DiscoveryEventStore(_eventStore, [creationEvent]);
        var worker = CreateWorker(discovery, snapshots);

        await RunSnapshotCycleAsync(worker);

        snapshots.CreateCalls.Should().Be(1);
        var afterFirstCycle = await _snapshotService.GetLatestSnapshotAsync(aggregateId);
        afterFirstCycle.Data.Version.Should().Be(120);

        await RunSnapshotCycleAsync(worker);

        snapshots.CreateCalls.Should().Be(1, "the snapshot at version 120 already covers the stream");
        var afterSecondCycle = await _snapshotService.GetLatestSnapshotAsync(aggregateId);
        afterSecondCycle.Data.Version.Should().Be(120);

        var health = (await worker.GetHealthAsync()).Single();
        health.Metrics["consecutive_errors"].Should().Be(0);
    }

    [Fact]
    public async Task ProcessSnapshots_SnapshotWriteFails_RecordsCycleErrorInHealth()
    {
        var aggregateId = await SeedAccountAsync(eventCount: 120);
        var creationEvent = (await _eventStore.GetEventStreamAsync(aggregateId)).Data![0];

        var snapshots = new RecordingSnapshotService(_snapshotService) { FailCreates = true };
        var discovery = new DiscoveryEventStore(_eventStore, [creationEvent]);
        var worker = CreateWorker(discovery, snapshots);

        await RunSnapshotCycleAsync(worker);

        snapshots.CreateCalls.Should().Be(1);
        var hasSnapshot = await _snapshotService.HasSnapshotAsync(aggregateId);
        hasSnapshot.Data.Should().BeFalse();

        var health = (await worker.GetHealthAsync()).Single();
        health.Metrics["consecutive_errors"].Should().Be(1);
    }

    private async Task<string> SeedAccountAsync(int eventCount)
    {
        var aggregateId = Guid.NewGuid().ToString();
        var account = new Account(aggregateId);
        account.CreateAccount("ACC-001", "Test Holder", "USD", 0m);
        for (var i = 1; i < eventCount; i++)
        {
            account.Deposit(1m, "seed");
        }

        var appendResult = await _eventStore.AppendEventsAsync(account.GetUncommittedEvents().ToList());
        appendResult.IsSuccess.Should().BeTrue();

        var version = await _eventStore.GetAggregateVersionAsync(aggregateId);
        version.Data.Should().Be(eventCount);
        return aggregateId;
    }

    private static EventTypeRegistry CreateRegistry()
    {
        var registry = new EventTypeRegistry();
        registry.ScanAssembly(typeof(DomainEvent).Assembly);
        return registry;
    }

    private static SnapshotWorker CreateWorker(IEventStore eventStore, ISnapshotService snapshotService) =>
        new(eventStore, snapshotService, NullLogger<SnapshotWorker>.Instance);

    private static Task RunSnapshotCycleAsync(SnapshotWorker worker)
    {
        var method = typeof(SnapshotWorker).GetMethod("ProcessSnapshotsAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        method.Should().NotBeNull();
        return (Task)method!.Invoke(worker, new object[] { CancellationToken.None })!;
    }

    /// <summary>
    /// Delegates to a real event store but answers the <c>AccountCreatedEvent</c> lookup from a
    /// captured list, because compaction removes the creation event that the worker uses for discovery.
    /// </summary>
    private sealed class DiscoveryEventStore(IEventStore inner, IReadOnlyList<DomainEvent> knownCreationEvents) : IEventStore
    {
        public Task<Result> AppendEventAsync(DomainEvent @event, CancellationToken cancellationToken = default)
            => inner.AppendEventAsync(@event, cancellationToken);

        public Task<Result> AppendEventsAsync(List<DomainEvent> events, CancellationToken cancellationToken = default)
            => inner.AppendEventsAsync(events, cancellationToken);

        public Task<Result<List<DomainEvent>>> GetEventStreamAsync(string aggregateId, CancellationToken cancellationToken = default)
            => inner.GetEventStreamAsync(aggregateId, cancellationToken);

        public Task<Result<List<DomainEvent>>> GetEventStreamFromVersionAsync(string aggregateId, long fromVersion, CancellationToken cancellationToken = default)
            => inner.GetEventStreamFromVersionAsync(aggregateId, fromVersion, cancellationToken);

        public IAsyncEnumerable<DomainEvent> StreamEventsFromVersionAsync(string aggregateId, long fromVersion, CancellationToken cancellationToken = default)
            => inner.StreamEventsFromVersionAsync(aggregateId, fromVersion, cancellationToken);

        public Task<Result<long>> GetAggregateVersionAsync(string aggregateId, CancellationToken cancellationToken = default)
            => inner.GetAggregateVersionAsync(aggregateId, cancellationToken);

        public Task<Result> ReplayEventsAsync(string aggregateId, CancellationToken cancellationToken = default)
            => inner.ReplayEventsAsync(aggregateId, cancellationToken);

        public Task<Result<List<DomainEvent>>> GetEventsByTypeAsync(string eventType, CancellationToken cancellationToken = default)
            => eventType == CreatedEventType
                ? Task.FromResult(Result<List<DomainEvent>>.Success(knownCreationEvents.ToList()))
                : inner.GetEventsByTypeAsync(eventType, cancellationToken);

        public Task<Result<int>> GetEventCountAsync(string aggregateId, CancellationToken cancellationToken = default)
            => inner.GetEventCountAsync(aggregateId, cancellationToken);

        public Task<Result<List<DomainEvent>>> GetEventsByPartitionKeyAsync(string partitionKey, int pageNumber = 1, int pageSize = 100, CancellationToken cancellationToken = default)
            => inner.GetEventsByPartitionKeyAsync(partitionKey, pageNumber, pageSize, cancellationToken);
    }

    /// <summary>
    /// Delegates to a real snapshot service, counting <c>CreateSnapshotAsync</c> calls and optionally failing them.
    /// </summary>
    private sealed class RecordingSnapshotService(ISnapshotService inner) : ISnapshotService
    {
        public int CreateCalls { get; private set; }

        public bool FailCreates { get; init; }

        public Task<Result> CreateSnapshotAsync(string aggregateId, long version, string aggregateData, CancellationToken cancellationToken = default)
        {
            CreateCalls++;
            return FailCreates
                ? Task.FromResult(Result.Failure("SNAPSHOT_WRITE_FAILED", "Simulated snapshot write failure"))
                : inner.CreateSnapshotAsync(aggregateId, version, aggregateData, cancellationToken);
        }

        public Task<Result<(string AggregateData, long Version)>> GetLatestSnapshotAsync(string aggregateId, CancellationToken cancellationToken = default)
            => inner.GetLatestSnapshotAsync(aggregateId, cancellationToken);

        public Task<Result> DeleteSnapshotAsync(string aggregateId, CancellationToken cancellationToken = default)
            => inner.DeleteSnapshotAsync(aggregateId, cancellationToken);

        public Task<Result<bool>> HasSnapshotAsync(string aggregateId, CancellationToken cancellationToken = default)
            => inner.HasSnapshotAsync(aggregateId, cancellationToken);

        public Task<Result<int>> GetSnapshotCountAsync(CancellationToken cancellationToken = default)
            => inner.GetSnapshotCountAsync(cancellationToken);
    }
}
