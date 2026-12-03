package com.minecrafttunnel.server.transport;

/**
 * MTN error codes (PROTOCOL.md, section B.8).
 */
public final class ErrorCode {
    public static final int PROTOCOL_VERSION = 0x01;
    public static final int INVALID_FORMAT = 0x02;
    public static final int PAYLOAD_TOO_LARGE = 0x03;
    public static final int AUTH_FAILED = 0x04;
    public static final int BAD_SEQUENCE = 0x05;
    public static final int RATE_LIMITED = 0x06;
    public static final int NOT_AUTHENTICATED = 0x07;
    public static final int UNKNOWN_TYPE = 0x08;
    public static final int FRAGMENT_ERROR = 0x09;
    public static final int INTERNAL = 0x0A;

    private ErrorCode() {
    }

    public static String name(int code) {
        return switch (code) {
            case PROTOCOL_VERSION -> "PROTOCOL_VERSION";
            case INVALID_FORMAT -> "INVALID_FORMAT";
            case PAYLOAD_TOO_LARGE -> "PAYLOAD_TOO_LARGE";
            case AUTH_FAILED -> "AUTH_FAILED";
            case BAD_SEQUENCE -> "BAD_SEQUENCE";
            case RATE_LIMITED -> "RATE_LIMITED";
            case NOT_AUTHENTICATED -> "NOT_AUTHENTICATED";
            case UNKNOWN_TYPE -> "UNKNOWN_TYPE";
            case FRAGMENT_ERROR -> "FRAGMENT_ERROR";
            case INTERNAL -> "INTERNAL";
            default -> "UNKNOWN(" + code + ")";
        };
    }
}
