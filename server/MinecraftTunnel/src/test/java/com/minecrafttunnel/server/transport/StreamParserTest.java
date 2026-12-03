package com.minecrafttunnel.server.transport;

import static org.junit.jupiter.api.Assertions.*;

import java.io.ByteArrayOutputStream;
import java.util.List;
import java.util.Random;

import org.junit.jupiter.api.Test;

class StreamParserTest {

    private static final int MAX = 16384;

    private static byte[] msg(MessageType type, long seq, int payloadLen) {
        byte[] payload = new byte[payloadLen];
        new Random(seq * 31 + payloadLen).nextBytes(payload);
        return TransportCodec.encode(type, seq, payload, MAX);
    }

    @Test
    void singleMessageInOneFeed() {
        StreamParser parser = new StreamParser(MAX);
        List<TransportMessage> out = parser.feed(msg(MessageType.HELLO, 1, 64));
        assertEquals(1, out.size());
        assertEquals(MessageType.HELLO, out.get(0).type());
        assertFalse(parser.hasPending());
    }

    @Test
    void severalMessagesInOneFeed() {
        StreamParser parser = new StreamParser(MAX);
        byte[] a = msg(MessageType.PING, 1, 40);
        byte[] b = msg(MessageType.PING, 2, 40);
        byte[] c = msg(MessageType.DATA, 3, 100);
        ByteArrayOutputStream all = new ByteArrayOutputStream();
        all.writeBytes(a);
        all.writeBytes(b);
        all.writeBytes(c);

        List<TransportMessage> out = parser.feed(all.toByteArray());
        assertEquals(3, out.size());
        assertEquals(List.of(MessageType.PING, MessageType.PING, MessageType.DATA),
                out.stream().map(TransportMessage::type).toList());
        assertEquals(List.of(1L, 2L, 3L), out.stream().map(TransportMessage::sequence).toList());
        assertFalse(parser.hasPending());
    }

    @Test
    void oneByteAtATimeReassemblesAll() {
        StreamParser parser = new StreamParser(MAX);
        byte[] a = msg(MessageType.HELLO, 1, 64);
        byte[] b = msg(MessageType.DATA, 2, 300);
        ByteArrayOutputStream all = new ByteArrayOutputStream();
        all.writeBytes(a);
        all.writeBytes(b);

        int count = 0;
        for (byte value : all.toByteArray()) {
            count += parser.feed(new byte[] {value}).size();
        }
        assertEquals(2, count);
        assertFalse(parser.hasPending());
    }

    @Test
    void messageSplitAcrossFeeds() {
        StreamParser parser = new StreamParser(MAX);
        byte[] wire = msg(MessageType.DATA, 9, 1000);
        int mid = 7; // split inside the header
        List<TransportMessage> first = parser.feed(java.util.Arrays.copyOfRange(wire, 0, mid));
        assertEquals(0, first.size());
        assertTrue(parser.hasPending());
        assertEquals(7, parser.pendingBytes());

        List<TransportMessage> rest = parser.feed(java.util.Arrays.copyOfRange(wire, mid, wire.length));
        assertEquals(1, rest.size());
        assertEquals(9L, rest.get(0).sequence());
        assertEquals(1000, rest.get(0).payload().length);
    }

    @Test
    void garbagePrefixIsFatal() {
        StreamParser parser = new StreamParser(MAX);
        TransportException e = assertThrows(TransportException.class,
                () -> parser.feed(new byte[] {1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15}));
        assertEquals(ErrorCode.INVALID_FORMAT, e.errorCode());
        assertTrue(e.fatalStream());
    }

    @Test
    void truncatedTrailingStaysPendingUntilCompleted() {
        StreamParser parser = new StreamParser(MAX);
        byte[] a = msg(MessageType.PING, 1, 40);
        byte[] b = msg(MessageType.PING, 2, 40);
        byte[] partial = new byte[a.length + 20];
        System.arraycopy(a, 0, partial, 0, a.length);
        System.arraycopy(b, 0, partial, a.length, 20);

        List<TransportMessage> out = parser.feed(partial);
        assertEquals(1, out.size());
        assertTrue(parser.hasPending());

        out = parser.feed(java.util.Arrays.copyOfRange(b, 20, b.length));
        assertEquals(1, out.size());
        assertEquals(2L, out.get(0).sequence());
        assertFalse(parser.hasPending());
    }

    @Test
    void resetDropsPendingBytes() {
        StreamParser parser = new StreamParser(MAX);
        byte[] wire = msg(MessageType.PING, 1, 100);
        parser.feed(java.util.Arrays.copyOfRange(wire, 0, 10));
        assertTrue(parser.hasPending());
        parser.reset();
        assertFalse(parser.hasPending());
        assertEquals(0, parser.pendingBytes());
    }

    @Test
    void zeroLengthPayloadMessageDecodes() {
        StreamParser parser = new StreamParser(MAX);
        byte[] wire = TransportCodec.encode(MessageType.DISCONNECT, 5, new byte[0], MAX);
        List<TransportMessage> out = parser.feed(wire);
        assertEquals(1, out.size());
        assertEquals(0, out.get(0).payload().length);
    }
}
