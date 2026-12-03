package com.minecrafttunnel.server.handler;

import java.io.ByteArrayOutputStream;
import java.nio.charset.StandardCharsets;
import java.security.SecureRandom;
import java.util.List;
import java.util.UUID;
import java.util.function.BiConsumer;
import java.util.logging.Level;
import java.util.logging.Logger;

import com.minecrafttunnel.server.config.PluginConfig;
import com.minecrafttunnel.server.crypto.TransportCrypto;
import com.minecrafttunnel.server.session.SessionRegistry;
import com.minecrafttunnel.server.session.TransportSession;
import com.minecrafttunnel.server.transport.ErrorCode;
import com.minecrafttunnel.server.transport.FragmentReassembler;
import com.minecrafttunnel.server.transport.Fragmenter;
import com.minecrafttunnel.server.transport.MessageType;
import com.minecrafttunnel.server.transport.TransportCodec;
import com.minecrafttunnel.server.transport.TransportException;
import com.minecrafttunnel.server.transport.TransportMessage;

/**
 * Core MTN business logic. Runs exclusively on the plugin's transport
 * executor — never on the Minecraft main thread. Outgoing bytes go through a
 * sink that marshals to the main thread before touching the Bukkit API.
 *
 * Flow per PROTOCOL.md B.3–B.7. The caller holds the session lock.
 */
public final class TransportHandler {

    /** Sends raw MTN stream bytes to a player. */
    public interface Sink extends BiConsumer<UUID, byte[]> {
    }

    private static final int HELLO_BODY_LEN = 16 + 16; // keyId + clientNonce (tag follows)

    private final PluginConfig config;
    private final SessionRegistry registry;
    private final Sink sink;
    private final SecureRandom random = new SecureRandom();
    private final Logger log;

    public TransportHandler(PluginConfig config, SessionRegistry registry, Sink sink, Logger log) {
        this.config = config;
        this.registry = registry;
        this.sink = sink;
        this.log = log;
    }

    /**
     * Entry point: one Minecraft Custom Payload body for one player. It may
     * contain zero, one or many MTN messages (B.4).
     */
    public void onPayload(UUID player, byte[] payload) {
        long now = System.currentTimeMillis();
        TransportSession session = registry.get(player);
        if (session == null) {
            log.fine("[MinecraftTunnel] payload from unknown player " + player + " — ignored");
            return;
        }
        synchronized (session) {
            session.recordInbound(payload.length);
            session.touch(now);

            List<TransportMessage> messages;
            try {
                messages = session.inboundParser().feed(payload);
            } catch (TransportException e) {
                handleFatalStream(session, e, "stream framing");
                return;
            }
            for (TransportMessage msg : messages) {
                try {
                    dispatch(session, msg, now);
                } catch (TransportException e) {
                    if (e.fatalStream()) {
                        handleFatalStream(session, e, msg.type().name());
                        return;
                    }
                    sendError(session, e.errorCode(), e.getMessage());
                    logMessageError(session, msg, e);
                }
            }
        }
    }

    private void dispatch(TransportSession session, TransportMessage msg, long now) {
        if (msg.type() == MessageType.HELLO) {
            handleHello(session, msg);
            return;
        }

        if (session.state() != TransportSession.State.ESTABLISHED) {
            throw new TransportException(ErrorCode.NOT_AUTHENTICATED,
                    msg.type() + " received before HELLO_ACK", false);
        }

        byte[] body = msg.payloadBody();
        byte[] tag = msg.authTag();
        if (body == null || !session.verifyC2STag(msg.header(), body, tag)) {
            // Bad tag on an established session: attacker or desync — drop transport session.
            dropSession(session, ErrorCode.AUTH_FAILED, "auth tag verification failed for " + msg.type());
            return;
        }

        if (!session.acceptClientSequence(msg.sequence())) {
            throw new TransportException(ErrorCode.BAD_SEQUENCE,
                    "sequence regression or duplicate (got " + msg.sequence() + ")", false);
        }

        if (!session.consumeRateToken(System.nanoTime())) {
            throw new TransportException(ErrorCode.RATE_LIMITED,
                    "message rate limit exceeded", false);
        }

        switch (msg.type()) {
            case PING -> handlePing(session, msg, body);
            case DATA -> handleData(session, body, now);
            case DISCONNECT -> handleDisconnect(session, body);
            case ERROR -> log.info("[MinecraftTunnel] client error report from " + session.player()
                    + ": " + describeErrorBody(body));
            default -> throw new TransportException(ErrorCode.UNKNOWN_TYPE,
                    "unhandled type " + msg.type(), false);
        }
    }

    // --- HELLO / HELLO_ACK ---

    private void handleHello(TransportSession session, TransportMessage msg) {
        byte[] body = msg.payloadBody();
        byte[] tag = msg.authTag();
        if (body == null || body.length != HELLO_BODY_LEN || tag == null) {
            throw new TransportException(ErrorCode.INVALID_FORMAT,
                    "HELLO payload must be keyId(16)+nonce(16)+tag(32)");
        }
        byte[] psk = config.secret();
        byte[] keyId = java.util.Arrays.copyOfRange(body, 0, 16);
        byte[] clientNonce = java.util.Arrays.copyOfRange(body, 16, 32);

        if (!TransportCrypto.equalConstantTime(TransportCrypto.deriveKeyId(psk), keyId)) {
            sendError(session, ErrorCode.AUTH_FAILED, "unknown key id");
            log.warning("[MinecraftTunnel] HELLO with unknown keyId from " + session.player());
            return;
        }
        if (!TransportCrypto.equalConstantTime(
                TransportCrypto.helloTag(psk, msg.header(), keyId, clientNonce), tag)) {
            sendError(session, ErrorCode.AUTH_FAILED, "hello authentication failed");
            log.warning("[MinecraftTunnel] HELLO with bad HMAC from " + session.player());
            return;
        }
        // HELLO is always processed (initial or re-key); sequence is validated
        // against a fresh counter when re-authenticating.
        if (session.state() == TransportSession.State.ESTABLISHED) {
            log.info("[MinecraftTunnel] re-HELLO from " + session.player() + " — re-keying session");
        }
        if (session.state() != TransportSession.State.ESTABLISHED
                && !session.acceptClientSequence(msg.sequence())) {
            throw new TransportException(ErrorCode.BAD_SEQUENCE, "HELLO sequence not increasing", false);
        }

        byte[] serverNonce = new byte[TransportCrypto.NONCE_LEN];
        random.nextBytes(serverNonce);
        TransportCrypto.DirectionKeys keys =
                TransportCrypto.deriveDirectionKeys(psk, clientNonce, serverNonce);
        session.authenticate(psk, clientNonce, serverNonce, keys.clientToServer(), keys.serverToClient());
        // Anchor the c2s sequence counter at the HELLO we just accepted.
        session.setLastClientSeq(msg.sequence());

        // authenticate() reset the send counter to 1, so the ACK header is deterministic.
        byte[] ackBody = TransportCrypto.concat(serverNonce, clientNonce);
        long ackSeq = session.previewSendSeq();
        byte[] ackHeader = TransportCodec.header(MessageType.HELLO_ACK, ackSeq,
                ackBody.length + TransportCodec.AUTH_TAG_SIZE);
        byte[] ackTag = TransportCrypto.helloAckTag(psk, ackHeader, serverNonce, clientNonce);
        send(session, MessageType.HELLO_ACK, ackSeq, TransportCrypto.concat(ackBody, ackTag));

        log.info("[MinecraftTunnel] transport session established for " + session.player());
    }

    // --- PING / PONG ---

    private void handlePing(TransportSession session, TransportMessage msg, byte[] body) {
        // PONG carries the server's own sequence (B.5); the client correlates by
        // putting its identifier into the opaque PING body.
        sendTagged(session, MessageType.PONG, body);
        if (config.verboseLogging()) {
            log.fine("[MinecraftTunnel] PONG pingSeq=" + msg.sequence() + " to " + session.player());
        }
    }

    // --- DATA with fragmentation ---

    private void handleData(TransportSession session, byte[] body, long now) {
        FragmentReassembler.Envelope frag = FragmentReassembler.parseEnvelope(body);
        byte[] complete = session.reassembler().add(frag, now);
        if (complete == null) {
            return;
        }
        if (config.verboseLogging()) {
            log.fine("[MinecraftTunnel] DATA id=" + frag.messageId() + " size=" + complete.length
                    + " fragments=" + frag.fragmentCount() + " from " + session.player());
        }
        if (config.echoData()) {
            // Echo keeps the sender's message id so the client can correlate.
            sendLogical(session, complete, frag.messageId());
        }
        if (config.forwardData()) {
            for (TransportSession other : registry.establishedExcluding(session.player())) {
                synchronized (other) {
                    sendLogical(other, complete, other.takeServerMessageId());
                }
            }
        }
    }

    /** Fragments and sends one logical message as tagged DATA messages. */
    private void sendLogical(TransportSession session, byte[] data, int messageId) {
        Fragmenter fragmenter = new Fragmenter(config.maxFragmentBody());
        for (Fragmenter.Fragment f : fragmenter.split(messageId, data)) {
            sendTagged(session, MessageType.DATA, envelope(f));
        }
    }

    private static byte[] envelope(Fragmenter.Fragment f) {
        ByteArrayOutputStream out = new ByteArrayOutputStream(12 + f.body().length);
        TransportCodec.putU32(out, Integer.toUnsignedLong(f.messageId()));
        TransportCodec.putU32(out, Integer.toUnsignedLong(f.fragmentIndex()));
        TransportCodec.putU32(out, Integer.toUnsignedLong(f.fragmentCount()));
        out.write(f.body(), 0, f.body().length);
        return out.toByteArray();
    }

    // --- DISCONNECT / ERROR ---

    private void handleDisconnect(TransportSession session, byte[] body) {
        String text = body != null && body.length > 4
                ? new String(body, 4, body.length - 4, StandardCharsets.UTF_8)
                : "";
        log.info("[MinecraftTunnel] client DISCONNECT from " + session.player()
                + (text.isEmpty() ? "" : ": " + text));
        session.close();
        registry.remove(session.player());
    }

    // --- outbound helpers ---

    /** Sends a session-key-tagged message with the server's next sequence. */
    private void sendTagged(TransportSession session, MessageType type, byte[] body) {
        long seq = session.previewSendSeq();
        byte[] header = TransportCodec.header(type, seq, body.length + TransportCodec.AUTH_TAG_SIZE);
        byte[] tag = TransportCrypto.messageTag(session.serverToClientKey(), header, body);
        send(session, type, seq, TransportCrypto.concat(body, tag));
    }

    private void send(TransportSession session, MessageType type, long seq, byte[] payload) {
        byte[] stream = TransportCodec.encode(type, seq, payload, session.maxMessageSize());
        session.takeSendSeq(); // consume the previewed counter
        session.recordOutbound(stream.length);
        sink.accept(session.player(), stream);
    }

    /**
     * Sends an ERROR message. On an established session it is tagged like any
     * other message; before authentication it is sent untagged as a pure
     * diagnostic (the peer by definition failed to prove the PSK).
     */
    private void sendError(TransportSession session, int code, String text) {
        byte[] body = errorBody(code, sanitizeErrorText(text));
        if (session.state() == TransportSession.State.ESTABLISHED) {
            sendTagged(session, MessageType.ERROR, body);
        } else {
            send(session, MessageType.ERROR, session.previewSendSeq(), body);
        }
        session.recordErrorSent();
    }

    private static byte[] errorBody(int code, String text) {
        byte[] textBytes = TransportCodec.utf8(text);
        ByteArrayOutputStream out = new ByteArrayOutputStream(4 + textBytes.length);
        TransportCodec.putU32(out, Integer.toUnsignedLong(code));
        out.write(textBytes, 0, textBytes.length);
        return out.toByteArray();
    }

    private String describeErrorBody(byte[] body) {
        if (body == null || body.length < 4) {
            return "(empty)";
        }
        int code = (int) TransportCodec.readU32(body, 0);
        String text = new String(body, 4, body.length - 4, StandardCharsets.UTF_8);
        return ErrorCode.name(code) + ": " + text;
    }

    /** Never reflect raw attacker bytes into messages sent back to clients. */
    private static String sanitizeErrorText(String text) {
        if (text == null) {
            return "";
        }
        String flat = text.replace('\n', ' ').replace('\r', ' ');
        return flat.length() > 120 ? flat.substring(0, 120) : flat;
    }

    private void handleFatalStream(TransportSession session, TransportException e, String context) {
        log.warning("[MinecraftTunnel] fatal MTN stream error from " + session.player()
                + " during " + context + ": " + ErrorCode.name(e.errorCode()) + " — " + e.getMessage());
        session.inboundParser().reset();
        if (session.state() == TransportSession.State.ESTABLISHED) {
            dropSession(session, e.errorCode(), "fatal stream error: " + e.getMessage());
        } else {
            sendError(session, e.errorCode(), "protocol violation");
        }
    }

    private void dropSession(TransportSession session, int code, String reason) {
        sendError(session, code, reason);
        session.close();
        registry.remove(session.player());
        log.warning("[MinecraftTunnel] transport session closed for " + session.player() + ": " + reason);
    }

    private void logMessageError(TransportSession session, TransportMessage msg, TransportException e) {
        Level level = e.errorCode() == ErrorCode.RATE_LIMITED ? Level.FINE : Level.WARNING;
        log.log(level, "[MinecraftTunnel] rejected " + msg.type() + " from " + session.player()
                + " seq=" + msg.sequence() + ": " + ErrorCode.name(e.errorCode()) + " — " + e.getMessage());
    }

    /** Periodic housekeeping; called on the transport executor. */
    public void housekeeping() {
        long now = System.currentTimeMillis();
        for (TransportSession session : registry.all()) {
            synchronized (session) {
                List<Integer> expired = session.reassembler().evictExpired(now);
                for (Integer id : expired) {
                    sendError(session, ErrorCode.FRAGMENT_ERROR,
                            "fragment reassembly timed out for message " + id);
                }
                if (session.state() == TransportSession.State.AWAIT_HELLO
                        && now > session.helloDeadlineMillis()) {
                    log.fine("[MinecraftTunnel] HELLO deadline passed for " + session.player());
                    session.close();
                } else if (session.state() == TransportSession.State.ESTABLISHED
                        && now - session.lastActivityMillis() > config.idleTimeoutSeconds() * 1000L) {
                    sendError(session, ErrorCode.INVALID_FORMAT, "idle timeout");
                    session.close();
                    registry.remove(session.player());
                    log.info("[MinecraftTunnel] idle transport session closed for " + session.player());
                }
            }
        }
    }
}
