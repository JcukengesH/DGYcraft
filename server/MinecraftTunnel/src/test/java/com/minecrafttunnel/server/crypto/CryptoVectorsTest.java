package com.minecrafttunnel.server.crypto;

import static org.junit.jupiter.api.Assertions.*;

import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.LinkedHashMap;
import java.util.Map;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

import org.junit.jupiter.api.BeforeAll;
import org.junit.jupiter.api.Test;

import com.minecrafttunnel.server.transport.MessageType;
import com.minecrafttunnel.server.transport.TransportCodec;
import com.minecrafttunnel.server.transport.TransportMessage;

/**
 * Cross-language contract check: verifies the Java implementation against
 * protocol/test-vectors.json (the same file the C# tests consume). If either
 * implementation deviates from PROTOCOL.md, one of the two test suites fails.
 */
class CryptoVectorsTest {

    private static Path vectorsPath;
    private static Map<String, String> top = new LinkedHashMap<>();
    private static Map<String, String> messages = new LinkedHashMap<>();

    @BeforeAll
    static void loadVectors() throws IOException {
        // gradle working dir is server/MinecraftTunnel — vectors live in repo protocol/
        vectorsPath = Path.of("../../protocol/test-vectors.json").toAbsolutePath().normalize();
        assertTrue(Files.exists(vectorsPath),
                "missing " + vectorsPath + " — run gradle generateTestVectors first");
        String json = Files.readString(vectorsPath, StandardCharsets.UTF_8);

        Matcher topM = Pattern.compile("\"(\\w+)\":\\s*\"([0-9a-f]+)\"").matcher(json);
        while (topM.find()) {
            top.put(topM.group(1), topM.group(2));
        }
        int midx = json.indexOf("\"messages\"");
        String msgs = json.substring(midx, json.lastIndexOf('}'));
        Matcher m = Pattern.compile("\"(\\w+)\":\\s*\"([0-9a-f]+)\"").matcher(msgs);
        while (m.find()) {
            messages.put(m.group(1), m.group(2));
        }
    }

    @Test
    void keyDerivationMatchesVectors() {
        byte[] psk = fromHex(top.get("psk"));
        byte[] keyId = TransportCrypto.deriveKeyId(psk);
        assertEquals(top.get("keyId"), toHex(keyId));

        byte[] cn = fromHex(top.get("clientNonce"));
        byte[] sn = fromHex(top.get("serverNonce"));
        var keys = TransportCrypto.deriveDirectionKeys(psk, cn, sn);
        assertEquals(top.get("kC2S"), toHex(keys.clientToServer()));
        assertEquals(top.get("kS2C"), toHex(keys.serverToClient()));
    }

    @Test
    void helloVectorDecodesAndVerifies() {
        byte[] psk = fromHex(top.get("psk"));
        byte[] wire = fromHex(messages.get("hello"));
        TransportMessage m = TransportCodec.decodeStream(wire, 16384).get(0);
        assertEquals(MessageType.HELLO, m.type());
        assertEquals(1L, m.sequence());
        byte[] body = m.payloadBody();
        assertArrayEquals(fromHex(top.get("keyId")), java.util.Arrays.copyOfRange(body, 0, 16));
        assertArrayEquals(fromHex(top.get("clientNonce")), java.util.Arrays.copyOfRange(body, 16, 32));
        assertArrayEquals(
                TransportCrypto.helloTag(psk, m.header(),
                        java.util.Arrays.copyOfRange(body, 0, 16),
                        java.util.Arrays.copyOfRange(body, 16, 32)),
                m.authTag());
    }

    @Test
    void ackAndDataVectorsVerify() {
        byte[] psk = fromHex(top.get("psk"));
        byte[] cn = fromHex(top.get("clientNonce"));
        byte[] sn = fromHex(top.get("serverNonce"));
        var keys = TransportCrypto.deriveDirectionKeys(psk, cn, sn);

        TransportMessage ack = TransportCodec.decodeStream(fromHex(messages.get("helloAck")), 16384).get(0);
        assertArrayEquals(
                TransportCrypto.helloAckTag(psk, ack.header(), sn, cn), ack.authTag());

        TransportMessage ping = TransportCodec.decodeStream(fromHex(messages.get("ping")), 16384).get(0);
        assertArrayEquals(TransportCrypto.messageTag(keys.clientToServer(), ping.header(),
                ping.payloadBody()), ping.authTag());

        TransportMessage pong = TransportCodec.decodeStream(fromHex(messages.get("pong")), 16384).get(0);
        assertArrayEquals(pong.payloadBody(), ping.payloadBody());

        TransportMessage data = TransportCodec.decodeStream(fromHex(messages.get("dataSingle")), 16384).get(0);
        assertArrayEquals(TransportCrypto.messageTag(keys.clientToServer(), data.header(),
                data.payloadBody()), data.authTag());
        var env = com.minecrafttunnel.server.transport.FragmentReassembler
                .parseEnvelope(data.payloadBody());
        assertEquals("Hello MTN", new String(env.body(), StandardCharsets.UTF_8));

        TransportMessage frag0 = TransportCodec.decodeStream(fromHex(messages.get("dataFrag0")), 16384).get(0);
        var e0 = com.minecrafttunnel.server.transport.FragmentReassembler
                .parseEnvelope(frag0.payloadBody());
        assertEquals(2, e0.fragmentCount());
        assertEquals(0, e0.fragmentIndex());
    }

    private static String toHex(byte[] b) {
        StringBuilder sb = new StringBuilder();
        for (byte x : b) {
            sb.append(String.format("%02x", x));
        }
        return sb.toString();
    }

    private static byte[] fromHex(String s) {
        byte[] out = new byte[s.length() / 2];
        for (int i = 0; i < out.length; i++) {
            out[i] = (byte) Integer.parseInt(s.substring(i * 2, i * 2 + 2), 16);
        }
        return out;
    }
}
