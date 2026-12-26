using System;
using LAN.Lib;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace LAN.Lib.Tests;

public sealed class LanPairingTests : IDisposable
{
    private readonly LanDeviceKey _client = LanDeviceKey.Create();
    private readonly LanDeviceKey _node = LanDeviceKey.Create();
    private readonly LanDeviceKey _middle = LanDeviceKey.Create();

    public void Dispose()
    {
        _client.Dispose();
        _node.Dispose();
        _middle.Dispose();
    }

    [Fact]
    public void BothEndsHaveTheSameTwoCodesAndLearnEachOthersKey()
    {
        var (atClient, atNode) = Pair(_client, _node);

        atClient.Peer.ShouldBe(_node.Public);
        atNode.Peer.ShouldBe(_client.Public);
        atClient.Code.ShouldBe(atNode.Code);
        atNode.Code.ShouldMatch("^[0-9]{6}$");
        atClient.Reply.ShouldBe(atNode.Reply);
        atNode.Reply.ShouldMatch("^[0-9]{6}$");
    }

    [Fact]
    public void ACodeIsForOnePairingOnly()
    {
        // Three in a row the same would be one chance in a million million.
        var pairings = new[] { Pair(_client, _node).AtNode, Pair(_client, _node).AtNode, Pair(_client, _node).AtNode };

        pairings.ShouldContain(p => p.Code != pairings[0].Code);
        pairings.ShouldContain(p => p.Reply != pairings[0].Reply);
        pairings.ShouldContain(p => p.Reply != p.Code, "the one that was shown first does not give the other away");
    }

    /// <summary>The person reads the client's code and types it on the node, and then the node's reply on the client.</summary>
    [Fact]
    public void EachMachineTakesTheCodeThatTheOtherShows()
    {
        var (atClient, atNode) = Pair(_client, _node);

        new LanCodeEntry(atNode.Code).TryEnter(atClient.Code, out _).ShouldBeTrue();
        new LanCodeEntry(atClient.Reply).TryEnter(atNode.Reply, out _).ShouldBeTrue();
    }

    /// <summary>Consumers are compiled against these two, and make candidates of their own in their tests.</summary>
    [Fact]
    public void ACandidateIsMadeAndTakenApartAsBeforeThereWasAReply()
    {
        var candidate = new LanPairingCandidate(_node.Public, "123456");
        var (peer, code) = candidate;

        peer.ShouldBe(_node.Public);
        code.ShouldBe("123456");
        candidate.Reply.ShouldBe("");
    }

    /// <summary>Somebody who answers the client as the node, and asks the node as the client: every message checks out.</summary>
    [Fact]
    public void SomebodyInTheMiddleMakesTheCodesDiffer()
    {
        // Three tries, since one alone has equal codes one time in a million.
        var differed = false;
        var repliesDiffered = false;
        for (var i = 0; i < 3; i++)
        {
            var (atClient, middleAsNode) = Pair(_client, _middle);
            var (middleAsClient, atNode) = Pair(_middle, _node);

            atClient.Peer.ShouldBe(_middle.Public);
            atNode.Peer.ShouldBe(_middle.Public);
            middleAsNode.Peer.ShouldBe(_client.Public);
            middleAsClient.Peer.ShouldBe(_node.Public);
            differed |= !new LanCodeEntry(atNode.Code).TryEnter(atClient.Code, out _);
            repliesDiffered |= !new LanCodeEntry(atClient.Reply).TryEnter(atNode.Reply, out _);
        }
        differed.ShouldBeTrue("the codes are all that gives it away");
        repliesDiffered.ShouldBeTrue("and the second one does it as well as the first");
    }

    /// <summary>
    /// What the middle would need: having seen the client's key, to pick its own nonce until the code suits it. It signs its
    /// choice as it should, so the commitment is all that stands in its way.
    /// </summary>
    [Fact]
    public void ARevealOtherThanTheOneCommittedToIsRefused()
    {
        var middle = new LanPairingAnswerer(_middle, Fresh());
        var client = new LanPairingAsker(_client, Fresh());
        client.TryShowKey(middle.Commitment, out var key, out _).ShouldBeTrue();
        var late = LanPairing.Body(LanPairing.RevealType, _middle.Public, new byte[LanPairing.NonceBytes]);
        byte[] reveal = [.. late, .. _middle.SignOwn(LanPairing.AnswererPurpose, [.. middle.Commitment, .. key.AsSpan(0, LanPairing.BodyBytes), .. late])];

        client.TryFinish(reveal, out var candidate, out var why).ShouldBeFalse();

        candidate.ShouldBeNull();
        why.ShouldBe(LanRefusal.Altered);
    }

    /// <summary>And to show a key it does not hold: it commits to the node's, and cannot sign for it.</summary>
    [Fact]
    public void ARevealSignedByAnotherKeyIsRefused()
    {
        var client = new LanPairingAsker(_client, Fresh());
        var body = LanPairing.Body(LanPairing.RevealType, _node.Public, new byte[LanPairing.NonceBytes]);
        var commitment = LanPairing.Commitment(body);
        client.TryShowKey(commitment, out var key, out _).ShouldBeTrue();
        byte[] signed = [.. commitment, .. key.AsSpan(0, LanPairing.BodyBytes), .. body];

        client.TryFinish([.. body, .. _middle.SignOwn(LanPairing.AnswererPurpose, signed)], out _, out var why).ShouldBeFalse();
        why.ShouldBe(LanRefusal.Altered);
        client.TryFinish([.. body, .. _node.SignOwn(LanPairing.AnswererPurpose, signed)], out _, out _).ShouldBeTrue("the node's own does");
    }

    /// <summary>With the node's half known, a second key could be picked for its code. So there is no second.</summary>
    [Fact]
    public void TheNodeRevealsOnce()
    {
        var node = new LanPairingAnswerer(_node, Fresh());
        var client = new LanPairingAsker(_client, Fresh());
        var middle = new LanPairingAsker(_middle, Fresh());
        client.TryShowKey(node.Commitment, out var key, out _).ShouldBeTrue();
        middle.TryShowKey(node.Commitment, out var another, out _).ShouldBeTrue();
        node.TryReveal(key, out _, out _, out _).ShouldBeTrue();

        node.TryReveal(another, out var candidate, out var reveal, out var why).ShouldBeFalse();
        why.ShouldBe(LanRefusal.AlreadyUsed);
        candidate.ShouldBeNull();
        reveal.ShouldBeNull();
        node.TryReveal(key, out _, out _, out why).ShouldBeFalse("the same one again, either");
        why.ShouldBe(LanRefusal.AlreadyUsed);
    }

    [Fact]
    public void TheClientShowsItsKeyOnceAndOnlyAfterACommitment()
    {
        var client = new LanPairingAsker(_client, Fresh());
        Should.Throw<InvalidOperationException>(() => client.TryFinish(new byte[LanPairing.KeyMessageBytes], out _, out _));

        client.TryShowKey(new LanPairingAnswerer(_node, Fresh()).Commitment, out _, out _).ShouldBeTrue();
        client.TryShowKey(new LanPairingAnswerer(_middle, Fresh()).Commitment, out var key, out var why).ShouldBeFalse();
        key.ShouldBeNull();
        why.ShouldBe(LanRefusal.AlreadyUsed);
    }

    [Fact]
    public void AChangedMessageIsRefusedAndTheRightOneStillWorks()
    {
        var node = new LanPairingAnswerer(_node, Fresh());
        var client = new LanPairingAsker(_client, Fresh());
        client.TryShowKey(node.Commitment, out var key, out _).ShouldBeTrue();

        // The nonce, the signature, and then a byte of each key, which mostly makes it no key at all.
        foreach (var at in new[] { LanPairing.BodyBytes - 1, key.Length - 1, 40, 100 })
        {
            node.TryReveal(Changed(key, at), out _, out _, out var refused).ShouldBeFalse($"byte {at}");
            refused.ShouldBe(at is 40 or 100 ? LanRefusal.Malformed : LanRefusal.Altered, $"byte {at}");
        }
        node.TryReveal(key, out var atNode, out var reveal, out _).ShouldBeTrue("a refusal gave nothing away, so it does not use up the try");

        foreach (var at in new[] { LanPairing.BodyBytes - 1, reveal.Length - 1 })
        {
            client.TryFinish(Changed(reveal, at), out _, out var refused).ShouldBeFalse($"byte {at}");
            refused.ShouldBe(LanRefusal.Altered, $"byte {at}");
        }
        client.TryFinish(reveal, out var atClient, out _).ShouldBeTrue();
        atClient.Code.ShouldBe(atNode.Code);
    }

    /// <summary>
    /// A signing key that somebody else's machine holds is not one to pair with, though it is public and easy to come by.
    /// The agreement key beside it is only vouched for: LanSessionTests has what a machine gets that shows somebody else's.
    /// </summary>
    [Fact]
    public void ASigningKeyShownWithoutItsPrivateHalfIsRefused()
    {
        var node = new LanPairingAnswerer(_node, Fresh());
        new LanPairingAsker(_middle, Fresh()).TryShowKey(node.Commitment, out var key, out _).ShouldBeTrue();
        _client.Public.AsSpan().CopyTo(key.AsSpan(LanPairing.HeaderBytes));

        node.TryReveal(key, out _, out _, out var why).ShouldBeFalse();
        why.ShouldBe(LanRefusal.Altered);
    }

    [Fact]
    public void AMessageOfAnotherKindIsRefused()
    {
        var node = new LanPairingAnswerer(_node, Fresh());
        var client = new LanPairingAsker(_client, Fresh());
        client.TryShowKey([], out _, out var why).ShouldBeFalse();
        why.ShouldBe(LanRefusal.Malformed);
        client.TryShowKey(node.Commitment.AsSpan(1), out _, out why).ShouldBeFalse();
        why.ShouldBe(LanRefusal.Malformed);
        client.TryShowKey(Changed(node.Commitment, 1), out _, out why).ShouldBeFalse();
        why.ShouldBe(LanRefusal.UnknownSuite);

        client.TryShowKey(node.Commitment, out var key, out _).ShouldBeTrue();
        node.TryReveal(node.Commitment, out _, out _, out why).ShouldBeFalse();
        why.ShouldBe(LanRefusal.Malformed);
        node.TryReveal(Changed(key, 1), out _, out _, out why).ShouldBeFalse();
        why.ShouldBe(LanRefusal.UnknownSuite);
        client.TryFinish(key, out _, out why).ShouldBeFalse("its own message sent back");
        why.ShouldBe(LanRefusal.Malformed);
    }

    private static (LanPairingCandidate AtClient, LanPairingCandidate AtNode) Pair(LanDeviceKey clientKey, LanDeviceKey nodeKey)
    {
        var node = new LanPairingAnswerer(nodeKey, Fresh());
        var client = new LanPairingAsker(clientKey, Fresh());
        client.TryShowKey(node.Commitment, out var key, out var why).ShouldBeTrue(why.ToString());
        node.TryReveal(key, out var atNode, out var reveal, out why).ShouldBeTrue(why.ToString());
        client.TryFinish(reveal, out var atClient, out why).ShouldBeTrue(why.ToString());
        return (atClient, atNode);
    }

    /// <summary>A machine that gave out no code yet: LanPairingLimitTests has what happens when it has.</summary>
    private static LanPairingLimit Fresh() => new(new FakeTimeProvider());

    private static byte[] Changed(byte[] message, int at)
    {
        var changed = (byte[])message.Clone();
        changed[at] ^= 2;
        return changed;
    }
}
