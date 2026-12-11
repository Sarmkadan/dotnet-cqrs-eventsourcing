#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotNetCqrsEventSourcing.Tests.Application;

using System.Text.Json;
using DotNetCqrsEventSourcing.Application.Services;
using DotNetCqrsEventSourcing.Domain.AggregateRoots;
using DotNetCqrsEventSourcing.Shared.Results;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// Verifies that snapshots stored in older formats are treated as absent on load,
/// so the caller rehydrates from events instead of failing deserialization.
/// </summary>
public sealed class SnapshotSchemaCompatibilityTests
{
    private const string AggregateId = "acc-legacy";

    /// <summary>
    /// A stored snapshot written before the envelope existed: the bare aggregate JSON.
    /// </summary>
    [Fact]
    public async Task GetSnapshotAsync_PlainAggregateJsonFromBeforeEnvelope_ReturnsNull()
    {
        var storedData = JsonSerializer.Serialize(new Account(AggregateId));
        ISnapshotService service = new FixtureSnapshotService(storedData, version: 5);

        var snapshot = await service.GetSnapshotAsync(AggregateId);

        snapshot.Should().BeNull();
    }

    /// <summary>
    /// A stored envelope written before the shape fingerprint was added: schema version 1, no fingerprint.
    /// </summary>
    [Fact]
    public async Task GetSnapshotAsync_EnvelopeWithoutShapeFingerprint_ReturnsNull()
    {
        var aggregateJson = JsonSerializer.Serialize(new Account(AggregateId));
        var storedData = JsonSerializer.Serialize(new { SchemaVersion = 1, AggregateJson = aggregateJson });
        ISnapshotService service = new FixtureSnapshotService(storedData, version: 5);

        var snapshot = await service.GetSnapshotAsync(AggregateId);

        snapshot.Should().BeNull();
    }

    /// <summary>
    /// A stored envelope stamped with an aggregate shape that no longer matches <see cref="Account"/>.
    /// </summary>
    [Fact]
    public async Task GetSnapshotAsync_EnvelopeWithStaleShapeFingerprint_ReturnsNull()
    {
        var aggregateJson = JsonSerializer.Serialize(new Account(AggregateId));
        var storedData = JsonSerializer.Serialize(
            new { SchemaVersion = 1, ShapeFingerprint = "STALE-SHAPE", AggregateJson = aggregateJson });
        ISnapshotService service = new FixtureSnapshotService(storedData, version: 5);

        var snapshot = await service.GetSnapshotAsync(AggregateId);

        snapshot.Should().BeNull();
    }

    /// <summary>
    /// A snapshot written by the current code path still restores, so the discard rule does not
    /// throw away valid snapshots.
    /// </summary>
    [Fact]
    public async Task GetSnapshotAsync_SnapshotWrittenByCurrentFormat_RestoresVersion()
    {
        ISnapshotService service = new SnapshotService(NullLogger<SnapshotService>.Instance);
        await service.CreateSnapshotAsync(new Account(AggregateId), AggregateId, 3);

        var snapshot = await service.GetSnapshotAsync(AggregateId);

        snapshot.Should().NotBeNull();
        snapshot!.Version.Should().Be(3);
    }

    /// <summary>
    /// Serves one fixed stored payload from <see cref="GetLatestSnapshotAsync"/> so the
    /// <see cref="ISnapshotService.GetSnapshotAsync"/> default implementation can be exercised against it.
    /// </summary>
    private sealed class FixtureSnapshotService : ISnapshotService
    {
        private readonly string _storedData;
        private readonly long _version;

        public FixtureSnapshotService(string storedData, long version)
        {
            _storedData = storedData;
            _version = version;
        }

        public Task<Result<(string AggregateData, long Version)>> GetLatestSnapshotAsync(string aggregateId, CancellationToken cancellationToken = default)
            => Task.FromResult(Result<(string AggregateData, long Version)>.Success((_storedData, _version)));

        public Task<Result> CreateSnapshotAsync(string aggregateId, long version, string aggregateData, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The fixture service is read-only.");

        public Task<Result> DeleteSnapshotAsync(string aggregateId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The fixture service is read-only.");

        public Task<Result<bool>> HasSnapshotAsync(string aggregateId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The fixture service is read-only.");

        public Task<Result<int>> GetSnapshotCountAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The fixture service is read-only.");
    }
}
