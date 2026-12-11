#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Threading.Channels;
using DotNetCqrsEventSourcing.Domain.Events;
using DotNetCqrsEventSourcing.Infrastructure.Health;
using DotNetCqrsEventSourcing.Infrastructure.Integration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DotNetCqrsEventSourcing.Infrastructure.Workers;

/// <summary>
/// Background worker that delivers queued domain events to webhook endpoints.
/// <see cref="WebhookDispatcher"/> enqueues one item per (registration, event) pair; this worker
/// drains the queue with <see cref="MaxConcurrentDeliveries"/> parallel consumers, so a slow endpoint
/// does not hold up the others.
/// </summary>
/// <remarks>
/// Deliveries are bound to the host lifetime, not to the request that produced the event.
/// On <see cref="StopAsync"/> the queue is closed to new items and the consumers keep sending what is
/// already queued until the host's shutdown token expires. Anything still queued at that point,
/// or in flight when it expires, is dropped and logged.
/// </remarks>
public sealed class WebhookDeliveryWorker : BackgroundService, IHealthContributor
{
    /// <summary>
    /// Maximum number of queued deliveries. When the queue is full, <see cref="WebhookDispatcher.DispatchAsync"/> waits for space.
    /// </summary>
    public const int QueueCapacity = 1024;

    /// <summary>
    /// Number of webhook deliveries that run in parallel.
    /// </summary>
    public const int MaxConcurrentDeliveries = 4;

    private const string HealthComponentName = "webhook-delivery";

    private readonly Channel<(WebhookRegistration, DomainEvent)> _queue;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<WebhookDeliveryWorker> _logger;
    private Task? _consumers;

    /// <summary>
    /// Initializes a new instance of the <see cref="WebhookDeliveryWorker"/> class.
    /// </summary>
    /// <param name="queue">The queue that <see cref="WebhookDispatcher"/> writes to.</param>
    /// <param name="scopeFactory">Creates the scope in which the <see cref="WebhookDispatcher"/> used for delivery is resolved.</param>
    /// <param name="logger">The logger used to record delivery activity.</param>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="queue"/>, <paramref name="scopeFactory"/> or <paramref name="logger"/> is <c>null</c>.
    /// </exception>
    public WebhookDeliveryWorker(
        Channel<(WebhookRegistration, DomainEvent)> queue,
        IServiceScopeFactory scopeFactory,
        ILogger<WebhookDeliveryWorker> logger)
    {
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Runs the delivery consumers until the queue is completed and empty, or until <paramref name="stoppingToken"/> is cancelled.
    /// </summary>
    /// <param name="stoppingToken">Cancelled when the shutdown drain deadline expires; aborts in-flight deliveries.</param>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Webhook delivery worker started");

        using var scope = _scopeFactory.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<WebhookDispatcher>();

        _consumers = Task.WhenAll(
            Enumerable.Range(0, MaxConcurrentDeliveries)
                .Select(_ => ConsumeAsync(dispatcher, stoppingToken)));

        await _consumers;

        var dropped = _queue.Reader.Count;
        if (dropped > 0)
        {
            _logger.LogWarning("Webhook delivery worker stopped with {Count} queued deliveries not sent", dropped);
        }

        _logger.LogInformation("Webhook delivery worker stopped");
    }

    /// <summary>
    /// Closes the queue to new deliveries, then waits for the consumers to send what is already queued.
    /// The wait ends when <paramref name="cancellationToken"/> (the host shutdown timeout) expires; the base
    /// implementation then cancels the stopping token, which aborts whatever is still in flight.
    /// </summary>
    /// <param name="cancellationToken">The host shutdown token that bounds the drain.</param>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _queue.Writer.TryComplete();

        var consumers = _consumers;
        if (consumers is not null)
        {
            try
            {
                await consumers.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Drain deadline reached; base.StopAsync below cancels the remaining deliveries.
            }
        }

        await base.StopAsync(cancellationToken);
    }

    /// <summary>
    /// Reports the depth of the delivery queue. The component is degraded while the queue is full,
    /// which means <see cref="WebhookDispatcher.DispatchAsync"/> is waiting for space.
    /// </summary>
    /// <param name="cancellationToken">Token used to cancel the probe.</param>
    /// <returns>A single <c>webhook-delivery</c> component with <c>queue-depth</c> and <c>queue-capacity</c> metrics.</returns>
    public Task<IReadOnlyList<ComponentHealth>> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        var depth = _queue.Reader.Count;
        var state = depth >= QueueCapacity ? HealthState.Degraded : HealthState.Healthy;

        var component = new ComponentHealth(
            HealthComponentName,
            state,
            $"{depth} of {QueueCapacity} webhook deliveries queued",
            new Dictionary<string, long>
            {
                ["queue-depth"] = depth,
                ["queue-capacity"] = QueueCapacity
            });

        return Task.FromResult<IReadOnlyList<ComponentHealth>>([component]);
    }

    private async Task ConsumeAsync(WebhookDispatcher dispatcher, CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var (registration, @event) in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await dispatcher.DispatchToWebhookAsync(registration, @event, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // One bad delivery must not stop the consumer from draining the rest of the queue.
                    _logger.LogError(ex, "Unexpected failure delivering {EventType}", @event.GetType().Name);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown deadline reached; remaining deliveries are dropped and counted in ExecuteAsync.
        }
    }
}
