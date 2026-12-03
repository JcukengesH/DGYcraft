package com.minecrafttunnel.server.transport;

import static org.junit.jupiter.api.Assertions.*;

import java.io.ByteArrayOutputStream;
import java.util.List;

import org.junit.jupiter.api.Test;

class TransportCodecTest {

    private static final int MAX = 16384;

    private static byte[] helloLikePayload() {
        byte[] p = new byte[64];
        for (int i = 0; i < p.length; i++) {
            p[i] = (byte) i;
        }
        return p;
    }

    @Test
    void roundTripAllFields() {
        byte[] payload = helloLikePayload();
        byte[] wire = TransportCodec.encode(MessageType.HELLO, 0x01020304L, payload, MAX);
        List<TransportMessage> out = TransportCodec.decodeStream(wire, MAX);
        assertEquals(1, out.size());
        TransportMessage m = out.get(0);
        assertEquals(MessageType.HELLO, m.type());
        assertEquals(0x01020304L, m.sequence());
        assertArrayEquals(payload, m.payload());
        // header fields must match big-endian layout from PROTOCOL.md B.1
        byte[] h = m.header();
        assertArrayEquals(new byte[] {'M', 'T', 'N', 'P'}, new byte[] {h[0], h[1], h[2], h[3]});
        assertEquals(1, h[4]);
        assertEquals(MessageType.HELLO.code(), h[5]);
        assertEquals(0x01020304L, TransportCodec.readU32(h, 6));
        assertEquals(64, TransportCodec.readU32(h, 10));
    }

    @Test
    void maxSequenceRoundTrip() {
        byte[] wire = TransportCodec.encode(MessageType.DATA, 0xFFFF_FFFFL, new byte[32], MAX);
        TransportMessage m = TransportCodec.decodeStream(wire, MAX).get(0);
        assertEquals(0xFFFF_FFFFL, m.sequence());
    }

    @Test
    void badMagicRejected() {
        byte[] wire = TransportCodec.encode(MessageType.HELLO, 1, helloLikePayload(), MAX);
        wire[1] = 'X';
        TransportException e = assertThrows(TransportException.class,
                () -> TransportCodec.decodeOne(wire, 0, wire.length, MAX));
        assertEquals(ErrorCode.INVALID_FORMAT, e.errorCode());
        assertTrue(e.fatalStream());
    }

    @Test
    void badVersionRejected() {
        byte[] wire = TransportCodec.encode(MessageType.HELLO, 1, helloLikePayload(), MAX);
        wire[4] = 2;
        TransportException e = assertThrows(TransportException.class,
                () -> TransportCodec.decodeOne(wire, 0, wire.length, MAX));
        assertEquals(ErrorCode.PROTOCOL_VERSION, e.errorCode());
    }

    @Test
    void unknownTypeRejected() {
        ByteArrayOutputStream b = new ByteArrayOutputStream();
        b.write(TransportCodec.MAGIC, 0, 4);
        b.write(1);
        b.write(0x42); // bogus type
        TransportCodec.putU32(b, 1);
        TransportCodec.putU32(b, 0);
        TransportException e = assertThrows(TransportException.class,
                () -> TransportCodec.decodeOne(b.toByteArray(), 0, b.size(), MAX));
        assertEquals(ErrorCode.UNKNOWN_TYPE, e.errorCode());
    }

    @Test
    void declaredLengthOverLimitRejected() {
        byte[] wire = TransportCodec.encode(MessageType.PING, 1, new byte[32], MAX);
        // forge payload length = 99999
        TransportCodec.putU32Into(wire, 10, 99999);
        TransportException e = assertThrows(TransportException.class,
                () -> TransportCodec.decodeOne(wire, 0, wire.length, MAX));
        assertEquals(ErrorCode.PAYLOAD_TOO_LARGE, e.errorCode());
    }

    @Test
    void truncatedMessageReportsIncomplete() {
        byte[] wire = TransportCodec.encode(MessageType.DATA, 7, new byte[100], MAX);
        byte[] cut = new byte[wire.length - 5];
        System.arraycopy(wire, 0, cut, 0, cut.length);
        assertFalse(TransportCodec.decodeOne(cut, 0, cut.length, MAX).complete());
    }

    @Test
    void headerShorterThan14BytesIsIncomplete() {
        assertFalse(TransportCodec.decodeOne(new byte[] {'M', 'T', 'N', 'P', 1}, 0, 5, MAX).complete());
    }

    @Test
    void encodeRejectsOversizePayload() {
        assertThrows(TransportException.class,
                () -> TransportCodec.encode(MessageType.DATA, 1, new byte[MAX], MAX));
    }

    @Test
    void payloadBodyAndTagSplit() {
        byte[] body = new byte[] {1, 2, 3};
        byte[] tag = new byte[TransportCodec.AUTH_TAG_SIZE];
        byte[] payload = new byte[35];
        System.arraycopy(body, 0, payload, 0, 3);
        System.arraycopy(tag, 0, payload, 3, 32);
        byte[] wire = TransportCodec.encode(MessageType.PING, 1, payload, MAX);
        TransportMessage m = TransportCodec.decodeStream(wire, MAX).get(0);
        assertArrayEquals(body, m.payloadBody());
        assertEquals(TransportCodec.AUTH_TAG_SIZE, m.authTag().length);
    }
}
