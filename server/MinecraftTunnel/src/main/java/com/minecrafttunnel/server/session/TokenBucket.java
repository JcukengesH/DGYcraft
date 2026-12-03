package com.minecrafttunnel.server.session;

/**
 * Simple token bucket used for per-player message rate limiting
 * (PROTOCOL.md B.9). Monotonic time source in nanoseconds.
 */
public final class TokenBucket {

    private final long capacity;
    private final double refillPerSecond;
    private double tokens;
    private long lastRefillNanos;

    public TokenBucket(long capacity, double refillPerSecond, long nowNanos) {
        this.capacity = Math.max(1, capacity);
        this.refillPerSecond = Math.max(0.001, refillPerSecond);
        this.tokens = this.capacity;
        this.lastRefillNanos = nowNanos;
    }

    /** Refills and tries to consume one token. */
    public boolean tryConsume(long nowNanos) {
        refill(nowNanos);
        if (tokens >= 1.0) {
            tokens -= 1.0;
            return true;
        }
        return false;
    }

    private void refill(long nowNanos) {
        if (nowNanos <= lastRefillNanos) {
            return;
        }
        double deltaSeconds = (nowNanos - lastRefillNanos) / 1_000_000_000.0;
        tokens = Math.min(capacity, tokens + deltaSeconds * refillPerSecond);
        lastRefillNanos = nowNanos;
    }

    public double available() {
        return tokens;
    }
}
