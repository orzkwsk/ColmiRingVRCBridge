using System.Security.Cryptography;
using ColmiRingVRCBridge.Services;
using Xunit;

public class HelioProtocolTests
{
    private static readonly Dictionary<string, byte[]> Vectors = File.ReadLines(
            Path.Combine(AppContext.BaseDirectory, "helio-vectors.properties"))
        .Where(line => !line.StartsWith('#') && line.Contains('='))
        .Select(line => line.Split('=', 2)).ToDictionary(pair => pair[0], pair => Convert.FromHexString(pair[1]));

    private sealed class FixedRandom : RandomNumberGenerator
    {
        public override void GetBytes(byte[] data) => Vectors["scalar"].CopyTo(data, 0);
    }

    [Fact]
    public void HandshakeAndEncryptedChunksMatchWireVectors()
    {
        var protocol = new HelioProtocol(Vectors["auth"]);
        using var random = new FixedRandom();
        var hello = protocol.BeginAuth(random);
        Assert.Equal(Vectors["hello"], hello);
        var helloFrames = protocol.Encode(HelioProtocol.Auth, hello);
        Assert.Equal(new[] { 20, 20, 20, 18 }, helloFrames.Select(frame => frame.Length));
        var proof = protocol.Answer(Vectors["challenge"]);
        Assert.Equal(Vectors["proof"], proof);
        protocol.Encode(HelioProtocol.Auth, proof);
        protocol.SetEndpoints(Vectors["endpoints"]);

        var frames = protocol.Encode(0x4b, Vectors["payload"]);
        Assert.Equal(3, frames.Count);
        for (int i = 0; i < frames.Count; i++) Assert.Equal(Vectors["chunk" + i], frames[i]);
        Assert.Null(protocol.Receive(frames[0]));
        Assert.Null(protocol.Receive(frames[1]));
        var message = Assert.IsType<HelioProtocol.Message>(protocol.Receive(frames[2]));
        Assert.Equal((ushort)0x4b, message.Endpoint);
        Assert.Equal(Vectors["payload"], message.Payload);
        Assert.Equal(Vectors["ack"], message.Ack);

        frames[0][11] ^= 1;
        protocol.Receive(frames[0]);
        protocol.Receive(frames[1]);
        Assert.Throws<InvalidDataException>(() => protocol.Receive(frames[2]));
    }

    [Theory]
    [InlineData("0048", 72)]
    [InlineData("012C01", 300)]
    [InlineData("0648", 72)]
    [InlineData("0448", 0)]
    [InlineData("012C", 0)]
    [InlineData("0000", 0)]
    public void StandardHeartRate(string packet, int bpm) =>
        Assert.Equal(bpm, HelioProtocol.HeartRate(Convert.FromHexString(packet)));

    [Fact]
    public void OnlyHelioRingEntersTheKeyedRoute()
    {
        Assert.True(HelioProtocol.IsRing("  Amazfit Helio Ring "));
        Assert.False(HelioProtocol.IsRing("COLMI R06"));
        Assert.False(HelioProtocol.IsRing("Amazfit Helio Strap"));
        Assert.Equal(Vectors["auth"], HelioProtocol.ParseKey("0x00112233445566778899aabbccddeeff"));
        Assert.Throws<FormatException>(() => HelioProtocol.ParseKey("1234"));
    }

    [Fact]
    public void MissingHeartEndpointAndOutOfOrderChunksFail()
    {
        var protocol = new HelioProtocol(Vectors["auth"]);
        Assert.Throws<InvalidDataException>(() => protocol.SetEndpoints([4,1,0,0x29,0,1]));
        Assert.Throws<InvalidDataException>(() => protocol.Receive(Vectors["chunk1"]));
    }
}
