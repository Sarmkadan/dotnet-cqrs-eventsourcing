#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Net;
using System.Reflection;
using System.Threading.Channels;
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
/// <c>DispatchToWebhookAsync</c> is internal and is invoked via reflection so the tests
/// await a single delivery directly instead of running the queue consumers of
/// <c>WebhookDeliveryWorker</c>. Retries incur the real exponential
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
            new WebhookDispatcher(httpClient, NullLogger<WebhookDispatcher>.Instance, Options.Create(new WebhookOptions { Secret = secret }), CreateQueue()));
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
    /// Verifies that DispatchAsync only enqueues, so a caller token that is already cancelled
    /// does not stop the delivery from being queued.
    /// </summary>
    [Fact]
    public async Task DispatchAsync_CallerTokenCancelled_StillQueuesDelivery()
    {
        var queue = CreateQueue();
        var dispatcher = CreateDispatcher(TestSecret, queue: queue);
        await dispatcher.RegisterWebhookAsync(WebhookUrl, typeof(AccountCreatedEvent));
        var domainEvent = CreateEvent("corr-1");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await dispatcher.DispatchAsync(domainEvent, cts.Token);

        Assert.True(queue.Reader.TryRead(out var queued));
        var (registration, queuedEvent) = queued;
        Assert.Equal(WebhookUrl, registration.WebhookUrl);
        Assert.Same(domainEvent, queuedEvent);
    }

    /// <summary>
    /// Verifies that two distinct events sharing a CorrelationId are delivered with their own
    /// EventId as the X-Idempotency-Key, so receivers do not treat them as duplicates.
    /// </summary>
    [Fact]
    public async Task DispatchToWebhookAsync_EventsSharingCorrelationId_GetDistinctIdempotencyKeys()
    {
        var handler = new IdempotencyKeyRecordingHandler();
        using var httpClient = new HttpClient(handler);
        var dispatcher = CreateDispatcher(TestSecret, httpClient);
        var registration = CreateRegistration();
        var first = CreateEvent("corr-shared");
        var second = CreateEvent("corr-shared");

        await InvokeDeliveryAsync(dispatcher, registration, first);
        await InvokeDeliveryAsync(dispatcher, registration, second);

        Assert.Equal(new[] { first.EventId, second.EventId }, handler.IdempotencyKeys);
        Assert.NotEqual(handler.IdempotencyKeys[0], handler.IdempotencyKeys[1]);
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

        var registration = CreateRegistration();
        var domainEvent = CreateEvent("corr-1");

        await InvokeDeliveryAsync(dispatcher, registration, domainEvent);

        return handler.Calls;
    }

    /// <summary>
    /// Runs a single delivery through the internal <c>DispatchToWebhookAsync</c> via reflection and waits for it to finish.
    /// </summary>
    private static async Task InvokeDeliveryAsync(WebhookDispatcher dispatcher, WebhookRegistration registration, DomainEvent domainEvent)
    {
        var method = typeof(WebhookDispatcher).GetMethod(
            "DispatchToWebhookAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("DispatchToWebhookAsync not found.");

        var task = (Task)method.Invoke(dispatcher, new object[] { registration, domainEvent, CancellationToken.None })!;
        await task;
    }

    private static WebhookRegistration CreateRegistration() => new()
    {
        Id = Guid.NewGuid(),
        WebhookUrl = WebhookUrl,
        EventType = typeof(AccountCreatedEvent),
        RegisteredAt = DateTime.UtcNow,
        Active = true
    };

    private static AccountCreatedEvent CreateEvent(string correlationId) =>
        new("acc-1", "ACC-0001", "Holder", "USD", 100m)
        {
            CorrelationId = correlationId
        };

    private static Channel<(WebhookRegistration, DomainEvent)> CreateQueue() =>
        Channel.CreateBounded<(WebhookRegistration, DomainEvent)>(10);

    /// <summary>
    /// Creates a dispatcher configured with the given secret, using a throwaway <see cref="HttpClient"/> and queue when none is supplied.
    /// </summary>
    private static WebhookDispatcher CreateDispatcher(
        string? secret,
        HttpClient? httpClient = null,
        Channel<(WebhookRegistration, DomainEvent)>? queue = null)
    {
        return new WebhookDispatcher(
            httpClient ?? new HttpClient(new CountingHandler(HttpStatusCode.OK)),
            NullLogger<WebhookDispatcher>.Instance,
            Options.Create(new WebhookOptions { Secret = secret }),
            queue ?? CreateQueue());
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
    /// Fake message handler that answers every request with 200 OK and records each X-Idempotency-Key header.
    /// </summary>
    private sealed class IdempotencyKeyRecordingHandler : HttpMessageHandler
    {
        /// <summary>
        /// Gets the X-Idempotency-Key values in the order the requests were received.
        /// </summary>
        public List<string> IdempotencyKeys { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null && request.Content.Headers.TryGetValues("X-Idempotency-Key", out var values))
            {
                IdempotencyKeys.Add(values.Single());
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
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
