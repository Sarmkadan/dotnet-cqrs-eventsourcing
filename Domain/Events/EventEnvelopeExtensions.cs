#nullable enable

// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotNetCqrsEventSourcing.Domain.Events;

using DotNetCqrsEventSourcing.Shared;

/// <summary>
/// Provides read-only helper methods for <see cref="EventEnvelope"/> instances.
/// </summary>
public static class EventEnvelopeExtensions
{
    /// <summary>
    /// Determines whether the envelope carries a partition key for tenant stream isolation.
    /// </summary>
    /// <param name="envelope">The event envelope to inspect.</param>
    /// <returns><see langword="true"/> when <see cref="EventEnvelope.PartitionKey"/> contains at least one non-white-space character; otherwise, <see langword="false"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="envelope"/> is <see langword="null"/>.</exception>
    public static bool HasPartitionKey(this EventEnvelope envelope)
    {
        Guard.NotNull(envelope);

        return !string.IsNullOrWhiteSpace(envelope.PartitionKey);
    }

    /// <summary>
    /// Returns the metadata value stored under the specified key, or a fallback value when the key is absent.
    /// </summary>
    /// <param name="envelope">The event envelope to read metadata from.</param>
    /// <param name="key">The metadata key to look up; matched using the comparer of <see cref="EventEnvelope.Metadata"/>.</param>
    /// <param name="defaultValue">The value returned when the key is not present or <see cref="EventEnvelope.Metadata"/> is <see langword="null"/>.</param>
    /// <returns>The stored value for <paramref name="key"/>, or <paramref name="defaultValue"/> when no such entry exists.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="envelope"/> or <paramref name="key"/> is <see langword="null"/>.</exception>
    public static string GetMetadataValueOrDefault(this EventEnvelope envelope, string key, string defaultValue)
    {
        Guard.NotNull(envelope);
        Guard.NotNull(key);

        if (envelope.Metadata is null)
        {
            return defaultValue;
        }

        return envelope.Metadata.TryGetValue(key, out var value) ? value : defaultValue;
    }
}
