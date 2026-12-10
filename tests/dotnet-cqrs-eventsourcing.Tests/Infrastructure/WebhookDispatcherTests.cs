#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Net;
using System.Reflection;
using DotNetCqrsEventSourcing.Configuration;
using DotNetCqrsEventSourcing.Domain.Events;
using DotNetCqrsEventSourcing.Infrastructure.Integration;
using DotNetCqrsEventSourcing.Shared.Exceptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DotNetCqrsEventSourcing.Tests.Infrastructure;

/// <summary>
/// Contains unit tests for <see cref="WebhookDispatcher"/> that verify which HTTP
/// status codes are retried and how many delivery attempts are made per webhook.
/// </summary>
/// <remarks>
/// <c>DispatchToWebhookAsync</c> is private and is invoked via reflection so the tests
/// await the delivery directly instead of relying on the fire-and-forget
/// <c>Task.Run</c> inside <c>DispatchAsync</c>. Retries incur the real exponential
/// backoff (1s, 2s), so each retried case takes about three seconds.
/// </remarks>
public class WebhookDispatcherTests
{
    private const string WebhookUrl = "https://hooks.example.test/accounts";
    private const string TestSecret = "test-webhook-secret";

    /// <summary>
    /// Verifies that the signature equals the HMAC-SHA256 of <c>{timestamp}.{payload}</c> under the configured secret.
    /// The expected value was computed outside the test suite with
    /// <c>openssl dgst -sha256 -hmac</c>, so the test does not reuse the implementation's own HMAC code.
    /// </summary>
    [Fact]
    public void ComputeSignature_KnownSecretAndPayload_MatchesIndependentHmac()
    {
        var dispatcher = CreateDispatcher(TestSecret);

        var signature = InvokeComputeSignature(dispatcher, "{\"accountId\":\"acc-1\"}", "1700000000");

        Assert.Equal("GODx8MA3cUQINgeLUdRG39gyfFYxAxgenuHZnS7sGXk=", signature);
    }

    /// <summary>
    /// Verifies that changing only the timestamp changes the signature, so a captured delivery
    /// cannot be replayed under a fresh timestamp.
    /// </summary>
    [Fact]
    public void ComputeSignature_DifferentTimestamp_ProducesDifferentSignature()
    {
        var dispatcher = CreateDispatcher(TestSecret);

        var signature = InvokeComputeSignature(dispatcher, "{\"accountId\":\"acc-1\"}", "1700000001");

        Assert.Equal("HEuYXfRG0gNbGw0TWRcVBFE5bij3q3MoUcCh8nwkCeA=", signature);
    }

    /// <summary>
    /// Verifies that construction fails when no secret is configured, instead of falling back to a default key.
    /// </summary>
    /// <param name="secret">The configured secret value under test.</param>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Constructor_MissingSecret_ThrowsConfigurationException(string? secret)
    {
        using var httpClient = new HttpClient(new CountingHandler(HttpStatusCode.OK));

        Assert.Throws<ConfigurationException>(() =>
            new WebhookDispatcher(httpClient, NullLogger<WebhookDispatcher>.Instance, Options.Create(new WebhookOptions { Secret = secret })));
    }

    /// <summary>
    /// Verifies that construction succeeds when a secret is configured.
    /// </summary>
    [Fact]
    public void Constructor_ConfiguredSecret_DoesNotThrow()
    {
        var exception = Record.Exception(() => CreateDispatcher(TestSecret));

        Assert.Null(exception);
    }

    /// <summary>
    /// Verifies that a 503 response is attempted the full retry budget of three times.
    /// </summary>
    [Fact]
    public async Task DispatchToWebhookAsync_ServiceUnavailable_IsRetriedMaxRetryTimes()
    {
        var attempts = await DeliverAsync(HttpStatusCode.ServiceUnavailable);

        Assert.Equal(3, attempts);
    }

    /// <summary>
    /// Verifies that a 429 (rate limited) response is retried.
    /// </summary>
    [Fact]
    public async Task DispatchToWebhookAsync_TooManyRequests_IsRetried()
    {
        var attempts = await DeliverAsync(HttpStatusCode.TooManyRequests);

        Assert.Equal(3, attempts);
    }

    /// <summary>
    /// Verifies that a 400 (client error) response is attempted once and not retried.
    /// </summary>
    [Fact]
    public async Task DispatchToWebhookAsync_BadRequest_IsAttemptedOnce()
    {
        var attempts = await DeliverAsync(HttpStatusCode.BadRequest);

        Assert.Equal(1, attempts);
    }

    /// <summary>
    /// Verifies that a successful 200 response is attempted once and not retried.
    /// </summary>
    [Fact]
    public async Task DispatchToWebhookAsync_OK_IsAttemptedOnce()
    {
        var attempts = await DeliverAsync(HttpStatusCode.OK);

        Assert.Equal(1, attempts);
    }

    /// <summary>
    /// Delivers a single event to a webhook whose endpoint always answers with
    /// <paramref name="statusCode"/> and returns how many HTTP requests were sent.
    /// </summary>
    private static async Task<int> DeliverAsync(HttpStatusCode statusCode)
    {
        var handler = new CountingHandler(statusCode);
        using var httpClient = new HttpClient(handler);
        var dispatcher = CreateDispatcher(TestSecret, httpClient);

        var registration = new WebhookRegistration
        {
            Id = Guid.NewGuid(),
            WebhookUrl = WebhookUrl,
            EventType = typeof(AccountCreatedEvent),
            RegisteredAt = DateTime.UtcNow,
            Active = true
        };
        var domainEvent = new AccountCreatedEvent("acc-1", "ACC-0001", "Holder", "USD", 100m)
        {
            CorrelationId = "corr-1"
        };

        var method = typeof(WebhookDispatcher).GetMethod(
            "DispatchToWebhookAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("DispatchToWebhookAsync not found.");

        var task = (Task)method.Invoke(dispatcher, new object[] { registration, domainEvent, CancellationToken.None })!;
        await task;

        return handler.Calls;
    }

    /// <summary>
    /// Creates a dispatcher configured with the given secret, using a throwaway <see cref="HttpClient"/> when none is supplied.
    /// </summary>
    private static WebhookDispatcher CreateDispatcher(string? secret, HttpClient? httpClient = null)
    {
        return new WebhookDispatcher(
            httpClient ?? new HttpClient(new CountingHandler(HttpStatusCode.OK)),
            NullLogger<WebhookDispatcher>.Instance,
            Options.Create(new WebhookOptions { Secret = secret }));
    }

    /// <summary>
    /// Invokes the private <c>ComputeSignature</c> method via reflection.
    /// </summary>
    private static string InvokeComputeSignature(WebhookDispatcher dispatcher, string payload, string timestamp)
    {
        var method = typeof(WebhookDispatcher).GetMethod(
            "ComputeSignature",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("ComputeSignature not found.");

        return (string)method.Invoke(dispatcher, new object[] { payload, timestamp })!;
    }

    /// <summary>
    /// Fake message handler that answers every request with a fixed status code and counts requests.
    /// </summary>
    private sealed class CountingHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;

        /// <summary>
        /// Gets the number of requests received by this handler.
        /// </summary>
        public int Calls { get; private set; }

        public CountingHandler(HttpStatusCode statusCode)
        {
            _statusCode = statusCode;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(_statusCode));
        }
    }
}
