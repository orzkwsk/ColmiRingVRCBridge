package com.orzkwsk.colmiringvrcbridge;

import org.bouncycastle.asn1.sec.SECNamedCurves;
import org.bouncycastle.asn1.x9.X9ECParameters;
import org.bouncycastle.math.ec.ECPoint;

import java.math.BigInteger;
import java.security.GeneralSecurityException;
import java.security.SecureRandom;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.zip.CRC32;

import javax.crypto.Cipher;
import javax.crypto.spec.SecretKeySpec;

// Huami 2021 extended chunks. The sender fits each write in the minimum ATT MTU.
final class HelioProtocol {
    static final int AUTH = 0x82, SERVICES = 0, HEART = 0x1d, BATTERY = 0x29, CONNECTION = 0x15;
    private static final X9ECParameters CURVE = SECNamedCurves.getByName("sect163r2");
    final Map<Integer, Boolean> endpoints = new HashMap<>();
    private final Map<Integer, Incoming> incoming = new HashMap<>();
    private final byte[] authKey;
    private BigInteger scalar;
    private byte[] sessionKey;
    private int sequence, handle;

    static boolean isRing(String name) {
        return name != null && "Amazfit Helio Ring".equalsIgnoreCase(name.trim());
    }

    static byte[] parseKey(String text) {
        String hex = text.trim().replaceFirst("^(?i:0x)", "");
        if (!hex.matches("[0-9a-fA-F]{32}"))
            throw new IllegalArgumentException("Helio AuthKey は16バイト（16進32桁）で入力してください。");
        byte[] key = new byte[16];
        for (int i = 0; i < key.length; i++) key[i] = (byte) Integer.parseInt(hex.substring(2*i, 2*i+2), 16);
        return key;
    }

    HelioProtocol(byte[] authKey) {
        if (authKey.length != 16) throw new IllegalArgumentException("Invalid Helio AuthKey length.");
        this.authKey = authKey;
    }

    byte[] beginAuth() {
        return beginAuth(new SecureRandom());
    }

    byte[] beginAuth(SecureRandom random) {
        do { scalar = new BigInteger(162, random); } while (scalar.bitLength() < 82);
        ECPoint point = CURVE.getG().multiply(scalar).normalize();
        byte[] hello = new byte[52];
        hello[0] = 4; hello[1] = 2; hello[3] = 2;
        putCoordinate(point.getAffineXCoord().toBigInteger(), hello, 4);
        putCoordinate(point.getAffineYCoord().toBigInteger(), hello, 28);
        return hello;
    }

    private static void putCoordinate(BigInteger value, byte[] target, int offset) {
        byte[] big = value.toByteArray();
        for (int i = 0; i < big.length; i++) target[offset + i] = big[big.length - 1 - i];
    }

    private static BigInteger coordinate(byte[] value, int offset) {
        byte[] big = new byte[24];
        for (int i = 0; i < 24; i++) big[23 - i] = value[offset + i];
        return new BigInteger(1, big);
    }

    byte[] answer(byte[] challenge) {
        if (scalar == null || challenge.length != 67 || challenge[0] != 16 || challenge[1] != 4 || challenge[2] != 1)
            throw new IllegalArgumentException("Helio の認証チャレンジが不正です。");
        ECPoint remote = CURVE.getCurve().validatePoint(coordinate(challenge, 19), coordinate(challenge, 43));
        if (remote.isInfinity() || !remote.multiply(CURVE.getN()).isInfinity())
            throw new IllegalArgumentException("Invalid Helio public key.");
        byte[] shared = new byte[24];
        putCoordinate(remote.multiply(scalar).normalize().getAffineXCoord().toBigInteger(), shared, 0);
        scalar = null;
        sequence = u32(shared, 0);
        sessionKey = new byte[16];
        for (int i = 0; i < 16; i++) sessionKey[i] = (byte)(shared[i + 8] ^ authKey[i]);
        Arrays.fill(shared, (byte)0);
        byte[] proof = new byte[33], random = Arrays.copyOfRange(challenge, 3, 19);
        proof[0] = 5;
        System.arraycopy(aes(authKey, random, true), 0, proof, 1, 16);
        System.arraycopy(aes(sessionKey, random, true), 0, proof, 17, 16);
        return proof;
    }

    void setEndpoints(byte[] data) {
        if (data.length < 3 || data[0] != 4 || data.length != 3 + 3*u16(data, 1))
            throw new IllegalArgumentException("Helio の endpoint 一覧が不正です。");
        endpoints.clear();
        for (int i = 3; i < data.length; i += 3) {
            int endpoint = u16(data, i);
            boolean encrypted = switch (data[i+2]) {
                case 0 -> false;
                case 1 -> true;
                default -> endpoint == BATTERY || endpoint == CONNECTION;
            };
            endpoints.put(endpoint, encrypted);
        }
        if (!endpoints.containsKey(HEART))
            throw new IllegalArgumentException("Helio が心拍 endpoint 0x001D を報告しませんでした。");
    }

    static int u16(byte[] bytes, int offset) {
        return (bytes[offset] & 255) | ((bytes[offset+1] & 255) << 8);
    }

    private static int u32(byte[] bytes, int offset) {
        return u16(bytes, offset) | (u16(bytes, offset + 2) << 16);
    }

    private static void put32(byte[] data, int offset, int value) {
        for (int i = 0; i < 4; i++) data[offset + i] = (byte)(value >>> (8*i));
    }

    private static int crc(byte[] data, int length) {
        CRC32 crc = new CRC32();
        crc.update(data, 0, length);
        return (int)crc.getValue();
    }

    private static byte[] aes(byte[] key, byte[] input, boolean encrypt) {
        try {
            Cipher cipher = Cipher.getInstance("AES/ECB/NoPadding");
            cipher.init(encrypt ? Cipher.ENCRYPT_MODE : Cipher.DECRYPT_MODE, new SecretKeySpec(key, "AES"));
            return cipher.doFinal(input);
        } catch (GeneralSecurityException ex) {
            throw new IllegalStateException("Helio AES unavailable.", ex);
        }
    }

    private byte[] messageKey(int id) {
        if (sessionKey == null) throw new IllegalArgumentException("Helio session key unavailable.");
        byte[] key = sessionKey.clone();
        for (int i = 0; i < key.length; i++) key[i] ^= (byte)id;
        return key;
    }

    List<byte[]> encode(int endpoint, byte[] payload) {
        handle = (handle + 1) & 255;
        boolean encrypt = Boolean.TRUE.equals(endpoints.get(endpoint));
        byte[] wire = payload;
        if (encrypt) {
            wire = Arrays.copyOf(payload, (payload.length + 23) & ~15);
            put32(wire, payload.length, sequence++);
            put32(wire, payload.length + 4, crc(wire, payload.length + 4));
            wire = aes(messageKey(handle), wire, true);
        }
        List<byte[]> frames = new ArrayList<>();
        for (int pos = 0; pos < wire.length;) {
            boolean first = pos == 0;
            int header = first ? 11 : 5, n = Math.min(20 - header, wire.length - pos);
            byte[] frame = new byte[header+n];
            frame[0] = 3;
            frame[1] = (byte)((first ? 1 : 0) | (pos+n == wire.length ? 6 : 0) | (encrypt ? 8 : 0));
            frame[3] = (byte)handle;
            frame[4] = (byte)frames.size();
            if (first) {
                put32(frame, 5, payload.length);
                frame[9] = (byte)endpoint;
                frame[10] = (byte)(endpoint >>> 8);
            }
            System.arraycopy(wire, pos, frame, header, n);
            frames.add(frame);
            pos += n;
        }
        return frames;
    }

    private static final class Incoming {
        final int length, endpoint;
        final boolean encrypted;
        final byte[] bytes;
        int next, offset;

        Incoming(int length, int endpoint, boolean encrypted) {
            this.length = length;
            this.endpoint = endpoint;
            this.encrypted = encrypted;
            bytes = new byte[encrypted ? (length + 23) & ~15 : length];
        }
    }

    record Message(int endpoint, byte[] payload, byte[] ack) {}

    Message receive(byte[] frame) {
        if (frame.length == 0 || frame[0] != 3) return null;
        if (frame.length < 5) throw new IllegalArgumentException("Short Zepp chunk.");
        int flags = frame[1], id = frame[3] & 255, count = frame[4] & 255;
        boolean first = (flags & 1) != 0, encrypted = (flags & 8) != 0;
        int header = first ? 11 : 5;
        if (first) {
            if (frame.length < header || count != 0) throw new IllegalArgumentException("Invalid first Zepp chunk.");
            int length = u32(frame, 5);
            if (length < 0 || length > 4096) throw new IllegalArgumentException("Oversized Zepp control message.");
            incoming.put(id, new Incoming(length, u16(frame, 9), encrypted));
        }
        Incoming msg = incoming.get(id);
        if (msg == null || (msg.next++ & 255) != count || msg.encrypted != encrypted ||
                frame.length-header > msg.bytes.length-msg.offset)
            throw new IllegalArgumentException("Invalid Zepp chunk sequence.");
        System.arraycopy(frame, header, msg.bytes, msg.offset, frame.length-header);
        msg.offset += frame.length-header;
        if ((flags & 2) == 0) return null;
        incoming.remove(id);
        if (msg.bytes.length != msg.offset) throw new IllegalArgumentException("Truncated Zepp control message.");
        byte[] data = msg.bytes;
        if (encrypted) {
            data = aes(messageKey(id), data, false);
            if (u32(data, msg.length + 4) != crc(data, msg.length + 4))
                throw new IllegalArgumentException("Invalid Zepp payload CRC.");
            data = Arrays.copyOf(data, msg.length);
        }
        return new Message(msg.endpoint, data, (flags & 4) != 0 ? new byte[]{4,0,(byte)id,1,(byte)count} : null);
    }

    static int heartRate(byte[] data) {
        if (data.length < 2 || (data[0] & 6) == 4) return 0;
        if ((data[0] & 1) == 0) return data[1] & 255;
        return data.length >= 3 ? u16(data, 1) : 0;
    }
}
