# Rate Limiting Middleware Documentation

## Overview

The `RateLimitingMiddleware` is a token bucket rate limiting middleware that enforces per-IP request quotas. It allows burst traffic while maintaining average throughput limits. When the rate limit is exceeded, it returns a 429 Too Many Requests response with a Retry-After header.

## Behavior

### Token Bucket Algorithm

The middleware uses the token bucket algorithm to manage request rates:

1. Each client IP address is assigned a token bucket.
2. Tokens are refilled at a constant rate (based on the configured `TokensPerMinute`).
3. Each request consumes one token.
4. If a request arrives when the bucket is empty, the request is rejected with a 429 status code.

### Automatic Cleanup

The middleware periodically cleans up expired token buckets to prevent memory leaks. Buckets are considered expired if they haven't been accessed for more than one hour.

## Configuration

The `RateLimitOptions` class is used to configure the rate limiting behavior:

