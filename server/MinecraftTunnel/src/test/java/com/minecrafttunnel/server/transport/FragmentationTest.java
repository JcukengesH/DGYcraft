package com.minecrafttunnel.server.transport;

import static org.junit.jupiter.api.Assertions.*;

import java.util.List;
import java.util.Random;

import org.junit.jupiter.api.Test;

class FragmentationTest {

    private static byte[] randomData(int len, long seed) {
        byte[] d = new byte[len];
        new Random(seed).nextBytes(d);
        return d;
    }

    @Test
    void roundTripMultiFragment() {
        Fragmenter fragmenter = new Fragmenter(8192);
        byte[] data = randomData(10 * 1024, 42);
        List<Fragmenter.Fragment> frags = fragmenter.split(777, data);
        assertEquals(2, frags.size());

        FragmentReassembler asm = new FragmentReassembler(1 << 20, 16, 30_000);
        byte[] out = null;
        for (Fragmenter.Fragment f : frags) {
            out = asm.add(FragmentReassembler.parseEnvelope(envelope(f)), System.currentTimeMillis());
        }
        assertNotNull(out);
        assertArrayEquals(data, out);
        assertEquals(0, asm.pendingCount());
    }

    @Test
    void outOfOrderAndDuplicates() {
        Fragmenter fragmenter = new Fragmenter(100);
        byte[] data = randomData(350, 7);
        List<Fragmenter.Fragment> frags = fragmenter.split(5, data);
        assertEquals(4, frags.size());

        FragmentReassembler asm = new FragmentReassembler(1 << 20, 16, 30_000);
        assertNull(asm.add(parse(frags.get(3)), 1000));
        assertNull(asm.add(parse(frags.get(3)), 1001)); // duplicate
        assertNull(asm.add(parse(frags.get(1)), 1002));
        assertNull(asm.add(parse(frags.get(0)), 1003));
        byte[] out = asm.add(parse(frags.get(2)), 1004);
        assertArrayEquals(data, out);
    }

    @Test
    void singleEmptyFragmentAllowed() {
        FragmentReassembler asm = new FragmentReassembler(1 << 20, 16, 30_000);
        byte[] out = asm.add(new FragmentReassembler.Envelope(1, 0, 1, new byte[0]), 100);
        assertNotNull(out);
        assertEquals(0, out.length);
    }

    @Test
    void emptyBodyInMultiFragmentRejected() {
        assertThrows(TransportException.class,
                () -> FragmentReassembler.parseEnvelope(
                        envelope(new Fragmenter.Fragment(1, 0, 2, new byte[0]))));
    }

    @Test
    void invalidEnvelopeFieldsRejected() {
        assertThrows(TransportException.class,
                () -> FragmentReassembler.parseEnvelope(envelope(new Fragmenter.Fragment(0, 0, 1, new byte[] {1}))));
        assertThrows(TransportException.class,
                () -> FragmentReassembler.parseEnvelope(envelope(new Fragmenter.Fragment(1, 5, 3, new byte[] {1}))));
        byte[] bad = new byte[] {0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 9};
        bad[11] = 0; // count = 0
        TransportException e = assertThrows(TransportException.class,
                () -> FragmentReassembler.parseEnvelope(bad));
        assertEquals(ErrorCode.FRAGMENT_ERROR, e.errorCode());
    }

    @Test
    void inconsistentCountDropsPending() {
        FragmentReassembler asm = new FragmentReassembler(1 << 20, 16, 30_000);
        assertNull(asm.add(new FragmentReassembler.Envelope(3, 0, 3, new byte[] {1}), 100));
        TransportException e = assertThrows(TransportException.class,
                () -> asm.add(new FragmentReassembler.Envelope(3, 1, 4, new byte[] {2}), 200));
        assertEquals(ErrorCode.FRAGMENT_ERROR, e.errorCode());
        assertEquals(0, asm.pendingCount());
    }

    @Test
    void totalSizeLimitEnforced() {
        FragmentReassembler asm = new FragmentReassembler(100, 16, 30_000);
        assertNull(asm.add(new FragmentReassembler.Envelope(9, 0, 5, new byte[60]), 100));
        TransportException e = assertThrows(TransportException.class,
                () -> asm.add(new FragmentReassembler.Envelope(9, 1, 5, new byte[60]), 200));
        assertEquals(ErrorCode.FRAGMENT_ERROR, e.errorCode());
    }

    @Test
    void pendingLimitEnforced() {
        FragmentReassembler asm = new FragmentReassembler(1 << 20, 3, 30_000);
        for (int id = 1; id <= 3; id++) {
            assertNull(asm.add(new FragmentReassembler.Envelope(id, 0, 4, new byte[]{1}), 100));
        }
        assertThrows(TransportException.class,
                () -> asm.add(new FragmentReassembler.Envelope(4, 0, 4, new byte[]{1}), 100));
    }

    @Test
    void expirationEvictsPending() {
        FragmentReassembler asm = new FragmentReassembler(1 << 20, 16, 1000);
        asm.add(new FragmentReassembler.Envelope(1, 0, 2, new byte[] {1}), 100);
        asm.add(new FragmentReassembler.Envelope(2, 0, 2, new byte[] {1}), 500);
        List<Integer> expired = asm.evictExpired(1200);
        assertEquals(List.of(1), expired);
        assertEquals(1, asm.pendingCount());
    }

    @Test
    void fragmenterBoundaries() {
        Fragmenter f = new Fragmenter(10);
        assertEquals(1, f.split(1, new byte[0]).size());
        assertEquals(1, f.split(1, new byte[10]).size());
        assertEquals(2, f.split(1, new byte[11]).size());
        assertEquals(3, f.split(1, randomData(21, 3)).size());
        byte[] data = randomData(21, 4);
        List<Fragmenter.Fragment> frags = f.split(1, data);
        byte[] rejoined = new byte[data.length];
        int off = 0;
        for (Fragmenter.Fragment fr : frags) {
            System.arraycopy(fr.body(), 0, rejoined, off, fr.body().length);
            off += fr.body().length;
        }
        assertArrayEquals(data, rejoined);
    }

    private static FragmentReassembler.Envelope parse(Fragmenter.Fragment f) {
        return FragmentReassembler.parseEnvelope(envelope(f));
    }

    private static byte[] envelope(Fragmenter.Fragment f) {
        byte[] out = new byte[12 + f.body().length];
        TransportCodec.putU32Into(out, 0, Integer.toUnsignedLong(f.messageId()));
        TransportCodec.putU32Into(out, 4, Integer.toUnsignedLong(f.fragmentIndex()));
        TransportCodec.putU32Into(out, 8, Integer.toUnsignedLong(f.fragmentCount()));
        System.arraycopy(f.body(), 0, out, 12, f.body().length);
        return out;
    }
}
