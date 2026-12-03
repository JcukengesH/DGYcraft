package com.minecrafttunnel.server.session;

import java.util.UUID;

import com.minecrafttunnel.server.crypto.TransportCrypto;
import com.minecrafttunnel.server.transport.FragmentReassembler;
import com.minecrafttunnel.server.transport.StreamParser;

/**
 * Server-side transport state for one player connection. All mutable state is
 * guarded by {@code this} (Minecraft events run on the main thread, but the
 * async housekeeping task may touch timeouts too).
 */
public final class TransportSession {

    public enum State {
        /** Player joined, no valid HELLO yet. */
        AWAIT_HELLO,
        /** HELLO_ACK sent; protected messaging is active. */
        ESTABLISHED,
        /** DISCONNECT received or session dropped. */
        CLOSED
    }

    private final UUID player;
    private final int maxMessageSize;
    private final StreamParser inboundParser;
    private final FragmentReassembler reassembler;
    private final TokenBucket bucket;
    private final long createdAtMillis;

    private State state = State.AWAIT_HELLO;
    private byte[] pskAtHello;
    private byte[] clientNonce;
    private byte[] serverNonce;
    private byte[] kC2S;
    private byte[] kS2C;

    /** Next sequence to use when the server sends (B.5). */
    private long nextSendSeq = 1;
    /** Highest client sequence accepted (B.5). */
    private long lastClientSeq = 0;
    /** Next message id for server-originated DATA fragments. */
    private int nextServerMessageId = 1;

    private long lastActivityMillis;
    private long helloDeadlineMillis;

    // stats
    private long messagesIn;
    private long messagesOut;
    private long bytesIn;
    private long bytesOut;
    private long errorsSent;

    public TransportSession(UUID player, int maxMessageSize, int maxReassembled, int maxPendingFragments,
                            long fragmentTimeoutMillis, long capacity, double refillPerSecond,
                            long nowMillis, long helloTimeoutMillis) {
        this.player = player;
        this.maxMessageSize = maxMessageSize;
        this.inboundParser = new StreamParser(maxMessageSize);
        this.reassembler = new FragmentReassembler(maxReassembled, maxPendingFragments, fragmentTimeoutMillis);
        this.bucket = new TokenBucket(capacity, refillPerSecond, System.nanoTime());
        this.createdAtMillis = nowMillis;
        this.lastActivityMillis = nowMillis;
        this.helloDeadlineMillis = nowMillis + helloTimeoutMillis;
    }

    public synchronized void authenticate(byte[] psk, byte[] clientNonce, byte[] serverNonce,
                                          byte[] kC2S, byte[] kS2C) {
        this.pskAtHello = psk.clone();
        this.clientNonce = clientNonce.clone();
        this.serverNonce = serverNonce.clone();
        this.kC2S = kC2S.clone();
        this.kS2C = kS2C.clone();
        this.state = State.ESTABLISHED;
        this.lastClientSeq = 0;
        this.nextSendSeq = 1;
        this.nextServerMessageId = 1;
        this.inboundParser.reset();
        this.reassembler.reset();
    }

    /** True while the Auth Tag must be verified with the session c2s key. */
    public boolean verifyC2STag(byte[] header, byte[] payloadBody, byte[] tag) {
        if (state != State.ESTABLISHED || kC2S == null) {
            return false;
        }
        return TransportCrypto.equalConstantTime(
                TransportCrypto.messageTag(kC2S, header, payloadBody), tag);
    }

    public synchronized long previewSendSeq() {
        return nextSendSeq;
    }

    public synchronized long takeSendSeq() {
        return nextSendSeq++;
    }

    /** Anchors the client sequence after a (re-)HELLO. */
    public synchronized void setLastClientSeq(long seq) {
        this.lastClientSeq = seq;
    }

    public synchronized int takeServerMessageId() {
        int id = nextServerMessageId;
        nextServerMessageId = (nextServerMessageId & 0x7FFF_FFFF) + 1;
        return id;
    }

    /**
     * Enforces strict sequence monotonicity for client→server messages
     * (PROTOCOL.md B.5).
     */
    public synchronized boolean acceptClientSequence(long seq) {
        if (seq <= lastClientSeq) {
            return false;
        }
        lastClientSeq = seq;
        return true;
    }

    public synchronized boolean consumeRateToken(long nowNanos) {
        return bucket.tryConsume(nowNanos);
    }

    public synchronized void touch(long nowMillis) {
        this.lastActivityMillis = nowMillis;
    }

    public synchronized void recordInbound(int bytes) {
        messagesIn++;
        bytesIn += bytes;
    }

    public synchronized void recordOutbound(int bytes) {
        messagesOut++;
        bytesOut += bytes;
    }

    public synchronized void recordErrorSent() {
        errorsSent++;
    }

    public synchronized void close() {
        state = State.CLOSED;
        inboundParser.reset();
        reassembler.reset();
    }

    // --- accessors ---

    public UUID player() {
        return player;
    }

    public synchronized State state() {
        return state;
    }

    public StreamParser inboundParser() {
        return inboundParser;
    }

    public FragmentReassembler reassembler() {
        return reassembler;
    }

    public byte[] serverNonce() {
        return serverNonce == null ? null : serverNonce.clone();
    }

    public byte[] clientNonce() {
        return clientNonce == null ? null : clientNonce.clone();
    }

    public byte[] serverToClientKey() {
        return kS2C == null ? null : kS2C.clone();
    }

    public int maxMessageSize() {
        return maxMessageSize;
    }

    public long helloDeadlineMillis() {
        return helloDeadlineMillis;
    }

    public long lastActivityMillis() {
        return lastActivityMillis;
    }

    public long createdAtMillis() {
        return createdAtMillis;
    }

    public synchronized String statsLine() {
        return String.format("in=%d msg/%d B, out=%d msg/%d B, errors=%d, state=%s",
                messagesIn, bytesIn, messagesOut, bytesOut, errorsSent, state);
    }
}
