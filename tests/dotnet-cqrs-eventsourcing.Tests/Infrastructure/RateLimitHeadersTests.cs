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
/// Contains unit tests for the rate limit headers emitted by <see cref="RateLimitingMiddleware"/>:
/// Retry-After on rejected requests and RateLimit-Limit / RateLimit-Remaining on every response.
/// </summary>
public class RateLimitHeadersTests
{
    private const int TokensPerMinute = 600;

    /// <summary>
    /// Verifies that once the 600-token bucket is drained, the 601st immediate request is rejected with
    /// Retry-After 1, since one token refills in 0.1 seconds at 600 tokens per minute.
    /// </summary>
    /// <returns>A <see cref="Task"/> that completes when the test finishes.</returns>
    [Fact]
    public async Task ExhaustedBucket_ReturnsRetryAfterOneSecond()
    {
        // Arrange
        var peer = IPAddress.Parse("203.0.113.21");
        var middleware = CreateMiddleware();
        for (var i = 0; i < TokensPerMinute; i++)
        {
            Assert.Equal(StatusCodes.Status200OK, (await SendAsync(middleware, peer)).StatusCode);
        }

        // Act
        var rejected = await SendAsync(middleware, peer);

        // Assert
        Assert.Equal(StatusCodes.Status429TooManyRequests, rejected.StatusCode);
        Assert.Equal("1", rejected.Headers["Retry-After"].ToString());
        Assert.Equal("0", rejected.Headers["RateLimit-Remaining"].ToString());
    }

    /// <summary>
    /// Verifies that allowed responses carry RateLimit-Limit with the bucket capacity and a RateLimit-Remaining
    /// that drops by one for each successive allowed request.
    /// </summary>
    /// <returns>A <see cref="Task"/> that completes when the test finishes.</returns>
    [Fact]
    public async Task AllowedRequests_ReportDecreasingRemainingQuota()
    {
        // Arrange
        var peer = IPAddress.Parse("203.0.113.22");
        var middleware = CreateMiddleware();

        // Act
        var first = await SendAsync(middleware, peer);
        var second = await SendAsync(middleware, peer);
        var third = await SendAsync(middleware, peer);

        // Assert
        Assert.Equal(StatusCodes.Status200OK, first.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, second.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, third.StatusCode);
        Assert.Equal("600", first.Headers["RateLimit-Limit"].ToString());
        Assert.Equal("599", first.Headers["RateLimit-Remaining"].ToString());
        Assert.Equal("598", second.Headers["RateLimit-Remaining"].ToString());
        Assert.Equal("597", third.Headers["RateLimit-Remaining"].ToString());
    }

    private static RateLimitingMiddleware CreateMiddleware()
    {
        var options = new RateLimitOptions { TokensPerMinute = TokensPerMinute, Enabled = true };
        return new RateLimitingMiddleware(_ => Task.CompletedTask, NullLogger<RateLimitingMiddleware>.Instance, options);
    }

    private static async Task<HttpResponse> SendAsync(RateLimitingMiddleware middleware, IPAddress peer)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = peer;

        await middleware.InvokeAsync(context);
        return context.Response;
    }
}
