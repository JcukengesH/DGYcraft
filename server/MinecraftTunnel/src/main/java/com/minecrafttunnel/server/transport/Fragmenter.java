package com.minecrafttunnel.server.transport;

import java.util.ArrayList;
import java.util.List;
import java.util.function.LongSupplier;

/**
 * Splits logical messages into DATA fragments (PROTOCOL.md B.7).
 */
public final class Fragmenter {

    /** One fragment of a logical message. */
    public record Fragment(int messageId, int fragmentIndex, int fragmentCount, byte[] body) {
    }

    private final int maxFragmentBody;

    public Fragmenter(int maxFragmentBody) {
        if (maxFragmentBody <= 0) {
            throw new IllegalArgumentException("maxFragmentBody must be > 0");
        }
        this.maxFragmentBody = maxFragmentBody;
    }

    public List<Fragment> split(int messageId, byte[] data) {
        if (data.length == 0) {
            return List.of(new Fragment(messageId, 0, 1, data));
        }
        int count = (data.length + maxFragmentBody - 1) / maxFragmentBody;
        if (count > Integer.MAX_VALUE) {
            throw new TransportException(ErrorCode.FRAGMENT_ERROR, "too many fragments");
        }
        List<Fragment> out = new ArrayList<>(count);
        for (int i = 0; i < count; i++) {
            int from = i * maxFragmentBody;
            int to = Math.min(from + maxFragmentBody, data.length);
            byte[] body = new byte[to - from];
            System.arraycopy(data, from, body, 0, body.length);
            out.add(new Fragment(messageId, i, count, body));
        }
        return out;
    }

    /** Convenience supplier for auto-incrementing 31-bit message ids. */
    public static LongSupplier idSupplier(int seed) {
        return new LongSupplier() {
            private long value = seed & 0x7FFF_FFFFL;

            @Override
            public long getAsLong() {
                value = (value % 0x7FFF_FFFFL) + 1;
                return value;
            }
        };
    }
}
