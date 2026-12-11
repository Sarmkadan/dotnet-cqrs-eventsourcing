#nullable enable

namespace DotNetCqrsEventSourcing.Tests.Application;

using System.Text.Json;
using DotNetCqrsEventSourcing.Application.Services;
using DotNetCqrsEventSourcing.Domain.AggregateRoots;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// Verifies that a snapshot of a large <see cref="Account"/> written through <see cref="SnapshotService"/>
/// is read back with the same state and version.
/// </summary>
public sealed class SnapshotServiceRoundTripTests
{
    /// <summary>
    /// Verifies that a snapshot of an account with hundreds of transactions reads back with the same
    /// serialized aggregate state and the same version.
    /// </summary>
    [Fact]
    public async Task GetLatestSnapshotAsync_AfterSnapshotOfLargeAccount_ReturnsEqualStateAndVersion()
    {
        // Arrange
        ISnapshotService service = new SnapshotService(NullLogger<SnapshotService>.Instance);
        var account = new Account("acc-large");
        account.CreateAccount("ACC-LARGE-001", "Олена Коваленко", "UAH", 1000m);
        for (var i = 1; i <= 500; i++)
        {
            if (i % 3 == 0)
            {
                account.Withdraw(1.25m, $"fee-{i} 💳");
            }
            else
            {
                account.Deposit(10.5m + i, $"deposit-{i} ✅");
            }
        }

        var expectedJson = JsonSerializer.Serialize(account, account.GetType());

        // Act
        var createResult = await service.CreateSnapshotAsync(account, account.Id, account.Version);
        var latest = await service.GetLatestSnapshotAsync(account.Id);

        // Assert
        createResult.IsSuccess.Should().BeTrue();
        latest.IsSuccess.Should().BeTrue();
        latest.Data.Version.Should().Be(account.Version);

        using var envelope = JsonDocument.Parse(latest.Data.AggregateData);
        var storedJson = envelope.RootElement.GetProperty("AggregateJson").GetString();
        storedJson.Should().NotBeNull();
        storedJson!.Length.Should().BeGreaterThan(20_000, "the account should be large enough to matter");
        storedJson.Should().Be(expectedJson);

    }
}
