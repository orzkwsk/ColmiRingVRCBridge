package com.orzkwsk.colmiringvrcbridge;

import org.junit.Test;
import java.io.InputStream;
import java.security.SecureRandom;
import java.util.HexFormat;
import java.util.List;
import java.util.Properties;
import static org.junit.Assert.*;

public class HelioProtocolTest {
    private static byte[] hex(String value) { return HexFormat.of().parseHex(value); }

    @Test public void handshakeAndEncryptedChunksMatchWireVectors() throws Exception {
        Properties vectors = new Properties();
        try (InputStream in = getClass().getResourceAsStream("/helio-vectors.properties")) { vectors.load(in); }
        HelioProtocol protocol = new HelioProtocol(hex(vectors.getProperty("auth")));
        SecureRandom random = new SecureRandom() {
            @Override public void nextBytes(byte[] data) {
                byte[] scalar = hex(vectors.getProperty("scalar"));
                System.arraycopy(scalar, 0, data, 0, scalar.length);
            }
        };
        byte[] hello = protocol.beginAuth(random);
        assertArrayEquals(hex(vectors.getProperty("hello")), hello);
        List<byte[]> helloFrames = protocol.encode(HelioProtocol.AUTH, hello);
        assertArrayEquals(new int[]{20,20,20,18}, helloFrames.stream().mapToInt(f -> f.length).toArray());
        byte[] proof = protocol.answer(hex(vectors.getProperty("challenge")));
        assertArrayEquals(hex(vectors.getProperty("proof")), proof);
        protocol.encode(HelioProtocol.AUTH, proof);
        protocol.setEndpoints(hex(vectors.getProperty("endpoints")));

        byte[] payload = hex(vectors.getProperty("payload"));
        List<byte[]> frames = protocol.encode(0x4b, payload);
        assertEquals(3, frames.size());
        for (int i = 0; i < frames.size(); i++) assertArrayEquals(hex(vectors.getProperty("chunk" + i)), frames.get(i));
        assertNull(protocol.receive(frames.get(0)));
        assertNull(protocol.receive(frames.get(1)));
        HelioProtocol.Message message = protocol.receive(frames.get(2));
        assertEquals(0x4b, message.endpoint());
        assertArrayEquals(payload, message.payload());
        assertArrayEquals(hex(vectors.getProperty("ack")), message.ack());

        frames.get(0)[11] ^= 1;
        protocol.receive(frames.get(0));
        protocol.receive(frames.get(1));
        assertThrows(IllegalArgumentException.class, () -> protocol.receive(frames.get(2)));
    }

    @Test public void standardHeartRate() {
        assertEquals(72, HelioProtocol.heartRate(hex("0048")));
        assertEquals(300, HelioProtocol.heartRate(hex("012C01")));
        assertEquals(72, HelioProtocol.heartRate(hex("0648")));
        assertEquals(0, HelioProtocol.heartRate(hex("0448")));
        assertEquals(0, HelioProtocol.heartRate(hex("012C")));
        assertEquals(0, HelioProtocol.heartRate(hex("0000")));
    }

    @Test public void onlyHelioRingEntersTheKeyedRoute() {
        assertTrue(HelioProtocol.isRing("  Amazfit Helio Ring "));
        assertFalse(HelioProtocol.isRing("COLMI R06"));
        assertFalse(HelioProtocol.isRing("Amazfit Helio Strap"));
        String key = "00112233445566778899aabbccddeeff";
        assertArrayEquals(hex(key), HelioProtocol.parseKey("0x" + key));
        assertThrows(IllegalArgumentException.class, () -> HelioProtocol.parseKey("1234"));
    }

    @Test public void missingHeartEndpointAndOutOfOrderChunksFail() {
        HelioProtocol protocol = new HelioProtocol(new byte[16]);
        assertThrows(IllegalArgumentException.class, () -> protocol.setEndpoints(hex("040100290001")));
        assertThrows(IllegalArgumentException.class, () -> protocol.receive(hex("0308000301")));
    }
}
