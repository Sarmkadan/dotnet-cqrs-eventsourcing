#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotNetCqrsEventSourcing.Shared.Exceptions;

/// <summary>
/// Provides extension methods for inspecting <see cref="DomainException"/> metadata.
/// </summary>
public static class DomainExceptionHelperExtensions
{
    /// <summary>
    /// Gets the value associated with the specified key in the metadata of the <see cref="DomainException"/>.
    /// </summary>
    /// <typeparam name="T">The type of the value to get.</typeparam>
    /// <param name="exception">The <see cref="DomainException"/> instance.</param>
    /// <param name="key">The key of the metadata entry to get.</param>
    /// <returns>The value associated with the specified key, or the default value of <typeparamref name="T"/> if the key is not found.</returns>
    public static T? GetMetadataValue<T>(this DomainException exception, string key)
    {
        if (exception.Metadata.TryGetValue(key, out var value))
        {
            return (T)value;
        }

        return default;
    }

    /// <summary>
    /// Determines whether the metadata of the <see cref="DomainException"/> contains the specified key.
    /// </summary>
    /// <param name="exception">The <see cref="DomainException"/> instance.</param>
    /// <param name="key">The key to locate in the metadata.</param>
    /// <returns><c>true</c> if the metadata contains an entry with the specified key; otherwise, <c>false</c>.</returns>
    public static bool ContainsMetadataKey(this DomainException exception, string key)
    {
        return exception.Metadata.ContainsKey(key);
    }
}
