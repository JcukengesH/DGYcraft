package com.minecrafttunnel.server.transport;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;

/**
 * Incremental MTN stream parser. One call to {@link #feed(byte[])} corresponds
 * to one Custom Payload, but a Custom Payload may carry several MTN messages or
 * only a fragment of one (PROTOCOL.md B.4). This class never assumes
 * "one read == one message": bytes of a partial message stay in an internal
 * buffer until the next Custom Payload completes it.
 *
 * <p>Not thread safe; the session owner serializes access.</p>
 */
public final class StreamParser {

    private final int maxMessageSize;
    private byte[] partial; // holds < 1 incomplete message
    private int partialLen;

    public StreamParser(int maxMessageSize) {
        if (maxMessageSize < TransportCodec.HEADER_SIZE + TransportCodec.AUTH_TAG_SIZE + 1) {
            throw new IllegalArgumentException("maxMessageSize too small: " + maxMessageSize);
        }
        this.maxMessageSize = maxMessageSize;
        this.partial = new byte[maxMessageSize];
    }

    /**
     * Appends received bytes and returns all complete messages decoded so far.
     * Throws a {@link TransportException} with {@code fatalStream} on
     * structural errors; the caller must then {@link #reset()}.
     */
    public List<TransportMessage> feed(byte[] data) {
        List<TransportMessage> out = new ArrayList<>();
        int off = 0;
        boolean progress = true;
        while (progress) {
            progress = false;
            if (partialLen > 0) {
                int need = bytesNeededForPartial(); // throws on structural errors
                if (need == 0) {
                    TransportCodec.DecodeResult r =
                            TransportCodec.decodeOne(partial, 0, partialLen, maxMessageSize);
                    out.add(r.message());
                    partialLen = 0;
                    progress = true;
                    // fall through: may be more messages in data even if off==data.length
                    if (off < data.length) {
                        continue;
                    }
                    break;
                }
                if (off >= data.length) {
                    break; // wait for the next payload chunk
                }
                int take = Math.min(data.length - off, need);
                appendPartial(data, off, take);
                off += take;
                progress = true;
                continue;
            }
            // no pending partial message: decode directly from input
            if (off < data.length) {
                TransportCodec.DecodeResult r =
                        TransportCodec.decodeOne(data, off, data.length - off, maxMessageSize);
                if (r.complete()) {
                    out.add(r.message());
                    off += r.consumed();
                    progress = true;
                } else {
                    appendPartial(data, off, data.length - off);
                    off = data.length;
                }
            }
        }
        return out;
    }

    /**
     * Bytes still missing to complete the buffered partial message;
     * 0 = the message is complete. Validates the buffered header and throws
     * fatal stream errors immediately.
     */
    private int bytesNeededForPartial() {
        if (partialLen < TransportCodec.HEADER_SIZE) {
            return TransportCodec.HEADER_SIZE - partialLen;
        }
        TransportCodec.DecodeResult r =
                TransportCodec.decodeOne(partial, 0, partialLen, maxMessageSize);
        if (r.complete()) {
            return 0;
        }
        long total = TransportCodec.HEADER_SIZE + TransportCodec.readU32(partial, 10);
        return (int) (total - partialLen);
    }

    private void appendPartial(byte[] data, int from, int len) {
        if (partialLen + len > partial.length) {
            reset();
            throw new TransportException(ErrorCode.PAYLOAD_TOO_LARGE,
                    "partial message exceeds max size");
        }
        System.arraycopy(data, from, partial, partialLen, len);
        partialLen += len;
    }

    /** True when a partially received message is waiting for more bytes. */
    public boolean hasPending() {
        return partialLen > 0;
    }

    public int pendingBytes() {
        return partialLen;
    }

    public void reset() {
        partialLen = 0;
        partial = new byte[maxMessageSize];
    }

    // Test helper: current buffered prefix (never larger than a message).
    byte[] pendingSnapshot() {
        return Arrays.copyOf(partial, partialLen);
    }
}
