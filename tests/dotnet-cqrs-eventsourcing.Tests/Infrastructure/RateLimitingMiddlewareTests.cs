#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Net;
using DotNetCqrsEventSourcing.Infrastructure.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DotNetCqrsEventSourcing.Tests.Infrastructure;

/// <summary>
/// Contains unit tests for <see cref="RateLimitingMiddleware"/> covering client-address resolution,
/// the disabled switch and token accounting under concurrent requests.
/// </summary>
public class RateLimitingMiddlewareTests
{
    private const string ForwardedForHeader = "X-Forwarded-For";

    /// <summary>
    /// Verifies that an X-Forwarded-For header sent by a peer that is not a trusted proxy is ignored,
    /// so rotating the header value does not create new buckets or escape the limit.
    /// </summary>
    /// <returns>A <see cref="Task"/> that completes when the test finishes.</returns>
    [Fact]
    public async Task SpoofedForwardedForFromUntrustedPeer_IsIgnored()
    {
        // Arrange
        var peer = IPAddress.Parse("203.0.113.5");
        var middleware = CreateMiddleware(new RateLimitOptions { TokensPerMinute = 1, Enabled = true });

        // Act
        var first = await SendAsync(middleware, peer, forwardedFor: "198.51.100.1");
        var second = await SendAsync(middleware, peer, forwardedFor: "198.51.100.2");

        // Assert
        Assert.Equal(StatusCodes.Status200OK, first);
        Assert.Equal(StatusCodes.Status429TooManyRequests, second);
        Assert.Equal(new[] { peer.ToString() }, middleware.GetBucketState().Keys);
    }

    /// <summary>
    /// Verifies that when the socket peer is a configured trusted proxy, the right-most untrusted
    /// address in X-Forwarded-For is used as the rate-limit key, so distinct clients get distinct buckets.
    /// </summary>
    /// <returns>A <see cref="Task"/> that completes when the test finishes.</returns>
    [Fact]
    public async Task ForwardedForFromTrustedProxy_KeysByClientAddress()
    {
        // Arrange
        var proxy = IPAddress.Parse("10.0.0.1");
        var options = new RateLimitOptions { TokensPerMinute = 1, Enabled = true };
        options.TrustedProxies.Add(proxy);
        var middleware = CreateMiddleware(options);

        // Act
        var first = await SendAsync(middleware, proxy, forwardedFor: "198.51.100.1, 10.0.0.1");
        var second = await SendAsync(middleware, proxy, forwardedFor: "198.51.100.2");

        // Assert
        Assert.Equal(StatusCodes.Status200OK, first);
        Assert.Equal(StatusCodes.Status200OK, second);
        Assert.Contains("198.51.100.1", middleware.GetBucketState().Keys);
        Assert.Contains("198.51.100.2", middleware.GetBucketState().Keys);
    }

    /// <summary>
    /// Verifies that a middleware built from <see cref="RateLimitOptions.Disabled"/> passes every request
    /// through to the next delegate and never allocates a token bucket, even with a zero token budget.
    /// </summary>
    /// <returns>A <see cref="Task"/> that completes when the test finishes.</returns>
    [Fact]
    public async Task DisabledOptions_PassEveryRequestThrough()
    {
        // Arrange
        var peer = IPAddress.Parse("203.0.113.7");
        var middleware = CreateMiddleware(RateLimitOptions.Disabled());

        // Act
        var statuses = new List<int>();
        for (var i = 0; i < 5; i++)
        {
            statuses.Add(await SendAsync(middleware, peer));
        }

        // Assert
        Assert.All(statuses, status => Assert.Equal(StatusCodes.Status200OK, status));
        Assert.Empty(middleware.GetBucketState());
    }

    /// <summary>
    /// Verifies that 100 concurrent requests from one client against a 60-token bucket admit exactly 60
    /// and reject the remaining 40, i.e. tokens are never over-granted under contention.
    /// </summary>
    /// <returns>A <see cref="Task"/> that completes when the test finishes.</returns>
    [Fact]
    public async Task ParallelRequests_AdmitExactlyTheBucketCapacity()
    {
        // Arrange
        var peer = IPAddress.Parse("203.0.113.9");
        var middleware = CreateMiddleware(new RateLimitOptions { TokensPerMinute = 60, Enabled = true });
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var requests = Enumerable.Range(0, 100)
            .Select(async _ =>
            {
                await start.Task;
                return await SendAsync(middleware, peer);
            })
            .ToArray();

        // Act
        start.SetResult();
        var statuses = await Task.WhenAll(requests);

        // Assert
        Assert.Equal(60, statuses.Count(status => status == StatusCodes.Status200OK));
        Assert.Equal(40, statuses.Count(status => status == StatusCodes.Status429TooManyRequests));
    }

    private static RateLimitingMiddleware CreateMiddleware(RateLimitOptions options)
    {
        return new RateLimitingMiddleware(_ => Task.CompletedTask, NullLogger<RateLimitingMiddleware>.Instance, options);
    }

    private static async Task<int> SendAsync(RateLimitingMiddleware middleware, IPAddress peer, string? forwardedFor = null)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = peer;
        if (forwardedFor is not null)
        {
            context.Request.Headers[ForwardedForHeader] = forwardedFor;
        }

        await middleware.InvokeAsync(context);
        return context.Response.StatusCode;
    }
}
