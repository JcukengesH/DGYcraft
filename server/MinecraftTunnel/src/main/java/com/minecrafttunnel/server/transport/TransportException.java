package com.minecrafttunnel.server.transport;

/**
 * Protocol-level failure. {@code fatalStream} marks errors that invalidate the
 * current stream framing (magic/size/type problems) — the session transport
 * state must be reset, but the Minecraft connection itself may stay up.
 */
public class TransportException extends RuntimeException {

    private final int errorCode;
    private final boolean fatalStream;

    public TransportException(int errorCode, String message) {
        this(errorCode, message, true, null);
    }

    public TransportException(int errorCode, String message, boolean fatalStream) {
        this(errorCode, message, fatalStream, null);
    }

    public TransportException(int errorCode, String message, boolean fatalStream, Throwable cause) {
        super(message, cause);
        this.errorCode = errorCode;
        this.fatalStream = fatalStream;
    }

    public int errorCode() {
        return errorCode;
    }

    public boolean fatalStream() {
        return fatalStream;
    }
}
