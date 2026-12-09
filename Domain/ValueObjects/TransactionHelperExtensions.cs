#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotNetCqrsEventSourcing.Domain.ValueObjects;

using System;

/// <summary>
/// Provides extension methods for the <see cref="Transaction"/> class.
/// </summary>
public static class TransactionHelperExtensions
{
    /// <summary>
    /// Determines whether the transaction occurred within the last specified number of days.
    /// </summary>
    /// <param name="transaction">The transaction to check.</param>
    /// <param name="days">The number of days to consider as recent.</param>
    /// <returns>
    /// <see langword="true"/> if the transaction occurred within the last <paramref name="days"/> days;
    /// otherwise, <see langword="false"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="transaction"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="days"/> is less than or equal to zero.</exception>
    public static bool IsRecent(this Transaction transaction, int days)
    {
        if (transaction is null)
        {
            throw new ArgumentNullException(nameof(transaction));
        }

        if (days <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(days), "Days must be greater than zero.");
        }

        var thresholdDate = DateTime.UtcNow.AddDays(-days);
        return transaction.TransactionDate >= thresholdDate;
    }

    /// <summary>
    /// Determines whether the transaction amount is larger than the specified threshold.
    /// </summary>
    /// <param name="transaction">The transaction to check.</param>
    /// <param name="threshold">The monetary threshold to compare against.</param>
    /// <returns>
    /// <see langword="true"/> if the transaction amount is larger than <paramref name="threshold"/>;
    /// otherwise, <see langword="false"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="transaction"/> or <paramref name="threshold"/> is <see langword="null"/>.
    /// </exception>
    public static bool IsLarge(this Transaction transaction, Money threshold)
    {
        if (transaction is null)
        {
            throw new ArgumentNullException(nameof(transaction));
        }

        if (threshold is null)
        {
            throw new ArgumentNullException(nameof(threshold));
        }

        return transaction.Amount > threshold;
    }
}
