package com.minecrafttunnel.server.session;

import static org.junit.jupiter.api.Assertions.*;

import org.junit.jupiter.api.Test;

class TokenBucketTest {

    @Test
    void burstAllowedThenBlocked() {
        TokenBucket b = new TokenBucket(5, 10, 0);
        for (int i = 0; i < 5; i++) {
            assertTrue(b.tryConsume(0), "token " + i);
        }
        assertFalse(b.tryConsume(0));
    }

    @Test
    void refillOverTime() {
        TokenBucket b = new TokenBucket(2, 2, 0);
        assertTrue(b.tryConsume(0));
        assertTrue(b.tryConsume(0));
        assertFalse(b.tryConsume(0));
        // 0.5 s at 2/s -> 1 token
        assertTrue(b.tryConsume(500_000_000L));
        assertFalse(b.tryConsume(500_000_000L));
    }

    @Test
    void neverExceedsCapacity() {
        TokenBucket b = new TokenBucket(3, 1000, 0);
        // 100 seconds worth of refill, capped at capacity 3
        int allowed = 0;
        for (int i = 0; i < 10; i++) {
            if (b.tryConsume(100_000_000_000L)) {
                allowed++;
            }
        }
        assertEquals(3, allowed);
    }
}
