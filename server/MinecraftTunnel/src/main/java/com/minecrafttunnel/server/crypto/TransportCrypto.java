package com.minecrafttunnel.server.crypto;

import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.Arrays;
import java.util.Objects;

import javax.crypto.Mac;
import javax.crypto.spec.SecretKeySpec;

/**
 * MTN authentication primitives (PROTOCOL.md B.6): PSK + HMAC-SHA256 +
 * RFC 5869 HKDF. Pure Java, no Bukkit — covered by unit tests against shared
 * test vectors.
 */
public final class TransportCrypto {

    public static final int HASH_LEN = 32;
    public static final int NONCE_LEN = 16;
    public static final int KEY_ID_LEN = 16;

    private static final byte[] KEY_ID_INFO = "MTN/KeyId".getBytes(StandardCharsets.US_ASCII);
    private static final byte[] INFO_C2S = "MTN/v1/c2s".getBytes(StandardCharsets.US_ASCII);
    private static final byte[] INFO_S2C = "MTN/v1/s2c".getBytes(StandardCharsets.US_ASCII);

    private TransportCrypto() {
    }

    public static byte[] hmacSha256(byte[] key, byte[]... parts) {
        Objects.requireNonNull(key, "key");
        if (key.length == 0) {
            throw new IllegalArgumentException("empty HMAC key");
        }
        try {
            Mac mac = Mac.getInstance("HmacSHA256");
            mac.init(new SecretKeySpec(key, "HmacSHA256"));
            for (byte[] p : parts) {
                mac.update(p);
            }
            return mac.doFinal();
        } catch (NoSuchAlgorithmException | java.security.InvalidKeyException e) {
            throw new IllegalStateException("HMAC-SHA256 unavailable", e);
        }
    }

    /** HKDF-Extract: PRK = HMAC(salt, ikm). */
    public static byte[] hkdfExtract(byte[] salt, byte[] ikm) {
        return hmacSha256(salt, ikm);
    }

    /** HKDF-Expand for a single 32-byte output block. */
    public static byte[] hkdfExpand(byte[] prk, byte[] info) {
        byte[] withCounter = new byte[info.length + 1];
        System.arraycopy(info, 0, withCounter, 0, info.length);
        withCounter[info.length] = 0x01;
        return hmacSha256(prk, withCounter);
    }

    /** keyId = HMAC(PSK, "MTN/KeyId")[0..16). */
    public static byte[] deriveKeyId(byte[] psk) {
        return Arrays.copyOf(hmacSha256(psk, KEY_ID_INFO), KEY_ID_LEN);
    }

    /**
     * Session direction keys from PSK and both nonces:
     * <pre>
     * PRK   = HMAC(salt = clientNonce || serverNonce, PSK)
     * k_c2s = HKDF-Expand(PRK, "MTN/v1/c2s")
     * k_s2c = HKDF-Expand(PRK, "MTN/v1/s2c")
     * </pre>
     */
    public static DirectionKeys deriveDirectionKeys(byte[] psk, byte[] clientNonce, byte[] serverNonce) {
        byte[] salt = concat(clientNonce, serverNonce);
        byte[] prk = hkdfExtract(salt, psk);
        return new DirectionKeys(hkdfExpand(prk, INFO_C2S), hkdfExpand(prk, INFO_S2C));
    }

    public record DirectionKeys(byte[] clientToServer, byte[] serverToClient) {
    }

    /** tag = HMAC(PSK, header || keyId || clientNonce) — HELLO (B.6 step 1). */
    public static byte[] helloTag(byte[] psk, byte[] header, byte[] keyId, byte[] clientNonce) {
        return hmacSha256(psk, header, keyId, clientNonce);
    }

    /** tag = HMAC(PSK, header || serverNonce || clientNonce) — HELLO_ACK (B.6 step 2). */
    public static byte[] helloAckTag(byte[] psk, byte[] header, byte[] serverNonce, byte[] clientNonce) {
        return hmacSha256(psk, header, serverNonce, clientNonce);
    }

    /** tag = HMAC(k_dir, header || payloadBody) — every post-handshake message (B.6 step 4). */
    public static byte[] messageTag(byte[] directionKey, byte[] header, byte[] payloadBody) {
        return hmacSha256(directionKey, header, payloadBody);
    }

    /** Constant-time byte comparison. */
    public static boolean equalConstantTime(byte[] a, byte[] b) {
        if (a == null || b == null) {
            return a == b;
        }
        return MessageDigest.isEqual(a, b);
    }

    public static byte[] concat(byte[]... parts) {
        int len = 0;
        for (byte[] p : parts) {
            len += p.length;
        }
        byte[] out = new byte[len];
        int off = 0;
        for (byte[] p : parts) {
            System.arraycopy(p, 0, out, off, p.length);
            off += p.length;
        }
        return out;
    }
}
