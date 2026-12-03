package com.minecrafttunnel.server.handler;

import static org.junit.jupiter.api.Assertions.*;

import java.io.ByteArrayOutputStream;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.UUID;

import org.junit.jupiter.api.BeforeEach;
import org.junit.jupiter.api.Test;

import com.minecrafttunnel.server.config.PluginConfig;
import com.minecrafttunnel.server.crypto.TransportCrypto;
import com.minecrafttunnel.server.session.SessionRegistry;
import com.minecrafttunnel.server.session.TransportSession;
import com.minecrafttunnel.server.transport.ErrorCode;
import com.minecrafttunnel.server.transport.MessageType;
import com.minecrafttunnel.server.transport.StreamParser;
import com.minecrafttunnel.server.transport.TransportCodec;
import com.minecrafttunnel.server.transport.TransportMessage;

/**
 * Exercises TransportHandler with an in-memory sink: full HELLO/ACK handshake,
 * PING/PONG, DATA echo across fragments, replay rejection, tag tampering and
 * DISCONNECT cleanup — the logic the Paper plugin relies on.
 */
class TransportHandlerTest {

    private static final int MAX = 16384;

    private byte[] psk;
    private SessionRegistry registry;
    private TransportHandler handler;
    private Map<UUID, List<byte[]>> outbox;
    private UUID player;

    @BeforeEach
    void setUp() {
        psk = new byte[32];
        for (int i = 0; i < psk.length; i++) {
            psk[i] = (byte) (i * 7 + 1);
        }
        registry = new SessionRegistry();
        outbox = new HashMap<>();
        handler = new TransportHandler(PluginConfig.forTests(psk), registry,
                (id, bytes) -> outbox.computeIfAbsent(id, k -> new ArrayList<>()).add(bytes),
                java.util.logging.Logger.getLogger("test-" + System.nanoTime()));
        player = UUID.randomUUID();
        long now = System.currentTimeMillis();
        registry.create(player, new TransportSession(player, MAX, 1 << 20, 16, 30_000, 1000, 1000, now, 60_000));
    }

    // --- client-side construction helpers (mirror what the C# client does) ---

    private long clientSeq = 0;

    private byte[] clientHello(byte[] clientNonce) {
        long seq = ++clientSeq;
        byte[] keyId = TransportCrypto.deriveKeyId(psk);
        byte[] body = TransportCrypto.concat(keyId, clientNonce);
        byte[] header = TransportCodec.header(MessageType.HELLO, seq, body.length + 32);
        byte[] tag = TransportCrypto.helloTag(psk, header, keyId, clientNonce);
        return TransportCodec.encode(MessageType.HELLO, seq, TransportCrypto.concat(body, tag), MAX);
    }

    private byte[] clientTagged(MessageType type, long seq, byte[] body, byte[] kC2S) {
        byte[] header = TransportCodec.header(type, seq, body.length + 32);
        byte[] tag = TransportCrypto.messageTag(kC2S, header, body);
        return TransportCodec.encode(type, seq, TransportCrypto.concat(body, tag), MAX);
    }

    private List<TransportMessage> deliver(byte[]... payloads) {
        for (byte[] p : payloads) {
            handler.onPayload(player, p);
        }
        return drainOutbox();
    }

    private List<TransportMessage> drainOutbox() {
        StreamParser parser = new StreamParser(MAX);
        List<TransportMessage> out = new ArrayList<>();
        for (byte[] chunk : outbox.getOrDefault(player, List.of())) {
            out.addAll(parser.feed(chunk));
        }
        outbox.clear();
        return out;
    }

    private TransportMessage expectOne(List<TransportMessage> msgs, MessageType type) {
        for (TransportMessage m : msgs) {
            if (m.type() == type) {
                return m;
            }
        }
        fail("expected " + type + " in " + msgs);
        return null;
    }

    // --- tests ---

    @Test
    void helloProducesValidAckAndPingPongWorks() {
        byte[] clientNonce = new byte[16];
        clientNonce[0] = 42;
        List<TransportMessage> acked = deliver(clientHello(clientNonce));
        TransportMessage ack = expectOne(acked, MessageType.HELLO_ACK);
        assertEquals(MessageType.HELLO_ACK, ack.type());

        byte[] ackBody = ack.payloadBody();
        assertEquals(32, ackBody.length);
        byte[] serverNonce = java.util.Arrays.copyOfRange(ackBody, 0, 16);
        byte[] echoedNonce = java.util.Arrays.copyOfRange(ackBody, 16, 32);
        assertArrayEquals(clientNonce, echoedNonce, "HELLO_ACK must echo client nonce");
        byte[] ackTag = ack.authTag();
        assertArrayEquals(
                TransportCrypto.helloAckTag(psk, ack.header(), serverNonce, clientNonce), ackTag);

        TransportCrypto.DirectionKeys keys =
                TransportCrypto.deriveDirectionKeys(psk, clientNonce, serverNonce);

        byte[] pingBody = "t".getBytes(StandardCharsets.UTF_8);
        long pingSeq = ++clientSeq;
        List<TransportMessage> ponged = deliver(
                clientTagged(MessageType.PING, pingSeq, pingBody, keys.clientToServer()));
        TransportMessage pong = expectOne(ponged, MessageType.PONG);
        // PONG body = echo of PING body, tag valid under s2c key
        assertArrayEquals(pingBody, pong.payloadBody());
        byte[] pongHeader = TransportCodec.header(MessageType.PONG, pong.sequence(),
                pong.payload().length);
        assertArrayEquals(
                TransportCrypto.messageTag(keys.serverToClient(), pongHeader, pong.payloadBody()),
                pong.authTag());
    }

    @Test
    void badHelloTagYieldsUntaggedAuthError() {
        byte[] hello = clientHello(new byte[16]);
        hello[hello.length - 1] ^= 0x55; // corrupt the PSK tag
        List<TransportMessage> out = deliver(hello);
        TransportMessage err = expectOne(out, MessageType.ERROR);
        assertEquals(ErrorCode.AUTH_FAILED, readErrCode(err));
        // pre-auth ERROR must be untagged: body = code+text
        assertTrue(err.payload().length < 32 + 4 + 5 || !looksTagged(err));
        assertEquals(TransportSession.State.AWAIT_HELLO,
                registry.get(player).state());
    }

    @Test
    void unknownKeyIdRejected() {
        byte[] wrongPsk = psk.clone();
        wrongPsk[0] ^= 1;
        long seq = ++clientSeq;
        byte[] keyId = TransportCrypto.deriveKeyId(wrongPsk);
        byte[] nonce = new byte[16];
        byte[] body = TransportCrypto.concat(keyId, nonce);
        byte[] header = TransportCodec.header(MessageType.HELLO, seq, body.length + 32);
        byte[] tag = TransportCrypto.helloTag(wrongPsk, header, keyId, nonce);
        List<TransportMessage> out = deliver(
                TransportCodec.encode(MessageType.HELLO, seq, TransportCrypto.concat(body, tag), MAX));
        assertEquals(ErrorCode.AUTH_FAILED, readErrCode(expectOne(out, MessageType.ERROR)));
    }

    @Test
    void messageBeforeHelloRejected() {
        byte[] body = "x".getBytes(StandardCharsets.UTF_8);
        byte[] header = TransportCodec.header(MessageType.PING, 1, body.length + 32);
        byte[] tag = TransportCrypto.messageTag(new byte[32], header, body);
        List<TransportMessage> out = deliver(
                TransportCodec.encode(MessageType.PING, 1, TransportCrypto.concat(body, tag), MAX));
        assertEquals(ErrorCode.NOT_AUTHENTICATED, readErrCode(expectOne(out, MessageType.ERROR)));
    }

    @Test
    void dataEchoesBackIntactAcrossFragments() {
        record Handshake(byte[] nonce, TransportCrypto.DirectionKeys keys) {
        }

        byte[] clientNonce = new byte[16];
        clientNonce[3] = 9;
        List<TransportMessage> acked = deliver(clientHello(clientNonce));
        TransportMessage ack = expectOne(acked, MessageType.HELLO_ACK);
        byte[] serverNonce = java.util.Arrays.copyOfRange(ack.payloadBody(), 0, 16);
        var keys = new Handshake(clientNonce,
                TransportCrypto.deriveDirectionKeys(psk, clientNonce, serverNonce));

        // 10 KiB logical message, fragment body 6000 -> two DATA messages
        byte[] data = new byte[10 * 1024];
        for (int i = 0; i < data.length; i++) {
            data[i] = (byte) (i * 31);
        }
        int fragBody = 6000;
        byte[] f0 = envelope(11, 0, 2, java.util.Arrays.copyOfRange(data, 0, fragBody));
        byte[] f1 = envelope(11, 1, 2, java.util.Arrays.copyOfRange(data, fragBody, data.length));

        List<TransportMessage> echoed = deliver(
                clientTagged(MessageType.DATA, ++clientSeq, f0, keys.keys().clientToServer()),
                clientTagged(MessageType.DATA, ++clientSeq, f1, keys.keys().clientToServer()));

        ByteArrayOutputStream joined = new ByteArrayOutputStream();
        int seen = 0;
        for (TransportMessage m : echoed) {
            if (m.type() != MessageType.DATA) {
                continue;
            }
            var env = FragmentHolder.parse(m.payloadBody());
            assertEquals(11, env.messageId());
            joined.writeBytes(env.body());
            seen++;
        }
        assertEquals(2, seen, "both fragments must be echoed");
        assertArrayEquals(data, joined.toByteArray());
    }

    @Test
    void pingSequenceReplayRejected() {
        byte[] clientNonce = new byte[16];
        List<TransportMessage> acked = deliver(clientHello(clientNonce));
        TransportMessage ack = expectOne(acked, MessageType.HELLO_ACK);
        byte[] serverNonce = java.util.Arrays.copyOfRange(ack.payloadBody(), 0, 16);
        var keys = TransportCrypto.deriveDirectionKeys(psk, clientNonce, serverNonce);

        byte[] body = "1".getBytes(StandardCharsets.UTF_8);
        deliver(clientTagged(MessageType.PING, 5, body, keys.clientToServer()));
        List<TransportMessage> replay = deliver(
                clientTagged(MessageType.PING, 5, body, keys.clientToServer()));
        assertEquals(ErrorCode.BAD_SEQUENCE,
                readErrCode(expectOne(replay, MessageType.ERROR)));
    }

    @Test
    void tamperedTagDropsSession() {
        byte[] clientNonce = new byte[16];
        List<TransportMessage> acked = deliver(clientHello(clientNonce));
        TransportMessage ack = expectOne(acked, MessageType.HELLO_ACK);
        byte[] serverNonce = java.util.Arrays.copyOfRange(ack.payloadBody(), 0, 16);
        var keys = TransportCrypto.deriveDirectionKeys(psk, clientNonce, serverNonce);

        byte[] msg = clientTagged(MessageType.PING, 7, "x".getBytes(), keys.clientToServer());
        msg[msg.length - 10] ^= 0x40; // flip a tag byte
        deliver(msg);
        assertNull(registry.get(player), "session must be dropped on tag failure");
    }

    @Test
    void disconnectCleansRegistry() {
        byte[] clientNonce = new byte[16];
        List<TransportMessage> acked = deliver(clientHello(clientNonce));
        TransportMessage ack = expectOne(acked, MessageType.HELLO_ACK);
        byte[] serverNonce = java.util.Arrays.copyOfRange(ack.payloadBody(), 0, 16);
        var keys = TransportCrypto.deriveDirectionKeys(psk, clientNonce, serverNonce);

        ByteArrayOutputStream body = new ByteArrayOutputStream();
        TransportCodec.putU32(body, 0);
        byte[] reason = "closing".getBytes(StandardCharsets.UTF_8);
        body.write(reason, 0, reason.length);
        deliver(clientTagged(MessageType.DISCONNECT, ++clientSeq, body.toByteArray(),
                keys.clientToServer()));
        assertNull(registry.get(player));
    }

    @Test
    void batchedCustomPayloadCarriesSeveralMessages() {
        byte[] clientNonce = new byte[16];
        clientNonce[1] = 5;
        deliver(clientHello(clientNonce));
        drainOutbox();
        TransportSession s = registry.get(player);
        assertNotNull(s);
        var keys = extractKeys(s);

        byte[] p1 = clientTagged(MessageType.PING, 2, "a".getBytes(), keys.clientToServer());
        byte[] p2 = clientTagged(MessageType.PING, 3, "b".getBytes(), keys.clientToServer());
        byte[] batch = new byte[p1.length + p2.length];
        System.arraycopy(p1, 0, batch, 0, p1.length);
        System.arraycopy(p2, 0, batch, p1.length, p2.length);

        List<TransportMessage> out = deliver(batch);
        int pongs = 0;
        for (TransportMessage m : out) {
            if (m.type() == MessageType.PONG) {
                pongs++;
            }
        }
        assertEquals(2, pongs);
    }

    // --- utilities ---

    private TransportCrypto.DirectionKeys extractKeys(TransportSession session) {
        // recompute via stored nonces (session exposes them)
        return TransportCrypto.deriveDirectionKeys(psk, session.clientNonce(), session.serverNonce());
    }

    static final class FragmentHolder {
        static FragmentHolderEnveloped parse(byte[] body) {
            return FragmentHolderEnveloped.parse(body);
        }
    }

    record FragmentHolderEnveloped(int messageId, int fragmentIndex, int fragmentCount, byte[] body) {
        static FragmentHolderEnveloped parse(byte[] b) {
            var e = com.minecrafttunnel.server.transport.FragmentReassembler.parseEnvelope(b);
            return new FragmentHolderEnveloped(e.messageId(), e.fragmentIndex(), e.fragmentCount(), e.body());
        }
    }

    private static byte[] envelope(long id, long index, long count, byte[] body) {
        ByteArrayOutputStream out = new ByteArrayOutputStream(12 + body.length);
        TransportCodec.putU32(out, id);
        TransportCodec.putU32(out, index);
        TransportCodec.putU32(out, count);
        out.write(body, 0, body.length);
        return out.toByteArray();
    }

    private static int readErrCode(TransportMessage err) {
        byte[] body = err.payloadBody();
        if (body == null || body.length < 4) {
            // pre-auth errors are untagged: payload itself is the body
            byte[] p = err.payload();
            return p.length >= 4 ? (int) TransportCodec.readU32(p, 0) : -1;
        }
        return (int) TransportCodec.readU32(body, 0);
    }

    private static boolean looksTagged(TransportMessage err) {
        // heuristic: payload >= 36 bytes and last 32 nonzero-ish; used only in negative assertion
        byte[] p = err.payload();
        if (p.length <= 36) {
            return false;
        }
        boolean allZero = true;
        for (int i = p.length - 32; i < p.length; i++) {
            if (p[i] != 0) {
                allZero = false;
                break;
            }
        }
        return !allZero;
    }
}
