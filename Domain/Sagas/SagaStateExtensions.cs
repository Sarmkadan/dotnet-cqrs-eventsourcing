#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotNetCqrsEventSourcing.Domain.Sagas;

/// <summary>
/// Provides extension methods for the <see cref="SagaState"/> enum.
/// </summary>
public static class SagaStateExtensions
{
    /// <summary>
    /// Determines whether the saga state is <see cref="SagaState.Completed"/>.
    /// </summary>
    /// <param name="state">The saga state to check.</param>
    /// <returns><c>true</c> if the saga state is <see cref="SagaState.Completed"/>; otherwise, <c>false</c>.</returns>
    public static bool IsCompleted(this SagaState state) => state == SagaState.Completed;

    /// <summary>
    /// Determines whether the saga state is <see cref="SagaState.Failed"/>.
    /// </summary>
    /// <param name="state">The saga state to check.</param>
    /// <returns><c>true</c> if the saga state is <see cref="SagaState.Failed"/>; otherwise, <c>false</c>.</returns>
    public static bool IsFailed(this SagaState state) => state == SagaState.Failed;

    /// <summary>
    /// Determines whether the saga state is <see cref="SagaState.NotStarted"/>.
    /// </summary>
    /// <param name="state">The saga state to check.</param>
    /// <returns><c>true</c> if the saga state is <see cref="SagaState.NotStarted"/>; otherwise, <c>false</c>.</returns>
    public static bool IsNotStarted(this SagaState state) => state == SagaState.NotStarted;

    /// <summary>
    /// Determines whether the saga state is <see cref="SagaState.Active"/>.
    /// </summary>
    /// <param name="state">The saga state to check.</param>
    /// <returns><c>true</c> if the saga state is <see cref="SagaState.Active"/>; otherwise, <c>false</c>.</returns>
    public static bool IsActive(this SagaState state) => state == SagaState.Active;

    /// <summary>
    /// Determines whether the saga state is <see cref="SagaState.Compensated"/>.
    /// </summary>
    /// <param name="state">The saga state to check.</param>
    /// <returns><c>true</c> if the saga state is <see cref="SagaState.Compensated"/>; otherwise, <c>false</c>.</returns>
    public static bool IsCompensated(this SagaState state) => state == SagaState.Compensated;
}
