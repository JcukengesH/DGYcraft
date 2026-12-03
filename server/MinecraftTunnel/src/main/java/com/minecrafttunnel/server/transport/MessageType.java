package com.minecrafttunnel.server.transport;

import java.util.HashMap;
import java.util.Map;

/**
 * MTN message types (PROTOCOL.md, section B.2).
 */
public enum MessageType {
    HELLO(0x01),
    HELLO_ACK(0x02),
    PING(0x03),
    PONG(0x04),
    DATA(0x05),
    ERROR(0x06),
    DISCONNECT(0x07);

    private static final Map<Integer, MessageType> BY_CODE = new HashMap<>();

    static {
        for (MessageType t : values()) {
            BY_CODE.put(t.code, t);
        }
    }

    private final int code;

    MessageType(int code) {
        this.code = code;
    }

    public int code() {
        return code;
    }

    public static MessageType fromCode(int code) {
        MessageType t = BY_CODE.get(code);
        if (t == null) {
            throw new TransportException(ErrorCode.UNKNOWN_TYPE, "Unknown message type 0x" + Integer.toHexString(code));
        }
        return t;
    }
}
