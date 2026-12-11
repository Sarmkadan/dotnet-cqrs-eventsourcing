#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using DotNetCqrsEventSourcing.Infrastructure.Utilities;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace DotNetCqrsEventSourcing.Infrastructure.Middleware;

/// <summary>
/// Token bucket rate limiting middleware that enforces per-IP request quotas.
/// Allows burst traffic while maintaining average throughput limits.
/// When rate limit exceeded, returns 429 Too Many Requests with Retry-After header.
/// Thread-safe using concurrent collections for production use under high concurrency.
/// Automatically cleans up expired buckets to prevent memory leaks.
/// </summary>
public class RateLimitingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<RateLimitingMiddleware> _logger;
    private readonly RateLimitOptions _options;
    private readonly ConcurrentDictionary<string, TokenBucket> _buckets = new();
    private readonly Timer _cleanupTimer;

    // Constants for magic numbers and strings
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(5);
    private const string InitializationLogMessage = "Rate limiting middleware initialized with {TokensPerMinute} tokens per minute";
    private const string RetryAfterHeaderName = "Retry-After";
    private const string RateLimitLimitHeaderName = "RateLimit-Limit";
    private const string RateLimitRemainingHeaderName = "RateLimit-Remaining";
    private const string RateLimitExceededMessage = "Rate limit exceeded. Try again later.";
    private static readonly TimeSpan BucketExpiration = TimeSpan.FromHours(1);
    private const string CleanupLogMessage = "Cleaned up {Count} expired rate limit buckets";
    private const string XForwardedForHeader = "X-Forwarded-For";
    private const string UnknownIpAddress = "unknown";
    private const string ProcessingRateLimitCheckLog = "Processing rate limit check for client {ClientIp}";
    private const string RateLimitExceededWarningLog = "Rate limit exceeded for IP: {ClientIp}";

    // Additional extracted constants
    private const int RateLimitExceededStatusCode = 429;
    private const int TokensPerRequest = 1;
    private const double SecondsPerMinute = 60.0;

    public RateLimitingMiddleware(RequestDelegate next, ILogger<RateLimitingMiddleware> logger, RateLimitOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(logger);

        _next = next;
        _logger = logger;
        _options = options ?? RateLimitOptions.Default();

        // Clean up expired buckets every 5 minutes to prevent memory bloat
        _cleanupTimer = new Timer(CleanupExpiredBuckets, null, CleanupInterval, CleanupInterval);

        _logger.LogInformation(InitializationLogMessage, _options.TokensPerMinute);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!_options.Enabled)
        {
            await _next(context);
            return;
        }

        var clientIp = GetClientIpAddress(context);
        var bucket = _buckets.GetOrAdd(clientIp, _ => new TokenBucket(_options.TokensPerMinute, _options.TokensPerMinute));

        _logger.LogDebug(ProcessingRateLimitCheckLog, clientIp);

        var decision = bucket.AllowRequest();
        context.Response.Headers[RateLimitLimitHeaderName] = decision.Limit.ToString(CultureInfo.InvariantCulture);
        context.Response.Headers[RateLimitRemainingHeaderName] = decision.Remaining.ToString(CultureInfo.InvariantCulture);

        if (!decision.Allowed)
        {
            _logger.LogWarning(RateLimitExceededWarningLog, clientIp);
            context.Response.StatusCode = RateLimitExceededStatusCode;
            context.Response.Headers[RetryAfterHeaderName] = decision.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            await context.Response.WriteAsJsonAsync(new { error = RateLimitExceededMessage });
            return;
        }

        await _next(context);
    }

    /// <summary>
    /// Gets the current rate limit options used by this middleware instance.
    /// </summary>
    /// <returns>The rate limit configuration options.</returns>
    public RateLimitOptions GetRateLimitOptions() => _options;

    /// <summary>
    /// Gets the current state of all token buckets for monitoring and serialization purposes.
    /// </summary>
    /// <returns>A dictionary mapping client IPs to their token bucket states.</returns>
    public Dictionary<string, TokenBucket> GetBucketState() => new(_buckets);

    /// <summary>
    /// Periodically removes buckets for clients that haven't made requests in a while.
    /// Prevents unbounded memory growth in long-running applications.
    /// </summary>
    private void CleanupExpiredBuckets(object? state)
    {
        var expiredKeys = _buckets
            .Where(kvp => DateTime.UtcNow - kvp.Value.LastAccessTime > BucketExpiration)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var key in expiredKeys)
        {
            _buckets.TryRemove(key, out _);
        }

        if (expiredKeys.Count > 0)
        {
            _logger.LogInformation(CleanupLogMessage, expiredKeys.Count);
        }
    }

    /// <summary>
    /// Extracts the client's IP address. The X-Forwarded-For header is read only when the socket peer
    /// is listed in <see cref="RateLimitOptions.TrustedProxies"/>; otherwise the peer address is used,
    /// so clients cannot choose their own rate-limit key. When trusted, the right-most hop that is not
    /// a trusted proxy is used. Returns "unknown" when the peer address is missing.
    /// </summary>
    private string GetClientIpAddress(HttpContext context)
    {
        if (context.Connection.RemoteIpAddress is not { } remoteAddress)
        {
            return UnknownIpAddress;
        }

        var peer = Normalize(remoteAddress);
        if (!IsTrustedProxy(peer) || !context.Request.Headers.TryGetValue(XForwardedForHeader, out var forwardedFor))
        {
            return peer.ToString();
        }

        var hops = forwardedFor.ToString().Split(',');
        IPAddress? client = null;
        for (var i = hops.Length - 1; i >= 0; i--)
        {
            if (!IPAddress.TryParse(hops[i].Trim(), out var hop))
            {
                return peer.ToString();
            }

            client = Normalize(hop);
            if (!IsTrustedProxy(client))
            {
                break;
            }
        }

        return client?.ToString() ?? peer.ToString();
    }

    private bool IsTrustedProxy(IPAddress address)
    {
        return _options.TrustedProxies?.Any(proxy => proxy is not null && Normalize(proxy).Equals(address)) == true;
    }

    /// <summary>
    /// Maps an IPv4-mapped IPv6 address (e.g. ::ffff:10.0.0.1) to IPv4 so the same client or proxy
    /// compares equal regardless of how the socket reports it.
    /// </summary>
    private static IPAddress Normalize(IPAddress address)
    {
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    /// <summary>
    /// Token bucket algorithm: tokens refill at a constant rate.
    /// Allows burst traffic up to the bucket size, then enforces average rate.
    /// Each request consumes one token; requests fail if bucket empty.
    /// </summary>
    public class TokenBucket
    {
        private readonly object _lock = new();
        private double _tokens;
        private readonly double _maxTokens;
        private readonly double _tokensPerSecond;
        private DateTime _lastRefillTime;

        public DateTime LastAccessTime { get; private set; }

        public TokenBucket(double tokensPerMinute, double maxTokens)
        {
            _maxTokens = maxTokens;
            _tokensPerSecond = tokensPerMinute / SecondsPerMinute;
            _tokens = maxTokens;
            _lastRefillTime = DateTime.UtcNow;
            LastAccessTime = DateTime.UtcNow;
        }

        /// <summary>
        /// Describes the outcome of <see cref="AllowRequest"/>.
        /// </summary>
        /// <param name="Allowed"><c>true</c> when a token was consumed for the request.</param>
        /// <param name="Limit">Bucket capacity in whole tokens, reported as RateLimit-Limit.</param>
        /// <param name="Remaining">Whole tokens left after this decision, reported as RateLimit-Remaining.</param>
        /// <param name="RetryAfterSeconds">Whole seconds, rounded up and at least 1, until one token is available. Zero when the request is allowed.</param>
        public readonly record struct RateLimitDecision(bool Allowed, int Limit, int Remaining, int RetryAfterSeconds);

        /// <summary>
        /// Refills the bucket, then consumes one token if one is available.
        /// </summary>
        /// <returns>The allow/deny decision together with the bucket's limit, remaining tokens and retry delay.</returns>
        public RateLimitDecision AllowRequest()
        {
            lock (_lock)
            {
                RefillTokens();
                LastAccessTime = DateTime.UtcNow;

                var limit = (int)Math.Floor(_maxTokens);
                if (_tokens >= TokensPerRequest)
                {
                    _tokens -= TokensPerRequest;
                    return new RateLimitDecision(true, limit, (int)Math.Floor(_tokens), 0);
                }

                var secondsUntilToken = Math.Max(1.0, Math.Ceiling((TokensPerRequest - _tokens) / _tokensPerSecond));
                var retryAfterSeconds = (int)Math.Min(secondsUntilToken, int.MaxValue);
                return new RateLimitDecision(false, limit, 0, retryAfterSeconds);
            }
        }

        /// <summary>
        /// Calculates how many tokens to add based on elapsed time since last refill.
        /// Caps at max tokens to prevent overflow.
        /// </summary>
        private void RefillTokens()
        {
            var now = DateTime.UtcNow;
            var timeElapsed = (now - _lastRefillTime).TotalSeconds;
            _tokens = Math.Min(_maxTokens, _tokens + timeElapsed * _tokensPerSecond);
            _lastRefillTime = now;
        }
    }
}

public sealed class RateLimitOptions
{
    public double TokensPerMinute { get; set; }
    public bool Enabled { get; set; }

    /// <summary>
    /// Addresses of reverse proxies allowed to supply the client address in X-Forwarded-For.
    /// Only requests whose socket peer is in this list have the header read; all other requests are keyed
    /// by the socket peer address. An empty list (the default) ignores the header entirely.
    /// IPv4-mapped IPv6 addresses match their IPv4 form.
    /// </summary>
    public IList<IPAddress> TrustedProxies { get; set; } = new List<IPAddress>();

    public static RateLimitOptions Default() => new() { TokensPerMinute = 60, Enabled = true };
    public static RateLimitOptions Disabled() => new() { Enabled = false };
}

public static class RateLimitingMiddlewareExtensions
{
    public static IApplicationBuilder UseRateLimiting(this IApplicationBuilder builder, RateLimitOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        return builder.UseMiddleware<RateLimitingMiddleware>(options);
    }
}
