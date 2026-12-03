package com.minecrafttunnel.server.transport;

import java.io.ByteArrayOutputStream;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.List;

/**
 * MTN wire codec. Header layout (PROTOCOL.md B.1), all integers Big Endian:
 *
 * <pre>
 * 0  4  Magic "MTNP"
 * 4  1  Protocol Version = 0x01
 * 5  1  Message Type
 * 6  4  Sequence ID (uint32)
 * 10 4  Payload Length (uint32)
 * 14 N  Payload (incl. 32-byte Auth Tag, B.6)
 * </pre>
 */
public final class TransportCodec {

    public static final int HEADER_SIZE = 14;
    public static final int AUTH_TAG_SIZE = 32;
    public static final byte[] MAGIC = new byte[] {0x4D, 0x54, 0x4E, 0x50}; // "MTNP"
    public static final int PROTOCOL_VERSION = 0x01;

    private TransportCodec() {
    }

    /** Writes a uint32 Big Endian. */
    public static void putU32(ByteArrayOutputStream out, long value) {
        if (value < 0 || value > 0xFFFF_FFFFL) {
            throw new IllegalArgumentException("value out of uint32 range: " + value);
        }
        out.write((int) ((value >> 24) & 0xFF));
        out.write((int) ((value >> 16) & 0xFF));
        out.write((int) ((value >> 8) & 0xFF));
        out.write((int) (value & 0xFF));
    }

    public static byte[] header(MessageType type, long sequence, int payloadLength) {
        ByteArrayOutputStream h = new ByteArrayOutputStream(HEADER_SIZE);
        h.write(MAGIC, 0, MAGIC.length);
        h.write(PROTOCOL_VERSION);
        h.write(type.code());
        putU32(h, sequence);
        putU32(h, payloadLength);
        return h.toByteArray();
    }

    /**
     * Serializes a message. {@code payload} is passed as-is (it must already
     * contain the Auth Tag where required by the session state).
     */
    public static byte[] encode(MessageType type, long sequence, byte[] payload, int maxMessageSize) {
        if (payload.length > maxMessageSize - HEADER_SIZE) {
            throw new TransportException(ErrorCode.PAYLOAD_TOO_LARGE,
                    "payload " + payload.length + " exceeds limit");
        }
        byte[] header = header(type, sequence, payload.length);
        byte[] out = new byte[header.length + payload.length];
        System.arraycopy(header, 0, out, 0, header.length);
        System.arraycopy(payload, 0, out, header.length, payload.length);
        return out;
    }

    /**
     * Reads a uint32 Big Endian at {@code off}.
     */
    public static long readU32(byte[] buf, int off) {
        return ((buf[off] & 0xFFL) << 24)
                | ((buf[off + 1] & 0xFFL) << 16)
                | ((buf[off + 2] & 0xFFL) << 8)
                | (buf[off + 3] & 0xFFL);
    }

    /**
     * Writes a uint32 Big Endian into an existing array (test/tool helper).
     */
    public static void putU32Into(byte[] buf, int off, long value) {
        if (value < 0 || value > 0xFFFF_FFFFL) {
            throw new IllegalArgumentException("value out of uint32 range: " + value);
        }
        buf[off] = (byte) ((value >> 24) & 0xFF);
        buf[off + 1] = (byte) ((value >> 16) & 0xFF);
        buf[off + 2] = (byte) ((value >> 8) & 0xFF);
        buf[off + 3] = (byte) (value & 0xFF);
    }

    /**
     * Result of an attempt to decode one message from a byte region.
     *
     * @param complete true if a full message was decoded
     * @param message  decoded message, or null when incomplete
     * @param consumed bytes taken from the input (only meaningful when complete)
     */
    public record DecodeResult(boolean complete, TransportMessage message, int consumed) {
        static final DecodeResult INCOMPLETE = new DecodeResult(false, null, 0);
    }

    /**
     * Decodes exactly one message from {@code buf[offset, offset+length)}.
     * Returns {@link DecodeResult#INCOMPLETE} when more bytes are needed —
     * the caller must not consume anything in that case.
     *
     * @throws TransportException with {@code fatalStream} for structural errors
     */
    public static DecodeResult decodeOne(byte[] buf, int offset, int length, int maxMessageSize) {
        if (length < HEADER_SIZE) {
            return DecodeResult.INCOMPLETE;
        }
        for (int i = 0; i < MAGIC.length; i++) {
            if (buf[offset + i] != MAGIC[i]) {
                throw new TransportException(ErrorCode.INVALID_FORMAT,
                        "bad magic at offset " + offset);
            }
        }
        int version = buf[offset + 4] & 0xFF;
        if (version != PROTOCOL_VERSION) {
            throw new TransportException(ErrorCode.PROTOCOL_VERSION,
                    "unsupported protocol version " + version);
        }
        int typeCode = buf[offset + 5] & 0xFF;
        MessageType type;
        try {
            type = MessageType.fromCode(typeCode);
        } catch (TransportException e) {
            throw new TransportException(ErrorCode.UNKNOWN_TYPE,
                    "unknown message type 0x" + Integer.toHexString(typeCode));
        }
        long sequence = readU32(buf, offset + 6);
        long payloadLen = readU32(buf, offset + 10);
        if (payloadLen > maxMessageSize - HEADER_SIZE) {
            throw new TransportException(ErrorCode.PAYLOAD_TOO_LARGE,
                    "declared payload length " + payloadLen + " exceeds limit");
        }
        if (payloadLen > Integer.MAX_VALUE) {
            throw new TransportException(ErrorCode.PAYLOAD_TOO_LARGE,
                    "declared payload length " + payloadLen + " absurd");
        }
        int pl = (int) payloadLen;
        if (length < HEADER_SIZE + pl) {
            return DecodeResult.INCOMPLETE;
        }
        byte[] header = new byte[HEADER_SIZE];
        System.arraycopy(buf, offset, header, 0, HEADER_SIZE);
        byte[] payload = new byte[pl];
        System.arraycopy(buf, offset + HEADER_SIZE, payload, 0, pl);
        return new DecodeResult(true, new TransportMessage(type, sequence, payload, header), HEADER_SIZE + pl);
    }

    /** Convenience: encode a message and return it as an MTN byte stream blob. */
    public static byte[] encodeToStream(MessageType type, long sequence, byte[] payload, int maxMessageSize) {
        return encode(type, sequence, payload, maxMessageSize);
    }

    /**
     * Stateless helper for tests: decodes every message in a stream region,
     * demonstrating multi-message payloads (PROTOCOL.md B.4).
     */
    public static List<TransportMessage> decodeStream(byte[] buf, int maxMessageSize) {
        List<TransportMessage> out = new ArrayList<>();
        int off = 0;
        while (off < buf.length) {
            DecodeResult r = decodeOne(buf, off, buf.length - off, maxMessageSize);
            if (!r.complete()) {
                throw new TransportException(ErrorCode.INVALID_FORMAT,
                        "truncated trailing message at offset " + off);
            }
            out.add(r.message());
            off += r.consumed();
        }
        return out;
    }

    /** UTF-8 encode used for error text payloads. */
    public static byte[] utf8(String s) {
        return s.getBytes(StandardCharsets.UTF_8);
    }
}
