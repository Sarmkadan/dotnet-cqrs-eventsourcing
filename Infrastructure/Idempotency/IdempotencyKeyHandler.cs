#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Concurrent;
using DotNetCqrsEventSourcing.Infrastructure.Utilities;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DotNetCqrsEventSourcing.Infrastructure.Idempotency;

/// <summary>
/// Idempotency key handler for ensuring operations are executed at most once.
/// Prevents duplicate processing of requests due to network retries or client mistakes.
/// Stores idempotency keys and their results for a configurable retention period.
/// Thread-safe using concurrent collections; suitable for distributed system scenarios.
/// For production systems, replace with persistent storage (database, Redis).
/// </summary>
public interface IIdempotencyKeyHandler
{
    /// <summary>
    /// Checks if an idempotency key has been processed before.
    /// Returns the previous result if found, null if not processed.
    /// </summary>
    Task<IdempotencyResult?> GetPreviousResultAsync(string idempotencyKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records that an idempotency key has been processed with the given result.
    /// Subsequent calls with the same key will return this result.
    /// </summary>
    Task RecordResultAsync(string idempotencyKey, IdempotencyResult result, CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks an idempotency key as in flight. Returns true if the caller now holds the reservation,
    /// false if another request already holds it. Every successful reservation must be followed by
    /// <see cref="ReleaseAsync"/>, even when the request fails.
    /// </summary>
    Task<bool> TryReserveAsync(string idempotencyKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases an in-flight reservation taken by <see cref="TryReserveAsync"/>. Releasing a key
    /// that is not reserved is a no-op.
    /// </summary>
    Task ReleaseAsync(string idempotencyKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Clears all stored idempotency keys (useful in tests).
    /// </summary>
    Task ClearAsync(CancellationToken cancellationToken = default);
}

public class InMemoryIdempotencyKeyHandler : IIdempotencyKeyHandler
{
    private readonly ConcurrentDictionary<string, StoredIdempotencyResult> _store = new();
    private readonly ConcurrentDictionary<string, byte> _inFlight = new();
    private readonly ILogger<InMemoryIdempotencyKeyHandler> _logger;
    private readonly TimeSpan _retentionPeriod;
    private readonly Timer _cleanupTimer;

    private const int DefaultRetentionHours = 24;
    private const int CleanupIntervalHours = 6;

    public InMemoryIdempotencyKeyHandler(
        ILogger<InMemoryIdempotencyKeyHandler> logger,
        TimeSpan? retentionPeriod = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _retentionPeriod = retentionPeriod ?? TimeSpan.FromHours(DefaultRetentionHours);

        // Clean up expired entries every CleanupIntervalHours hours
        _cleanupTimer = new Timer(CleanupExpiredEntries, null, TimeSpan.FromHours(CleanupIntervalHours), TimeSpan.FromHours(CleanupIntervalHours));
    }

    public Task<IdempotencyResult?> GetPreviousResultAsync(string idempotencyKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        if (_store.TryGetValue(idempotencyKey, out var stored))
        {
            // Check if entry has expired
            if (DateTime.UtcNow - stored.RecordedAt > _retentionPeriod)
            {
                _store.TryRemoveEntry(idempotencyKey, stored);
                _logger.LogDebug("Idempotency key expired: {IdempotencyKey}", idempotencyKey);
                return Task.FromResult<IdempotencyResult?>(null);
            }

            _logger.LogInformation("Idempotency key found (replay): {IdempotencyKey}", idempotencyKey);
            return Task.FromResult<IdempotencyResult?>(stored.Result);
        }

        return Task.FromResult<IdempotencyResult?>(null);
    }

    public Task RecordResultAsync(string idempotencyKey, IdempotencyResult result, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentNullException.ThrowIfNull(result);

        var stored = new StoredIdempotencyResult
        {
            Result = result,
            RecordedAt = DateTime.UtcNow
        };

        _store[idempotencyKey] = stored;
        _logger.LogInformation("Idempotency key recorded: {IdempotencyKey}", idempotencyKey);

        return Task.CompletedTask;
    }

    public Task<bool> TryReserveAsync(string idempotencyKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        return Task.FromResult(_inFlight.TryAdd(idempotencyKey, 0));
    }

    public Task ReleaseAsync(string idempotencyKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        _inFlight.TryRemove(idempotencyKey, out _);
        return Task.CompletedTask;
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        _store.Clear();
        _logger.LogInformation("All idempotency keys cleared");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Removes expired idempotency keys to prevent unbounded memory growth.
    /// </summary>
    private void CleanupExpiredEntries(object? state)
    {
        var now = DateTime.UtcNow;
        var expiredKeys = _store
            .Where(kvp => now - kvp.Value.RecordedAt > _retentionPeriod)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var key in expiredKeys)
        {
            _store.TryRemove(key, out _);
        }

        if (expiredKeys.Count > 0)
        {
            _logger.LogInformation("Cleaned up {Count} expired idempotency keys", expiredKeys.Count);
        }
    }

    private class StoredIdempotencyResult
    {
        public IdempotencyResult Result { get; set; } = null!;
        public DateTime RecordedAt { get; set; }
    }
}

/// <summary>
/// Result of a previously-executed idempotent operation.
/// Returned to client to avoid re-executing the same operation.
/// </summary>
public class IdempotencyResult
{
    /// <summary>
    /// HTTP status code that the original operation returned.
    /// </summary>
    public int StatusCode { get; set; }

    /// <summary>
    /// Response body (serialized as JSON).
    /// </summary>
    public string ResponseBody { get; set; } = string.Empty;

    /// <summary>
    /// Content-Type header of the original response, or null if the response did not set one.
    /// Replayed responses set the same value.
    /// </summary>
    public string? ContentType { get; set; }

    /// <summary>
    /// When this result was originally recorded.
    /// </summary>
    public DateTime RecordedAt { get; set; }
}

/// <summary>
/// Middleware to handle idempotency key checking and response caching.
/// </summary>
public sealed class IdempotencyMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IIdempotencyKeyHandler _idempotencyHandler;
    private readonly ILogger<IdempotencyMiddleware> _logger;

    public IdempotencyMiddleware(
        RequestDelegate next,
        IIdempotencyKeyHandler idempotencyHandler,
        ILogger<IdempotencyMiddleware> logger)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _idempotencyHandler = idempotencyHandler ?? throw new ArgumentNullException(nameof(idempotencyHandler));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task InvokeAsync(HttpContext context)
    {
        // Only apply idempotency to mutation operations
        if (!IsMutationOperation(context.Request.Method))
        {
            await _next(context);
            return;
        }

        if (!context.Request.Headers.TryGetValue("Idempotency-Key", out var idempotencyKeyValue))
        {
            await _next(context);
            return;
        }

        var requestAborted = context.RequestAborted;
        var request = context.Request;
        var scopedKey = BuildScopedKey(request.Method, request.Path.Value ?? string.Empty, idempotencyKeyValue.ToString());

        // Reserve before reading the stored result. A duplicate that arrives while the first request is
        // in flight gets 409 instead of running the operation again; a request that reserves after the
        // first one released has the first one's recorded result visible to it.
        if (!await _idempotencyHandler.TryReserveAsync(scopedKey, requestAborted))
        {
            _logger.LogInformation("Idempotent request already in flight: {Method} {Path}", request.Method, request.Path.Value);
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }

        try
        {
            // Check if this operation was already processed
            var previousResult = await _idempotencyHandler.GetPreviousResultAsync(scopedKey, requestAborted);

            if (previousResult is not null)
            {
                _logger.LogInformation("Returning cached result: {Method} {Path}", request.Method, request.Path.Value);

                context.Response.StatusCode = previousResult.StatusCode;
                if (previousResult.ContentType is not null)
                {
                    context.Response.ContentType = previousResult.ContentType;
                }

                await context.Response.WriteAsync(previousResult.ResponseBody, requestAborted);
                return;
            }

            // Capture response for future idempotency checks
            var originalBodyStream = context.Response.Body;
            using var responseStream = new MemoryStream();
            context.Response.Body = responseStream;

            try
            {
                await _next(context);

                // Server errors are transient by nature; keep them out of the cache so a retry can succeed
                if (context.Response.StatusCode < StatusCodes.Status500InternalServerError)
                {
                    responseStream.Position = 0;
                    var responseBody = await new StreamReader(responseStream).ReadToEndAsync(requestAborted);

                    var result = new IdempotencyResult
                    {
                        StatusCode = context.Response.StatusCode,
                        ResponseBody = responseBody,
                        ContentType = context.Response.ContentType,
                        RecordedAt = DateTime.UtcNow
                    };

                    // Not tied to requestAborted: the operation has already run, so its result must be stored
                    await _idempotencyHandler.RecordResultAsync(scopedKey, result, CancellationToken.None);
                }

                // Write response to original stream
                await originalBodyStream.WriteAsync(responseStream.ToArray(), requestAborted);
            }
            finally
            {
                context.Response.Body = originalBodyStream;
            }
        }
        finally
        {
            // Always release, even if the client aborted, so a retry is not rejected as in flight forever
            await _idempotencyHandler.ReleaseAsync(scopedKey, CancellationToken.None);
        }
    }

    /// <summary>
    /// Scopes a client-supplied key to the method and path it was sent with, so the same key used on
    /// another endpoint does not replay an unrelated response. The path length prefix keeps the
    /// encoding unambiguous when the key itself contains separators.
    /// </summary>
    private static string BuildScopedKey(string method, string path, string idempotencyKey)
    {
        return $"{method}:{path.Length}:{path}:{idempotencyKey}";
    }

    private static bool IsMutationOperation(string method)
    {
        return method is "POST" or "PUT" or "DELETE" or "PATCH";
    }
}

public static class IdempotencyExtensions
{
    public static IApplicationBuilder UseIdempotency(this IApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.UseMiddleware<IdempotencyMiddleware>();
    }

    public static IServiceCollection AddIdempotency(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IIdempotencyKeyHandler, InMemoryIdempotencyKeyHandler>();
        return services;
    }
}
