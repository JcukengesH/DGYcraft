package com.minecrafttunnel.server.transport;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.List;
import java.util.Map;

/**
 * Reassembles DATA fragment envelopes (PROTOCOL.md B.7) into logical messages.
 * Envelope layout before the Auth Tag:
 * <pre>
 * 0  4  Message ID (uint32, 1..2^31-1)
 * 4  4  Fragment Index (uint32, 0-based)
 * 8  4  Fragment Count (uint32, >= 1)
 * 12 N  Fragment Body
 * </pre>
 *
 * <p>Rejects: zero ids, count=0, index &gt;= count, empty multi-fragment
 * bodies, oversized totals, and more pending messages than the limit.
 * Duplicate fragments are dropped silently. Expired pending messages are
 * removed by {@link #evictExpired(long)}.</p>
 */
public final class FragmentReassembler {

    public static final int ENVELOPE_HEADER = 12;

    private final int maxReassembled;
    private final int maxPendingMessages;
    private final long timeoutMillis;
    private final Map<Integer, Pending> pending = new HashMap<>();

    private static final class Pending {
        final int count;
        final byte[][] parts;
        final long deadline;
        int received;
        int totalBytes;

        Pending(int count, long deadline) {
            this.count = count;
            this.parts = new byte[count][];
            this.deadline = deadline;
        }
    }

    public FragmentReassembler(int maxReassembled, int maxPendingMessages, long timeoutMillis) {
        if (maxReassembled <= 0 || maxPendingMessages <= 0 || timeoutMillis <= 0) {
            throw new IllegalArgumentException("invalid reassembler limits");
        }
        this.maxReassembled = maxReassembled;
        this.maxPendingMessages = maxPendingMessages;
        this.timeoutMillis = timeoutMillis;
    }

    /** Parsed, structurally valid DATA envelope. */
    public record Envelope(int messageId, int fragmentIndex, int fragmentCount, byte[] body) {
    }

    /**
     * Parses and validates the DATA envelope from a payload body
     * (the payload without its Auth Tag).
     */
    public static Envelope parseEnvelope(byte[] payloadBody) {
        if (payloadBody == null || payloadBody.length < ENVELOPE_HEADER) {
            throw new TransportException(ErrorCode.FRAGMENT_ERROR, "DATA envelope too short");
        }
        long id = TransportCodec.readU32(payloadBody, 0);
        long index = TransportCodec.readU32(payloadBody, 4);
        long count = TransportCodec.readU32(payloadBody, 8);
        if (id == 0 || id > 0x7FFF_FFFFL) {
            throw new TransportException(ErrorCode.FRAGMENT_ERROR, "invalid message id " + id);
        }
        if (count == 0 || count > 0x7FFF_FFFFL) {
            throw new TransportException(ErrorCode.FRAGMENT_ERROR, "invalid fragment count " + count);
        }
        if (index >= count) {
            throw new TransportException(ErrorCode.FRAGMENT_ERROR,
                    "fragment index " + index + " >= count " + count);
        }
        if (payloadBody.length == ENVELOPE_HEADER && count > 1) {
            throw new TransportException(ErrorCode.FRAGMENT_ERROR, "empty body in multi-fragment message");
        }
        byte[] body = Arrays.copyOfRange(payloadBody, ENVELOPE_HEADER, payloadBody.length);
        return new Envelope((int) id, (int) index, (int) count, body);
    }

    /**
     * Adds one fragment. Returns the complete logical message when all
     * fragments have arrived, otherwise {@code null}.
     */
    public byte[] add(Envelope frag, long nowMillis) {
        Pending p = pending.get(frag.messageId());
        if (p == null) {
            if (pending.size() >= maxPendingMessages) {
                throw new TransportException(ErrorCode.FRAGMENT_ERROR,
                        "too many pending reassemblies (limit " + maxPendingMessages + ")");
            }
            if (frag.fragmentCount() > maxReassembled) {
                throw new TransportException(ErrorCode.FRAGMENT_ERROR,
                        "fragment count " + frag.fragmentCount() + " exceeds message limit");
            }
            p = new Pending(frag.fragmentCount(), nowMillis + timeoutMillis);
            pending.put(frag.messageId(), p);
        } else if (p.count != frag.fragmentCount()) {
            pending.remove(frag.messageId());
            throw new TransportException(ErrorCode.FRAGMENT_ERROR,
                    "inconsistent fragment count for message " + frag.messageId());
        }

        if (p.parts[frag.fragmentIndex()] != null) {
            return null; // duplicate fragment — drop silently
        }
        if ((long) p.totalBytes + frag.body().length > maxReassembled) {
            pending.remove(frag.messageId());
            throw new TransportException(ErrorCode.FRAGMENT_ERROR,
                    "reassembled message exceeds " + maxReassembled + " bytes");
        }

        p.parts[frag.fragmentIndex()] = frag.body();
        p.received++;
        p.totalBytes += frag.body().length;

        if (p.received < p.count) {
            return null;
        }
        pending.remove(frag.messageId());
        byte[] out = new byte[p.totalBytes];
        int off = 0;
        for (byte[] part : p.parts) {
            System.arraycopy(part, 0, out, off, part.length);
            off += part.length;
        }
        return out;
    }

    /** Drops pending reassemblies with deadline at/older than {@code nowMillis}; returns their ids. */
    public List<Integer> evictExpired(long nowMillis) {
        List<Integer> expired = new ArrayList<>();
        pending.entrySet().removeIf(e -> {
            if (e.getValue().deadline <= nowMillis) {
                expired.add(e.getKey());
                return true;
            }
            return false;
        });
        return expired;
    }

    public void reset() {
        pending.clear();
    }

    public int pendingCount() {
        return pending.size();
    }
}
