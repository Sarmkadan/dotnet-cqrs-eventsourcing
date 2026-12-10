#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotNetCqrsEventSourcing.Configuration;

/// <summary>
/// Configuration options for signing outgoing webhook deliveries.
/// </summary>
public sealed record WebhookOptions
{
    /// <summary>
    /// Configuration section name used when binding from <c>appsettings.json</c>.
    /// </summary>
    public const string SectionName = "Webhook";

    /// <summary>
    /// Gets the shared secret used as the HMAC-SHA256 key for <c>X-Webhook-Signature</c>.
    /// Required: the webhook dispatcher refuses to start when this is <c>null</c>, empty or whitespace.
    /// Receivers must hold the same value to verify signatures. Supply it through configuration or the
    /// <c>Webhook__Secret</c> environment variable rather than committing it to source control.
    /// </summary>
    public string? Secret { get; init; }
}
