using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using Org.BouncyCastle.Asn1.Sec;
using Org.BouncyCastle.Math;

namespace ColmiRingVRCBridge.Services;

// Huami 2021 extended chunks. Twenty-byte writes work at the default ATT MTU.
internal sealed class HelioProtocol
{
    internal const ushort Auth = 0x82, Services = 0, Heart = 0x1d, Battery = 0x29, Connection = 0x15;
    private static readonly Org.BouncyCastle.Asn1.X9.X9ECParameters Curve = SecNamedCurves.GetByName("sect163r2");
    private readonly Dictionary<byte, Incoming> _incoming = [];
    private readonly byte[] _authKey;
    private BigInteger? _scalar;
    private byte[]? _key;
    private uint _sequence;
    private byte _handle;
    internal readonly Dictionary<ushort, bool> Endpoints = [];

    internal static bool IsRing(string? name) =>
        string.Equals(name?.Trim(), "Amazfit Helio Ring", StringComparison.OrdinalIgnoreCase);

    internal static byte[] ParseKey(string input)
    {
        var text = input.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
        if (text.Length != 32 || !text.All(Uri.IsHexDigit))
            throw new FormatException("Helio AuthKey は16バイト（16進32桁）で入力してください。");
        return Convert.FromHexString(text);
    }

    internal HelioProtocol(byte[] authKey)
    {
        if (authKey.Length != 16) throw new ArgumentException("Invalid Helio AuthKey length.");
        _authKey = authKey;
    }

    internal byte[] BeginAuth()
    {
        using var random = RandomNumberGenerator.Create();
        return BeginAuth(random);
    }

    internal byte[] BeginAuth(RandomNumberGenerator random)
    {
        var bytes = new byte[21];
        do
        {
            random.GetBytes(bytes);
            bytes[0] &= 3;
            _scalar = new BigInteger(1, bytes);
        } while (_scalar.BitLength < 82);
        var point = Curve.G.Multiply(_scalar).Normalize();
        var hello = new byte[52];
        new byte[] { 4, 2, 0, 2 }.CopyTo(hello, 0);
        PutCoordinate(point.AffineXCoord.ToBigInteger(), hello, 4);
        PutCoordinate(point.AffineYCoord.ToBigInteger(), hello, 28);
        return hello;
    }

    private static void PutCoordinate(BigInteger value, byte[] target, int offset)
    {
        var bytes = value.ToByteArrayUnsigned();
        Array.Reverse(bytes);
        bytes.CopyTo(target, offset);
    }

    private static BigInteger Coordinate(ReadOnlySpan<byte> bytes)
    {
        var big = bytes.ToArray();
        Array.Reverse(big);
        return new BigInteger(1, big);
    }

    internal byte[] Answer(byte[] challenge)
    {
        if (_scalar is null || challenge.Length != 67 || !challenge.AsSpan(0, 3).SequenceEqual(new byte[] { 16, 4, 1 }))
            throw new InvalidDataException("Helio の認証チャレンジが不正です。");
        var point = Curve.Curve.ValidatePoint(Coordinate(challenge.AsSpan(19, 24)), Coordinate(challenge.AsSpan(43, 24)));
        if (point.IsInfinity || !point.Multiply(Curve.N).IsInfinity)
            throw new InvalidDataException("Invalid Helio public key.");
        var shared = new byte[24];
        PutCoordinate(point.Multiply(_scalar).Normalize().AffineXCoord.ToBigInteger(), shared, 0);
        _scalar = null;
        _sequence = BinaryPrimitives.ReadUInt32LittleEndian(shared);
        _key = new byte[16];
        for (var i = 0; i < 16; i++) _key[i] = (byte)(shared[8 + i] ^ _authKey[i]);
        CryptographicOperations.ZeroMemory(shared);
        var proof = new byte[33];
        proof[0] = 5;
        AesBlock(_authKey, challenge.AsSpan(3, 16), true).CopyTo(proof, 1);
        AesBlock(_key, challenge.AsSpan(3, 16), true).CopyTo(proof, 17);
        return proof;
    }

    internal void SetEndpoints(byte[] payload)
    {
        if (payload.Length < 3 || payload[0] != 4 ||
            payload.Length != 3 + 3 * BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(1)))
            throw new InvalidDataException("Helio の endpoint 一覧が不正です。");
        Endpoints.Clear();
        for (int i = 3; i < payload.Length; i += 3)
        {
            var endpoint = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(i));
            Endpoints[endpoint] = payload[i + 2] switch { 0 => false, 1 => true, _ => endpoint is Battery or Connection };
        }
        if (!Endpoints.ContainsKey(Heart)) throw new InvalidDataException("Helio が心拍 endpoint 0x001D を報告しませんでした。");
    }

    private static byte[] AesBlock(byte[] key, ReadOnlySpan<byte> bytes, bool encrypt)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return encrypt ? aes.EncryptEcb(bytes, PaddingMode.None) : aes.DecryptEcb(bytes, PaddingMode.None);
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (var b in data)
        {
            crc ^= b;
            for (var j = 0; j < 8; j++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        }
        return ~crc;
    }

    private byte[] MessageKey(byte handle) =>
        (_key ?? throw new InvalidDataException("Helio session key unavailable.")).Select(b => (byte)(b ^ handle)).ToArray();

    internal List<byte[]> Encode(ushort endpoint, byte[] payload)
    {
        var handle = unchecked(++_handle);
        var encrypt = Endpoints.GetValueOrDefault(endpoint);
        var wire = payload;
        if (encrypt)
        {
            wire = new byte[(payload.Length + 8 + 15) & ~15];
            payload.CopyTo(wire, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(payload.Length), _sequence++);
            BinaryPrimitives.WriteUInt32LittleEndian(wire.AsSpan(payload.Length + 4), Crc(wire.AsSpan(0, payload.Length + 4)));
            wire = AesBlock(MessageKey(handle), wire, true);
        }
        List<byte[]> frames = [];
        for (int pos = 0; pos < wire.Length;)
        {
            bool first = pos == 0;
            int header = first ? 11 : 5, n = Math.Min(20 - header, wire.Length - pos);
            var frame = new byte[header + n];
            frame[0] = 3;
            frame[1] = (byte)((first ? 1 : 0) | (pos + n == wire.Length ? 6 : 0) | (encrypt ? 8 : 0));
            frame[3] = handle;
            frame[4] = (byte)frames.Count;
            if (first)
            {
                BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(5), payload.Length);
                BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(9), endpoint);
            }
            wire.AsSpan(pos, n).CopyTo(frame.AsSpan(header));
            frames.Add(frame);
            pos += n;
        }
        return frames;
    }

    private sealed class Incoming(int length, ushort endpoint, bool encrypted)
    {
        internal readonly byte[] Bytes = new byte[encrypted ? (length + 23) & ~15 : length];
        internal readonly int Length = length;
        internal readonly ushort Endpoint = endpoint;
        internal readonly bool Encrypted = encrypted;
        internal int Offset;
        internal byte Next;
    }

    internal sealed record Message(ushort Endpoint, byte[] Payload, byte[]? Ack);
    internal Message? Receive(byte[] frame)
    {
        if (frame.Length == 0 || frame[0] != 3) return null;
        if (frame.Length < 5) throw new InvalidDataException("Short Zepp chunk.");
        var flags = frame[1];
        bool first = (flags & 1) != 0, encrypted = (flags & 8) != 0;
        int header = first ? 11 : 5;
        byte handle = frame[3], count = frame[4];
        if (first)
        {
            if (frame.Length < header || count != 0) throw new InvalidDataException("Invalid first Zepp chunk.");
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(5));
            if (length > 4096) throw new InvalidDataException("Oversized Zepp control message.");
            _incoming[handle] = new Incoming((int)length, BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(9)), encrypted);
        }
        if (!_incoming.TryGetValue(handle, out var msg) || msg.Next++ != count || msg.Encrypted != encrypted ||
            frame.Length - header > msg.Bytes.Length - msg.Offset) throw new InvalidDataException("Invalid Zepp chunk sequence.");
        frame.AsSpan(header).CopyTo(msg.Bytes.AsSpan(msg.Offset));
        msg.Offset += frame.Length - header;
        if ((flags & 2) == 0) return null;
        _incoming.Remove(handle);
        if (msg.Offset != msg.Bytes.Length) throw new InvalidDataException("Truncated Zepp control message.");
        var data = msg.Bytes;
        if (encrypted)
        {
            data = AesBlock(MessageKey(handle), data, false);
            if (Crc(data.AsSpan(0, msg.Length + 4)) != BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(msg.Length + 4)))
                throw new InvalidDataException("Invalid Zepp payload CRC.");
            Array.Resize(ref data, msg.Length);
        }
        return new(msg.Endpoint, data, (flags & 4) != 0 ? [4, 0, handle, 1, count] : null);
    }

    internal static int HeartRate(byte[] value)
    {
        if (value.Length < 2 || (value[0] & 6) == 4) return 0;
        return (value[0] & 1) == 0 ? value[1] :
            value.Length >= 3 ? BinaryPrimitives.ReadUInt16LittleEndian(value.AsSpan(1)) : 0;
    }
}
