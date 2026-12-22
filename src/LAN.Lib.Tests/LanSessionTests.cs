using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LAN.Lib;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace LAN.Lib.Tests;

public sealed class LanSessionTests : IDisposable
{
    private static readonly byte[] Command = "flight land PIL774"u8.ToArray();

    private readonly LanDeviceKey _client = LanDeviceKey.Create();
    private readonly LanDeviceKey _node = LanDeviceKey.Create();
    private readonly LanDeviceKey _stranger = LanDeviceKey.Create();

    public void Dispose()
    {
        _client.Dispose();
        _node.Dispose();
        _stranger.Dispose();
    }

    [Fact]
    public void ACommandCrossesAndNothingThatCrossesShowsIt()
    {
        using var ask = new LanSessionAsk(_client, _node.Public);
        LanSession.TryAnswer(_node, ask.Hello, key => key == _client.Public, out var atNode, out var answer, out _).ShouldBeTrue();
        ask.TryOpen(answer, out var atClient, out _).ShouldBeTrue();
        using (atNode)
        using (atClient)
        {
            var command = atClient.Seal(Command);
            atNode.TryOpen(command, out var opened, out var why).ShouldBeTrue(why.ToString());
            opened.ShouldBe(Command);
            var reply = atNode.Seal("landed"u8);
            atClient.TryOpen(reply, out opened, out _).ShouldBeTrue();
            opened.ShouldBe("landed"u8.ToArray());

            atNode.Peer.ShouldBe(_client.Public);
            atClient.Peer.ShouldBe(_node.Public);
            atNode.Id.ShouldBe(atClient.Id);
            command.Length.ShouldBe(Command.Length + LanSession.Overhead);

            byte[] wire = [.. ask.Hello, .. answer, .. command, .. reply];
            wire.AsSpan().IndexOf("PIL774"u8).ShouldBe(-1);
            wire.AsSpan().IndexOf("landed"u8).ShouldBe(-1);
            wire.AsSpan().IndexOf(_client.Public.Agreement).ShouldBe(-1, "nor who is asking");
            wire.AsSpan().IndexOf(_client.Public.Signing).ShouldBe(-1, "nor who is asking");
        }
    }

    [Fact]
    public void AnAlteredMessageIsRefusedAndTheRightOneStillOpens()
    {
        using var pair = Start();
        var message = pair.Client.Seal(Command);

        // Each byte in turn: the type, the number, the text and the tag.
        for (var at = 0; at < message.Length; at++)
        {
            var changed = (byte[])message.Clone();
            changed[at] ^= 0x80;
            pair.Node.TryOpen(changed, out var none, out var why).ShouldBeFalse($"byte {at}");
            none.ShouldBeNull();
            why.ShouldBe(at == 0 ? LanRefusal.Malformed : LanRefusal.Altered, $"byte {at}");
        }
        pair.Node.TryOpen(message.AsSpan(0, message.Length - 1), out _, out var shorter).ShouldBeFalse();
        shorter.ShouldBe(LanRefusal.Altered);
        pair.Node.TryOpen([], out _, out shorter).ShouldBeFalse();
        shorter.ShouldBe(LanRefusal.Malformed);

        pair.Node.TryOpen(message, out var opened, out _).ShouldBeTrue();
        opened.ShouldBe(Command);
    }

    [Fact]
    public void ARepeatedMessageIsRefused()
    {
        using var pair = Start();
        var first = pair.Client.Seal(Command);
        pair.Node.TryOpen(first, out _, out _).ShouldBeTrue();
        pair.Node.TryOpen(pair.Client.Seal("status"u8), out _, out _).ShouldBeTrue();

        pair.Node.TryOpen(first, out var again, out var why).ShouldBeFalse();
        again.ShouldBeNull();
        why.ShouldBe(LanRefusal.Repeated);

        first[^1] ^= 1;
        pair.Node.TryOpen(first, out _, out why).ShouldBeFalse();
        why.ShouldBe(LanRefusal.Altered, "an old number on a message nobody sealed is a forgery, not a repeat");
    }

    [Fact]
    public void AMessageOutOfOrderIsRefusedAndOpensInItsTurn()
    {
        using var pair = Start();
        var first = pair.Client.Seal("one"u8);
        var second = pair.Client.Seal("two"u8);

        pair.Node.TryOpen(second, out var early, out var why).ShouldBeFalse();
        early.ShouldBeNull();
        why.ShouldBe(LanRefusal.OutOfOrder);
        pair.Node.TryOpen(first, out _, out _).ShouldBeTrue();
        pair.Node.TryOpen(second, out var opened, out _).ShouldBeTrue();
        opened.ShouldBe("two"u8.ToArray());
    }

    [Fact]
    public void AMessageIsForTheOtherEndOfItsOwnSessionOnly()
    {
        using var pair = Start();
        using var other = Start();
        var message = pair.Client.Seal(Command);

        pair.Client.TryOpen(message, out _, out var why).ShouldBeFalse("sent back to who sent it");
        why.ShouldBe(LanRefusal.Altered);
        other.Node.TryOpen(message, out _, out why).ShouldBeFalse("the same two machines, another session");
        why.ShouldBe(LanRefusal.Altered);
        other.Client.Id.ShouldNotBe(pair.Client.Id);
    }

    [Fact]
    public void AnUnpairedMachineIsRefusedWithoutAnAnswer()
    {
        using var ask = new LanSessionAsk(_stranger, _node.Public);
        LanPeerKey? asked = null;

        LanSession.TryAnswer(_node, ask.Hello, key => { asked = key; return key == _client.Public; }, out var session, out var answer, out var why).ShouldBeFalse();

        why.ShouldBe(LanRefusal.NotPaired);
        asked.ShouldBe(_stranger.Public, "who it was, proven, for a node that logs it");
        session.ShouldBeNull();
        answer.ShouldBeNull();
    }

    [Fact]
    public async Task ARevokedMachineIsRefusedInTheSessionItHasAndInTheNext()
    {
        var ct = TestContext.Current.CancellationToken;
        using var grants = new LanGrants(new NoStore(), new FakeTimeProvider());
        var grant = await grants.GrantAsync("Laptop", _client.Public, ct);
        bool IsPaired(LanPeerKey key) => grants.TryFind(key, out _);
        using var ask = new LanSessionAsk(_client, _node.Public);
        LanSession.TryAnswer(_node, ask.Hello, IsPaired, out var session, out _, out _).ShouldBeTrue();
        using (session)
        {
            grants.TryFind(session.Peer, out _).ShouldBeTrue();
            (await grants.RevokeAsync(grant.Id, ct)).ShouldBeTrue();
            grants.TryFind(session.Peer, out _).ShouldBeFalse("what a node asks on every message");
        }

        using var next = new LanSessionAsk(_client, _node.Public);
        LanSession.TryAnswer(_node, next.Hello, IsPaired, out _, out _, out var why).ShouldBeFalse();
        why.ShouldBe(LanRefusal.NotPaired);
    }

    /// <summary>Knowing a machine's public key, which is no secret, lets nobody ask in its name or answer in its name.</summary>
    [Fact]
    public void AMachineIsProvenByItsPrivateKey()
    {
        // Somebody who answers for the node without the node's key.
        using var ask = new LanSessionAsk(_client, _node.Public);
        LanSession.TryAnswer(_stranger, ask.Hello, _ => true, out _, out _, out var why).ShouldBeFalse("only the node can read a hello to it");
        why.ShouldBe(LanRefusal.Altered);
        using var toStranger = new LanSessionAsk(_client, _stranger.Public);
        LanSession.TryAnswer(_stranger, toStranger.Hello, _ => true, out var elsewhere, out var falseAnswer, out _).ShouldBeTrue();
        elsewhere.Dispose();
        ask.TryOpen(falseAnswer, out var session, out why).ShouldBeFalse();
        session.ShouldBeNull();
        why.ShouldBe(LanRefusal.Altered);

        // Somebody paired who shows another machine's signing key beside its own agreement key.
        using var handshake = new NoiseIk(LanSession.Noise, LanSession.Prologue(_node.Public), _stranger.Agreement, P384AgreementKey.Create(), _node.Public.Agreement.ToArray());
        byte[] mixed = [LanSession.HelloType, LanSession.Suite, .. handshake.WriteFirst(_client.Public.Signing)];
        LanSession.TryAnswer(_node, mixed, key => key == _client.Public || key == _stranger.Public, out _, out _, out why).ShouldBeFalse();
        why.ShouldBe(LanRefusal.NotPaired);
    }

    /// <summary>
    /// A machine can pair with somebody else's agreement key beside its own signing key, and pairing cannot tell. What it
    /// must not get out of it is the client's command to it carried out by the key's owner, which the client paired with too.
    /// </summary>
    [Fact]
    public void AMachineThatShowsAnothersAgreementKeyCannotPassAHelloOnToIt()
    {
        var shown = new LanPeerKey(_node.Public.Agreement, _stranger.Public.Signing);
        var asker = new LanPairingAsker(_client, new LanPairingLimit(new FakeTimeProvider()));
        var body = LanPairing.Body(LanPairing.RevealType, shown, new byte[LanPairing.NonceBytes]);
        var commitment = LanPairing.Commitment(body);
        asker.TryShowKey(commitment, out var key, out _).ShouldBeTrue();
        byte[] signed = [.. commitment, .. key.AsSpan(0, LanPairing.BodyBytes), .. body];
        asker.TryFinish([.. body, .. _stranger.SignOwn(LanPairing.AnswererPurpose, signed)], out var paired, out _).ShouldBeTrue();
        paired.Peer.ShouldBe(shown);

        using var ask = new LanSessionAsk(_client, paired.Peer);
        LanSession.TryAnswer(_node, ask.Hello, asking => asking == _client.Public, out _, out _, out var why).ShouldBeFalse("it is not to this machine");
        why.ShouldBe(LanRefusal.Altered);

        // The other way round: a grant to such a key is not one the key's owner can be taken for.
        using var toNode = new LanSessionAsk(_client, _node.Public);
        var hostile = new LanPeerKey(_client.Public.Agreement, _stranger.Public.Signing);
        LanSession.TryAnswer(_node, toNode.Hello, asking => asking == hostile, out _, out _, out why).ShouldBeFalse();
        why.ShouldBe(LanRefusal.NotPaired);
    }

    /// <summary>A recorded hello is answered again, which is why nothing is done on a hello: what follows cannot be made.</summary>
    [Fact]
    public void ARecordedHelloGetsNobodyASession()
    {
        using var ask = new LanSessionAsk(_client, _node.Public);
        LanSession.TryAnswer(_node, ask.Hello, _ => true, out var real, out var answer, out _).ShouldBeTrue();
        ask.TryOpen(answer, out var client, out _).ShouldBeTrue();
        LanSession.TryAnswer(_node, ask.Hello, _ => true, out var replayed, out _, out _).ShouldBeTrue();
        using (real)
        using (client)
        using (replayed)
        {
            replayed.Id.ShouldNotBe(real.Id);
            replayed.TryOpen(client.Seal(Command), out _, out var why).ShouldBeFalse("the message recorded after it");
            why.ShouldBe(LanRefusal.Altered);
        }
    }

    [Fact]
    public void AnAskIsGoodForOneAnswer()
    {
        using var ask = new LanSessionAsk(_client, _node.Public);
        LanSession.TryAnswer(_node, ask.Hello, _ => true, out var atNode, out var answer, out _).ShouldBeTrue();
        atNode.Dispose();
        ask.TryOpen(answer, out var session, out _).ShouldBeTrue();
        session.Dispose();

        ask.TryOpen(answer, out session, out var why).ShouldBeFalse();
        session.ShouldBeNull();
        why.ShouldBe(LanRefusal.AlreadyUsed);
    }

    [Fact]
    public void AHelloThatIsNoHelloIsRefusedForWhatIsWrongWithIt()
    {
        using var ask = new LanSessionAsk(_client, _node.Public);

        Refusal([]).ShouldBe(LanRefusal.Malformed);
        Refusal(ask.Hello[..^1]).ShouldBe(LanRefusal.Malformed);
        Refusal(With(ask.Hello, 0, 2)).ShouldBe(LanRefusal.Malformed);
        Refusal(With(ask.Hello, 1, 9)).ShouldBe(LanRefusal.UnknownSuite);
        Refusal(With(ask.Hello, 40, (byte)(ask.Hello[40] ^ 1))).ShouldBe(LanRefusal.Malformed, "its one-time key is off the curve");
        Refusal(With(ask.Hello, 150, (byte)(ask.Hello[150] ^ 1))).ShouldBe(LanRefusal.Altered);
        Refusal(With(ask.Hello, 300, (byte)(ask.Hello[300] ^ 1))).ShouldBe(LanRefusal.Altered);
        ask.TryOpen(ask.Hello, out _, out var why).ShouldBeFalse();
        why.ShouldBe(LanRefusal.Malformed);

        LanRefusal Refusal(byte[] hello)
        {
            LanSession.TryAnswer(_node, hello, _ => true, out _, out _, out var refusal).ShouldBeFalse();
            return refusal;
        }

        static byte[] With(byte[] message, int at, byte value)
        {
            message[at] = value;
            return message;
        }
    }

    /// <summary>The one mistake AES-GCM does not forgive is a number used twice.</summary>
    [Fact]
    public void SealingFromManyThreadsNeverUsesANumberTwice()
    {
        using var pair = Start();
        var sealedMessages = new ConcurrentBag<byte[]>();

        Parallel.For(0, 2000, i => sealedMessages.Add(pair.Client.Seal(Encoding.ASCII.GetBytes($"{i}"))));

        var opened = sealedMessages.OrderBy(message => Convert.ToHexString(message.AsSpan(1, 8)), StringComparer.Ordinal)
            .Select(message =>
            {
                pair.Node.TryOpen(message, out var text, out var why).ShouldBeTrue(why.ToString());
                return int.Parse(Encoding.ASCII.GetString(text!), System.Globalization.CultureInfo.InvariantCulture);
            }).ToList();
        opened.Order().ShouldBe(Enumerable.Range(0, 2000));
    }

    [Fact]
    public void ASessionStopsSealingAtItsLimit()
    {
        using var pair = Start();
        pair.Client.BytesSealed = LanSession.MostBytes - 3;

        pair.Client.Seal("end"u8);
        pair.Client.BytesSealed.ShouldBe(LanSession.MostBytes);
        Should.Throw<InvalidOperationException>(() => pair.Client.Seal("x"u8));
    }

    [Fact]
    public void ADisposedSessionDoesNothing()
    {
        var pair = Start();
        var message = pair.Client.Seal(Command);
        pair.Dispose();

        Should.Throw<ObjectDisposedException>(() => pair.Client.Seal(Command));
        Should.Throw<ObjectDisposedException>(() => pair.Node.TryOpen(message, out _, out _));
        pair.Dispose();
    }

    private Pair Start()
    {
        using var ask = new LanSessionAsk(_client, _node.Public);
        LanSession.TryAnswer(_node, ask.Hello, key => key == _client.Public, out var atNode, out var answer, out _).ShouldBeTrue();
        ask.TryOpen(answer, out var atClient, out _).ShouldBeTrue();
        return new Pair(atClient, atNode);
    }

    /// <summary>A store that keeps nothing: the grants in memory are what these tests are about.</summary>
    private sealed class NoStore : ILanGrantStore
    {
        public ValueTask<IReadOnlyList<LanGrant>> LoadAsync(CancellationToken cancellationToken) => ValueTask.FromResult<IReadOnlyList<LanGrant>>([]);

        public ValueTask SaveAsync(IReadOnlyList<LanGrant> grants, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed record Pair(LanSession Client, LanSession Node) : IDisposable
    {
        public void Dispose()
        {
            Client.Dispose();
            Node.Dispose();
        }
    }
}
