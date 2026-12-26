using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LAN.Lib;
using Shouldly;
using Xunit;

namespace LAN.Lib.Tests;

/// <summary>
/// The worked example of docs/paired-encryption.md, made by a second implementation (paired-encryption.vectors.py). A
/// failure here is a wire break: machines on the released version could no longer talk to this one. Fix the code, not the file.
/// </summary>
public class PairedEncryptionVectorTests
{
    private readonly JsonElement _vectors = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "paired-encryption.vectors.json"))).RootElement;

    [Theory]
    [InlineData("asker")]
    [InlineData("answerer")]
    public void AKeyAndItsTextAreTheSame(string side)
    {
        using var key = Device(side);

        key.Public.ToString().ShouldBe(Text(side, "key"));
        LanPeerKey.TryParse(Text(side, "key"), out var parsed).ShouldBeTrue();
        parsed.ShouldBe(key.Public);
    }

    [Fact]
    public void ASignatureMadeElsewhereVerifies()
    {
        using var asker = Device("asker");

        asker.Public.Verify(Text("signature", "purpose"), Bytes("signature", "data"), Bytes("signature", "signature")).ShouldBeTrue();
    }

    [Fact]
    public void ThePairingIsTheSame()
    {
        using var askerKey = Device("asker");
        using var answererKey = Device("answerer");
        var answerer = new LanPairingAnswerer(answererKey, new LanPairingLimit(TimeProvider.System), Bytes("answerer", "pairingNonce"));
        var asker = new LanPairingAsker(askerKey, new LanPairingLimit(TimeProvider.System), Bytes("asker", "pairingNonce"));

        answerer.Commitment.ShouldBe(Bytes("pairing", "commitment"));

        // Signatures differ each time they are made, so ours are compared without them and theirs are checked.
        asker.TryShowKey(answerer.Commitment, out var shown, out _).ShouldBeTrue();
        shown[..^P384.SignatureBytes].ShouldBe(Bytes("pairing", "key")[..^P384.SignatureBytes]);
        answerer.TryReveal(Bytes("pairing", "key"), out var atAnswerer, out var reveal, out var why).ShouldBeTrue(why.ToString());
        reveal[..^P384.SignatureBytes].ShouldBe(Bytes("pairing", "reveal")[..^P384.SignatureBytes]);
        asker.TryFinish(Bytes("pairing", "reveal"), out var atAsker, out why).ShouldBeTrue(why.ToString());

        atAnswerer.ShouldBe(new LanPairingCandidate(askerKey.Public, Text("pairing", "code")) { Reply = Text("pairing", "reply") });
        atAsker.ShouldBe(new LanPairingCandidate(answererKey.Public, Text("pairing", "code")) { Reply = Text("pairing", "reply") });
    }

    [Fact]
    public void TheSessionIsTheSame()
    {
        using var askerKey = Device("asker");
        using var answererKey = Device("answerer");
        using var askerOnce = OneTime("asker");

        // The case this key was picked for, so that it stays one: a secret whose first byte is zero is still 48 bytes.
        var secret = askerOnce.Agree(answererKey.Public.Agreement);
        secret.Length.ShouldBe(48);
        secret[0].ShouldBe((byte)0);

        using var ask = new LanSessionAsk(askerKey, answererKey.Public, askerOnce);
        ask.Hello.ShouldBe(Bytes("session", "hello"));
        LanSession.TryAnswer(answererKey, OneTime("answerer"), ask.Hello, _ => true, out var atAnswerer, out var answer, out _).ShouldBeTrue();
        answer.ShouldBe(Bytes("session", "answer"));
        ask.TryOpen(answer, out var atAsker, out _).ShouldBeTrue();

        using (atAsker)
        using (atAnswerer)
        {
            atAsker.Id.ShouldBe(Text("session", "id"));
            atAnswerer.Id.ShouldBe(Text("session", "id"));
            foreach (var message in _vectors.GetProperty("session").GetProperty("messages").EnumerateArray())
            {
                var (from, to) = message.GetProperty("from").GetString() == "asker" ? (atAsker, atAnswerer) : (atAnswerer, atAsker);
                var text = Encoding.UTF8.GetBytes(message.GetProperty("text").GetString()!);
                var sealedMessage = from.Seal(text);
                Convert.ToHexStringLower(sealedMessage).ShouldBe(message.GetProperty("sealed").GetString());
                to.TryOpen(sealedMessage, out var opened, out _).ShouldBeTrue();
                opened.ShouldBe(text);
            }
        }
    }

    private LanDeviceKey Device(string side)
    {
        LanPeerKey.TryParse(Text(side, "key"), out var key).ShouldBeTrue();
        return new LanDeviceKey(
            ECDiffieHellman.Create(Private(key!.Agreement, Bytes(side, "agreementPrivate"))),
            ECDsa.Create(Private(key.Signing, Bytes(side, "signingPrivate"))));
    }

    private P384AgreementKey OneTime(string side)
    {
        // Its public half is in the hello or the answer, after their two bytes of header.
        var publicKey = Bytes("session", side == "asker" ? "hello" : "answer").AsSpan(2, P384.PublicKeyBytes);
        return new P384AgreementKey(ECDiffieHellman.Create(Private(publicKey, Bytes(side, "ephemeralPrivate"))));
    }

    private static ECParameters Private(ReadOnlySpan<byte> publicKey, byte[] secret) => P384.Import(publicKey) with { D = secret };

    private string Text(string part, string name) => _vectors.GetProperty(part).GetProperty(name).GetString()!;

    private byte[] Bytes(string part, string name) => Convert.FromHexString(Text(part, name));
}
