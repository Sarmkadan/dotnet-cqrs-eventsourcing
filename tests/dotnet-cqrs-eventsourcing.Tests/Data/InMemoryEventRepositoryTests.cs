#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetCqrsEventSourcing.Data.Repositories;
using DotNetCqrsEventSourcing.Domain.Events;
using FluentAssertions;
using Xunit;

namespace DotNetCqrsEventSourcing.Tests.Data;

/// <summary>
/// Contains tests for batch atomicity and per-aggregate version checks in <see cref="InMemoryEventRepository"/>.
/// </summary>
public sealed class InMemoryEventRepositoryTests
{
    private const string AggregateA = "ACC-REPO-A";
    private const string AggregateB = "ACC-REPO-B";

    /// <summary>
    /// Verifies that when the third envelope of a batch conflicts, none of the batch's earlier envelopes are stored.
    /// </summary>
    [Fact]
    public async Task SaveEventsAsync_ThirdEnvelopeConflicts_LeavesStreamUnchanged()
    {
        // Arrange
        var repository = new InMemoryEventRepository();
        await repository.SaveEventAsync(CreateEnvelope(AggregateA, 1));
        var before = await repository.GetEventsByAggregateIdAsync(AggregateA);

        var batch = new List<EventEnvelope>
        {
            CreateEnvelope(AggregateA, 2),
            CreateEnvelope(AggregateA, 3),
            CreateEnvelope(AggregateA, 2)
        };

        // Act
        var result = await repository.SaveEventsAsync(batch);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("CONCURRENCY_CONFLICT");

        var after = await repository.GetEventsByAggregateIdAsync(AggregateA);
        after.Data!.Count.Should().Be(before.Data!.Count);
        after.Data!.Select(e => e.AggregateVersion).Should().Equal(1);
    }

    /// <summary>
    /// Verifies that a batch containing the same version twice for one aggregate is rejected and nothing is stored.
    /// </summary>
    [Fact]
    public async Task SaveEventsAsync_DuplicateVersionsWithinBatch_IsRejectedAndNothingStored()
    {
        // Arrange
        var repository = new InMemoryEventRepository();
        var batch = new List<EventEnvelope>
        {
            CreateEnvelope(AggregateA, 1),
            CreateEnvelope(AggregateA, 1)
        };

        // Act
        var result = await repository.SaveEventsAsync(batch);

        // Assert
        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("CONCURRENCY_CONFLICT");

        var stored = await repository.GetEventsByAggregateIdAsync(AggregateA);
        stored.Data!.Should().BeEmpty();
    }

    /// <summary>
    /// Verifies that a valid batch spanning multiple aggregates is stored in full, with checksums computed.
    /// </summary>
    [Fact]
    public async Task SaveEventsAsync_ValidMultiAggregateBatch_StoresAllEnvelopes()
    {
        // Arrange
        var repository = new InMemoryEventRepository();
        var batch = new List<EventEnvelope>
        {
            CreateEnvelope(AggregateA, 1),
            CreateEnvelope(AggregateB, 1),
            CreateEnvelope(AggregateA, 2)
        };

        // Act
        var result = await repository.SaveEventsAsync(batch);

        // Assert
        result.IsSuccess.Should().BeTrue();

        var streamA = await repository.GetEventsByAggregateIdAsync(AggregateA);
        streamA.Data!.Select(e => e.AggregateVersion).Should().Equal(1, 2);

        var streamB = await repository.GetEventsByAggregateIdAsync(AggregateB);
        streamB.Data!.Select(e => e.AggregateVersion).Should().Equal(1);

        batch.Should().OnlyContain(e => !string.IsNullOrEmpty(e.ChecksumHash));
    }

    private static EventEnvelope CreateEnvelope(string aggregateId, long version)
        => new()
        {
            AggregateId = aggregateId,
            AggregateType = "Account",
            AggregateVersion = version,
            EventType = "AccountCreated",
            EventData = "{}"
        };
}
