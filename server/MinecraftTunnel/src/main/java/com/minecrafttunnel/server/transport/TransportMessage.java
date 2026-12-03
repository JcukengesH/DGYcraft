package com.minecrafttunnel.server.transport;

import java.util.Arrays;
import java.util.Objects;

/**
 * One decoded MTN message: header fields plus payload (payload includes the
 * trailing Auth Tag, see PROTOCOL.md B.1/B.6).
 */
public final class TransportMessage {

    private final MessageType type;
    private final long sequence; // unsigned 32-bit value stored in a long
    private final byte[] payload;
    private final byte[] header; // exact 14 header bytes as decoded (needed for HMAC)

    public TransportMessage(MessageType type, long sequence, byte[] payload, byte[] header) {
        this.type = Objects.requireNonNull(type);
        this.sequence = sequence;
        this.payload = Objects.requireNonNull(payload).clone();
        this.header = Objects.requireNonNull(header).clone();
    }

    public MessageType type() {
        return type;
    }

    public long sequence() {
        return sequence;
    }

    public byte[] payload() {
        return payload.clone();
    }

    public byte[] header() {
        return header.clone();
    }

    /** Payload without the trailing 32-byte Auth Tag; null if too short. */
    public byte[] payloadBody() {
        if (payload.length < TransportCodec.AUTH_TAG_SIZE) {
            return null;
        }
        return Arrays.copyOfRange(payload, 0, payload.length - TransportCodec.AUTH_TAG_SIZE);
    }

    /** Trailing Auth Tag; null if payload is too short to contain it. */
    public byte[] authTag() {
        if (payload.length < TransportCodec.AUTH_TAG_SIZE) {
            return null;
        }
        return Arrays.copyOfRange(payload, payload.length - TransportCodec.AUTH_TAG_SIZE, payload.length);
    }

    @Override
    public String toString() {
        return "MTN{" + type + " seq=" + sequence + " len=" + payload.length + "}";
    }
}
