# IdempotencyMiddleware

The `IdempotencyMiddleware` component provides idempotency key handling for ASP.NET Core applications within the `dotnet-cqrs-eventsourcing` project. It ensures that mutation operations (POST, PUT, DELETE, PATCH) can be safely retried without causing duplicate side effects by tracking idempotency keys and returning cached responses for repeated requests with the same key.

## Architecture

The idempotency system consists of three main components:

1. **`IIdempotencyKeyHandler`** - Interface defining the contract for storing and retrieving idempotency results
2. **`InMemoryIdempotencyKeyHandler`** - Default in-memory implementation with automatic cleanup of expired entries
3. **`IdempotencyMiddleware`** - ASP.NET Core middleware that intercepts requests, checks for idempotency keys, and manages response caching

## API

### Interfaces

#### `IIdempotencyKeyHandler`

Defines the contract for idempotency key storage and retrieval.

##### `Task<IdempotencyResult?> GetPreviousResultAsync(string idempotencyKey, CancellationToken cancellationToken = default)`

Checks if an idempotency key has been processed before.

*   **Parameters**:
    *   `idempotencyKey`: The unique key identifying the operation (typically from the `Idempotency-Key` header)
    *   `cancellationToken`: Token to cancel the operation
*   **Return Value**: The previous `IdempotencyResult` if found and not expired; `null` otherwise
*   **Exceptions**: Throws `ArgumentException` if `idempotencyKey` is null or whitespace

##### `Task RecordResultAsync(string idempotencyKey, IdempotencyResult result, CancellationToken cancellationToken = default)`

Records that an idempotency key has been processed with the given result.

*   **Parameters**:
    *   `idempotencyKey`: The unique key identifying the operation
    *   `result`: The result to store (status code, response body, timestamp)
    *   `cancellationToken`: Token to cancel the operation
*   **Exceptions**: Throws `ArgumentException` if `idempotencyKey` is null or whitespace; throws `ArgumentNullException` if `result` is null

##### `Task ClearAsync(CancellationToken cancellationToken = default)`

Clears all stored idempotency keys (primarily useful in tests).

*   **Parameters**:
    *   `cancellationToken`: Token to cancel the operation

### Classes

#### `InMemoryIdempotencyKeyHandler : IIdempotencyKeyHandler`

Default in-memory implementation using `ConcurrentDictionary` for thread-safe storage.

##### Constructor

```csharp
public InMemoryIdempotencyKeyHandler(
    ILogger<InMemoryIdempotencyKeyHandler> logger,
    TimeSpan? retentionPeriod = null)
```

*   **Parameters**:
    *   `logger`: Logger for recording idempotency operations
    *   `retentionPeriod`: How long to retain idempotency keys before expiration (default: 24 hours)
*   **Behavior**: Starts a background timer that cleans up expired entries every 6 hours

##### Configuration Constants

*   `DefaultRetentionHours = 24` - Default time-to-live for idempotency keys
*   `CleanupIntervalHours = 6` - How often the cleanup timer runs

#### `IdempotencyResult`

Represents the result of a previously-executed idempotent operation.

##### Properties

*   `public int StatusCode { get; set; }` - HTTP status code that the original operation returned
*   `public string ResponseBody { get; set; }` - Response body (serialized as JSON)
*   `public DateTime RecordedAt { get; set; }` - When this result was originally recorded

#### `IdempotencyMiddleware`

ASP.NET Core middleware that handles idempotency key checking and response caching.

##### Constructor

```csharp
public IdempotencyMiddleware(
    RequestDelegate next,
    IIdempotencyKeyHandler idempotencyHandler,
    ILogger<IdempotencyMiddleware> logger)
```

*   **Parameters**:
    *   `next`: The next middleware in the pipeline
    *   `idempotencyHandler`: The handler for storing/retrieving idempotency results
    *   `logger`: Logger for recording middleware activity

##### `public async Task InvokeAsync(HttpContext context)`

The primary entry point executed by the ASP.NET Core pipeline for each incoming request.

*   **Behavior**:
    1. Only applies to mutation operations (POST, PUT, DELETE, PATCH) - GET and other safe methods pass through
    2. Checks for `Idempotency-Key` header - if missing, passes through to next middleware
    3. If key exists, checks handler for previous result:
       - If found and not expired: returns cached response (status code + body) immediately
       - If not found: captures response stream, executes next middleware, stores result, then returns response
*   **Parameters**:
    *   `context`: The `HttpContext` for the current request
*   **Return Value**: A `Task` representing the asynchronous operation

##### `private static bool IsMutationOperation(string method)`

Determines if an HTTP method is a mutation operation that should be subject to idempotency checks.

*   **Returns**: `true` for POST, PUT, DELETE, PATCH; `false` otherwise

### Extension Methods

#### `IdempotencyExtensions`

##### `public static IApplicationBuilder UseIdempotency(this IApplicationBuilder builder)`

Registers the `IdempotencyMiddleware` in the application pipeline.

*   **Parameters**:
    *   `builder`: The `IApplicationBuilder` instance to configure
*   **Return Value**: The same `IApplicationBuilder` instance for fluent chaining
*   **Exceptions**: Throws `ArgumentNullException` if `builder` is null

##### `public static IServiceCollection AddIdempotency(this IServiceCollection services)`

Registers idempotency services in the dependency injection container.

*   **Parameters**:
    *   `services`: The `IServiceCollection` to configure
*   **Return Value**: The same `IServiceCollection` instance for fluent chaining
*   **Registrations**: Adds `InMemoryIdempotencyKeyHandler` as singleton implementation of `IIdempotencyKeyHandler`
*   **Exceptions**: Throws `ArgumentNullException` if `services` is null

## Usage

### Example 1: Basic Registration (Recommended)

Register idempotency services and middleware through the infrastructure configuration:

```csharp
// Program.cs
var builder = WebApplication.CreateBuilder(args);

// Add all infrastructure services including idempotency
builder.Services.AddInfrastructure(builder.Configuration);

var app = builder.Build();

// Use infrastructure middleware (includes idempotency)
app.UseInfrastructure();

app.MapControllers();
app.Run();
```

The `AddInfrastructure` and `UseInfrastructure` extension methods in `InfrastructureConfiguration.cs` automatically register and configure idempotency with sensible defaults.

### Example 2: Manual Registration

If you need more control, register services and middleware manually:

```csharp
// Program.cs
var builder = WebApplication.CreateBuilder(args);

// Register idempotency services
builder.Services.AddIdempotency();

// Or with custom retention period
builder.Services.AddSingleton<IIdempotencyKeyHandler>(sp =>
    new InMemoryIdempotencyKeyHandler(
        sp.GetRequiredService<ILogger<InMemoryIdempotencyKeyHandler>>(),
        TimeSpan.FromHours(48))); // 48-hour retention

var app = builder.Build();

// Add middleware to pipeline (order matters - after routing, before controllers)
app.UseRouting();
app.UseIdempotency();
app.MapControllers();

app.Run();
```

### Example 3: Client Usage

Clients include the `Idempotency-Key` header with mutation requests:

```bash
# First request - creates account
curl -X POST https://api.example.com/api/accounts \
  -H "Content-Type: application/json" \
  -H "Idempotency-Key: unique-key-123" \
  -d '{"ownerName": "John Doe", "initialBalance": 1000, "currency": "USD"}'

# Retry with same key - returns cached response (no duplicate account created)
curl -X POST https://api.example.com/api/accounts \
  -H "Content-Type: application/json" \
  -H "Idempotency-Key: unique-key-123" \
  -d '{"ownerName": "John Doe", "initialBalance": 1000, "currency": "USD"}'
```

### Example 4: Controller Integration

Controllers accept the idempotency key as an optional header parameter:

```csharp
[HttpPost("{id}/deposit")]
public async Task<IActionResult> Deposit(
    [FromRoute] string id,
    [FromBody] TransactionRequest request,
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    CancellationToken cancellationToken)
{
    var result = await _accountService.DepositAsync(id, request.Amount, idempotencyKey, cancellationToken);
    return Response(result);
}
```

The service layer uses the key for domain-level idempotency (e.g., preventing duplicate deposits), while the middleware handles HTTP-level response caching.

## Notes

*   **Thread Safety**: `InMemoryIdempotencyKeyHandler` uses `ConcurrentDictionary` for thread-safe storage. The cleanup timer runs on a background thread and safely removes expired entries.
*   **State Persistence**: The default implementation stores state in memory. Restarting the application will clear all idempotency keys. For production systems requiring persistence across restarts, implement a custom `IIdempotencyKeyHandler` backed by a database or Redis.
*   **Retention and Cleanup**: Keys expire after the configured retention period (default 24 hours). A background timer runs every 6 hours to remove expired entries and prevent unbounded memory growth.
*   **Mutation Operations Only**: The middleware only applies idempotency checks to POST, PUT, DELETE, and PATCH requests. GET, HEAD, OPTIONS, and other safe methods pass through without idempotency checks.
*   **Missing Header Behavior**: Requests without an `Idempotency-Key` header are processed normally without idempotency protection. This allows clients to opt-in to idempotency on a per-request basis.
*   **Response Caching**: When a cached result is returned, the middleware writes the stored response body directly to the response stream with the original status code. The response is not re-processed by downstream middleware.
*   **Header Name**: The middleware looks for the `Idempotency-Key` header (case-insensitive). This follows the emerging industry standard for idempotency keys.
*   **Integration with WebhookDispatcher**: The `WebhookDispatcher` also uses idempotency keys (via `CorrelationId`) when dispatching events to external webhooks, ensuring at-least-once delivery with deduplication on the receiver side.