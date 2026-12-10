#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetCqrsEventSourcing.Infrastructure.Idempotency;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DotNetCqrsEventSourcing.Tests.Infrastructure;

/// <summary>
/// Contains unit tests for <see cref="IdempotencyMiddleware"/> covering concurrent duplicates,
/// server-error handling, endpoint scoping and replay of the response content type.
/// </summary>
public class IdempotencyMiddlewareTests
{
    private const string IdempotencyKeyHeader = "Idempotency-Key";

    /// <summary>
    /// Verifies that a duplicate arriving while the first request is still executing is rejected with 409
    /// and the downstream delegate runs only once.
    /// </summary>
    /// <returns>A <see cref="Task"/> that completes when the test finishes.</returns>
    [Fact]
    public async Task DuplicateWhileFirstIsInFlight_Returns409AndRunsDownstreamOnce()
    {
        // Arrange
        var downstreamEntered = new TaskCompletionSource();
        var releaseDownstream = new TaskCompletionSource();
        var calls = 0;

        var middleware = CreateMiddleware(async context =>
        {
            Interlocked.Increment(ref calls);
            downstreamEntered.TrySetResult();
            await releaseDownstream.Task;
            context.Response.StatusCode = StatusCodes.Status201Created;
            await context.Response.WriteAsync("created");
        });

        var first = CreateContext("/accounts/1/deposit", "key-1");
        var firstInvocation = middleware.InvokeAsync(first);
        await downstreamEntered.Task;

        // Act
        var second = CreateContext("/accounts/1/deposit", "key-1");
        await middleware.InvokeAsync(second);

        releaseDownstream.SetResult();
        await firstInvocation;

        // Assert
        calls.Should().Be(1);
        second.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        first.Response.StatusCode.Should().Be(StatusCodes.Status201Created);
    }

    /// <summary>
    /// Verifies that many simultaneous requests with the same key execute the downstream delegate exactly once,
    /// and that every other request either receives 409 or the replayed result.
    /// </summary>
    /// <returns>A <see cref="Task"/> that completes when the test finishes.</returns>
    [Fact]
    public async Task ParallelRequestsWithSameKey_ExecuteDownstreamOnce()
    {
        // Arrange
        var calls = 0;
        var middleware = CreateMiddleware(context =>
        {
            Interlocked.Increment(ref calls);
            context.Response.StatusCode = StatusCodes.Status201Created;
            return context.Response.WriteAsync("created");
        });

        // Act
        var contexts = Enumerable.Range(0, 20)
            .Select(_ => CreateContext("/accounts/1/deposit", "key-parallel"))
            .ToList();
        await Task.WhenAll(contexts.Select(context => Task.Run(() => middleware.InvokeAsync(context))));

        // Assert
        calls.Should().Be(1);
        contexts.Select(c => c.Response.StatusCode).Should().OnlyContain(
            status => status == StatusCodes.Status201Created || status == StatusCodes.Status409Conflict);
        contexts.Should().Contain(c => c.Response.StatusCode == StatusCodes.Status201Created);
    }

    /// <summary>
    /// Verifies that a 500 response is not recorded, so a retry with the same key runs the downstream again
    /// and its successful result is what gets stored.
    /// </summary>
    /// <returns>A <see cref="Task"/> that completes when the test finishes.</returns>
    [Fact]
    public async Task ServerErrorResponse_IsNotCached()
    {
        // Arrange
        var calls = 0;
        var middleware = CreateMiddleware(context =>
        {
            var attempt = Interlocked.Increment(ref calls);
            context.Response.StatusCode = attempt == 1
                ? StatusCodes.Status500InternalServerError
                : StatusCodes.Status201Created;
            return context.Response.WriteAsync($"attempt {attempt}");
        });

        // Act
        var failed = CreateContext("/accounts/1/deposit", "key-5xx");
        await middleware.InvokeAsync(failed);

        var retry = CreateContext("/accounts/1/deposit", "key-5xx");
        await middleware.InvokeAsync(retry);

        // Assert
        failed.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        calls.Should().Be(2);
        retry.Response.StatusCode.Should().Be(StatusCodes.Status201Created);
        ReadBody(retry).Should().Be("attempt 2");
    }

    /// <summary>
    /// Verifies that the same key sent to a different path runs that endpoint instead of replaying
    /// the response recorded for the first path.
    /// </summary>
    /// <returns>A <see cref="Task"/> that completes when the test finishes.</returns>
    [Fact]
    public async Task SameKeyOnDifferentPath_IsNotReplayed()
    {
        // Arrange
        var calls = 0;
        var middleware = CreateMiddleware(context =>
        {
            Interlocked.Increment(ref calls);
            return context.Response.WriteAsync($"handled {context.Request.Path}");
        });

        // Act
        var deposit = CreateContext("/accounts/1/deposit", "shared-key");
        await middleware.InvokeAsync(deposit);

        var withdraw = CreateContext("/accounts/2/withdraw", "shared-key");
        await middleware.InvokeAsync(withdraw);

        // Assert
        calls.Should().Be(2);
        ReadBody(deposit).Should().Be("handled /accounts/1/deposit");
        ReadBody(withdraw).Should().Be("handled /accounts/2/withdraw");
    }

    /// <summary>
    /// Verifies that a replayed response carries the Content-Type of the original response.
    /// </summary>
    /// <returns>A <see cref="Task"/> that completes when the test finishes.</returns>
    [Fact]
    public async Task Replay_PreservesContentType()
    {
        // Arrange
        var calls = 0;
        var middleware = CreateMiddleware(context =>
        {
            Interlocked.Increment(ref calls);
            context.Response.StatusCode = StatusCodes.Status201Created;
            context.Response.ContentType = "application/json";
            return context.Response.WriteAsync("{\"ok\":true}");
        });

        // Act
        await middleware.InvokeAsync(CreateContext("/accounts/1/deposit", "key-ct"));
        var replay = CreateContext("/accounts/1/deposit", "key-ct");
        await middleware.InvokeAsync(replay);

        // Assert
        calls.Should().Be(1);
        replay.Response.StatusCode.Should().Be(StatusCodes.Status201Created);
        replay.Response.ContentType.Should().Be("application/json");
        ReadBody(replay).Should().Be("{\"ok\":true}");
    }

    private static IdempotencyMiddleware CreateMiddleware(RequestDelegate next)
    {
        var handler = new InMemoryIdempotencyKeyHandler(NullLogger<InMemoryIdempotencyKeyHandler>.Instance);
        return new IdempotencyMiddleware(next, handler, NullLogger<IdempotencyMiddleware>.Instance);
    }

    private static DefaultHttpContext CreateContext(string path, string idempotencyKey)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = path;
        context.Request.Headers[IdempotencyKeyHeader] = idempotencyKey;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static string ReadBody(DefaultHttpContext context)
    {
        var body = (MemoryStream)context.Response.Body;
        body.Position = 0;
        return new StreamReader(body).ReadToEnd();
    }
}
